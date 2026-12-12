using System.Text.Json;

namespace VocalPracticeRecorder.Core;

public enum VocalSpaceMode
{
    /// <summary>Automatically match the backing track's acoustic space (Tier B AI clone if cached, else Tier A DSP analysis).</summary>
    Auto,
    /// <summary>Intimate warm studio booth.</summary>
    Studio,
    /// <summary>Live House / club stage space.</summary>
    LiveHouse,
    /// <summary>Wide concert hall / arena acoustics.</summary>
    ConcertHall,
}

/// <summary>
/// Physically interpretable vocal mixing &amp; acoustic space fingerprint (never touches pitch).
/// Can be derived from curated presets, blind backing-track DSP analysis (Tier A),
/// or local AI dereverb dry/room disentanglement of the original live singer (Tier B).
/// </summary>
public sealed record AcousticSpaceProfile
{
    public const int CurrentSchemaVersion = 2;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public string Source { get; init; } = "preset"; // "preset" | "backing-dsp" | "ai-clone"
    public string Label { get; init; } = "棚录";

    /// <summary>Pre-delay before early reflections &amp; reverb bloom (ms). Keeps vocal articulation clear.</summary>
    public double PreDelayMs { get; init; } = 14.0;
    /// <summary>Low-frequency (&lt;500 Hz) reverberation decay time T60 (seconds).</summary>
    public double Rt60LowSec { get; init; } = 0.72;
    /// <summary>Mid-frequency (500..2500 Hz) reverberation decay time T60 (seconds).</summary>
    public double Rt60MidSec { get; init; } = 0.75;
    /// <summary>High-frequency (&gt;2500 Hz) reverberation decay time T60 (seconds).</summary>
    public double Rt60HighSec { get; init; } = 0.55;
    /// <summary>Stereo early-reflection blend relative to dry signal (0..0.5).</summary>
    public double EarlyLevel { get; init; } = 0.14;
    /// <summary>Late diffuse reverb blend relative to dry signal (0..0.55).</summary>
    public double WetMix { get; init; } = 0.14;
    /// <summary>Stereo decorrelation width (0 = mono center, 1 = wide stereo hall).</summary>
    public double StereoWidth { get; init; } = 0.65;

    // Gentle distance / mic-to-venue tonal contour (strictly bounded so user's voice timbre stays natural).
    public double LowCutHz { get; init; } = 82.0;
    public double WarmthDb { get; init; } = 0.0;     // @ 250 Hz low-shelf
    public double PresenceDb { get; init; } = 0.4;   // @ 3.2 kHz peaking
    public double AirDb { get; init; } = 1.2;        // @ 7.2 kHz high-shelf (negative = further back in hall)
    public double CompRatio { get; init; } = 2.4;
    /// <summary>Sidechain reverb ducking depth while actively singing (0..0.55).</summary>
    public double DuckDepth { get; init; } = 0.22;

    public string CompactSummary
    {
        get
        {
            string tag = Source switch
            {
                "ai-clone" => "AI克隆",
                "backing-dsp" => "伴奏匹配",
                _ => "",
            };
            string core = $"{Label} · {Rt60MidSec:0.0}s";
            return string.IsNullOrEmpty(tag) ? core : $"{core} · {tag}";
        }
    }

    public static readonly AcousticSpaceProfile StudioPreset = new()
    {
        Source = "preset",
        Label = "棚录",
        PreDelayMs = 14.0,
        Rt60LowSec = 0.68,
        Rt60MidSec = 0.74,
        Rt60HighSec = 0.54,
        EarlyLevel = 0.16,
        WetMix = 0.14,
        StereoWidth = 0.65,
        LowCutHz = 86.0,
        WarmthDb = 0.0,
        PresenceDb = 0.5,
        AirDb = 1.3,
        CompRatio = 2.4,
        DuckDepth = 0.14,
    };

    public static readonly AcousticSpaceProfile LiveHousePreset = new()
    {
        Source = "preset",
        Label = "Live",
        PreDelayMs = 24.0,
        Rt60LowSec = 1.28,
        Rt60MidSec = 1.38,
        Rt60HighSec = 0.96,
        EarlyLevel = 0.24,
        WetMix = 0.28,
        StereoWidth = 0.86,
        LowCutHz = 95.0,
        WarmthDb = -0.5,
        PresenceDb = 0.6,
        AirDb = -0.5,
        CompRatio = 2.8,
        DuckDepth = 0.22,
    };

    public static readonly AcousticSpaceProfile ConcertHallPreset = new()
    {
        Source = "preset",
        Label = "厅堂",
        PreDelayMs = 36.0,
        Rt60LowSec = 2.10,
        Rt60MidSec = 2.15,
        Rt60HighSec = 1.38,
        EarlyLevel = 0.28,
        WetMix = 0.38,
        StereoWidth = 0.96,
        LowCutHz = 105.0,
        WarmthDb = -0.9,
        PresenceDb = 0.3,
        AirDb = -1.5,
        CompRatio = 3.0,
        DuckDepth = 0.28,
    };

    public static AcousticSpaceProfile FromPreset(VocalSpaceMode mode) => mode switch
    {
        VocalSpaceMode.LiveHouse => LiveHousePreset,
        VocalSpaceMode.ConcertHall => ConcertHallPreset,
        _ => StudioPreset,
    };

    /// <summary>Clamps every physical parameter into a guaranteed-stable, musically safe range.</summary>
    public AcousticSpaceProfile Sanitized() => this with
    {
        PreDelayMs = Math.Clamp(PreDelayMs, 6.0, 60.0),
        Rt60LowSec = Math.Clamp(Rt60LowSec, 0.35, 3.0),
        Rt60MidSec = Math.Clamp(Rt60MidSec, 0.35, 3.0),
        Rt60HighSec = Math.Clamp(Rt60HighSec, 0.25, 2.4),
        EarlyLevel = Math.Clamp(EarlyLevel, 0.06, 0.48),
        WetMix = Math.Clamp(WetMix, 0.08, 0.48),
        StereoWidth = Math.Clamp(StereoWidth, 0.25, 1.0),
        LowCutHz = Math.Clamp(LowCutHz, 70.0, 130.0),
        WarmthDb = Math.Clamp(WarmthDb, -2.5, 2.5),
        PresenceDb = Math.Clamp(PresenceDb, -2.0, 2.5),
        AirDb = Math.Clamp(AirDb, -3.0, 2.5),
        CompRatio = Math.Clamp(CompRatio, 1.8, 3.6),
        DuckDepth = Math.Clamp(DuckDepth, 0.12, 0.50),
    };

    public static string ClassifyLabel(double rt60MidSec, double wetMix)
    {
        if (rt60MidSec >= 1.75 || (rt60MidSec >= 1.30 && wetMix >= 0.33)) return "厅堂";
        if (rt60MidSec >= 1.05 || (rt60MidSec >= 0.80 && wetMix >= 0.23)) return "Live";
        return "棚录";
    }
}

/// <summary>
/// Persists the analyzed/cloned <see cref="AcousticSpaceProfile"/> inside <c>session.Folder</c>
/// (<c>backing-space.json</c>) so split takes share the same venue space fingerprint automatically.
/// </summary>
public static class BackingSpaceCache
{
    public const string FileName = "backing-space.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string CachePath(SessionInfo s) => s.PathOf(FileName);

    public static AcousticSpaceProfile? TryLoad(SessionInfo s)
    {
        if (string.IsNullOrEmpty(s.Folder)) return null;
        string path = CachePath(s);
        if (!File.Exists(path)) return null;
        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("SchemaVersion", out var vProp)
                || vProp.ValueKind != JsonValueKind.Number
                || vProp.GetInt32() < AcousticSpaceProfile.CurrentSchemaVersion)
                return null;
            return JsonSerializer.Deserialize<AcousticSpaceProfile>(raw, JsonOptions)?.Sanitized();
        }
        catch { return null; }
    }

    public static void Save(SessionInfo s, AcousticSpaceProfile profile)
    {
        if (string.IsNullOrEmpty(s.Folder)) return;
        string path = CachePath(s);
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        try
        {
            Directory.CreateDirectory(s.Folder);
            File.WriteAllText(tmp, JsonSerializer.Serialize(profile.Sanitized(), JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }
}
