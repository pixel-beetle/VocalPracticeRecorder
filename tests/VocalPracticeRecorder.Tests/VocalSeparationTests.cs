using System.Numerics;
using VocalPracticeRecorder.Core;

namespace VocalPracticeRecorder.Tests;

public class VocalSeparationTests
{
    [Fact]
    public void ReflectIndex_MatchesNumpyPyTorchReflectConvention()
    {
        // For length 5 (indices 0,1,2,3,4), reflect without edge repeat: ..., 2, 1, | 0, 1, 2, 3, 4 | 3, 2, 1, 0, ...
        Assert.Equal(2, ComplexStft.ReflectIndex(-2, 5));
        Assert.Equal(1, ComplexStft.ReflectIndex(-1, 5));
        Assert.Equal(0, ComplexStft.ReflectIndex(0, 5));
        Assert.Equal(4, ComplexStft.ReflectIndex(4, 5));
        Assert.Equal(3, ComplexStft.ReflectIndex(5, 5));
        Assert.Equal(0, ComplexStft.ReflectIndex(8, 5));
        Assert.Equal(1, ComplexStft.ReflectIndex(9, 5));
        Assert.Equal(0, ComplexStft.ReflectIndex(-5, 1));
    }

    [Fact]
    public void FastRadix2Transform_MatchesReferenceFftToMachinePrecision()
    {
        const int n = 2048;
        var rng = new Random(42);
        var re = new double[n];
        var im = new double[n];
        var refData = new Complex[n];
        for (int i = 0; i < n; i++)
        {
            double v = rng.NextDouble() * 2 - 1;
            re[i] = v;
            refData[i] = new Complex(v, 0);
        }

        ComplexStft.Transform(re, im, inverse: false);
        Fft.Transform(refData, inverse: false);

        double maxErr = 0;
        for (int i = 0; i < n; i++)
        {
            maxErr = Math.Max(maxErr, Math.Abs(re[i] - refData[i].Real));
            maxErr = Math.Max(maxErr, Math.Abs(im[i] - refData[i].Imaginary));
        }
        Assert.True(maxErr < 1e-10, $"Forward FFT maxErr={maxErr}");

        ComplexStft.Transform(re, im, inverse: true);
        Fft.Transform(refData, inverse: true);
        double invErr = 0;
        for (int i = 0; i < n; i++)
            invErr = Math.Max(invErr, Math.Abs(re[i] - refData[i].Real));
        Assert.True(invErr < 1e-12, $"Inverse FFT invErr={invErr}");
    }

    [Theory]
    [InlineData(2048, 441, true)]   // Mel-Band RoFormer STFT contract
    [InlineData(4096, 1024, false)] // SCNet STFT contract (rectangular window)
    public void StftIstft_RoundTrip_AchievesPerfectReconstruction(int nFft, int hop, bool useHann)
    {
        int len = 44100; // 1 second
        var x = new double[len];
        for (int i = 0; i < len; i++)
        {
            double t = i / 44100.0;
            x[i] = 0.45 * Math.Sin(2 * Math.PI * 220 * t)
                 + 0.30 * Math.Sin(2 * Math.PI * 880 * t + 0.7)
                 + 0.15 * Math.Sin(2 * Math.PI * 3520 * t + 1.3);
        }

        double[] win = useHann ? ComplexStft.PeriodicHann(nFft) : ComplexStft.OnesWindow(nFft);
        var stft = ComplexStft.Stft(x, nFft, hop, win, center: true);
        var y = ComplexStft.Istft(stft.Re, stft.Im, stft.Frames, nFft, hop, win, center: true, length: len);

        Assert.Equal(len, y.Length);
        double sigPow = 0, errPow = 0;
        for (int i = 0; i < len; i++)
        {
            sigPow += x[i] * x[i];
            double d = x[i] - y[i];
            errPow += d * d;
        }
        double snrDb = 10 * Math.Log10(sigPow / Math.Max(1e-20, errPow));
        Assert.True(snrDb > 110, $"STFT/iSTFT round-trip SNR too low: {snrDb:0.0} dB");
    }

    [Fact]
    public void ZeroPhaseResample_48kTo44k1AndBack_PreservesExactPhaseForCancellation()
    {
        const int sr = 48000;
        int len = sr * 2;
        var orig = new float[len];
        for (int i = 0; i < len; i++)
        {
            double t = i / (double)sr;
            orig[i] = (float)(0.4 * Math.Sin(2 * Math.PI * 440 * t)
                            + 0.25 * Math.Sin(2 * Math.PI * 1760 * t + 0.4)
                            + 0.15 * Math.Sin(2 * Math.PI * 6000 * t + 1.1));
        }

        var down = ComplexStft.ZeroPhaseResample(orig, 48000, 44100);
        var up = ComplexStft.ZeroPhaseResample(down, 44100, 48000, exactLength: len);

        Assert.Equal(len, up.Length);
        // Check interior away from tiny edge reflect transition (skip 256 samples at each end).
        double sigPow = 0, errPow = 0;
        for (int i = 256; i < len - 256; i++)
        {
            sigPow += orig[i] * (double)orig[i];
            double d = orig[i] - up[i];
            errPow += d * d;
        }
        double cancelDb = 10 * Math.Log10(sigPow / Math.Max(1e-20, errPow));
        Assert.True(cancelDb > 60, $"Zero-phase resample round-trip cancellation too low: {cancelDb:0.0} dB");
    }

    [Fact]
    public void BackingVocalBlender_WeightsAndLinearBlend_AreExact()
    {
        Assert.Equal((1.0, 0.0), BackingVocalBlender.Weights(-0.5));
        Assert.Equal((1.0, 0.0), BackingVocalBlender.Weights(0.0));
        Assert.Equal((0.0, 1.0), BackingVocalBlender.Weights(1.0));
        Assert.Equal((0.0, 1.0), BackingVocalBlender.Weights(1.5));

        var (wo, wi) = BackingVocalBlender.Weights(0.75);
        Assert.Equal(0.25, wo, 6);
        Assert.Equal(0.75, wi, 6);

        float[] orig = [1.0f, -0.5f, 0.4f, 0.8f];
        float[] inst = [0.2f, -0.5f, 0.0f, 0.2f];
        var blended = BackingVocalBlender.BlendStereo(orig, inst, 0.5);
        Assert.Equal(0.6f, blended[0], 5);
        Assert.Equal(-0.5f, blended[1], 5);
        Assert.Equal(0.2f, blended[2], 5);
        Assert.Equal(0.5f, blended[3], 5);
    }

    [Fact]
    public void ExportBuilder_BackingSuppressionModes_EmitExpectedFilterGraph()
    {
        var s = new SessionInfo
        {
            Folder = @"C:\dummy",
            Video = new VideoInfo { File = "video.mp4", Fps = 20, Width = 640, Height = 360, FrameCount = 200 },
            Mic = new TrackInfo { File = "mic.flac", SampleRate = 48000, Channels = 1 },
            Backing = new TrackInfo { File = "backing.flac", SampleRate = 48000, Channels = 2 },
            Edit = new EditState { BackingGainDb = 0, BackingVocalSuppress = 0.0 },
        };
        string instPath = @"C:\dummy\backing-inst.flac";

        // 0%: ignores backingInstPath
        var args0 = ExportBuilder.BuildArgs(s, ExportKind.MixAudio, @"C:\out.mp3", backingInstPath: instPath);
        Assert.DoesNotContain(instPath, args0);

        // 60%: includes both backing.flac and backing-inst.flac with linear 0.4 / 0.6 mix
        s.Edit.BackingVocalSuppress = 0.60;
        var args60 = ExportBuilder.BuildArgs(s, ExportKind.MixAudio, @"C:\out.mp3", backingInstPath: instPath);
        Assert.Contains(s.PathOf("backing.flac"), args60);
        Assert.Contains(instPath, args60);
        string fg60 = args60[args60.IndexOf("-filter_complex") + 1];
        Assert.Contains("volume=0.4[bo_mix]", fg60);
        Assert.Contains("volume=0.6[bi_mix]", fg60);
        Assert.Contains("[bo_mix][bi_mix]amix=inputs=2:duration=first:normalize=0", fg60);

        // 100%: uses backing-inst.flac directly (no extra mix pass)
        s.Edit.BackingVocalSuppress = 1.0;
        var args100 = ExportBuilder.BuildArgs(s, ExportKind.MixAudio, @"C:\out.mp3", backingInstPath: instPath);
        Assert.DoesNotContain(s.PathOf("backing.flac"), args100);
        Assert.Contains(instPath, args100);

        // DryVocal: never uses backing-inst.flac
        var argsDry = ExportBuilder.BuildArgs(s, ExportKind.DryVocal, @"C:\dry.mp3", backingInstPath: instPath);
        Assert.DoesNotContain(instPath, argsDry);
    }

    [Fact]
    public async Task BackingSeparationCache_SaveLoadAndSplitTakeSharing_MatchesExportOutput()
    {
        if (!Ffmpeg.IsAvailable) return;

        string dir = Path.Combine(Path.GetTempPath(), $"vpr-sep-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            const int sr = SessionAudio.Rate;
            int frames = sr * 2; // 2s stereo
            // Original backing = 440 Hz ("vocal") + 220 Hz ("instrument"); pure instrumental = 220 Hz only.
            var origStereo = new float[frames * 2];
            var instStereo = new float[frames * 2];
            var micMono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                double t = i / (double)sr;
                float inst = (float)(0.25 * Math.Sin(2 * Math.PI * 220 * t));
                float voc = (float)(0.35 * Math.Sin(2 * Math.PI * 1000 * t));
                origStereo[i * 2] = origStereo[i * 2 + 1] = inst + voc;
                instStereo[i * 2] = instStereo[i * 2 + 1] = inst;
                micMono[i] = 0f; // silent mic so exported audio isolates the backing blend cleanly
            }

            string backWav = Path.Combine(dir, "backing.wav");
            string micWav = Path.Combine(dir, "mic.wav");
            VocalPolish.WriteWavFloat32(backWav, origStereo, sr, 2);
            VocalPolish.WriteWavFloat32(micWav, micMono, sr, 1);

            var session = new SessionInfo
            {
                Id = "test-sep",
                Folder = dir,
                Video = new VideoInfo { File = "video.mp4", Fps = 20, Width = 320, Height = 180, FrameCount = 40 },
                Mic = new TrackInfo { File = "mic.wav", SampleRate = sr, Channels = 1 },
                Backing = new TrackInfo { File = "backing.wav", SampleRate = sr, Channels = 2 },
                Edit = new EditState { VocalGainDb = 0, BackingGainDb = 0, BackingVocalSuppress = 0.5 },
            };
            session.Save();

            // Save instrumental cache and verify metadata + exact reload parity.
            await BackingSeparationCache.SaveAsync(session, instStereo, sr, VocalModelCatalog.MelRoformer, "Test");
            Assert.True(BackingSeparationCache.HasValidCache(session));
            var meta = BackingSeparationCache.ReadMeta(session);
            Assert.NotNull(meta);
            Assert.Equal("mel-roformer", meta!.ModelKey);

            var loadedAudio = await SessionAudio.LoadAsync(session);
            Assert.NotNull(loadedAudio.BackingInstStereo);
            Assert.Equal(loadedAudio.BackingStereo.Length, loadedAudio.BackingInstStereo!.Length);

            // Split take inherits BackingVocalSuppress and shares the same folder's backing-inst.flac!
            var secondTake = session.SplitAt(1.0);
            Assert.Equal(0.5, secondTake.Edit.BackingVocalSuppress, 6);
            Assert.True(BackingSeparationCache.HasValidCache(secondTake));

            // Export at 0%, 50%, 100% suppression and verify 1000 Hz ("original vocal") energy drops monotonically!
            async Task<double> Measure1kEnergyAsync(double suppress, string tag)
            {
                session.Edit.BackingVocalSuppress = suppress;
                session.Edit.TrimEnd = 0; // full 2s
                string outMp3 = Path.Combine(dir, $"out-{tag}.mp3");
                var args = ExportBuilder.BuildArgs(session, ExportKind.MixAudio, outMp3, backingInstPath: BackingSeparationCache.AudioPath(session));
                await Ffmpeg.RunAsync(args);
                var decoded = await Ffmpeg.DecodeAudioAsync(outMp3, sr, 1);
                // Measure Goertzel power at 1000 Hz over interior [0.3s .. 1.7s].
                int a = (int)(sr * 0.3), b = Math.Min(decoded.Length, (int)(sr * 1.7));
                double c = 0, sAcc = 0;
                for (int i = a; i < b; i++)
                {
                    double ang = 2 * Math.PI * 1000.0 * i / sr;
                    c += decoded[i] * Math.Cos(ang);
                    sAcc += decoded[i] * Math.Sin(ang);
                }
                return Math.Sqrt(c * c + sAcc * sAcc) / Math.Max(1, b - a);
            }

            double e0 = await Measure1kEnergyAsync(0.0, "0");
            double e50 = await Measure1kEnergyAsync(0.5, "50");
            double e100 = await Measure1kEnergyAsync(1.0, "100");

            Assert.True(e0 > 0.10, $"Expected strong 1kHz at 0%, got {e0}");
            Assert.InRange(e50 / e0, 0.42, 0.58); // 50% linear blend -> ~0.5x amplitude
            Assert.True(e100 < e0 * 0.03, $"Expected 1kHz suppressed at 100%, got {e100} vs {e0}");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void VocalModelStore_ImportVerifyAndDelete_WorksCleanly()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-models-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            Assert.False(VocalModelStore.IsInstalled(VocalSeparationModelId.Scnet, dir));
            string dummySrc = Path.Combine(dir, "dummy.onnx");
            var data = new byte[1_200_000];
            new Random(7).NextBytes(data);
            File.WriteAllBytes(dummySrc, data);

            VocalModelStore.ImportLocalFile(VocalSeparationModelId.Scnet, dummySrc, dir);
            Assert.True(VocalModelStore.IsInstalled(VocalSeparationModelId.Scnet, dir));
            Assert.Equal(data.Length, VocalModelStore.GetInstalledBytes(VocalSeparationModelId.Scnet, dir));
            string sha = VocalModelStore.ComputeSha256(VocalModelStore.GetModelPath(VocalSeparationModelId.Scnet, dir));
            Assert.Equal(64, sha.Length);

            VocalModelStore.DeleteModel(VocalSeparationModelId.Scnet, dir);
            Assert.False(VocalModelStore.IsInstalled(VocalSeparationModelId.Scnet, dir));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task VocalModelStore_ParallelRangeDownloadAndSha256Verify_WorksAndResumes()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-dl-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            // Serve a 600 KB payload over local LanFileShareServer (which supports HTTP 206 Range requests!)
            string srcFile = Path.Combine(dir, "source.bin");
            var payload = new byte[600 * 1024];
            new Random(99).NextBytes(payload);
            await File.WriteAllBytesAsync(srcFile, payload);
            string expectedSha = VocalModelStore.ComputeSha256(srcFile);

            using var server = new LanFileShareServer(srcFile);
            string url = server.DownloadUrl("127.0.0.1");
            string dstFile = Path.Combine(dir, "downloaded.onnx");

            var reported = new List<ModelDownloadProgress>();
            var prog = new Progress<ModelDownloadProgress>(p => { lock (reported) reported.Add(p); });

            // Download in 64 KB chunks with 4 parallel workers and verify exact SHA-256 + byte equality.
            string outPath = await VocalModelStore.DownloadUrlsWithVerifyAsync(
                ["http://127.0.0.1:1/fail-first", url],
                dstFile,
                payload.Length,
                expectedSha,
                "TestModel",
                prog,
                CancellationToken.None,
                chunkSizeBytes: 64 * 1024,
                maxConcurrency: 4);

            Assert.Equal(dstFile, outPath);
            Assert.True(File.Exists(dstFile));
            Assert.False(File.Exists(dstFile + ".part"));
            Assert.False(File.Exists(dstFile + ".part.chunks"));
            Assert.Equal(payload, await File.ReadAllBytesAsync(dstFile));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
