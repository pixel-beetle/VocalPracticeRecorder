using System.Globalization;

namespace VocalPracticeRecorder.Core;

/// <summary>Decoded audio of a session, kept in memory for waveform display, playback and alignment.</summary>
public sealed class SessionAudio
{
    public const int Rate = 48000;

    /// <summary>Mic samples, interleaved, <see cref="MicChannels"/> channels.</summary>
    public required float[] MicInterleaved { get; init; }
    public required int MicChannels { get; init; }
    /// <summary>Backing track, interleaved stereo.</summary>
    public required float[] BackingStereo { get; init; }
    private volatile float[]? _backingInstStereo;
    /// <summary>
    /// Optional AI-separated pure instrumental track (interleaved stereo, sample-aligned to <see cref="BackingStereo"/>).
    /// Populated on load when <c>backing-inst.flac</c> is cached or immediately after user runs separation.
    /// </summary>
    public float[]? BackingInstStereo
    {
        get => _backingInstStereo;
        set => _backingInstStereo = value;
    }

    private volatile AcousticSpaceProfile? _backingSpace;
    /// <summary>
    /// Cached acoustic space fingerprint of the backing track (AI-cloned or DSP-analyzed),
    /// shared across preview, export, and split takes in the same folder.
    /// </summary>
    public AcousticSpaceProfile? BackingSpace
    {
        get => _backingSpace;
        set => _backingSpace = value;
    }

    private sealed record MicMonoCache(MicChannel Channel, float[] Samples);
    private volatile MicMonoCache? _micMono;
    private readonly object _micMonoLock = new();

    public float[] MicMono(MicChannel ch)
    {
        var cur = _micMono;
        if (cur != null && cur.Channel == ch) return cur.Samples;
        lock (_micMonoLock)
        {
            cur = _micMono;
            if (cur != null && cur.Channel == ch) return cur.Samples;
            var extracted = ChannelSelector.Extract(MicInterleaved, MicChannels, ch);
            _micMono = new MicMonoCache(ch, extracted);
            return extracted;
        }
    }

    private volatile float[]? _backingMono;
    private readonly object _backingMonoLock = new();
    public float[] BackingMono
    {
        get
        {
            var cur = _backingMono;
            if (cur != null) return cur;
            lock (_backingMonoLock)
            {
                return _backingMono ??= ChannelSelector.Downmix(BackingStereo, 2);
            }
        }
    }

    public static async Task<SessionAudio> LoadAsync(SessionInfo s, CancellationToken ct = default)
    {
        int micCh = Math.Clamp(s.Mic.Channels, 1, 2);
        var micTask = Ffmpeg.DecodeAudioAsync(s.PathOf(s.Mic.File), Rate, micCh, ct);
        var backTask = Ffmpeg.DecodeAudioAsync(s.PathOf(s.Backing.File), Rate, 2, ct);
        var instTask = BackingSeparationCache.LoadAsync(s, 0, ct);
        await Task.WhenAll(new Task[] { micTask, backTask, instTask }).ConfigureAwait(false);
        var backing = backTask.Result;
        var inst = instTask.Result;
        if (inst != null && inst.Length != backing.Length)
        {
            var aligned = new float[backing.Length];
            Array.Copy(inst, aligned, Math.Min(inst.Length, backing.Length));
            inst = aligned;
        }
        return new SessionAudio
        {
            MicInterleaved = micTask.Result,
            MicChannels = micCh,
            BackingStereo = backing,
            BackingInstStereo = inst,
            BackingSpace = BackingSpaceCache.TryLoad(s),
        };
    }

    /// <summary>Copies a mono track into a timeline-aligned buffer (zero padded / cropped).</summary>
    public static float[] PlaceOnTimeline(float[] mono, double placementSeconds, int totalSamples)
    {
        var dst = new float[totalSamples];
        int offset = (int)Math.Round(placementSeconds * Rate);
        int srcStart = Math.Max(0, -offset);
        int dstStart = Math.Max(0, offset);
        int count = Math.Min(mono.Length - srcStart, totalSamples - dstStart);
        if (count > 0) Array.Copy(mono, srcStart, dst, dstStart, count);
        return dst;
    }
}

public static class SessionPostProcessor
{
    /// <summary>Converts raw WAV captures to FLAC, keeping the WAV only if conversion fails.</summary>
    public static async Task CompressRawAsync(SessionInfo s, CancellationToken ct = default)
    {
        async Task Convert(TrackInfo t)
        {
            if (!t.File.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return;
            var src = s.PathOf(t.File);
            if (!File.Exists(src)) return;
            var dstName = System.IO.Path.ChangeExtension(t.File, ".flac");
            var dst = s.PathOf(dstName);
            await Ffmpeg.RunAsync(["-hide_banner", "-y", "-nostdin", "-i", src, "-c:a", "flac", "-sample_fmt", "s32", "-bits_per_raw_sample", "24", "-compression_level", "5", dst], null, ct).ConfigureAwait(false);
            t.File = dstName;
            try { File.Delete(src); } catch { }
        }
        await Task.WhenAll(Convert(s.Mic), Convert(s.Backing)).ConfigureAwait(false);
    }

    public static async Task MakeThumbnailAsync(SessionInfo s, CancellationToken ct = default)
    {
        double at = Math.Max(0, s.Edit.TrimStart + (s.EffectiveTrimEnd - s.Edit.TrimStart) * 0.4);
        try
        {
            await Ffmpeg.RunAsync(["-hide_banner", "-y", "-nostdin", "-ss", at.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", s.PathOf(s.Video.File), "-frames:v", "1", "-vf", "scale=320:-2", "-q:v", "4", s.PathOf(s.ThumbFile)], null, ct).ConfigureAwait(false);
        }
        catch { /* thumbnail is cosmetic */ }
    }

    /// <summary>Estimates vocal delay from backing bleed and writes the result into the edit state.</summary>
    public static DelayEstimate AutoAlign(SessionInfo s, SessionAudio audio, DeviceCalibration? calibration)
    {
        int total = (int)(s.Duration * SessionAudio.Rate);
        if (total <= 0) total = audio.BackingMono.Length;
        var back = SessionAudio.PlaceOnTimeline(audio.BackingMono, s.BackingPlacement, total);
        var mic = SessionAudio.PlaceOnTimeline(audio.MicMono(s.Edit.MicChannel), s.RawVocalPlacement, total);
        var est = DelayEstimator.Estimate(back, mic, SessionAudio.Rate);
        ApplyEstimate(s.Edit, est, calibration);
        return est;
    }

    /// <summary>Tolerance for confirming a borderline estimate against the device's known latency.</summary>
    public const double PriorToleranceMs = 3;

    /// <summary>
    /// Decision order: confident detection → borderline detection that matches the device's known latency →
    /// user's hand-tuned headphone offset → device latency measured in earlier speaker recordings → nothing.
    /// </summary>
    public static void ApplyEstimate(EditState e, DelayEstimate est, DeviceCalibration? cal)
    {
        double ms = Math.Round(est.DelaySeconds * 1000, 1);
        e.AutoDelayMs = ms;
        e.AutoConfidence = Math.Round(est.Confidence, 1);
        bool matchesPrior = cal?.MeasuredLatencyMs is { } prior && est.BandsAgreeing >= 1 && Math.Abs(ms - prior) <= PriorToleranceMs;
        e.AutoReliable = est.IsReliable || matchesPrior;
        if (e.AutoReliable)
        {
            e.VocalOffsetMs = Math.Round(-ms, MidpointRounding.AwayFromZero);
            e.AlignMode = AlignMode.Auto;
        }
        else if (cal?.ManualOffsetMs is { } manual)
        {
            e.VocalOffsetMs = manual;
            e.AlignMode = AlignMode.Remembered;
        }
        else if (cal?.MeasuredLatencyMs is { } latency)
        {
            e.VocalOffsetMs = Math.Round(-latency, MidpointRounding.AwayFromZero);
            e.AlignMode = AlignMode.Calibrated;
        }
        else
        {
            e.VocalOffsetMs = 0;
            e.AlignMode = AlignMode.None;
        }
    }
}

/// <summary>What we know about a mic/output device pair from earlier sessions.</summary>
/// <param name="MeasuredLatencyMs">Round-trip delay measured from speaker bleed (reliable detections only).</param>
/// <param name="ManualOffsetMs">Vocal offset the user tuned by hand when no bleed was available (headphones).</param>
public sealed record DeviceCalibration(double? MeasuredLatencyMs, double? ManualOffsetMs);
