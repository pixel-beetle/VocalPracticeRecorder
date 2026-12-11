using System.Text.Json;

namespace VocalPracticeRecorder.Core;

/// <summary>
/// One user-calibrated personal vocal reference anchor (e.g., "厚胸声", "亮头声", "气声", "理想混声").
/// Stores the averaged loudness-invariant 32-band Mel spectral profile and objective acoustic telemetry.
/// </summary>
public sealed class VoiceReferenceAnchor
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "参照";
    public string ColorHex { get; set; } = "#4AA3F0";
    public double MeanPitchHz { get; set; }
    public double HnrDb { get; set; }
    public double CentroidHz { get; set; }
    public double RingRatioDb { get; set; }
    public float[] MelProfile { get; set; } = [];
}

/// <summary>Projected 2D position of one anchor on the personal reference map (normalized into roughly [-1, 1]).</summary>
public readonly record struct ProjectedAnchor(VoiceReferenceAnchor Anchor, double X, double Y);

/// <summary>Live projection result on the personal reference map.</summary>
public readonly record struct ProjectedLiveVoice(
    bool IsValid,
    double X,
    double Y,
    int NearestIndex,
    double NearestDistanceDb,
    double OffAxisDistanceDb);

/// <summary>
/// Exact 2D PCA / metric projection built purely from the user's own reference anchors
/// in the 33-D loudness-invariant acoustic space (32 Mel bands in dB + scaled HNR in dB).
/// </summary>
public sealed class PersonalReferenceProjection
{
    internal const int MelCount = VoiceQualityReading.MelBandCount;
    internal const int FeatureDim = MelCount + 1; // 32 Mel dB bands + scaled HNR
    private const double HnrWeight = 0.40;        // 10 dB HNR shift ~= 4 dB spectral shift

    private readonly double[] _mean;
    private readonly double[] _axisX;
    private readonly double[] _axisY;
    private readonly double _scaleX;
    private readonly double _scaleY;
    private readonly double[][] _anchorFeats;

    public IReadOnlyList<ProjectedAnchor> Anchors { get; }
    public int Count => Anchors.Count;

    private PersonalReferenceProjection(
        IReadOnlyList<ProjectedAnchor> anchors,
        double[] mean,
        double[] axisX,
        double[] axisY,
        double scaleX,
        double scaleY,
        double[][] anchorFeats)
    {
        Anchors = anchors;
        _mean = mean;
        _axisX = axisX;
        _axisY = axisY;
        _scaleX = scaleX;
        _scaleY = scaleY;
        _anchorFeats = anchorFeats;
    }

    public static PersonalReferenceProjection Empty { get; } =
        new([], new double[FeatureDim], new double[FeatureDim], new double[FeatureDim], 1.0, 1.0, []);

    /// <summary>Loudness-invariant RMS spectral+HNR distance in dB between two vocal profiles.</summary>
    public static double DistanceDb(float[] melA, double hnrA, float[] melB, double hnrB)
    {
        if (melA.Length != MelCount || melB.Length != MelCount) return 0;
        double sumSq = 0;
        for (int i = 0; i < MelCount; i++)
        {
            double d = melA[i] - melB[i];
            sumSq += d * d;
        }
        double dh = (hnrA - hnrB) * HnrWeight;
        sumSq += dh * dh;
        return Math.Sqrt(sumSq / FeatureDim);
    }

    public static double[] ToFeatureVector(float[] melProfile, double hnrDb)
    {
        var v = new double[FeatureDim];
        int n = Math.Min(MelCount, melProfile.Length);
        for (int i = 0; i < n; i++) v[i] = melProfile[i];
        v[MelCount] = Math.Clamp(hnrDb, -6.0, 40.0) * HnrWeight;
        return v;
    }

    /// <summary>Builds an exact 2D reference projection from 0, 1, 2, or N anchors.</summary>
    public static PersonalReferenceProjection Build(IReadOnlyList<VoiceReferenceAnchor> anchors)
    {
        var valid = anchors.Where(a => a.MelProfile.Length == MelCount).ToList();
        int k = valid.Count;
        if (k == 0) return Empty;

        var feats = new double[k][];
        for (int i = 0; i < k; i++)
            feats[i] = ToFeatureVector(valid[i].MelProfile, valid[i].HnrDb);

        var mean = new double[FeatureDim];
        for (int i = 0; i < k; i++)
            for (int d = 0; d < FeatureDim; d++)
                mean[d] += feats[i][d];
        for (int d = 0; d < FeatureDim; d++) mean[d] /= k;

        var axisX = new double[FeatureDim];
        var axisY = new double[FeatureDim];

        if (k == 1)
        {
            return new PersonalReferenceProjection(
                [new ProjectedAnchor(valid[0], 0, 0)],
                mean, axisX, axisY, scaleX: 1.0, scaleY: 1.0, feats);
        }

        if (k == 2)
        {
            double norm = 0;
            for (int d = 0; d < FeatureDim; d++)
            {
                axisX[d] = feats[1][d] - feats[0][d];
                norm += axisX[d] * axisX[d];
            }
            norm = Math.Sqrt(norm);
            if (norm > 1e-9)
                for (int d = 0; d < FeatureDim; d++) axisX[d] /= norm;
            double halfDist = Math.Max(norm * 0.5, 1e-6);
            // Place anchor 0 at (-0.72, 0) and anchor 1 at (+0.72, 0); Y axis shows orthogonal off-axis drift.
            double scale = halfDist / 0.72;
            return new PersonalReferenceProjection(
                [new ProjectedAnchor(valid[0], -0.72, 0), new ProjectedAnchor(valid[1], 0.72, 0)],
                mean, axisX, axisY, scale, scale, feats);
        }

        // k >= 3: exact 2D PCA via Jacobi eigendecomposition of the tiny k x k centered Gram matrix G = X * X^T.
        var centered = new double[k][];
        for (int i = 0; i < k; i++)
        {
            centered[i] = new double[FeatureDim];
            for (int d = 0; d < FeatureDim; d++) centered[i][d] = feats[i][d] - mean[d];
        }

        var gram = new double[k, k];
        for (int i = 0; i < k; i++)
            for (int j = i; j < k; j++)
            {
                double dot = 0;
                for (int d = 0; d < FeatureDim; d++) dot += centered[i][d] * centered[j][d];
                gram[i, j] = gram[j, i] = dot;
            }

        JacobiEigen(gram, k, out var evals, out var evecs);

        // Sort eigenvalues descending and lift the top 2 eigenvectors back into feature space: u = X^T v / ||X^T v||.
        var order = Enumerable.Range(0, k).OrderByDescending(i => evals[i]).ToArray();
        LiftBasis(centered, k, evecs, order[0], axisX);
        LiftBasis(centered, k, evecs, order[1], axisY);

        // Re-orthogonalize axisY against axisX for numerical perfection.
        double dotXY = Dot(axisX, axisY);
        double normY = 0;
        for (int d = 0; d < FeatureDim; d++)
        {
            axisY[d] -= dotXY * axisX[d];
            normY += axisY[d] * axisY[d];
        }
        normY = Math.Sqrt(normY);
        if (normY > 1e-9)
            for (int d = 0; d < FeatureDim; d++) axisY[d] /= normY;

        // Deterministic sign convention: anchor 0 leans left-bottom so adding/reloading doesn't randomly mirror the map.
        double a0x = Dot(centered[0], axisX);
        if (a0x > 0) for (int d = 0; d < FeatureDim; d++) axisX[d] = -axisX[d];
        if (k >= 2 && Dot(centered[1], axisY) < 0)
            for (int d = 0; d < FeatureDim; d++) axisY[d] = -axisY[d];

        var rawCoords = new (double x, double y)[k];
        double maxAbsX = 1e-6, maxAbsY = 1e-6;
        for (int i = 0; i < k; i++)
        {
            double px = Dot(centered[i], axisX);
            double py = Dot(centered[i], axisY);
            rawCoords[i] = (px, py);
            maxAbsX = Math.Max(maxAbsX, Math.Abs(px));
            maxAbsY = Math.Max(maxAbsY, Math.Abs(py));
        }

        // Normalize X and Y axes independently (with a gentle floor on Y so near-collinear anchors don't amplify noise)
        // so one outlier timbre (like heavy breathiness) never crushes the remaining anchors into a tight vertical sliver.
        double scX = maxAbsX / 0.74;
        double scY = Math.Max(maxAbsY, maxAbsX * 0.22) / 0.68;
        var projected = new ProjectedAnchor[k];
        for (int i = 0; i < k; i++)
            projected[i] = new ProjectedAnchor(valid[i], rawCoords[i].x / scX, rawCoords[i].y / scY);

        return new PersonalReferenceProjection(projected, mean, axisX, axisY, scX, scY, feats);
    }

    /// <summary>Projects a live voice reading onto this personal reference map.</summary>
    public ProjectedLiveVoice Project(float[] melProfile, double hnrDb)
    {
        if (Count == 0 || melProfile.Length != MelCount)
            return new ProjectedLiveVoice(false, 0, 0, -1, 0, 0);

        var v = ToFeatureVector(melProfile, hnrDb);

        int nearestIdx = 0;
        double nearestDist = double.MaxValue;
        for (int i = 0; i < Count; i++)
        {
            double d = EuclideanDist(v, _anchorFeats[i]) / Math.Sqrt(FeatureDim);
            if (d < nearestDist) { nearestDist = d; nearestIdx = i; }
        }

        if (Count == 1)
        {
            // Single anchor at center: map distance (0..10 dB) smoothly to radius (0..0.85) along +X.
            double r = Math.Clamp(nearestDist / 10.0 * 0.85, 0.0, 0.92);
            return new ProjectedLiveVoice(true, r, 0, 0, nearestDist, 0);
        }

        var diff = new double[FeatureDim];
        for (int d = 0; d < FeatureDim; d++) diff[d] = v[d] - _mean[d];

        double rawX = Dot(diff, _axisX);
        double x = rawX / _scaleX;

        if (Count == 2)
        {
            // Orthogonal residual distance off the A <-> B line shows if the voice wandered into a third timbre.
            double remSq = 0;
            for (int d = 0; d < FeatureDim; d++)
            {
                double r = diff[d] - rawX * _axisX[d];
                remSq += r * r;
            }
            double offDist = Math.Sqrt(remSq);
            double y = -Math.Clamp(offDist / _scaleY, 0.0, 0.85); // lift gently upward when off-axis
            return new ProjectedLiveVoice(true, Math.Clamp(x, -1.0, 1.0), y, nearestIdx, nearestDist, offDist / Math.Sqrt(FeatureDim));
        }

        double rawY = Dot(diff, _axisY);
        double yNorm = rawY / _scaleY;
        double residualSq = 0;
        for (int d = 0; d < FeatureDim; d++)
        {
            double r = diff[d] - rawX * _axisX[d] - rawY * _axisY[d];
            residualSq += r * r;
        }
        double offAxisDb = Math.Sqrt(residualSq / FeatureDim);

        return new ProjectedLiveVoice(true, Math.Clamp(x, -1.0, 1.0), Math.Clamp(yNorm, -1.0, 1.0), nearestIdx, nearestDist, offAxisDb);
    }

    private static void LiftBasis(double[][] centered, int k, double[,] evecs, int col, double[] dest)
    {
        Array.Clear(dest);
        for (int i = 0; i < k; i++)
        {
            double weight = evecs[i, col];
            for (int d = 0; d < FeatureDim; d++) dest[d] += centered[i][d] * weight;
        }
        double norm = Math.Sqrt(Dot(dest, dest));
        if (norm > 1e-9)
            for (int d = 0; d < FeatureDim; d++) dest[d] /= norm;
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    private static double EuclideanDist(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) { double d = a[i] - b[i]; s += d * d; }
        return Math.Sqrt(s);
    }

    /// <summary>Classic Jacobi symmetric eigendecomposition for small k x k Gram matrices.</summary>
    private static void JacobiEigen(double[,] a, int n, out double[] evals, out double[,] evecs)
    {
        var m = (double[,])a.Clone();
        evecs = new double[n, n];
        for (int i = 0; i < n; i++) evecs[i, i] = 1.0;

        for (int iter = 0; iter < 64; iter++)
        {
            int p = 0, q = 1;
            double maxOff = 0;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    double v = Math.Abs(m[i, j]);
                    if (v > maxOff) { maxOff = v; p = i; q = j; }
                }
            if (maxOff < 1e-12) break;

            double tau = (m[q, q] - m[p, p]) / (2.0 * m[p, q]);
            double t = (tau >= 0.0 ? 1.0 : -1.0) / (Math.Abs(tau) + Math.Sqrt(1.0 + tau * tau));
            double c = 1.0 / Math.Sqrt(1.0 + t * t);
            double s = t * c;

            double app = m[p, p], aqq = m[q, q], apq = m[p, q];
            m[p, p] = app - t * apq;
            m[q, q] = aqq + t * apq;
            m[p, q] = m[q, p] = 0;

            for (int r = 0; r < n; r++)
            {
                if (r == p || r == q) continue;
                double arp = m[r, p], arq = m[r, q];
                m[r, p] = m[p, r] = c * arp - s * arq;
                m[r, q] = m[q, r] = s * arp + c * arq;
            }
            for (int r = 0; r < n; r++)
            {
                double vp = evecs[r, p], vq = evecs[r, q];
                evecs[r, p] = c * vp - s * vq;
                evecs[r, q] = s * vp + c * vq;
            }
        }

        evals = new double[n];
        for (int i = 0; i < n; i++) evals[i] = m[i, i];
    }
}

/// <summary>
/// Accumulates ~0.85 s of steady voiced frames to capture one clean personal reference anchor
/// (automatically ignores silence before the singer begins phonating).
/// </summary>
public sealed class VoiceAnchorSampler
{
    public const int TargetFrames = 36; // ~0.72 s at 50 Hz or ~1.0 s at 30 Hz UI tick

    private readonly double[] _melSum = new double[VoiceQualityReading.MelBandCount];
    private double _pitchSum, _hnrSum, _centroidSum, _ringSum;
    private int _count;

    public bool IsActive { get; private set; }
    public string? ReplaceAnchorId { get; private set; }
    public double Progress => IsActive ? Math.Clamp(_count / (double)TargetFrames, 0.0, 1.0) : 0.0;

    public void Start(string? replaceAnchorId = null)
    {
        Array.Clear(_melSum);
        _pitchSum = _hnrSum = _centroidSum = _ringSum = 0;
        _count = 0;
        ReplaceAnchorId = replaceAnchorId;
        IsActive = true;
    }

    public void Cancel()
    {
        IsActive = false;
        ReplaceAnchorId = null;
        _count = 0;
    }

    /// <summary>Feeds one live reading. Returns the completed anchor once enough voiced frames are collected.</summary>
    public VoiceReferenceAnchor? Push(VoiceQualityReading reading, string defaultName, string colorHex)
    {
        if (!IsActive || !reading.IsVoiced || reading.MelProfile.Length != VoiceQualityReading.MelBandCount)
            return null;

        for (int i = 0; i < _melSum.Length; i++) _melSum[i] += reading.MelProfile[i];
        _pitchSum += reading.FrequencyHz;
        _hnrSum += reading.HnrDb;
        _centroidSum += reading.CentroidHz;
        _ringSum += reading.RingRatioDb;
        _count++;

        if (_count < TargetFrames) return null;

        var avgMel = new float[_melSum.Length];
        double mean = 0;
        for (int i = 0; i < avgMel.Length; i++)
        {
            avgMel[i] = (float)(_melSum[i] / _count);
            mean += avgMel[i];
        }
        mean /= avgMel.Length;
        for (int i = 0; i < avgMel.Length; i++) avgMel[i] = (float)(avgMel[i] - mean);

        var anchor = new VoiceReferenceAnchor
        {
            Id = ReplaceAnchorId ?? Guid.NewGuid().ToString("N")[..8],
            Name = defaultName,
            ColorHex = colorHex,
            MeanPitchHz = _pitchSum / _count,
            HnrDb = _hnrSum / _count,
            CentroidHz = _centroidSum / _count,
            RingRatioDb = _ringSum / _count,
            MelProfile = avgMel,
        };
        Cancel();
        return anchor;
    }
}

/// <summary>Persists personal reference anchors cleanly to %APPDATA%\VocalPracticeRecorder\voice-anchors.json.</summary>
public static class VoiceReferenceStore
{
    public static readonly string[] Palette =
    [
        "#4AA3F0", // sky blue
        "#F5B73B", // warm gold
        "#3ECF8E", // emerald
        "#E05A8A", // rose
        "#A485F5", // lavender
        "#F08A54", // coral
    ];

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>Raised whenever persisted anchors are updated so Capture &amp; Editor mirrors stay in sync.</summary>
    public static event Action? AnchorsChanged;

    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VocalPracticeRecorder",
        "voice-anchors.json");

    public static List<VoiceReferenceAnchor> Load() => LoadFrom(StorePath);

    public static List<VoiceReferenceAnchor> LoadFrom(string path)
    {
        if (TryLoad(path, out var list)) return list;
        string bak = path + ".bak";
        if (TryLoad(bak, out var recovered))
        {
            try { File.Copy(bak, path, overwrite: true); } catch { }
            return recovered;
        }
        return [];
    }

    private static bool TryLoad(string path, out List<VoiceReferenceAnchor> anchors)
    {
        anchors = [];
        if (!File.Exists(path)) return false;
        try
        {
            string raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var list = JsonSerializer.Deserialize<List<VoiceReferenceAnchor>>(raw, JsonOpts);
            if (list == null) return false;
            anchors = list.Where(a => a.MelProfile.Length == VoiceQualityReading.MelBandCount).ToList();
            return true;
        }
        catch { return false; }
    }

    public static void Save(IReadOnlyList<VoiceReferenceAnchor> anchors, bool persist = true)
    {
        if (!persist) return;
        SaveTo(StorePath, anchors);
        AnchorsChanged?.Invoke();
    }

    public static void SaveTo(string path, IReadOnlyList<VoiceReferenceAnchor> anchors)
    {
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(anchors, JsonOpts);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(tmp, json);
            if (File.Exists(path) && new FileInfo(path).Length > 2)
            {
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { }
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
