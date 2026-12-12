using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VocalPracticeRecorder.Core;
using VocalPracticeRecorder.Views;

namespace VocalPracticeRecorder;

/// <summary>
/// Renders the app's UI across all parallel states to PNG files and verifies real alpha transparency,
/// backdrop-disabled, WDA_EXCLUDEFROMCAPTURE, and MediaElement invariants:
/// <c>--snapshot &lt;outDir&gt; &lt;dataRoot|demo&gt;</c>. Never modifies settings.json.
/// </summary>
internal static class Snapshot
{
    private static (byte A, byte R, byte G, byte B) SamplePixel(RenderTargetBitmap bmp, int x, int y)
    {
        x = Math.Clamp(x, 0, bmp.PixelWidth - 1);
        y = Math.Clamp(y, 0, bmp.PixelHeight - 1);
        var px = new byte[4];
        bmp.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return (px[3], px[2], px[1], px[0]); // Pbgra32
    }

    /// <summary>Renders the true WPF window alpha buffer (transparent pixels stay alpha == 0).</summary>
    private static RenderTargetBitmap RenderTrueAlpha(FrameworkElement el, double scale = 1)
    {
        el.UpdateLayout();
        int pw = (int)Math.Ceiling(el.ActualWidth * scale), ph = (int)Math.Ceiling(el.ActualHeight * scale);
        var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var vb = new VisualBrush(el)
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, el.ActualWidth, el.ActualHeight),
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        }
        rtb.Render(dv);
        return rtb;
    }

    private static void AssertCaptureTransparency(Window w, string label)
    {
        var rootEl = (FrameworkElement)w.Content;
        var vp = (FrameworkElement)w.FindName("CaptureViewport");
        var trueBmp = RenderTrueAlpha(rootEl, 1);
        var hole = vp.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, vp.ActualWidth, vp.ActualHeight));
        var center = SamplePixel(trueBmp, (int)(hole.X + hole.Width / 2), (int)(hole.Y + hole.Height / 2));
        var corner = SamplePixel(trueBmp, (int)(hole.X + 2), (int)(hole.Y + 2));
        var topBarPx = SamplePixel(trueBmp, trueBmp.PixelWidth / 2, 20);
        var framePx = SamplePixel(trueBmp, trueBmp.PixelWidth - 2, trueBmp.PixelHeight / 2);
        int backdrop = Native.GetBackdropType(w);
        Log.Info($"snapshot {label}: holeCenterA={center.A} holeCornerA={corner.A} topBarA={topBarPx.A} frameA={framePx.A} backdrop={backdrop}");
        if (center.A != 0 || corner.A != 0)
            throw new InvalidOperationException($"{label}: capture hole is not transparent (centerA={center.A}, cornerA={corner.A})");
        if (topBarPx.A < 250 || framePx.A < 250)
            throw new InvalidOperationException($"{label}: chrome/frame is not opaque (topBarA={topBarPx.A}, frameA={framePx.A})");
        if (backdrop == 2 || backdrop == 3 || backdrop == 4)
            throw new InvalidOperationException($"{label}: Windows 11 DWM backdrop is active (type={backdrop}), which blocks transparency!");
    }

    private static void LoadDemoPitchTrace(MainWindow win)
    {
        var samples = new List<PitchSample>();
        const double now = 6.0;
        // Build a realistic 5.8s vocal phrase with vibrato, breath gap, slightly flat/sharp notes, ending on G#4 +5¢.
        for (double t = 0.2; t <= now; t += 0.02)
        {
            double? midi = null;
            if (t < 1.35)
                midi = 62.0 + 0.06 * Math.Sin(2 * Math.PI * 5.2 * t); // D4 in tune
            else if (t < 2.20)
                midi = 64.0 + (t < 1.55 ? (t - 1.35) / 0.20 * 0.0 : 0) + 0.18 * Math.Sin(2 * Math.PI * 5.6 * t); // E4 vibrato
            else if (t < 3.10)
                midi = 67.0 + 0.08 * Math.Sin(2 * Math.PI * 5.4 * t); // G4 in tune
            else if (t < 3.55)
                midi = null; // breath rest gap
            else if (t < 4.35)
                midi = 69.0 - 0.18 + 0.06 * Math.Sin(2 * Math.PI * 5.0 * t); // A4 slightly flat (-18¢, amber)
            else if (t < 5.05)
                midi = 71.0 + 0.34; // B4 sharp (+34¢, coral)
            else
                midi = 68.0 + 0.05 + 0.06 * Math.Sin(2 * Math.PI * 5.5 * (t - 5.05)); // G#4 in tune (+5¢, green)

            var r = midi is { } m
                ? PitchMath.FromFrequency(PitchMath.MidiToHz(m), 0.96, 0.18f)
                : PitchReading.Silent;
            samples.Add(new PitchSample(t, r));
        }
        // Ensure final live point is exact G#4 +5¢ for crisp inspection.
        samples[^1] = new PitchSample(now, PitchMath.FromFrequency(PitchMath.MidiToHz(68.05), 0.97, 0.20f));
        win.Controller.Pitch.LoadSnapshotSamples(samples, now);

        // Run the real VoiceQualityAnalyzer to synthesize both a 6-second rolling narrowband spectrogram
        // AND 4 realistic personal reference anchors (厚胸声 / 亮头声 / 气声 / 理想混声) — zero fake hardcoded visuals!
        const int sr = 48000;
        var qAnalyzer = new VoiceQualityAnalyzer(sr);

        static float[] SynthFrame(double hz, double[] amps, double noise, int seed)
        {
            var buf = new float[2048];
            var rng = new Random(seed);
            for (int i = 0; i < buf.Length; i++)
            {
                double t = i / (double)sr;
                double s = 0;
                for (int h = 0; h < amps.Length; h++)
                    s += amps[h] * Math.Sin(2 * Math.PI * hz * (h + 1) * t + h * 0.37);
                if (noise > 0) s += (rng.NextDouble() * 2 - 1) * noise;
                buf[i] = (float)(s * 0.16);
            }
            return buf;
        }

        // Build 6s scrolling narrowband spectrogram synchronized with the demo pitch trace above.
        var specSlices = new List<(double, byte[])>();
        double adaptivePeak = -16.0;
        int seedIdx = 1;
        foreach (var ps in samples)
        {
            var col = new byte[VoiceQualityReading.SpectrogramBins];
            if (ps.Reading.IsVoiced)
            {
                // Shift timbre smoothly across the phrase so the spectrogram shows realistic formant/ring evolution.
                double ringBoost = ps.TimeSeconds > 3.6 ? 0.32 : 0.14;
                double[] phraseAmps = [1.0, 0.65, 0.42, 0.25, 0.15, ringBoost * 0.85, ringBoost, ringBoost * 0.80, ringBoost * 0.55, 0.08];
                var frame = SynthFrame(ps.Reading.FrequencyHz, phraseAmps, 0.07, seedIdx++);
                if (qAnalyzer.ComputeSpectrum(frame))
                    qAnalyzer.FillSpectrogramColumn(col, ref adaptivePeak, 0.02);
            }
            specSlices.Add((ps.TimeSeconds, col));
        }
        win.Controller.Pitch.LoadSnapshotSpectrogram(specSlices);

        double f0 = PitchMath.MidiToHz(68.05);
        VoiceReferenceAnchor MakeAnchor(string name, string colorHex, double[] amps, double noise, int s)
        {
            var r = qAnalyzer.Analyze(SynthFrame(f0, amps, noise, s), f0, pitchClarity: noise > 0.3 ? 0.78 : 0.96);
            return new VoiceReferenceAnchor { Name = name, ColorHex = colorHex, MelProfile = r.MelProfile, HnrDb = r.HnrDb, MeanPitchHz = f0, CentroidHz = r.CentroidHz, RingRatioDb = r.RingRatioDb };
        }

        var aChest = MakeAnchor("厚胸声", "#4AA3F0", [0.75, 1.00, 0.85, 0.58, 0.34, 0.18, 0.15, 0.10, 0.06], 0.05, 11);
        var aHead = MakeAnchor("亮头声", "#F5B73B", [1.00, 0.15, 0.09, 0.07, 0.09, 0.20, 0.38, 0.42, 0.30, 0.16], 0.05, 12);
        var aBreathy = MakeAnchor("气声", "#A485F5", [1.00, 0.18, 0.05], 0.52, 13);
        var aMix = MakeAnchor("理想混声", "#3ECF8E", [0.95, 0.62, 0.38, 0.22, 0.14, 0.26, 0.34, 0.28, 0.19, 0.08], 0.06, 14);

        // Live frame sits close to 理想混声 with slight bright lift.
        var qReading = qAnalyzer.Analyze(SynthFrame(f0, [0.95, 0.54, 0.34, 0.20, 0.14, 0.28, 0.36, 0.30, 0.20, 0.09], 0.06, 15), f0, pitchClarity: 0.96);
        win.Controller.Pitch.LoadSnapshotQuality(qReading);

        var mirror = (VoiceQualityControl)win.FindName("VoiceQualityMirror");
        var proj = PersonalReferenceProjection.Build([aChest, aHead, aBreathy, aMix]);
        var liveProj = proj.Project(qReading.MelProfile, qReading.HnrDb);
        var pChest = proj.Anchors[0];
        var trail = Enumerable.Range(0, 14).Select(i =>
        {
            double u = i / 13.0;
            return (pChest.X * (1 - u) * 0.55 + liveProj.X * (0.45 + 0.55 * u),
                    pChest.Y * (1 - u) * 0.55 + liveProj.Y * (0.45 + 0.55 * u) - Math.Sin(u * Math.PI) * 0.12);
        }).ToList();
        mirror.LoadSnapshotAnchors([aChest, aHead, aBreathy, aMix], selectedId: aChest.Id, trail: trail);

        win.RefreshPitchUiForSnapshot();
    }

    private static void AssertPitchPanelInvariants(Window w, string label)
    {
        var rootEl = (FrameworkElement)w.Content;
        var vp = (FrameworkElement)w.FindName("CaptureViewport");
        var pp = (FrameworkElement)w.FindName("PitchPanelBorder");
        var trueBmp = RenderTrueAlpha(rootEl, 1);
        var hole = vp.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, vp.ActualWidth, vp.ActualHeight));
        var panel = pp.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, pp.ActualWidth, pp.ActualHeight));

        if (hole.Height < 110)
            throw new InvalidOperationException($"{label}: capture viewport squeezed too short ({hole.Height:0}px)");
        if (hole.Bottom > panel.Top + 0.5)
            throw new InvalidOperationException($"{label}: capture viewport overlaps pitch panel (holeBottom={hole.Bottom:0.0}, panelTop={panel.Top:0.0})");
        var panelCenter = SamplePixel(trueBmp, (int)(panel.X + panel.Width / 2), (int)(panel.Y + panel.Height / 2));
        if (panelCenter.A < 250)
            throw new InvalidOperationException($"{label}: pitch panel is not opaque (A={panelCenter.A})");
        Log.Info($"snapshot {label}: holeH={hole.Height:0} panelH={panel.Height:0} panelA={panelCenter.A}");
    }

    private static void AssertSettingsAtomicBackupRecovery()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"vpr-settings-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            string path = Path.Combine(dir, "settings.json");
            var s1 = new AppSettings { DataRoot = @"D:\MyVocalLibrary", AccentColorHex = "#3B8EEA" };
            s1.SaveTo(path);
            var s2 = new AppSettings { DataRoot = @"D:\MyVocalLibrary", AccentColorHex = "#E04B7A", PitchQualityOpen = true };
            s2.SaveTo(path);
            if (!File.Exists(path + ".bak"))
                throw new InvalidOperationException("AppSettings.SaveTo did not create .bak backup.");
            // Truncate main settings.json to 0 bytes (simulating disk-full crash) and verify DataRoot survives via .bak!
            File.WriteAllText(path, "");
            var recovered = AppSettings.LoadFrom(path);
            if (recovered.DataRoot != @"D:\MyVocalLibrary")
                throw new InvalidOperationException($"AppSettings backup recovery lost DataRoot: got '{recovered.DataRoot}'");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    public static async Task<int> RunAsync(string[] args)
    {
        AssertSettingsAtomicBackupRecovery();
        string outDir = args[0];
        Directory.CreateDirectory(outDir);
        string? tempDemoRoot = null;
        if (args.Length > 1 && args[1] == "demo")
            tempDemoRoot = await DemoData.CreateAsync();

        var settings = new AppSettings
        {
            Persist = false, // NEVER touch %APPDATA%\VocalPracticeRecorder\settings.json
            DataRoot = tempDemoRoot ?? (args.Length > 1 ? args[1] : null),
            SidebarOpen = false,
            PitchPanelOpen = false,
            TopmostInCapture = false,
        };
        ThemeManager.Apply(settings);
        MainWindow? win = null;
        try
        {
            win = new MainWindow(settings)
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -30000, Top = -30000, Width = 1060, Height = 680,
                ShowActivated = false, ShowInTaskbar = false,
            };
            win.Show();
        await Task.Delay(1000);

        // Assert WDA_EXCLUDEFROMCAPTURE toggles cleanly on AllowsTransparency window.
        bool exclOn = Native.SetExcludeFromCapture(win, true);
        bool exclOff = Native.SetExcludeFromCapture(win, false);
        Log.Info($"snapshot wda: on={exclOn} off={exclOff}");
        if (!exclOn || !exclOff) throw new InvalidOperationException($"SetExcludeFromCapture failed: on={exclOn} off={exclOff}");

        // Load realistic vocal pitch trace so both TopBar pill and bottom pitch curve render live data.
        LoadDemoPitchTrace(win);
        await Task.Delay(100);

        // State 1: Capture Mode, sidebar & pitch drawer collapsed (live pitch pill active in TopBar).
        AssertCaptureTransparency(win, "capture-collapsed");
        var rootEl = (FrameworkElement)win.Content;
        // Assert idle frame is distinctly blue (easy to spot over dark browsers).
        var idleTrue = RenderTrueAlpha(rootEl, 1);
        var idleFramePx = SamplePixel(idleTrue, idleTrue.PixelWidth - 2, idleTrue.PixelHeight / 2);
        if (idleFramePx.B <= idleFramePx.R + 50)
            throw new InvalidOperationException($"Idle frame should be clearly blue over dark browsers, got RGB=({idleFramePx.R},{idleFramePx.G},{idleFramePx.B})");

        Save(idleTrue, Path.Combine(outDir, "1-capture-true-alpha.png"));
        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "1-capture-collapsed.png"));

        var rootGrid = (Grid)win.FindName("RootGrid");
        var topBar = (FrameworkElement)rootGrid.Children[0];
        Crop(RenderOverChecker(rootEl, 2), rootEl, topBar, Path.Combine(outDir, "4-topbar-capture-2x.png"));

        // State 1c: Capture Mode with docked bottom Pitch Monitor expanded (+ 2x close-up, quality mirror collapsed & expanded).
        win.SetPitchPanel(true, save: false);
        win.SetVoiceQualityPanel(false, save: false);
        win.RefreshPitchUiForSnapshot();
        await Task.Delay(200);
        AssertCaptureTransparency(win, "capture-pitch-open");
        AssertPitchPanelInvariants(win, "capture-pitch-open");
        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "1c-capture-pitch-open.png"));
        var pitchPanel = (FrameworkElement)win.FindName("PitchPanelBorder");
        Crop(RenderOverChecker(rootEl, 2), rootEl, pitchPanel, Path.Combine(outDir, "14-pitch-monitor-2x.png"));

        // State 1d: Pitch Monitor + Objective Acoustic Mirror (Spectrogram + 2D Personal Reference Map, + 2x close-up).
        win.SetVoiceQualityPanel(true, save: false);
        var vqMirrorCtrl = (VoiceQualityControl)win.FindName("VoiceQualityMirror");
        vqMirrorCtrl.ViewMode = VoiceMirrorViewMode.Spectrogram;
        win.RefreshPitchUiForSnapshot(backingPlayingOverride: false);
        await Task.Delay(200);
        AssertCaptureTransparency(win, "capture-pitch-quality-open");
        AssertPitchPanelInvariants(win, "capture-pitch-quality-open");
        if (vqMirrorCtrl.ActualWidth < 305)
            throw new InvalidOperationException($"VoiceQualityMirror squeezed too narrow: {vqMirrorCtrl.ActualWidth:0}px");

        // Automated visual invariant: Narrowband spectrogram must render bright thermal harmonic stripes (rose/amber/gold),
        // and the right-side Personal Reference Map must render bright anchor/live pixels.
        var vqTrue = RenderTrueAlpha(rootEl, 1);
        var vqr = vqMirrorCtrl.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, vqMirrorCtrl.ActualWidth, vqMirrorCtrl.ActualHeight));
        int specWarmPx = 0, mapNodePx = 0;
        double splitX = vqr.Left + vqr.Width * 0.56;
        for (int y = (int)vqr.Top + 26; y < (int)vqr.Bottom - 22; y += 2)
        {
            for (int x = (int)vqr.Left + 12; x < (int)splitX - 10; x += 2)
            {
                var p = SamplePixel(vqTrue, x, y);
                if (p.R > 160 && (p.G > 60 || p.B > 80)) specWarmPx++;
            }
            for (int x = (int)splitX + 12; x < (int)vqr.Right - 12; x += 2)
            {
                var p = SamplePixel(vqTrue, x, y);
                if (p.R > 140 || p.G > 140 || p.B > 180) mapNodePx++;
            }
        }
        Log.Info($"snapshot voice-quality: width={vqr.Width:0} specWarmPx={specWarmPx} mapNodePx={mapNodePx}");
        if (specWarmPx < 40 || mapNodePx < 15)
            throw new InvalidOperationException($"VoiceQualityMirror spectrogram/map did not render (specWarmPx={specWarmPx}, mapNodePx={mapNodePx})");

        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "1d-capture-pitch-quality.png"));
        Crop(RenderOverChecker(rootEl, 2), rootEl, pitchPanel, Path.Combine(outDir, "14b-pitch-quality-2x.png"));

        // State 1e: Envelope Diff mode (Live vs selected reference anchor Δ dB overlay, + 2x close-up).
        vqMirrorCtrl.ViewMode = VoiceMirrorViewMode.Envelope;
        await Task.Delay(120);
        Crop(RenderOverChecker(rootEl, 2), rootEl, pitchPanel, Path.Combine(outDir, "14d-pitch-envelope-2x.png"));
        vqMirrorCtrl.ViewMode = VoiceMirrorViewMode.Spectrogram;

        // State 1b: Capture Recording state (with pitch drawer open so red frame + live pitch pill + curve are all verified).
        win.SetRecordingUi(true);
        ((TextBlock)win.FindName("ElapsedText")).Text = "1:24";
        ((ProgressBar)win.FindName("MicMeter")).Value = 0.65;
        ((ProgressBar)win.FindName("BackMeter")).Value = 0.48;
        win.RefreshPitchUiForSnapshot();
        await Task.Delay(200);
        AssertCaptureTransparency(win, "capture-recording");
        AssertPitchPanelInvariants(win, "capture-recording");
        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "1b-capture-recording.png"));
        Crop(RenderOverChecker(rootEl, 2), rootEl, topBar, Path.Combine(outDir, "4b-topbar-recording-2x.png"));
        win.SetRecordingUi(false);
        await Task.Delay(150);

        // State 2: Narrow Capture Mode (660x420) with pitch + quality mirror open (worst-case height & width stress test + bleed badge).
        win.Width = 660; win.Height = 420;
        win.RefreshPitchUiForSnapshot(backingPlayingOverride: true);
        await Task.Delay(350);
        AssertCaptureTransparency(win, "capture-narrow-pitch");
        AssertPitchPanelInvariants(win, "capture-narrow-pitch");
        if (vqMirrorCtrl.ActualWidth < 305)
            throw new InvalidOperationException($"VoiceQualityMirror squeezed too narrow at 660px: {vqMirrorCtrl.ActualWidth:0}px");
        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "2-capture-narrow-660.png"));
        Crop(RenderOverChecker(rootEl, 2), rootEl, topBar, Path.Combine(outDir, "4c-topbar-narrow-2x.png"));
        Crop(RenderOverChecker(rootEl, 2), rootEl, pitchPanel, Path.Combine(outDir, "14c-pitch-quality-narrow-2x.png"));

        // State 3: Capture Mode with sidebar AND pitch drawer both expanded (+ 2x sidebar header check).
        win.Width = 1060; win.Height = 680;
        win.SetSidebar(true, save: false);
        win.RefreshPitchUiForSnapshot();
        await Task.Delay(350);
        AssertCaptureTransparency(win, "capture-sidebar-pitch-open");
        AssertPitchPanelInvariants(win, "capture-sidebar-pitch-open");
        Save(RenderOverChecker(rootEl, 1), Path.Combine(outDir, "3-capture-sidebar-open.png"));
        var sidebarPanel = (FrameworkElement)win.FindName("SidebarPanel");
        Crop(RenderOverChecker(rootEl, 2), rootEl, sidebarPanel, Path.Combine(outDir, "15-sidebar-2x.png"));

        // State 4: Editor Mode (must be 100% solid AND MediaElement must render actual video pixels!).
        var list = (ListBox)win.FindName("TakesList");
        if (list.Items.Count > 0)
        {
            var withCuts = list.Items.Cast<TakeItem>().FirstOrDefault(t => t.Session.Edit.Cuts.Count > 0);
            list.SelectedItem = withCuts ?? list.Items[^1];
            await Task.Delay(2500);
            if (win.FindName("EditorHost") is ContentControl { Content: EditorView ed } && ed.FindName("Timeline") is Editing.TimelineControl tl)
            {
                tl.Selection = new TimeRange(30, 34.5);
                await Task.Delay(250);
                var edTrue = RenderTrueAlpha(rootEl, 1);
                var edCenter = SamplePixel(edTrue, edTrue.PixelWidth * 2 / 3, edTrue.PixelHeight / 2);
                if (edCenter.A < 250) throw new InvalidOperationException($"Editor is not opaque: A={edCenter.A}");

                // Verify MediaElement renders real non-black video inside AllowsTransparency=True!
                var video = (FrameworkElement)ed.FindName("Video");
                var vr = video.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, video.ActualWidth, video.ActualHeight));
                int bright = 0;
                for (int dy = 1; dy <= 4; dy++)
                    for (int dx = 1; dx <= 6; dx++)
                    {
                        var p = SamplePixel(edTrue, (int)(vr.X + vr.Width * dx / 7), (int)(vr.Y + vr.Height * dy / 5));
                        if (p.R > 30 || p.G > 30 || p.B > 30) bright++;
                    }
                Log.Info($"snapshot editor: alpha={edCenter.A} videoBrightSamples={bright}/24");
                if (bright < 4) throw new InvalidOperationException($"MediaElement appears black in AllowsTransparency window (bright={bright}/24)");

                var vg = (FrameworkElement)ed.FindName("VocalGain");
                var bg = (FrameworkElement)ed.FindName("BackingGain");
                if (vg.ActualWidth < 80 || bg.ActualWidth < 80)
                    throw new InvalidOperationException($"Slider squeezed too narrow: vocal={vg.ActualWidth:0}px backing={bg.ActualWidth:0}px");

                // Invariant 1: Play & Export buttons must match ThemeManager.CurrentAccent (never leak Windows system accent).
                var acc = ThemeManager.CurrentAccent;
                foreach (var btnName in new[] { "PlayButton", "ExportButton" })
                {
                    var btn = (FrameworkElement)ed.FindName(btnName);
                    var br = btn.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                    var bp = SamplePixel(edTrue, (int)(br.X + 4), (int)(br.Y + 4));
                    if (Math.Abs(bp.R - acc.R) > 25 || Math.Abs(bp.G - acc.G) > 25 || Math.Abs(bp.B - acc.B) > 25)
                        throw new InvalidOperationException($"{btnName} does not match theme accent #{acc.R:X2}{acc.G:X2}{acc.B:X2}, got RGB=({bp.R},{bp.G},{bp.B})");
                }

                // Invariant 2: Vocal slider active filled track must align vertically with the background track (<= 1px center drift).
                var vrSlider = vg.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, vg.ActualWidth, vg.ActualHeight));
                int leftX = (int)(vrSlider.X + 12);
                var vocCol = ThemeManager.CurrentVocal;
                int vocMinY = int.MaxValue, vocMaxY = -1;
                for (int y = (int)vrSlider.Y; y < (int)vrSlider.Bottom; y++)
                {
                    var sp = SamplePixel(edTrue, leftX, y);
                    if (Math.Abs(sp.R - vocCol.R) < 35 && Math.Abs(sp.G - vocCol.G) < 35 && Math.Abs(sp.B - vocCol.B) < 35)
                    {
                        if (y < vocMinY) vocMinY = y;
                        if (y > vocMaxY) vocMaxY = y;
                    }
                }
                double sliderMidY = vrSlider.Y + vrSlider.Height * 0.5;
                double fillMidY = 0.5 * (vocMinY + vocMaxY);
                if (vocMaxY < vocMinY || Math.Abs(fillMidY - sliderMidY) > 1.2)
                    throw new InvalidOperationException($"VocalGain active track misaligned: fillY=[{vocMinY}..{vocMaxY}] mid={fillMidY:0.0} vs sliderMid={sliderMidY:0.0}");

                Save(edTrue, Path.Combine(outDir, "6-editor.png"));
                var full = RenderTrueAlpha(rootEl, 2);
                // Focus EditorTitleBox briefly so 7-topbar-editor-2x.png captures its crisp editing border!
                var titleBox = (TextBox)win.FindName("EditorTitleBox");
                titleBox.Focus();
                await Task.Delay(80);
                var fullTitleFocus = RenderTrueAlpha(rootEl, 2);
                Crop(fullTitleFocus, rootEl, topBar, Path.Combine(outDir, "7-topbar-editor-2x.png"));
                ed.Focus();
                var controls = (FrameworkElement)ed.FindName("ControlsPanel");
                Crop(full, rootEl, controls, Path.Combine(outDir, "11-mix-controls-2x.png"));

                // Also inspect Pitch Overlay on Editor timeline + expanded TuneDrawer at 2x magnification.
                var demoMidis = new float[(int)(ed.Session.Duration / 0.02) + 1];
                for (int i = 0; i < demoMidis.Length; i++)
                {
                    double t = i * 0.02;
                    if (t % 8.0 < 1.2) demoMidis[i] = 0;
                    else demoMidis[i] = (float)(64.0 + 4.0 * Math.Sin(t * 0.6) + 0.16 * Math.Sin(t * 32.0));
                }
                ed.SetPitchTrackForSnapshot(new VocalPitchTrack { Midi = demoMidis, MinMidi = 58, MaxMidi = 70, Channel = ed.Session.Edit.MicChannel });
                ed.SetPitchOverlay(true, save: false);
                ed.SetTuneDrawerOpen(true);
                await Task.Delay(200);
                var fullExpanded = RenderTrueAlpha(rootEl, 2);
                Save(RenderTrueAlpha(rootEl, 1), Path.Combine(outDir, "6b-editor-pitch-overlay.png"));
                Crop(fullExpanded, rootEl, tl, Path.Combine(outDir, "16-timeline-pitch-2x.png"));
                Crop(fullExpanded, rootEl, controls, Path.Combine(outDir, "11b-mix-tune-open-2x.png"));

                // Also inspect AI Backing Vocal Suppression drawer states (setup prompt & ready 0..100% slider) at 2x magnification.
                ed.SetTuneDrawerOpen(false);
                ed.SetBackingSepSetupForSnapshot();
                await Task.Delay(150);
                Crop(RenderTrueAlpha(rootEl, 2), rootEl, controls, Path.Combine(outDir, "11c-mix-backing-sep-setup-2x.png"));

                ed.SetBackingSepReadyForSnapshot(85, "Mel-RoFormer · GPU (DirectML)");
                await Task.Delay(150);
                var sepReadyFull = RenderTrueAlpha(rootEl, 2);
                // Invariant: BackingSepToggle must not collide with MixRightTools AND TuneToggle must never clip past ControlsPanel right edge!
                var sepToggleEl = (FrameworkElement)ed.FindName("BackingSepToggle");
                var rightToolsEl = (FrameworkElement)ed.FindName("MixRightTools");
                var tuneToggleEl = (FrameworkElement)ed.FindName("TuneToggle");
                var sepRect = sepToggleEl.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, sepToggleEl.ActualWidth, sepToggleEl.ActualHeight));
                var rightRect = rightToolsEl.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, rightToolsEl.ActualWidth, rightToolsEl.ActualHeight));
                var tuneRect = tuneToggleEl.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, tuneToggleEl.ActualWidth, tuneToggleEl.ActualHeight));
                var ctrlRect = controls.TransformToAncestor(rootEl).TransformBounds(new Rect(0, 0, controls.ActualWidth, controls.ActualHeight));
                if (sepRect.Right + 6 > rightRect.Left)
                    throw new InvalidOperationException($"BackingSepToggle collides with MixRightTools: sepRight={sepRect.Right:0.0} vs rightLeft={rightRect.Left:0.0}");
                if (tuneRect.Right > ctrlRect.Right + 0.5)
                    throw new InvalidOperationException($"TuneToggle clipped past right edge: tuneRight={tuneRect.Right:0.0} vs ctrlRight={ctrlRect.Right:0.0}");
                Crop(sepReadyFull, rootEl, controls, Path.Combine(outDir, "11d-mix-backing-sep-ready-2x.png"));
                ed.SetBackingSepDrawerOpen(false);

                // Inspect Acoustic Space Matching sub-row inside TuneDrawer (AI-cloned concert hall space + 85% blend) at 2x.
                ed.SetSpacePolishForSnapshot(AcousticSpaceProfile.ConcertHallPreset with { Source = "ai-clone", Rt60MidSec = 1.92, WetMix = 0.34 }, 85);
                await Task.Delay(150);
                var spaceModeBox = (FrameworkElement)ed.FindName("SpaceModeBox");
                if (spaceModeBox.ActualWidth < 112)
                    throw new InvalidOperationException($"SpaceModeBox too narrow for '自动匹配': {spaceModeBox.ActualWidth:0}px");
                Crop(RenderTrueAlpha(rootEl, 2), rootEl, controls, Path.Combine(outDir, "11e-mix-space-polish-2x.png"));
                ed.SetTuneDrawerOpen(false);

                // State 4b: Phase B Editor Offline Acoustic Mirror (bleed-cancelled spectrogram + Mel diff + 2D reference map).
                var capMirror = (VoiceQualityControl)win.FindName("VoiceQualityMirror");
                var edMirror = (VoiceQualityControl)ed.FindName("EditorQualityMirror");
                var edQualityBorder = (FrameworkElement)ed.FindName("EditorQualityBorder");
                edMirror.LoadSnapshotAnchors(capMirror.Anchors.ToList(), selectedId: capMirror.Anchors.FirstOrDefault()?.Id);

                // Synthesize a clean 36s vocal+bleed take matching the active selection [30.0..34.5] so Phase B renders real data!
                const int srOff = SessionAudio.Rate;
                int offN = srOff * 36;
                var offBack = new float[offN];
                var offMic = new float[offN];
                var rngOff = new Random(77);
                double lpOff = 0;
                for (int i = 0; i < offN; i++)
                {
                    double w = rngOff.NextDouble() * 2 - 1;
                    lpOff = lpOff * 0.55 + w * 0.45;
                    offBack[i] = (float)(0.18 * lpOff + 0.08 * w);
                    if (i >= 200) offMic[i] = 0.30f * offBack[i - 200] - 0.12f * offBack[Math.Max(0, i - 800)];
                }
                double[] edAmps = [0.95, 0.56, 0.34, 0.21, 0.14, 0.28, 0.36, 0.30, 0.20, 0.09];
                double phaseOff = 0;
                for (int i = srOff * 27; i < srOff * 35; i++)
                {
                    double t = i / (double)srOff;
                    double hz = t < 31.2 ? 392.0 : 415.3 * (1.0 + 0.012 * Math.Sin(2 * Math.PI * 5.4 * (t - 31.2)));
                    phaseOff += 2 * Math.PI * hz / srOff;
                    double s = 0;
                    for (int h = 0; h < edAmps.Length; h++)
                        s += edAmps[h] * Math.Sin(phaseOff * (h + 1) + h * 0.35);
                    offMic[i] += (float)(s * 0.16);
                }
                var offPitch = new float[36 * 50];
                for (int i = 27 * 50; i < 35 * 50; i++)
                    offPitch[i] = (i / 50.0) < 31.2 ? 67.0f : 68.05f;
                var offInspector = OfflineVoiceInspector.BuildFromAligned(
                    offMic, offBack, srOff, vocalPlacement: 0,
                    new VocalPitchTrack { Midi = offPitch, MinMidi = 60, MaxMidi = 74, Channel = MicChannel.Left });
                ed.SetInspectorForSnapshot(offInspector, open: true);
                edMirror.ViewMode = VoiceMirrorViewMode.Spectrogram;
                await Task.Delay(250);

                var edPhaseBTrue = RenderTrueAlpha(rootEl, 1);
                if (video.ActualHeight < 125)
                    throw new InvalidOperationException($"Editor Video squeezed too short with Phase B open: {video.ActualHeight:0}px");
                if (edQualityBorder.ActualHeight < 140)
                    throw new InvalidOperationException($"EditorQualityBorder too short: {edQualityBorder.ActualHeight:0}px");
                Save(edPhaseBTrue, Path.Combine(outDir, "6c-editor-quality.png"));
                Crop(RenderTrueAlpha(rootEl, 2), rootEl, edQualityBorder, Path.Combine(outDir, "19-editor-quality-2x.png"));

                edMirror.ViewMode = VoiceMirrorViewMode.Envelope;
                await Task.Delay(120);
                Crop(RenderTrueAlpha(rootEl, 2), rootEl, edQualityBorder, Path.Combine(outDir, "19b-editor-quality-envelope-2x.png"));
                ed.SetQualityMirror(false, save: false);
            }
        }

        // State 5: Settings dialog (main view with appearance color pickers + inline move confirmation overlay).
        var sw = new SettingsWindow(settings)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false,
        };
        sw.Show();
        await Task.Delay(300);
        Save(RenderOverSolid((FrameworkElement)sw.Content, 2), Path.Combine(outDir, "12-settings-main-2x.png"));
        await sw.ShowConfirmPreviewForSnapshotAsync("把现有的 3 遍录音（68 MB）一起移动到新位置？",
            "目标：D:\\VocalPractice\n「仅改位置」会把旧录音留在原处，不再显示在列表里。");
        await Task.Delay(150);
        Save(RenderOverSolid((FrameworkElement)sw.Content, 2), Path.Combine(outDir, "13-settings-confirm-2x.png"));
        sw.Close();

        // State 6: PhoneShare QR dialog + Library Cleanup dialog at 2x magnification.
        var dummyExport = Path.Combine(outDir, "アイドル Take2 1128-2120 视频.mp4");
        File.WriteAllBytes(dummyExport, new byte[4096]);
        var pw = new PhoneShareWindow(dummyExport)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false,
        };
        pw.Show();
        await Task.Delay(250);
        Save(RenderOverSolid((FrameworkElement)pw.Content, 2), Path.Combine(outDir, "17-phone-share-2x.png"));
        pw.Close();
        File.Delete(dummyExport);

        var cw = new CleanupWindow(settings.RecordingsDir, null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -30000, Top = -30000, ShowActivated = false,
        };
        cw.Show();
        await Task.Delay(250);
        Save(RenderOverSolid((FrameworkElement)cw.Content, 2), Path.Combine(outDir, "18-cleanup-dialog-2x.png"));
        cw.Close();

        win.Close();
        win = null;
        return 0;
        }
        finally
        {
            try { win?.Close(); } catch { }
            if (tempDemoRoot != null)
            {
                await Task.Delay(250);
                try { if (Directory.Exists(tempDemoRoot)) Directory.Delete(tempDemoRoot, recursive: true); } catch { }
            }
        }
    }

    private static RenderTargetBitmap RenderOverSolid(FrameworkElement el, double scale)
    {
        el.UpdateLayout();
        int pw = (int)Math.Ceiling(el.ActualWidth * scale), ph = (int)Math.Ceiling(el.ActualHeight * scale);
        var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = Application.Current.TryFindResource("SolidBackgroundFillColorBaseBrush") as Brush ?? Brushes.Black;
            dc.DrawRectangle(bg, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            var vb = new VisualBrush(el)
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, el.ActualWidth, el.ActualHeight),
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        }
        rtb.Render(dv);
        return rtb;
    }

    private static RenderTargetBitmap RenderOverChecker(FrameworkElement el, double scale)
    {
        el.UpdateLayout();
        int pw = (int)Math.Ceiling(el.ActualWidth * scale), ph = (int)Math.Ceiling(el.ActualHeight * scale);
        var rtb = new RenderTargetBitmap(pw, ph, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(MakeCheckerBrush(), null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
            var vb = new VisualBrush(el)
            {
                Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, el.ActualWidth, el.ActualHeight),
            };
            dc.DrawRectangle(vb, null, new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        }
        rtb.Render(dv);
        return rtb;
    }

    private static Brush MakeCheckerBrush()
    {
        var g = new DrawingGroup();
        using (var dc = g.Open())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x2A, 0x2D, 0x34)), null, new Rect(0, 0, 16, 16));
            var light = new SolidColorBrush(Color.FromRgb(0x32, 0x36, 0x3E));
            dc.DrawRectangle(light, null, new Rect(0, 0, 8, 8));
            dc.DrawRectangle(light, null, new Rect(8, 8, 8, 8));
        }
        return new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
    }

    private static void Save(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static void Crop(RenderTargetBitmap full, FrameworkElement root, FrameworkElement el, string path)
    {
        var r = el.TransformToAncestor(root).TransformBounds(new Rect(0, 0, el.ActualWidth, el.ActualHeight));
        double s = full.PixelWidth / root.ActualWidth;
        var px = new Int32Rect((int)(r.X * s), (int)(r.Y * s),
            (int)Math.Min(r.Width * s, full.PixelWidth - r.X * s), (int)Math.Min(r.Height * s, full.PixelHeight - r.Y * s));
        if (px.Width <= 0 || px.Height <= 0) return;
        Save(new CroppedBitmap(full, px), path);
    }
}
