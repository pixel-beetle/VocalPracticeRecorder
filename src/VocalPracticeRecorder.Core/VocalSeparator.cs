using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace VocalPracticeRecorder.Core;

public readonly record struct SeparationProgress(
    string Stage,
    double Fraction,
    int CurrentChunk,
    int TotalChunks,
    string Provider);

public sealed record SeparationResult(
    float[] InstrumentalStereo,
    float[] VocalsStereo,
    string ExecutionProvider,
    TimeSpan Elapsed);

/// <summary>
/// Single source of truth for phase-coherent 0%..100% backing vocal suppression blending,
/// shared identically between <c>PlaybackEngine</c> (live preview) and <c>ExportBuilder</c> (FFmpeg export).
/// </summary>
public static class BackingVocalBlender
{
    public const double ActiveEpsilon = 0.001;
    public const double FullEpsilon = 0.999;

    /// <summary>
    /// Returns linear weights <c>(origWeight, instWeight)</c> such that
    /// <c>output = origWeight * backing + instWeight * backing_inst</c>.
    /// </summary>
    public static (double OriginalWeight, double InstrumentalWeight) Weights(double suppress)
    {
        double a = Math.Clamp(suppress, 0.0, 1.0);
        if (a <= ActiveEpsilon) return (1.0, 0.0);
        if (a >= FullEpsilon) return (0.0, 1.0);
        return (1.0 - a, a);
    }

    public static bool IsActive(double suppress) => Math.Clamp(suppress, 0.0, 1.0) > ActiveEpsilon;
    public static bool IsFull(double suppress) => Math.Clamp(suppress, 0.0, 1.0) >= FullEpsilon;

    /// <summary>Blends stereo interleaved buffers in-memory using the exact preview/export weights.</summary>
    public static float[] BlendStereo(ReadOnlySpan<float> backingStereo, ReadOnlySpan<float> instStereo, double suppress)
    {
        int len = Math.Min(backingStereo.Length, instStereo.Length);
        var (wOrig, wInst) = Weights(suppress);
        var result = new float[backingStereo.Length];
        if (wInst <= 0)
        {
            backingStereo.CopyTo(result);
            return result;
        }
        if (wOrig <= 0)
        {
            instStereo[..len].CopyTo(result);
            if (backingStereo.Length > len) backingStereo[len..].CopyTo(result.AsSpan(len));
            return result;
        }
        float fo = (float)wOrig, fi = (float)wInst;
        for (int i = 0; i < len; i++)
            result[i] = backingStereo[i] * fo + instStereo[i] * fi;
        for (int i = len; i < backingStereo.Length; i++)
            result[i] = backingStereo[i] * fo;
        return result;
    }
}

public sealed class BackingSeparationMeta
{
    public string ModelKey { get; set; } = "";
    public string BackingFile { get; set; } = "";
    public string ExecutionProvider { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Manages per-recording-folder cached instrumental audio (<c>backing-inst.flac</c>) so split takes
/// automatically share a single AI separation pass without recomputing.
/// </summary>
public static class BackingSeparationCache
{
    public const string AudioFileName = "backing-inst.flac";
    public const string MetaFileName = "backing-inst.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string AudioPath(SessionInfo s) => s.PathOf(AudioFileName);
    public static string MetaPath(SessionInfo s) => s.PathOf(MetaFileName);

    public static bool HasValidCache(SessionInfo s)
    {
        if (string.IsNullOrEmpty(s.Folder)) return false;
        string path = AudioPath(s);
        if (!File.Exists(path)) return false;
        try { return new FileInfo(path).Length > 1024; } catch { return false; }
    }

    public static BackingSeparationMeta? ReadMeta(SessionInfo s)
    {
        if (string.IsNullOrEmpty(s.Folder)) return null;
        string metaPath = MetaPath(s);
        if (!File.Exists(metaPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<BackingSeparationMeta>(File.ReadAllText(metaPath), JsonOptions);
        }
        catch { return null; }
    }

    /// <summary>
    /// Encodes the separated stereo float32 instrumental to lossless 24-bit FLAC inside <c>session.Folder</c>
    /// atomically via a temporary file so a crash or cancellation never leaves a corrupt cache.
    /// </summary>
    public static async Task SaveAsync(
        SessionInfo s,
        float[] instStereo,
        int sampleRate,
        VocalSeparationModelSpec spec,
        string executionProvider,
        CancellationToken ct = default)
    {
        string dst = AudioPath(s);
        string tmp = Path.Combine(s.Folder, $"backing-inst.{Environment.ProcessId}.tmp.flac");
        try
        {
            var args = new List<string>
            {
                "-hide_banner", "-y",
                "-f", "f32le", "-ar", sampleRate.ToString(CultureInfo.InvariantCulture), "-ac", "2",
                "-i", "pipe:0",
                "-c:a", "flac", "-sample_fmt", "s32", "-bits_per_raw_sample", "24", "-compression_level", "5",
                tmp,
            };

            await Ffmpeg.RunAsync(args, progress: null, ct, writeStdin: async (stdin, token) =>
            {
                // Stream in 256 KB chunks to stay responsive to cancellation without extra huge byte[] allocations.
                const int floatsPerChunk = 65536;
                var byteBuf = new byte[floatsPerChunk * 4];
                int offset = 0;
                while (offset < instStereo.Length)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(floatsPerChunk, instStereo.Length - offset);
                    MemoryMarshal.AsBytes(instStereo.AsSpan(offset, count)).CopyTo(byteBuf);
                    await stdin.WriteAsync(byteBuf.AsMemory(0, count * 4), token).ConfigureAwait(false);
                    offset += count;
                }
            }).ConfigureAwait(false);

            File.Move(tmp, dst, overwrite: true);

            var meta = new BackingSeparationMeta
            {
                ModelKey = spec.Key,
                BackingFile = s.Backing.File,
                ExecutionProvider = executionProvider,
                CreatedAt = DateTime.Now,
            };
            string metaDst = MetaPath(s);
            string metaTmp = metaDst + $".{Environment.ProcessId}.tmp";
            await File.WriteAllTextAsync(metaTmp, JsonSerializer.Serialize(meta, JsonOptions), ct).ConfigureAwait(false);
            File.Move(metaTmp, metaDst, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>Loads cached <c>backing-inst.flac</c> aligned to <paramref name="expectedLength"/> floats (if non-zero).</summary>
    public static async Task<float[]?> LoadAsync(SessionInfo s, int expectedLength = 0, CancellationToken ct = default)
    {
        if (!HasValidCache(s)) return null;
        try
        {
            var decoded = await Ffmpeg.DecodeAudioAsync(AudioPath(s), SessionAudio.Rate, 2, ct).ConfigureAwait(false);
            if (expectedLength > 0 && decoded.Length != expectedLength)
            {
                var aligned = new float[expectedLength];
                Array.Copy(decoded, aligned, Math.Min(decoded.Length, expectedLength));
                return aligned;
            }
            return decoded;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Native C# ONNX Runtime + DirectML vocal/instrumental separation engine.
/// Implements the exact complex-spectrogram overlap-add pipeline matching <c>audiojs/neural-separate</c>
/// and PyTorch <c>Music-Source-Separation-Training</c> for both Mel-Band RoFormer and SCNet.
/// </summary>
public static class VocalSeparator
{
    private static bool? _directMlAvailable;

    /// <summary>Checks whether ONNX Runtime can attach the DirectML (DX12 GPU) execution provider.</summary>
    public static bool IsDirectMlAvailable()
    {
        if (_directMlAvailable.HasValue) return _directMlAvailable.Value;
        try
        {
            using var opts = new SessionOptions();
            opts.AppendExecutionProvider_DML(0);
            _directMlAvailable = true;
        }
        catch
        {
            _directMlAvailable = false;
        }
        return _directMlAvailable.Value;
    }

    /// <summary>
    /// Runs AI vocal separation on an interleaved stereo backing buffer at <paramref name="sampleRate"/> (typically 48 kHz)
    /// and returns a sample-for-sample phase-aligned instrumental (<c>backing - vocals</c>) plus the isolated vocals.
    /// </summary>
    public static Task<SeparationResult> SeparateAsync(
        float[] backingStereo,
        int sampleRate,
        VocalSeparationModelSpec spec,
        string modelPath,
        IProgress<SeparationProgress>? progress = null,
        CancellationToken ct = default,
        bool? forceCpu = null)
    {
        return Task.Run(() => SeparateCore(backingStereo, sampleRate, spec, modelPath, progress, ct, forceCpu), ct);
    }

    private static SeparationResult SeparateCore(
        float[] backingStereo,
        int sampleRate,
        VocalSeparationModelSpec spec,
        string modelPath,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct,
        bool? forceCpu)
    {
        var sw = Stopwatch.StartNew();
        if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到分离模型文件。", modelPath);

        int origFrames = backingStereo.Length / 2;
        if (origFrames == 0)
            return new SeparationResult([], [], "None", TimeSpan.Zero);

        // Fast-path silence check so empty backing tracks return immediately.
        float peak = 0f;
        for (int i = 0; i < backingStereo.Length; i++)
        {
            float a = MathF.Abs(backingStereo[i]);
            if (a > peak) peak = a;
        }
        if (peak < 1e-6f)
        {
            return new SeparationResult(
                backingStereo.ToArray(),
                new float[backingStereo.Length],
                "Silence",
                sw.Elapsed);
        }

        // De-interleave stereo and zero-phase resample to model sample rate (44.1 kHz).
        progress?.Report(new SeparationProgress("预处理音频…", 0.02, 0, 1, ""));
        var origL = new float[origFrames];
        var origR = new float[origFrames];
        for (int i = 0; i < origFrames; i++)
        {
            origL[i] = backingStereo[i * 2];
            origR[i] = backingStereo[i * 2 + 1];
        }
        ct.ThrowIfCancellationRequested();

        float[] procL = sampleRate == spec.SampleRate ? origL : ComplexStft.ZeroPhaseResample(origL, sampleRate, spec.SampleRate);
        float[] procR = sampleRate == spec.SampleRate ? origR : ComplexStft.ZeroPhaseResample(origR, sampleRate, spec.SampleRate);
        ct.ThrowIfCancellationRequested();

        bool tryGpu = forceCpu.HasValue ? !forceCpu.Value : spec.PreferGpu;
        (float[] vocL44, float[] vocR44, string provider) = RunWithFallback(procL, procR, spec, modelPath, tryGpu, progress, ct);

        progress?.Report(new SeparationProgress("合成伴奏轨…", 0.96, 1, 1, provider));
        float[] vocL = sampleRate == spec.SampleRate ? vocL44 : ComplexStft.ZeroPhaseResample(vocL44, spec.SampleRate, sampleRate, exactLength: origFrames);
        float[] vocR = sampleRate == spec.SampleRate ? vocR44 : ComplexStft.ZeroPhaseResample(vocR44, spec.SampleRate, sampleRate, exactLength: origFrames);

        var vocalsStereo = new float[origFrames * 2];
        var instStereo = new float[origFrames * 2];
        for (int i = 0; i < origFrames; i++)
        {
            float vl = vocL[i];
            float vr = vocR[i];
            vocalsStereo[i * 2] = vl;
            vocalsStereo[i * 2 + 1] = vr;
            instStereo[i * 2] = origL[i] - vl;
            instStereo[i * 2 + 1] = origR[i] - vr;
        }

        sw.Stop();
        progress?.Report(new SeparationProgress("完成", 1.0, 1, 1, provider));
        return new SeparationResult(instStereo, vocalsStereo, provider, sw.Elapsed);
    }

    private static (float[] VocL, float[] VocR, string Provider) RunWithFallback(
        float[] procL,
        float[] procR,
        VocalSeparationModelSpec spec,
        string modelPath,
        bool tryGpu,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct)
    {
        if (tryGpu)
        {
            try
            {
                using var session = CreateSession(modelPath, useDirectMl: true);
                return RunComplexPipeline(session, procL, procR, spec, "GPU (DirectML)", progress, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // GPU init failed or ran out of VRAM -> fall back seamlessly to CPU.
                progress?.Report(new SeparationProgress("切换 CPU 模式…", 0.05, 0, 1, "CPU"));
            }
        }

        using var cpuSession = CreateSession(modelPath, useDirectMl: false);
        return RunComplexPipeline(cpuSession, procL, procR, spec, "CPU", progress, ct);
    }

    private static InferenceSession CreateSession(string modelPath, bool useDirectMl)
    {
        var opts = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            EnableMemoryPattern = false,
            EnableCpuMemArena = false,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
        };
        if (useDirectMl)
        {
            opts.AppendExecutionProvider_DML(0);
        }
        else
        {
            // Leave IntraOpNumThreads = 0 so ONNX Runtime picks physical cores (avoids P/E-core hyperthread contention).
            opts.IntraOpNumThreads = 0;
        }

        try
        {
            return new InferenceSession(modelPath, opts);
        }
        catch
        {
            opts.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs the exact <c>separateComplex</c> overlap-add loop matching <c>audiojs/neural-separate</c>:
    /// optional whole-track standardization, reflect border padding, fixed-size segments with 10% linear fades,
    /// STFT -> ONNX -> iSTFT per segment.
    /// </summary>
    private static (float[] VocL, float[] VocR, string Provider) RunComplexPipeline(
        InferenceSession session,
        float[] inputL,
        float[] inputR,
        VocalSeparationModelSpec spec,
        string provider,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct)
    {
        int n = spec.FftSize;
        int hop = spec.HopSize;
        int bins = (n >> 1) + 1;
        double[] win = spec.UseHannWindow ? ComplexStft.PeriodicHann(n) : ComplexStft.OnesWindow(n);
        double scale = spec.NormalizedStft ? 1.0 / Math.Sqrt(n) : 1.0;
        double invScale = 1.0 / scale;

        int N = inputL.Length;
        float[] normL = inputL;
        float[] normR = inputR;
        double stdScale = 1.0;

        if (spec.StandardizeInput)
        {
            double mean = 0;
            for (int i = 0; i < N; i++) mean += 0.5 * (inputL[i] + inputR[i]);
            mean /= N;
            double sq = 0;
            for (int i = 0; i < N; i++)
            {
                double d = 0.5 * (inputL[i] + inputR[i]) - mean;
                sq += d * d;
            }
            double std = Math.Sqrt(sq / Math.Max(1, N - 1)) + 1e-8;
            normL = new float[N];
            normR = new float[N];
            for (int i = 0; i < N; i++)
            {
                normL[i] = (float)((inputL[i] - mean) / std);
                normR[i] = (float)((inputR[i] - mean) / std);
            }
            stdScale = std;
        }

        string inputName = session.InputMetadata.Keys.FirstOrDefault() ?? "mix_spec";
        string outputName = session.OutputMetadata.Keys.FirstOrDefault() ?? "stems_spec";
        var inMeta = session.InputMetadata[inputName];
        int T = inMeta.Dimensions.Length >= 4 && inMeta.Dimensions[3] > 0 ? inMeta.Dimensions[3] : spec.Frames;

        int L = spec.SegmentSamples;
        int step = Math.Max(1, (int)Math.Floor(L * spec.StepRatio));
        int border = L - step;
        bool wide = border > 0 && N > 2 * border;

        float[] xL, xR;
        if (wide)
        {
            int M = N + 2 * border;
            xL = new float[M];
            xR = new float[M];
            for (int i = 0; i < M; i++)
            {
                int idx = ComplexStft.ReflectIndex(i - border, N);
                xL[i] = normL[idx];
                xR[i] = normR[idx];
            }
        }
        else
        {
            xL = normL;
            xR = normR;
        }

        int totalLen = xL.Length;
        int fade = (int)Math.Floor(L * spec.FadeRatio);
        var starts = new List<int>();
        for (int s = 0; ; s += step)
        {
            starts.Add(s);
            if (s + L >= totalLen) break;
        }

        var accL = new double[totalLen];
        var accR = new double[totalLen];
        var wsum = new double[totalLen];

        int stftInputLen = Math.Max(L, (T - 1) * hop);
        var paddedL = new double[stftInputLen];
        var paddedR = new double[stftInputLen];
        var specInput = new float[4 * bins * T];
        var istftReL = new double[T * bins];
        var istftImL = new double[T * bins];
        var istftReR = new double[T * bins];
        var istftImR = new double[T * bins];
        var winEnv = ComplexStft.WindowEnvelope(T, n, hop, win);
        int planeSize = bins * T;
        int vocBase = 2 * (spec.VocalsSourceIndex * 2) * planeSize;

        for (int k = 0; k < starts.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            double frac = 0.04 + 0.90 * k / starts.Count;
            progress?.Report(new SeparationProgress(
                $"{spec.ShortLabel} 消原唱中 ({k + 1}/{starts.Count})…",
                frac,
                k + 1,
                starts.Count,
                provider));

            int start = starts[k];
            int len = Math.Min(L, totalLen - start);
            bool reflectTail = len > L / 2;

            Array.Clear(paddedL, 0, stftInputLen);
            Array.Clear(paddedR, 0, stftInputLen);
            for (int i = 0; i < L; i++)
            {
                if (i < len)
                {
                    paddedL[i] = xL[start + i];
                    paddedR[i] = xR[start + i];
                }
                else if (reflectTail)
                {
                    int rIdx = start + ComplexStft.ReflectIndex(i, len);
                    paddedL[i] = xL[rIdx];
                    paddedR[i] = xR[rIdx];
                }
            }

            var stftL = ComplexStft.Stft(paddedL, n, hop, win, center: true);
            var stftR = ComplexStft.Stft(paddedR, n, hop, win, center: true);

            // Pack [1, 4, F, T] in exact order: L_re, L_im, R_re, R_im.
            int offLRe = 0;
            int offLIm = planeSize;
            int offRRe = 2 * planeSize;
            int offRIm = 3 * planeSize;
            for (int f = 0; f < bins; f++)
            {
                int rowOut = f * T;
                for (int t = 0, src = f; t < T; t++, src += bins)
                {
                    specInput[offLRe + rowOut + t] = (float)(stftL.Re[src] * scale);
                    specInput[offLIm + rowOut + t] = (float)(stftL.Im[src] * scale);
                    specInput[offRRe + rowOut + t] = (float)(stftR.Re[src] * scale);
                    specInput[offRIm + rowOut + t] = (float)(stftR.Im[src] * scale);
                }
            }

            var inputTensor = new DenseTensor<float>(specInput, [1, 4, bins, T]);
            using var outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
            var outTensor = outputs.First(o => o.Name == outputName).AsTensor<float>();
            var outSpan = outTensor is DenseTensor<float> dt
                ? dt.Buffer.Span
                : outTensor.ToArray().AsSpan();

            // Extract vocals stem (L_re, L_im, R_re, R_im) into frame-major [T * bins].
            int bLRe = vocBase;
            int bLIm = vocBase + planeSize;
            int bRRe = vocBase + 2 * planeSize;
            int bRIm = vocBase + 3 * planeSize;
            for (int f = 0; f < bins; f++)
            {
                int rowIn = f * T;
                for (int t = 0, dst = f; t < T; t++, dst += bins)
                {
                    istftReL[dst] = outSpan[bLRe + rowIn + t] * invScale;
                    istftImL[dst] = outSpan[bLIm + rowIn + t] * invScale;
                    istftReR[dst] = outSpan[bRRe + rowIn + t] * invScale;
                    istftImR[dst] = outSpan[bRIm + rowIn + t] * invScale;
                }
            }

            var segVocL = ComplexStft.Istft(istftReL, istftImL, T, n, hop, win, winEnv, center: true, length: L);
            var segVocR = ComplexStft.Istft(istftReR, istftImR, T, n, hop, win, winEnv, center: true, length: L);

            for (int i = 0; i < len; i++)
            {
                double w = 1.0;
                if (k > 0 && fade > 1 && i < fade) w = i / (double)(fade - 1);
                if (k < starts.Count - 1 && fade > 1 && i >= L - fade) w = Math.Min(w, (L - 1 - i) / (double)(fade - 1));
                int dstIdx = start + i;
                wsum[dstIdx] += w;
                accL[dstIdx] += segVocL[i] * w;
                accR[dstIdx] += segVocR[i] * w;
            }
        }

        int unpadOffset = wide ? border : 0;
        var outL = new float[N];
        var outR = new float[N];
        for (int i = 0; i < N; i++)
        {
            int idx = unpadOffset + i;
            double ws = wsum[idx];
            if (ws > 0)
            {
                outL[i] = (float)(accL[idx] / ws * stdScale);
                outR[i] = (float)(accR[idx] / ws * stdScale);
            }
        }

        return (outL, outR, provider);
    }

    /// <summary>
    /// Runs the mono BS-RoFormer <c>dereverb-room</c> ONNX model on each stereo channel independently,
    /// splitting a vocal track into <c>DryStereo</c> (anechoic direct voice) and <c>RoomStereo</c>
    /// (<c>input - dry</c>, early reflections + reverberation tail).
    /// </summary>
    public static Task<DereverbResult> DereverbStereoAsync(
        float[] vocalsStereo,
        int sampleRate,
        string modelPath,
        IProgress<SeparationProgress>? progress = null,
        CancellationToken ct = default,
        bool? forceCpu = null)
    {
        return Task.Run(() => DereverbStereoCore(vocalsStereo, sampleRate, modelPath, progress, ct, forceCpu), ct);
    }

    private static DereverbResult DereverbStereoCore(
        float[] vocalsStereo,
        int sampleRate,
        string modelPath,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct,
        bool? forceCpu)
    {
        var sw = Stopwatch.StartNew();
        var spec = VocalModelCatalog.DereverbRoom;
        if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到去混响模型文件。", modelPath);

        int origFrames = vocalsStereo.Length / 2;
        if (origFrames == 0)
            return new DereverbResult([], [], "None", TimeSpan.Zero);

        var origL = new float[origFrames];
        var origR = new float[origFrames];
        for (int i = 0; i < origFrames; i++)
        {
            origL[i] = vocalsStereo[i * 2];
            origR[i] = vocalsStereo[i * 2 + 1];
        }
        ct.ThrowIfCancellationRequested();

        float[] procL = sampleRate == spec.SampleRate ? origL : ComplexStft.ZeroPhaseResample(origL, sampleRate, spec.SampleRate);
        float[] procR = sampleRate == spec.SampleRate ? origR : ComplexStft.ZeroPhaseResample(origR, sampleRate, spec.SampleRate);
        ct.ThrowIfCancellationRequested();

        bool tryGpu = forceCpu.HasValue ? !forceCpu.Value : spec.PreferGpu;
        (float[] dryL44, float[] dryR44, string provider) = RunMonoDereverbWithFallback(procL, procR, spec, modelPath, tryGpu, progress, ct);

        float[] dryL = sampleRate == spec.SampleRate ? dryL44 : ComplexStft.ZeroPhaseResample(dryL44, spec.SampleRate, sampleRate, exactLength: origFrames);
        float[] dryR = sampleRate == spec.SampleRate ? dryR44 : ComplexStft.ZeroPhaseResample(dryR44, spec.SampleRate, sampleRate, exactLength: origFrames);

        var dryStereo = new float[origFrames * 2];
        var roomStereo = new float[origFrames * 2];
        for (int i = 0; i < origFrames; i++)
        {
            dryStereo[i * 2] = dryL[i];
            dryStereo[i * 2 + 1] = dryR[i];
            roomStereo[i * 2] = origL[i] - dryL[i];
            roomStereo[i * 2 + 1] = origR[i] - dryR[i];
        }

        sw.Stop();
        progress?.Report(new SeparationProgress("提取空间指纹完成", 1.0, 1, 1, provider));
        return new DereverbResult(dryStereo, roomStereo, provider, sw.Elapsed);
    }

    private static (float[] DryL, float[] DryR, string Provider) RunMonoDereverbWithFallback(
        float[] procL,
        float[] procR,
        VocalSeparationModelSpec spec,
        string modelPath,
        bool tryGpu,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct)
    {
        if (tryGpu)
        {
            try
            {
                using var session = CreateSession(modelPath, useDirectMl: true);
                return RunMonoComplexChannels(session, procL, procR, spec, "GPU (DirectML)", progress, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                progress?.Report(new SeparationProgress("切换 CPU 模式…", 0.05, 0, 1, "CPU"));
            }
        }

        using var cpuSession = CreateSession(modelPath, useDirectMl: false);
        return RunMonoComplexChannels(cpuSession, procL, procR, spec, "CPU", progress, ct);
    }

    /// <summary>Runs a mono complex-spectrogram model (<c>[1, 2, F, T] -> [1, 2, F, T]</c>) on L and R channels independently.</summary>
    private static (float[] OutL, float[] OutR, string Provider) RunMonoComplexChannels(
        InferenceSession session,
        float[] inputL,
        float[] inputR,
        VocalSeparationModelSpec spec,
        string provider,
        IProgress<SeparationProgress>? progress,
        CancellationToken ct)
    {
        int n = spec.FftSize;
        int hop = spec.HopSize;
        int bins = (n >> 1) + 1;
        double[] win = spec.UseHannWindow ? ComplexStft.PeriodicHann(n) : ComplexStft.OnesWindow(n);

        string inputName = session.InputMetadata.Keys.FirstOrDefault() ?? "mix_spec";
        string outputName = session.OutputMetadata.Keys.FirstOrDefault() ?? "stems_spec";
        var inMeta = session.InputMetadata[inputName];
        int T = inMeta.Dimensions.Length >= 4 && inMeta.Dimensions[3] > 0 ? inMeta.Dimensions[3] : spec.Frames;

        int N = inputL.Length;
        int L = spec.SegmentSamples;
        int step = Math.Max(1, (int)Math.Floor(L * spec.StepRatio));
        int border = L - step;
        bool wide = border > 0 && N > 2 * border;

        float[] PadTrack(float[] src)
        {
            if (!wide) return src;
            var x = new float[N + 2 * border];
            for (int i = 0; i < x.Length; i++) x[i] = src[ComplexStft.ReflectIndex(i - border, N)];
            return x;
        }

        float[][] tracks = [PadTrack(inputL), PadTrack(inputR)];
        int totalLen = tracks[0].Length;
        int fade = (int)Math.Floor(L * spec.FadeRatio);
        var starts = new List<int>();
        for (int s = 0; ; s += step)
        {
            starts.Add(s);
            if (s + L >= totalLen) break;
        }

        int totalSteps = starts.Count * 2;
        int doneSteps = 0;
        int stftInputLen = Math.Max(L, (T - 1) * hop);
        var padded = new double[stftInputLen];
        var specInput = new float[2 * bins * T];
        var istftRe = new double[T * bins];
        var istftIm = new double[T * bins];
        var winEnv = ComplexStft.WindowEnvelope(T, n, hop, win);
        int planeSize = bins * T;

        float[][] results = new float[2][];
        for (int ch = 0; ch < 2; ch++)
        {
            var x = tracks[ch];
            var acc = new double[totalLen];
            var wsum = new double[totalLen];

            for (int k = 0; k < starts.Count; k++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new SeparationProgress(
                    $"分析现场空间 ({doneSteps + 1}/{totalSteps})…",
                    0.05 + 0.90 * doneSteps / totalSteps,
                    doneSteps + 1,
                    totalSteps,
                    provider));

                int start = starts[k];
                int len = Math.Min(L, totalLen - start);
                bool reflectTail = len > L / 2;

                Array.Clear(padded, 0, stftInputLen);
                for (int i = 0; i < L; i++)
                {
                    if (i < len) padded[i] = x[start + i];
                    else if (reflectTail) padded[i] = x[start + ComplexStft.ReflectIndex(i, len)];
                }

                var stft = ComplexStft.Stft(padded, n, hop, win, center: true);
                for (int f = 0; f < bins; f++)
                {
                    int rowOut = f * T;
                    for (int t = 0, src = f; t < T; t++, src += bins)
                    {
                        specInput[rowOut + t] = (float)stft.Re[src];
                        specInput[planeSize + rowOut + t] = (float)stft.Im[src];
                    }
                }

                var inputTensor = new DenseTensor<float>(specInput, [1, 2, bins, T]);
                using var outputs = session.Run([NamedOnnxValue.CreateFromTensor(inputName, inputTensor)]);
                var outTensor = outputs.First(o => o.Name == outputName).AsTensor<float>();
                var outSpan = outTensor is DenseTensor<float> dt
                    ? dt.Buffer.Span
                    : outTensor.ToArray().AsSpan();

                for (int f = 0; f < bins; f++)
                {
                    int rowIn = f * T;
                    for (int t = 0, dst = f; t < T; t++, dst += bins)
                    {
                        istftRe[dst] = outSpan[rowIn + t];
                        istftIm[dst] = outSpan[planeSize + rowIn + t];
                    }
                }

                var segDry = ComplexStft.Istft(istftRe, istftIm, T, n, hop, win, winEnv, center: true, length: L);
                for (int i = 0; i < len; i++)
                {
                    double w = 1.0;
                    if (k > 0 && fade > 1 && i < fade) w = i / (double)(fade - 1);
                    if (k < starts.Count - 1 && fade > 1 && i >= L - fade) w = Math.Min(w, (L - 1 - i) / (double)(fade - 1));
                    int dstIdx = start + i;
                    wsum[dstIdx] += w;
                    acc[dstIdx] += segDry[i] * w;
                }
                doneSteps++;
            }

            int unpadOffset = wide ? border : 0;
            var outCh = new float[N];
            for (int i = 0; i < N; i++)
            {
                double ws = wsum[unpadOffset + i];
                if (ws > 0) outCh[i] = (float)(acc[unpadOffset + i] / ws);
            }
            results[ch] = outCh;
        }

        return (results[0], results[1], provider);
    }
}

public sealed record DereverbResult(
    float[] DryStereo,
    float[] RoomStereo,
    string ExecutionProvider,
    TimeSpan Elapsed);
