namespace VocalPracticeRecorder.Core;

public readonly record struct SpaceCloneProgress(string Stage, double Fraction, string Detail);

public sealed record SpaceCloneResult(
    AcousticSpaceProfile Profile,
    bool UsedAiClone,
    string Note);

/// <summary>
/// Analyzes the acoustic space of a backing track so a dry vocal can sit naturally inside the same room/venue
/// without altering pitch:
/// - Tier A (<see cref="AnalyzeBackingDsp"/>): instant (&lt;0.25 s, zero models) blind room/stereo/decay/tone estimator.
/// - Tier B (<see cref="CloneVenueSpaceAsync"/> / <see cref="AnalyzeFromDryAndRoom"/>): local AI room disentanglement
///   using <c>dereverb-room.fp16.onnx</c> on the isolated original singer + 3-band 3-basis NNLS envelope fitting
///   and post-phrase clean tail decay regression to clone the exact live venue's reverb space.
/// </summary>
public static class BackingSpaceAnalyzer
{
    /// <summary>
    /// Resolves the effective <see cref="AcousticSpaceProfile"/> for a session given the chosen mode,
    /// using cached AI/DSP space analysis in <c>Auto</c> mode or instant Tier A DSP analysis on first access.
    /// </summary>
    public static AcousticSpaceProfile ResolveForSession(
        SessionInfo s,
        SessionAudio audio,
        VocalSpaceMode mode,
        AcousticSpaceProfile? cachedProfile = null,
        bool bypassDiskCache = false)
    {
        if (mode != VocalSpaceMode.Auto)
            return AcousticSpaceProfile.FromPreset(mode);

        if (cachedProfile != null)
            return cachedProfile.Sanitized();

        if (!bypassDiskCache)
        {
            var disk = BackingSpaceCache.TryLoad(s);
            if (disk != null)
                return disk;
        }

        // Instant Tier A DSP analysis (<0.25s); if backing-inst already exists, slice ONLY the 30s active window
        // (avoids allocating a 115 MB full-song temporary buffer on 5-minute tracks!).
        var (startFrame, winFrames) = PickActiveWindow(audio.BackingStereo, SessionAudio.Rate, maxSeconds: 30.0);
        int sliceLen = winFrames * 2;
        var backSlice = new float[sliceLen];
        Array.Copy(audio.BackingStereo, startFrame * 2, backSlice, 0, sliceLen);

        float[]? origVocalsSlice = null;
        if (audio.BackingInstStereo is { } inst && inst.Length >= startFrame * 2 + sliceLen)
        {
            origVocalsSlice = new float[sliceLen];
            int baseOff = startFrame * 2;
            for (int i = 0; i < sliceLen; i++) origVocalsSlice[i] = backSlice[i] - inst[baseOff + i];
        }
        return AnalyzeBackingDsp(backSlice, audio.MicMono(s.Edit.MicChannel), SessionAudio.Rate, origVocalsSlice);
    }

    // ==================== Tier A: Instant Blind DSP Space Analysis ====================

    /// <summary>
    /// Instant (&lt;250 ms) blind acoustic space estimation from the backing stereo track (and optional isolated
    /// original vocals / user mic). Works on any track (live concert, studio, or off-vocal karaoke).
    /// </summary>
    public static AcousticSpaceProfile AnalyzeBackingDsp(
        float[] backingStereo,
        float[]? micMono,
        int sampleRate,
        float[]? isolatedOrigVocalsStereo = null)
    {
        int frames = backingStereo.Length / 2;
        if (frames < sampleRate / 2)
            return AcousticSpaceProfile.StudioPreset with { Source = "backing-dsp" };

        // Pick an active ~30s window near the richest part of the song for fast, representative analysis.
        var (startFrame, winFrames) = PickActiveWindow(backingStereo, sampleRate, maxSeconds: 30.0);

        // Prefer isolated original vocals (when available with real vocal energy) for reverb decay & stereo cues,
        // blended with the full backing's stereo width and tonal balance.
        bool hasOrigVoc = false;
        if (isolatedOrigVocalsStereo != null && isolatedOrigVocalsStereo.Length >= (startFrame + winFrames) * 2)
        {
            double vocE = StereoEnergy(isolatedOrigVocalsStereo, startFrame, winFrames);
            double backE = StereoEnergy(backingStereo, startFrame, winFrames);
            hasOrigVoc = vocE > backE * 0.03 && vocE > 1e-6;
        }

        float[] decaySource = hasOrigVoc ? isolatedOrigVocalsStereo! : backingStereo;

        // 1. Stereo diffuseness & width in vocal/presence band (300..6000 Hz).
        var (sideRatio, lrCorr) = MeasureStereoSpace(backingStereo, startFrame, winFrames, sampleRate);
        double vocSideRatio = hasOrigVoc ? MeasureStereoSpace(isolatedOrigVocalsStereo!, startFrame, winFrames, sampleRate).SideRatio : sideRatio;

        // 2. Blind transient/phrase decay RT60 across Low (<500 Hz), Mid (500..2500 Hz), High (>2500 Hz).
        var (rtLow, rtMid, rtHigh, tailPresence) = EstimateBlindDecayRt60(decaySource, startFrame, winFrames, sampleRate, isVocalOnly: hasOrigVoc);

        // Combine decay time + stereo diffuseness into coherent room size & wet balance.
        double spatialIndex = Math.Clamp(
            0.55 * ((rtMid - 0.55) / 1.65)
            + 0.30 * ((vocSideRatio - 0.16) / 0.42)
            + 0.15 * tailPresence,
            0.0, 1.0);

        // Map spatial index cleanly onto physically grounded studio -> Live House -> Concert Hall parameters.
        double rt60Mid = Math.Clamp(0.65 + spatialIndex * 1.55, 0.55, 2.40);
        rt60Mid = 0.55 * rtMid + 0.45 * rt60Mid;
        double rt60Low = Math.Clamp(rtLow > 0.3 ? 0.55 * rtLow + 0.45 * (rt60Mid * 0.96) : rt60Mid * 0.96, 0.45, 2.50);
        double rt60High = Math.Clamp(rtHigh > 0.25 ? 0.55 * rtHigh + 0.45 * (rt60Mid * 0.68) : rt60Mid * 0.68, 0.35, 1.85);

        double preDelayMs = Math.Clamp(12.0 + spatialIndex * 26.0, 10.0, 42.0);
        double earlyLevel = Math.Clamp(0.15 + spatialIndex * 0.17, 0.14, 0.34);
        double wetMix = Math.Clamp(0.15 + spatialIndex * 0.27, 0.14, 0.44);
        double stereoWidth = Math.Clamp(0.55 + (1.0 - Math.Max(0.0, lrCorr)) * 0.52, 0.45, 0.96);
        double duckDepth = Math.Clamp(0.14 + spatialIndex * 0.18, 0.14, 0.32);
        double compRatio = Math.Clamp(2.3 + spatialIndex * 0.75, 2.2, 3.1);

        // 3. Gentle distance / venue tonal contour (strictly bounded ±2.2 dB so user's timbre stays authentic).
        var (warmthDb, presenceDb, airDb) = EstimateDistanceEq(
            hasOrigVoc ? isolatedOrigVocalsStereo! : backingStereo,
            startFrame,
            winFrames,
            micMono,
            sampleRate,
            isRefVocal: hasOrigVoc,
            spatialIndex: spatialIndex);

        return new AcousticSpaceProfile
        {
            Source = "backing-dsp",
            Label = AcousticSpaceProfile.ClassifyLabel(rt60Mid, wetMix),
            PreDelayMs = Math.Round(preDelayMs, 1),
            Rt60LowSec = Math.Round(rt60Low, 2),
            Rt60MidSec = Math.Round(rt60Mid, 2),
            Rt60HighSec = Math.Round(rt60High, 2),
            EarlyLevel = Math.Round(earlyLevel, 3),
            WetMix = Math.Round(wetMix, 3),
            StereoWidth = Math.Round(stereoWidth, 2),
            LowCutHz = Math.Round(80.0 + spatialIndex * 24.0, 0),
            WarmthDb = Math.Round(warmthDb, 2),
            PresenceDb = Math.Round(presenceDb, 2),
            AirDb = Math.Round(airDb, 2),
            CompRatio = Math.Round(compRatio, 2),
            DuckDepth = Math.Round(duckDepth, 2),
        }.Sanitized();
    }

    // ==================== Tier B: Local AI Real-Space Fingerprint Cloning ====================

    /// <summary>
    /// Full local AI space cloning workflow:
    /// 1. Obtains an active 18–22 s excerpt of the original singer from the backing track
    ///    (instant if <c>backing-inst.flac</c> is already cached, else runs separation on the excerpt only).
    /// 2. Runs <c>dereverb-room.fp16.onnx</c> locally (DirectML GPU / CPU fallback) to split
    ///    <c>orig_vocals</c> into <c>dry</c> + <c>room</c>.
    /// 3. Extracts physical room parameters via 3-band 3-basis NNLS &amp; post-phrase clean tail decay regression,
    ///    caches them to <c>backing-space.json</c>, and falls back cleanly to Tier A DSP if the backing has no vocals.
    /// </summary>
    public static async Task<SpaceCloneResult> CloneVenueSpaceAsync(
        SessionInfo s,
        SessionAudio audio,
        VocalSeparationModelId sepModelId,
        IProgress<SpaceCloneProgress>? progress = null,
        CancellationToken ct = default,
        string? modelsDir = null,
        bool? forceCpu = null)
    {
        const int sr = SessionAudio.Rate;
        var micMono = audio.MicMono(s.Edit.MicChannel);

        // Pick the richest ~20s excerpt of the backing track (keeps AI clone super fast: ~5-12s total!).
        var (startFrame, winFrames) = PickActiveWindow(audio.BackingStereo, sr, maxSeconds: 20.0);
        float[] origVocalsExcerpt;

        if (audio.BackingInstStereo is { } cachedInst && cachedInst.Length == audio.BackingStereo.Length)
        {
            progress?.Report(new SpaceCloneProgress("读取已分离的原唱轨…", 0.08, "复用消原唱缓存"));
            origVocalsExcerpt = new float[winFrames * 2];
            int baseOff = startFrame * 2;
            for (int i = 0; i < origVocalsExcerpt.Length; i++)
                origVocalsExcerpt[i] = audio.BackingStereo[baseOff + i] - cachedInst[baseOff + i];
        }
        else
        {
            // Separate only the 20s excerpt so user doesn't wait for the full song!
            var sepSpec = VocalModelCatalog.Get(sepModelId);
            string sepPath;
            if (!VocalModelStore.IsInstalled(sepModelId, modelsDir))
            {
                var dlProg = new Progress<ModelDownloadProgress>(p =>
                {
                    double mb = p.BytesReceived / 1048576.0, tot = Math.Max(mb, p.TotalBytes / 1048576.0);
                    progress?.Report(new SpaceCloneProgress($"下载 {sepSpec.ShortLabel} ({p.SourceLabel}) {mb:0.0}/{tot:0.0} MB…", p.Fraction * 0.30, ""));
                });
                sepPath = await VocalModelStore.EnsureDownloadedAsync(sepModelId, dlProg, ct, modelsDir).ConfigureAwait(false);
            }
            else
            {
                sepPath = VocalModelStore.GetModelPath(sepModelId, modelsDir);
            }

            var excerptBack = new float[winFrames * 2];
            Array.Copy(audio.BackingStereo, startFrame * 2, excerptBack, 0, excerptBack.Length);

            var sepProg = new Progress<SeparationProgress>(p =>
            {
                progress?.Report(new SpaceCloneProgress($"提取原唱样本 ({p.CurrentChunk}/{p.TotalChunks})…", 0.10 + p.Fraction * 0.35, p.Provider));
            });
            var sepRes = await VocalSeparator.SeparateAsync(excerptBack, sr, sepSpec, sepPath, sepProg, ct, forceCpu).ConfigureAwait(false);
            origVocalsExcerpt = sepRes.VocalsStereo;
        }

        // Guard: if the backing track is pure off-vocal (no original singer), fall back transparently to Tier A DSP!
        double vocEnergy = StereoEnergy(origVocalsExcerpt, 0, winFrames);
        double backEnergy = StereoEnergy(audio.BackingStereo, startFrame, winFrames);
        if (vocEnergy < backEnergy * 0.025 || vocEnergy < 1e-6)
        {
            progress?.Report(new SpaceCloneProgress("伴奏无原唱，按乐器声场分析…", 0.90, ""));
            var dspProfile = AnalyzeBackingDsp(audio.BackingStereo, micMono, sr);
            BackingSpaceCache.Save(s, dspProfile);
            progress?.Report(new SpaceCloneProgress("完成", 1.0, dspProfile.CompactSummary));
            return new SpaceCloneResult(dspProfile, UsedAiClone: false, "伴奏中未检测到原唱，已自动按伴奏声场匹配。");
        }

        // Ensure dereverb-room.fp16.onnx (58 MB) is downloaded.
        string dereverbPath;
        if (!VocalModelStore.IsInstalled(VocalSeparationModelId.DereverbRoom, modelsDir))
        {
            var dlProg = new Progress<ModelDownloadProgress>(p =>
            {
                double mb = p.BytesReceived / 1048576.0, tot = Math.Max(mb, p.TotalBytes / 1048576.0);
                progress?.Report(new SpaceCloneProgress($"下载空间模型 ({p.SourceLabel}) {mb:0.0}/{tot:0.0} MB…", 0.45 + p.Fraction * 0.20, ""));
            });
            dereverbPath = await VocalModelStore.EnsureDownloadedAsync(VocalSeparationModelId.DereverbRoom, dlProg, ct, modelsDir).ConfigureAwait(false);
        }
        else
        {
            dereverbPath = VocalModelStore.GetModelPath(VocalSeparationModelId.DereverbRoom, modelsDir);
        }

        // Run dereverb-room on the 18s vocal excerpt to disentangle dry voice vs venue room reverb!
        int dereverbFrames = Math.Min(winFrames, sr * 18);
        var dereverbInput = origVocalsExcerpt.Length == dereverbFrames * 2
            ? origVocalsExcerpt
            : origVocalsExcerpt[..(dereverbFrames * 2)];

        var drProg = new Progress<SeparationProgress>(p =>
        {
            progress?.Report(new SpaceCloneProgress(p.Stage, 0.65 + p.Fraction * 0.28, p.Provider));
        });
        var dereverbRes = await VocalSeparator.DereverbStereoAsync(dereverbInput, sr, dereverbPath, drProg, ct, forceCpu).ConfigureAwait(false);

        progress?.Report(new SpaceCloneProgress("计算混响空间指纹…", 0.95, dereverbRes.ExecutionProvider));
        var cloned = AnalyzeFromDryAndRoom(dereverbRes.DryStereo, dereverbRes.RoomStereo, micMono, sr);
        BackingSpaceCache.Save(s, cloned);
        progress?.Report(new SpaceCloneProgress("空间克隆完成", 1.0, cloned.CompactSummary));
        return new SpaceCloneResult(cloned, UsedAiClone: true, $"已提取原唱现场空间（{cloned.CompactSummary} · {dereverbRes.ExecutionProvider}）");
    }

    /// <summary>
    /// Deterministic physical room parameter extractor from disentangled <paramref name="dryStereo"/> and
    /// <paramref name="roomStereo"/> (<c>orig_vocals = dry + room</c>) via 3-band 3-basis non-negative least squares
    /// (<c>room(t) ~= c0*dry(t) + g*IIR_RT60(dry)(t) + b</c>) fused with ISO-3382 post-phrase clean tail regression,
    /// room stereo width, true late-tail wet calibration, and gentle distance EQ.
    /// </summary>
    public static AcousticSpaceProfile AnalyzeFromDryAndRoom(
        float[] dryStereo,
        float[] roomStereo,
        float[]? micMono,
        int sampleRate)
    {
        int frames = Math.Min(dryStereo.Length, roomStereo.Length) / 2;
        if (frames < sampleRate)
            return AcousticSpaceProfile.StudioPreset with { Source = "ai-clone" };

        // 1. True-stereo 3-band power envelopes (10 ms hop): L & R filtered independently to preserve decorrelated stereo reverb power.
        int hop = Math.Max(1, sampleRate / 100);
        int mCount = frames / hop;
        var dryLow = new double[mCount];
        var dryMid = new double[mCount];
        var dryHigh = new double[mCount];
        var roomLow = new double[mCount];
        var roomMid = new double[mCount];
        var roomHigh = new double[mCount];

        Compute3BandEnvelopes(dryStereo, frames, sampleRate, hop, dryLow, dryMid, dryHigh);
        Compute3BandEnvelopes(roomStereo, frames, sampleRate, hop, roomLow, roomMid, roomHigh);

        // 2. 3-Basis NNLS [c0*dry + g*IIR_RT60(dry) + b] + Post-Phrase Clean Tail Regression per frequency band.
        //    Cleanly strips BOTH zero-lag neural dereverb dry-leakage (c0) AND constant band/crowd bleed floor (b)!
        const double hopSec = 0.01;
        var midFit = FitEnvelopeDecayModel(dryMid, roomMid, hopSec);
        var lowFit = FitEnvelopeDecayModel(dryLow, roomLow, hopSec, fixedPreLag: midFit.PreLag);
        var highFit = FitEnvelopeDecayModel(dryHigh, roomHigh, hopSec, fixedPreLag: midFit.PreLag);

        double trueLateRatio = midFit.TrueLateRatio;
        double rtMid = Math.Clamp(midFit.Rt60Sec, 0.35, 2.55);
        double rtLow = Math.Clamp(lowFit.Confidence >= 0.15 ? lowFit.Rt60Sec : rtMid * 0.96, rtMid * 0.65, Math.Min(2.60, rtMid * 1.25));
        double rtHigh = Math.Clamp(highFit.Confidence >= 0.15 ? highFit.Rt60Sec : rtMid * 0.74, 0.25, Math.Min(2.15, rtMid * 1.06));

        // Pre-delay is directly identifiable when late tail energy is audible and fit R^2 is healthy;
        // otherwise anchor smoothly from RT60 so dry/bleed-dominated stems never peg at 50 ms.
        double preDelayMs = (trueLateRatio >= 0.07 && midFit.Confidence >= 0.35)
            ? Math.Clamp(midFit.PreLag * 10.0 + 4.0, 10.0, 44.0)
            : Math.Clamp(10.0 + (rtMid - 0.50) * 14.0, 10.0, 38.0);

        // 3. Stereo width directly from the room stem's L/R decorrelation.
        var (roomSideRatio, roomCorr) = MeasureStereoSpace(roomStereo, 0, frames, sampleRate);
        double stereoWidth = Math.Clamp(0.45 + (1.0 - Math.Max(0.0, roomCorr)) * 0.55 + roomSideRatio * 0.18, 0.40, 1.0);

        // 4. Calibrate WetMix & EarlyLevel from true late-tail energy (subtracting tiny neural dry-pass baseline floor).
        double netLate = Math.Max(0.0, trueLateRatio - (midFit.ZeroLagRatio > 0.04 ? 0.035 : 0.015));
        double wetMix = Math.Clamp(0.11 + netLate * 1.25, 0.12, 0.46);
        double earlyShare = EstimateEarlyShare(rtMid);
        double earlyLevel = Math.Clamp(0.12 + earlyShare * 0.32 * Math.Min(1.5, wetMix * 3.5), 0.12, 0.38);
        double spatialNorm = Math.Clamp((rtMid - 0.55) / 1.7 + (wetMix - 0.14) / 0.34, 0.0, 2.0) * 0.5;
        double duckDepth = Math.Clamp(0.14 + spatialNorm * 0.18, 0.14, 0.32);
        double compRatio = Math.Clamp(2.3 + spatialNorm * 0.80, 2.2, 3.2);

        // 5. Gentle vocal-to-venue distance EQ comparing orig_vocals (dry+room) against user's dry mic.
        var origVocals = new float[frames * 2];
        for (int i = 0; i < origVocals.Length; i++) origVocals[i] = dryStereo[i] + roomStereo[i];
        var (warmthDb, presenceDb, airDb) = EstimateDistanceEq(origVocals, 0, frames, micMono, sampleRate, isRefVocal: true, spatialIndex: spatialNorm);

        return new AcousticSpaceProfile
        {
            Source = "ai-clone",
            Label = AcousticSpaceProfile.ClassifyLabel(rtMid, wetMix),
            PreDelayMs = Math.Round(preDelayMs, 1),
            Rt60LowSec = Math.Round(rtLow, 2),
            Rt60MidSec = Math.Round(rtMid, 2),
            Rt60HighSec = Math.Round(rtHigh, 2),
            EarlyLevel = Math.Round(earlyLevel, 3),
            WetMix = Math.Round(wetMix, 3),
            StereoWidth = Math.Round(stereoWidth, 2),
            LowCutHz = Math.Round(80.0 + spatialNorm * 25.0, 0),
            WarmthDb = Math.Round(warmthDb, 2),
            PresenceDb = Math.Round(presenceDb, 2),
            AirDb = Math.Round(airDb, 2),
            CompRatio = Math.Round(compRatio, 2),
            DuckDepth = Math.Round(duckDepth, 2),
        }.Sanitized();
    }

    // ==================== Internal Signal Analysis Helpers ====================

    private static (int StartFrame, int FrameCount) PickActiveWindow(float[] stereo, int sampleRate, double maxSeconds)
    {
        int totalFrames = stereo.Length / 2;
        int winFrames = Math.Min(totalFrames, Math.Max(sampleRate, (int)(sampleRate * maxSeconds)));
        if (totalFrames <= winFrames) return (0, totalFrames);

        // Evaluate 1-second RMS blocks to find the window with rich energy AND phrase dynamics (contrast).
        int secCount = totalFrames / sampleRate;
        var secRms = new double[secCount];
        for (int s = 0; s < secCount; s++)
        {
            double sum = 0;
            int baseIdx = s * sampleRate * 2;
            for (int i = 0; i < sampleRate; i += 4)
            {
                float l = stereo[baseIdx + i * 2];
                float r = stereo[baseIdx + i * 2 + 1];
                sum += l * (double)l + r * (double)r;
            }
            secRms[s] = Math.Sqrt(sum / (sampleRate / 2.0));
        }

        int winSec = Math.Max(1, winFrames / sampleRate);
        int bestStartSec = 0;
        double bestScore = -1;
        for (int s = 0; s <= secCount - winSec; s++)
        {
            double mean = 0, sq = 0;
            for (int k = 0; k < winSec; k++) mean += secRms[s + k];
            mean /= winSec;
            for (int k = 0; k < winSec; k++)
            {
                double d = secRms[s + k] - mean;
                sq += d * d;
            }
            double std = Math.Sqrt(sq / winSec);
            // Favor loud active sections with some dynamic breathing room (phrase pauses show reverb tails!).
            double score = mean * (1.0 + 0.5 * std / (mean + 1e-6));
            if (score > bestScore)
            {
                bestScore = score;
                bestStartSec = s;
            }
        }

        int startFrame = Math.Clamp(bestStartSec * sampleRate, 0, totalFrames - winFrames);
        return (startFrame, winFrames);
    }

    private static double StereoEnergy(float[] stereo, int startFrame, int countFrames)
    {
        double sum = 0;
        int end = Math.Min(stereo.Length / 2, startFrame + countFrames);
        for (int f = startFrame; f < end; f += 2)
        {
            float l = stereo[f * 2];
            float r = stereo[f * 2 + 1];
            sum += 0.5 * (l * (double)l + r * (double)r);
        }
        return sum / Math.Max(1, (end - startFrame) / 2);
    }

    private static (double SideRatio, double Correlation) MeasureStereoSpace(float[] stereo, int startFrame, int countFrames, int sampleRate)
    {
        // High-pass @ 280 Hz so mono kick/bass doesn't bias vocal/reverb stereo correlation.
        double hpAlpha = Math.Exp(-2.0 * Math.PI * 280.0 / sampleRate);
        double lpL = 0, lpR = 0;
        double sumMid = 0, sumSide = 0, sumLL = 0, sumRR = 0, sumLR = 0;
        int end = Math.Min(stereo.Length / 2, startFrame + countFrames);

        for (int f = startFrame; f < end; f++)
        {
            double lRaw = stereo[f * 2];
            double rRaw = stereo[f * 2 + 1];
            lpL = hpAlpha * lpL + (1.0 - hpAlpha) * lRaw;
            lpR = hpAlpha * lpR + (1.0 - hpAlpha) * rRaw;
            double l = lRaw - lpL;
            double r = rRaw - lpR;
            double mid = 0.5 * (l + r);
            double side = 0.5 * (l - r);
            sumMid += mid * mid;
            sumSide += side * side;
            sumLL += l * l;
            sumRR += r * r;
            sumLR += l * r;
        }

        double sideRatio = Math.Sqrt(sumSide / Math.Max(1e-12, sumMid + sumSide));
        double corr = sumLR / Math.Sqrt(Math.Max(1e-18, sumLL * sumRR));
        return (sideRatio, Math.Clamp(corr, -1.0, 1.0));
    }

    private static void Compute3BandEnvelopes(
        float[] stereo,
        int frames,
        int sampleRate,
        int hop,
        double[] lowEnv,
        double[] midEnv,
        double[] highEnv)
    {
        double aLow = 1.0 - Math.Exp(-2.0 * Math.PI * 500.0 / sampleRate);
        double aHigh = 1.0 - Math.Exp(-2.0 * Math.PI * 2500.0 / sampleRate);
        // Filter L and R independently and average power 0.5*(L^2 + R^2) so decorrelated stereo hall reverb never cancels out!
        double sLowL = 0, sHighL = 0, sLowR = 0, sHighR = 0;
        int mCount = lowEnv.Length;

        for (int m = 0; m < mCount; m++)
        {
            int f0 = m * hop;
            int f1 = Math.Min(frames, f0 + hop);
            double el = 0, em = 0, eh = 0;
            for (int f = f0; f < f1; f++)
            {
                double xL = stereo[f * 2];
                double xR = stereo[f * 2 + 1];
                sLowL += aLow * (xL - sLowL);
                sHighL += aHigh * (xL - sHighL);
                sLowR += aLow * (xR - sLowR);
                sHighR += aHigh * (xR - sHighR);

                double loL = sLowL, hiL = xL - sHighL, miL = sHighL - loL;
                double loR = sLowR, hiR = xR - sHighR, miR = sHighR - loR;
                el += 0.5 * (loL * loL + loR * loR);
                em += 0.5 * (miL * miL + miR * miR);
                eh += 0.5 * (hiL * hiL + hiR * hiR);
            }
            double inv = 1.0 / Math.Max(1, f1 - f0);
            lowEnv[m] = el * inv;
            midEnv[m] = em * inv;
            highEnv[m] = eh * inv;
        }
    }

    private static (double RtLow, double RtMid, double RtHigh, double TailPresence) EstimateBlindDecayRt60(
        float[] stereo,
        int startFrame,
        int countFrames,
        int sampleRate,
        bool isVocalOnly)
    {
        int hop = Math.Max(1, sampleRate / 50); // 20 ms frames
        int mCount = countFrames / hop;
        if (mCount < 25) return (0.85, 0.90, 0.65, 0.25);

        var slice = new float[countFrames * 2];
        Array.Copy(stereo, startFrame * 2, slice, 0, slice.Length);
        var eLow = new double[mCount];
        var eMid = new double[mCount];
        var eHigh = new double[mCount];
        Compute3BandEnvelopes(slice, countFrames, sampleRate, hop, eLow, eMid, eHigh);

        double MeasureBandRt(double[] env)
        {
            // Convert to dB and find decaying segments following local maxima (drum transients / phrase releases).
            var db = new double[env.Length];
            double maxDb = -120;
            for (int i = 0; i < env.Length; i++)
            {
                db[i] = 10.0 * Math.Log10(env[i] + 1e-12);
                if (db[i] > maxDb) maxDb = db[i];
            }
            double activeFloor = maxDb - 36.0;
            var rts = new List<double>();
            double dt = hop / (double)sampleRate;

            for (int i = 1; i < db.Length - 6; i++)
            {
                if (db[i] < maxDb - 18.0) continue;
                if (db[i] < db[i - 1] || db[i] < db[i + 1]) continue; // not a local peak

                // Follow monotonic drop (allowing tiny 0.8 dB ripple) for up to 1.5s.
                int j = i + 1;
                double minSoFar = db[i];
                int maxSpan = Math.Min(db.Length - 1, i + (int)(1.5 / dt));
                while (j <= maxSpan && db[j] >= activeFloor && db[j] <= minSoFar + 0.8)
                {
                    if (db[j] < minSoFar) minSoFar = db[j];
                    j++;
                }
                int span = j - 1 - i;
                double dropDb = db[i] - minSoFar;
                if (span >= 4 && dropDb >= (isVocalOnly ? 6.0 : 4.5))
                {
                    // Least-squares linear slope on [i .. j-1]
                    double rt = FitDecayRt60(db, i, span + 1, dt);
                    if (rt is >= 0.30 and <= 3.5) rts.Add(rt);
                }
            }

            if (rts.Count == 0) return isVocalOnly ? 0.90 : 1.00;
            rts.Sort();
            // In dense music, fast local drops reflect dry rhythm while the upper-middle quartile (~60th percentile)
            // reflects the room's lingering reverb envelope without getting tricked by single long fade-outs.
            return rts[(int)(rts.Count * 0.60)];
        }

        double rl = MeasureBandRt(eLow);
        double rm = MeasureBandRt(eMid);
        double rh = MeasureBandRt(eHigh);

        // Tail presence: fraction of frames sitting in the ambient tail band (-30..-12 dB below peak).
        double peakMid = eMid.Max();
        int tailCount = 0;
        for (int i = 0; i < eMid.Length; i++)
        {
            double ratio = eMid[i] / Math.Max(1e-12, peakMid);
            if (ratio >= 0.002 && ratio <= 0.08) tailCount++;
        }
        double tailPresence = Math.Clamp(tailCount / (double)eMid.Length * 2.2, 0.0, 1.0);
        return (rl, rm, rh, tailPresence);
    }

    private static double FitDecayRt60(double[] db, int start, int count, double dt)
    {
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int k = 0; k < count; k++)
        {
            double x = k * dt;
            double y = db[start + k];
            sx += x;
            sy += y;
            sxx += x * x;
            sxy += x * y;
        }
        double denom = count * sxx - sx * sx;
        if (Math.Abs(denom) < 1e-12) return 0;
        double slope = (count * sxy - sx * sy) / denom; // dB / sec (negative)
        if (slope >= -5.0) return 0; // slower than 12s -> not a valid decay
        return -60.0 / slope;
    }

    /// <summary>
    /// 3-basis weighted NNLS envelope estimator (<c>room(t) ~= c0*dry(t) + g*IIR_RT60(dry)(t) + b</c>) fused with
    /// direct ISO-3382 post-phrase clean tail regression. Separates zero-lag neural dry residual (<c>c0</c>),
    /// true late reverb (<c>g</c>), and constant band/crowd bleed floor (<c>b</c>) so both clean synthetic rooms
    /// and noisy live-concert AI dereverb outputs yield accurate RT60, PreDelay, and TrueLateRatio.
    /// </summary>
    public static (double Rt60Sec, int PreLag, double Confidence, double TrueLateRatio, double ZeroLagRatio) FitEnvelopeDecayModel(
        double[] dryEnv,
        double[] roomEnv,
        double hopSec = 0.01,
        int? fixedPreLag = null)
    {
        int n = Math.Min(dryEnv.Length, roomEnv.Length);
        if (n < 20) return (0.75, 1, 0, 0, 0);

        double sumDry = 0, maxDry = 0, maxRoom = 0;
        for (int i = 0; i < n; i++)
        {
            sumDry += dryEnv[i];
            if (dryEnv[i] > maxDry) maxDry = dryEnv[i];
            if (roomEnv[i] > maxRoom) maxRoom = roomEnv[i];
        }
        if (maxDry < 1e-12 || maxRoom < 1e-12) return (0.75, 1, 0, 0, 0);

        double eps = maxRoom * 1e-5 + 1e-15; // -50 dB dynamic floor
        var roomLog = new double[n];
        var olsW = new double[n];
        double wFloor = maxRoom * 1e-3 + 1e-12;
        for (int i = 0; i < n; i++)
        {
            roomLog[i] = 10.0 * Math.Log10(roomEnv[i] + eps);
            olsW[i] = 1.0 / (roomEnv[i] + wFloor);
        }

        // Emphasize phrase releases & tails (3.5x weight) where vocal stops expose unobstructed exponential decay.
        var evalW = new double[n];
        double evalWSum = 0, meanRLog = 0;
        for (int i = 0; i < n; i++)
        {
            bool isRelease = (roomEnv[i] > dryEnv[i] * 0.25 && roomEnv[i] > maxRoom * 2e-4)
                          || (i >= 5 && dryEnv[i] < dryEnv[i - 5] * 0.35 && roomEnv[i] > maxRoom * 2e-4);
            double ew = isRelease ? 3.5 : 1.0;
            evalW[i] = ew;
            evalWSum += ew;
            meanRLog += ew * roomLog[i];
        }
        meanRLog /= evalWSum;
        double varRLog = 0;
        for (int i = 0; i < n; i++)
        {
            double d = roomLog[i] - meanRLog;
            varRLog += evalW[i] * d * d;
        }

        int lagMin = fixedPreLag ?? 1;
        int lagMax = fixedPreLag ?? 4; // 10..40 ms @ 10 ms/hop
        var tail = new double[n];

        double bestRt = 0.75, bestScore = -1e9, bestLateR = 0, bestZeroR = 0, bestB = 0;
        int bestLag = lagMin;

        double EvaluateCandidate(double rt, int lag, out double lateR, out double zeroR, out double bOut)
        {
            double alpha = Math.Pow(10.0, -6.0 * hopSec / rt);
            double norm = 1.0 - alpha;
            double acc = 0;
            for (int i = 0; i < n; i++)
            {
                double src = i >= lag ? dryEnv[i - lag] : 0.0;
                acc = alpha * acc + norm * src;
                tail[i] = acc;
            }

            var (c0, g, b) = Solve3x3Nnls(dryEnv, tail, roomEnv, olsW, n);
            double sse = 0;
            for (int i = 0; i < n; i++)
            {
                double p = c0 * dryEnv[i] + g * tail[i] + b;
                double e = 10.0 * Math.Log10(p + eps) - roomLog[i];
                sse += evalW[i] * e * e;
            }
            double sumT = 0;
            for (int i = 0; i < n; i++) sumT += g * tail[i];
            lateR = Math.Sqrt(sumT / Math.Max(1e-12, sumDry));
            zeroR = Math.Sqrt(c0);
            bOut = b;
            return varRLog > 1e-6 ? 1.0 - sse / varRLog : -1e9;
        }

        // Coarse logarithmic grid: 0.28s .. 2.45s (32 candidates per lag).
        for (int lag = lagMin; lag <= lagMax; lag++)
        {
            for (int k = 0; k <= 32; k++)
            {
                double rt = 0.28 * Math.Pow(2.45 / 0.28, k / 32.0);
                double sc = EvaluateCandidate(rt, lag, out double lr, out double zr, out double bEst);
                if (sc > bestScore)
                {
                    bestScore = sc;
                    bestRt = rt;
                    bestLag = lag;
                    bestLateR = lr;
                    bestZeroR = zr;
                    bestB = bEst;
                }
            }
        }

        // Golden-section refinement around bestRt for ~0.01s precision.
        double lo = Math.Max(0.26, bestRt * 0.84);
        double hi = Math.Min(2.55, bestRt * 1.18);
        for (int iter = 0; iter < 10; iter++)
        {
            double m1 = lo + (hi - lo) * 0.382;
            double m2 = lo + (hi - lo) * 0.618;
            if (EvaluateCandidate(m1, bestLag, out _, out _, out _) > EvaluateCandidate(m2, bestLag, out _, out _, out _)) hi = m2;
            else lo = m1;
        }
        bestRt = 0.5 * (lo + hi);
        bestScore = EvaluateCandidate(bestRt, bestLag, out bestLateR, out bestZeroR, out bestB);

        // 2. Direct Post-Phrase Clean Tail Decay (ISO-3382 T15/T20 on unobstructed vocal pauses).
        var (segRt, segCount) = MeasurePostPhraseRt60(dryEnv, roomEnv, bestB, maxRoom, hopSec);

        double finalRt = bestRt;
        if (segCount >= 2)
            finalRt = 0.60 * segRt + 0.40 * bestRt;
        else if (segCount == 1)
            finalRt = 0.45 * segRt + 0.55 * bestRt;

        // Dry close-mic guard: negligible late-tail energy must not hallucinate a cathedral from residual noise.
        if (bestLateR < 0.075)
            finalRt = Math.Min(finalRt, 0.72);
        else if (bestScore < 0.25 && segCount == 0)
            // Hyper-dense chorus with zero vocal pauses & low R^2: anchor smoothly from measured late-tail energy.
            finalRt = Math.Clamp(0.65 + bestLateR * 4.5, 0.75, 2.15);

        return (Math.Clamp(finalRt, 0.30, 2.55), bestLag, Math.Clamp(bestScore, 0, 1), bestLateR, bestZeroR);
    }

    private static (double MedianRt60, int SegmentCount) MeasurePostPhraseRt60(
        double[] dryEnv,
        double[] roomEnv,
        double bleedEst,
        double maxRoom,
        double hopSec)
    {
        int n = Math.Min(dryEnv.Length, roomEnv.Length);
        if (n < 40) return (0, 0);

        var sortedRoom = new double[n];
        Array.Copy(roomEnv, sortedRoom, n);
        Array.Sort(sortedRoom);
        double floorEst = Math.Min(bleedEst, sortedRoom[(int)(n * 0.08)]);

        var dryDb = new double[n];
        var sortedDryDb = new double[n];
        var netRoomDb = new double[n];
        for (int i = 0; i < n; i++)
        {
            double d = 10.0 * Math.Log10(dryEnv[i] + 1e-15);
            dryDb[i] = d;
            sortedDryDb[i] = d;
            netRoomDb[i] = 10.0 * Math.Log10(Math.Max(maxRoom * 1e-6, roomEnv[i] - floorEst * 0.85));
        }
        Array.Sort(sortedDryDb);
        double dryP85 = sortedDryDb[(int)(n * 0.85)];
        double roomFloorDb = 10.0 * Math.Log10(maxRoom * 1e-4 + floorEst * 1.5 + 1e-15);

        var segRts = new List<double>();
        for (int i = 15; i < n - 25; i++)
        {
            double recentPeak = -120;
            for (int j = i - 15; j <= i - 3; j++) if (dryDb[j] > recentPeak) recentPeak = dryDb[j];
            if (recentPeak < dryP85 - 10.0 || dryDb[i] > recentPeak - 12.0) continue;

            // Skip first 60 ms (6 frames) so early reflections & sidechain release settle cleanly.
            int s = i + 6;
            if (s >= n - 12 || dryDb[s] > recentPeak - 12.0 || netRoomDb[s] < roomFloorDb + 5.5) continue;

            int e = s;
            double startDb = netRoomDb[s];
            while (e < n - 1 && e - s < 120
                && dryDb[e] < recentPeak - 12.0
                && netRoomDb[e] > roomFloorDb + 2.0
                && netRoomDb[e] > startDb - 25.0)
                e++;

            int len = e - s;
            if (len < 12) continue;

            double mx = 0, my = 0;
            for (int k = 0; k < len; k++) { mx += k * hopSec; my += netRoomDb[s + k]; }
            mx /= len; my /= len;
            double num = 0, den = 0, sy = 0;
            for (int k = 0; k < len; k++)
            {
                double dx = k * hopSec - mx, dy = netRoomDb[s + k] - my;
                num += dx * dy; den += dx * dx; sy += dy * dy;
            }
            double slope = num / Math.Max(1e-9, den);
            double r2 = (den > 1e-9 && sy > 1e-6) ? (num * num) / (den * sy) : 0;
            if (slope < -18.0 && slope > -220.0 && r2 >= 0.55)
            {
                segRts.Add(Math.Clamp(-60.0 / slope, 0.28, 2.55));
                i = e;
            }
        }

        if (segRts.Count == 0) return (0, 0);
        segRts.Sort();
        return (segRts[segRts.Count / 2], segRts.Count);
    }

    /// <summary>Exact global-optimum 3-variable weighted non-negative least squares via active-set enumeration.</summary>
    private static (double X0, double X1, double X2) Solve3x3Nnls(double[] f0, double[] f1, double[] y, double[] w, int n)
    {
        double g00 = 0, g01 = 0, g02 = 0, g11 = 0, g12 = 0, g22 = 0, r0 = 0, r1 = 0, r2 = 0;
        for (int i = 0; i < n; i++)
        {
            double wi = w[i], a = f0[i], b = f1[i], yi = y[i];
            double wa = wi * a, wb = wi * b;
            g00 += wa * a; g01 += wa * b; g02 += wa;
            g11 += wb * b; g12 += wb; g22 += wi;
            r0 += wa * yi; r1 += wb * yi; r2 += wi * yi;
        }

        double bestObj = double.PositiveInfinity, bx0 = 0, bx1 = 0, bx2 = 0;
        void TryCandidate(double x0, double x1, double x2)
        {
            if (x0 < 0 || x1 < 0 || x2 < 0 || double.IsNaN(x0) || double.IsNaN(x1) || double.IsNaN(x2)) return;
            double obj = x0 * (g00 * x0 + 2 * g01 * x1 + 2 * g02 * x2 - 2 * r0)
                       + x1 * (g11 * x1 + 2 * g12 * x2 - 2 * r1)
                       + x2 * (g22 * x2 - 2 * r2);
            if (obj < bestObj) { bestObj = obj; bx0 = x0; bx1 = x1; bx2 = x2; }
        }

        TryCandidate(0, 0, 0);
        if (g00 > 1e-18) TryCandidate(r0 / g00, 0, 0);
        if (g11 > 1e-18) TryCandidate(0, r1 / g11, 0);
        if (g22 > 1e-18) TryCandidate(0, 0, r2 / g22);

        static void Solve2(double a00, double a01, double a11, double b0, double b1, Action<double, double> cb)
        {
            double det = a00 * a11 - a01 * a01;
            if (Math.Abs(det) > 1e-24) cb((a11 * b0 - a01 * b1) / det, (-a01 * b0 + a00 * b1) / det);
        }
        Solve2(g00, g01, g11, r0, r1, (u, v) => TryCandidate(u, v, 0));
        Solve2(g00, g02, g22, r0, r2, (u, v) => TryCandidate(u, 0, v));
        Solve2(g11, g12, g22, r1, r2, (u, v) => TryCandidate(0, u, v));

        double c00 = g11 * g22 - g12 * g12;
        double c01 = -(g01 * g22 - g12 * g02);
        double c02 = g01 * g12 - g11 * g02;
        double c11 = g00 * g22 - g02 * g02;
        double c12 = -(g00 * g12 - g01 * g02);
        double c22 = g00 * g11 - g01 * g01;
        double det3 = g00 * c00 + g01 * c01 + g02 * c02;
        if (Math.Abs(det3) > 1e-28)
        {
            TryCandidate(
                (c00 * r0 + c01 * r1 + c02 * r2) / det3,
                (c01 * r0 + c11 * r1 + c12 * r2) / det3,
                (c02 * r0 + c12 * r1 + c22 * r2) / det3);
        }
        return (bx0, bx1, bx2);
    }

    private static double EstimateEarlyShare(double rt60Sec)
    {
        // Fraction of an exponential decay's energy arriving in the first 80 ms.
        double frac80 = 1.0 - Math.Pow(10.0, -6.0 * 0.080 / Math.Max(0.25, rt60Sec));
        return Math.Clamp(0.25 + 0.55 * frac80, 0.20, 0.80);
    }

    private static (double WarmthDb, double PresenceDb, double AirDb) EstimateDistanceEq(
        float[] refStereo,
        int startFrame,
        int countFrames,
        float[]? micMono,
        int sampleRate,
        bool isRefVocal,
        double spatialIndex)
    {
        // Base venue distance contour: bigger live venues roll off intimate close-mic air slightly and tidy up proximity boom.
        double warmth = -0.2 - spatialIndex * 0.8;
        double presence = 0.4 + (0.5 - spatialIndex) * 0.4;
        double air = 1.2 - spatialIndex * 2.6;

        // When we have BOTH isolated original vocal AND user's dry mic, gently nudge broad spectral tilt
        // (max ±1.5 dB adjustment) so mic distance & brightness feel cohesive without altering the user's voice.
        if (isRefVocal && micMono != null && micMono.Length >= sampleRate)
        {
            var refBands = Measure3BandRatiosDb(refStereo, startFrame, countFrames, sampleRate, stereo: true);
            var micBands = Measure3BandRatiosDb(micMono, 0, Math.Min(micMono.Length, sampleRate * 30), sampleRate, stereo: false);
            if (refBands.Valid && micBands.Valid)
            {
                // Apply only 35% of the tilt difference, strictly clamped so timbre stays natural.
                double dWarm = Math.Clamp((refBands.LowVsMidDb - micBands.LowVsMidDb) * 0.30, -1.8, 1.8);
                double dAir = Math.Clamp((refBands.HighVsMidDb - micBands.HighVsMidDb) * 0.30, -2.0, 1.8);
                warmth = Math.Clamp(0.5 * warmth + 0.5 * dWarm, -2.2, 2.2);
                air = Math.Clamp(0.5 * air + 0.5 * dAir, -2.8, 2.0);
            }
        }

        return (warmth, presence, air);
    }

    private static (bool Valid, double LowVsMidDb, double HighVsMidDb) Measure3BandRatiosDb(
        float[] samples,
        int startFrame,
        int countFrames,
        int sampleRate,
        bool stereo)
    {
        int step = stereo ? 2 : 1;
        int totalFrames = samples.Length / step;
        int end = Math.Min(totalFrames, startFrame + countFrames);
        if (end - startFrame < sampleRate / 2) return (false, 0, 0);

        // Simple 1-pole crossover bands: Low 120..420 Hz, Mid 420..3600 Hz, High >3600 Hz.
        double aHp = Math.Exp(-2.0 * Math.PI * 120.0 / sampleRate);
        double aLo = 1.0 - Math.Exp(-2.0 * Math.PI * 420.0 / sampleRate);
        double aHi = 1.0 - Math.Exp(-2.0 * Math.PI * 3600.0 / sampleRate);
        double hp = 0, lo = 0, hi = 0;
        double eLo = 0, eMid = 0, eHi = 0;

        for (int f = startFrame; f < end; f++)
        {
            double raw = stereo ? 0.5 * (samples[f * 2] + samples[f * 2 + 1]) : samples[f];
            hp = aHp * hp + (1.0 - aHp) * raw;
            double x = raw - hp;
            lo += aLo * (x - lo);
            hi += aHi * (x - hi);
            double bandLo = lo;
            double bandMid = hi - lo;
            double bandHi = x - hi;
            eLo += bandLo * bandLo;
            eMid += bandMid * bandMid;
            eHi += bandHi * bandHi;
        }
        if (eMid < 1e-9) return (false, 0, 0);
        return (true, 10.0 * Math.Log10((eLo + 1e-12) / eMid), 10.0 * Math.Log10((eHi + 1e-12) / eMid));
    }
}
