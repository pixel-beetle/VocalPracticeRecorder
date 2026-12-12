namespace VocalPracticeRecorder.Core;

/// <summary>Snapshot of offline acoustic inspection at a playhead timestamp or across a selected range.</summary>
public sealed class OfflineInspectionFrame
{
    public required VoiceQualityReading Reading { get; init; }
    /// <summary>Column-major spectrogram [Cols * SpectrogramBins], left = WindowStart, right = WindowEnd.</summary>
    public required byte[] SpectrogramColumns { get; init; }
    public int Columns { get; init; }
    public double WindowStartSeconds { get; init; }
    public double WindowEndSeconds { get; init; }
    /// <summary>Fractional X position [0, 1] of the playhead cursor inside the spectrogram, or null if outside the window.</summary>
    public double? PlayheadFraction { get; init; }
    /// <summary>Optional fractional selection highlight [StartFrac, EndFrac] when inspecting a dragged range.</summary>
    public (double Start, double End)? SelectionFractions { get; init; }
    /// <summary>Average vocal-over-bleed confidence [0, 1] for the inspected moment or range.</summary>
    public double BleedConfidence { get; init; } = 1.0;
    /// <summary>Chronological voiced frames leading up to the playhead (or spanning the selection) for 2D map trail.</summary>
    public required IReadOnlyList<(float[] MelProfile, double HnrDb)> TrailPoints { get; init; }
    /// <summary>True when summarizing a dragged selection rather than a single playhead moment.</summary>
    public bool IsSelection { get; init; }
}

/// <summary>
/// Phase B offline acoustic inspection engine for recorded takes.
/// Runs <see cref="SpeakerBleedCanceller"/> once per take/channel to strip loudspeaker backing bleed from
/// the analysis buffer, then serves fast on-demand narrowband spectrogram windows (with incremental column caching
/// for smooth 30 fps playback scrubbing) and bleed-aware objective telemetry / Mel profiles for any playhead or selection.
/// </summary>
public sealed class OfflineVoiceInspector
{
    public const double DefaultWindowSeconds = 6.0;
    public const int DefaultColumns = 240;

    private readonly float[] _cleanedVocal;
    private readonly float[] _frameConfidence;
    private readonly int _sampleRate;
    private readonly double _duration;
    private readonly double _vocalPlacement;
    private readonly double _globalPeakDb;
    private VocalPitchTrack? _pitchTrack;
    private readonly VoiceQualityAnalyzer _analyzer;
    private YinPitchDetector? _fallbackYin;

    public void AttachPitchTrack(VocalPitchTrack? pitchTrack) => _pitchTrack = pitchTrack;

    // Small per-instance LRU-style cache of spectrogram columns keyed by 20 ms step index so smooth playback
    // only computes 1-2 new FFT columns per UI tick (< 0.4 ms/frame) while random scrubbing computes ~240 cols in ~25 ms.
    private readonly Dictionary<int, byte[]> _colCache = new(1024);
    private readonly Queue<int> _colCacheOrder = new(1024);
    private const int MaxCachedCols = 1600; // ~32 seconds of cached spectrogram (~350 KB)

    public double Duration => _duration;
    public double EstimatedBleedAttenuationDb { get; }
    public bool BleedCancelled { get; }

    private OfflineVoiceInspector(
        float[] cleanedVocal,
        float[] frameConfidence,
        int sampleRate,
        double vocalPlacement,
        VocalPitchTrack? pitchTrack,
        double bleedAttenDb,
        bool bleedCancelled)
    {
        _cleanedVocal = cleanedVocal;
        _frameConfidence = frameConfidence;
        _sampleRate = sampleRate;
        _duration = cleanedVocal.Length / (double)sampleRate;
        _vocalPlacement = vocalPlacement;
        _pitchTrack = pitchTrack;
        _analyzer = new VoiceQualityAnalyzer(sampleRate);
        EstimatedBleedAttenuationDb = bleedAttenDb;
        BleedCancelled = bleedCancelled;
        _globalPeakDb = EstimateGlobalPeakDb(cleanedVocal, sampleRate, _analyzer);
    }

    /// <summary>
    /// Prepares an offline inspector for <paramref name="session"/> by aligning mic &amp; backing onto the timeline
    /// and running adaptive speaker-bleed cancellation when backing audio is present.
    /// </summary>
    public static OfflineVoiceInspector Build(
        SessionInfo session,
        SessionAudio audio,
        MicChannel channel,
        VocalPitchTrack? pitchTrack,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        int sr = SessionAudio.Rate;
        int total = (int)Math.Round(session.Duration * sr);
        var rawMic = audio.MicMono(channel);
        var rawBack = audio.BackingMono;
        if (total <= 0) total = Math.Max(rawMic.Length, rawBack.Length);

        ct.ThrowIfCancellationRequested();
        var vocalTimeline = SessionAudio.PlaceOnTimeline(rawMic, session.VocalPlacement, total);
        ct.ThrowIfCancellationRequested();
        var backTimeline = SessionAudio.PlaceOnTimeline(rawBack, session.BackingPlacement, total);

        return BuildFromAligned(vocalTimeline, backTimeline, sr, session.VocalPlacement, pitchTrack, ct);
    }

    /// <summary>Core testable factory accepting already timeline-aligned mono vocal and backing arrays.</summary>
    public static OfflineVoiceInspector BuildFromAligned(
        float[] alignedVocal,
        float[] alignedBacking,
        int sampleRate,
        double vocalPlacement,
        VocalPitchTrack? pitchTrack,
        CancellationToken ct = default)
    {
        // Skip AEC cleanly when there is essentially no backing playback (e.g. acapella practice or muted backing).
        double backSq = 0;
        int step = Math.Max(1, alignedBacking.Length / 20000);
        int samples = 0;
        for (int i = 0; i < alignedBacking.Length; i += step)
        {
            backSq += alignedBacking[i] * alignedBacking[i];
            samples++;
        }
        double backRms = samples > 0 ? Math.Sqrt(backSq / samples) : 0;

        if (backRms < 1e-4)
        {
            return new OfflineVoiceInspector(
                alignedVocal, [], sampleRate, vocalPlacement, pitchTrack,
                bleedAttenDb: 0, bleedCancelled: false);
        }

        var res = SpeakerBleedCanceller.Cancel(alignedVocal, alignedBacking, sampleRate, ct);
        bool effective = res.EstimatedAttenuationDb >= 2.5;
        return new OfflineVoiceInspector(
            effective ? res.CleanedVocal : alignedVocal,
            res.FrameConfidence,
            sampleRate,
            vocalPlacement,
            pitchTrack,
            res.EstimatedAttenuationDb,
            bleedCancelled: effective);
    }

    /// <summary>
    /// Extracts the spectrogram window, objective acoustic reading (averaged cleanly across a selection or local playhead),
    /// bleed confidence, and 2D reference map trajectory for the current editor playhead/selection.
    /// </summary>
    public OfflineInspectionFrame Inspect(
        double playheadSec,
        TimeRange? selection = null,
        int columns = DefaultColumns,
        double windowSeconds = DefaultWindowSeconds)
    {
        double dur = Math.Max(0.1, _duration);
        playheadSec = Math.Clamp(playheadSec, 0, dur);

        double winStart, winEnd;
        (double Start, double End)? selFracs = null;
        bool isSelection = selection is { } s && s.Length >= 0.06;

        if (isSelection)
        {
            var sel = selection!.Value;
            // Pad short selections slightly so the user sees note onset & release around the highlighted region.
            double pad = sel.Length < 2.0 ? Math.Max(0.25, (2.2 - sel.Length) * 0.5) : sel.Length * 0.12;
            winStart = Math.Max(0, sel.Start - pad);
            winEnd = Math.Min(dur, sel.End + pad);
            if (winEnd - winStart < 0.4) winEnd = Math.Min(dur, winStart + 0.4);
            double span = Math.Max(1e-3, winEnd - winStart);
            selFracs = (Math.Clamp((sel.Start - winStart) / span, 0, 1), Math.Clamp((sel.End - winStart) / span, 0, 1));
        }
        else
        {
            // Center the 6-second window around the playhead so onset before & sustain after are both visible!
            double half = windowSeconds * 0.5;
            winStart = playheadSec - half;
            winEnd = playheadSec + half;
            if (winStart < 0) { winEnd = Math.Min(dur, windowSeconds); winStart = 0; }
            else if (winEnd > dur) { winStart = Math.Max(0, dur - windowSeconds); winEnd = dur; }
        }

        double winSpan = Math.Max(1e-3, winEnd - winStart);
        double? playFrac = (playheadSec >= winStart && playheadSec <= winEnd)
            ? (playheadSec - winStart) / winSpan
            : null;

        // 1. Fill narrowband spectrogram columns [columns * SpectrogramBins].
        int bins = VoiceQualityReading.SpectrogramBins;
        var specCols = new byte[columns * bins];
        for (int c = 0; c < columns; c++)
        {
            double t = winStart + (c + 0.5) / columns * winSpan;
            var col = GetOrComputeColumn(t);
            Array.Copy(col, 0, specCols, c * bins, bins);
        }

        // 2. Compute averaged objective reading & trajectory trail over either the selection or local playhead.
        double evalStart = isSelection ? selection!.Value.Start : Math.Max(0, playheadSec - 0.05);
        double evalEnd = isSelection ? selection!.Value.End : Math.Min(dur, playheadSec + 0.05);
        var (reading, avgConf) = AnalyzeRange(evalStart, evalEnd);

        double trailStart = isSelection ? selection!.Value.Start : Math.Max(0, playheadSec - 1.1);
        double trailEnd = isSelection ? selection!.Value.End : playheadSec;
        var trail = SampleTrail(trailStart, trailEnd, maxPoints: 22);

        return new OfflineInspectionFrame
        {
            Reading = reading,
            SpectrogramColumns = specCols,
            Columns = columns,
            WindowStartSeconds = winStart,
            WindowEndSeconds = winEnd,
            PlayheadFraction = playFrac,
            SelectionFractions = selFracs,
            BleedConfidence = avgConf,
            TrailPoints = trail,
            IsSelection = isSelection,
        };
    }

    private byte[] GetOrComputeColumn(double timeSec)
    {
        int stepIdx = (int)Math.Round(timeSec / 0.02);
        if (_colCache.TryGetValue(stepIdx, out var cached)) return cached;

        var col = new byte[VoiceQualityReading.SpectrogramBins];
        int center = (int)Math.Round(stepIdx * 0.02 * _sampleRate);
        int win = _analyzer.WindowSize;
        int start = center - win / 2;
        if (start >= 0 && start + win <= _cleanedVocal.Length)
        {
            if (_analyzer.ComputeSpectrum(_cleanedVocal.AsSpan(start, win)))
            {
                double peakRef = _globalPeakDb;
                _analyzer.FillSpectrogramColumn(col, ref peakRef, dtSeconds: 0.02);
            }
        }

        _colCache[stepIdx] = col;
        _colCacheOrder.Enqueue(stepIdx);
        while (_colCacheOrder.Count > MaxCachedCols)
            _colCache.Remove(_colCacheOrder.Dequeue());
        return col;
    }

    private (VoiceQualityReading Reading, double Confidence) AnalyzeRange(double startSec, double endSec)
    {
        double span = Math.Max(0, endSec - startSec);
        int steps = Math.Clamp((int)Math.Round(span / 0.025) + 1, 1, 48);
        double dt = steps > 1 ? span / (steps - 1) : 0;

        var melSum = new double[VoiceQualityReading.MelBandCount];
        double f0Sum = 0, hnrSum = 0, cppSum = 0, h1h2Sum = 0, slopeSum = 0, lowBodySum = 0, ringSum = 0, centSum = 0;
        double purSum = 0, wgtSum = 0, rngNormSum = 0, bLowSum = 0, bMidSum = 0, bRngSum = 0, bAirSum = 0;
        double confSum = 0;
        int voicedCount = 0;
        int confCount = 0;
        VoiceQualityReading? lastVoiced = null;

        for (int i = 0; i < steps; i++)
        {
            double t = startSec + i * dt;
            double conf = ConfidenceAt(t);
            confSum += conf;
            confCount++;

            var q = AnalyzeSingleMoment(t, conf);
            if (!q.IsVoiced || q.MelProfile.Length != melSum.Length) continue;

            for (int b = 0; b < melSum.Length; b++) melSum[b] += q.MelProfile[b];
            f0Sum += q.FrequencyHz;
            hnrSum += q.HnrDb;
            cppSum += q.CppDb;
            h1h2Sum += q.H1MinusH2Db;
            slopeSum += q.HarmonicSlopeDbPerOct;
            lowBodySum += q.LowBodyVsH1Db;
            ringSum += q.RingRatioDb;
            centSum += q.CentroidHz;
            purSum += q.Purity;
            wgtSum += q.Weight;
            rngNormSum += q.Ring;
            bLowSum += q.BandLow;
            bMidSum += q.BandMid;
            bRngSum += q.BandRing;
            bAirSum += q.BandAir;
            lastVoiced = q;
            voicedCount++;
        }

        double avgConf = confCount > 0 ? confSum / confCount : 1.0;
        if (voicedCount == 0 || lastVoiced == null)
            return (VoiceQualityReading.Silent, avgConf);
        if (voicedCount == 1)
            return (lastVoiced, avgConf);

        var avgMel = new float[melSum.Length];
        double mean = 0;
        for (int b = 0; b < avgMel.Length; b++)
        {
            avgMel[b] = (float)(melSum[b] / voicedCount);
            mean += avgMel[b];
        }
        mean /= avgMel.Length;
        for (int b = 0; b < avgMel.Length; b++) avgMel[b] = (float)(avgMel[b] - mean);

        double inv = 1.0 / voicedCount;
        var averaged = new VoiceQualityReading
        {
            IsVoiced = true,
            FrequencyHz = f0Sum * inv,
            HnrDb = hnrSum * inv,
            CppDb = cppSum * inv,
            H1MinusH2Db = h1h2Sum * inv,
            HarmonicSlopeDbPerOct = slopeSum * inv,
            LowBodyVsH1Db = lowBodySum * inv,
            RingRatioDb = ringSum * inv,
            CentroidHz = centSum * inv,
            MelProfile = avgMel,
            Purity = purSum * inv,
            Weight = wgtSum * inv,
            Ring = rngNormSum * inv,
            BandLow = bLowSum * inv,
            BandMid = bMidSum * inv,
            BandRing = bRngSum * inv,
            BandAir = bAirSum * inv,
            Confidence = avgConf,
            Character = VoiceQualityReading.Classify(purSum * inv, wgtSum * inv, rngNormSum * inv),
            HarmonicCount = lastVoiced.HarmonicCount,
            HarmonicFreqsHz = lastVoiced.HarmonicFreqsHz,
            HarmonicsDb = lastVoiced.HarmonicsDb,
            NoiseFloorDb = lastVoiced.NoiseFloorDb,
        };
        return (averaged, avgConf);
    }

    private List<(float[] MelProfile, double HnrDb)> SampleTrail(double startSec, double endSec, int maxPoints)
    {
        var pts = new List<(float[], double)>(maxPoints);
        double span = endSec - startSec;
        if (span < 0.04) return pts;

        int steps = Math.Clamp((int)Math.Round(span / 0.05) + 1, 2, maxPoints);
        double dt = span / (steps - 1);
        for (int i = 0; i < steps; i++)
        {
            double t = startSec + i * dt;
            var q = AnalyzeSingleMoment(t, ConfidenceAt(t));
            if (q.IsVoiced && q.MelProfile.Length == VoiceQualityReading.MelBandCount)
                pts.Add((q.MelProfile, q.HnrDb));
        }
        return pts;
    }

    private VoiceQualityReading AnalyzeSingleMoment(double timelineSec, double confidence)
    {
        int center = (int)Math.Round(timelineSec * _sampleRate);
        int win = _analyzer.WindowSize;
        int start = center - win / 2;
        if (start < 0 || start + win > _cleanedVocal.Length)
            return VoiceQualityReading.Silent;

        var slice = _cleanedVocal.AsSpan(start, win);
        double f0 = 0;
        double clarity = 0.94;
        if (_pitchTrack != null)
        {
            var pr = _pitchTrack.ReadingAtTimeline(timelineSec, _vocalPlacement);
            if (!pr.IsVoiced) return VoiceQualityReading.Silent;
            f0 = pr.FrequencyHz;
            clarity = pr.Clarity;
        }
        else
        {
            // Fallback local YIN only when offline pitch track isn't loaded yet.
            _fallbackYin ??= new YinPitchDetector(_sampleRate);
            int req = _fallbackYin.RequiredSamples;
            int ys = Math.Max(0, center - req / 2);
            if (ys + req <= _cleanedVocal.Length)
            {
                var pr = _fallbackYin.Detect(_cleanedVocal.AsSpan(ys, req), threshold: 0.18, rmsGate: 0.0045f);
                if (!pr.IsVoiced) return VoiceQualityReading.Silent;
                f0 = pr.FrequencyHz;
                clarity = pr.Clarity;
            }
            else return VoiceQualityReading.Silent;
        }

        return _analyzer.Analyze(slice, f0, clarity, confidence);
    }

    private double ConfidenceAt(double timelineSec)
    {
        if (_frameConfidence.Length == 0) return 1.0;
        int idx = Math.Clamp((int)Math.Round(timelineSec / 0.02), 0, _frameConfidence.Length - 1);
        return _frameConfidence[idx];
    }

    private static double EstimateGlobalPeakDb(float[] mono, int sampleRate, VoiceQualityAnalyzer analyzer)
    {
        // Sample ~60 windows across the take to find a steady 95th-percentile spectral peak dB for consistent spectrogram brightness.
        if (mono.Length < analyzer.WindowSize) return -18.0;
        var peaks = new List<double>(64);
        int count = Math.Min(60, Math.Max(1, mono.Length / (sampleRate / 2)));
        int stride = Math.Max(1, (mono.Length - analyzer.WindowSize) / Math.Max(1, count));
        var tmp = new byte[VoiceQualityReading.SpectrogramBins];
        for (int i = 0; i < count; i++)
        {
            int pos = i * stride;
            if (pos + analyzer.WindowSize > mono.Length) break;
            if (analyzer.ComputeSpectrum(mono.AsSpan(pos, analyzer.WindowSize)))
            {
                double probe = -90.0;
                analyzer.FillSpectrogramColumn(tmp, ref probe, dtSeconds: 0.02);
                if (probe > -60.0) peaks.Add(probe);
            }
        }
        if (peaks.Count == 0) return -18.0;
        peaks.Sort();
        return Math.Max(-18.0, peaks[(int)(peaks.Count * 0.90)]);
    }
}
