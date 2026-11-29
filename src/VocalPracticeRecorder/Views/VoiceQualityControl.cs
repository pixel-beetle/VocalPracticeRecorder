using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using VocalPracticeRecorder.Core;

namespace VocalPracticeRecorder.Views;

/// <summary>
/// Real-time vocal quality &amp; harmonic composition mirror ("音质镜") docked beside the scrolling pitch curve.
/// Left pane: pitch-synchronous harmonic comb (0-5 kHz) with 2.5-4 kHz Ring zone, inter-harmonic breath floor,
/// and gentle peak-hold decay. Right pane: 3 physical muscle-lever gauges (闭合 / 厚薄 / 穿透) + 4-band makeup bar.
/// Click anywhere on the mirror while voiced to freeze/unfreeze the current frame for close inspection.
/// </summary>
public sealed class VoiceQualityControl : FrameworkElement
{
    private const double MinDb = -44.0;
    private const double MaxFreqHz = 5000.0;
    private const double RingLoHz = 2500.0;
    private const double RingHiHz = 4000.0;
    private const double TopPad = 6;
    private const double BottomPad = 8; // keep clear of the 6px native bottom resize edge

    private static readonly Typeface UiTypeface = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private static readonly Typeface UiSemiBold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Typeface MonoTypeface = new(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private static readonly SolidColorBrush BgBrush = Freeze(Color.FromRgb(0x16, 0x19, 0x20));
    private static readonly SolidColorBrush PlotBgBrush = Freeze(Color.FromRgb(0x12, 0x15, 0x1B));
    private static readonly SolidColorBrush TextBrush = Freeze(Color.FromRgb(0xDC, 0xE2, 0xEC));
    private static readonly SolidColorBrush SubtleBrush = Freeze(Color.FromRgb(0x88, 0x90, 0x9E));
    private static readonly SolidColorBrush MutedBrush = Freeze(Color.FromRgb(0x55, 0x5D, 0x6A));
    private static readonly SolidColorBrush TrackBgBrush = Freeze(Color.FromRgb(0x26, 0x2B, 0x35));
    private static readonly SolidColorBrush SweetZoneBrush = Freeze(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush WhiteCoreBrush = Freeze(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF));

    private static readonly Color RingGoldColor = Color.FromRgb(0xF5, 0xB7, 0x3B);
    private static readonly Color CleanGreenColor = Color.FromRgb(0x3E, 0xCF, 0x8E);
    private static readonly Color WarmTightColor = Color.FromRgb(0xF0, 0x8A, 0x54);
    private static readonly Color BreathySlateColor = Color.FromRgb(0x7E, 0x90, 0xA8);
    private static readonly Color HighHarmColor = Color.FromRgb(0x9E, 0xAB, 0xC4);
    private static readonly Color MidBandColor = Color.FromRgb(0x6D, 0x9F, 0xEA);

    private static readonly SolidColorBrush RingZoneFill = Freeze(Color.FromArgb(0x18, 0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush RingGoldBrush = Freeze(RingGoldColor);
    private static readonly SolidColorBrush CleanGreenBrush = Freeze(CleanGreenColor);
    private static readonly SolidColorBrush WarmTightBrush = Freeze(WarmTightColor);
    private static readonly SolidColorBrush BreathySlateBrush = Freeze(BreathySlateColor);
    private static readonly SolidColorBrush HighHarmBrush = Freeze(HighHarmColor);
    private static readonly SolidColorBrush MidBandBrush = Freeze(MidBandColor);
    private static readonly SolidColorBrush NoiseAreaBrush = Freeze(Color.FromArgb(0x38, 0x98, 0xA4, 0xB6));
    private static readonly SolidColorBrush PeakHoldBrush = Freeze(Color.FromArgb(0x85, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush BleedBadgeBg = Freeze(Color.FromArgb(0x2A, 0xF5, 0xB7, 0x3B));
    private static readonly SolidColorBrush BleedBadgeText = Freeze(Color.FromRgb(0xF5, 0xC4, 0x5E));

    private static readonly Pen DividerPen = Freeze(new Pen(Freeze(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen PlotBorderPen = Freeze(new Pen(Freeze(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen GridPen = Freeze(new Pen(Freeze(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)), 1));
    private static readonly Pen RingZoneEdgePen = Freeze(new Pen(Freeze(Color.FromArgb(0x36, 0xF5, 0xB7, 0x3B)), 1) { DashStyle = DashStyles.Dash });
    private static readonly Pen NoiseStrokePen = Freeze(new Pen(Freeze(Color.FromArgb(0x70, 0xA0, 0xAC, 0xBE)), 1));
    private static readonly Pen EnvelopePen = Freeze(new Pen(Freeze(Color.FromArgb(0x72, 0xE6, 0xEE, 0xFA)), 1.25) { LineJoin = PenLineJoin.Round });

    // Dynamic theme-synced brushes (updated whenever user edits colors in Settings).
    private SolidColorBrush _vocalBrush = Freeze(ThemeManager.CurrentVocal);
    private SolidColorBrush _vocalCapBrush = Freeze(Lighten(ThemeManager.CurrentVocal, 0.35));
    private SolidColorBrush _accentSoftBg = Freeze(Color.FromArgb(0x2E, ThemeManager.CurrentAccent.R, ThemeManager.CurrentAccent.G, ThemeManager.CurrentAccent.B));
    private SolidColorBrush _accentSoftText = Freeze(Lighten(ThemeManager.CurrentAccent, 0.42));

    private VoiceQualityReading _live = VoiceQualityReading.Silent;
    private float[] _peakHoldDb = [];
    private bool _backingPlaying;
    private bool _frozen;

    public bool IsFrozen => _frozen;

    public VoiceQualityControl()
    {
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        Cursor = Cursors.Hand;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshThemeBrushes();
        ThemeManager.ThemeChanged += OnThemeChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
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
        _vocalCapBrush = Freeze(Lighten(voc, 0.35));
        _accentSoftBg = Freeze(Color.FromArgb(0x2E, acc.R, acc.G, acc.B));
        _accentSoftText = Freeze(Lighten(acc, 0.42));
    }

    /// <summary>Pulls the latest smoothed quality reading from <paramref name="tracker"/> and queues a redraw.</summary>
    public void UpdateFrom(PitchTracker tracker, bool backingPlaying)
    {
        _backingPlaying = backingPlaying;
        if (!_frozen)
        {
            _live = tracker.GetLiveQuality(out _peakHoldDb);
        }
        InvalidateVisual();
    }

    /// <summary>Sets freeze state programmatically (e.g. reset when collapsing or for snapshot verification).</summary>
    public void SetFrozen(bool frozen)
    {
        _frozen = frozen && _live.IsVoiced;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_frozen)
        {
            _frozen = false;
            InvalidateVisual();
            e.Handled = true;
        }
        else if (_live.IsVoiced)
        {
            _frozen = true;
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 200 || h < 80) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h));

        // Split proportionally while guaranteeing readable width for both harmonic spectrum and 3-lever gauges.
        double gaugeW = Math.Clamp(Math.Round(w * 0.44), 146, 224);
        double specW = Math.Max(110, w - gaugeW);

        DrawHarmonicPane(dc, 0, specW, h, dpi);
        dc.DrawLine(DividerPen, new Point(specW, TopPad), new Point(specW, h - BottomPad));
        DrawGaugesPane(dc, specW, gaugeW, h, dpi);
    }

    private void DrawHarmonicPane(DrawingContext dc, double x0, double w, double h, double dpi)
    {
        double padL = 10, padR = 9;
        double headerY = TopPad;

        // Header row: title left, status badge right (frozen OR live speaker-bleed warning).
        var titleFt = MakeText("谐波谱", 10.5, UiSemiBold, SubtleBrush, dpi);
        dc.DrawText(titleFt, new Point(x0 + padL, headerY));

        if (_frozen)
        {
            var tagFt = MakeText("已定格", 9.5, UiSemiBold, _accentSoftText, dpi);
            double bw = tagFt.Width + 10, bh = 15;
            double bx = x0 + w - padR - bw;
            dc.DrawRoundedRectangle(_accentSoftBg, null, new Rect(bx, headerY, bw, bh), 4, 4);
            dc.DrawText(tagFt, new Point(bx + 5, headerY + (bh - tagFt.Height) * 0.5 - 0.5));
        }
        else if (_backingPlaying)
        {
            var tagFt = MakeText("伴奏中", 9.5, UiTypeface, BleedBadgeText, dpi);
            double bw = tagFt.Width + 10, bh = 15;
            double bx = x0 + w - padR - bw;
            dc.DrawRoundedRectangle(BleedBadgeBg, null, new Rect(bx, headerY, bw, bh), 4, 4);
            dc.DrawText(tagFt, new Point(bx + 5, headerY + (bh - tagFt.Height) * 0.5 - 0.5));
        }
        else if (_live.IsVoiced)
        {
            var f0Ft = MakeText($"H1 {_live.FrequencyHz:0}Hz", 9.5, MonoTypeface, MutedBrush, dpi);
            dc.DrawText(f0Ft, new Point(x0 + w - padR - f0Ft.Width, headerY + 1));
        }

        double plotX = x0 + padL;
        double plotY = headerY + 18;
        double axisH = 14;
        double plotW = Math.Max(40, w - padL - padR);
        double plotH = Math.Max(36, h - plotY - axisH - BottomPad);
        var plotRect = new Rect(plotX, plotY, plotW, plotH);

        // Reserve 14 px top headroom inside the plot so 0 dB stems and peak-hold ticks never collide with the "2.5-4k 芯" label.
        double topHeadroom = 14;
        double dataTop = plotY + topHeadroom;
        double dataH = Math.Max(20, plotH - topHeadroom);

        double FreqToX(double hz) => plotX + Math.Clamp(hz / MaxFreqHz, 0.0, 1.0) * plotW;
        double DbToY(double db) => dataTop + (1.0 - Math.Clamp((db - MinDb) / (0.0 - MinDb), 0.0, 1.0)) * dataH;

        dc.DrawRoundedRectangle(PlotBgBrush, PlotBorderPen, plotRect, 4, 4);

        dc.PushClip(new RectangleGeometry(plotRect, 4, 4));

        // 1. Shaded 2.5 - 4.0 kHz Ring / Twang projection band.
        double rx0 = FreqToX(RingLoHz);
        double rx1 = FreqToX(RingHiHz);
        dc.DrawRectangle(RingZoneFill, null, new Rect(rx0, plotY, rx1 - rx0, plotH));
        dc.DrawLine(RingZoneEdgePen, new Point(rx0, plotY), new Point(rx0, plotY + plotH));
        dc.DrawLine(RingZoneEdgePen, new Point(rx1, plotY), new Point(rx1, plotY + plotH));

        var ringZoneLabel = MakeText(plotW >= 185 ? "2.5–4k 芯" : "芯", 8.5, UiTypeface, Freeze(Color.FromArgb(0xA8, 0xF5, 0xB7, 0x3B)), dpi);
        if (rx1 - rx0 >= ringZoneLabel.Width + 4)
            dc.DrawText(ringZoneLabel, new Point(rx0 + (rx1 - rx0 - ringZoneLabel.Width) * 0.5, plotY + 2));

        // 2. Subtle horizontal dB guides (-12, -24, -36 dB) & vertical kHz guides.
        foreach (double db in new[] { -12.0, -24.0, -36.0 })
        {
            double gy = DbToY(db);
            dc.DrawLine(GridPen, new Point(plotX, gy), new Point(plotX + plotW, gy));
        }
        for (int khz = 1; khz <= 4; khz++)
        {
            double gx = FreqToX(khz * 1000.0);
            dc.DrawLine(GridPen, new Point(gx, plotY), new Point(gx, plotY + plotH));
        }

        // 3. Harmonic comb + inter-harmonic breath/noise floor.
        if (_live.IsVoiced && _live.HarmonicCount > 0)
        {
            int count = _live.HarmonicCount;
            double plotBottom = plotY + plotH;

            // 3a. Inter-harmonic breath / noise floor shaded area.
            var areaGeo = new StreamGeometry();
            var strokeGeo = new StreamGeometry();
            using (var agc = areaGeo.Open())
            using (var sgc = strokeGeo.Open())
            {
                bool started = false;
                double lastX = plotX;
                for (int i = 0; i < count; i++)
                {
                    double f = _live.HarmonicFreqsHz[i];
                    if (f > MaxFreqHz) break;
                    double sx = FreqToX(f);
                    double ny = DbToY(_live.NoiseFloorDb[i]);
                    if (!started)
                    {
                        agc.BeginFigure(new Point(plotX, plotBottom), isFilled: true, isClosed: true);
                        agc.LineTo(new Point(plotX, ny), isStroked: false, isSmoothJoin: false);
                        agc.LineTo(new Point(sx, ny), isStroked: false, isSmoothJoin: false);
                        sgc.BeginFigure(new Point(plotX, ny), isFilled: false, isClosed: false);
                        sgc.LineTo(new Point(sx, ny), isStroked: true, isSmoothJoin: true);
                        started = true;
                    }
                    else
                    {
                        agc.LineTo(new Point(sx, ny), isStroked: false, isSmoothJoin: false);
                        sgc.LineTo(new Point(sx, ny), isStroked: true, isSmoothJoin: true);
                    }
                    lastX = sx;
                }
                if (started)
                {
                    agc.LineTo(new Point(Math.Max(lastX, plotX + plotW), plotBottom), isStroked: false, isSmoothJoin: false);
                }
            }
            areaGeo.Freeze();
            strokeGeo.Freeze();
            dc.DrawGeometry(NoiseAreaBrush, null, areaGeo);
            dc.DrawGeometry(null, NoiseStrokePen, strokeGeo);

            // 3b. Harmonic stems (derived width stays crisp even with 40+ dense bass harmonics) + spectral envelope silhouette.
            double spacingPx = _live.FrequencyHz / MaxFreqHz * plotW;
            double barW = Math.Clamp(spacingPx * 0.42, 1.4, 6.0);
            double halfBar = barW * 0.5;
            double barRadius = barW >= 3.0 ? 1.2 : 0.6;

            var envGeo = new StreamGeometry();
            using (var egc = envGeo.Open())
            {
                bool envStarted = false;
                for (int i = 0; i < count; i++)
                {
                    double f = _live.HarmonicFreqsHz[i];
                    if (f > MaxFreqHz) break;
                    double sx = FreqToX(f);
                    double sy = DbToY(_live.HarmonicsDb[i]);
                    double barH = Math.Max(1.0, plotBottom - sy);

                    bool inRing = f >= RingLoHz && f <= RingHiHz;
                    SolidColorBrush stemBrush = inRing
                        ? RingGoldBrush
                        : f > RingHiHz ? HighHarmBrush : _vocalBrush;
                    SolidColorBrush capBrush = inRing
                        ? WhiteCoreBrush
                        : f > RingHiHz ? TextBrush : _vocalCapBrush;

                    dc.DrawRoundedRectangle(stemBrush, null, new Rect(sx - halfBar, sy, barW, barH), barRadius, barRadius);
                    dc.DrawRectangle(capBrush, null, new Rect(sx - halfBar, sy, barW, Math.Min(2.0, barH)));

                    if (!envStarted)
                    {
                        egc.BeginFigure(new Point(sx, sy), isFilled: false, isClosed: false);
                        envStarted = true;
                    }
                    else
                    {
                        egc.LineTo(new Point(sx, sy), isStroked: true, isSmoothJoin: true);
                    }

                    // Peak-hold ghost cap (shows recent harmonic max as you adjust your vocal tract).
                    if (i < _peakHoldDb.Length && _peakHoldDb[i] > _live.HarmonicsDb[i] + 1.0f)
                    {
                        double py = DbToY(_peakHoldDb[i]);
                        dc.DrawRectangle(PeakHoldBrush, null, new Rect(sx - halfBar, py, barW, 1.5));
                    }
                }
            }
            envGeo.Freeze();
            dc.DrawGeometry(null, EnvelopePen, envGeo);
        }
        else
        {
            var hintFt = MakeText("发声查看谐波与闭合", 10.5, UiTypeface, MutedBrush, dpi);
            dc.DrawText(hintFt, new Point(plotX + (plotW - hintFt.Width) * 0.5, plotY + (plotH - hintFt.Height) * 0.5));
        }

        dc.Pop();

        // 4. Crisp bottom kHz axis labels (guard spacing so labels never overlap).
        double axisY = plotY + plotH + 2;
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

    private void DrawGaugesPane(DrawingContext dc, double x0, double w, double h, double dpi)
    {
        double padL = 10, padR = 10;
        double innerW = Math.Max(80, w - padL - padR);
        double gx = x0 + padL;
        double yTop = TopPad;

        // 1. Header: neutral physical voice character badge + compact HNR readout.
        bool voiced = _live.IsVoiced;
        string stateText = voiced ? VoiceQualityReading.LabelFor(_live.Character) : "--";
        Brush stateBrush = voiced ? BrushForCharacter(_live.Character) : MutedBrush;
        var stateFt = MakeText(stateText, 11.5, UiSemiBold, stateBrush, dpi);
        dc.DrawText(stateFt, new Point(gx, yTop - 1));

        if (voiced)
        {
            string hnrText = $"HNR {_live.HnrDb:0}dB";
            var hnrFt = MakeText(hnrText, 9.5, MonoTypeface, SubtleBrush, dpi);
            if (gx + stateFt.Width + 6 + hnrFt.Width <= gx + innerW)
                dc.DrawText(hnrFt, new Point(gx + innerW - hnrFt.Width, yTop + 1));
        }

        // 2. Reserve bottom strip for 4-band sound composition (compact when height is minimal).
        bool showBandLegend = h >= 132;
        double bandBlockH = showBandLegend ? 21 : 10;
        double gaugesTop = yTop + 19;
        double gaugesBot = h - BottomPad - bandBlockH - 5;
        double availH = Math.Max(48, gaugesBot - gaugesTop);
        double rowH = availH / 3.0;

        DrawLeverRow(dc, gx, gaugesTop, innerW, rowH, dpi,
            name: "闭合", poles: "气声 · 干净",
            value: _live.Purity, voiced: voiced,
            color: LerpColor(BreathySlateColor, CleanGreenColor, _live.Purity),
            sweetStart: null, sweetEnd: null);

        DrawLeverRow(dc, gx, gaugesTop + rowH, innerW, rowH, dpi,
            name: "胸声", poles: "头声 · 胸声",
            value: _live.Weight, voiced: voiced,
            color: _live.Weight > 0.74 ? WarmTightColor : (_live.Weight < 0.36 ? ThemeManager.CurrentVocal : CleanGreenColor),
            sweetStart: 0.38, sweetEnd: 0.72);

        DrawLeverRow(dc, gx, gaugesTop + rowH * 2, innerW, rowH, dpi,
            name: "穿透", poles: "暗散 · 集中",
            value: _live.Ring, voiced: voiced,
            color: LerpColor(BreathySlateColor, RingGoldColor, _live.Ring),
            sweetStart: null, sweetEnd: null);

        // 3. Bottom 4-band sound composition bar (基 / 中 / 芯 / 气).
        double barY = h - BottomPad - bandBlockH + 2;
        DrawCompositionStrip(dc, gx, barY, innerW, showBandLegend, dpi);
    }

    private void DrawLeverRow(
        DrawingContext dc, double x, double y, double w, double rowH, double dpi,
        string name, string poles, double value, bool voiced, Color color,
        double? sweetStart, double? sweetEnd)
    {
        var nameFt = MakeText(name, 9.5, UiSemiBold, voiced ? TextBrush : SubtleBrush, dpi);
        var polesFt = MakeText(poles, 8.5, UiTypeface, MutedBrush, dpi);
        double labelY = y + Math.Max(0, (rowH - 20) * 0.35);
        dc.DrawText(nameFt, new Point(x, labelY));
        if (nameFt.Width + 6 + polesFt.Width <= w)
            dc.DrawText(polesFt, new Point(x + w - polesFt.Width, labelY + 1));

        double trackH = 4;
        double trackY = Math.Min(y + rowH - 5, labelY + nameFt.Height + 3);
        dc.DrawRoundedRectangle(TrackBgBrush, null, new Rect(x, trackY, w, trackH), 2, 2);

        // Optional subtle balanced zone highlight (for 厚薄: balanced mix sits in the middle).
        if (sweetStart is { } s0 && sweetEnd is { } s1)
        {
            double sx0 = x + w * s0;
            double sw = w * (s1 - s0);
            dc.DrawRoundedRectangle(SweetZoneBrush, null, new Rect(sx0, trackY, sw, trackH), 1.5, 1.5);
        }

        if (!voiced) return;

        double clamped = Math.Clamp(value, 0.0, 1.0);
        var fillBrush = Freeze(color);
        if (sweetStart == null)
        {
            double fw = Math.Max(4, w * clamped);
            dc.DrawRoundedRectangle(fillBrush, null, new Rect(x, trackY, fw, trackH), 2, 2);
        }
        else
        {
            // Bipolar lever: subtle soft glow bar from center to marker.
            double cx = x + w * 0.5;
            double mx = x + w * clamped;
            double left = Math.Min(cx, mx), len = Math.Abs(mx - cx);
            if (len >= 1)
                dc.DrawRoundedRectangle(Freeze(Color.FromArgb(0xB0, color.R, color.G, color.B)), null, new Rect(left, trackY, len, trackH), 2, 2);
        }

        // Crisp glowing pill thumb at exact normalized value.
        double knobX = x + Math.Clamp(w * clamped, 4, w - 4);
        double knobCy = trackY + trackH * 0.5;
        dc.DrawEllipse(Freeze(Color.FromArgb(0x45, color.R, color.G, color.B)), null, new Point(knobX, knobCy), 5.5, 5.5);
        dc.DrawEllipse(fillBrush, null, new Point(knobX, knobCy), 3.6, 3.6);
        dc.DrawEllipse(WhiteCoreBrush, null, new Point(knobX, knobCy), 1.5, 1.5);
    }

    private void DrawCompositionStrip(DrawingContext dc, double x, double y, double w, bool showLegend, double dpi)
    {
        double stripH = 5;
        var clipRect = new Rect(x, y, w, stripH);
        dc.DrawRoundedRectangle(TrackBgBrush, null, clipRect, 2.5, 2.5);

        if (_live.IsVoiced)
        {
            dc.PushClip(new RectangleGeometry(clipRect, 2.5, 2.5));
            double cur = x;
            DrawSeg(dc, ref cur, y, w * _live.BandLow, stripH, _vocalBrush);
            DrawSeg(dc, ref cur, y, w * _live.BandMid, stripH, MidBandBrush);
            DrawSeg(dc, ref cur, y, w * _live.BandRing, stripH, RingGoldBrush);
            DrawSeg(dc, ref cur, y, Math.Max(0, x + w - cur), stripH, BreathySlateBrush);
            dc.Pop();
        }

        if (!showLegend) return;

        // Compact 4-item micro-legend evenly spaced under the bar: 基 (H1) / 体 (H2..2.4k) / 芯 (2.4..4.5k) / 气 (Air).
        double ly = y + stripH + 3;
        (string label, SolidColorBrush brush)[] items =
        [
            ("基", _vocalBrush),
            ("体", MidBandBrush),
            ("芯", RingGoldBrush),
            ("气", BreathySlateBrush),
        ];
        double slotW = w / items.Length;
        for (int i = 0; i < items.Length; i++)
        {
            var ft = MakeText(items[i].label, 8.5, UiTypeface, SubtleBrush, dpi);
            double itemW = 6 + 3 + ft.Width;
            double ix = x + i * slotW + Math.Max(0, (slotW - itemW) * 0.5);
            dc.DrawEllipse(items[i].brush, null, new Point(ix + 2.5, ly + ft.Height * 0.5 + 0.5), 2.5, 2.5);
            dc.DrawText(ft, new Point(ix + 7.5, ly));
        }
    }

    private static void DrawSeg(DrawingContext dc, ref double curX, double y, double segW, double h, Brush brush)
    {
        if (segW < 0.5) return;
        dc.DrawRectangle(brush, null, new Rect(curX, y, segW, h));
        curX += segW;
    }

    private Brush BrushForCharacter(VoiceCharacter c) => c switch
    {
        VoiceCharacter.Breathy => BreathySlateBrush,
        VoiceCharacter.LightHead => _vocalCapBrush,
        VoiceCharacter.BrightLightMix => RingGoldBrush,
        VoiceCharacter.BalancedRing => CleanGreenBrush,
        VoiceCharacter.WarmModal => _vocalBrush,
        VoiceCharacter.HeavyPressed or VoiceCharacter.BrightPressed => WarmTightBrush,
        _ => MutedBrush,
    };

    private static FormattedText MakeText(string text, double size, Typeface face, Brush brush, double dpi) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush, dpi);

    private static Color LerpColor(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static Color Lighten(Color c, double t) => LerpColor(c, Colors.White, t);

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
