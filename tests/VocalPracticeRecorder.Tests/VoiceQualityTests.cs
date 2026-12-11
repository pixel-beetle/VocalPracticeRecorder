using VocalPracticeRecorder.Core;
using Xunit;

namespace VocalPracticeRecorder.Tests;

public sealed class VoiceQualityTests
{
    private const int Sr = 48000;

    private static float[] SynthVoice(double f0Hz, double seconds, double[] harmonicAmps, double noiseRms = 0, int seed = 42, bool highBandNoiseOnly = false)
    {
        int n = (int)(Sr * seconds);
        var buf = new float[n];
        var rng = new Random(seed);
        double prevNoise = 0;

        for (int i = 0; i < n; i++)
        {
            double t = i / (double)Sr;
            double v = 0;
            for (int h = 0; h < harmonicAmps.Length; h++)
            {
                double amp = harmonicAmps[h];
                if (amp <= 0) continue;
                double freq = f0Hz * (h + 1);
                if (freq >= Sr * 0.45) break;
                v += amp * Math.Sin(2.0 * Math.PI * freq * t + (h * 0.37));
            }

            if (noiseRms > 0)
            {
                // Box-Muller Gaussian white noise (or 1st-diff high-weighted aspiration hiss).
                double u1 = Math.Max(1e-9, rng.NextDouble());
                double u2 = rng.NextDouble();
                double g = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
                double nSample = highBandNoiseOnly ? (g - prevNoise) * 0.707 : g;
                prevNoise = g;
                v += nSample * noiseRms;
            }
            buf[i] = (float)v;
        }

        // Normalize RMS to ~0.18 for consistent voice loudness across test cases.
        double sumSq = 0;
        for (int i = 0; i < n; i++) sumSq += buf[i] * buf[i];
        double rms = Math.Sqrt(sumSq / n);
        if (rms > 1e-6)
        {
            float gain = (float)(0.18 / rms);
            for (int i = 0; i < n; i++) buf[i] *= gain;
        }
        return buf;
    }

    [Fact]
    public void PureThinHeadVoice_VsBreathyVoice_CleanlySeparatesPurity()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);

        // Clean pure head voice (dominant H1, tiny H2, zero aspiration noise).
        var cleanHead = SynthVoice(440.0, 0.1, [1.0, 0.12, 0.02]);
        var qClean = analyzer.Analyze(cleanHead, 440.0, pitchClarity: 0.99);

        // Breathy leaky falsetto (H1 + strong broadband aspiration noise).
        var breathy = SynthVoice(440.0, 0.1, [1.0, 0.15, 0.03], noiseRms: 0.55);
        var qBreathy = analyzer.Analyze(breathy, 440.0, pitchClarity: 0.78);

        Assert.True(qClean.IsVoiced);
        Assert.True(qClean.HnrDb > 24.0, $"Clean head voice should have high Comb HNR, got {qClean.HnrDb:0.0} dB");
        Assert.True(qClean.Purity > 0.72, $"Clean thin head voice must not be mislabeled breathy, Purity={qClean.Purity:0.00}");
        Assert.True(qClean.Weight < 0.30, $"Pure H1 head voice should have low Weight, got {qClean.Weight:0.00}");
        Assert.Equal(VoiceCharacter.LightHead, qClean.Character);

        Assert.True(qBreathy.IsVoiced);
        Assert.True(qBreathy.HnrDb < 10.0, $"Breathy voice should have low Comb HNR, got {qBreathy.HnrDb:0.0} dB");
        Assert.True(qBreathy.Purity < 0.36, $"Breathy voice should have low Purity, got {qBreathy.Purity:0.00}");
        Assert.Equal(VoiceCharacter.Breathy, qBreathy.Character);
        Assert.True(qBreathy.BandAir > qClean.BandAir + 0.20,
            $"Breathy voice should have much higher BandAir ({qBreathy.BandAir:0.00} vs {qClean.BandAir:0.00})");
    }

    [Fact]
    public void ThinHead_BalancedMix_HeavyPressed_OrdersWeightMonotonically()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 349.23; // F4

        // Thin head: steep roll-off (1/h^3).
        var thin = SynthVoice(f0, 0.1, [1.0, 0.14, 0.04, 0.015, 0.008, 0.004]);
        // Balanced modal/mix: moderate ~-10 dB/oct roll-off.
        var balanced = SynthVoice(f0, 0.1, [1.0, 0.56, 0.34, 0.22, 0.14, 0.10, 0.07, 0.05]);
        // Heavy / pressed: suppressed H1, strong H2/H3/H4.
        var pressed = SynthVoice(f0, 0.1, [0.42, 1.0, 0.92, 0.72, 0.45, 0.28, 0.16, 0.10]);

        var qThin = analyzer.Analyze(thin, f0);
        var qBal = analyzer.Analyze(balanced, f0);
        var qPress = analyzer.Analyze(pressed, f0);

        Assert.True(qThin.Weight < qBal.Weight - 0.15, $"thin({qThin.Weight:0.00}) < balanced({qBal.Weight:0.00})");
        Assert.True(qBal.Weight < qPress.Weight - 0.15, $"balanced({qBal.Weight:0.00}) < pressed({qPress.Weight:0.00})");
        Assert.True(qThin.H1MinusH2Db > qBal.H1MinusH2Db && qBal.H1MinusH2Db > qPress.H1MinusH2Db);
        Assert.True(qThin.Weight < 0.35, $"thin Weight={qThin.Weight:0.00}");
        Assert.InRange(qBal.Weight, 0.36, 0.74);
        Assert.True(qPress.Weight > 0.76, $"pressed Weight={qPress.Weight:0.00}");
    }

    [Fact]
    public void ChestHeavyVoice_VsBrightChestlessHeadVoice_AreClearlySeparated()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 392.0; // G4: H1=392, H2=784, H3=1176, H4=1568, H7..H10=2744..3920 Hz

        // Chest-heavy M1 voice: thick H2..H4 body + moderate/bright ring.
        var chestHeavy = SynthVoice(f0, 0.1, [0.75, 1.00, 0.85, 0.58, 0.32, 0.18, 0.24, 0.28, 0.22, 0.14]);
        // Bright chest-less M2 head voice: tall H1, hollowed-out H2..H4, strong bright 2.5-4 kHz Twang ring!
        var brightHead = SynthVoice(f0, 0.1, [1.00, 0.16, 0.10, 0.08, 0.10, 0.18, 0.34, 0.40, 0.32, 0.20]);

        var qChest = analyzer.Analyze(chestHeavy, f0);
        var qHead = analyzer.Analyze(brightHead, f0);

        Assert.True(qChest.Purity > 0.75 && qHead.Purity > 0.75);
        Assert.True(qHead.Ring >= 0.65, $"Bright head voice must still register strong Ring, got {qHead.Ring:0.00}");
        Assert.True(qChest.Weight >= 0.74, $"Chest-heavy voice must register high chest Weight, got {qChest.Weight:0.00}");
        Assert.True(qHead.Weight <= 0.28, $"Bright chest-less head voice must NOT be fooled into high chest Weight, got {qHead.Weight:0.00}");
        Assert.True(qChest.Weight - qHead.Weight >= 0.45, $"Chest ({qChest.Weight:0.00}) vs bright head ({qHead.Weight:0.00}) separation too small");
        Assert.True(qChest.BandMid > qHead.BandMid * 1.8, $"Chest body band ({qChest.BandMid:0.00}) should dwarf chest-less head ({qHead.BandMid:0.00})");
        Assert.Equal(VoiceCharacter.BrightLightMix, qHead.Character);
        Assert.NotEqual(qHead.Character, qChest.Character);
    }

    [Fact]
    public void LowMaleBassNote_A2AndC3_ExtractsFullSpectrumThrough5kHz()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 110.0; // A2 -> 3 kHz ring sits around H24..H36 (previously truncated at MaxHarmonics=24!)

        var amps = new double[48];
        for (int h = 1; h <= amps.Length; h++)
        {
            double freq = h * f0;
            double baseAmp = 1.0 / Math.Pow(h, 1.15);
            // Add Singer's Formant / Twang cluster around 2.8-3.6 kHz (H25..H33).
            if (freq >= 2600 && freq <= 3800) baseAmp += 0.12;
            amps[h - 1] = baseAmp;
        }
        var bass = SynthVoice(f0, 0.12, amps);
        var q = analyzer.Analyze(bass, f0);

        Assert.True(q.HarmonicCount >= 44, $"A2 should extract harmonics all the way to ~5 kHz, got {q.HarmonicCount}");
        Assert.True(q.HarmonicFreqsHz[^1] >= 4800f, $"Highest harmonic truncated too early: {q.HarmonicFreqsHz[^1]:0} Hz");
        Assert.True(q.Ring >= 0.55, $"Low bass A2 with 3 kHz ring cluster should detect Ring cleanly, got {q.Ring:0.00}");
    }

    [Fact]
    public void EpilaryngealTwangRing_Boosts2500To4000Hz_LightsUpRingMetric()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 415.30; // G#4 -> H6=2492, H7=2907, H8=3322, H9=3738 Hz

        var dark = SynthVoice(f0, 0.1, [1.0, 0.60, 0.35, 0.20, 0.12, 0.02, 0.015, 0.01, 0.008]);
        var ringy = SynthVoice(f0, 0.1, [1.0, 0.60, 0.35, 0.20, 0.12, 0.26, 0.34, 0.30, 0.22]);

        var qDark = analyzer.Analyze(dark, f0);
        var qRing = analyzer.Analyze(ringy, f0);

        Assert.True(qRing.RingRatioDb > qDark.RingRatioDb + 12.0,
            $"RingRatioDb should jump sharply with 2.5-4kHz harmonics: dark={qDark.RingRatioDb:0.0} ring={qRing.RingRatioDb:0.0}");
        Assert.True(qRing.CppDb > 8.0, $"Clean multi-harmonic voice must produce strong vocal-band CPP (> 8 dB), got {qRing.CppDb:0.0} dB");
        Assert.True(qRing.Ring >= 0.65, $"Expected high Ring, got {qRing.Ring:0.00}");
        Assert.True(qDark.Ring <= 0.35, $"Expected low Ring, got {qDark.Ring:0.00}");
        Assert.True(qRing.BandRing > qDark.BandRing * 1.8);
        Assert.Equal(VoiceCharacter.BalancedRing, qRing.Character);
        Assert.Equal(VoiceCharacter.WarmModal, qDark.Character);
    }

    [Fact]
    public void HighFrequencyBreathHiss_DoesNotFakeTwangRing()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 330.0; // E4

        // Weak core harmonics + heavy high-frequency breath hiss (non-harmonic energy in 2.5-4 kHz).
        var hissy = SynthVoice(f0, 0.1, [1.0, 0.25, 0.06], noiseRms: 0.70, highBandNoiseOnly: true);
        var q = analyzer.Analyze(hissy, f0, pitchClarity: 0.76);

        Assert.True(q.Ring < 0.25, $"Non-harmonic hiss must not fake Ring, got Ring={q.Ring:0.00} (RingRatioDb={q.RingRatioDb:0.0})");
        Assert.True(q.Purity < 0.42, $"Heavy hiss must show low Purity, got {q.Purity:0.00}");
    }

    [Fact]
    public void HarmonicSlope_IsPitchInvariantAcrossMaleC3AndHighA4()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);

        // Identical 1/h^2 (-12 dB/oct power slope) spectral roll-off at C3 (130.8 Hz) and A4 (440 Hz).
        double[] amps = Enumerable.Range(1, 14).Select(h => 1.0 / (h * h)).ToArray();
        var low = SynthVoice(130.81, 0.12, amps);
        var high = SynthVoice(440.0, 0.12, amps);

        var qLow = analyzer.Analyze(low, 130.81);
        var qHigh = analyzer.Analyze(high, 440.0);

        Assert.InRange(Math.Abs(qLow.HarmonicSlopeDbPerOct - qHigh.HarmonicSlopeDbPerOct), 0, 2.5);
        Assert.InRange(Math.Abs(qLow.Weight - qHigh.Weight), 0, 0.12);
    }

    [Fact]
    public void BandComposition_AlwaysSumsToOne()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        var samples = SynthVoice(392.0, 0.1, [1.0, 0.55, 0.30, 0.18, 0.10, 0.22, 0.25, 0.18], noiseRms: 0.08);
        var q = analyzer.Analyze(samples, 392.0);

        double sum = q.BandLow + q.BandMid + q.BandRing + q.BandAir;
        Assert.InRange(sum, 0.999, 1.001);
        Assert.InRange(q.BandLow, 0, 1);
        Assert.InRange(q.BandMid, 0, 1);
        Assert.InRange(q.BandRing, 0, 1);
        Assert.InRange(q.BandAir, 0, 1);
    }

    [Fact]
    public void PitchTracker_LiveQualityMirror_ProducesSmoothedReadingAndPeakHold()
    {
        var tracker = new PitchTracker();
        tracker.Configure(Sr, channels: 2, useSyntheticClock: true);
        tracker.QualityAnalysisEnabled = true;

        var mono = SynthVoice(415.30, 0.40, [1.0, 0.58, 0.34, 0.20, 0.12, 0.25, 0.32, 0.28, 0.18]);
        // Simulate Scarlett Solo single-channel stereo (voice on ch0, ch1 silent).
        var stereo = new float[mono.Length * 2];
        for (int i = 0; i < mono.Length; i++) stereo[i * 2] = mono[i];

        int chunkFrames = 480;
        for (int offset = 0; offset + chunkFrames <= mono.Length; offset += chunkFrames)
            tracker.PushInterleaved(stereo.AsSpan(offset * 2, chunkFrames * 2), 2);

        var q = tracker.GetLiveQuality(out var peakHold);
        Assert.True(q.IsVoiced);
        Assert.InRange(q.FrequencyHz, 412.0, 419.0);
        Assert.True(q.Purity > 0.75, $"Purity={q.Purity:0.00}");
        Assert.True(q.Ring > 0.55, $"Ring={q.Ring:0.00}");
        Assert.Equal(q.HarmonicCount, peakHold.Length);
        Assert.Equal(VoiceCharacter.BalancedRing, q.Character);

        // Disabling resets cleanly to Silent.
        tracker.QualityAnalysisEnabled = false;
        Assert.False(tracker.GetLiveQuality(out _).IsVoiced);
    }

    [Fact]
    public void SpeakerBleedCanceller_AttenuatesMultiTapRoomEchoAndRecoversDryVoiceMetrics()
    {
        const double totalSec = 3.5;
        const double voiceStartSec = 1.4;
        int totalN = (int)(Sr * totalSec);
        int voiceStart = (int)(Sr * voiceStartSec);

        // 1. Broadband synthetic backing track (colored noise + dense chords simulating pop instrumentation).
        var backing = new float[totalN];
        var rng = new Random(1234);
        double lp = 0;
        for (int i = 0; i < totalN; i++)
        {
            double t = i / (double)Sr;
            double w = rng.NextDouble() * 2.0 - 1.0;
            lp = lp * 0.55 + w * 0.45;
            double chords = 0.20 * Math.Sin(2 * Math.PI * 196.0 * t)
                          + 0.15 * Math.Sin(2 * Math.PI * 293.66 * t)
                          + 0.12 * Math.Sin(2 * Math.PI * 493.88 * t);
            backing[i] = (float)(0.26 * lp + 0.12 * w + chords) * 0.65f;
        }

        // 2. Realistic 3-tap loudspeaker-to-mic room impulse response (direct + early + late reflection).
        //    Include a slight -3 ms negative offset on the direct tap to verify alignment-jitter tolerance!
        int tap0 = -(int)(Sr * 0.003); // -3 ms (slightly early alignment jitter)
        int tap1 = (int)(Sr * 0.016);  // +16 ms early reflection
        int tap2 = (int)(Sr * 0.038);  // +38 ms late reflection

        var mic = new float[totalN];
        for (int i = 0; i < totalN; i++)
        {
            double echo = 0;
            int i0 = i - tap0; if (i0 >= 0 && i0 < totalN) echo += 0.36 * backing[i0];
            int i1 = i - tap1; if (i1 >= 0 && i1 < totalN) echo += -0.17 * backing[i1];
            int i2 = i - tap2; if (i2 >= 0 && i2 < totalN) echo += 0.08 * backing[i2];
            mic[i] = (float)echo;
        }

        // 3. Dry singing voice enters at 1.4 s (clean balanced mix with moderate ring at G#4).
        const double f0 = 415.30;
        var dryVoice = SynthVoice(f0, totalSec - voiceStartSec, [1.0, 0.58, 0.35, 0.22, 0.13, 0.24, 0.28, 0.20, 0.12]);
        for (int i = 0; i < dryVoice.Length && voiceStart + i < totalN; i++)
            mic[voiceStart + i] += dryVoice[i];

        // 4. Run offline speaker-bleed cancellation.
        var res = SpeakerBleedCanceller.Cancel(mic, backing, Sr);

        // Verify strong bleed attenuation on the intro (0.3s .. 1.3s, backing-only).
        int introA = (int)(Sr * 0.35), introB = (int)(Sr * 1.30);
        double beforePow = 0, afterPow = 0;
        for (int i = introA; i < introB; i++)
        {
            beforePow += mic[i] * mic[i];
            afterPow += res.CleanedVocal[i] * res.CleanedVocal[i];
        }
        double attenDb = 10.0 * Math.Log10(beforePow / Math.Max(afterPow, 1e-12));
        Assert.True(attenDb >= 14.0, $"Expected >= 14 dB speaker bleed cancellation on multi-tap room echo, got {attenDb:0.0} dB");

        // Verify acoustic voice-quality recovery on the sung section (~2.4 s).
        var analyzer = new VoiceQualityAnalyzer(Sr);
        int evalStart = (int)(Sr * 2.4);
        var qDry = analyzer.Analyze(dryVoice.AsSpan(evalStart - voiceStart, 2048), f0);
        var qRawMic = analyzer.Analyze(mic.AsSpan(evalStart, 2048), f0);
        var qClean = analyzer.Analyze(res.CleanedVocal.AsSpan(evalStart, 2048), f0);

        Assert.True(qClean.HnrDb > qRawMic.HnrDb + 6.0,
            $"Cleaned HNR ({qClean.HnrDb:0.0} dB) should improve dramatically over raw bleed mic ({qRawMic.HnrDb:0.0} dB; dry={qDry.HnrDb:0.0} dB)");
        Assert.InRange(Math.Abs(qClean.Ring - qDry.Ring), 0, 0.15);
        Assert.InRange(Math.Abs(qClean.Weight - qDry.Weight), 0, 0.15);
    }

    [Fact]
    public void MelFingerprint_IsLoudnessInvariant_AndSeparatesChestBrightHeadAndBreathy()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 392.0; // G4

        var chest = SynthVoice(f0, 0.1, [0.75, 1.00, 0.85, 0.58, 0.32, 0.18, 0.14, 0.10, 0.06]);
        var chestQuiet = chest.Select(x => x * 0.28f).ToArray(); // -11 dB quieter, identical timbre
        var brightHead = SynthVoice(f0, 0.1, [1.00, 0.14, 0.08, 0.06, 0.08, 0.18, 0.38, 0.42, 0.30, 0.18]);
        var breathy = SynthVoice(f0, 0.1, [1.00, 0.16, 0.04], noiseRms: 0.55);

        var qChest = analyzer.Analyze(chest, f0);
        var qQuiet = analyzer.Analyze(chestQuiet, f0);
        var qHead = analyzer.Analyze(brightHead, f0);
        var qBreathy = analyzer.Analyze(breathy, f0, pitchClarity: 0.78);

        Assert.Equal(VoiceQualityReading.MelBandCount, qChest.MelProfile.Length);

        double dLoudness = PersonalReferenceProjection.DistanceDb(qChest.MelProfile, qChest.HnrDb, qQuiet.MelProfile, qQuiet.HnrDb);
        double dChestHead = PersonalReferenceProjection.DistanceDb(qChest.MelProfile, qChest.HnrDb, qHead.MelProfile, qHead.HnrDb);
        double dHeadBreathy = PersonalReferenceProjection.DistanceDb(qHead.MelProfile, qHead.HnrDb, qBreathy.MelProfile, qBreathy.HnrDb);
        double dChestBreathy = PersonalReferenceProjection.DistanceDb(qChest.MelProfile, qChest.HnrDb, qBreathy.MelProfile, qBreathy.HnrDb);

        Assert.True(dLoudness < 0.35, $"Same voice at -11 dB should stay loudness-invariant, got {dLoudness:0.00} dB");
        Assert.True(dChestHead > 6.0, $"Chest vs bright head must separate sharply in Mel space, got {dChestHead:0.00} dB");
        Assert.True(dHeadBreathy > 5.5, $"Bright head vs breathy must separate sharply, got {dHeadBreathy:0.00} dB");
        Assert.True(dChestBreathy > 7.0, $"Chest vs breathy must separate sharply, got {dChestBreathy:0.00} dB");
    }

    [Fact]
    public void MelFingerprint_TrueEnvelope_StaysConsistentAcrossPitchesForSameFormantTimbre()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        // Same smooth vocal-tract formant envelope (chest peak around 750 Hz, gentle roll-off) sung at E4 (330 Hz) vs G#4 (415 Hz).
        static double[] FormantAmps(double f0, bool brightHead)
        {
            var amps = new double[14];
            for (int h = 1; h <= amps.Length; h++)
            {
                double f = h * f0;
                if (brightHead)
                {
                    double ring = Math.Exp(-Math.Pow((f - 3100.0) / 700.0, 2));
                    amps[h - 1] = (h == 1 ? 1.0 : 0.12 / h) + 0.38 * ring;
                }
                else
                {
                    double f1 = Math.Exp(-Math.Pow((f - 720.0) / 420.0, 2));
                    amps[h - 1] = 0.35 / Math.Pow(h, 0.8) + 0.75 * f1;
                }
            }
            return amps;
        }

        var chestE4 = analyzer.Analyze(SynthVoice(329.63, 0.1, FormantAmps(329.63, false)), 329.63);
        var chestGs4 = analyzer.Analyze(SynthVoice(415.30, 0.1, FormantAmps(415.30, false)), 415.30);
        var headGs4 = analyzer.Analyze(SynthVoice(415.30, 0.1, FormantAmps(415.30, true)), 415.30);

        double sameTimbreDiffPitch = PersonalReferenceProjection.DistanceDb(chestE4.MelProfile, chestE4.HnrDb, chestGs4.MelProfile, chestGs4.HnrDb);
        double diffTimbreSamePitch = PersonalReferenceProjection.DistanceDb(chestGs4.MelProfile, chestGs4.HnrDb, headGs4.MelProfile, headGs4.HnrDb);

        Assert.True(sameTimbreDiffPitch < diffTimbreSamePitch * 0.55,
            $"True envelope should keep same timbre across pitches ({sameTimbreDiffPitch:0.0} dB) far closer than different timbre ({diffTimbreSamePitch:0.0} dB)");
    }

    [Fact]
    public void PersonalReferenceProjection_4Anchors_RoundTripsExactPositionsAnd2AnchorOffAxisDrift()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        const double f0 = 392.0;

        VoiceReferenceAnchor MakeAnchor(string name, double[] amps, double noise = 0)
        {
            var q = analyzer.Analyze(SynthVoice(f0, 0.1, amps, noise), f0, pitchClarity: noise > 0.3 ? 0.78 : 0.96);
            return new VoiceReferenceAnchor { Name = name, MelProfile = q.MelProfile, HnrDb = q.HnrDb, MeanPitchHz = f0, CentroidHz = q.CentroidHz };
        }

        var aChest = MakeAnchor("厚胸声", [0.75, 1.0, 0.85, 0.58, 0.32, 0.18, 0.14, 0.10]);
        var aHead = MakeAnchor("亮头声", [1.0, 0.14, 0.08, 0.06, 0.08, 0.18, 0.38, 0.42, 0.30]);
        var aBreathy = MakeAnchor("气声", [1.0, 0.16, 0.04], noise: 0.55);
        var aMix = MakeAnchor("理想混声", [0.95, 0.62, 0.38, 0.24, 0.16, 0.24, 0.30, 0.24, 0.16]);

        // 4-anchor exact 2D PCA map round-trip.
        var proj4 = PersonalReferenceProjection.Build([aChest, aHead, aBreathy, aMix]);
        Assert.Equal(4, proj4.Count);
        for (int i = 0; i < 4; i++)
        {
            var pa = proj4.Anchors[i];
            var live = proj4.Project(pa.Anchor.MelProfile, pa.Anchor.HnrDb);
            Assert.True(live.IsValid);
            Assert.Equal(i, live.NearestIndex);
            Assert.True(live.NearestDistanceDb < 0.01);
            Assert.InRange(Math.Abs(live.X - pa.X), 0, 1e-4);
            Assert.InRange(Math.Abs(live.Y - pa.Y), 0, 1e-4);
        }

        // 2-anchor map (厚胸声 <-> 亮头声): projecting 气声 must visibly lift off-axis!
        var proj2 = PersonalReferenceProjection.Build([aChest, aHead]);
        var off = proj2.Project(aBreathy.MelProfile, aBreathy.HnrDb);
        Assert.True(off.IsValid);
        Assert.True(off.OffAxisDistanceDb > 4.0, $"Third timbre should show off-axis distance > 4 dB, got {off.OffAxisDistanceDb:0.0}");
        Assert.True(off.Y < -0.15, $"Off-axis timbre should lift visually off the 2-anchor axis, got Y={off.Y:0.00}");
    }

    [Fact]
    public void VoiceAnchorSampler_IgnoresSilenceAndCapturesAverageAnchor()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        var q = analyzer.Analyze(SynthVoice(440.0, 0.1, [1.0, 0.55, 0.32, 0.20, 0.14, 0.25, 0.28]), 440.0);

        var sampler = new VoiceAnchorSampler();
        sampler.Start();
        Assert.Null(sampler.Push(VoiceQualityReading.Silent, "测试", "#4AA3F0"));
        Assert.Equal(0.0, sampler.Progress);

        VoiceReferenceAnchor? captured = null;
        for (int i = 0; i < VoiceAnchorSampler.TargetFrames; i++)
            captured = sampler.Push(q, "理想混声", "#3ECF8E");

        Assert.NotNull(captured);
        Assert.False(sampler.IsActive);
        Assert.Equal("理想混声", captured!.Name);
        Assert.True(PersonalReferenceProjection.DistanceDb(captured.MelProfile, captured.HnrDb, q.MelProfile, q.HnrDb) < 0.2);
    }

    [Fact]
    public void SpectrogramSlice_ShowsSharpHarmonicPeaksAndDarkInterHarmonicValleys()
    {
        var analyzer = new VoiceQualityAnalyzer(Sr);
        var tone = SynthVoice(440.0, 0.1, [1.0, 0.70, 0.50, 0.35, 0.25, 0.30, 0.28]);
        Assert.True(analyzer.ComputeSpectrum(tone));

        var col = new byte[VoiceQualityReading.SpectrogramBins];
        double refPeak = -20.0;
        analyzer.FillSpectrogramColumn(col, ref refPeak);

        int RowOf(double hz) => Math.Clamp((int)Math.Round(hz / VoiceQualityReading.SpectrogramMaxHz * col.Length), 0, col.Length - 1);
        byte MaxAround(double hz) => Math.Max(col[RowOf(hz)], Math.Max(col[Math.Max(0, RowOf(hz) - 1)], col[Math.Min(col.Length - 1, RowOf(hz) + 1)]));

        Assert.True(MaxAround(440.0) > 200, $"H1 peak should be bright, got {MaxAround(440.0)}");
        Assert.True(MaxAround(880.0) > 160, $"H2 peak should be bright, got {MaxAround(880.0)}");
        Assert.True(MaxAround(2640.0) > 120, $"H6 (2.64 kHz) ring peak should be bright, got {MaxAround(2640.0)}");
        Assert.True(col[RowOf(660.0)] < 60, $"Inter-harmonic valley at 660 Hz should stay dark, got {col[RowOf(660.0)]}");
    }

    [Fact]
    public void OfflineVoiceInspector_CancelsBleedAndInspectsPlayheadAndSelection()
    {
        const double totalSec = 3.8;
        int totalN = (int)(Sr * totalSec);

        // 1. Broadband backing track + 3-tap loudspeaker room bleed (with 1.1 s intro for fast AEC convergence).
        var backing = new float[totalN];
        var rng = new Random(99);
        double lp = 0;
        for (int i = 0; i < totalN; i++)
        {
            double t = i / (double)Sr;
            double w = rng.NextDouble() * 2.0 - 1.0;
            lp = lp * 0.55 + w * 0.45;
            backing[i] = (float)(0.24 * lp + 0.10 * w + 0.15 * Math.Sin(2 * Math.PI * 220.0 * t)) * 0.6f;
        }

        var mic = new float[totalN];
        int tap0 = (int)(Sr * 0.004), tap1 = (int)(Sr * 0.017), tap2 = (int)(Sr * 0.036);
        for (int i = 0; i < totalN; i++)
        {
            double e = 0;
            if (i >= tap0) e += 0.34 * backing[i - tap0];
            if (i >= tap1) e += -0.15 * backing[i - tap1];
            if (i >= tap2) e += 0.07 * backing[i - tap2];
            mic[i] = (float)e;
        }

        // 2. Add chest-heavy F4 (1.2..2.3 s) followed by bright chest-less head G#4 (2.5..3.6 s).
        var chestSeg = SynthVoice(349.23, 1.1, [0.75, 1.00, 0.85, 0.58, 0.32, 0.16, 0.12]);
        var headSeg = SynthVoice(415.30, 1.1, [1.00, 0.14, 0.08, 0.06, 0.08, 0.22, 0.40, 0.38, 0.28]);
        int s1 = (int)(Sr * 1.2), s2 = (int)(Sr * 2.5);
        for (int i = 0; i < chestSeg.Length && s1 + i < totalN; i++) mic[s1 + i] += chestSeg[i];
        for (int i = 0; i < headSeg.Length && s2 + i < totalN; i++) mic[s2 + i] += headSeg[i];

        var pitchTrack = VocalPitchTrack.Analyze(mic, Sr, MicChannel.Left);
        var inspector = OfflineVoiceInspector.BuildFromAligned(mic, backing, Sr, vocalPlacement: 0, pitchTrack);

        Assert.True(inspector.BleedCancelled, "Expected speaker bleed cancellation to activate on echo-contaminated take");
        Assert.True(inspector.EstimatedBleedAttenuationDb >= 12.0, $"Expected >= 12 dB attenuation, got {inspector.EstimatedBleedAttenuationDb:0.0} dB");

        var chestFrame = inspector.Inspect(playheadSec: 1.75, selection: null);
        var headSelFrame = inspector.Inspect(playheadSec: 2.6, selection: new TimeRange(2.6, 3.4));

        Assert.False(chestFrame.IsSelection);
        Assert.True(chestFrame.Reading.IsVoiced);
        Assert.True(headSelFrame.IsSelection);
        Assert.NotNull(headSelFrame.SelectionFractions);
        Assert.True(headSelFrame.Reading.IsVoiced);
        Assert.True(headSelFrame.TrailPoints.Count >= 4);

        double timbreGapDb = PersonalReferenceProjection.DistanceDb(
            chestFrame.Reading.MelProfile, chestFrame.Reading.HnrDb,
            headSelFrame.Reading.MelProfile, headSelFrame.Reading.HnrDb);
        Assert.True(timbreGapDb > 6.0,
            $"Bleed-cancelled offline inspector should clearly separate chest vs bright head (> 6 dB), got {timbreGapDb:0.0} dB");
    }

    [Fact]
    public void VoiceReferenceStore_AtomicSaveAndBackupRecovery_SurvivesTruncatedFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-anchor-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "voice-anchors.json");
            var mel = Enumerable.Range(0, VoiceQualityReading.MelBandCount).Select(i => (float)(i - 16) * 0.25f).ToArray();
            var a1 = new VoiceReferenceAnchor { Name = "厚胸声", ColorHex = "#4AA3F0", HnrDb = 26, MelProfile = mel };
            var a2 = new VoiceReferenceAnchor { Name = "亮头声", ColorHex = "#F5B73B", HnrDb = 24, MelProfile = mel };

            // First save writes main file; second save rotates previous valid file into .bak.
            VoiceReferenceStore.SaveTo(path, [a1]);
            VoiceReferenceStore.SaveTo(path, [a1, a2]);
            Assert.True(File.Exists(path + ".bak"));

            // Simulate a disk-full truncation of the main file -> LoadFrom must recover cleanly from .bak!
            File.WriteAllText(path, "");
            var recovered = VoiceReferenceStore.LoadFrom(path);
            Assert.NotEmpty(recovered);
            Assert.Equal("厚胸声", recovered[0].Name);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
