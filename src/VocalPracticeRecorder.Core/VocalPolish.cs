namespace VocalPracticeRecorder.Core;

/// <summary>
/// Studio-grade vocal polish &amp; acoustic space matching chain shared bit-for-bit between
/// real-time preview (<c>PlaybackEngine</c>) and export (<c>ExportBuilder</c>).
/// Never alters pitch:
/// HPF -> gentle 3-band distance/venue EQ -> soft-knee vocal compressor ->
/// pre-delay + stereo early-reflection tap matrix + 8x8 Hadamard FDN late reverb
/// with frequency-dependent RT60 damping and subtle LFO modulation ->
/// sidechain vocal reverb ducking (keeps diction clear even in 2.2s concert halls) -> soft ceiling limiter.
/// </summary>
public static class VocalPolish
{
    /// <summary>Processes mono vocal using the default studio preset (backwards-compatible entry point).</summary>
    public static float[] ProcessStereo(float[] mono, int sampleRate) =>
        ProcessStereo(mono, sampleRate, AcousticSpaceProfile.StudioPreset, spaceAmount: 1.0);

    /// <summary>Processes mono vocal into mono using the default studio preset.</summary>
    public static float[] ProcessMono(float[] mono, int sampleRate) =>
        ProcessMono(mono, sampleRate, AcousticSpaceProfile.StudioPreset, spaceAmount: 1.0);

    /// <summary>
    /// Processes mono vocal into natural stereo interleaved float samples (length = <c>mono.Length * 2</c>)
    /// matched to <paramref name="profile"/> scaled continuously by <paramref name="spaceAmount"/> in [0, 1].
    /// Supports cooperative cancellation so superseded preview renders stop in &lt;1 ms without wasting CPU or RAM.
    /// </summary>
    public static float[] ProcessStereo(
        float[] mono,
        int sampleRate,
        AcousticSpaceProfile profile,
        double spaceAmount = 1.0,
        CancellationToken ct = default)
    {
        if (mono.Length == 0) return [];
        var p = profile.Sanitized();
        double amt = Math.Clamp(spaceAmount, 0.0, 1.0);
        int n = mono.Length;

        var dry = new float[n];
        if (!ApplyToneAndDynamics(mono, dry, sampleRate, p, amt, ct)) return [];

        var space = new StereoSpaceEngine(sampleRate, p);

        var stereo = new float[n * 2];
        double wetScale = p.WetMix * amt;
        double earlyScale = p.EarlyLevel * amt;
        // Slight dry pullback as venue space gets wetter so perceived loudness stays stable and the vocal steps into the room.
        float dryGain = (float)(1.0 - Math.Min(0.24, (wetScale + earlyScale * 0.4) * 0.34));
        float earlyGain = (float)(earlyScale * 0.72);
        float wetGain = (float)wetScale;
        float duckDepth = (float)(Math.Min(0.32, p.DuckDepth) * Math.Sqrt(amt));

        // Sidechain reverb ducker using true RMS power smoothing (avoids over-ducking peaks by ~3 dB).
        float duckAtk = (float)Math.Exp(-1.0 / (sampleRate * 0.018));
        float duckRel = (float)Math.Exp(-1.0 / (sampleRate * 0.180));
        float duckEnvSq = 0f;

        for (int i = 0; i < n; i++)
        {
            if ((i & 8191) == 0 && ct.IsCancellationRequested) return [];

            float d = dry[i];
            float pwr = d * d;
            duckEnvSq = pwr > duckEnvSq
                ? duckAtk * duckEnvSq + (1f - duckAtk) * pwr
                : duckRel * duckEnvSq + (1f - duckRel) * pwr;
            if (duckEnvSq < 1e-18f) duckEnvSq = 0f;
            float rms = MathF.Sqrt(duckEnvSq);
            // Map post-compression vocal RMS (~0.04..0.24) smoothly into [0..1] ducking amount.
            float duckFactor = Math.Clamp((rms - 0.045f) * 4.5f, 0f, 1f);
            float lateDuck = 1f - duckDepth * duckFactor;

            space.Process(d, out float el, out float er, out float ll, out float lr);
            float outL = d * dryGain + el * earlyGain + ll * (wetGain * lateDuck);
            float outR = d * dryGain + er * earlyGain + lr * (wetGain * lateDuck);
            stereo[i * 2] = SoftClip(outL);
            stereo[i * 2 + 1] = SoftClip(outR);
        }
        return stereo;
    }

    /// <summary>Processes mono vocal into mono float samples (for mono dry-vocal MP3 export).</summary>
    public static float[] ProcessMono(
        float[] mono,
        int sampleRate,
        AcousticSpaceProfile profile,
        double spaceAmount = 1.0,
        CancellationToken ct = default)
    {
        if (mono.Length == 0) return [];
        var stereo = ProcessStereo(mono, sampleRate, profile, spaceAmount, ct);
        if (stereo.Length == 0) return [];
        var outMono = new float[mono.Length];
        for (int i = 0; i < outMono.Length; i++)
            outMono[i] = 0.5f * (stereo[i * 2] + stereo[i * 2 + 1]);
        return outMono;
    }

    /// <summary>Writes standard 32-bit IEEE float WAV so FFmpeg consumes the exact processed samples losslessly.</summary>
    public static void WriteWavFloat32(string path, float[] interleaved, int sampleRate, int channels)
    {
        int dataBytes = interleaved.Length * 4;
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write("RIFF"u8);
        w.Write(36 + dataBytes);
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(16);
        w.Write((short)3); // WAVE_FORMAT_IEEE_FLOAT
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 4);
        w.Write((short)(channels * 4));
        w.Write((short)32);
        w.Write("data"u8);
        w.Write(dataBytes);
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(interleaved.AsSpan());
        fs.Write(bytes);
    }

    private static bool ApplyToneAndDynamics(
        float[] input,
        float[] output,
        int sampleRate,
        AcousticSpaceProfile p,
        double spaceAmount,
        CancellationToken ct)
    {
        var hpf = Biquad.HighPass(sampleRate, cutoffHz: p.LowCutHz, q: 0.7071);
        // Scale venue distance EQ subtly with spaceAmount (keep at least 35% of base studio polish so 0% space still cleans rumble/dynamics).
        double eqScale = 0.35 + 0.65 * spaceAmount;
        var warmth = Biquad.LowShelf(sampleRate, freqHz: 250.0, gainDb: p.WarmthDb * eqScale, slope: 0.75);
        var presence = Biquad.Peaking(sampleRate, freqHz: 3200.0, gainDb: p.PresenceDb * eqScale, q: 1.0);
        var air = Biquad.HighShelf(sampleRate, freqHz: 7000.0, gainDb: p.AirDb * eqScale, slope: 0.7);

        // Soft-knee vocal compressor: threshold -18 dBFS, knee 6 dB, gentle makeup.
        const double threshDb = -18.0;
        double ratio = p.CompRatio;
        const double kneeDb = 6.0;
        const double halfKnee = kneeDb * 0.5;
        double makeupLin = Math.Pow(10.0, 2.0 / 20.0);

        double atkCoeff = Math.Exp(-1.0 / (sampleRate * 0.012));
        double relCoeff = Math.Exp(-1.0 / (sampleRate * 0.130));
        double env = 0;

        for (int i = 0; i < input.Length; i++)
        {
            if ((i & 8191) == 0 && ct.IsCancellationRequested) return false;

            double x = air.Process(presence.Process(warmth.Process(hpf.Process(input[i]))));
            double ax = Math.Abs(x);
            env = ax > env ? atkCoeff * env + (1.0 - atkCoeff) * ax : relCoeff * env + (1.0 - relCoeff) * ax;

            double envDb = 20.0 * Math.Log10(env + 1e-9);
            double over = envDb - threshDb;
            double gainRedDb = 0;
            if (over > halfKnee)
                gainRedDb = over * (1.0 - 1.0 / ratio);
            else if (over > -halfKnee)
            {
                double t = over + halfKnee;
                gainRedDb = (1.0 - 1.0 / ratio) * t * t / (2.0 * kneeDb);
            }

            double g = Math.Pow(10.0, -gainRedDb / 20.0) * makeupLin;
            output[i] = (float)(x * g);
        }
        return true;
    }

    private static float SoftClip(float x)
    {
        const float knee = 0.92f;
        float ax = Math.Abs(x);
        if (ax <= knee) return x;
        float extra = ax - knee;
        float compressed = knee + (1.0f - knee) * MathF.Tanh(extra / (1.0f - knee));
        return MathF.CopySign(Math.Min(0.99f, compressed), x);
    }

    private struct Biquad
    {
        private double _b0, _b1, _b2, _a1, _a2, _z1, _z2;

        public static Biquad HighPass(int fs, double cutoffHz, double q)
        {
            double w0 = 2.0 * Math.PI * cutoffHz / fs;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double a0 = 1.0 + alpha;
            return new Biquad
            {
                _b0 = (1.0 + cos) * 0.5 / a0,
                _b1 = -(1.0 + cos) / a0,
                _b2 = (1.0 + cos) * 0.5 / a0,
                _a1 = -2.0 * cos / a0,
                _a2 = (1.0 - alpha) / a0,
            };
        }

        public static Biquad LowShelf(int fs, double freqHz, double gainDb, double slope)
        {
            if (Math.Abs(gainDb) < 0.02) return new Biquad { _b0 = 1.0 };
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freqHz / fs;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin * 0.5 * Math.Sqrt(Math.Max(0.01, (a + 1.0 / a) * (1.0 / slope - 1.0) + 2.0));
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
            double a0 = (a + 1.0) + (a - 1.0) * cos + twoSqrtAAlpha;
            return new Biquad
            {
                _b0 = a * ((a + 1.0) - (a - 1.0) * cos + twoSqrtAAlpha) / a0,
                _b1 = 2.0 * a * ((a - 1.0) - (a + 1.0) * cos) / a0,
                _b2 = a * ((a + 1.0) - (a - 1.0) * cos - twoSqrtAAlpha) / a0,
                _a1 = -2.0 * ((a - 1.0) + (a + 1.0) * cos) / a0,
                _a2 = ((a + 1.0) + (a - 1.0) * cos - twoSqrtAAlpha) / a0,
            };
        }

        public static Biquad Peaking(int fs, double freqHz, double gainDb, double q)
        {
            if (Math.Abs(gainDb) < 0.02) return new Biquad { _b0 = 1.0 };
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freqHz / fs;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin / (2.0 * q);
            double a0 = 1.0 + alpha / a;
            return new Biquad
            {
                _b0 = (1.0 + alpha * a) / a0,
                _b1 = (-2.0 * cos) / a0,
                _b2 = (1.0 - alpha * a) / a0,
                _a1 = (-2.0 * cos) / a0,
                _a2 = (1.0 - alpha / a) / a0,
            };
        }

        public static Biquad HighShelf(int fs, double freqHz, double gainDb, double slope)
        {
            if (Math.Abs(gainDb) < 0.02) return new Biquad { _b0 = 1.0 };
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2.0 * Math.PI * freqHz / fs;
            double cos = Math.Cos(w0), sin = Math.Sin(w0);
            double alpha = sin * 0.5 * Math.Sqrt(Math.Max(0.01, (a + 1.0 / a) * (1.0 / slope - 1.0) + 2.0));
            double twoSqrtAAlpha = 2.0 * Math.Sqrt(a) * alpha;
            double a0 = (a + 1.0) - (a - 1.0) * cos + twoSqrtAAlpha;
            return new Biquad
            {
                _b0 = a * ((a + 1.0) + (a - 1.0) * cos + twoSqrtAAlpha) / a0,
                _b1 = -2.0 * a * ((a - 1.0) + (a + 1.0) * cos) / a0,
                _b2 = a * ((a + 1.0) + (a - 1.0) * cos - twoSqrtAAlpha) / a0,
                _a1 = 2.0 * ((a - 1.0) - (a + 1.0) * cos) / a0,
                _a2 = ((a + 1.0) - (a - 1.0) * cos - twoSqrtAAlpha) / a0,
            };
        }

        public double Process(double x)
        {
            double y = _b0 * x + _z1;
            double z1 = _b1 * x - _a1 * y + _z2;
            double z2 = _b2 * x - _a2 * y;
            // Flush subnormals to prevent 10x CPU stalls during silent passages.
            _z1 = Math.Abs(z1) < 1e-24 ? 0.0 : z1;
            _z2 = Math.Abs(z2) < 1e-24 ? 0.0 : z2;
            return Math.Abs(y) < 1e-24 ? 0.0 : y;
        }
    }

    private sealed class AllPassDiffuser
    {
        private readonly float[] _buf;
        private readonly float _g;
        private int _idx;

        public AllPassDiffuser(int delaySamples, float g)
        {
            _buf = new float[Math.Max(8, delaySamples)];
            _g = g;
        }

        public float Process(float x)
        {
            float d = _buf[_idx];
            float v = x + d * _g;
            if (MathF.Abs(v) < 1e-18f) v = 0f;
            _buf[_idx] = v;
            if (++_idx == _buf.Length) _idx = 0;
            return d - v * _g;
        }
    }

    /// <summary>
    /// Parametric stereo room acoustics engine:
    /// 1) Pre-delay + 10-tap asymmetric stereo Early Reflections (creates physical stage/room depth).
    /// 2) 8x8 orthogonal Hadamard Feedback Delay Network (FDN) with prime delay lengths,
    ///    physically derived low/mid/high RT60 damping filters, gentle LFO chorusing (zero metallic ringing),
    ///    and Mid/Side stereo width control.
    /// </summary>
    private sealed class StereoSpaceEngine
    {
        private const int N = 8;
        // Mutually prime base delay lengths @ 44.1 kHz (~29 ms .. 79 ms), scaled gently with room size.
        private static readonly int[] BaseFdn44k = [1297, 1553, 1823, 2111, 2417, 2749, 3109, 3499];
        private static readonly float[] InputSigns = [1f, -1f, 1f, -1f, 1f, -1f, -1f, 1f];

        // Asymmetric stereo early-reflection tap offsets (ms after pre-delay) and natural decay gains.
        private static readonly (double Ms, float GainL, float GainR)[] EarlyTapsSpec =
        [
            (4.7,  0.42f, 0.14f),
            (7.3,  0.15f, 0.40f),
            (11.9, 0.34f, -0.18f),
            (16.4, -0.16f, 0.33f),
            (22.1, 0.28f, 0.12f),
            (28.8, 0.11f, -0.26f),
            (36.5, -0.22f, 0.14f),
            (45.2, 0.13f, 0.21f),
            (55.7, 0.17f, -0.11f),
            (67.3, -0.10f, 0.16f),
        ];

        private readonly float[] _erBuf;
        private int _erIdx;
        private readonly int[] _erOffsets;
        private readonly float[] _erGainL;
        private readonly float[] _erGainR;
        private readonly int _lateFeedOffset;

        private readonly float[][] _lines = new float[N][];
        private readonly int[] _writeIdx = new int[N];
        private readonly float[] _baseDelay = new float[N];
        private readonly float[] _gMid = new float[N];
        private readonly float[] _gHighRatio = new float[N];
        private readonly float[] _gLowRatio = new float[N];
        private readonly float[] _hfState = new float[N];
        private readonly float[] _lfState = new float[N];
        private readonly float _hfAlpha;
        private readonly float _lfAlpha;

        // Gentle quadrature LFOs on 4 delay lines break up resonant standing modes on sustained vocal notes.
        private readonly float[] _lfoPhase = new float[N];
        private readonly float[] _lfoInc = new float[N];
        private readonly float _lfoDepthSamples;

        private readonly float _width;
        private readonly float _erNorm;
        private readonly float _lateNorm;
        private readonly AllPassDiffuser _ap1;
        private readonly AllPassDiffuser _ap2;
        private float _sendHpZ;
        private readonly float _sendHpAlpha;
        private float _erLpL, _erLpR;
        private readonly float _erLpAlpha;

        public StereoSpaceEngine(int sampleRate, AcousticSpaceProfile p)
        {
            double srScale = sampleRate / 44100.0;
            // Scale delay line geometry subtly with room size (0.82x for small studio .. 1.25x for large concert hall).
            double sizeScale = Math.Clamp(0.75 + p.Rt60MidSec * 0.23, 0.80, 1.28);

            // Two prime Schroeder all-pass diffusers smooth the early->late scatter without adding coloration or gain shift.
            _ap1 = new AllPassDiffuser((int)Math.Round(211 * srScale), 0.56f);
            _ap2 = new AllPassDiffuser((int)Math.Round(503 * srScale), 0.52f);

            // Early reflections + pre-delay ring buffer.
            double preMs = p.PreDelayMs;
            double maxErMs = preMs + EarlyTapsSpec[^1].Ms * Math.Clamp(sizeScale, 0.8, 1.25) + 10.0;
            int erBufLen = Math.Max(64, (int)Math.Ceiling(maxErMs * 0.001 * sampleRate) + 4);
            _erBuf = new float[erBufLen];
            _erOffsets = new int[EarlyTapsSpec.Length];
            _erGainL = new float[EarlyTapsSpec.Length];
            _erGainR = new float[EarlyTapsSpec.Length];

            double erEnergy = 0;
            double erScale = Math.Clamp(sizeScale, 0.75, 1.25);
            for (int i = 0; i < EarlyTapsSpec.Length; i++)
            {
                double tapMs = preMs + EarlyTapsSpec[i].Ms * erScale;
                _erOffsets[i] = Math.Clamp((int)Math.Round(tapMs * 0.001 * sampleRate), 1, erBufLen - 2);
                // Attenuate early taps slightly faster in tight rooms than big halls.
                double decay = Math.Pow(10.0, -3.0 * (tapMs * 0.001) / Math.Max(0.4, p.Rt60MidSec));
                float gl = (float)(EarlyTapsSpec[i].GainL * decay);
                float gr = (float)(EarlyTapsSpec[i].GainR * decay);
                _erGainL[i] = gl;
                _erGainR[i] = gr;
                erEnergy += 0.5 * (gl * gl + gr * gr);
            }
            _erNorm = erEnergy > 1e-6 ? (float)(1.0 / Math.Sqrt(erEnergy)) : 1f;
            _lateFeedOffset = Math.Clamp((int)Math.Round((preMs + 6.0) * 0.001 * sampleRate), 1, erBufLen - 2);

            // Send high-pass @ 140 Hz keeps muddy chest sub-bass out of the reverb wash.
            _sendHpAlpha = (float)Math.Exp(-2.0 * Math.PI * 140.0 / sampleRate);
            // Warm early-reflection wall absorption LP @ 5.5 kHz.
            _erLpAlpha = (float)(1.0 - Math.Exp(-2.0 * Math.PI * 5500.0 / sampleRate));

            // Crossover frequencies inside FDN damping filters: Low < 420 Hz, High > 2800 Hz.
            _lfAlpha = (float)(1.0 - Math.Exp(-2.0 * Math.PI * 420.0 / sampleRate));
            _hfAlpha = (float)(1.0 - Math.Exp(-2.0 * Math.PI * 2800.0 / sampleRate));
            _lfoDepthSamples = (float)(0.00011 * sampleRate); // ~5 samples @ 48 kHz (imperceptible pitch, eliminates ringing)
            _width = (float)p.StereoWidth;

            double meanLoopPower = 0;
            for (int i = 0; i < N; i++)
            {
                int len = Math.Max(64, (int)Math.Round(BaseFdn44k[i] * srScale * sizeScale));
                int bufLen = len + 16; // headroom for modulated fractional read
                _lines[i] = new float[bufLen];
                _baseDelay[i] = len;

                double delaySec = len / (double)sampleRate;
                // Exact physical FDN decay gain g = 10^(-3 * delaySec / RT60).
                double gm = Math.Pow(10.0, -3.0 * delaySec / Math.Max(0.25, p.Rt60MidSec));
                double gh = Math.Pow(10.0, -3.0 * delaySec / Math.Max(0.20, p.Rt60HighSec));
                double gl = Math.Pow(10.0, -3.0 * delaySec / Math.Max(0.25, p.Rt60LowSec));

                _gMid[i] = (float)Math.Clamp(gm, 0.1, 0.992);
                // Ratio of high/low gain relative to mid gain (clamped strictly <= 0.994 overall stability!).
                _gHighRatio[i] = (float)Math.Clamp(gh / Math.Max(1e-4, gm), 0.35, 1.05);
                _gLowRatio[i] = (float)Math.Clamp(gl / Math.Max(1e-4, gm), 0.55, 1.08);
                if (_gMid[i] * _gHighRatio[i] > 0.994f) _gHighRatio[i] = 0.994f / _gMid[i];
                if (_gMid[i] * _gLowRatio[i] > 0.994f) _gLowRatio[i] = 0.994f / _gMid[i];

                // Vocal-weighted effective round-trip loop gain for analytical IR RMS normalization.
                double gEff = _gMid[i] * (0.18 * _gLowRatio[i] + 0.62 + 0.20 * _gHighRatio[i]);
                meanLoopPower += gEff * gEff;

                _lfoPhase[i] = i * 0.785398f;
                float hz = 0.37f + i * 0.083f;
                _lfoInc[i] = (float)(2.0 * Math.PI * hz / sampleRate);
            }

            // Analytical per-channel RMS of the orthogonal 8x8 FDN + Mid/Side width for unit-RMS broadband input:
            // E_total = gamma / (1 - gamma); per-channel rawL (4 taps * 0.5) captures 1/8 of E_total;
            // M/S width scales per-channel power by 0.5*(1 + w^2). Dividing by this exact RMS guarantees
            // WetMix directly reflects true musical wet-to-dry RMS across every room size (0.4s..2.6s) & width!
            double gamma = Math.Clamp(meanLoopPower / N, 0.05, 0.96);
            double widthPower = 0.5 * (1.0 + _width * _width);
            double fdnPerChannelRms = Math.Sqrt((1.0 / 8.0) * (gamma / (1.0 - gamma)) * widthPower);
            _lateNorm = (float)Math.Clamp(1.0 / Math.Max(0.12, fdnPerChannelRms), 0.45, 3.8);
        }

        public void Process(float drySample, out float earlyL, out float earlyR, out float lateL, out float lateR)
        {
            // High-pass reverb send slightly so low-end rumble never muddies the space.
            float hpZ = _sendHpAlpha * _sendHpZ + (1f - _sendHpAlpha) * drySample;
            _sendHpZ = MathF.Abs(hpZ) < 1e-18f ? 0f : hpZ;
            float send = drySample - _sendHpZ;

            int erLen = _erBuf.Length;
            _erBuf[_erIdx] = send;

            // 1. Stereo Early Reflections
            float el = 0f, er = 0f;
            for (int t = 0; t < _erOffsets.Length; t++)
            {
                int rIdx = _erIdx - _erOffsets[t];
                if (rIdx < 0) rIdx += erLen;
                float s = _erBuf[rIdx];
                el += s * _erGainL[t];
                er += s * _erGainR[t];
            }
            el *= _erNorm;
            er *= _erNorm;
            float lpL = _erLpL + _erLpAlpha * (el - _erLpL);
            float lpR = _erLpR + _erLpAlpha * (er - _erLpR);
            _erLpL = MathF.Abs(lpL) < 1e-18f ? 0f : lpL;
            _erLpR = MathF.Abs(lpR) < 1e-18f ? 0f : lpR;
            earlyL = _erLpL;
            earlyR = _erLpR;

            // Feed late FDN through two all-pass diffusers after pre-delay so the tail blooms smoothly without comb coloration.
            int lateIdx = _erIdx - _lateFeedOffset;
            if (lateIdx < 0) lateIdx += erLen;
            float lateIn = _ap2.Process(_ap1.Process(_erBuf[lateIdx]));

            if (++_erIdx == erLen) _erIdx = 0;

            // 2. Read 8 modulated FDN delay lines (double-precision wrap prevents float32 -1e-7 + len == len overrun!).
            Span<float> tap = stackalloc float[N];
            for (int i = 0; i < N; i++)
            {
                var line = _lines[i];
                int len = line.Length;
                _lfoPhase[i] += _lfoInc[i];
                if (_lfoPhase[i] > 6.2831853f) _lfoPhase[i] -= 6.2831853f;
                double mod = Math.Sin(_lfoPhase[i]) * _lfoDepthSamples;
                double readPos = _writeIdx[i] - (_baseDelay[i] + mod);
                while (readPos < 0.0) readPos += len;
                while (readPos >= len) readPos -= len;
                int i0 = (int)readPos;
                if (i0 < 0 || i0 >= len) i0 = 0;
                float frac = (float)(readPos - i0);
                int i1 = i0 + 1;
                if (i1 >= len) i1 = 0;
                float x = line[i0] + frac * (line[i1] - line[i0]);

                // 3-band split: low (<420 Hz), mid (420..2800 Hz), high (>2800 Hz) with subnormal flush.
                float lf = _lfState[i] + _lfAlpha * (x - _lfState[i]);
                float hf = _hfState[i] + _hfAlpha * (x - _hfState[i]);
                _lfState[i] = MathF.Abs(lf) < 1e-18f ? 0f : lf;
                _hfState[i] = MathF.Abs(hf) < 1e-18f ? 0f : hf;
                float low = _lfState[i];
                float high = x - _hfState[i];
                float mid = _hfState[i] - low;
                float damped = (mid + low * _gLowRatio[i] + high * _gHighRatio[i]) * _gMid[i];
                tap[i] = MathF.Abs(damped) < 1e-18f ? 0f : damped;
            }

            // 3. Orthogonal 8x8 Fast Walsh-Hadamard transform (invSqrt8 = 1/sqrt(8) = 0.35355339).
            // Stage 1 (pairs)
            float a0 = tap[0] + tap[1], a1 = tap[0] - tap[1];
            float a2 = tap[2] + tap[3], a3 = tap[2] - tap[3];
            float a4 = tap[4] + tap[5], a5 = tap[4] - tap[5];
            float a6 = tap[6] + tap[7], a7 = tap[6] - tap[7];
            // Stage 2 (quads)
            float b0 = a0 + a2, b1 = a1 + a3, b2 = a0 - a2, b3 = a1 - a3;
            float b4 = a4 + a6, b5 = a5 + a7, b6 = a4 - a6, b7 = a5 - a7;
            // Stage 3 (octets)
            const float norm = 0.35355339f;
            Span<float> mixed = stackalloc float[N];
            mixed[0] = (b0 + b4) * norm;
            mixed[1] = (b1 + b5) * norm;
            mixed[2] = (b2 + b6) * norm;
            mixed[3] = (b3 + b7) * norm;
            mixed[4] = (b0 - b4) * norm;
            mixed[5] = (b1 - b5) * norm;
            mixed[6] = (b2 - b6) * norm;
            mixed[7] = (b3 - b7) * norm;

            const float inScale = 0.35355339f;
            for (int i = 0; i < N; i++)
            {
                float wVal = mixed[i] + lateIn * InputSigns[i] * inScale;
                _lines[i][_writeIdx[i]] = MathF.Abs(wVal) < 1e-18f ? 0f : wVal;
                if (++_writeIdx[i] == _lines[i].Length) _writeIdx[i] = 0;
            }

            // 4. Decorrelated stereo output normalized by analytical FDN IR RMS so WetMix is physically calibrated across all room sizes.
            float rawL = (tap[0] - tap[2] + tap[4] - tap[6]) * 0.50f;
            float rawR = (tap[1] - tap[3] + tap[5] - tap[7]) * 0.50f;
            float midOut = 0.5f * (rawL + rawR);
            float sideOut = 0.5f * (rawL - rawR) * _width;
            lateL = (midOut + sideOut) * _lateNorm;
            lateR = (midOut - sideOut) * _lateNorm;

            // Also apply width to early reflections so mono venues stay cohesive.
            float eMid = 0.5f * (earlyL + earlyR);
            float eSide = 0.5f * (earlyL - earlyR) * _width;
            earlyL = eMid + eSide;
            earlyR = eMid - eSide;
        }
    }
}

/// <summary>Immutable published polish buffer pairing the rendered stereo samples with their exact key and mic channel.</summary>
public sealed record PolishedVocal(string Key, MicChannel Channel, float[] Stereo);

/// <summary>
/// Single-worker, cooperatively-cancellable cache for pre-rendered polished stereo vocal buffers.
/// Guarantees at most ONE render executes at a time (preventing ThreadPool storms / multi-GB RAM spikes),
/// tracks render failures separately from valid buffers (never publishing empty silence on error),
/// and publishes channel-tagged snapshots atomically for lock-free reads from the WASAPI audio thread.
/// </summary>
public sealed class VocalPolishCache : IDisposable
{
    private readonly record struct RenderRequest(string Key, MicChannel Channel, Func<CancellationToken, float[]> Render);

    private readonly object _lock = new();
    private volatile PolishedVocal? _current;
    private string? _inFlightKey;
    private string? _failedKey;
    private volatile int _inFlightFlag;
    private RenderRequest? _pending;
    private bool _workerRunning;
    private CancellationTokenSource? _renderCts;
    private volatile bool _disposed;

    public PolishedVocal? Current => _current;
    public float[]? Buffer => _current?.Stereo;
    public string? ReadyKey => _current?.Key;
    public string? FailedKey => _failedKey;
    public bool IsBusy => _inFlightFlag != 0;

    /// <summary>
    /// Requests a background render for <paramref name="key"/> and <paramref name="channel"/>.
    /// Identical already-ready, already-in-flight, or already-failed keys are ignored unless <paramref name="force"/> is true.
    /// Newer keys cooperatively cancel any stale in-flight render without spawning extra concurrent threads.
    /// </summary>
    public void RequestRender(string key, MicChannel channel, Func<CancellationToken, float[]> renderFactory, bool force = false)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (_disposed) return;
            if (!force)
            {
                if (_current != null && _current.Key == key && !_workerRunning) return;
                if (_workerRunning && _inFlightKey == key) return;
                if (_failedKey == key && !_workerRunning) return;
            }
            // If channel changed, immediately clear incompatible buffer so playback never plays the wrong mic channel.
            if (_current != null && _current.Channel != channel)
                _current = null;
            _failedKey = null;
            _pending = new RenderRequest(key, channel, renderFactory);
            _inFlightKey = key;
            _inFlightFlag = 1;
            try { _renderCts?.Cancel(); } catch { }
            if (!_workerRunning)
            {
                _workerRunning = true;
                _ = Task.Run(WorkerLoop);
            }
        }
    }

    private void WorkerLoop()
    {
        while (true)
        {
            RenderRequest req;
            CancellationTokenSource cts;
            lock (_lock)
            {
                if (_disposed || _pending == null)
                {
                    _workerRunning = false;
                    _inFlightKey = null;
                    _inFlightFlag = 0;
                    return;
                }
                req = _pending.Value;
                _pending = null;
                _inFlightKey = req.Key;
                cts = new CancellationTokenSource();
                _renderCts = cts;
            }

            float[]? result = null;
            bool completed = false;
            bool failed = false;
            try
            {
                result = req.Render(cts.Token);
                completed = !cts.IsCancellationRequested && !_disposed && result != null;
            }
            catch (OperationCanceledException)
            {
                completed = false;
            }
            catch
            {
                // Record failure separately rather than publishing an empty buffer (preserves dry vocal fallback!).
                failed = !cts.IsCancellationRequested && !_disposed;
            }

            lock (_lock)
            {
                if (ReferenceEquals(_renderCts, cts)) _renderCts = null;
                cts.Dispose();
                if (completed && !_disposed && _pending == null)
                {
                    _current = new PolishedVocal(req.Key, req.Channel, result!);
                    _failedKey = null;
                }
                else if (failed && !_disposed && _pending == null)
                {
                    _failedKey = req.Key;
                }
                if (_disposed || _pending == null)
                {
                    _workerRunning = false;
                    _inFlightKey = null;
                    _inFlightFlag = 0;
                    return;
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _pending = null;
            _current = null;
            _inFlightKey = null;
            _failedKey = null;
            _inFlightFlag = 0;
            try { _renderCts?.Cancel(); } catch { }
        }
    }
}
