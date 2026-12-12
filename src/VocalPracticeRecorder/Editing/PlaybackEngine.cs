using NAudio.CoreAudioApi;
using NAudio.Wave;
using VocalPracticeRecorder.Core;

#pragma warning disable CS0618 // WasapiOut: simple, proven, fine for preview playback

namespace VocalPracticeRecorder.Editing;

/// <summary>
/// Real-time preview mixer. Reads the edit state on every buffer, so offset/gain changes are heard instantly.
/// The output stream runs continuously (silence while paused) for instant, consistent start latency.
/// </summary>
public sealed class PlaybackEngine : ISampleProvider, IDisposable
{
    private const int Rate = SessionAudio.Rate;
    private const int LatencyMs = 60;
    private const int CrossfadeSamples = 480; // 10 ms click-free buffer swap

    private readonly record struct SampleSeg(long Start, long End);

    private readonly SessionInfo _s;
    private readonly SessionAudio _audio;
    private readonly WasapiOut? _out;
    private long _pos;          // timeline sample being rendered next
    private long _transportGen; // incremented on Seek/Play/Pause so stale audio callbacks never overwrite transport state
    private volatile bool _playing;
    private long _endSample;
    private readonly VocalPolishCache _polishCache = new();
    private volatile SampleSeg[] _keptSegs = [];
    private float[]? _activePolish;
    private float[]? _prevPolish;
    private int _fadeRemaining;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    public bool IsPlaying => _playing;
    public event Action? Ended;
    public string? OutputError { get; }

    public PlaybackEngine(SessionInfo s, SessionAudio audio)
    {
        _s = s;
        _audio = audio;
        // Pre-warm mono vocal buffer off the audio thread and precompute kept segments.
        _ = audio.MicMono(s.Edit.MicChannel);
        RefreshSegments();
        if (s.Edit.VocalPolish) PreparePolishAsync();
        try
        {
            using var en = new MMDeviceEnumerator();
            var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            _out = new WasapiOut(dev, AudioClientShareMode.Shared, true, LatencyMs);
            _out.Init(this.ToWaveProvider());
            _out.Play();
        }
        catch (Exception ex)
        {
            OutputError = ex.Message;
            _out?.Dispose();
            _out = null;
        }
    }

    /// <summary>Rebuilds the immutable sample-range array for kept segments (call after Trim/Cut/Undo changes).</summary>
    public void RefreshSegments()
    {
        var segs = EditTimeline.KeptSegments(_s);
        var arr = new SampleSeg[segs.Count];
        for (int i = 0; i < segs.Count; i++)
            arr[i] = new SampleSeg((long)Math.Round(segs[i].Start * Rate), (long)Math.Round(segs[i].End * Rate));
        _keptSegs = arr;
    }

    /// <summary>Audible position on the timeline (seconds), compensating output latency.</summary>
    public double Position
    {
        get
        {
            double p = Interlocked.Read(ref _pos) / (double)Rate;
            return _playing ? Math.Max(0, p - LatencyMs / 1000.0) : p;
        }
    }

    public void Seek(double seconds)
    {
        Interlocked.Increment(ref _transportGen);
        Interlocked.Exchange(ref _pos, (long)(Math.Max(0, seconds) * Rate));
    }

    public void Play(double from, double until)
    {
        RefreshSegments();
        Interlocked.Increment(ref _transportGen);
        Interlocked.Exchange(ref _pos, (long)(Math.Max(0, from) * Rate));
        Interlocked.Exchange(ref _endSample, (long)(until * Rate));
        _playing = true;
    }

    public void Pause()
    {
        if (!_playing) return;
        // Snap the cursor back to what was actually heard.
        double heard = Position;
        _playing = false;
        Interlocked.Increment(ref _transportGen);
        Interlocked.Exchange(ref _pos, (long)(Math.Max(0, heard) * Rate));
    }

    private string CurrentPolishKey()
    {
        var e = _s.Edit;
        var sp = _audio.BackingSpace;
        string spSig = sp == null ? "none" : $"{sp.Source}:{sp.Rt60MidSec:0.00}:{sp.WetMix:0.000}:{sp.PreDelayMs:0.0}";
        return $"{e.MicChannel}|{e.SpaceMode}|{Math.Round(Math.Clamp(e.SpaceAmount, 0, 1) * 100):0}|{spSig}";
    }

    /// <summary>
    /// Pre-renders the polished + space-matched stereo vocal on a single serialized background worker so preview
    /// matches export bit-for-bit with zero seek clicks, bounded memory (at most 1 render in flight), and zero livelock.
    /// </summary>
    public void PreparePolishAsync(bool force = false)
    {
        string key = CurrentPolishKey();
        var ch = _s.Edit.MicChannel;
        var mode = _s.Edit.SpaceMode;
        double amt = Math.Clamp(_s.Edit.SpaceAmount, 0.0, 1.0);
        var cachedSpace = _audio.BackingSpace;

        _polishCache.RequestRender(key, ch, ct => RenderPolish(ch, mode, amt, cachedSpace, ct), force);
    }

    private float[] RenderPolish(MicChannel ch, VocalSpaceMode mode, double amt, AcousticSpaceProfile? cachedSpace, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return [];
        var profile = BackingSpaceAnalyzer.ResolveForSession(_s, _audio, mode, cachedSpace);
        if (mode == VocalSpaceMode.Auto && _audio.BackingSpace == null)
            _audio.BackingSpace = profile;
        if (ct.IsCancellationRequested) return [];

        var mono = _audio.MicMono(ch);
        return VocalPolish.ProcessStereo(mono, Rate, profile, amt, ct);
    }

    public int Read(Span<float> buffer)
    {
        int count = buffer.Length;
        if (!_playing)
        {
            buffer.Clear();
            return count;
        }

        long gen = Volatile.Read(ref _transportGen);
        var e = _s.Edit;
        float vg = (float)Math.Pow(10, e.VocalGainDb / 20);
        float bg = e.BackingMuted ? 0f : (float)Math.Pow(10, e.BackingGainDb / 20);
        var ch = e.MicChannel;
        var vocal = _audio.MicMono(ch);
        var snap = e.VocalPolish ? _polishCache.Current : null;
        // Only consume polished audio if its channel matches the active mic channel; never play stale channel audio.
        float[]? targetPolish = (snap != null && snap.Channel == ch) ? snap.Stereo : null;
        if (!ReferenceEquals(targetPolish, _activePolish))
        {
            _prevPolish = _activePolish;
            _activePolish = targetPolish;
            _fadeRemaining = CrossfadeSamples;
        }

        var back = _audio.BackingStereo;
        var backInst = _audio.BackingInstStereo;
        var (origBackWd, instBackWd) = BackingVocalBlender.Weights(e.BackingVocalSuppress);
        float origBackW = (float)origBackWd;
        float instBackW = (float)instBackWd;
        bool blendInst = backInst != null && instBackW > 0f;
        long vOff = (long)Math.Round(_s.VocalPlacement * Rate);
        long bOff = (long)Math.Round(_s.BackingPlacement * Rate);
        long backFrames = back.Length / 2;
        long backInstFrames = backInst != null ? backInst.Length / 2 : 0;

        long pos = Interlocked.Read(ref _pos);
        long endSample = Interlocked.Read(ref _endSample);
        int frames = count / 2;
        bool ended = false;
        var segs = _keptSegs;
        int si = 0;
        while (si < segs.Length && pos >= segs[si].End) si++;
        if (si < segs.Length && pos < segs[si].Start)
        {
            pos = segs[si].Start;
            Interlocked.Increment(ref _jumps);
        }
        long segEnd = si < segs.Length ? segs[si].End : 0;
        for (int i = 0; i < frames; i++)
        {
            if (si < segs.Length && pos >= segEnd)
            {
                si++;
                if (si < segs.Length)
                {
                    pos = segs[si].Start;
                    segEnd = segs[si].End;
                    Interlocked.Increment(ref _jumps);
                }
            }
            long t = pos;
            if (si >= segs.Length || t >= endSample)
            {
                buffer[(i * 2)..].Clear();
                ended = true;
                break;
            }
            pos++;
            float vl = 0, vr = 0, l = 0, r = 0;
            long vi = t - vOff;
            SampleVocal(_activePolish, vocal, vi, vg, out vl, out vr);
            if (_fadeRemaining > 0)
            {
                SampleVocal(_prevPolish, vocal, vi, vg, out float pl, out float pr);
                float alpha = 1f - _fadeRemaining / (float)CrossfadeSamples;
                vl = pl + (vl - pl) * alpha;
                vr = pr + (vr - pr) * alpha;
                if (--_fadeRemaining == 0) _prevPolish = null;
            }

            long bi = t - bOff;
            if (bi >= 0 && bi < backFrames)
            {
                if (blendInst && bi < backInstFrames)
                {
                    if (origBackW <= 0f)
                    {
                        l = backInst![bi * 2] * bg;
                        r = backInst[bi * 2 + 1] * bg;
                    }
                    else
                    {
                        l = (back[bi * 2] * origBackW + backInst![bi * 2] * instBackW) * bg;
                        r = (back[bi * 2 + 1] * origBackW + backInst[bi * 2 + 1] * instBackW) * bg;
                    }
                }
                else
                {
                    l = back[bi * 2] * bg;
                    r = back[bi * 2 + 1] * bg;
                }
            }
            buffer[i * 2] = Math.Clamp(vl + l, -1f, 1f);
            buffer[i * 2 + 1] = Math.Clamp(vr + r, -1f, 1f);
        }
        // Only commit position & ended state if no concurrent Seek/Play/Pause superseded this buffer!
        if (Volatile.Read(ref _transportGen) == gen)
        {
            Interlocked.Exchange(ref _pos, pos);
            if (ended)
            {
                _playing = false;
                Ended?.Invoke();
            }
        }
        return count;
    }

    private static void SampleVocal(float[]? polished, float[] dryMono, long vi, float vg, out float vl, out float vr)
    {
        if (polished != null)
        {
            if (vi >= 0 && vi * 2 + 1 < polished.Length)
            {
                vl = polished[vi * 2] * vg;
                vr = polished[vi * 2 + 1] * vg;
                return;
            }
        }
        else if (vi >= 0 && vi < dryMono.Length)
        {
            vl = vr = dryMono[vi] * vg;
            return;
        }
        vl = vr = 0f;
    }

    private long _jumps;
    /// <summary>Increments whenever playback skipped over a deleted section (UI re-syncs the video).</summary>
    public long JumpCount => Interlocked.Read(ref _jumps);

    public void Dispose()
    {
        _playing = false;
        _polishCache.Dispose();
        try { _out?.Stop(); } catch { }
        _out?.Dispose();
    }
}
