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

    [Fact]
    public async Task VocalPolishCache_NeverLivelocksOrSpawnsConcurrentRendersUnder100HzAudioSpam()
    {
        // Regression invariant for the 25 GB RAM / 91% CPU / 0%-reverb livelock bug:
        // Repeatedly polling from a 100 Hz WASAPI Read() callback while a render is in flight must NEVER
        // restart/cancel the in-flight render or launch concurrent renders, AND rapid slider key changes
        // must cooperatively cancel stale renders while keeping max concurrency strictly == 1.
        using var cache = new VocalPolishCache();
        int active = 0, maxActive = 0, totalStarts = 0;

        float[] SlowRender(string tag, CancellationToken ct)
        {
            int cur = Interlocked.Increment(ref active);
            Interlocked.Increment(ref totalStarts);
            int prevMax;
            while (cur > (prevMax = Volatile.Read(ref maxActive)))
                Interlocked.CompareExchange(ref maxActive, cur, prevMax);
            try
            {
                for (int i = 0; i < 12; i++)
                {
                    if (ct.IsCancellationRequested) return [];
                    Thread.Sleep(10);
                }
                return [tag.Length];
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        // Phase 1: Simulate 100 Hz WASAPI Read() calling RequestRender with the SAME key 50 times during a 120ms render.
        for (int i = 0; i < 50; i++)
        {
            if (cache.Buffer == null && !cache.IsBusy)
                cache.RequestRender("auto:85", MicChannel.Left, ct => SlowRender("auto:85", ct));
            cache.RequestRender("auto:85", MicChannel.Left, ct => SlowRender("auto:85", ct));
            await Task.Delay(5);
        }

        // Wait up to 2s for completion — must NOT livelock!
        for (int i = 0; i < 100 && cache.Buffer == null; i++) await Task.Delay(20);
        Assert.NotNull(cache.Buffer);
        Assert.Equal("auto:85", cache.ReadyKey);
        Assert.Equal(1, totalStarts); // Executed ONCE, not 50 times!
        Assert.Equal(1, maxActive);   // Strictly serialized!

        // Phase 2: Simulate rapid slider drag bursting 20 keys while render is in-flight — must coalesce pending keys,
        // keep max concurrency strictly == 1, and settle on the final key!
        int startsBeforeBurst = totalStarts;
        for (int k = 1; k <= 20; k++)
        {
            string key = $"slider:{k}";
            cache.RequestRender(key, MicChannel.Left, ct => SlowRender(key, ct));
            if (k == 1) await Task.Delay(20); // let slider:1 enter SlowRender before bursting 2..20
        }
        for (int i = 0; i < 150 && cache.ReadyKey != "slider:20"; i++) await Task.Delay(20);
        Assert.Equal("slider:20", cache.ReadyKey);
        Assert.Equal(1, maxActive);
        Assert.True(totalStarts - startsBeforeBurst <= 4, $"Expected cooperative coalescing of burst drags, got {totalStarts - startsBeforeBurst} starts");

        // Phase 3: Switching mic channel must immediately clear incompatible channel buffer so wrong channel never plays!
        cache.RequestRender("right:85", MicChannel.Right, ct => SlowRender("right:85", ct));
        Assert.Null(cache.Current);
        for (int i = 0; i < 150 && cache.ReadyKey != "right:85"; i++) await Task.Delay(20);
        Assert.Equal(MicChannel.Right, cache.Current!.Channel);

        // Phase 4: Render exception must record FailedKey and keep previous/null buffer (NEVER publish empty silence!).
        cache.RequestRender("boom", MicChannel.Left, _ => throw new InvalidOperationException("simulated dsp error"));
        for (int i = 0; i < 100 && cache.IsBusy; i++) await Task.Delay(20);
        Assert.Equal("boom", cache.FailedKey);
        Assert.Null(cache.Buffer); // cleared because channel switched to Left, and exception did NOT publish []

        // Phase 5: Dispose clears buffer immediately.
        cache.Dispose();
        Assert.Null(cache.Buffer);
    }

    [Fact]
    public void StereoSpaceEngine_Long20sSweepAcrossRt60s_NeverThrowsIndexOutOfRange()
    {
        // P0 regression invariant: exact 48 kHz, 778,800+ sample (20s) sweep across RT60s including 1.40s
        // that previously triggered float32 readPos=-1e-7f + len == len IndexOutOfRangeException!
        const int sr = 48000;
        var longBuf = new float[sr * 20]; // 960,000 samples (> 778,800 overrun point)
        for (int i = 0; i < 4800; i++) longBuf[i] = 0.25f * MathF.Sin(2 * MathF.PI * 330f * i / sr);

        foreach (double rt in new[] { 0.40, 0.74, 1.25, 1.40, 1.95, 2.55 })
        {
            var prof = AcousticSpaceProfile.LiveHousePreset with { Rt60LowSec = rt, Rt60MidSec = rt, Rt60HighSec = rt * 0.75 };
            var outStereo = VocalPolish.ProcessStereo(longBuf, sr, prof, 0.85);
            Assert.Equal(longBuf.Length * 2, outStereo.Length);
            Assert.False(float.IsNaN(outStereo[^1]) || float.IsInfinity(outStereo[^1]));
        }
    }

    [Fact]
    public void StereoSpaceEngine_IrNormalizedWetGain_IsConsistentAcrossRoomSizes()
    {
        // P1 regression invariant: holding WetMix=0.30 constant across 0.65s..2.2s rooms must keep
        // actual wet-to-dry RMS closely calibrated (no -28 dB studio vanish or >3.5 dB RT60 swing!).
        const int sr = 48000;
        var rng = new Random(42);
        var burst = new float[sr * 4];
        for (int i = 0; i < sr; i++) burst[i] = (float)((rng.NextDouble() * 2 - 1) * 0.20);
        var dryOnly = VocalPolish.ProcessStereo(burst, sr, AcousticSpaceProfile.StudioPreset, 0.0);

        double MeasureWetDb(double rt60)
        {
            var p = AcousticSpaceProfile.LiveHousePreset with
            {
                Rt60LowSec = rt60, Rt60MidSec = rt60, Rt60HighSec = rt60 * 0.80,
                WetMix = 0.30, EarlyLevel = 0.08, DuckDepth = 0.0,
            };
            var y = VocalPolish.ProcessStereo(burst, sr, p, 1.0);
            double dot = 0, dd = 0;
            for (int i = 0; i < y.Length; i++) { dot += y[i] * (double)dryOnly[i]; dd += dryOnly[i] * (double)dryOnly[i]; }
            double a = dot / Math.Max(1e-12, dd);
            double revE = 0, dryE = 0;
            for (int i = 0; i < y.Length; i++)
            {
                double d = a * dryOnly[i];
                double r = y[i] - d;
                dryE += d * d;
                revE += r * r;
            }
            return 10.0 * Math.Log10(revE / Math.Max(1e-12, dryE));
        }

        double dbShort = MeasureWetDb(0.65);
        double dbMid = MeasureWetDb(1.40);
        double dbLong = MeasureWetDb(2.20);

        // Target for WetMix=0.30 is roughly -10.5 dB; all three room sizes must sit in [-14, -7] dB and within 3 dB of each other.
        Assert.InRange(dbShort, -14.5, -7.0);
        Assert.InRange(dbMid, -14.5, -7.0);
        Assert.InRange(dbLong, -14.5, -7.0);
        Assert.True(Math.Max(dbShort, Math.Max(dbMid, dbLong)) - Math.Min(dbShort, Math.Min(dbMid, dbLong)) < 3.0,
            $"FDN wet return drifted too much across RT60s: 0.65s={dbShort:0.1}dB, 1.40s={dbMid:0.1}dB, 2.20s={dbLong:0.1}dB");
    }

    [Fact]
    public void BackingSpaceCache_RejectsStaleUnversionedProfiles()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-space-ver-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var s = new SessionInfo { Id = "ver-1", Folder = dir };
            // Legacy v1/unversioned JSON without SchemaVersion must be ignored so new calibration takes effect.
            File.WriteAllText(BackingSpaceCache.CachePath(s), """{"Source":"ai-clone","Label":"厅堂","Rt60MidSec":2.8,"WetMix":0.16}""");
            Assert.Null(BackingSpaceCache.TryLoad(s));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
