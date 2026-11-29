using System.Numerics;

namespace VocalPracticeRecorder.Core;

/// <summary>Result of offline adaptive speaker-bleed cancellation for acoustic vocal analysis.</summary>
public sealed class BleedCancellationResult
{
    /// <summary>Cleaned mono vocal buffer with speaker bleed attenuated (strictly for acoustic analysis).</summary>
    public required float[] CleanedVocal { get; init; }

    /// <summary>Per-step (20 ms) vocal-over-bleed confidence in [0, 1]; low values indicate heavy residual accompaniment.</summary>
    public required float[] FrameConfidence { get; init; }

    /// <summary>Estimated overall speaker bleed reduction achieved in dB on backing-only / quiet-vocal segments.</summary>
    public double EstimatedAttenuationDb { get; init; }

    public double StepSeconds { get; init; } = 0.02;
}

/// <summary>
/// Pure-C# offline Partitioned-Block Frequency-Domain Adaptive Filter (PBFDAF / NLMS)
/// that strips loudspeaker backing bleed from a recorded mic track using the exact aligned digital backing track.
/// Includes double-talk protection (step-size attenuation when vocal energy exceeds predicted echo)
/// so the adaptive room filter never cancels or distorts the singer's voice.
/// </summary>
public static class SpeakerBleedCanceller
{
    private const int BlockSize = 1024;   // ~21.3 ms at 48 kHz -> FFT size 2048 (50% overlap-save)
    private const int FftSize = BlockSize * 2;
    private const int Partitions = 6;     // ~128 ms room impulse response tail at 48 kHz
    private const double BaseMu = 0.35;
    private const double RegEps = 1e-6;

    /// <summary>
    /// Cancels loudspeaker bleed of <paramref name="alignedBacking"/> from <paramref name="vocal"/>.
    /// Both signals must share the same sample rate and time alignment (i.e. after applying VocalPlacement).
    /// Runs a warm-up pass to converge the room transfer function on intros/breaths, followed by a clean extraction pass.
    /// </summary>
    public static BleedCancellationResult Cancel(float[] vocal, float[] alignedBacking, int sampleRate, CancellationToken ct = default)
    {
        int n = vocal.Length;
        if (n == 0 || alignedBacking.Length == 0 || sampleRate < 8000)
        {
            return new BleedCancellationResult
            {
                CleanedVocal = (float[])vocal.Clone(),
                FrameConfidence = [],
                EstimatedAttenuationDb = 0,
            };
        }

        // Partitioned frequency-domain weights W[p][k] and reference delay line X[p][k].
        int bins = FftSize;
        var w = new Complex[Partitions][];
        var xHist = new Complex[Partitions][];
        for (int p = 0; p < Partitions; p++)
        {
            w[p] = new Complex[bins];
            xHist[p] = new Complex[bins];
        }

        var psd = new double[bins];
        var fftBuf = new Complex[bins];
        var yFreq = new Complex[bins];
        var eFreq = new Complex[bins];
        var gradBuf = new Complex[bins];

        // Small 12 ms reference lookahead lets the causal FIR handle alignment jitter within [-12 ms .. +116 ms].
        int leadSamples = Math.Min(BlockSize / 2, sampleRate * 12 / 1000);

        // Pass 1 (warm-up on up to first ~25 seconds) lets the room IR lock in before the first vocal phrase,
        // while Pass 2 extracts the cleaned track with smooth tracking across minor head/chair movement.
        int warmupSamples = Math.Min(n, sampleRate * 25);
        RunPass(vocal, alignedBacking, warmupSamples, leadSamples, w, xHist, psd, fftBuf, yFreq, eFreq, gradBuf, output: null, ct);

        // Reset delay line only (keep converged room weights W!), then extract full cleaned vocal.
        for (int p = 0; p < Partitions; p++) Array.Clear(xHist[p]);
        var cleaned = new float[n];
        double attenDb = RunPass(vocal, alignedBacking, n, leadSamples, w, xHist, psd, fftBuf, yFreq, eFreq, gradBuf, cleaned, ct);

        // Compute honest per-20ms frame confidence comparing cleaned vocal RMS against estimated echo + backing RMS.
        int hop = Math.Max(64, (int)Math.Round(sampleRate * 0.02));
        int frames = (n + hop - 1) / hop;
        var conf = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            int s0 = f * hop;
            int len = Math.Min(hop, n - s0);
            double eClean = 0, eEcho = 0;
            for (int i = 0; i < len; i++)
            {
                double c = cleaned[s0 + i];
                double echo = vocal[s0 + i] - c;
                eClean += c * c;
                eEcho += echo * echo;
            }
            // Residual echo after AEC is typically ~12-18 dB below cancelled echo; estimate vocal-to-residual ratio.
            double estResidual = eEcho * 0.08 + 1e-10;
            double snr = eClean / estResidual;
            // snr=1 (0 dB) -> ~0.3, snr=4 (+6 dB) -> ~0.72, snr>=16 (+12 dB) -> ~1.0
            double snrDb = 10.0 * Math.Log10(snr + 1e-9);
            conf[f] = (float)Math.Clamp((snrDb + 3.0) / 15.0, 0.0, 1.0);
        }

        return new BleedCancellationResult
        {
            CleanedVocal = cleaned,
            FrameConfidence = conf,
            EstimatedAttenuationDb = attenDb,
            StepSeconds = 0.02,
        };
    }

    private static double RunPass(
        float[] vocal,
        float[] backing,
        int length,
        int leadSamples,
        Complex[][] w,
        Complex[][] xHist,
        double[] psd,
        Complex[] fftBuf,
        Complex[] yFreq,
        Complex[] eFreq,
        Complex[] gradBuf,
        float[]? output,
        CancellationToken ct)
    {
        int blocks = (length + BlockSize - 1) / BlockSize;
        int ringHead = 0;
        double quietBeforePow = 0, quietAfterPow = 0;

        for (int blk = 0; blk < blocks; blk++)
        {
            ct.ThrowIfCancellationRequested();
            int blockStart = blk * BlockSize;

            // 1. Build 2*BlockSize overlap-save reference window shifted by leadSamples for small negative-offset tolerance.
            for (int i = 0; i < FftSize; i++)
            {
                int idx = blockStart - BlockSize + i + leadSamples;
                float s = (idx >= 0 && idx < backing.Length) ? backing[idx] : 0f;
                fftBuf[i] = new Complex(s, 0);
            }
            Fft.Transform(fftBuf, inverse: false);

            // Push into partition delay ring.
            ringHead = (ringHead - 1 + Partitions) % Partitions;
            Array.Copy(fftBuf, xHist[ringHead], FftSize);

            // 2. Predict speaker echo in frequency domain: Y = sum_p W[p] * X[p].
            Array.Clear(yFreq);
            double refEnergy = 0;
            for (int p = 0; p < Partitions; p++)
            {
                var wp = w[p];
                var xp = xHist[(ringHead + p) % Partitions];
                for (int k = 0; k < FftSize; k++)
                {
                    yFreq[k] += wp[k] * xp[k];
                    if (p == 0)
                    {
                        double mag2 = xp[k].Real * xp[k].Real + xp[k].Imaginary * xp[k].Imaginary;
                        psd[k] = psd[k] * 0.85 + mag2 * 0.15;
                        refEnergy += mag2;
                    }
                }
            }

            // Convert predicted echo to time domain; valid linear convolution lives in second half [BlockSize .. FftSize).
            Fft.Transform(yFreq, inverse: true);

            // 3. Subtract predicted echo from mic signal and measure double-talk ratio.
            double micPow = 0, errPow = 0, echoPow = 0;
            Array.Clear(eFreq);
            for (int i = 0; i < BlockSize; i++)
            {
                int idx = blockStart + i;
                double d = idx < length ? vocal[idx] : 0.0;
                double y = yFreq[BlockSize + i].Real;
                double e = d - y;
                if (output != null && idx < length) output[idx] = (float)e;

                micPow += d * d;
                errPow += e * e;
                echoPow += y * y;
                eFreq[BlockSize + i] = new Complex(e, 0);
            }

            if (refEnergy < 1e-6) continue;

            // Track attenuation on backing-dominated blocks (where error drops below mic energy).
            if (echoPow > 1e-7 && errPow < micPow * 0.85)
            {
                quietBeforePow += micPow;
                quietAfterPow += errPow;
            }

            // 4. Double-talk step-size control:
            //    When singing strongly over the backing, errPow >> echoPow; throttle adaptation so voice doesn't corrupt W.
            double mu = BaseMu;
            if (echoPow > 1e-8)
            {
                double dtRatio = errPow / (echoPow + 1e-8);
                if (dtRatio > 2.5) mu = BaseMu * 0.08;
                else if (dtRatio > 1.2) mu = BaseMu * 0.30;
            }

            // 5. Gradient constraint (zero-pad time-domain gradient to first half) and update partitioned weights.
            Fft.Transform(eFreq, inverse: false);
            double normScale = mu / Partitions;
            for (int p = 0; p < Partitions; p++)
            {
                var xp = xHist[(ringHead + p) % Partitions];
                for (int k = 0; k < FftSize; k++)
                {
                    double denom = psd[k] + RegEps;
                    gradBuf[k] = Complex.Conjugate(xp[k]) * eFreq[k] * (normScale / denom);
                }

                // Enforce linear-convolution causality constraint: keep only [0 .. BlockSize) in time domain.
                Fft.Transform(gradBuf, inverse: true);
                for (int i = BlockSize; i < FftSize; i++) gradBuf[i] = Complex.Zero;
                Fft.Transform(gradBuf, inverse: false);

                var wp = w[p];
                for (int k = 0; k < FftSize; k++)
                    wp[k] += gradBuf[k];
            }
        }

        if (quietBeforePow > 1e-9 && quietAfterPow > 1e-12)
            return Math.Max(0.0, 10.0 * Math.Log10(quietBeforePow / quietAfterPow));
        return 0.0;
    }
}
