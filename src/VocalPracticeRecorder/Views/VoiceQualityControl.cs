using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VocalPracticeRecorder.Core;

namespace VocalPracticeRecorder.Views;

/// <summary>Left-pane display mode of the objective acoustic mirror.</summary>
public enum VoiceMirrorViewMode
{
    Spectrogram, // 6-second scrolling narrowband spectrogram (0..5.2 kHz)
    Envelope,    // Live vs selected reference anchor Mel spectral envelope (Δ dB diff)
}

/// <summary>
/// Objective acoustic data &amp; personal reference frame panel ("音质镜"):
/// - Zero heuristic voice-type classification; gives raw zero-loss visual data + user-calibrated reference space.
/// - Left pane: 6 s scrolling narrowband spectrogram (0..5.2 kHz, peak-preserving) OR live-vs-reference Mel envelope diff.
/// - Right pane: 2D PCA Personal Reference Map calibrated from user's own vocal anchors (+ 采样) + objective telemetry (HNR / Centroid / Ring dB).
/// </summary>
public sealed class VoiceQualityControl : FrameworkElement
{
    private const double WindowSeconds = 6.0;
    private const int SpecCols = 240;
    private const int SpecRows = VoiceQualityReading.SpectrogramBins; // 220
    private const double MaxFreqHz = 5000.0;
    private const double RingLoHz = 2500.0;
    private const double RingHiHz = 4000.0;
    private const double TopPad = 6;
    private const double BottomPad = 8; // keep clear of 6px native bottom resize edge
    private const int MaxTrailPoints = 28;

    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiSemiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly SolidColorBrush BgBrush = Freeze(Color.FromRgb(0x16, 0x19, 0x20));
    private static readonly SolidColorBrush PlotBgBrush = Freeze(Color.FromRgb(0x12, 0x15, 0x1B));
    private static readonly SolidColorBrush PillBgBrush = Freeze(Color.FromRgb(0x20, 0x24, 0x2E));
    private static readonly SolidColorBrush PillHoverBrush = Freeze(Color.FromRgb(0x2B, 0x31, 0x3E));
    private static readonly SolidColorBrush LabelBackingBrush = Freeze(Color.FromArgb(0xB8, 0x12, 0x15, 0x1B));
    private static readonly SolidColorBrush TextBrush = Freeze(Color.FromRgb(0xE2, 0xE7, 0xF0));
    private static readonly SolidColorBrush SubtleBrush = Freeze(Color.FromRgb(0x8C, 0x94, 0xA4));
    private static readonly SolidColorBrush MutedBrush = Freeze(Color.FromRgb(0x5B, 0x63, 0x72));
    private static readonly SolidColorBrush WhiteCoreBrush = Freeze(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush RingZoneFill = Freeze(Color.FromArgb(0x14, 0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush RingHintBrush = Freeze(Color.FromArgb(0xB8, 0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush BleedBadgeBg = Freeze(Color.FromArgb(0x2C, 0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush BleedBadgeText = Freeze(Color.FromRgb(0xF5, 0xC4, 0x5E));
    private static readonly SolidColorBrush SamplingAmberBrush = Freeze(Color.FromRgb(0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush DiffPosBrush = Freeze(Color.FromArgb(0x36, 0x3E, 0xCF, 0x8E));
    private static readonly SolidColorBrush DiffNegBrush = Freeze(Color.FromArgb(0x36, 0xF0, 0x6E, 0x6E));
    private static readonly SolidColorBrush CleanBadgeBg = Freeze(Color.FromArgb(0x28, 0x3E, 0xCF, 0x8E));
    private static readonly SolidColorBrush CleanBadgeText = Freeze(Color.FromRgb(0x6C, 0xE2, 0xAC));
    private static readonly SolidColorBrush OfflineUnselectedDimBrush = Freeze(Color.FromArgb(0x88, 0x0C, 0x0E, 0x13));

    private static readonly Pen DividerPen = Freeze(new Pen(Freeze(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen PlotBorderPen = Freeze(new Pen(Freeze(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen PillBorderPen = Freeze(new Pen(Freeze(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen GridPen = Freeze(new Pen(Freeze(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen CrosshairPen = Freeze(new Pen(Freeze(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen RingGuidePen = Freeze(new Pen(Freeze(Color.FromArgb(0x52, 0xF5, 0xB7, 0x3B)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen TetherPen = Freeze(new Pen(Freeze(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF)), 1) { DashStyle = DashStyles.Dot });
    private static readonly Pen SelectionRingPen = Freeze(new Pen(WhiteCoreBrush, 1.8));
    private static readonly Pen ZeroDbPen = Freeze(new Pen(Freeze(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen OfflinePlayheadPen = Freeze(new Pen(Freeze(Color.FromArgb(0xDC, 0xFF, 0xFF, 0xFF)), 1.4));
    private static readonly Pen OfflineSelEdgePen = Freeze(new Pen(Freeze(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)), 1.0));

    // 256-entry perceptually uniform dark-slate -> indigo -> rose -> amber -> warm-white spectrogram LUT (BGRA).
    private static readonly uint[] SpecLut = BuildSpectrogramLut();

    // Dynamic theme-synced brushes.
    private SolidColorBrush _vocalBrush = Freeze(ThemeManager.CurrentVocal);
    private Pen _vocalEnvPen = Freeze(new Pen(Freeze(ThemeManager.CurrentVocal), 2.0) { LineJoin = PenLineJoin.Round });
    private SolidColorBrush _accentBrush = Freeze(ThemeManager.CurrentAccent);
    private SolidColorBrush _accentSoftBg = Freeze(Color.FromArgb(0x2E, ThemeManager.CurrentAccent.R, ThemeManager.CurrentAccent.G, ThemeManager.CurrentAccent.B));
    private Pen _accentSoftBorder = Freeze(new Pen(Freeze(Color.FromArgb(0x7A, ThemeManager.CurrentAccent.R, ThemeManager.CurrentAccent.G, ThemeManager.CurrentAccent.B)), 1));
    private SolidColorBrush _accentSoftText = Freeze(Lighten(ThemeManager.CurrentAccent, 0.42));

    // Spectrogram bitmap buffers (reused with zero per-frame heap allocation).
    private readonly byte[] _specColumns = new byte[SpecCols * SpecRows];
    private readonly uint[] _specPixels = new uint[SpecCols * SpecRows];
    private readonly WriteableBitmap _specBitmap = new(SpecCols, SpecRows, 96, 96, PixelFormats.Bgra32, null);

    // Personal reference anchor state.
    private readonly List<VoiceReferenceAnchor> _anchors = [];
    private PersonalReferenceProjection _projection = PersonalReferenceProjection.Empty;
    private readonly VoiceAnchorSampler _sampler = new();
    private string? _selectedAnchorId;
    private bool _persistAnchors = true;
    private bool _anchorsLoaded;

    // Live state & smooth trajectory trail on the 2D reference map.
    private VoiceQualityReading _live = VoiceQualityReading.Silent;
    private ProjectedLiveVoice _projectedLive;
    private readonly List<(double X, double Y)> _trail = new(MaxTrailPoints + 2);
    private bool _backingPlaying;
    private bool _frozen;
    private VoiceMirrorViewMode _viewMode = VoiceMirrorViewMode.Spectrogram;

    // Phase B offline inspection state (reuses the exact same spectrogram, envelope diff, and 2D reference map).
    private bool _offlineMode;
    private double _offlineWinStart, _offlineWinEnd = 6.0;
    private double? _offlinePlayheadFrac = 0.5;
    private (double Start, double End)? _offlineSelectionFracs;
    private string? _offlineStatusBadge;
    private bool _offlineStatusWarning;
    private string? _offlineBusyText;
    private string? _offlineNoticeText;
    private DateTime _offlineNoticeUntil;
    private bool _isSelectionSummary;

    /// <summary>Raised in offline mode when the user clicks inside the spectrogram to jump to a timestamp.</summary>
    public event Action<double>? SeekRequested;

    // Interactive hit-test regions updated during OnRender.
    private Rect _specTabRect;
    private Rect _envTabRect;
    private Rect _leftPlotRect;
    private Rect _sampleBtnRect;
    private Rect _mapPlotRect;
    private readonly List<(string AnchorId, Point Center)> _anchorHits = [];
    private string? _hoveredControl;

    public VoiceMirrorViewMode ViewMode
    {
        get => _viewMode;
        set { _viewMode = value; InvalidateVisual(); }
    }

    public bool IsFrozen => _frozen;
    public IReadOnlyList<VoiceReferenceAnchor> Anchors => _anchors;

    /// <summary>Optional host callback used when prompting for an anchor name (handles Topmost cleanly).</summary>
    public Func<string, string, string?>? PromptRename { get; set; }

    public VoiceQualityControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Configures whether anchor edits persist to %APPDATA% (false in headless snapshot runs).</summary>
    public void ConfigurePersistence(bool persist)
    {
        _persistAnchors = persist;
        if (persist && !_anchorsLoaded)
        {
            _anchorsLoaded = true;
            _anchors.Clear();
            _anchors.AddRange(VoiceReferenceStore.Load());
            RebuildProjection();
        }
    }

    /// <summary>Injects deterministic anchors (and optional live trail) for headless snapshot verification.</summary>
    public void LoadSnapshotAnchors(IReadOnlyList<VoiceReferenceAnchor> anchors, string? selectedId = null, IReadOnlyList<(double X, double Y)>? trail = null)
    {
        _persistAnchors = false;
        _anchorsLoaded = true;
        _anchors.Clear();
        _anchors.AddRange(anchors);
        _selectedAnchorId = selectedId ?? _anchors.FirstOrDefault()?.Id;
        RebuildProjection();
        _trail.Clear();
        if (trail != null) _trail.AddRange(trail);
        if (_live.IsVoiced && _live.MelProfile.Length == VoiceQualityReading.MelBandCount)
            _projectedLive = _projection.Project(_live.MelProfile, _live.HnrDb);
        InvalidateVisual();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshThemeBrushes();
        ThemeManager.ThemeChanged += OnThemeChanged;
        VoiceReferenceStore.AnchorsChanged += OnExternalAnchorsChanged;
        if (_persistAnchors && !_anchorsLoaded)
        {
            _anchorsLoaded = true;
            _anchors.Clear();
            _anchors.AddRange(VoiceReferenceStore.Load());
            RebuildProjection();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        VoiceReferenceStore.AnchorsChanged -= OnExternalAnchorsChanged;
    }

    private void OnExternalAnchorsChanged()
    {
        if (!_persistAnchors) return;
        Dispatcher.BeginInvoke(() =>
        {
            _anchors.Clear();
            _anchors.AddRange(VoiceReferenceStore.Load());
            RebuildProjection();
            if (_live.IsVoiced && _live.MelProfile.Length == VoiceQualityReading.MelBandCount && _projection.Count > 0)
                _projectedLive = _projection.Project(_live.MelProfile, _live.HnrDb);
            InvalidateVisual();
        });
    }

    /// <summary>Displays a non-blocking offline loading status (e.g. while SpeakerBleedCanceller runs).</summary>
    public void SetOfflineBusy(string? text)
    {
        _offlineMode = true;
        _offlineBusyText = text;
        if (text != null)
        {
            _live = VoiceQualityReading.Silent;
            _projectedLive = default;
            _trail.Clear();
            Array.Clear(_specColumns);
            UpdateSpectrogramBitmap();
        }
        InvalidateVisual();
    }

    /// <summary>Updates the mirror with an offline bleed-cancelled inspection frame from EditorView (Phase B).</summary>
    public void UpdateOffline(OfflineInspectionFrame frame, bool bleedCancelled, double bleedAttenDb)
    {
        _offlineMode = true;
        _offlineBusyText = null;
        _frozen = false;
        _live = frame.Reading;
        _offlineWinStart = frame.WindowStartSeconds;
        _offlineWinEnd = frame.WindowEndSeconds;
        _offlinePlayheadFrac = frame.PlayheadFraction;
        _offlineSelectionFracs = frame.SelectionFractions;
        _isSelectionSummary = frame.IsSelection;

        if (frame.BleedConfidence < 0.45 && _live.IsVoiced)
        {
            _offlineStatusBadge = "串音偏大";
            _offlineStatusWarning = true;
        }
        else if (bleedCancelled)
        {
            _offlineStatusBadge = bleedAttenDb >= 5.0 ? $"已去串音 -{bleedAttenDb:0}dB" : "已去串音";
            _offlineStatusWarning = false;
        }
        else
        {
            _offlineStatusBadge = null;
            _offlineStatusWarning = false;
        }

        if (frame.SpectrogramColumns.Length == _specColumns.Length)
        {
            Array.Copy(frame.SpectrogramColumns, _specColumns, _specColumns.Length);
            UpdateSpectrogramBitmap();
        }

        _trail.Clear();
        if (_projection.Count > 0)
        {
            foreach (var (mel, hnr) in frame.TrailPoints)
            {
                var p = _projection.Project(mel, hnr);
                if (p.IsValid) _trail.Add((p.X, p.Y));
            }
            _projectedLive = _live.IsVoiced && _live.MelProfile.Length == VoiceQualityReading.MelBandCount
                ? _projection.Project(_live.MelProfile, _live.HnrDb)
                : default;
        }
        else
        {
            _projectedLive = default;
        }

        InvalidateVisual();
    }

    private void OnThemeChanged()
    {
        RefreshThemeBrushes();
        InvalidateVisual();
    }

    private void RefreshThemeBrushes()
    {
        var voc = ThemeManager.CurrentVocal;
        var acc = ThemeManager.CurrentAccent;
        _vocalBrush = Freeze(voc);
        _vocalEnvPen = Freeze(new Pen(_vocalBrush, 2.0) { LineJoin = PenLineJoin.Round });
        _accentBrush = Freeze(acc);
        _accentSoftBg = Freeze(Color.FromArgb(0x2E, acc.R, acc.G, acc.B));
        _accentSoftBorder = Freeze(new Pen(Freeze(Color.FromArgb(0x7A, acc.R, acc.G, acc.B)), 1));
        _accentSoftText = Freeze(Lighten(acc, 0.42));
    }

    /// <summary>Pulls live spectrogram, Mel envelope, and reference map projection from <paramref name="tracker"/>.</summary>
    public void UpdateFrom(PitchTracker tracker, bool backingPlaying)
    {
        _backingPlaying = backingPlaying;
        if (!_frozen)
        {
            _live = tracker.GetLiveQuality(out _);
            tracker.CopySpectrogram(_specColumns, SpecCols, WindowSeconds, out _);
            UpdateSpectrogramBitmap();

            if (_sampler.IsActive && _live.IsVoiced)
            {
                string? replaceId = _sampler.ReplaceAnchorId;
                var existing = replaceId != null ? _anchors.FirstOrDefault(a => a.Id == replaceId) : null;
                string defaultName = existing?.Name ?? $"参照 {_anchors.Count + 1}";
                string colorHex = existing?.ColorHex ?? VoiceReferenceStore.Palette[_anchors.Count % VoiceReferenceStore.Palette.Length];

                var done = _sampler.Push(_live, defaultName, colorHex);
                if (done != null)
                {
                    CompleteAnchorCapture(done, isReplacement: existing != null);
                }
            }

            if (_live.IsVoiced && _live.MelProfile.Length == VoiceQualityReading.MelBandCount && _projection.Count > 0)
            {
                _projectedLive = _projection.Project(_live.MelProfile, _live.HnrDb);
                if (_projectedLive.IsValid)
                {
                    _trail.Add((_projectedLive.X, _projectedLive.Y));
                    if (_trail.Count > MaxTrailPoints) _trail.RemoveAt(0);
                }
            }
            else
            {
                _projectedLive = default;
                if (_trail.Count > 0) _trail.RemoveAt(0);
            }
        }
        InvalidateVisual();
    }

    public void SetFrozen(bool frozen)
    {
        _frozen = frozen;
        if (!frozen) _sampler.Cancel();
        InvalidateVisual();
    }

    private void CompleteAnchorCapture(VoiceReferenceAnchor anchor, bool isReplacement)
    {
        if (isReplacement)
        {
            int idx = _anchors.FindIndex(a => a.Id == anchor.Id);
            if (idx >= 0) _anchors[idx] = anchor;
        }
        else
        {
            // Prompt immediately with a crisp default name so the singer can type "胸声" + Enter or just hit Enter.
            if (PromptRename != null)
            {
                string? chosen = PromptRename(anchor.Name, "命名这个发声参照");
                if (!string.IsNullOrWhiteSpace(chosen)) anchor.Name = chosen.Trim();
            }
            _anchors.Add(anchor);
        }
        _selectedAnchorId = anchor.Id;
        RebuildProjection();
        SaveAnchors();
    }

    private void RebuildProjection()
    {
        _projection = PersonalReferenceProjection.Build(_anchors);
        if (_selectedAnchorId == null || _anchors.All(a => a.Id != _selectedAnchorId))
            _selectedAnchorId = _anchors.FirstOrDefault()?.Id;
        _trail.Clear();
    }

    private void SaveAnchors() => VoiceReferenceStore.Save(_anchors, _persistAnchors);

    private void UpdateSpectrogramBitmap()
    {
        // Row 0 in bitmap is top (highest frequency = 5.2 kHz), row SpecRows-1 is bottom (0 Hz).
        for (int c = 0; c < SpecCols; c++)
        {
            int colBase = c * SpecRows;
            for (int r = 0; r < SpecRows; r++)
            {
                byte v = _specColumns[colBase + r];
                int y = SpecRows - 1 - r;
                _specPixels[y * SpecCols + c] = SpecLut[v];
            }
        }
        _specBitmap.WritePixels(new Int32Rect(0, 0, SpecCols, SpecRows), _specPixels, SpecCols * 4, 0);
    }

    // ---------------- Mouse Interactions ----------------

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        string? hover = null;
        if (_specTabRect.Contains(p)) hover = "spec";
        else if (_envTabRect.Contains(p)) hover = "env";
        else if (_sampleBtnRect.Contains(p)) hover = "sample";
        else if (HitAnchor(p) != null) hover = "anchor";
        else if (_leftPlotRect.Contains(p)) hover = "plot";

        Cursor = hover != null ? Cursors.Hand : Cursors.Arrow;
        if (hover != _hoveredControl)
        {
            _hoveredControl = hover;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hoveredControl != null)
        {
            _hoveredControl = null;
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_specTabRect.Contains(p))
        {
            _viewMode = VoiceMirrorViewMode.Spectrogram;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_envTabRect.Contains(p))
        {
            _viewMode = VoiceMirrorViewMode.Envelope;
            InvalidateVisual();
            e.Handled = true;
            return;
        }
        if (_sampleBtnRect.Contains(p))
        {
            if (_offlineMode)
            {
                CaptureOfflineAnchor(replaceAnchorId: null);
            }
            else if (_sampler.IsActive)
            {
                _sampler.Cancel();
            }
            else
            {
                _frozen = false;
                _sampler.Start();
            }
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        string? hitId = HitAnchor(p);
        if (hitId != null)
        {
            _selectedAnchorId = hitId;
            if (e.ClickCount == 2) RenameAnchor(hitId);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_leftPlotRect.Contains(p))
        {
            if (_offlineMode)
            {
                if (_viewMode == VoiceMirrorViewMode.Spectrogram && _offlineWinEnd > _offlineWinStart)
                {
                    double frac = Math.Clamp((p.X - _leftPlotRect.Left) / Math.Max(1.0, _leftPlotRect.Width), 0.0, 1.0);
                    SeekRequested?.Invoke(_offlineWinStart + frac * (_offlineWinEnd - _offlineWinStart));
                }
            }
            else
            {
                _frozen = !_frozen;
                InvalidateVisual();
            }
            e.Handled = true;
        }
    }

    private void CaptureOfflineAnchor(string? replaceAnchorId)
    {
        if (!_live.IsVoiced || _live.MelProfile.Length != VoiceQualityReading.MelBandCount)
        {
            _offlineNoticeText = "请先停在有声处";
            _offlineNoticeUntil = DateTime.UtcNow.AddSeconds(2.0);
            return;
        }
        var existing = replaceAnchorId != null ? _anchors.FirstOrDefault(a => a.Id == replaceAnchorId) : null;
        string defaultName = existing?.Name ?? $"参照 {_anchors.Count + 1}";
        string colorHex = existing?.ColorHex ?? VoiceReferenceStore.Palette[_anchors.Count % VoiceReferenceStore.Palette.Length];
        var anchor = new VoiceReferenceAnchor
        {
            Id = replaceAnchorId ?? Guid.NewGuid().ToString("N")[..8],
            Name = defaultName,
            ColorHex = colorHex,
            MeanPitchHz = _live.FrequencyHz,
            HnrDb = _live.HnrDb,
            CentroidHz = _live.CentroidHz,
            RingRatioDb = _live.RingRatioDb,
            MelProfile = (float[])_live.MelProfile.Clone(),
        };
        CompleteAnchorCapture(anchor, isReplacement: existing != null);
        if (_projection.Count > 0)
            _projectedLive = _projection.Project(_live.MelProfile, _live.HnrDb);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (!_mapPlotRect.Contains(p) && !_sampleBtnRect.Contains(p)) return;

        string? hitId = HitAnchor(p);
        var menu = new ContextMenu();

        if (hitId != null)
        {
            var anchor = _anchors.FirstOrDefault(a => a.Id == hitId);
            if (anchor != null)
            {
                _selectedAnchorId = hitId;
                var miRename = new MenuItem { Header = $"重命名「{anchor.Name}」…" };
                miRename.Click += (_, _) => RenameAnchor(hitId);
                var miResample = new MenuItem { Header = _offlineMode ? $"用当前片段覆盖「{anchor.Name}」" : $"重新采样覆盖「{anchor.Name}」" };
                miResample.Click += (_, _) =>
                {
                    if (_offlineMode) CaptureOfflineAnchor(hitId);
                    else { _frozen = false; _sampler.Start(hitId); }
                    InvalidateVisual();
                };
                var miDelete = new MenuItem { Header = $"删除「{anchor.Name}」" };
                miDelete.Click += (_, _) => DeleteAnchor(hitId);
                menu.Items.Add(miRename);
                menu.Items.Add(miResample);
                menu.Items.Add(miDelete);
                menu.Items.Add(new Separator());
            }
        }

        var miAdd = new MenuItem { Header = _offlineMode ? "+ 采样当前片段为参照" : "+ 采样新参照" };
        miAdd.Click += (_, _) =>
        {
            if (_offlineMode) CaptureOfflineAnchor(null);
            else { _frozen = false; _sampler.Start(); }
            InvalidateVisual();
        };
        menu.Items.Add(miAdd);

        if (_anchors.Count > 0)
        {
            var miClear = new MenuItem { Header = "清空全部参照" };
            miClear.Click += (_, _) =>
            {
                _anchors.Clear();
                _selectedAnchorId = null;
                _sampler.Cancel();
                RebuildProjection();
                SaveAnchors();
                InvalidateVisual();
            };
            menu.Items.Add(miClear);
        }

        menu.PlacementTarget = this;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private string? HitAnchor(Point p)
    {
        string? best = null;
        double bestD = 15.0;
        foreach (var (id, c) in _anchorHits)
        {
            double d = (p - c).Length;
            if (d < bestD) { bestD = d; best = id; }
        }
        return best;
    }

    private void RenameAnchor(string id)
    {
        var anchor = _anchors.FirstOrDefault(a => a.Id == id);
        if (anchor == null || PromptRename == null) return;
        string? next = PromptRename(anchor.Name, "重命名发声参照");
        if (string.IsNullOrWhiteSpace(next)) return;
        anchor.Name = next.Trim();
        SaveAnchors();
        InvalidateVisual();
    }

    private void DeleteAnchor(string id)
    {
        int idx = _anchors.FindIndex(a => a.Id == id);
        if (idx < 0) return;
        _anchors.RemoveAt(idx);
        RebuildProjection();
        SaveAnchors();
        InvalidateVisual();
    }

    // ---------------- Rendering ----------------

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 200 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        double mapW = Math.Clamp(Math.Round(w * 0.43), 148, 232);
        double specW = Math.Max(120, w - mapW);

        DrawLeftPane(dc, 0, specW, h, dpi);
        dc.DrawLine(DividerPen, new Point(specW, TopPad), new Point(specW, h - BottomPad));
        DrawReferencePane(dc, specW, mapW, h, dpi);
    }

    private void DrawLeftPane(DrawingContext dc, double x0, double w, double h, double dpi)
    {
        double padL = 10, padR = 9;
        double headerY = TopPad;

        // Compact segmented mode toggle: 语图 | 包络
        double tabX = x0 + padL;
        _specTabRect = DrawHeaderPill(dc, tabX, headerY, "语图", active: _viewMode == VoiceMirrorViewMode.Spectrogram, hovered: _hoveredControl == "spec", dpi);
        _envTabRect = DrawHeaderPill(dc, _specTabRect.Right + 4, headerY, "包络", active: _viewMode == VoiceMirrorViewMode.Envelope, hovered: _hoveredControl == "env", dpi);

        // Right-side status badge (busy / frozen / speaker bleed / bleed-cancelled / comparison anchor / H1 Hz).
        if (_offlineMode && !string.IsNullOrEmpty(_offlineBusyText))
        {
            DrawStatusBadge(dc, x0 + w - padR, headerY, _offlineBusyText, _accentSoftBg, _accentSoftText, dpi);
        }
        else if (_frozen)
        {
            DrawStatusBadge(dc, x0 + w - padR, headerY, "已定格", _accentSoftBg, _accentSoftText, dpi);
        }
        else if (!_offlineMode && _backingPlaying)
        {
            DrawStatusBadge(dc, x0 + w - padR, headerY, "伴奏中", BleedBadgeBg, BleedBadgeText, dpi);
        }
        else if (_offlineMode && _offlineStatusWarning && !string.IsNullOrEmpty(_offlineStatusBadge))
        {
            DrawStatusBadge(dc, x0 + w - padR, headerY, _offlineStatusBadge, BleedBadgeBg, BleedBadgeText, dpi);
        }
        else if (_viewMode == VoiceMirrorViewMode.Envelope && SelectedAnchor is { } sel)
        {
            var cmpFt = MakeText($"对比 {sel.Name}", 9.5, UiTypeface, Freeze(ParseColor(sel.ColorHex)), dpi);
            if (_envTabRect.Right + 6 + cmpFt.Width <= x0 + w - padR)
                dc.DrawText(cmpFt, new Point(x0 + w - padR - cmpFt.Width, headerY + 1));
        }
        else if (_offlineMode && !string.IsNullOrEmpty(_offlineStatusBadge))
        {
            string badge = (x0 + w - padR) - _envTabRect.Right >= 120 ? _offlineStatusBadge : "已去串音";
            DrawStatusBadge(dc, x0 + w - padR, headerY, badge, CleanBadgeBg, CleanBadgeText, dpi);
        }
        else if (_live.IsVoiced)
        {
            var f0Ft = MakeText($"H1 {_live.FrequencyHz:0}Hz", 9.5, MonoTypeface, MutedBrush, dpi);
            if (_envTabRect.Right + 6 + f0Ft.Width <= x0 + w - padR)
                dc.DrawText(f0Ft, new Point(x0 + w - padR - f0Ft.Width, headerY + 1));
        }

        double plotX = x0 + padL;
        double plotY = headerY + 20;
        double axisH = 14;
        double plotW = Math.Max(40, w - padL - padR);
        double plotH = Math.Max(36, h - plotY - axisH - BottomPad);
        _leftPlotRect = new Rect(plotX, plotY, plotW, plotH);

        if (_viewMode == VoiceMirrorViewMode.Spectrogram)
            DrawSpectrogramPlot(dc, _leftPlotRect, dpi);
        else
            DrawEnvelopeDiffPlot(dc, _leftPlotRect, dpi);
    }

    private void DrawSpectrogramPlot(DrawingContext dc, Rect plotRect, double dpi)
    {
        dc.DrawRoundedRectangle(PlotBgBrush, PlotBorderPen, plotRect, 4, 4);
        dc.PushClip(new RectangleGeometry(plotRect, 4, 4));

        // 1. Live narrowband spectrogram WriteableBitmap (0 .. 5.2 kHz, 6 s).
        dc.DrawImage(_specBitmap, plotRect);

        double FreqToY(double hz) => plotRect.Bottom - Math.Clamp(hz / VoiceQualityReading.SpectrogramMaxHz, 0.0, 1.0) * plotRect.Height;

        // 2. Subtle horizontal kHz guides + dashed gold 2.5 - 4.0 kHz Ring band boundaries.
        for (int khz = 1; khz <= 4; khz++)
        {
            double gy = FreqToY(khz * 1000.0);
            dc.DrawLine(GridPen, new Point(plotRect.Left, gy), new Point(plotRect.Right, gy));
        }
        double yRingLo = FreqToY(RingLoHz);
        double yRingHi = FreqToY(RingHiHz);
        dc.DrawLine(RingGuidePen, new Point(plotRect.Left, yRingLo), new Point(plotRect.Right, yRingLo));
        dc.DrawLine(RingGuidePen, new Point(plotRect.Left, yRingHi), new Point(plotRect.Right, yRingHi));

        // Tiny subtle "2.5–4k" indicator pinned cleanly on the right edge inside the ring band.
        var ringFt = MakeText("2.5–4k", 8.0, MonoTypeface, RingHintBrush, dpi);
        if (yRingLo - yRingHi >= ringFt.Height + 2)
        {
            double rx = plotRect.Right - ringFt.Width - 4;
            double ry = yRingHi + 2;
            dc.DrawRoundedRectangle(LabelBackingBrush, null, new Rect(rx - 2, ry - 0.5, ringFt.Width + 4, ringFt.Height + 1), 2, 2);
            dc.DrawText(ringFt, new Point(rx, ry));
        }

        // 3. Left-edge compact kHz ticks with dark backing pill for crisp readability over bright stripes.
        double lastLabelY = double.PositiveInfinity;
        for (int khz = 1; khz <= 4; khz++)
        {
            double gy = FreqToY(khz * 1000.0);
            var ft = MakeText($"{khz}k", 8.0, MonoTypeface, SubtleBrush, dpi);
            double ly = gy - ft.Height * 0.5;
            if (ly < plotRect.Top + 1 || ly + ft.Height > plotRect.Bottom - 1) continue;
            if (lastLabelY - ly < 14) continue;
            dc.DrawRoundedRectangle(LabelBackingBrush, null, new Rect(plotRect.Left + 2, ly - 0.5, ft.Width + 4, ft.Height + 1), 2, 2);
            dc.DrawText(ft, new Point(plotRect.Left + 4, ly));
            lastLabelY = ly;
        }

        // 3b. Offline playhead cursor & optional dragged selection bracket inside the spectrogram.
        if (_offlineMode)
        {
            if (!string.IsNullOrEmpty(_offlineBusyText))
            {
                var busyFt = MakeText("正在剥离外放伴奏串音…", 10.0, UiTypeface, SubtleBrush, dpi);
                dc.DrawText(busyFt, new Point(plotRect.Left + (plotRect.Width - busyFt.Width) * 0.5, plotRect.Top + (plotRect.Height - busyFt.Height) * 0.5));
            }
            else
            {
                if (_offlineSelectionFracs is { } sf)
                {
                    double sx0 = plotRect.Left + sf.Start * plotRect.Width;
                    double sx1 = plotRect.Left + sf.End * plotRect.Width;
                    if (sx1 > sx0 + 1)
                    {
                        // Dim the unselected margins outside [sx0, sx1] so the inspected note stays at 100% contrast.
                        if (sx0 > plotRect.Left)
                            dc.DrawRectangle(OfflineUnselectedDimBrush, null, new Rect(plotRect.Left, plotRect.Top, sx0 - plotRect.Left, plotRect.Height));
                        if (sx1 < plotRect.Right)
                            dc.DrawRectangle(OfflineUnselectedDimBrush, null, new Rect(sx1, plotRect.Top, plotRect.Right - sx1, plotRect.Height));
                        dc.DrawLine(OfflineSelEdgePen, new Point(sx0, plotRect.Top), new Point(sx0, plotRect.Bottom));
                        dc.DrawLine(OfflineSelEdgePen, new Point(sx1, plotRect.Top), new Point(sx1, plotRect.Bottom));
                    }
                }
                if (_offlinePlayheadFrac is { } pf)
                {
                    double px = plotRect.Left + pf * plotRect.Width;
                    dc.DrawLine(OfflinePlayheadPen, new Point(px, plotRect.Top), new Point(px, plotRect.Bottom));
                }
            }
        }

        dc.Pop();

        // 4. Bottom time axis (real take timestamps in offline mode, -6s..现在 in live mode).
        double axisY = plotRect.Bottom + 2;
        (double frac, string label)[] ticks = _offlineMode
            ? [
                (0.0, Library.FormatDuration(_offlineWinStart)),
                (0.5, Library.FormatDuration(0.5 * (_offlineWinStart + _offlineWinEnd))),
                (1.0, Library.FormatDuration(_offlineWinEnd)),
              ]
            : [(0.0, "-6s"), (1.0 / 3.0, "-4s"), (2.0 / 3.0, "-2s"), (1.0, "现在")];
        double lastRight = double.NegativeInfinity;
        foreach (var (frac, label) in ticks)
        {
            var ft = MakeText(label, 8.5, (_offlineMode || frac < 1.0) ? MonoTypeface : UiTypeface, MutedBrush, dpi);
            double lx = frac == 0.0 ? plotRect.Left
                : frac == 1.0 ? plotRect.Right - ft.Width
                : plotRect.Left + plotRect.Width * frac - ft.Width * 0.5;
            if (lx < lastRight + 8) continue;
            dc.DrawText(ft, new Point(lx, axisY));
            lastRight = lx + ft.Width;
        }
    }

    private void DrawEnvelopeDiffPlot(DrawingContext dc, Rect plotRect, double dpi)
    {
        dc.DrawRoundedRectangle(PlotBgBrush, PlotBorderPen, plotRect, 4, 4);
        dc.PushClip(new RectangleGeometry(plotRect, 4, 4));

        double topHeadroom = 13;
        double dataTop = plotRect.Top + topHeadroom;
        double dataH = Math.Max(20, plotRect.Height - topHeadroom - 4);

        double FreqToX(double hz) => plotRect.Left + Math.Clamp(hz / MaxFreqHz, 0.0, 1.0) * plotRect.Width;
        double DbToY(double relDb) => dataTop + (1.0 - Math.Clamp((relDb + 24.0) / 48.0, 0.0, 1.0)) * dataH;

        // 1. 2.5 - 4.0 kHz shaded zone + 0 dB center line + kHz guides.
        double rx0 = FreqToX(RingLoHz), rx1 = FreqToX(RingHiHz);
        dc.DrawRectangle(RingZoneFill, null, new Rect(rx0, plotRect.Top, rx1 - rx0, plotRect.Height));
        dc.DrawLine(RingGuidePen, new Point(rx0, plotRect.Top), new Point(rx0, plotRect.Bottom));
        dc.DrawLine(RingGuidePen, new Point(rx1, plotRect.Top), new Point(rx1, plotRect.Bottom));

        var rzLabel = MakeText(plotRect.Width >= 180 ? "2.5–4k 芯" : "芯", 8.0, UiTypeface, RingHintBrush, dpi);
        if (rx1 - rx0 >= rzLabel.Width + 4)
            dc.DrawText(rzLabel, new Point(rx0 + (rx1 - rx0 - rzLabel.Width) * 0.5, plotRect.Top + 1.5));

        for (int khz = 1; khz <= 4; khz++)
            dc.DrawLine(GridPen, new Point(FreqToX(khz * 1000.0), plotRect.Top), new Point(FreqToX(khz * 1000.0), plotRect.Bottom));
        dc.DrawLine(ZeroDbPen, new Point(plotRect.Left, DbToY(0)), new Point(plotRect.Right, DbToY(0)));

        var centers = VoiceQualityReading.MelCenterFreqsHz;
        var sel = SelectedAnchor;
        bool hasLive = _live.IsVoiced && _live.MelProfile.Length == centers.Length;
        bool hasRef = sel != null && sel.MelProfile.Length == centers.Length;

        // 2. Shaded Δ dB difference bands when both live voice and a reference anchor are present.
        if (hasLive && hasRef)
        {
            for (int i = 0; i + 1 < centers.Length; i++)
            {
                if (centers[i] > MaxFreqHz) break;
                double x0 = FreqToX(centers[i]), x1 = FreqToX(Math.Min(centers[i + 1], MaxFreqHz));
                double yl0 = DbToY(_live.MelProfile[i]), yl1 = DbToY(_live.MelProfile[i + 1]);
                double yr0 = DbToY(sel!.MelProfile[i]), yr1 = DbToY(sel.MelProfile[i + 1]);
                bool higher = (_live.MelProfile[i] + _live.MelProfile[i + 1]) >= (sel.MelProfile[i] + sel.MelProfile[i + 1]);

                var quad = new StreamGeometry();
                using (var g = quad.Open())
                {
                    g.BeginFigure(new Point(x0, yl0), isFilled: true, isClosed: true);
                    g.LineTo(new Point(x1, yl1), false, false);
                    g.LineTo(new Point(x1, yr1), false, false);
                    g.LineTo(new Point(x0, yr0), false, false);
                }
                quad.Freeze();
                dc.DrawGeometry(higher ? DiffPosBrush : DiffNegBrush, null, quad);
            }
        }

        // 3. Dashed reference anchor envelope contour.
        if (hasRef)
        {
            var refColor = ParseColor(sel!.ColorHex);
            var refPen = Freeze(new Pen(Freeze(Color.FromArgb(0xD8, refColor.R, refColor.G, refColor.B)), 1.6)
            {
                DashStyle = new DashStyle([4, 3], 0),
                LineJoin = PenLineJoin.Round,
            });
            DrawMelCurve(dc, centers, sel.MelProfile, FreqToX, DbToY, refPen);
        }

        // 4. Crisp solid live voice envelope curve.
        if (hasLive)
        {
            DrawMelCurve(dc, centers, _live.MelProfile, FreqToX, DbToY, _vocalEnvPen);
        }
        else if (!hasRef)
        {
            var hint = MakeText("发声查看 0–5k 频谱包络", 10.0, UiTypeface, MutedBrush, dpi);
            dc.DrawText(hint, new Point(plotRect.Left + (plotRect.Width - hint.Width) * 0.5, plotRect.Top + (plotRect.Height - hint.Height) * 0.5));
        }

        dc.Pop();

        // 5. Bottom kHz axis labels.
        double axisY = plotRect.Bottom + 2;
        double lastRight = double.NegativeInfinity;
        for (int khz = 1; khz <= 5; khz++)
        {
            double gx = FreqToX(khz * 1000.0);
            var ft = MakeText($"{khz}k", 8.5, MonoTypeface, MutedBrush, dpi);
            double lx = khz == 5 ? gx - ft.Width : gx - ft.Width * 0.5;
            if (lx < lastRight + 8) continue;
            dc.DrawText(ft, new Point(lx, axisY));
            lastRight = lx + ft.Width;
        }
    }

    private static void DrawMelCurve(
        DrawingContext dc, float[] centers, float[] melDb,
        Func<double, double> freqToX, Func<double, double> dbToY, Pen pen)
    {
        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool started = false;
            for (int i = 0; i < centers.Length; i++)
            {
                if (centers[i] > MaxFreqHz + 400) break;
                var pt = new Point(freqToX(Math.Min(centers[i], MaxFreqHz)), dbToY(melDb[i]));
                if (!started) { g.BeginFigure(pt, isFilled: false, isClosed: false); started = true; }
                else g.LineTo(pt, isStroked: true, isSmoothJoin: true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private void DrawReferencePane(DrawingContext dc, double x0, double w, double h, double dpi)
    {
        double padL = 10, padR = 10;
        double headerY = TopPad;

        // 1. Header: title (or live capture progress / transient offline notice) + "+ 采样" / "取消" pill button.
        if (_sampler.IsActive)
        {
            int pct = (int)Math.Round(_sampler.Progress * 100);
            string msg = pct == 0 ? "请发声…" : $"采样中 {pct}%";
            var stFt = MakeText(msg, 10.0, UiSemiBold, SamplingAmberBrush, dpi);
            dc.DrawText(stFt, new Point(x0 + padL, headerY + 1));
            _sampleBtnRect = DrawHeaderPillRight(dc, x0 + w - padR, headerY, "取消", active: true, hovered: _hoveredControl == "sample", dpi);
        }
        else if (_offlineMode && _offlineNoticeText != null && DateTime.UtcNow < _offlineNoticeUntil)
        {
            var stFt = MakeText(_offlineNoticeText, 9.5, UiTypeface, SamplingAmberBrush, dpi);
            dc.DrawText(stFt, new Point(x0 + padL, headerY + 1));
            _sampleBtnRect = DrawHeaderPillRight(dc, x0 + w - padR, headerY, _isSelectionSummary ? "+ 采选区" : "+ 采样", active: false, hovered: _hoveredControl == "sample", dpi);
        }
        else
        {
            string title = _offlineMode && _isSelectionSummary ? "参照系 · 选区" : "参照系";
            var titleFt = MakeText(title, 10.5, UiSemiBold, SubtleBrush, dpi);
            dc.DrawText(titleFt, new Point(x0 + padL, headerY + 1));
            string btnText = _offlineMode && _isSelectionSummary ? "+ 采选区" : "+ 采样";
            _sampleBtnRect = DrawHeaderPillRight(dc, x0 + w - padR, headerY, btnText, active: false, hovered: _hoveredControl == "sample", dpi);
        }

        // 2. Main 2D Personal Reference Map box.
        double mapX = x0 + padL;
        double mapY = headerY + 20;
        double footerH = 16;
        double mapW = Math.Max(60, w - padL - padR);
        double mapH = Math.Max(36, h - mapY - footerH - BottomPad - 2);
        _mapPlotRect = new Rect(mapX, mapY, mapW, mapH);
        _anchorHits.Clear();

        dc.DrawRoundedRectangle(PlotBgBrush, PlotBorderPen, _mapPlotRect, 4, 4);
        dc.PushClip(new RectangleGeometry(_mapPlotRect, 4, 4));

        // Subtle center crosshairs.
        double cx = _mapPlotRect.Left + _mapPlotRect.Width * 0.5;
        double cy = _mapPlotRect.Top + _mapPlotRect.Height * 0.5;
        dc.DrawLine(CrosshairPen, new Point(_mapPlotRect.Left + 6, cy), new Point(_mapPlotRect.Right - 6, cy));
        dc.DrawLine(CrosshairPen, new Point(cx, _mapPlotRect.Top + 6), new Point(cx, _mapPlotRect.Bottom - 6));

        if (_projection.Count == 0)
        {
            var l1 = MakeText("点「+ 采样」录 2 种发力", 9.5, UiTypeface, SubtleBrush, dpi);
            var l2 = MakeText("建立你的专属音色参照系", 9.0, UiTypeface, MutedBrush, dpi);
            double totalH = l1.Height + 3 + l2.Height;
            double ty = cy - totalH * 0.5;
            dc.DrawText(l1, new Point(cx - l1.Width * 0.5, ty));
            dc.DrawText(l2, new Point(cx - l2.Width * 0.5, ty + l1.Height + 3));
        }
        else
        {
            double padX = Math.Min(22, _mapPlotRect.Width * 0.14);
            double padY = Math.Min(18, _mapPlotRect.Height * 0.18);
            double halfW = Math.Max(14, _mapPlotRect.Width * 0.5 - padX);
            double halfH = Math.Max(12, _mapPlotRect.Height * 0.5 - padY);

            Point ToPx(double nx, double ny) => new(
                Math.Clamp(cx + nx * halfW, _mapPlotRect.Left + 7, _mapPlotRect.Right - 7),
                Math.Clamp(cy + ny * halfH, _mapPlotRect.Top + 7, _mapPlotRect.Bottom - 7));

            // Single-anchor concentric dB distance rings (3 dB & 6 dB).
            if (_projection.Count == 1)
            {
                double r3 = halfW * 0.30, r6 = halfW * 0.60;
                double ry3 = halfH * 0.42, ry6 = halfH * 0.80;
                dc.DrawEllipse(null, GridPen, new Point(cx, cy), r3, ry3);
                dc.DrawEllipse(null, GridPen, new Point(cx, cy), r6, ry6);
            }
            else if (_projection.Count == 2)
            {
                var p0 = ToPx(_projection.Anchors[0].X, _projection.Anchors[0].Y);
                var p1 = ToPx(_projection.Anchors[1].X, _projection.Anchors[1].Y);
                dc.DrawLine(CrosshairPen, p0, p1);
            }

            // Live fading trajectory trail + tether to nearest anchor.
            if (_trail.Count >= 2)
            {
                for (int i = 1; i < _trail.Count; i++)
                {
                    byte a = (byte)Math.Clamp((int)(18 + 140.0 * i / _trail.Count), 16, 165);
                    var segPen = Freeze(new Pen(Freeze(Color.FromArgb(a, ThemeManager.CurrentAccent.R, ThemeManager.CurrentAccent.G, ThemeManager.CurrentAccent.B)), 1.6)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                    });
                    dc.DrawLine(segPen, ToPx(_trail[i - 1].X, _trail[i - 1].Y), ToPx(_trail[i].X, _trail[i].Y));
                }
            }

            if (_projectedLive.IsValid && _projectedLive.NearestIndex >= 0 && _projectedLive.NearestIndex < _projection.Count)
            {
                var livePt = ToPx(_projectedLive.X, _projectedLive.Y);
                var nearAnchor = _projection.Anchors[_projectedLive.NearestIndex];
                var nearPt = ToPx(nearAnchor.X, nearAnchor.Y);
                dc.DrawLine(TetherPen, nearPt, livePt);
            }

            // Draw anchor dots first, then place non-overlapping labels avoiding both anchor dots & live dot.
            var avoidRects = new List<Rect>();
            var anchorPts = new Point[_projection.Count];
            for (int i = 0; i < _projection.Count; i++)
            {
                var pa = _projection.Anchors[i];
                var pt = ToPx(pa.X, pa.Y);
                anchorPts[i] = pt;
                _anchorHits.Add((pa.Anchor.Id, pt));
                avoidRects.Add(new Rect(pt.X - 7, pt.Y - 7, 14, 14));

                var col = ParseColor(pa.Anchor.ColorHex);
                bool selected = pa.Anchor.Id == _selectedAnchorId;
                dc.DrawEllipse(Freeze(Color.FromArgb(0x38, col.R, col.G, col.B)), null, pt, selected ? 8.5 : 7.0, selected ? 8.5 : 7.0);
                dc.DrawEllipse(Freeze(col), selected ? SelectionRingPen : null, pt, 4.8, 4.8);
            }

            if (_projectedLive.IsValid)
            {
                var lpCheck = ToPx(_projectedLive.X, _projectedLive.Y);
                avoidRects.Add(new Rect(lpCheck.X - 7, lpCheck.Y - 7, 14, 14));
            }

            // Reserve top-left readout pill area first if voiced so labels naturally route around it.
            Rect? distPillRect = null;
            FormattedText? distPillFt = null;
            if (_projectedLive.IsValid && _projectedLive.NearestIndex >= 0 && _projectedLive.NearestIndex < _projection.Count)
            {
                var na = _projection.Anchors[_projectedLive.NearestIndex].Anchor;
                distPillFt = MakeText($"≈ {na.Name} {_projectedLive.NearestDistanceDb:0.0}dB", 8.5, MonoTypeface, TextBrush, dpi);
                distPillRect = new Rect(_mapPlotRect.Left + 3, _mapPlotRect.Top + 2.5, distPillFt.Width + 5, distPillFt.Height + 1.5);
                avoidRects.Add(distPillRect.Value);
            }

            for (int i = 0; i < _projection.Count; i++)
            {
                var pa = _projection.Anchors[i];
                var pt = anchorPts[i];
                bool selected = pa.Anchor.Id == _selectedAnchorId;
                var nameFt = MakeText(pa.Anchor.Name, 9.0, selected ? UiSemiBold : UiTypeface, selected ? TextBrush : SubtleBrush, dpi);
                double lw = nameFt.Width + 4, lh = nameFt.Height + 2;

                // Try 4 candidate placements (above, below, right, left) and pick the lowest-overlap position inside mapPlotRect.
                (double x, double y)[] cands =
                [
                    (pt.X - lw * 0.5, pt.Y - 8 - lh),
                    (pt.X - lw * 0.5, pt.Y + 8),
                    (pt.X + 8, pt.Y - lh * 0.5),
                    (pt.X - 8 - lw, pt.Y - lh * 0.5),
                ];

                Rect bestRect = default;
                double bestScore = double.MaxValue;
                foreach (var (cx0, cy0) in cands)
                {
                    double rx = Math.Clamp(cx0, _mapPlotRect.Left + 2, _mapPlotRect.Right - lw - 2);
                    double ry = Math.Clamp(cy0, _mapPlotRect.Top + 2, _mapPlotRect.Bottom - lh - 2);
                    var r = new Rect(rx, ry, lw, lh);
                    double penalty = Math.Abs(rx - cx0) * 2 + Math.Abs(ry - cy0) * 2;
                    foreach (var a in avoidRects)
                    {
                        var inter = Rect.Intersect(r, a);
                        if (!inter.IsEmpty) penalty += inter.Width * inter.Height * 5.0 + 40.0;
                    }
                    if (penalty < bestScore) { bestScore = penalty; bestRect = r; }
                }

                avoidRects.Add(bestRect);
                dc.DrawRoundedRectangle(LabelBackingBrush, null, bestRect, 2, 2);
                dc.DrawText(nameFt, new Point(bestRect.Left + 2, bestRect.Top + 1));
            }

            // Glowing live voice dot & top-left distance pill on top.
            if (_projectedLive.IsValid)
            {
                var lp = ToPx(_projectedLive.X, _projectedLive.Y);
                var acc = ThemeManager.CurrentAccent;
                dc.DrawEllipse(Freeze(Color.FromArgb(0x4C, acc.R, acc.G, acc.B)), null, lp, 7.5, 7.5);
                dc.DrawEllipse(_accentBrush, null, lp, 4.2, 4.2);
                dc.DrawEllipse(WhiteCoreBrush, null, lp, 1.8, 1.8);

                if (distPillRect is { } dr && distPillFt != null)
                {
                    dc.DrawRoundedRectangle(LabelBackingBrush, null, dr, 3, 3);
                    dc.DrawText(distPillFt, new Point(dr.Left + 2, dr.Top + 0.5));
                }
            }
        }

        // Sampling progress bar along the bottom edge of the map box.
        if (_sampler.IsActive)
        {
            double pw = Math.Max(4, _mapPlotRect.Width * _sampler.Progress);
            dc.DrawRectangle(SamplingAmberBrush, null, new Rect(_mapPlotRect.Left, _mapPlotRect.Bottom - 3, pw, 3));
        }

        dc.Pop();

        // 3. Bottom pure objective telemetry strip (ZERO classification labels!).
        double footY = _mapPlotRect.Bottom + 4;
        string telemetry;
        if (_live.IsVoiced)
        {
            double centK = _live.CentroidHz / 1000.0;
            telemetry = mapW >= 186
                ? $"HNR {_live.HnrDb:0}dB · 重心 {centK:0.0}k · 芯 {_live.RingRatioDb:0}dB"
                : $"HNR {_live.HnrDb:0} · {centK:0.0}k · 芯{_live.RingRatioDb:0}";
        }
        else
        {
            telemetry = mapW >= 186
                ? "HNR -- · 重心 -- · 芯 --"
                : "HNR -- · -- · 芯 --";
        }
        var footFt = MakeText(telemetry, 8.8, MonoTypeface, _live.IsVoiced ? SubtleBrush : MutedBrush, dpi);
        dc.DrawText(footFt, new Point(mapX + Math.Max(0, (mapW - footFt.Width) * 0.5), footY));
    }

    private VoiceReferenceAnchor? SelectedAnchor =>
        _anchors.FirstOrDefault(a => a.Id == _selectedAnchorId) ?? _anchors.FirstOrDefault();

    private Rect DrawHeaderPill(DrawingContext dc, double x, double y, string text, bool active, bool hovered, double dpi)
    {
        var ft = MakeText(text, 9.5, active ? UiSemiBold : UiTypeface, active ? _accentSoftText : (hovered ? TextBrush : SubtleBrush), dpi);
        double pw = ft.Width + 12, ph = 16;
        var rect = new Rect(x, y, pw, ph);
        dc.DrawRoundedRectangle(active ? _accentSoftBg : (hovered ? PillHoverBrush : PillBgBrush), active ? _accentSoftBorder : PillBorderPen, rect, 4, 4);
        dc.DrawText(ft, new Point(x + 6, y + (ph - ft.Height) * 0.5 - 0.5));
        return rect;
    }

    private Rect DrawHeaderPillRight(DrawingContext dc, double rightX, double y, string text, bool active, bool hovered, double dpi)
    {
        var ft = MakeText(text, 9.5, active ? UiSemiBold : UiTypeface, active ? _accentSoftText : (hovered ? TextBrush : SubtleBrush), dpi);
        double pw = ft.Width + 12, ph = 16;
        double x = rightX - pw;
        var rect = new Rect(x, y, pw, ph);
        dc.DrawRoundedRectangle(active ? _accentSoftBg : (hovered ? PillHoverBrush : PillBgBrush), active ? _accentSoftBorder : PillBorderPen, rect, 4, 4);
        dc.DrawText(ft, new Point(x + 6, y + (ph - ft.Height) * 0.5 - 0.5));
        return rect;
    }

    private static void DrawStatusBadge(DrawingContext dc, double rightX, double y, string text, Brush bg, Brush fg, double dpi)
    {
        var ft = MakeText(text, 9.0, UiSemiBold, fg, dpi);
        double bw = ft.Width + 10, bh = 16;
        double bx = rightX - bw;
        dc.DrawRoundedRectangle(bg, null, new Rect(bx, y, bw, bh), 4, 4);
        dc.DrawText(ft, new Point(bx + 5, y + (bh - ft.Height) * 0.5 - 0.5));
    }

    private static uint[] BuildSpectrogramLut()
    {
        // Perceptually smooth dark-slate -> indigo -> studio-rose -> amber-gold -> warm-white thermal LUT (BGRA32).
        (double t, byte r, byte g, byte b)[] stops =
        [
            (0.00, 0x12, 0x15, 0x1B),
            (0.20, 0x1B, 0x26, 0x42),
            (0.42, 0x3C, 0x52, 0x94),
            (0.64, 0xC8, 0x4B, 0x7E),
            (0.84, 0xF5, 0xA9, 0x3D),
            (1.00, 0xFF, 0xF5, 0xD6),
        ];
        var lut = new uint[256];
        for (int i = 0; i < 256; i++)
        {
            double t = i / 255.0;
            int seg = 0;
            while (seg + 2 < stops.Length && t > stops[seg + 1].t) seg++;
            var s0 = stops[seg];
            var s1 = stops[seg + 1];
            double f = Math.Clamp((t - s0.t) / Math.Max(1e-6, s1.t - s0.t), 0.0, 1.0);
            byte r = (byte)Math.Round(s0.r + (s1.r - s0.r) * f);
            byte g = (byte)Math.Round(s0.g + (s1.g - s0.g) * f);
            byte b = (byte)Math.Round(s0.b + (s1.b - s0.b) * f);
            lut[i] = (0xFFu << 24) | ((uint)r << 16) | ((uint)g << 8) | b;
        }
        return lut;
    }

    private static Color ParseColor(string? hex) =>
        ThemeManager.TryParseHex(hex, out var c) ? c : ThemeManager.CurrentVocal;

    private static FormattedText MakeText(string text, double size, Typeface face, Brush brush, double dpi) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush, dpi);

    private static Color Lighten(Color c, double t) => Color.FromRgb(
        (byte)Math.Round(c.R + (255 - c.R) * t),
        (byte)Math.Round(c.G + (255 - c.G) * t),
        (byte)Math.Round(c.B + (255 - c.B) * t));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen Freeze(Pen p)
    {
        p.Freeze();
        return p;
    }
}
