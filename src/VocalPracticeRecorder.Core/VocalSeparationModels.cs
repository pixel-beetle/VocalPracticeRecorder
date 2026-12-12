using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace VocalPracticeRecorder.Core;

public enum VocalSeparationModelId
{
    /// <summary>Mel-Band RoFormer (Kimberley Jensen, FP16 ONNX, 443 MB, MIT) — MVSEP SOTA vocals separation.</summary>
    MelRoformer,
    /// <summary>SCNet (ICASSP 2024, compact INT8->FP32 ONNX, 13 MB, MIT) — lightweight fast model for CPU/integrated GPU.</summary>
    Scnet,
    /// <summary>anvuew BS-RoFormer room de-reverb (FP16 ONNX, 58 MB, GPL-3.0 on-demand) — extracts dry voice vs venue room reverb.</summary>
    DereverbRoom,
}

public sealed record VocalSeparationModelSpec(
    VocalSeparationModelId Id,
    string Key,
    string DisplayName,
    string ShortLabel,
    string FileName,
    long ExpectedBytes,
    string Sha256,
    string[] DownloadUrls,
    int SampleRate,
    int FftSize,
    int HopSize,
    bool UseHannWindow,
    bool NormalizedStft,
    bool StandardizeInput,
    int SegmentSamples,
    int Frames,
    double StepRatio,
    double FadeRatio,
    int VocalsSourceIndex,
    int TotalSources,
    bool PreferGpu)
{
    public string SizeLabel => ExpectedBytes >= 100L * 1024 * 1024
        ? $"{ExpectedBytes / (1024.0 * 1024.0):0} MB"
        : $"{ExpectedBytes / (1024.0 * 1024.0):0.0} MB";
}

public readonly record struct ModelDownloadProgress(long BytesReceived, long TotalBytes, string SourceLabel)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)BytesReceived / TotalBytes, 0, 1) : 0;
}

/// <summary>
/// Registry and local disk cache for MIT-licensed ONNX vocal separation models.
/// Supports resumable downloads, automatic hf-mirror.com fallback, SHA-256 verification, and local file import.
/// </summary>
public static class VocalModelCatalog
{
    public static readonly VocalSeparationModelSpec MelRoformer = new(
        Id: VocalSeparationModelId.MelRoformer,
        Key: "mel-roformer",
        DisplayName: "Mel-Band RoFormer（高音质 · 443 MB · 推荐独显）",
        ShortLabel: "Mel-RoFormer",
        FileName: "mel-roformer.fp16.onnx",
        ExpectedBytes: 464_050_097,
        Sha256: "adcbbb826f12453fbb86652b503242d565a9c81cdef1bca2fe0e54752eba91ef",
        DownloadUrls:
        [
            "https://huggingface.co/audiojs/mel-roformer/resolve/c1aba02c00a0bee852d6754fe6ede8164f90a4b3/mel-roformer.fp16.onnx",
            "https://hf-mirror.com/audiojs/mel-roformer/resolve/c1aba02c00a0bee852d6754fe6ede8164f90a4b3/mel-roformer.fp16.onnx",
            "https://huggingface.co/phuongnse/mel-roformer-kim-onnx/resolve/main/mel-roformer.fp16.onnx",
        ],
        SampleRate: 44100,
        FftSize: 2048,
        HopSize: 441,
        UseHannWindow: true,
        NormalizedStft: false,
        StandardizeInput: false,
        SegmentSamples: 352_800,
        Frames: 801,
        StepRatio: 0.5,
        FadeRatio: 0.1,
        VocalsSourceIndex: 0,
        TotalSources: 1,
        PreferGpu: true);

    public static readonly VocalSeparationModelSpec Scnet = new(
        Id: VocalSeparationModelId.Scnet,
        Key: "scnet",
        DisplayName: "SCNet 轻量版（13 MB · 无独显/轻薄本友好）",
        ShortLabel: "SCNet 轻量",
        FileName: "scnet.int8.onnx",
        ExpectedBytes: 12_900_277,
        Sha256: "98228931494151762a1c4ab1ec7899a894b1f81fd4a509921a9d2f9bacc50845",
        DownloadUrls:
        [
            "https://huggingface.co/audiojs/scnet/resolve/e71bcdb42bce1d62b7fae25ba90fcbcf90f73f46/scnet.int8.onnx",
            "https://hf-mirror.com/audiojs/scnet/resolve/e71bcdb42bce1d62b7fae25ba90fcbcf90f73f46/scnet.int8.onnx",
        ],
        SampleRate: 44100,
        FftSize: 4096,
        HopSize: 1024,
        UseHannWindow: false,
        NormalizedStft: true,
        StandardizeInput: true,
        SegmentSamples: 485_100,
        Frames: 476,
        StepRatio: 0.5, // 2x faster on CPU (faster than real-time) with <= 0.07 dB SDR diff vs 0.25
        FadeRatio: 0.1,
        VocalsSourceIndex: 3, // drums=0, bass=1, other=2, vocals=3
        TotalSources: 4,
        PreferGpu: false); // Dual-path LSTMs run fast & reliably on CPU (verified against GPU)

    public static readonly VocalSeparationModelSpec DereverbRoom = new(
        Id: VocalSeparationModelId.DereverbRoom,
        Key: "dereverb-room",
        DisplayName: "Dereverb-Room 空间克隆（58 MB · 自动提取原唱现场混响）",
        ShortLabel: "Dereverb-Room",
        FileName: "dereverb-room.fp16.onnx",
        ExpectedBytes: 60_241_089,
        Sha256: "99797e086a71d1cb57d50f3b5be93dcb7c89c49d1537c60487a488a24aaee9ee",
        DownloadUrls:
        [
            "https://huggingface.co/audiojs/dereverb-room/resolve/b4c2d14da9f2199099656195b06fd8253fd16e1d/dereverb-room.fp16.onnx",
            "https://hf-mirror.com/audiojs/dereverb-room/resolve/b4c2d14da9f2199099656195b06fd8253fd16e1d/dereverb-room.fp16.onnx",
        ],
        SampleRate: 44100,
        FftSize: 2048,
        HopSize: 512,
        UseHannWindow: true,
        NormalizedStft: false,
        StandardizeInput: false,
        SegmentSamples: 384_000,
        Frames: 751,
        StepRatio: 0.5,
        FadeRatio: 0.1,
        VocalsSourceIndex: 0,
        TotalSources: 1,
        PreferGpu: true);

    /// <summary>Backing-track vocal separation models shown in the separation preset selector.</summary>
    public static readonly VocalSeparationModelSpec[] All = [MelRoformer, Scnet];

    public static VocalSeparationModelSpec Get(VocalSeparationModelId id) => id switch
    {
        VocalSeparationModelId.Scnet => Scnet,
        VocalSeparationModelId.DereverbRoom => DereverbRoom,
        _ => MelRoformer,
    };

    public static VocalSeparationModelSpec? TryParseKey(string? key) => key switch
    {
        "mel-roformer" => MelRoformer,
        "scnet" => Scnet,
        "dereverb-room" => DereverbRoom,
        _ => null,
    };
}

public static class VocalModelStore
{
    public static string DefaultModelsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VocalPracticeRecorder",
        "Models");

    public static string GetModelPath(VocalSeparationModelId id, string? modelsDir = null)
    {
        var spec = VocalModelCatalog.Get(id);
        return Path.Combine(modelsDir ?? DefaultModelsDir, spec.FileName);
    }

    public static bool IsInstalled(VocalSeparationModelId id, string? modelsDir = null)
    {
        var path = GetModelPath(id, modelsDir);
        if (!File.Exists(path)) return false;
        try
        {
            // Must be non-trivial size (at least 1 MB) to avoid broken empty stubs.
            return new FileInfo(path).Length >= 1_000_000;
        }
        catch { return false; }
    }

    public static long GetInstalledBytes(VocalSeparationModelId id, string? modelsDir = null)
    {
        var path = GetModelPath(id, modelsDir);
        if (!File.Exists(path)) return 0;
        try { return new FileInfo(path).Length; } catch { return 0; }
    }

    public static string ComputeSha256(string path, CancellationToken ct = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 256);
        var buf = new byte[1024 * 256];
        int read;
        while ((read = fs.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buf, 0, read);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static void ImportLocalFile(VocalSeparationModelId id, string sourcePath, string? modelsDir = null)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("找不到所选模型文件。", sourcePath);
        long len = new FileInfo(sourcePath).Length;
        if (len < 1_000_000) throw new InvalidDataException("文件过小，不是有效的 ONNX 音频分离模型。");

        var dst = GetModelPath(id, modelsDir);
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        var tmp = dst + $".import.{Environment.ProcessId}.tmp";
        try
        {
            File.Copy(sourcePath, tmp, overwrite: true);
            File.Move(tmp, dst, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public static void DeleteModel(VocalSeparationModelId id, string? modelsDir = null)
    {
        var path = GetModelPath(id, modelsDir);
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        try { if (File.Exists(path + ".part")) File.Delete(path + ".part"); } catch { }
        try { if (File.Exists(path + ".part.chunks")) File.Delete(path + ".part.chunks"); } catch { }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxConnectionsPerServer = 8,
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VocalPracticeRecorder/0.7");
        return client;
    }

    /// <summary>
    /// Downloads the model into <paramref name="modelsDir"/> with multi-stream resumable HTTP Range chunks,
    /// automatic mirror fallback (Hugging Face -> hf-mirror.com), SHA-256 verification, and atomic rename.
    /// </summary>
    public static async Task<string> EnsureDownloadedAsync(
        VocalSeparationModelId id,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default,
        string? modelsDir = null)
    {
        var spec = VocalModelCatalog.Get(id);
        string finalPath = GetModelPath(id, modelsDir);
        if (IsInstalled(id, modelsDir)) return finalPath;

        return await DownloadUrlsWithVerifyAsync(
            spec.DownloadUrls,
            finalPath,
            spec.ExpectedBytes,
            spec.Sha256,
            spec.ShortLabel,
            progress,
            ct).ConfigureAwait(false);
    }

    public static async Task<string> DownloadUrlsWithVerifyAsync(
        string[] urls,
        string finalPath,
        long expectedBytes,
        string expectedSha256,
        string displayLabel,
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken ct = default,
        int chunkSizeBytes = 4 * 1024 * 1024,
        int maxConcurrency = 6)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        string partPath = finalPath + ".part";
        string chunksPath = partPath + ".chunks";
        var errors = new List<string>();

        using var http = CreateHttpClient();
        for (int attempt = 0; attempt < 2; attempt++)
        {
            foreach (var url in urls)
            {
                ct.ThrowIfCancellationRequested();
                string hostLabel = url.Contains("hf-mirror", StringComparison.OrdinalIgnoreCase) ? "国内镜像" : "Hugging Face";
                try
                {
                    await DownloadOneAsync(http, url, hostLabel, partPath, chunksPath, expectedBytes, chunkSizeBytes, maxConcurrency, progress, ct).ConfigureAwait(false);
                    string actualSha = await Task.Run(() => ComputeSha256(partPath, ct), ct).ConfigureAwait(false);
                    if (!actualSha.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(partPath);
                        TryDelete(chunksPath);
                        throw new InvalidDataException("模型校验失败（SHA-256 不匹配，可能下载不完整）");
                    }
                    TryDelete(chunksPath);
                    File.Move(partPath, finalPath, overwrite: true);
                    return finalPath;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    errors.Add($"{hostLabel}: {ex.Message}");
                }
            }
            if (attempt == 0 && File.Exists(partPath))
            {
                TryDelete(partPath);
                TryDelete(chunksPath);
            }
            else
            {
                break;
            }
        }

        throw new InvalidOperationException(
            $"下载 {displayLabel} 失败，请检查网络或在「设置 → 伴奏消原唱」中手动导入本地 .onnx 文件。\n" +
            string.Join("\n", errors.Take(3)));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static async Task DownloadOneAsync(
        HttpClient http,
        string url,
        string sourceLabel,
        string partPath,
        string chunksPath,
        long expectedBytes,
        int chunkSizeBytes,
        int maxConcurrency,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        // Probe Range support and resolve exact final redirect URL + content length with a 1-byte Range request.
        long totalLength = expectedBytes;
        bool supportsRanges = false;
        Uri resolvedUri = new(url);

        using (var probeReq = new HttpRequestMessage(HttpMethod.Get, url))
        {
            probeReq.Headers.Range = new RangeHeaderValue(0, 0);
            using var probeResp = await http.SendAsync(probeReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (probeResp.StatusCode == HttpStatusCode.PartialContent && probeResp.Content.Headers.ContentRange?.Length is { } crLen && crLen > 0)
            {
                supportsRanges = true;
                totalLength = crLen;
                if (probeResp.RequestMessage?.RequestUri != null) resolvedUri = probeResp.RequestMessage.RequestUri;
            }
            else if (probeResp.IsSuccessStatusCode)
            {
                totalLength = probeResp.Content.Headers.ContentLength ?? expectedBytes;
                TryDelete(chunksPath);
                await StreamToFileAsync(probeResp, partPath, 0, totalLength, sourceLabel, progress, ct).ConfigureAwait(false);
                return;
            }
            else
            {
                probeResp.EnsureSuccessStatusCode();
            }
        }

        // For small files (<= 1 chunk) or no range support, single stream is simpler and avoids overhead.
        if (!supportsRanges || totalLength <= chunkSizeBytes || maxConcurrency <= 1)
        {
            TryDelete(chunksPath);
            await DownloadSingleStreamAsync(http, url, sourceLabel, partPath, totalLength, progress, ct).ConfigureAwait(false);
            return;
        }

        int numChunks = (int)((totalLength + chunkSizeBytes - 1) / chunkSizeBytes);
        byte[] chunkDone = new byte[numChunks];
        if (File.Exists(partPath) && File.Exists(chunksPath))
        {
            try
            {
                var existingPartLen = new FileInfo(partPath).Length;
                var savedMask = await File.ReadAllBytesAsync(chunksPath, ct).ConfigureAwait(false);
                if (existingPartLen == totalLength && savedMask.Length == numChunks)
                    chunkDone = savedMask;
            }
            catch { }
        }

        // Ensure .part file exists at exact target size before concurrent random-access writes.
        using (var initFs = new FileStream(partPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
        {
            if (initFs.Length != totalLength)
            {
                initFs.SetLength(totalLength);
                Array.Clear(chunkDone);
            }
        }

        var pending = new ConcurrentQueue<int>();
        long bytesDone = 0;
        for (int i = 0; i < numChunks; i++)
        {
            long cStart = (long)i * chunkSizeBytes;
            long cLen = Math.Min(chunkSizeBytes, totalLength - cStart);
            if (chunkDone[i] == 1) bytesDone += cLen;
            else pending.Enqueue(i);
        }

        progress?.Report(new ModelDownloadProgress(bytesDone, totalLength, sourceLabel));
        if (pending.IsEmpty) return;

        using var handle = File.OpenHandle(partPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, FileOptions.Asynchronous);
        var maskLock = new object();
        long lastReportTick = 0;

        int workers = Math.Min(maxConcurrency, pending.Count);
        var tasks = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            tasks[w] = Task.Run(async () =>
            {
                var readBuf = new byte[1024 * 128];
                while (pending.TryDequeue(out int idx))
                {
                    ct.ThrowIfCancellationRequested();
                    long cStart = (long)idx * chunkSizeBytes;
                    long cEnd = Math.Min(totalLength - 1, cStart + chunkSizeBytes - 1);
                    long expectedLen = cEnd - cStart + 1;

                    // Retry individual transient chunk errors up to 2 times (re-resolving original URL in case a signed CDN URL expired).
                    for (int retry = 0; ; retry++)
                    {
                        long chunkWritten = 0;
                        try
                        {
                            string targetUrl = retry == 0 ? resolvedUri.AbsoluteUri : url;
                            using var req = new HttpRequestMessage(HttpMethod.Get, targetUrl);
                            req.Headers.Range = new RangeHeaderValue(cStart, cEnd);
                            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                            if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
                                resp.EnsureSuccessStatusCode();

                            await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            long writeOffset = cStart;
                            int n;
                            while ((n = await netStream.ReadAsync(readBuf.AsMemory(0, readBuf.Length), ct).ConfigureAwait(false)) > 0)
                            {
                                if (chunkWritten + n > expectedLen) n = (int)(expectedLen - chunkWritten);
                                if (n <= 0) break;
                                await RandomAccess.WriteAsync(handle, readBuf.AsMemory(0, n), writeOffset, ct).ConfigureAwait(false);
                                writeOffset += n;
                                chunkWritten += n;
                                long curTotal = Interlocked.Add(ref bytesDone, n);
                                long now = Environment.TickCount64;
                                long prev = Volatile.Read(ref lastReportTick);
                                if (now - prev >= 100 && Interlocked.CompareExchange(ref lastReportTick, now, prev) == prev)
                                    progress?.Report(new ModelDownloadProgress(curTotal, totalLength, sourceLabel));
                            }

                            if (chunkWritten != expectedLen)
                                throw new IOException($"分片 {idx} 不完整（{chunkWritten}/{expectedLen} 字节）");

                            lock (maskLock)
                            {
                                chunkDone[idx] = 1;
                                try { File.WriteAllBytes(chunksPath, chunkDone); } catch { }
                            }
                            break;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            if (chunkWritten > 0) Interlocked.Add(ref bytesDone, -chunkWritten);
                            if (retry >= 2) throw;
                            await Task.Delay(500 * (retry + 1), ct).ConfigureAwait(false);
                        }
                    }
                }
            }, ct);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        progress?.Report(new ModelDownloadProgress(totalLength, totalLength, sourceLabel));
    }

    private static async Task DownloadSingleStreamAsync(
        HttpClient http,
        string url,
        string sourceLabel,
        string partPath,
        long expectedBytes,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
        if (existing > expectedBytes)
        {
            TryDelete(partPath);
            existing = 0;
        }
        if (existing == expectedBytes && expectedBytes > 0)
        {
            progress?.Report(new ModelDownloadProgress(existing, expectedBytes, sourceLabel));
            return;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) req.Headers.Range = new RangeHeaderValue(existing, null);

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            TryDelete(partPath);
            using var freshReq = new HttpRequestMessage(HttpMethod.Get, url);
            using var freshResp = await http.SendAsync(freshReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            freshResp.EnsureSuccessStatusCode();
            await StreamToFileAsync(freshResp, partPath, 0, expectedBytes, sourceLabel, progress, ct).ConfigureAwait(false);
            return;
        }

        resp.EnsureSuccessStatusCode();
        bool resumed = existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
        long startOffset = resumed ? existing : 0;
        long total = resp.Content.Headers.ContentLength is { } cl
            ? startOffset + cl
            : expectedBytes;

        await StreamToFileAsync(resp, partPath, startOffset, total, sourceLabel, progress, ct).ConfigureAwait(false);
    }

    private static async Task StreamToFileAsync(
        HttpResponseMessage resp,
        string partPath,
        long startOffset,
        long totalBytes,
        string sourceLabel,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        var mode = startOffset > 0 ? FileMode.Append : FileMode.Create;
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var fs = new FileStream(partPath, mode, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true);
        var buf = new byte[1024 * 128];
        long received = startOffset;
        long lastReportTick = 0;
        int read;
        while ((read = await netStream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
        {
            await fs.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            long now = Environment.TickCount64;
            if (now - lastReportTick >= 80)
            {
                lastReportTick = now;
                progress?.Report(new ModelDownloadProgress(received, totalBytes, sourceLabel));
            }
        }
        await fs.FlushAsync(ct).ConfigureAwait(false);
        progress?.Report(new ModelDownloadProgress(received, totalBytes, sourceLabel));
    }
}
