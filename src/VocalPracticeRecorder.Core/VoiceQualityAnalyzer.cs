using System.Numerics;

namespace VocalPracticeRecorder.Core;

/// <summary>Neutral physical descriptor of the current vocal production state (never a judgemental score).</summary>
public enum VoiceCharacter
{
    Silent,
    Breathy,       // 气声偏多 (low harmonic-to-noise purity)
    LightHead,     // 轻薄头声 (clean, thin low-harmonic slope, low ring)
    BrightLightMix,// 亮芯轻混 (clean, lighter weight, strong 2.5-4kHz ring)
    WarmModal,     // 温厚偏暖 (clean, medium weight, warm/low ring)
    BalancedRing,  // 饱满集中 (clean, medium weight, strong 2.5-4kHz ring)
    HeavyPressed,  // 厚重偏紧 (very flat/rising low-mid harmonic slope, low ring)
    BrightPressed, // 强闭合偏亮 (very flat/rising low-mid harmonic slope, high ring)
}

/// <summary>
/// Immutable per-frame acoustic decomposition of a voiced singing note.
/// Designed as a single source of truth shared between real-time vocal monitoring (Phase A)
/// and offline editor note inspection with speaker-bleed cancellation (Phase B).
/// </summary>
public sealed class VoiceQualityReading
{
    /// <summary>Covers down to C2 (65 Hz) all the way past 5.4 kHz so low male notes never truncate the 2.5-4 kHz ring band.</summary>
    public const int MaxHarmonics = 84;

    public static readonly VoiceQualityReading Silent = new()
    {
        IsVoiced = false,
        Character = VoiceCharacter.Silent,
        HarmonicCount = 0,
        HarmonicsDb = [],
        HarmonicFreqsHz = [],
        NoiseFloorDb = [],
    };

    public bool IsVoiced { get; init; }
    public double FrequencyHz { get; init; }

    // --- Raw physical acoustic metrics (in dB) ---

    /// <summary>Pitch-synchronous harmonic-to-noise ratio across the vocal band (dB). Higher = cleaner vocal fold closure.</summary>
    public double HnrDb { get; init; }

    /// <summary>Real Cepstral Peak Prominence above regression baseline (dB, Hillenbrand 1994).</summary>
    public double CppDb { get; init; }

    /// <summary>H1 - H2 level difference (dB). Larger positive = thinner/softer; negative = heavier/more pressed.</summary>
    public double H1MinusH2Db { get; init; }

    /// <summary>Low-order harmonic slope across H1..H4 (&lt;= 1.9 kHz) in dB/octave — strictly decoupled from 2.5-4 kHz Twang/Ring.</summary>
    public double HarmonicSlopeDbPerOct { get; init; }

    /// <summary>Total excess energy of low-order body harmonics H2..H4 (&lt;= 1.9 kHz) minus H1 energy (dB). High in M1 chest, low in M2 head.</summary>
    public double LowBodyVsH1Db { get; init; }

    /// <summary>Excess harmonic energy in 2.4-4.2 kHz vs 0-2.2 kHz core (dB, Singing Power / Twang Ring Ratio).</summary>
    public double RingRatioDb { get; init; }

    // --- Normalized 0..1 muscle-lever axes for direct visual feedback ---

    /// <summary>0 = very breathy/leaky, 1 = cleanly adducted harmonic tone.</summary>
    public double Purity { get; init; }

    /// <summary>0 = thin head/M2 (hollow H2..H4), ~0.55 = balanced chest-mix, 1 = heavy chest / M1 pressed (strong H2..H4).</summary>
    public double Weight { get; init; }

    /// <summary>0 = dark/muffled, 1 = focused 2.5-4 kHz ring / Twang projection (independent of chest weight).</summary>
    public double Ring { get; init; }

    // --- Perceptual 4-band sound composition (sum ~= 1 when voiced) ---

    /// <summary>Fundamental H1 energy (strong in both head voice and chest voice).</summary>
    public double BandLow { get; init; }
    /// <summary>Harmonic body H2..2.4 kHz (rich in chest/modal voice, hollowed out in chest-less head voice).</summary>
    public double BandMid { get; init; }
    /// <summary>Projection ring / Twang harmonics (2.4 .. 4.5 kHz).</summary>
    public double BandRing { get; init; }
    /// <summary>Non-harmonic breath / air noise component (&gt; 1.2 kHz).</summary>
    public double BandAir { get; init; }

    /// <summary>Confidence 0..1 (reduced when external speaker bleed is detected).</summary>
    public double Confidence { get; init; } = 1.0;

    public VoiceCharacter Character { get; init; }

    // --- Pitch-synchronous harmonic comb data (normalized so max harmonic = 0 dB, floor clamped at -54 dB) ---

    public int HarmonicCount { get; init; }
    public float[] HarmonicFreqsHz { get; init; } = [];
    public float[] HarmonicsDb { get; init; } = [];
    public float[] NoiseFloorDb { get; init; } = [];

    public static string LabelFor(VoiceCharacter c) => c switch
    {
        VoiceCharacter.Breathy => "气声偏多",
        VoiceCharacter.LightHead => "轻薄头声",
        VoiceCharacter.BrightLightMix => "亮芯头声",
        VoiceCharacter.WarmModal => "温厚胸混",
        VoiceCharacter.BalancedRing => "饱满胸混",
        VoiceCharacter.HeavyPressed => "厚重胸声",
        VoiceCharacter.BrightPressed => "强胸亮芯",
        _ => "--",
    };

    public static VoiceCharacter Classify(double purity, double weight, double ring)
    {
        if (purity < 0.36) return VoiceCharacter.Breathy;
        if (weight > 0.74) return ring >= 0.45 ? VoiceCharacter.BrightPressed : VoiceCharacter.HeavyPressed;
        if (weight < 0.36) return ring >= 0.45 ? VoiceCharacter.BrightLightMix : VoiceCharacter.LightHead;
        return ring >= 0.45 ? VoiceCharacter.BalancedRing : VoiceCharacter.WarmModal;
    }
}

/// <summary>
/// Pitch-synchronous vocal quality &amp; harmonic composition analyzer.
/// Uses a 3-term Blackman window (-58 dB sidelobes) zero-padded to 4096-pt FFT (~11.7 Hz/bin at 48 kHz)
/// to measure harmonic comb peaks, inter-harmonic noise floor, Comb HNR, Hillenbrand real CPP,
/// pitch-invariant harmonic slope, H1-H2, and 2.4-4.2 kHz excess harmonic Ring ratio.
/// Reuses all internal scratch buffers for zero steady-state GC pressure during live monitoring.
/// </summary>
public sealed class VoiceQualityAnalyzer
{
    public const int DefaultWindowSamples = 2048;
    public const int DefaultFftSize = 4096;
    private const double MinCombFreqHz = 60.0;
    private const double MaxCombFreqHz = 5600.0;
    private const double FloorDb = -54.0;
    private const double Eps = 1e-18;

    private readonly int _sampleRate;
    private readonly int _windowSize;
    private readonly int _fftSize;
    private readonly int _cepFftSize;
    private readonly double _cepSampleRate;
    private readonly double _binHz;
    private readonly double[] _window;
    private readonly Complex[] _fftBuf;
    private readonly Complex[] _cepBuf;
    private readonly double[] _power;
    private readonly double[] _logSpec;

    // Temporary per-call arrays (reused inside Analyze, copied into immutable reading).
    private readonly float[] _tmpFreqs = new float[VoiceQualityReading.MaxHarmonics];
    private readonly float[] _tmpHarmDb = new float[VoiceQualityReading.MaxHarmonics];
    private readonly float[] _tmpNoiseDb = new float[VoiceQualityReading.MaxHarmonics];
    private readonly double[] _tmpHarmPow = new double[VoiceQualityReading.MaxHarmonics];
    private readonly double[] _tmpExcessPow = new double[VoiceQualityReading.MaxHarmonics];
    private readonly double[] _tmpValleyDensity = new double[VoiceQualityReading.MaxHarmonics];

    public int SampleRate => _sampleRate;
    public int WindowSize => _windowSize;

    public VoiceQualityAnalyzer(int sampleRate)
    {
        if (sampleRate < 8000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        _sampleRate = sampleRate;
        // Target ~42-46 ms analysis window so low pitches get clean harmonic separation while staying snappy live.
        _windowSize = sampleRate >= 32000 ? DefaultWindowSamples : 1024;
        _fftSize = _windowSize * 2;
        _binHz = (double)sampleRate / _fftSize;
        // Restrict real cepstrum to the vocal harmonic band (~0..6 kHz) so 6..24 kHz mic self-noise
        // never dilutes CPP on 44.1/48 kHz recordings (and makes the IFFT 4x faster).
        int cepDiv = sampleRate >= 32000 ? 4 : (sampleRate >= 18000 ? 2 : 1);
        _cepFftSize = Math.Max(256, _fftSize / cepDiv);
        _cepSampleRate = _cepFftSize * _binHz;

        _window = new double[_windowSize];
        double winSumSq = 0;
        for (int i = 0; i < _windowSize; i++)
        {
            double phase = 2.0 * Math.PI * i / (_windowSize - 1);
            // 3-term Blackman window (-58 dB sidelobes keeps inter-harmonic noise floor uncontaminated by leakage).
            double w = 0.42 - 0.50 * Math.Cos(phase) + 0.08 * Math.Cos(2.0 * phase);
            _window[i] = w;
            winSumSq += w * w;
        }
        double norm = 1.0 / Math.Sqrt(winSumSq);
        for (int i = 0; i < _windowSize; i++) _window[i] *= norm;

        _fftBuf = new Complex[_fftSize];
        _cepBuf = new Complex[_cepFftSize];
        _power = new double[_fftSize / 2 + 1];
        _logSpec = new double[_fftSize / 2 + 1];
    }

    /// <summary>
    /// Analyzes the latest <see cref="WindowSize"/> samples of <paramref name="mono"/> at known pitch <paramref name="f0Hz"/>.
    /// </summary>
    public VoiceQualityReading Analyze(ReadOnlySpan<float> mono, double f0Hz, double pitchClarity = 0.95, double confidence = 1.0)
    {
        if (f0Hz < MinCombFreqHz || f0Hz > 1400.0 || mono.Length < Math.Min(_windowSize, 512))
            return VoiceQualityReading.Silent;

        int useLen = Math.Min(mono.Length, _windowSize);
        var slice = mono[^useLen..];

        // 1. Remove DC and apply Blackman window (centered if shorter than _windowSize).
        double mean = 0;
        for (int i = 0; i < useLen; i++) mean += slice[i];
        mean /= useLen;

        Array.Clear(_fftBuf);
        if (useLen == _windowSize)
        {
            for (int i = 0; i < _windowSize; i++)
                _fftBuf[i] = new Complex((slice[i] - mean) * _window[i], 0);
        }
        else
        {
            double scale = (double)(_windowSize - 1) / Math.Max(1, useLen - 1);
            for (int i = 0; i < useLen; i++)
            {
                int wi = Math.Clamp((int)Math.Round(i * scale), 0, _windowSize - 1);
                _fftBuf[i] = new Complex((slice[i] - mean) * _window[wi], 0);
            }
        }

        Fft.Transform(_fftBuf, inverse: false);

        int half = _fftSize / 2;
        double maxPower = 0;
        for (int k = 0; k <= half; k++)
        {
            double re = _fftBuf[k].Real, im = _fftBuf[k].Imaginary;
            double p = re * re + im * im;
            _power[k] = p;
            if (p > maxPower) maxPower = p;
            _logSpec[k] = 10.0 * Math.Log10(p + Eps);
        }
        if (maxPower < 1e-11) return VoiceQualityReading.Silent;

        // 2. Real Cepstral Peak Prominence (Hillenbrand 1994) around fundamental quefrency.
        double cppDb = ComputeCpp(f0Hz);

        // 3. Pitch-synchronous harmonic comb + inter-harmonic valley noise floor.
        double nyqLimit = Math.Min(MaxCombFreqHz, _sampleRate * 0.44);
        int maxH = Math.Min(VoiceQualityReading.MaxHarmonics, (int)Math.Floor(nyqLimit / f0Hz));
        if (maxH < 2) return VoiceQualityReading.Silent;

        double spacingBins = f0Hz / _binHz;
        int searchRadius = Math.Clamp((int)Math.Floor(spacingBins * 0.18), 1, 3);
        // Blackman 2x-padded main lobe captures >99% of sinusoidal energy inside peak +/- 2 bins.
        int lobeHalf = spacingBins >= 6.5 ? 2 : 1;
        int lobeWidth = 2 * lobeHalf + 1;

        double maxHarmPow = Eps;
        double totalHarmExcess = 0;
        double totalBandNoise = 0;
        double coreHarmPow = 0;
        double ringHarmPow = 0;
        double lowBandPow = 0;
        double midBandPow = 0;
        double ringBandPow = 0;
        double h1ExcessPow = 0;
        double lowBodyExcessPow = 0;

        for (int h = 1; h <= maxH; h++)
        {
            double freq = h * f0Hz;
            int expectedBin = (int)Math.Round(freq / _binHz);
            int lo = Math.Max(1, expectedBin - searchRadius);
            int hi = Math.Min(half - 1, expectedBin + searchRadius);

            int peakBin = lo;
            double peakVal = _power[lo];
            for (int k = lo + 1; k <= hi; k++)
            {
                if (_power[k] > peakVal) { peakVal = _power[k]; peakBin = k; }
            }

            double harmSum = 0;
            int k0 = Math.Max(1, peakBin - lobeHalf);
            int k1 = Math.Min(half - 1, peakBin + lobeHalf);
            for (int k = k0; k <= k1; k++) harmSum += _power[k];

            // Sample inter-harmonic valley between h and h+1 (or h-1 and h for the last harmonic).
            double valleyCenter = h < maxH ? (h + 0.5) * spacingBins : (h - 0.5) * spacingBins;
            double valleyDensity = SampleValleyDensity(valleyCenter, spacingBins, half);

            double excess = Math.Max(0.0, harmSum - valleyDensity * lobeWidth);

            int idx = h - 1;
            _tmpFreqs[idx] = (float)freq;
            _tmpHarmPow[idx] = harmSum;
            _tmpExcessPow[idx] = excess;
            _tmpValleyDensity[idx] = valleyDensity;

            if (harmSum > maxHarmPow) maxHarmPow = harmSum;

            // Accumulate Comb HNR and band composition up to 5.2 kHz.
            totalHarmExcess += excess;
            totalBandNoise += valleyDensity * spacingBins;

            if (freq <= 2200.0) coreHarmPow += excess;
            else if (freq >= 2400.0 && freq <= 4200.0) ringHarmPow += excess;

            // Separate H1 (fundamental, present in both head and chest) from H2..2.4kHz harmonic body (rich in M1 chest, hollow in M2 head).
            if (h == 1)
            {
                h1ExcessPow = excess;
                lowBandPow += excess;
            }
            else if (freq < 2400.0)
            {
                midBandPow += excess;
                // Strictly low-order chest-body harmonics (H2..H4 up to 1.9 kHz) — never contaminated by 2.4-4.2 kHz Twang/Ring!
                if (h <= 4 && freq <= 1900.0)
                    lowBodyExcessPow += excess;
            }
            else if (freq <= 4500.0)
            {
                ringBandPow += excess;
            }
        }

        // Broadband high-frequency air/aspiration noise above 1.2 kHz (computed from inter-harmonic valleys + 5.6..8.0 kHz).
        double airNoisePow = 0;
        for (int h = 1; h <= maxH; h++)
        {
            if (h * f0Hz >= 1200.0)
                airNoisePow += _tmpValleyDensity[h - 1] * spacingBins;
        }
        int airLo = Math.Min(half - 1, (int)Math.Ceiling(Math.Max(maxH * f0Hz, 5600.0) / _binHz));
        int airHi = Math.Min(half - 1, (int)Math.Floor(Math.Min(8000.0, _sampleRate * 0.44) / _binHz));
        if (airHi > airLo + 4)
        {
            double hiSum = 0;
            for (int k = airLo; k <= airHi; k++) hiSum += _power[k];
            airNoisePow += hiSum;
            totalBandNoise += hiSum * 0.5; // aspiration hiss above 5.6 kHz also contributes to perceived breathiness
        }

        // Normalize harmonic & noise floor dB arrays relative to loudest harmonic (= 0 dB).
        double refDb = 10.0 * Math.Log10(maxHarmPow + Eps);
        var freqs = new float[maxH];
        var harmDb = new float[maxH];
        var noiseDb = new float[maxH];
        for (int i = 0; i < maxH; i++)
        {
            freqs[i] = _tmpFreqs[i];
            harmDb[i] = (float)Math.Clamp(10.0 * Math.Log10(_tmpHarmPow[i] + Eps) - refDb, FloorDb, 0.0);
            // Scale noise floor density to equivalent lobe energy so visual noise floor sits at the exact same scale as stems.
            double nEq = _tmpValleyDensity[i] * lobeWidth;
            noiseDb[i] = (float)Math.Clamp(10.0 * Math.Log10(nEq + Eps) - refDb, FloorDb, 0.0);
        }

        // 4. Derive raw physical metrics.
        double hnrDb = Math.Clamp(10.0 * Math.Log10((totalHarmExcess + 1e-15) / (totalBandNoise + 1e-15)), -6.0, 42.0);
        double h1MinusH2 = harmDb[0] - harmDb[1];
        double slopeDbPerOct = ComputeLowOrderSlopeDbPerOct(harmDb, freqs, maxH);
        double lowBodyVsH1Db = Math.Clamp(10.0 * Math.Log10((lowBodyExcessPow + 1e-15) / (h1ExcessPow + 1e-15)), -26.0, 14.0);
        double ringRatioDb = Math.Clamp(10.0 * Math.Log10((ringHarmPow + 1e-15) / (coreHarmPow + 1e-15)), -45.0, 6.0);

        // 5. Map raw physical metrics to 0..1 muscle-lever axes.
        // Purity: driven primarily by Comb HNR (stays accurate even for clean 1-harmonic head voice!),
        // supported by vocal-band CPP & YIN clarity for multi-harmonic modal voices.
        double hnrNorm = Normalize(hnrDb, 5.0, 26.0);
        double cppNorm = Normalize(cppDb, 3.5, 16.0);
        double clarityNorm = Normalize(pitchClarity, 0.72, 0.96);
        double cppWeight = lowBodyVsH1Db < -11.0 ? 0.08 : 0.25;
        double purity = Math.Clamp(hnrNorm * (0.85 - cppWeight) + cppNorm * cppWeight + clarityNorm * 0.15, 0.0, 1.0);

        // Weight (M1 chest thickness vs M2 head thinness) — STRICTLY derived from low-order H1..H4 (<= 1.9 kHz)
        // so bright epilaryngeal Twang (2.5-4 kHz) on a thin head voice NEVER masquerades as chest thickness!
        double bodyNorm = Normalize(lowBodyVsH1Db, -16.0, 5.5);
        double slopeNorm = Normalize(slopeDbPerOct, -19.0, -1.5);
        double h1h2Norm = Normalize(-h1MinusH2, -16.0, 5.0);
        double weight = Math.Clamp(bodyNorm * 0.48 + slopeNorm * 0.27 + h1h2Norm * 0.25, 0.0, 1.0);

        // Ring (2.4-4.2 kHz epilaryngeal Twang / Singer's Formant projection — independent of chest weight).
        double ring = Normalize(ringRatioDb, -32.0, -7.0);

        // 6. Perceptual 4-band composition: H1 (基) / H2..2.4kHz (体) / 2.4..4.5kHz (芯) / Air noise (气).
        double aLow = Math.Sqrt(Math.Max(0, lowBandPow));
        double aMid = Math.Sqrt(Math.Max(0, midBandPow));
        double aRing = Math.Sqrt(Math.Max(0, ringBandPow)) * 1.45;
        double aAir = Math.Sqrt(Math.Max(0, airNoisePow)) * 1.35;
        double aSum = aLow + aMid + aRing + aAir;
        if (aSum <= 1e-12) aSum = 1.0;

        var character = VoiceQualityReading.Classify(purity, weight, ring);

        return new VoiceQualityReading
        {
            IsVoiced = true,
            FrequencyHz = f0Hz,
            HnrDb = hnrDb,
            CppDb = cppDb,
            H1MinusH2Db = h1MinusH2,
            HarmonicSlopeDbPerOct = slopeDbPerOct,
            LowBodyVsH1Db = lowBodyVsH1Db,
            RingRatioDb = ringRatioDb,
            Purity = purity,
            Weight = weight,
            Ring = ring,
            BandLow = aLow / aSum,
            BandMid = aMid / aSum,
            BandRing = aRing / aSum,
            BandAir = aAir / aSum,
            Confidence = Math.Clamp(confidence, 0.0, 1.0),
            Character = character,
            HarmonicCount = maxH,
            HarmonicFreqsHz = freqs,
            HarmonicsDb = harmDb,
            NoiseFloorDb = noiseDb,
        };
    }

    private double SampleValleyDensity(double centerBin, double spacingBins, int half)
    {
        // Stay clear of adjacent harmonic main lobes; take the lower-half median of candidate valley bins.
        int c = Math.Clamp((int)Math.Round(centerBin), 2, half - 2);
        int spread = Math.Clamp((int)Math.Floor(spacingBins * 0.18), 1, 5);
        int lo = Math.Max(1, c - spread);
        int hi = Math.Min(half - 1, c + spread);
        int count = hi - lo + 1;
        if (count <= 1) return _power[c];

        Span<double> vals = stackalloc double[11];
        int n = Math.Min(count, vals.Length);
        for (int i = 0; i < n; i++) vals[i] = _power[lo + i];
        // Insertion sort small span to take median (robust against isolated room resonances or bleed partials).
        for (int i = 1; i < n; i++)
        {
            double v = vals[i];
            int j = i - 1;
            while (j >= 0 && vals[j] > v) { vals[j + 1] = vals[j]; j--; }
            vals[j + 1] = v;
        }
        return vals[n / 2];
    }

    private double ComputeCpp(double f0Hz)
    {
        int cepHalf = _cepFftSize / 2;
        // Build real even log-power spectrum over [0 .. ~6 kHz] -> IFFT gives vocal-band real cepstrum.
        _cepBuf[0] = new Complex(_logSpec[0], 0);
        _cepBuf[cepHalf] = new Complex(_logSpec[cepHalf], 0);
        for (int k = 1; k < cepHalf; k++)
        {
            var c = new Complex(_logSpec[k], 0);
            _cepBuf[k] = c;
            _cepBuf[_cepFftSize - k] = c;
        }
        Fft.Transform(_cepBuf, inverse: true);

        // Vocal pitch quefrency range mapped to _cepSampleRate (~12 kHz -> 65..1350 Hz = bins 8..185).
        int qMin = Math.Max(6, (int)Math.Floor(_cepSampleRate / 1350.0));
        int qMax = Math.Min(cepHalf - 1, (int)Math.Ceiling(_cepSampleRate / 65.0));
        if (qMax <= qMin + 4) return 0;

        // Linear regression baseline over [qMin, qMax] (Hillenbrand 1994).
        double sumQ = 0, sumY = 0, sumQQ = 0, sumQY = 0;
        int n = qMax - qMin + 1;
        for (int q = qMin; q <= qMax; q++)
        {
            double y = 2.0 * _cepBuf[q].Real;
            sumQ += q;
            sumY += y;
            sumQQ += (double)q * q;
            sumQY += q * y;
        }
        double denom = n * sumQQ - sumQ * sumQ;
        double slope = Math.Abs(denom) > 1e-12 ? (n * sumQY - sumQ * sumY) / denom : 0;
        double intercept = (sumY - slope * sumQ) / n;

        // Peak tightly around the detected fundamental period q0 = _cepSampleRate / f0.
        double q0 = _cepSampleRate / f0Hz;
        int pLo = Math.Max(qMin, (int)Math.Floor(q0 * 0.88));
        int pHi = Math.Min(qMax, (int)Math.Ceiling(q0 * 1.12));
        double bestProm = 0;
        for (int q = pLo; q <= pHi; q++)
        {
            double y = 2.0 * _cepBuf[q].Real;
            double baseline = intercept + slope * q;
            double prom = y - baseline;
            if (prom > bestProm) bestProm = prom;
        }
        return Math.Clamp(bestProm, 0.0, 35.0);
    }

    private static double ComputeLowOrderSlopeDbPerOct(float[] harmDb, float[] freqs, int count)
    {
        // Fit linear slope of harmonic dB vs log2(harmonic index) strictly across H1..H4 (and <= 1.9 kHz).
        // Keeping this below 2 kHz ensures high-frequency Twang/Ring never pulls the glottal tilt flat on a thin head voice.
        double sumX = 0, sumY = 0, sumXX = 0, sumXY = 0;
        int n = 0;
        for (int i = 0; i < count && i < 4; i++)
        {
            if (i >= 2 && freqs[i] > 1900f) break;
            double x = Math.Log2(i + 1);
            double y = Math.Max(harmDb[i], -42.0);
            sumX += x;
            sumY += y;
            sumXX += x * x;
            sumXY += x * y;
            n++;
        }
        if (n < 2) return -12.0;
        double denom = n * sumXX - sumX * sumX;
        if (Math.Abs(denom) < 1e-12) return -12.0;
        return Math.Clamp((n * sumXY - sumX * sumY) / denom, -30.0, 8.0);
    }

    private static double Normalize(double value, double lo, double hi) =>
        Math.Clamp((value - lo) / (hi - lo), 0.0, 1.0);
}

/// <summary>
/// Exponentially smoothed real-time state holder for <see cref="VoiceQualityReading"/>,
/// plus a gentle harmonic peak-hold decay envelope so singers can visually compare muscular tweaks on the fly.
/// </summary>
public sealed class VoiceQualitySmoother
{
    private const double MetricAlpha = 0.24;     // ~80 ms time constant at 50 Hz hop
    private const double HarmRiseAlpha = 0.42;   // crisp attack when harmonics light up
    private const double HarmFallAlpha = 0.18;   // smooth decay on vibrato dips
    private const double PeakHoldDecayDbPerSec = 14.0;

    private bool _hasState;
    private double _lastVoicedTime = -10;
    private double _hnrDb, _cppDb, _h1h2, _slope, _lowBodyVsH1, _ringRatioDb;
    private double _purity, _weight, _ring;
    private double _bandLow, _bandMid, _bandRing, _bandAir;
    private readonly float[] _harmDb = new float[VoiceQualityReading.MaxHarmonics];
    private readonly float[] _noiseDb = new float[VoiceQualityReading.MaxHarmonics];
    private readonly float[] _peakHoldDb = new float[VoiceQualityReading.MaxHarmonics];
    private int _harmCount;

    public float[] CopyPeakHoldDb()
    {
        if (!_hasState || _harmCount <= 0) return [];
        var copy = new float[_harmCount];
        Array.Copy(_peakHoldDb, copy, _harmCount);
        return copy;
    }

    public void Reset()
    {
        _hasState = false;
        _harmCount = 0;
        _lastVoicedTime = -10;
    }

    public VoiceQualityReading Update(VoiceQualityReading raw, double nowSeconds, double dtSeconds = 0.02)
    {
        if (!raw.IsVoiced)
        {
            if (_hasState && (nowSeconds - _lastVoicedTime) > 0.35)
                Reset();
            return VoiceQualityReading.Silent;
        }

        bool resetHarmonics = !_hasState || (nowSeconds - _lastVoicedTime) > 0.35;
        _lastVoicedTime = nowSeconds;

        if (resetHarmonics)
        {
            _hasState = true;
            _hnrDb = raw.HnrDb;
            _cppDb = raw.CppDb;
            _h1h2 = raw.H1MinusH2Db;
            _slope = raw.HarmonicSlopeDbPerOct;
            _lowBodyVsH1 = raw.LowBodyVsH1Db;
            _ringRatioDb = raw.RingRatioDb;
            _purity = raw.Purity;
            _weight = raw.Weight;
            _ring = raw.Ring;
            _bandLow = raw.BandLow;
            _bandMid = raw.BandMid;
            _bandRing = raw.BandRing;
            _bandAir = raw.BandAir;
            _harmCount = raw.HarmonicCount;
            for (int i = 0; i < _harmCount; i++)
            {
                _harmDb[i] = raw.HarmonicsDb[i];
                _noiseDb[i] = raw.NoiseFloorDb[i];
                _peakHoldDb[i] = raw.HarmonicsDb[i];
            }
        }
        else
        {
            _hnrDb = Lerp(_hnrDb, raw.HnrDb, MetricAlpha);
            _cppDb = Lerp(_cppDb, raw.CppDb, MetricAlpha);
            _h1h2 = Lerp(_h1h2, raw.H1MinusH2Db, MetricAlpha);
            _slope = Lerp(_slope, raw.HarmonicSlopeDbPerOct, MetricAlpha);
            _lowBodyVsH1 = Lerp(_lowBodyVsH1, raw.LowBodyVsH1Db, MetricAlpha);
            _ringRatioDb = Lerp(_ringRatioDb, raw.RingRatioDb, MetricAlpha);
            _purity = Lerp(_purity, raw.Purity, MetricAlpha);
            _weight = Lerp(_weight, raw.Weight, MetricAlpha);
            _ring = Lerp(_ring, raw.Ring, MetricAlpha);
            _bandLow = Lerp(_bandLow, raw.BandLow, MetricAlpha);
            _bandMid = Lerp(_bandMid, raw.BandMid, MetricAlpha);
            _bandRing = Lerp(_bandRing, raw.BandRing, MetricAlpha);
            _bandAir = Lerp(_bandAir, raw.BandAir, MetricAlpha);

            int prevCount = _harmCount;
            _harmCount = raw.HarmonicCount;
            float decay = (float)(PeakHoldDecayDbPerSec * Math.Clamp(dtSeconds, 0.005, 0.2));
            for (int i = 0; i < _harmCount; i++)
            {
                float targetH = raw.HarmonicsDb[i];
                float targetN = raw.NoiseFloorDb[i];
                if (i >= prevCount)
                {
                    _harmDb[i] = targetH;
                    _noiseDb[i] = targetN;
                    _peakHoldDb[i] = targetH;
                }
                else
                {
                    double aH = targetH > _harmDb[i] ? HarmRiseAlpha : HarmFallAlpha;
                    _harmDb[i] = (float)Lerp(_harmDb[i], targetH, aH);
                    _noiseDb[i] = (float)Lerp(_noiseDb[i], targetN, MetricAlpha);
                    _peakHoldDb[i] = Math.Max(_harmDb[i], _peakHoldDb[i] - decay);
                }
            }
        }

        var hOut = new float[_harmCount];
        var nOut = new float[_harmCount];
        Array.Copy(_harmDb, hOut, _harmCount);
        Array.Copy(_noiseDb, nOut, _harmCount);

        return new VoiceQualityReading
        {
            IsVoiced = true,
            FrequencyHz = raw.FrequencyHz,
            HnrDb = _hnrDb,
            CppDb = _cppDb,
            H1MinusH2Db = _h1h2,
            HarmonicSlopeDbPerOct = _slope,
            LowBodyVsH1Db = _lowBodyVsH1,
            RingRatioDb = _ringRatioDb,
            Purity = _purity,
            Weight = _weight,
            Ring = _ring,
            BandLow = _bandLow,
            BandMid = _bandMid,
            BandRing = _bandRing,
            BandAir = _bandAir,
            Confidence = raw.Confidence,
            Character = VoiceQualityReading.Classify(_purity, _weight, _ring),
            HarmonicCount = _harmCount,
            HarmonicFreqsHz = raw.HarmonicFreqsHz,
            HarmonicsDb = hOut,
            NoiseFloorDb = nOut,
        };
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;
}
