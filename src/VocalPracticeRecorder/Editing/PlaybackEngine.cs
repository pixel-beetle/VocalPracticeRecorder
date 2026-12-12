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

    private readonly SessionInfo _s;
    private readonly SessionAudio _audio;
    private readonly WasapiOut? _out;
    private long _pos;          // timeline sample being rendered next
    private volatile bool _playing;
    private long _endSample;
    private volatile float[]? _polishedStereo;
    private string? _polishedKey;
    private int _polishGen;
    private readonly object _polishLock = new();

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
    public bool IsPlaying => _playing;
    public event Action? Ended;
    public string? OutputError { get; }

    public PlaybackEngine(SessionInfo s, SessionAudio audio)
    {
        _s = s;
        _audio = audio;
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

    /// <summary>Audible position on the timeline (seconds), compensating output latency.</summary>
    public double Position
    {
        get
        {
            double p = Interlocked.Read(ref _pos) / (double)Rate;
            return _playing ? Math.Max(0, p - LatencyMs / 1000.0) : p;
        }
    }

    public void Seek(double seconds) => Interlocked.Exchange(ref _pos, (long)(Math.Max(0, seconds) * Rate));

    public void Play(double from, double until)
    {
        Seek(from);
        _endSample = (long)(until * Rate);
        _playing = true;
    }

    public void Pause()
    {
        if (!_playing) return;
        // Snap the cursor back to what was actually heard.
        double heard = Position;
        _playing = false;
        Seek(heard);
    }

    private string CurrentPolishKey()
    {
        var e = _s.Edit;
        var sp = _audio.BackingSpace;
        string spSig = sp == null ? "none" : $"{sp.Source}:{sp.Rt60MidSec:0.00}:{sp.WetMix:0.000}:{sp.PreDelayMs:0.0}";
        return $"{e.MicChannel}|{e.SpaceMode}|{Math.Round(Math.Clamp(e.SpaceAmount, 0, 1) * 100):0}|{spSig}";
    }

    /// <summary>
    /// Pre-renders the polished + space-matched stereo vocal off the audio thread so preview matches export
    /// bit-for-bit with zero seek clicks. Latest generation always wins cleanly during rapid slider drags.
    /// </summary>
    public void PreparePolishAsync(bool force = false)
    {
        string key = CurrentPolishKey();
        if (!force && _polishedStereo != null && _polishedKey == key) return;
        int gen = Interlocked.Increment(ref _polishGen);
        var ch = _s.Edit.MicChannel;
        var mode = _s.Edit.SpaceMode;
        double amt = Math.Clamp(_s.Edit.SpaceAmount, 0.0, 1.0);
        var cachedSpace = _audio.BackingSpace;

        _ = Task.Run(() =>
        {
            var profile = BackingSpaceAnalyzer.ResolveForSession(_s, _audio, mode, cachedSpace);
            if (mode == VocalSpaceMode.Auto && _audio.BackingSpace == null)
                _audio.BackingSpace = profile;
            if (gen != Volatile.Read(ref _polishGen)) return;

            var mono = _audio.MicMono(ch);
            var processed = VocalPolish.ProcessStereo(mono, Rate, profile, amt);
            if (gen != Volatile.Read(ref _polishGen)) return;

            lock (_polishLock)
            {
                if (gen != Volatile.Read(ref _polishGen)) return;
                _polishedKey = CurrentPolishKey();
                _polishedStereo = processed;
            }
        });
    }

    public int Read(Span<float> buffer)
    {
        int count = buffer.Length;
        if (!_playing)
        {
            buffer.Clear();
            return count;
        }

        var e = _s.Edit;
        float vg = (float)Math.Pow(10, e.VocalGainDb / 20);
        float bg = e.BackingMuted ? 0f : (float)Math.Pow(10, e.BackingGainDb / 20);
        var vocal = _audio.MicMono(e.MicChannel);
        float[]? polished = e.VocalPolish ? _polishedStereo : null;
        if (e.VocalPolish && polished == null) PreparePolishAsync();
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
        int frames = count / 2;
        bool ended = false;
        // Kept segments as sample ranges: playback jumps over deleted sections exactly like the export.
        var segs = EditTimeline.KeptSegments(_s);
        int si = 0;
        while (si < segs.Count && pos >= (long)Math.Round(segs[si].End * Rate)) si++;
        if (si < segs.Count && pos < (long)Math.Round(segs[si].Start * Rate))
        {
            pos = (long)Math.Round(segs[si].Start * Rate);
            Interlocked.Increment(ref _jumps);
        }
        long segEnd = si < segs.Count ? (long)Math.Round(segs[si].End * Rate) : 0;
        for (int i = 0; i < frames; i++)
        {
            if (si < segs.Count && pos >= segEnd)
            {
                si++;
                if (si < segs.Count)
                {
                    pos = (long)Math.Round(segs[si].Start * Rate);
                    segEnd = (long)Math.Round(segs[si].End * Rate);
                    Interlocked.Increment(ref _jumps);
                }
            }
            long t = pos;
            if (si >= segs.Count || t >= _endSample)
            {
                buffer[(i * 2)..].Clear();
                ended = true;
                break;
            }
            pos++;
            float vl = 0, vr = 0, l = 0, r = 0;
            long vi = t - vOff;
            if (polished != null)
            {
                if (vi >= 0 && vi * 2 + 1 < polished.Length)
                {
                    vl = polished[vi * 2] * vg;
                    vr = polished[vi * 2 + 1] * vg;
                }
            }
            else if (vi >= 0 && vi < vocal.Length)
            {
                vl = vr = vocal[vi] * vg;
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
        Interlocked.Exchange(ref _pos, pos);
        if (ended)
        {
            _playing = false;
            Ended?.Invoke();
        }
        return count;
    }

    private long _jumps;
    /// <summary>Increments whenever playback skipped over a deleted section (UI re-syncs the video).</summary>
    public long JumpCount => Interlocked.Read(ref _jumps);

    public void Dispose()
    {
        _playing = false;
        try { _out?.Stop(); } catch { }
        _out?.Dispose();
    }
}
