using VocalPracticeRecorder.Core;

namespace VocalPracticeRecorder.Tests;

public class AcousticSpaceTests
{
    private static float[] MakeVocalBurst(int sr, double totalSec, double burstSec, double hz = 330.0, float amp = 0.32f)
    {
        int n = (int)(sr * totalSec);
        int b = (int)(sr * burstSec);
        var buf = new float[n];
        for (int i = 0; i < b; i++)
        {
            double t = i / (double)sr;
            // Realistic harmonic vocal tone with gentle fade-out at burst edge.
            double env = i > b - 240 ? (b - i) / 240.0 : 1.0;
            buf[i] = (float)(amp * env * (0.65 * Math.Sin(2 * Math.PI * hz * t) + 0.35 * Math.Sin(2 * Math.PI * hz * 2 * t)));
        }
        return buf;
    }

    private static double StereoTailRms(float[] stereo, int sr, double fromSec, double toSec)
    {
        int a = (int)(fromSec * sr), b = Math.Min(stereo.Length / 2, (int)(toSec * sr));
        double sum = 0;
        for (int f = a; f < b; f++)
        {
            float l = stereo[f * 2], r = stereo[f * 2 + 1];
            sum += 0.5 * (l * (double)l + r * (double)r);
        }
        return Math.Sqrt(sum / Math.Max(1, b - a));
    }

    [Fact]
    public void StereoSpaceEngine_PresetsScaleTailMonotonically_AreTrueStereo_AndNeverClip()
    {
        const int sr = 48000;
        var burst = MakeVocalBurst(sr, totalSec: 2.2, burstSec: 0.25);

        var dry0 = VocalPolish.ProcessStereo(burst, sr, AcousticSpaceProfile.ConcertHallPreset, spaceAmount: 0.0);
        var studio = VocalPolish.ProcessStereo(burst, sr, AcousticSpaceProfile.StudioPreset, spaceAmount: 1.0);
        var live = VocalPolish.ProcessStereo(burst, sr, AcousticSpaceProfile.LiveHousePreset, spaceAmount: 1.0);
        var hall = VocalPolish.ProcessStereo(burst, sr, AcousticSpaceProfile.ConcertHallPreset, spaceAmount: 1.0);

        double tDry = StereoTailRms(dry0, sr, 0.55, 1.40);
        double tStudio = StereoTailRms(studio, sr, 0.55, 1.40);
        double tLive = StereoTailRms(live, sr, 0.55, 1.40);
        double tHall = StereoTailRms(hall, sr, 0.55, 1.40);

        Assert.True(tDry < 0.0005, $"Expected near-silent tail at spaceAmount=0, got {tDry:0.0000}");
        Assert.True(tStudio > tDry * 5, $"Expected audible studio tail, got {tStudio:0.0000}");
        Assert.True(tLive > tStudio * 1.4, $"Expected Live tail > Studio tail: live={tLive:0.0000} vs studio={tStudio:0.0000}");
        Assert.True(tHall > tLive * 1.3, $"Expected Hall tail > Live tail: hall={tHall:0.0000} vs live={tLive:0.0000}");

        // True stereo decorrelation in hall tail (L != R) and finite non-clipping samples everywhere.
        double lrDiff = 0;
        for (int f = (int)(0.4 * sr); f < (int)(1.2 * sr); f++)
        {
            float d = hall[f * 2] - hall[f * 2 + 1];
            lrDiff += d * d;
        }
        Assert.True(lrDiff > 1e-4, "Expected decorrelated stereo hall reverb");
        Assert.All(hall, s => Assert.True(!float.IsNaN(s) && !float.IsInfinity(s) && Math.Abs(s) <= 0.991f));
    }

    [Fact]
    public void EnvelopeDeconvolutionAndSchroeder_RecoversKnownSyntheticRt60AndSeparatesStudioVsHall()
    {
        const int sr = 48000;
        const int totalSec = 10;
        int frames = sr * totalSec;
        var rng = new Random(1234);

        // Create realistic multi-harmonic vibrato vocal phrases separated by 1.2s silences (excites broadband room modes).
        var dryMono = new float[frames];
        for (int phrase = 0; phrase < 4; phrase++)
        {
            int start = (int)((phrase * 2.3 + 0.3) * sr);
            int dur = (int)(0.75 * sr);
            double f0Base = 260.0 + phrase * 55.0;
            double ph = 0;
            for (int i = 0; i < dur && start + i < frames; i++)
            {
                double t = i / (double)sr;
                double f0 = f0Base * (1.0 + 0.025 * Math.Sin(2 * Math.PI * 5.5 * t));
                ph += 2 * Math.PI * f0 / sr;
                double env = Math.Sin(Math.PI * i / dur);
                double voice = 0;
                for (int h = 1; h <= 7; h++) voice += Math.Sin(ph * h + h * 0.4) / Math.Sqrt(h);
                dryMono[start + i] = (float)(0.16 * env * voice);
            }
        }

        // Convolve dryMono with synthetic exponential diffuse stereo RIR at known RT60 & stereo correlation.
        float[] ConvolveRoom(double rt60, double wetScale, double preDelayMs, bool wideStereo)
        {
            int irLen = (int)(sr * Math.Min(2.8, rt60 * 1.4));
            int pre = (int)(preDelayMs * 0.001 * sr);
            var irL = new float[irLen];
            var irR = new float[irLen];
            double decayPerSample = Math.Log(1000.0) / (rt60 * sr);
            double eSum = 0;
            for (int i = pre; i < irLen; i++)
            {
                double env = Math.Exp(-(i - pre) * decayPerSample);
                double n1 = rng.NextDouble() * 2 - 1;
                double n2 = wideStereo ? (rng.NextDouble() * 2 - 1) : (0.85 * n1 + 0.15 * (rng.NextDouble() * 2 - 1));
                irL[i] = (float)(n1 * env);
                irR[i] = (float)(n2 * env);
                eSum += 0.5 * (irL[i] * irL[i] + irR[i] * irR[i]);
            }
            float norm = (float)(wetScale / Math.Sqrt(Math.Max(1e-12, eSum)));
            for (int i = 0; i < irLen; i++) { irL[i] *= norm; irR[i] *= norm; }

            // Fast FFT convolution
            int nFft = Fft.NextPow2(frames + irLen);
            float[] Conv1(float[] ir)
            {
                var aRe = new double[nFft]; var aIm = new double[nFft];
                var bRe = new double[nFft]; var bIm = new double[nFft];
                for (int i = 0; i < frames; i++) aRe[i] = dryMono[i];
                for (int i = 0; i < ir.Length; i++) bRe[i] = ir[i];
                ComplexStft.Transform(aRe, aIm, false);
                ComplexStft.Transform(bRe, bIm, false);
                for (int k = 0; k < nFft; k++)
                {
                    double r = aRe[k] * bRe[k] - aIm[k] * bIm[k];
                    double j = aRe[k] * bIm[k] + aIm[k] * bRe[k];
                    aRe[k] = r; aIm[k] = j;
                }
                ComplexStft.Transform(aRe, aIm, true);
                var y = new float[frames];
                for (int i = 0; i < frames; i++) y[i] = (float)aRe[i];
                return y;
            }

            var yL = Conv1(irL);
            var yR = Conv1(irR);
            var stereo = new float[frames * 2];
            for (int i = 0; i < frames; i++) { stereo[i * 2] = yL[i]; stereo[i * 2 + 1] = yR[i]; }
            return stereo;
        }

        var dryStereo = new float[frames * 2];
        for (int i = 0; i < frames; i++) dryStereo[i * 2] = dryStereo[i * 2 + 1] = dryMono[i];

        var tightRoom = ConvolveRoom(rt60: 0.55, wetScale: 0.14, preDelayMs: 12, wideStereo: false);
        var hallRoom = ConvolveRoom(rt60: 2.00, wetScale: 0.45, preDelayMs: 32, wideStereo: true);

        var tightProfile = BackingSpaceAnalyzer.AnalyzeFromDryAndRoom(dryStereo, tightRoom, dryMono, sr);
        var hallProfile = BackingSpaceAnalyzer.AnalyzeFromDryAndRoom(dryStereo, hallRoom, dryMono, sr);

        Assert.Equal("ai-clone", tightProfile.Source);
        Assert.Equal("ai-clone", hallProfile.Source);
        Assert.InRange(tightProfile.Rt60MidSec, 0.35, 0.90);
        Assert.InRange(hallProfile.Rt60MidSec, 1.50, 2.50);
        Assert.True(hallProfile.Rt60MidSec > tightProfile.Rt60MidSec + 0.85,
            $"Hall RT60 ({hallProfile.Rt60MidSec:0.00}s) should clearly exceed Tight Room RT60 ({tightProfile.Rt60MidSec:0.00}s)");
        Assert.True(hallProfile.WetMix > tightProfile.WetMix + 0.10,
            $"Hall wet ({hallProfile.WetMix:0.00}) should clearly exceed Tight Room wet ({tightProfile.WetMix:0.00})");
        Assert.True(hallProfile.StereoWidth > tightProfile.StereoWidth + 0.12,
            $"Hall width ({hallProfile.StereoWidth:0.00}) should clearly exceed Tight Room width ({tightProfile.StereoWidth:0.00})");
        Assert.True(hallProfile.PreDelayMs > tightProfile.PreDelayMs + 8.0,
            $"Hall PreDelay ({hallProfile.PreDelayMs:0.0}ms) should exceed Tight Room PreDelay ({tightProfile.PreDelayMs:0.0}ms)");
        Assert.Equal("厅堂", hallProfile.Label);
        Assert.Equal("棚录", tightProfile.Label);
    }

    [Fact]
    public void AnalyzeFromDryAndRoom_ResistsZeroLagNeuralLeakAndConstantBleedFloor()
    {
        // Regression invariant: neural dereverb puts ~18% zero-lag dry vocal residual AND constant band bleed into the room stem.
        // Without 3-basis NNLS [c0*dry + g*tail + b] + post-phrase regression, dry tracks falsely pin at 2.8s / 50ms!
        const int sr = 48000;
        const int frames = sr * 10;
        var rng = new Random(909);

        var dryMono = new float[frames];
        for (int phrase = 0; phrase < 4; phrase++)
        {
            int start = (int)((phrase * 2.4 + 0.25) * sr);
            int dur = (int)(0.70 * sr);
            double f0 = 280.0 + phrase * 45.0;
            for (int i = 0; i < dur && start + i < frames; i++)
            {
                double t = i / (double)sr;
                double env = Math.Sin(Math.PI * i / dur);
                dryMono[start + i] = (float)(0.24 * env * (0.65 * Math.Sin(2 * Math.PI * f0 * t) + 0.35 * Math.Sin(2 * Math.PI * f0 * 2 * t)));
            }
        }
        var dryStereo = new float[frames * 2];
        for (int i = 0; i < frames; i++) dryStereo[i * 2] = dryStereo[i * 2 + 1] = dryMono[i];

        // Case 1: Pure dry voice + 18% zero-lag residual + -34 dB constant stereo band bleed -> must stay tight Studio (NOT cathedral!)
        var dryContaminatedRoom = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float bleedL = (float)((rng.NextDouble() * 2 - 1) * 0.004);
            float bleedR = (float)((rng.NextDouble() * 2 - 1) * 0.004);
            dryContaminatedRoom[i * 2] = 0.18f * dryMono[i] + bleedL;
            dryContaminatedRoom[i * 2 + 1] = 0.18f * dryMono[i] + bleedR;
        }
        var dryProf = BackingSpaceAnalyzer.AnalyzeFromDryAndRoom(dryStereo, dryContaminatedRoom, dryMono, sr);
        Assert.Equal("棚录", dryProf.Label);
        Assert.True(dryProf.Rt60MidSec <= 0.85, $"Pure dry + leak/bleed must stay <=0.85s, got {dryProf.Rt60MidSec:0.00}s");
        Assert.True(dryProf.WetMix <= 0.16, $"Pure dry + leak/bleed must stay <=16% wet, got {dryProf.WetMix:P0}");
        Assert.True(dryProf.PreDelayMs <= 20.0, $"Pure dry + leak/bleed must not peg PreDelay, got {dryProf.PreDelayMs:0.0}ms");

        // Case 2: True 1.95s hall + SAME 18% zero-lag residual + SAME -34 dB constant bleed -> must still recover Hall accurately!
        var hallClean = VocalPolish.ProcessStereo(dryMono, sr, AcousticSpaceProfile.ConcertHallPreset, 1.0);
        var hallRoomPlusContam = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float bleedL = (float)((rng.NextDouble() * 2 - 1) * 0.004);
            float bleedR = (float)((rng.NextDouble() * 2 - 1) * 0.004);
            // Subtract dry signal (~0.83x dryGain) leaving pure reverb, then add zero-lag leak + constant bleed
            hallRoomPlusContam[i * 2] = (hallClean[i * 2] - dryMono[i] * 0.83f) + 0.18f * dryMono[i] + bleedL;
            hallRoomPlusContam[i * 2 + 1] = (hallClean[i * 2 + 1] - dryMono[i] * 0.83f) + 0.18f * dryMono[i] + bleedR;
        }
        var hallProf = BackingSpaceAnalyzer.AnalyzeFromDryAndRoom(dryStereo, hallRoomPlusContam, dryMono, sr);
        Assert.True(hallProf.Rt60MidSec > 1.45, $"Contaminated hall RT60 should stay >1.45s, got {hallProf.Rt60MidSec:0.00}s");
        Assert.True(hallProf.WetMix > dryProf.WetMix + 0.12, $"Hall wet ({hallProf.WetMix:P0}) should clearly exceed dry ({dryProf.WetMix:P0})");
        Assert.True(hallProf.Rt60HighSec <= hallProf.Rt60MidSec * 1.08, "High-band RT60 must obey natural air absorption bound");
    }

    [Fact]
    public void TierABlindBackingAnalyzer_DistinguishesDryStudioFromWideReverberantLiveBacking()
    {
        const int sr = 48000;
        int frames = sr * 8;
        var rng = new Random(77);

        // Narrow dry backing: crisp pulsed chords with fast 0.15s fade, almost mono.
        var dryBack = new float[frames * 2];
        // Wide reverberant live backing: chords with long 1.8s diffuse stereo reverb tails.
        var liveBack = new float[frames * 2];
        for (int hit = 0; hit < 4; hit++)
        {
            int start = (int)((hit * 2.0 + 0.1) * sr);
            for (int i = 0; i < sr * 2 && start + i < frames; i++)
            {
                double t = i / (double)sr;
                double chord = 0.5 * Math.Sin(2 * Math.PI * 440 * t) + 0.35 * Math.Sin(2 * Math.PI * 660 * t) + 0.25 * Math.Sin(2 * Math.PI * 1320 * t);
                double dryEnv = Math.Exp(-t * 14.0);
                float d = (float)(0.35 * chord * dryEnv);
                dryBack[(start + i) * 2] = d;
                dryBack[(start + i) * 2 + 1] = d * 0.96f;

                double tailEnv = Math.Exp(-t * 3.6); // ~1.9s RT60
                double nL = (rng.NextDouble() * 2 - 1) * 0.35;
                double nR = (rng.NextDouble() * 2 - 1) * 0.35;
                liveBack[(start + i) * 2] = (float)(0.25 * (chord * 0.5 + nL) * tailEnv);
                liveBack[(start + i) * 2 + 1] = (float)(0.25 * (chord * 0.5 + nR) * tailEnv);
            }
        }

        var dryProf = BackingSpaceAnalyzer.AnalyzeBackingDsp(dryBack, null, sr);
        var liveProf = BackingSpaceAnalyzer.AnalyzeBackingDsp(liveBack, null, sr);

        Assert.Equal("backing-dsp", dryProf.Source);
        Assert.Equal("backing-dsp", liveProf.Source);
        Assert.True(liveProf.Rt60MidSec > dryProf.Rt60MidSec + 0.35,
            $"Live RT60 ({liveProf.Rt60MidSec:0.00}s) should exceed Dry RT60 ({dryProf.Rt60MidSec:0.00}s)");
        Assert.True(liveProf.WetMix > dryProf.WetMix + 0.05,
            $"Live wet ({liveProf.WetMix:0.00}) should exceed Dry wet ({dryProf.WetMix:0.00})");
        Assert.True(liveProf.StereoWidth > dryProf.StereoWidth + 0.15,
            $"Live width ({liveProf.StereoWidth:0.00}) should exceed Dry width ({dryProf.StereoWidth:0.00})");
    }

    [Fact]
    public void BackingSpaceCache_RoundTripsAndSharesAcrossSplitTakes()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-space-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var s = new SessionInfo
            {
                Id = "space-1",
                Folder = dir,
                Video = new VideoInfo { File = "video.mp4", Fps = 20, FrameCount = 200 },
                Edit = new EditState { VocalPolish = true, SpaceMode = VocalSpaceMode.Auto, SpaceAmount = 0.72 },
            };
            var prof = AcousticSpaceProfile.ConcertHallPreset with { Source = "ai-clone", Rt60MidSec = 1.88 };
            BackingSpaceCache.Save(s, prof);

            var reloaded = BackingSpaceCache.TryLoad(s);
            Assert.NotNull(reloaded);
            Assert.Equal("ai-clone", reloaded!.Source);
            Assert.Equal(1.88, reloaded.Rt60MidSec, 2);

            var take2 = s.SplitAt(4.0);
            Assert.Equal(VocalSpaceMode.Auto, take2.Edit.SpaceMode);
            Assert.Equal(0.72, take2.Edit.SpaceAmount, 4);
            Assert.Equal(1.88, BackingSpaceCache.TryLoad(take2)!.Rt60MidSec, 2);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
