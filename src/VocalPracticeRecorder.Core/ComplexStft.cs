using System.Collections.Concurrent;

namespace VocalPracticeRecorder.Core;

/// <summary>
/// High-performance radix-2 complex STFT / iSTFT matching PyTorch's
/// <c>torch.stft(..., center=True, pad_mode="reflect")</c> and <c>torch.istft(...)</c>,
/// plus a zero-phase polyphase Kaiser-windowed sinc resampler for 48 kHz &lt;-&gt; 44.1 kHz
/// sample-aligned subtraction with zero group delay.
/// </summary>
public static class ComplexStft
{
    private sealed class Radix2Plan
    {
        public readonly int N;
        public readonly int[] BitRev;
        public readonly double[] CosFwd;
        public readonly double[] SinFwd;
        public readonly double[] CosInv;
        public readonly double[] SinInv;

        public Radix2Plan(int n)
        {
            if (n <= 0 || (n & (n - 1)) != 0) throw new ArgumentException("FFT size must be a power of two.", nameof(n));
            N = n;
            BitRev = new int[n];
            for (int i = 1, j = 0; i < n; i++)
            {
                int bit = n >> 1;
                for (; (j & bit) != 0; bit >>= 1) j ^= bit;
                j ^= bit;
                BitRev[i] = j;
            }
            int half = n >> 1;
            CosFwd = new double[half];
            SinFwd = new double[half];
            CosInv = new double[half];
            SinInv = new double[half];
            for (int k = 0; k < half; k++)
            {
                double a = 2.0 * Math.PI * k / n;
                double c = Math.Cos(a);
                double s = Math.Sin(a);
                CosFwd[k] = c;
                SinFwd[k] = -s;
                CosInv[k] = c;
                SinInv[k] = s;
            }
        }
    }

    private static readonly ConcurrentDictionary<int, Radix2Plan> Plans = new();
    private static readonly ConcurrentDictionary<int, double[]> HannCache = new();
    private static readonly ConcurrentDictionary<int, double[]> OnesCache = new();

    private static Radix2Plan GetPlan(int n) => Plans.GetOrAdd(n, static k => new Radix2Plan(k));

    /// <summary>Periodic Hann window matching <c>torch.hann_window(n, periodic=True)</c>.</summary>
    public static double[] PeriodicHann(int n) => HannCache.GetOrAdd(n, static len =>
    {
        var w = new double[len];
        double step = 2.0 * Math.PI / len;
        for (int i = 0; i < len; i++) w[i] = 0.5 - 0.5 * Math.Cos(step * i);
        return w;
    });

    /// <summary>Rectangular all-ones window matching <c>torch.stft(..., window=None)</c>.</summary>
    public static double[] OnesWindow(int n) => OnesCache.GetOrAdd(n, static len =>
    {
        var w = new double[len];
        Array.Fill(w, 1.0);
        return w;
    });

    /// <summary>NumPy/PyTorch <c>reflect</c> padding index (mirrors without repeating the edge sample).</summary>
    public static int ReflectIndex(int i, int n)
    {
        if (n <= 1) return 0;
        int period = 2 * (n - 1);
        int r = ((i % period) + period) % period;
        return r < n ? r : period - r;
    }

    /// <summary>In-place radix-2 FFT using precomputed twiddles. Forward uses exp(-i 2pi kn/N); inverse divides by N.</summary>
    public static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        var plan = GetPlan(n);
        var rev = plan.BitRev;
        for (int i = 0; i < n; i++)
        {
            int j = rev[i];
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        var cosTbl = inverse ? plan.CosInv : plan.CosFwd;
        var sinTbl = inverse ? plan.SinInv : plan.SinFwd;
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1;
            int step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int k = 0, tw = 0; k < half; k++, tw += step)
                {
                    double wr = cosTbl[tw];
                    double wi = sinTbl[tw];
                    int a = i + k;
                    int b = a + half;
                    double vr = re[b] * wr - im[b] * wi;
                    double vi = re[b] * wi + im[b] * wr;
                    double ur = re[a];
                    double ui = im[a];
                    re[a] = ur + vr;
                    im[a] = ui + vi;
                    re[b] = ur - vr;
                    im[b] = ui - vi;
                }
            }
        }

        if (inverse)
        {
            double invN = 1.0 / n;
            for (int i = 0; i < n; i++)
            {
                re[i] *= invN;
                im[i] *= invN;
            }
        }
    }

    public readonly record struct StftResult(double[] Re, double[] Im, int Frames, int Bins);

    /// <summary>
    /// Flat frame-major complex STFT (<c>T * bins</c>) matching <c>torch.stft(..., center=True, pad_mode="reflect")</c>.
    /// </summary>
    public static StftResult Stft(ReadOnlySpan<double> x, int n, int hop, double[] window, bool center = true)
    {
        int len = x.Length;
        int bins = (n >> 1) + 1;
        int pad = center ? n >> 1 : 0;
        int frames = center ? 1 + len / hop : (len < n ? 0 : 1 + (len - n) / hop);
        var re = new double[frames * bins];
        var im = new double[frames * bins];
        var bufRe = new double[n];
        var bufIm = new double[n];

        for (int m = 0; m < frames; m++)
        {
            int pos = m * hop - pad;
            if (pos < 0 || pos + n > len)
            {
                for (int i = 0; i < n; i++)
                {
                    int idx = pos + i;
                    double sample = center
                        ? x[ReflectIndex(idx, len)]
                        : (idx >= 0 && idx < len ? x[idx] : 0.0);
                    bufRe[i] = sample * window[i];
                    bufIm[i] = 0.0;
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    bufRe[i] = x[pos + i] * window[i];
                    bufIm[i] = 0.0;
                }
            }

            Transform(bufRe, bufIm, inverse: false);
            int dst = m * bins;
            Array.Copy(bufRe, 0, re, dst, bins);
            Array.Copy(bufIm, 0, im, dst, bins);
        }

        return new StftResult(re, im, frames, bins);
    }

    /// <summary>Precomputes the squared-window overlap-add denominator for <paramref name="frames"/> frames.</summary>
    public static double[] WindowEnvelope(int frames, int n, int hop, double[] window)
    {
        if (frames <= 0) return [];
        var env = new double[(frames - 1) * hop + n];
        for (int m = 0; m < frames; m++)
        {
            int pos = m * hop;
            for (int i = 0; i < n; i++) env[pos + i] += window[i] * window[i];
        }
        return env;
    }

    /// <summary>
    /// Weighted overlap-add inverse STFT matching <c>torch.istft(..., center=True)</c>.
    /// Input <paramref name="re"/>/<paramref name="im"/> are flat frame-major arrays of length <c>frames * ((n / 2) + 1)</c>.
    /// </summary>
    public static float[] Istft(
        double[] re,
        double[] im,
        int frames,
        int n,
        int hop,
        double[] window,
        double[]? precomputedEnvelope = null,
        bool center = true,
        int? length = null)
    {
        int bins = (n >> 1) + 1;
        int half = n >> 1;
        int pad = center ? half : 0;
        if (frames <= 0) return new float[length ?? 0];

        int rawLen = (frames - 1) * hop + n;
        var acc = new double[rawLen];
        var bufRe = new double[n];
        var bufIm = new double[n];

        for (int m = 0; m < frames; m++)
        {
            int src = m * bins;
            bufRe[0] = re[src];
            bufIm[0] = im[src];
            for (int k = 1; k < half; k++)
            {
                double r = re[src + k];
                double j = im[src + k];
                bufRe[k] = r;
                bufIm[k] = j;
                bufRe[n - k] = r;
                bufIm[n - k] = -j;
            }
            bufRe[half] = re[src + half];
            bufIm[half] = im[src + half];

            Transform(bufRe, bufIm, inverse: true);
            int pos = m * hop;
            for (int i = 0; i < n; i++) acc[pos + i] += bufRe[i] * window[i];
        }

        var env = precomputedEnvelope ?? WindowEnvelope(frames, n, hop, window);
        int outLen = length ?? Math.Max(0, rawLen - 2 * pad);
        var result = new float[outLen];
        int copyCount = Math.Min(outLen, Math.Max(0, rawLen - pad));
        for (int i = 0; i < copyCount; i++)
        {
            double d = env[pad + i];
            result[i] = d > 1e-8 ? (float)(acc[pad + i] / d) : 0f;
        }
        return result;
    }

    // ---------------- Zero-Phase Polyphase Kaiser-Sinc Resampler ----------------

    private sealed class ResamplerKernel
    {
        public const int HalfWidth = 24;
        public const int Taps = HalfWidth * 2;
        public const int Phases = 1024;
        public readonly float[] Table; // (Phases + 1) * Taps

        public ResamplerKernel(double cutoff)
        {
            const double beta = 7.5;
            double invI0 = 1.0 / BesselI0(beta);
            Table = new float[(Phases + 1) * Taps];
            for (int p = 0; p <= Phases; p++)
            {
                double frac = (double)p / Phases;
                int row = p * Taps;
                double sum = 0;
                for (int k = 0; k < Taps; k++)
                {
                    double x = (k - HalfWidth + 1) - frac;
                    double norm = x / HalfWidth;
                    double w = Math.Abs(norm) <= 1.0
                        ? BesselI0(beta * Math.Sqrt(Math.Max(0.0, 1.0 - norm * norm))) * invI0
                        : 0.0;
                    double sinc = Math.Abs(x) < 1e-12
                        ? cutoff
                        : Math.Sin(Math.PI * cutoff * x) / (Math.PI * x);
                    double val = sinc * w;
                    Table[row + k] = (float)val;
                    sum += val;
                }
                if (Math.Abs(sum) > 1e-12)
                {
                    float inv = (float)(1.0 / sum);
                    for (int k = 0; k < Taps; k++) Table[row + k] *= inv;
                }
            }
        }

        private static double BesselI0(double x)
        {
            double sum = 1.0, term = 1.0;
            double halfX = x * 0.5;
            for (int k = 1; k <= 25; k++)
            {
                double r = halfX / k;
                term *= r * r;
                sum += term;
                if (term < sum * 1e-15) break;
            }
            return sum;
        }
    }

    private static readonly ConcurrentDictionary<int, ResamplerKernel> KernelCache = new();

    /// <summary>
    /// Zero-phase Kaiser-windowed sinc resampler (0.0000 samples group delay) so downsampling 48 kHz -> 44.1 kHz
    /// and upsampling 44.1 kHz -> 48 kHz stays sample-for-sample phase coherent with the original 48 kHz track.
    /// </summary>
    public static float[] ZeroPhaseResample(ReadOnlySpan<float> input, int fromRate, int toRate, int? exactLength = null)
    {
        if (input.Length == 0) return new float[exactLength ?? 0];
        if (fromRate == toRate)
        {
            int len = exactLength ?? input.Length;
            var copy = new float[len];
            input[..Math.Min(len, input.Length)].CopyTo(copy);
            return copy;
        }

        int outLen = exactLength ?? Math.Max(1, (int)Math.Round(input.Length * (double)toRate / fromRate));
        double cutoff = Math.Min(1.0, (double)toRate / fromRate) * 0.95;
        int key = (int)Math.Round(cutoff * 10000);
        var kernel = KernelCache.GetOrAdd(key, _ => new ResamplerKernel(cutoff));

        var output = new float[outLen];
        var tbl = kernel.Table;
        const int half = ResamplerKernel.HalfWidth;
        const int taps = ResamplerKernel.Taps;
        const int phases = ResamplerKernel.Phases;
        double ratio = (double)fromRate / toRate;
        int inLen = input.Length;

        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i * ratio;
            int baseIdx = (int)Math.Floor(srcPos);
            double frac = srcPos - baseIdx;
            double pf = frac * phases;
            int p0 = (int)pf;
            float alpha = (float)(pf - p0);
            int row0 = p0 * taps;
            int row1 = row0 + taps;
            int start = baseIdx - half + 1;

            float sum = 0f;
            if (start >= 0 && start + taps <= inLen)
            {
                for (int k = 0; k < taps; k++)
                {
                    float w = tbl[row0 + k] + alpha * (tbl[row1 + k] - tbl[row0 + k]);
                    sum += input[start + k] * w;
                }
            }
            else
            {
                for (int k = 0; k < taps; k++)
                {
                    int idx = ReflectIndex(start + k, inLen);
                    float w = tbl[row0 + k] + alpha * (tbl[row1 + k] - tbl[row0 + k]);
                    sum += input[idx] * w;
                }
            }
            output[i] = sum;
        }

        return output;
    }
}
