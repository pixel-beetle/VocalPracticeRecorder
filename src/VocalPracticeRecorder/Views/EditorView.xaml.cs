using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using VocalPracticeRecorder.Core;
using VocalPracticeRecorder.Editing;

namespace VocalPracticeRecorder.Views;

public partial class EditorView : UserControl
{
    private readonly SessionInfo _s;
    private readonly SessionAudio _audio;
    private readonly AppSettings _settings;
    private readonly int _take;
    private readonly PlaybackEngine _engine;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _spaceRenderTimer;
    private readonly Stack<EditState> _undo = new();
    private bool _loading = true;
    private bool _videoPlaying;
    private int _syncCounter;
    private int _resyncCooldown;
    private long _lastJumps;
    private string? _lastExport;
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _isShutdown;
    private CancellationTokenSource? _exportCts;
    private CancellationTokenSource? _pitchCts;
    private CancellationTokenSource? _inspectCts;
    private CancellationTokenSource? _sepCts;
    private CancellationTokenSource? _spaceCts;
    private int _autoSpaceBusy;
    private BackingSeparationMeta? _backingSepMeta;
    private string? _snapshotSepMetaOverride;
    private VocalPitchTrack? _pitchTrack;
    private OfflineVoiceInspector? _inspector;
    private MicChannel _inspectorChannel;
    private double _inspectorOffsetMs;
    private bool _inspectorBuilding;
    private MicChannel _inspectorBuildChannel;
    private double _inspectorBuildOffsetMs;
    private bool _qualityOpen;
    private int _qualityTickCounter;

    /// <summary>Raised after edit/split/export changes are saved, so the library can refresh.</summary>
    public event Action<SessionInfo, bool>? SessionChanged;

    public SessionInfo Session => _s;

    public EditorView(SessionInfo s, SessionAudio audio, AppSettings settings, int takeNumber)
    {
        InitializeComponent();
        _s = s;
        _audio = audio;
        _settings = settings;
        _take = takeNumber;

        ChannelBox.SelectedIndex = (int)s.Edit.MicChannel;
        if (s.Mic.Channels < 2) ChannelBox.IsEnabled = false;
        VocalGain.Value = s.Edit.VocalGainDb;
        BackingGain.Value = s.Edit.BackingGainDb;
        BackingMute.IsChecked = s.Edit.BackingMuted;
        BackingSuppressSlider.Value = Math.Round(Math.Clamp(s.Edit.BackingVocalSuppress, 0, 1) * 100);
        _backingSepMeta = BackingSeparationCache.ReadMeta(s);
        PolishToggle.IsChecked = s.Edit.VocalPolish;
        SpaceModeBox.SelectedIndex = (int)s.Edit.SpaceMode;
        SpaceAmountSlider.Value = Math.Round(Math.Clamp(s.Edit.SpaceAmount, 0, 1) * 100);
        PitchOverlayToggle.IsChecked = settings.EditorPitchOverlay;
        Timeline.ShowPitchOverlay = settings.EditorPitchOverlay;
        EditorQualityMirror.ConfigurePersistence(settings.Persist);
        EditorQualityMirror.PromptRename = PromptVoiceAnchorName;
        EditorQualityMirror.SeekRequested += t => Seek(t);
        BurnPitchCheck.IsChecked = settings.ExportBurnPitch;
        ExportKindBox.SelectedIndex = settings.LastExportKind switch
        {
            ExportKind.MixAudio => 1,
            ExportKind.DryVocal => 2,
            _ => 0,
        };
        UpdateBurnPitchVisibility();
        var last = s.Exports.LastOrDefault();
        if (last != null && File.Exists(last.Path)) ShowExported(last.Path);

        Timeline.Load(s, new Peaks(audio.MicMono(s.Edit.MicChannel)), new Peaks(audio.BackingMono));
        StartPitchAnalysis(s.Edit.MicChannel);
        Timeline.SeekRequested += Seek;
        Timeline.EditStarting += BeginEdit;
        Timeline.TrimChanged += () => MarkDirty();
        Timeline.SelectionChanged += UpdateSelectionUi;
        Timeline.RestoreCutRequested += RestoreCut;

        _engine = new PlaybackEngine(s, audio);
        _engine.Ended += () => Dispatcher.BeginInvoke(OnEnded);
        if (_engine.OutputError != null) ExportText.Text = "⚠ 无法播放：" + _engine.OutputError;

        Video.MediaOpened += (_, _) =>
        {
            if (_isShutdown) return;
            Video.Position = TimeSpan.FromSeconds(Math.Clamp(_engine.IsPlaying ? _engine.Position : Timeline.Playhead, 0, _s.Duration));
            if (_videoPlaying) Video.Play();
            else Video.Pause();
        };
        Video.Source = new Uri(s.PathOf(s.Video.File));
        Video.Pause();

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, OnUiTick, Dispatcher);
        _uiTimer.Start();
        _saveTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(600), DispatcherPriority.Background, (_, _) => SaveNow(), Dispatcher);
        _saveTimer.Stop();
        _spaceRenderTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(90), DispatcherPriority.Background, (sender, _) =>
        {
            (sender as DispatcherTimer)?.Stop();
            if (_s.Edit.VocalPolish) _engine.PreparePolishAsync();
        }, Dispatcher);
        _spaceRenderTimer.Stop();

        Seek(s.Edit.TrimStart);
        SetQualityMirror(settings.EditorQualityOpen, save: false);
        UpdateTexts();
        RefreshSpaceUi();
        if (s.Edit.VocalPolish && s.Edit.SpaceMode == VocalSpaceMode.Auto && _audio.BackingSpace == null)
            EnsureAutoSpaceAnalyzedAsync();
        _loading = false;
        Loaded += (_, _) => Focus();
    }

    // ---------- Playback ----------

    private void Seek(double t)
    {
        t = Math.Clamp(t, 0, _s.Duration);
        if (_engine.IsPlaying) _engine.Play(t, _s.EffectiveTrimEnd);
        else _engine.Seek(t);
        Video.Position = TimeSpan.FromSeconds(t);
        Timeline.Playhead = t;
        TimeText.Text = Library.FormatTimecode(t);
        RefreshQualityMirror();
    }

    private void UpdatePlayGlyph(bool playing)
    {
        PlayGlyph.Data = System.Windows.Media.Geometry.Parse(playing
            ? "M3,2 H6.5 V14 H3 Z M9.5,2 H13 V14 H9.5 Z"
            : "M3,1.5 L13.5,8 L3,14.5 Z");
    }

    private void TogglePlay()
    {
        if (_engine.IsPlaying)
        {
            _engine.Pause();
            Video.Pause();
            _videoPlaying = false;
            Video.Position = TimeSpan.FromSeconds(_engine.Position);
            UpdatePlayGlyph(false);
            return;
        }
        double from = Timeline.Selection?.Start ?? Timeline.Playhead;
        if (from < _s.Edit.TrimStart || from >= _s.EffectiveTrimEnd - 0.05) from = _s.Edit.TrimStart;
        _engine.Play(from, _s.EffectiveTrimEnd);
        Video.Position = TimeSpan.FromSeconds(from);
        Video.Play();
        _videoPlaying = true;
        UpdatePlayGlyph(true);
    }

    private void OnEnded()
    {
        Video.Pause();
        _videoPlaying = false;
        UpdatePlayGlyph(false);
        Timeline.Playhead = _engine.Position;
    }

    private void OnUiTick(object? sender, EventArgs e)
    {
        if (!_engine.IsPlaying) return;
        double pos = _engine.Position;
        Timeline.Playhead = pos;
        Timeline.EnsureVisible(pos);
        TimeText.Text = Library.FormatTimecode(pos);
        if (_qualityOpen && ++_qualityTickCounter % 2 == 0)
            RefreshQualityMirror();
        long jumps = _engine.JumpCount;
        if (_resyncCooldown > 0) _resyncCooldown--;
        if (_videoPlaying && jumps != _lastJumps)
        {
            _lastJumps = jumps;
            Video.Position = TimeSpan.FromSeconds(pos);
            _resyncCooldown = 20;
        }
        else if (_videoPlaying && _resyncCooldown == 0 && ++_syncCounter % 18 == 0)
        {
            double drift = Video.Position.TotalSeconds - pos;
            if (Math.Abs(drift) > 0.22)
            {
                Video.Position = TimeSpan.FromSeconds(pos);
                _resyncCooldown = 36; // >=1.2s hysteresis prevents repeated H.264 GPU seek stutter
            }
        }
    }

    private void OnPlay(object sender, RoutedEventArgs e) { TogglePlay(); Focus(); }

    // ---------- Editing ----------

    private void BeginEdit()
    {
        _undo.Push(_s.Edit.Clone());
        if (_undo.Count > 200)
        {
            var keep = _undo.Take(100).Reverse().ToList();
            _undo.Clear();
            foreach (var k in keep) _undo.Push(k);
        }
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;
        _s.Edit = _undo.Pop();
        _loading = true;
        ChannelBox.SelectedIndex = (int)_s.Edit.MicChannel;
        VocalGain.Value = _s.Edit.VocalGainDb;
        BackingGain.Value = _s.Edit.BackingGainDb;
        BackingMute.IsChecked = _s.Edit.BackingMuted;
        BackingSuppressSlider.Value = Math.Round(Math.Clamp(_s.Edit.BackingVocalSuppress, 0, 1) * 100);
        PolishToggle.IsChecked = _s.Edit.VocalPolish;
        SpaceModeBox.SelectedIndex = (int)_s.Edit.SpaceMode;
        SpaceAmountSlider.Value = Math.Round(Math.Clamp(_s.Edit.SpaceAmount, 0, 1) * 100);
        if (_s.Edit.VocalPolish) _engine.PreparePolishAsync();
        _loading = false;
        RefreshSpaceUi();
        Timeline.SetVocalPeaks(new Peaks(_audio.MicMono(_s.Edit.MicChannel)));
        StartPitchAnalysis(_s.Edit.MicChannel);
        MarkDirty();
    }

    private void MarkDirty(bool timelineChanged = true)
    {
        UpdateTexts();
        if (timelineChanged)
        {
            _engine.RefreshSegments();
            Timeline.Refresh();
            if (_qualityOpen && NeedsInspectorRebuild())
                StartInspectorAnalysis();
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private bool NeedsInspectorRebuild()
    {
        var ch = _s.Edit.MicChannel;
        double off = _s.Edit.VocalOffsetMs;
        if (_inspectorBuilding && _inspectorBuildChannel == ch && Math.Abs(off - _inspectorBuildOffsetMs) <= 15.0)
            return false;
        return _inspector == null || _inspectorChannel != ch || Math.Abs(off - _inspectorOffsetMs) > 15.0;
    }

    private void SaveNow()
    {
        _saveTimer.Stop();
        try { _s.Save(); } catch (Exception ex) { Log.Error("save", ex); }
        SessionChanged?.Invoke(_s, false);
    }

    private void Nudge(double ms)
    {
        BeginEdit();
        _s.Edit.VocalOffsetMs = Math.Round(_s.Edit.VocalOffsetMs + ms);
        _s.Edit.AlignMode = AlignMode.Manual;
        if (!_s.Edit.AutoReliable)
        {
            _settings.RememberedOffsets[_s.DeviceComboKey] = _s.Edit.VocalOffsetMs;
            _settings.Save();
        }
        MarkDirty();
    }

    private void OnNudge(object sender, RoutedEventArgs e)
    {
        Nudge(double.Parse((string)((Button)sender).Tag));
        Focus();
    }

    private void OnAutoAlign(object sender, RoutedEventArgs e)
    {
        BeginEdit();
        var cal = _settings.CalibrationFor(_s.DeviceComboKey);
        var est = SessionPostProcessor.AutoAlign(_s, _audio, cal);
        Log.Info($"auto-align {_s.Id}: delay={est.DelaySeconds * 1000:0.0}ms strength={est.Confidence:0} bands={est.BandsAgreeing}/3 " +
                 $"reliable={est.IsReliable} mode={_s.Edit.AlignMode} prior={cal.MeasuredLatencyMs?.ToString("0.0") ?? "-"}");
        MarkDirty();
        Focus();
    }

    private void OnTrySuggestion(object sender, RoutedEventArgs e)
    {
        if (_s.Edit.AutoDelayMs is not { } d) return;
        BeginEdit();
        _s.Edit.VocalOffsetMs = Math.Round(-d);
        _s.Edit.AlignMode = AlignMode.Manual;
        MarkDirty();
        Focus();
    }

    private void SetIn()
    {
        BeginEdit();
        _s.Edit.TrimStart = Math.Min(Timeline.Playhead, _s.EffectiveTrimEnd - 0.5);
        if (_s.Edit.TrimStart < 0) _s.Edit.TrimStart = 0;
        MarkDirty();
    }

    private void SetOut()
    {
        BeginEdit();
        double end = Math.Max(Timeline.Playhead, _s.Edit.TrimStart + 0.5);
        _s.Edit.TrimEnd = end >= _s.Duration - 0.01 ? 0 : end;
        MarkDirty();
    }

    private void OnSetIn(object sender, RoutedEventArgs e) { SetIn(); Focus(); }
    private void OnSetOut(object sender, RoutedEventArgs e) { SetOut(); Focus(); }

    private void OnResetTrim(object sender, RoutedEventArgs e)
    {
        BeginEdit();
        _s.Edit.TrimStart = 0;
        _s.Edit.TrimEnd = 0;
        _s.Edit.Cuts = [];
        Timeline.Selection = null;
        Timeline.ZoomToFit();
        MarkDirty();
        Focus();
    }

    // ---------- Delete sections / split takes ----------

    private void UpdateSelectionUi()
    {
        DeleteSelButton.IsEnabled = Timeline.Selection != null;
        UpdateTexts();
        RefreshQualityMirror();
    }

    private void DeleteSelection()
    {
        if (Timeline.Selection is not { } sel || sel.Length <= 0) return;
        BeginEdit();
        _s.Edit.Cuts = EditTimeline.AddCut(_s.Edit.Cuts, sel, _s.Video.Fps);
        Timeline.Selection = null;
        Seek(sel.Start);
        MarkDirty();
    }

    private void RestoreCut(double t)
    {
        if (EditTimeline.CutAt(_s.Edit.Cuts, t) == null) return;
        BeginEdit();
        _s.Edit.Cuts = EditTimeline.RemoveCutAt(_s.Edit.Cuts, t);
        MarkDirty();
    }

    private void OnDeleteSelection(object sender, RoutedEventArgs e) { DeleteSelection(); Focus(); }

    private async void OnSplit(object sender, RoutedEventArgs e) { await SplitAsync(); Focus(); }

    private async Task SplitAsync()
    {
        if (_engine.IsPlaying) TogglePlay();
        SessionInfo second;
        try
        {
            second = _s.SplitAt(Timeline.Playhead);
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(Window.GetWindow(this), ex.Message, "无法拆分", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _undo.Clear();
        second.Save();
        _s.Save();
        await SessionPostProcessor.MakeThumbnailAsync(second);
        await SessionPostProcessor.MakeThumbnailAsync(_s);
        Log.Info($"split {_s.Id} at {second.Edit.TrimStart:0.00}s -> {second.Id}");
        Timeline.Refresh();
        UpdateTexts();
        SessionChanged?.Invoke(_s, true);
    }

    private void OnSliderDragStarted(object sender, DragStartedEventArgs e) => BeginEdit();

    private void OnGainChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _s.Edit.VocalGainDb = VocalGain.Value;
        _s.Edit.BackingGainDb = BackingGain.Value;
        MarkDirty(timelineChanged: false);
    }

    private void OnMuteChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        BeginEdit();
        _s.Edit.BackingMuted = BackingMute.IsChecked == true;
        MarkDirty();
    }

    // ---------- AI Backing Vocal Suppression ----------

    private void OnToggleBackingSep(object sender, RoutedEventArgs e)
    {
        bool wantOpen = BackingSepToggle.IsChecked == true;
        if (!wantOpen)
        {
            SetBackingSepDrawerOpen(false);
            Focus();
            return;
        }

        if (_sepCts != null || _audio.BackingInstStereo != null)
        {
            SetBackingSepDrawerOpen(true);
            Focus();
            return;
        }

        var modelId = _settings.SeparationModel;
        if (VocalModelStore.IsInstalled(modelId))
        {
            _ = RunBackingSeparationAsync(modelId);
        }
        else
        {
            ShowBackingSepSetup(modelId);
        }
        Focus();
    }

    internal void SetBackingSepDrawerOpen(bool open)
    {
        BackingSepToggle.IsChecked = open;
        BackingSepDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        if (open) RefreshBackingSepPanel();
        UpdateBackingSepToggleText();
    }

    private void ShowBackingSepSetup(VocalSeparationModelId modelId)
    {
        var spec = VocalModelCatalog.Get(modelId);
        BackingSepSetupText.Text = $"首次需下载 {spec.ShortLabel} 模型（{spec.SizeLabel}，仅下载一次）";
        SepSwitchLightButton.Visibility = modelId == VocalSeparationModelId.MelRoformer ? Visibility.Visible : Visibility.Collapsed;
        BackingSepSetupPanel.Visibility = Visibility.Visible;
        BackingSepBusyPanel.Visibility = Visibility.Collapsed;
        BackingSepReadyPanel.Visibility = Visibility.Collapsed;
        BackingSepToggle.IsChecked = true;
        BackingSepDrawer.Visibility = Visibility.Visible;
        UpdateBackingSepToggleText();
    }

    private void RefreshBackingSepPanel()
    {
        if (_sepCts != null)
        {
            BackingSepSetupPanel.Visibility = Visibility.Collapsed;
            BackingSepBusyPanel.Visibility = Visibility.Visible;
            BackingSepReadyPanel.Visibility = Visibility.Collapsed;
        }
        else if (_audio.BackingInstStereo != null || _snapshotSepMetaOverride != null)
        {
            BackingSepSetupPanel.Visibility = Visibility.Collapsed;
            BackingSepBusyPanel.Visibility = Visibility.Collapsed;
            BackingSepReadyPanel.Visibility = Visibility.Visible;
            int pct = (int)Math.Round(Math.Clamp(_s.Edit.BackingVocalSuppress, 0, 1) * 100);
            BackingSuppressText.Text = $"{pct}%";
            if (_snapshotSepMetaOverride != null)
            {
                BackingSepMetaText.Text = _snapshotSepMetaOverride;
            }
            else if (_backingSepMeta != null)
            {
                var spec = VocalModelCatalog.TryParseKey(_backingSepMeta.ModelKey);
                string modelLabel = spec?.ShortLabel ?? _backingSepMeta.ModelKey;
                string prov = string.IsNullOrEmpty(_backingSepMeta.ExecutionProvider) ? "" : $" · {_backingSepMeta.ExecutionProvider}";
                BackingSepMetaText.Text = $"{modelLabel}{prov}";
            }
            else
            {
                BackingSepMetaText.Text = "已分离";
            }
        }
        else
        {
            ShowBackingSepSetup(_settings.SeparationModel);
        }
    }

    private void UpdateBackingSepToggleText()
    {
        if (_sepCts != null)
        {
            BackingSepToggleText.Text = "消原唱…";
            return;
        }
        bool hasInst = _audio.BackingInstStereo != null || _snapshotSepMetaOverride != null;
        int pct = (int)Math.Round(Math.Clamp(_s.Edit.BackingVocalSuppress, 0, 1) * 100);
        BackingSepToggleText.Text = hasInst && pct > 0 ? $"消原唱 {pct}%" : "消原唱";
    }

    private void OnSepDownloadAndRun(object sender, RoutedEventArgs e)
    {
        _ = RunBackingSeparationAsync(_settings.SeparationModel);
        Focus();
    }

    private void OnSepSwitchToScnet(object sender, RoutedEventArgs e)
    {
        _settings.SeparationModel = VocalSeparationModelId.Scnet;
        _settings.Save();
        _ = RunBackingSeparationAsync(VocalSeparationModelId.Scnet);
        Focus();
    }

    private void OnSepDismissSetup(object sender, RoutedEventArgs e)
    {
        SetBackingSepDrawerOpen(false);
        Focus();
    }

    private void OnSepCancel(object sender, RoutedEventArgs e)
    {
        _sepCts?.Cancel();
        Focus();
    }

    private void OnSepRerun(object sender, RoutedEventArgs e)
    {
        var modelId = _settings.SeparationModel;
        if (VocalModelStore.IsInstalled(modelId))
            _ = RunBackingSeparationAsync(modelId);
        else
            ShowBackingSepSetup(modelId);
        Focus();
    }

    private void OnBackingSuppressChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _s.Edit.BackingVocalSuppress = Math.Clamp(BackingSuppressSlider.Value / 100.0, 0.0, 1.0);
        BackingSuppressText.Text = $"{Math.Round(BackingSuppressSlider.Value):0}%";
        UpdateBackingSepToggleText();
        MarkDirty(timelineChanged: false);
    }

    private async Task RunBackingSeparationAsync(VocalSeparationModelId modelId)
    {
        if (_sepCts != null) return;
        var spec = VocalModelCatalog.Get(modelId);
        _sepCts = new CancellationTokenSource();
        var ct = _sepCts.Token;

        BackingSepSetupPanel.Visibility = Visibility.Collapsed;
        BackingSepReadyPanel.Visibility = Visibility.Collapsed;
        BackingSepBusyPanel.Visibility = Visibility.Visible;
        BackingSepProgress.IsIndeterminate = false;
        BackingSepProgress.Value = 0;
        BackingSepBusyText.Text = $"准备 {spec.ShortLabel}…";
        BackingSepToggle.IsChecked = true;
        BackingSepDrawer.Visibility = Visibility.Visible;
        UpdateBackingSepToggleText();

        try
        {
            string modelPath;
            if (!VocalModelStore.IsInstalled(modelId))
            {
                var dlProgress = new Progress<ModelDownloadProgress>(p =>
                {
                    BackingSepProgress.Value = p.Fraction;
                    double doneMb = p.BytesReceived / (1024.0 * 1024.0);
                    double totalMb = Math.Max(doneMb, p.TotalBytes / (1024.0 * 1024.0));
                    BackingSepBusyText.Text = $"下载 {spec.ShortLabel} ({p.SourceLabel}) {doneMb:0.0} / {totalMb:0.0} MB…";
                });
                modelPath = await VocalModelStore.EnsureDownloadedAsync(modelId, dlProgress, ct);
            }
            else
            {
                modelPath = VocalModelStore.GetModelPath(modelId);
            }

            BackingSepProgress.Value = 0;
            BackingSepBusyText.Text = $"加载 {spec.ShortLabel} 模型…";
            var sepProgress = new Progress<SeparationProgress>(p =>
            {
                BackingSepProgress.Value = Math.Clamp(p.Fraction, 0, 1);
                string prov = string.IsNullOrEmpty(p.Provider) ? "" : $" · {p.Provider}";
                BackingSepBusyText.Text = $"{p.Stage}{prov}";
            });

            var res = await VocalSeparator.SeparateAsync(_audio.BackingStereo, SessionAudio.Rate, spec, modelPath, sepProgress, ct);
            ct.ThrowIfCancellationRequested();

            BackingSepBusyText.Text = "保存伴奏缓存…";
            BackingSepProgress.Value = 0.98;
            await BackingSeparationCache.SaveAsync(_s, res.InstrumentalStereo, SessionAudio.Rate, spec, res.ExecutionProvider, ct);

            _audio.BackingInstStereo = res.InstrumentalStereo;
            _backingSepMeta = BackingSeparationCache.ReadMeta(_s);
            Log.Info($"backing-sep {_s.Id}: model={spec.Key} provider={res.ExecutionProvider} elapsed={res.Elapsed.TotalSeconds:0.1}s");

            // If space polish is in Auto mode and not yet AI-cloned, bypass old disk cache and sharpen the DSP room estimate using the fresh isolated vocals!
            if (_s.Edit.VocalPolish && _s.Edit.SpaceMode == VocalSpaceMode.Auto && _audio.BackingSpace?.Source != "ai-clone")
            {
                _audio.BackingSpace = null;
                EnsureAutoSpaceAnalyzedAsync(bypassDiskCache: true);
            }

            // First time separation finishes with 0% suppression -> default to 100% so the user immediately hears the result.
            if (!BackingVocalBlender.IsActive(_s.Edit.BackingVocalSuppress))
            {
                BeginEdit();
                _loading = true;
                _s.Edit.BackingVocalSuppress = 1.0;
                BackingSuppressSlider.Value = 100;
                _loading = false;
                MarkDirty();
            }
        }
        catch (OperationCanceledException)
        {
            Log.Info($"backing-sep {_s.Id}: cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("backing-sep", ex);
            MessageBox.Show(Window.GetWindow(this), ex.Message, "消原唱失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _sepCts.Dispose();
            _sepCts = null;
            if (_audio.BackingInstStereo != null)
            {
                RefreshBackingSepPanel();
            }
            else
            {
                BackingSepDrawer.Visibility = Visibility.Collapsed;
                BackingSepToggle.IsChecked = false;
            }
            UpdateBackingSepToggleText();
        }
    }

    internal void SetBackingSepReadyForSnapshot(double suppressPercent = 85, string meta = "Mel-RoFormer · GPU (DirectML)")
    {
        _snapshotSepMetaOverride = meta;
        _loading = true;
        _s.Edit.BackingVocalSuppress = Math.Clamp(suppressPercent / 100.0, 0, 1);
        BackingSuppressSlider.Value = suppressPercent;
        _loading = false;
        SetBackingSepDrawerOpen(true);
    }

    internal void SetBackingSepSetupForSnapshot()
    {
        _snapshotSepMetaOverride = null;
        ShowBackingSepSetup(VocalSeparationModelId.MelRoformer);
    }

    private void OnChannelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ChannelBox.SelectedIndex < 0) return;
        BeginEdit();
        _s.Edit.MicChannel = (MicChannel)ChannelBox.SelectedIndex;
        Timeline.SetVocalPeaks(new Peaks(_audio.MicMono(_s.Edit.MicChannel)));
        if (_s.Edit.VocalPolish) _engine.PreparePolishAsync();
        StartPitchAnalysis(_s.Edit.MicChannel);
        if (_qualityOpen) StartInspectorAnalysis();
        MarkDirty();
    }

    private void OnTogglePolish(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        BeginEdit();
        _s.Edit.VocalPolish = PolishToggle.IsChecked == true;
        if (_s.Edit.VocalPolish)
        {
            if (_s.Edit.SpaceMode == VocalSpaceMode.Auto && _audio.BackingSpace == null)
                EnsureAutoSpaceAnalyzedAsync();
            else
                _engine.PreparePolishAsync();
        }
        RefreshSpaceUi();
        MarkDirty(timelineChanged: false);
        Focus();
    }

    // ---------- Acoustic Space Matching & Local AI Room Cloning ----------

    private void EnsureAutoSpaceAnalyzedAsync(bool bypassDiskCache = false)
    {
        if (_isShutdown) return;
        if (Interlocked.CompareExchange(ref _autoSpaceBusy, 1, 0) != 0) return;
        var ct = _shutdownCts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                if (ct.IsCancellationRequested) return;
                var profile = BackingSpaceAnalyzer.ResolveForSession(_s, _audio, VocalSpaceMode.Auto, _audio.BackingSpace, bypassDiskCache);
                if (ct.IsCancellationRequested) return;
                _audio.BackingSpace = profile;
                BackingSpaceCache.Save(_s, profile);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isShutdown || ct.IsCancellationRequested) return;
                    if (_s.Edit.VocalPolish) _engine.PreparePolishAsync();
                    RefreshSpaceUi();
                    UpdateTexts();
                });
            }
            catch (OperationCanceledException) { }
            finally
            {
                Interlocked.Exchange(ref _autoSpaceBusy, 0);
            }
        }, ct);
    }

    private void OnSpaceModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SpaceModeBox.SelectedIndex < 0) return;
        BeginEdit();
        _s.Edit.SpaceMode = (VocalSpaceMode)SpaceModeBox.SelectedIndex;
        if (_s.Edit.VocalPolish)
        {
            if (_s.Edit.SpaceMode == VocalSpaceMode.Auto && _audio.BackingSpace == null)
                EnsureAutoSpaceAnalyzedAsync();
            else
                _engine.PreparePolishAsync();
        }
        RefreshSpaceUi();
        MarkDirty(timelineChanged: false);
    }

    private void OnSpaceAmountChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _s.Edit.SpaceAmount = Math.Clamp(SpaceAmountSlider.Value / 100.0, 0.0, 1.0);
        SpaceAmountText.Text = $"{Math.Round(SpaceAmountSlider.Value):0}%";
        if (_s.Edit.VocalPolish)
        {
            _spaceRenderTimer.Stop();
            _spaceRenderTimer.Start();
        }
        MarkDirty(timelineChanged: false);
    }

    private void RefreshSpaceUi()
    {
        bool polishOn = _s.Edit.VocalPolish;
        SpaceRowBorder.Visibility = polishOn ? Visibility.Visible : Visibility.Collapsed;
        if (!polishOn) return;

        SpaceAmountText.Text = $"{Math.Round(Math.Clamp(_s.Edit.SpaceAmount, 0, 1) * 100):0}%";

        if (_spaceCts != null)
        {
            SpaceControlsPanel.Visibility = Visibility.Collapsed;
            SpaceSetupPanel.Visibility = Visibility.Collapsed;
            SpaceBusyPanel.Visibility = Visibility.Visible;
            return;
        }
        if (SpaceSetupPanel.Visibility == Visibility.Visible) return;

        SpaceControlsPanel.Visibility = Visibility.Visible;
        SpaceBusyPanel.Visibility = Visibility.Collapsed;

        bool isAuto = _s.Edit.SpaceMode == VocalSpaceMode.Auto;
        CloneSpaceButton.Visibility = isAuto ? Visibility.Visible : Visibility.Collapsed;

        AcousticSpaceProfile? profile = isAuto
            ? _audio.BackingSpace
            : AcousticSpaceProfile.FromPreset(_s.Edit.SpaceMode);

        if (profile != null)
        {
            SpaceSummaryText.Text = profile.CompactSummary;
            SpaceSummaryText.ToolTip =
                $"RT60 低/中/高：{profile.Rt60LowSec:0.0}s / {profile.Rt60MidSec:0.0}s / {profile.Rt60HighSec:0.0}s\n" +
                $"预延迟 {profile.PreDelayMs:0}ms · 湿声 {profile.WetMix * 100:0}% · 声场宽度 {profile.StereoWidth * 100:0}%";
            CloneSpaceButton.Content = profile.Source == "ai-clone" ? "重新克隆" : "AI 克隆空间";
        }
        else
        {
            SpaceSummaryText.Text = "分析伴奏空间中…";
            SpaceSummaryText.ToolTip = null;
            CloneSpaceButton.Content = "AI 克隆空间";
        }
    }

    private void OnCloneSpace(object sender, RoutedEventArgs e)
    {
        if (_spaceCts != null) return;
        bool needDereverb = !VocalModelStore.IsInstalled(VocalSeparationModelId.DereverbRoom);
        bool needSep = _audio.BackingInstStereo == null && !VocalModelStore.IsInstalled(_settings.SeparationModel);
        if (needDereverb || needSep)
        {
            var sepSpec = VocalModelCatalog.Get(_settings.SeparationModel);
            SpaceSetupText.Text = needSep && needDereverb
                ? $"首次 AI 克隆需下载 Dereverb-Room（58 MB）与 {sepSpec.ShortLabel}（{sepSpec.SizeLabel}）"
                : needDereverb
                    ? "首次 AI 克隆需下载 Dereverb-Room 模型（58 MB，仅下载一次）"
                    : $"首次提取原唱需下载 {sepSpec.ShortLabel} 模型（{sepSpec.SizeLabel}，仅下载一次）";
            SpaceControlsPanel.Visibility = Visibility.Collapsed;
            SpaceBusyPanel.Visibility = Visibility.Collapsed;
            SpaceSetupPanel.Visibility = Visibility.Visible;
        }
        else
        {
            _ = RunSpaceCloneAsync();
        }
        Focus();
    }

    private void OnSpaceConfirmDownload(object sender, RoutedEventArgs e)
    {
        SpaceSetupPanel.Visibility = Visibility.Collapsed;
        _ = RunSpaceCloneAsync();
        Focus();
    }

    private void OnSpaceDismissSetup(object sender, RoutedEventArgs e)
    {
        SpaceSetupPanel.Visibility = Visibility.Collapsed;
        RefreshSpaceUi();
        Focus();
    }

    private void OnSpaceCancelClone(object sender, RoutedEventArgs e)
    {
        _spaceCts?.Cancel();
        Focus();
    }

    private async Task RunSpaceCloneAsync()
    {
        if (_spaceCts != null) return;
        _spaceCts = new CancellationTokenSource();
        var ct = _spaceCts.Token;

        SpaceControlsPanel.Visibility = Visibility.Collapsed;
        SpaceSetupPanel.Visibility = Visibility.Collapsed;
        SpaceBusyPanel.Visibility = Visibility.Visible;
        SpaceBusyProgress.Value = 0;
        SpaceBusyText.Text = "准备 AI 空间克隆…";

        try
        {
            var prog = new Progress<SpaceCloneProgress>(p =>
            {
                SpaceBusyProgress.Value = Math.Clamp(p.Fraction, 0, 1);
                SpaceBusyText.Text = string.IsNullOrEmpty(p.Detail) ? p.Stage : $"{p.Stage} · {p.Detail}";
            });

            var res = await BackingSpaceAnalyzer.CloneVenueSpaceAsync(_s, _audio, _settings.SeparationModel, prog, ct);
            ct.ThrowIfCancellationRequested();

            _audio.BackingSpace = res.Profile;
            Log.Info($"space-clone {_s.Id}: ai={res.UsedAiClone} {res.Profile.CompactSummary} (rt={res.Profile.Rt60MidSec:0.2}s wet={res.Profile.WetMix:0.2})");
            if (_s.Edit.VocalPolish)
                _engine.PreparePolishAsync(force: true);
            UpdateTexts();
        }
        catch (OperationCanceledException)
        {
            Log.Info($"space-clone {_s.Id}: cancelled");
        }
        catch (Exception ex)
        {
            Log.Error("space-clone", ex);
            MessageBox.Show(Window.GetWindow(this), ex.Message, "AI 克隆空间失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _spaceCts.Dispose();
            _spaceCts = null;
            SpaceSetupPanel.Visibility = Visibility.Collapsed;
            RefreshSpaceUi();
        }
    }

    internal void SetSpacePolishForSnapshot(AcousticSpaceProfile profile, double amountPercent = 85)
    {
        _audio.BackingSpace = profile;
        _loading = true;
        _s.Edit.VocalPolish = true;
        _s.Edit.SpaceMode = VocalSpaceMode.Auto;
        _s.Edit.SpaceAmount = Math.Clamp(amountPercent / 100.0, 0, 1);
        PolishToggle.IsChecked = true;
        SpaceModeBox.SelectedIndex = 0;
        SpaceAmountSlider.Value = amountPercent;
        _loading = false;
        SetTuneDrawerOpen(true);
        RefreshSpaceUi();
        UpdateTexts();
    }

    private void OnTogglePitchOverlay(object sender, RoutedEventArgs e)
    {
        SetPitchOverlay(PitchOverlayToggle.IsChecked == true, save: true);
        Focus();
    }

    internal void SetPitchOverlay(bool open, bool save = true)
    {
        PitchOverlayToggle.IsChecked = open;
        Timeline.ShowPitchOverlay = open;
        if (save)
        {
            _settings.EditorPitchOverlay = open;
            _settings.Save();
        }
    }

    internal void SetPitchTrackForSnapshot(VocalPitchTrack track)
    {
        _pitchTrack = track;
        Timeline.SetVocalPitch(track);
    }

    internal void SetInspectorForSnapshot(OfflineVoiceInspector inspector, bool open = true)
    {
        _inspector = inspector;
        _inspectorChannel = _s.Edit.MicChannel;
        _inspectorOffsetMs = _s.Edit.VocalOffsetMs;
        SetQualityMirror(open, save: false, skipRebuild: true);
        RefreshQualityMirror();
    }

    private void OnToggleQualityMirror(object sender, RoutedEventArgs e)
    {
        SetQualityMirror(QualityMirrorToggle.IsChecked == true, save: true);
        Focus();
    }

    internal void SetQualityMirror(bool open, bool save = true, bool skipRebuild = false)
    {
        _qualityOpen = open;
        QualityMirrorToggle.IsChecked = open;
        EditorQualityBorder.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        QualityRow.Height = open ? new GridLength(154) : new GridLength(0);
        TimelineRow.Height = open ? new GridLength(146) : new GridLength(162);
        if (save)
        {
            _settings.EditorQualityOpen = open;
            _settings.Save();
        }
        if (open)
        {
            if (!skipRebuild && NeedsInspectorRebuild())
                StartInspectorAnalysis();
            else
                RefreshQualityMirror();
        }
        else
        {
            _inspectCts?.Cancel();
            _inspectorBuilding = false;
        }
    }

    private void StartInspectorAnalysis()
    {
        if (_isShutdown) return;
        _inspectCts?.Cancel();
        _inspectCts?.Dispose();
        _inspectCts = new CancellationTokenSource();
        var ct = _inspectCts.Token;
        var ch = _s.Edit.MicChannel;
        double offsetMs = _s.Edit.VocalOffsetMs;
        var pitchTrack = _pitchTrack;
        _inspectorBuilding = true;
        _inspectorBuildChannel = ch;
        _inspectorBuildOffsetMs = offsetMs;
        EditorQualityMirror.SetOfflineBusy("去串音中…");
        _ = Task.Run(() =>
        {
            try
            {
                var insp = OfflineVoiceInspector.Build(_s, _audio, ch, pitchTrack, ct);
                if (ct.IsCancellationRequested || _isShutdown) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || _isShutdown || !_qualityOpen || _s.Edit.MicChannel != ch) return;
                    _inspectorBuilding = false;
                    _inspector = insp;
                    _inspectorChannel = ch;
                    _inspectorOffsetMs = offsetMs;
                    RefreshQualityMirror();
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log.Error("offline-voice-inspect", ex);
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isShutdown) return;
                    _inspectorBuilding = false;
                    EditorQualityMirror.SetOfflineBusy(null);
                });
            }
        }, ct);
    }

    private void RefreshQualityMirror()
    {
        if (!_qualityOpen || _inspector == null) return;
        var frame = _inspector.Inspect(Timeline.Playhead, Timeline.Selection);
        EditorQualityMirror.UpdateOffline(frame, _inspector.BleedCancelled, _inspector.EstimatedBleedAttenuationDb);
    }

    private string? PromptVoiceAnchorName(string current, string title)
    {
        var owner = Window.GetWindow(this);
        bool prevTopmost = owner?.Topmost ?? false;
        if (owner != null) owner.Topmost = false;
        try
        {
            var dlg = new RenameDialog(current, groupCount: 1, title: title) { Owner = owner };
            return dlg.ShowDialog() == true ? dlg.Value : null;
        }
        finally
        {
            if (owner != null) owner.Topmost = prevTopmost;
        }
    }

    private void StartPitchAnalysis(MicChannel ch)
    {
        _pitchCts?.Cancel();
        _pitchCts?.Dispose();
        _pitchCts = new CancellationTokenSource();
        var ct = _pitchCts.Token;
        var mono = _audio.MicMono(ch);
        _ = Task.Run(() =>
        {
            try
            {
                var track = VocalPitchTrack.LoadOrAnalyze(_s, mono, SessionAudio.Rate, ch, ct);
                if (ct.IsCancellationRequested) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ct.IsCancellationRequested || _s.Edit.MicChannel != ch) return;
                    _pitchTrack = track;
                    Timeline.SetVocalPitch(track);
                    if (_inspector != null)
                    {
                        _inspector.AttachPitchTrack(track);
                        RefreshQualityMirror();
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Error("pitch-analyze", ex); }
        }, ct);
    }

    private void OnExportKindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateBurnPitchVisibility();
    }

    private void OnBurnPitchChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.ExportBurnPitch = BurnPitchCheck.IsChecked == true;
        _settings.Save();
    }

    private void UpdateBurnPitchVisibility()
    {
        if (BurnPitchCheck == null) return;
        BurnPitchCheck.Visibility = SelectedKind == ExportKind.MixVideo ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnToggleTune(object sender, RoutedEventArgs e)
    {
        SetTuneDrawerOpen(TuneToggle.IsChecked == true);
        Focus();
    }

    internal void SetTuneDrawerOpen(bool open)
    {
        TuneToggle.IsChecked = open;
        TuneDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        TuneChevron.Data = System.Windows.Media.Geometry.Parse(open ? "M1,4.5 L4,1.5 L7,4.5" : "M1,1.5 L4,4.5 L7,1.5");
    }

    private void UpdateTexts()
    {
        var e = _s.Edit;
        OffsetText.Text = $"{e.VocalOffsetMs:+0;−0;0} ms";
        VocalGainText.Text = $"{e.VocalGainDb:+0;−0;0}dB";
        BackingGainText.Text = $"{e.BackingGainDb:+0;−0;0}dB";
        BackingGain.IsEnabled = !e.BackingMuted;
        BackingGain.Opacity = e.BackingMuted ? 0.35 : 1.0;
        BackingMuteGlyph.Data = System.Windows.Media.Geometry.Parse(e.BackingMuted
            ? "M2,6 H5 L9,2.5 V13.5 L5,10 H2 Z M11,5.5 L15,10.5 M15,5.5 L11,10.5"
            : "M2,6 H5 L9,2.5 V13.5 L5,10 H2 Z M11.2,5.3 A3.5,3.5 0 0 1 11.2,10.7");
        BackingMute.Foreground = e.BackingMuted
            ? (System.Windows.Media.Brush)FindResource("RecordBrush")
            : (System.Windows.Media.Brush)FindResource("TextFillColorPrimaryBrush");
        BackingSepToggle.IsEnabled = !e.BackingMuted;
        BackingSepToggle.Opacity = e.BackingMuted ? 0.35 : 1.0;
        BackingSuppressSlider.IsEnabled = !e.BackingMuted;
        UpdateBackingSepToggleText();
        if (BackingSepDrawer.Visibility == Visibility.Visible && BackingSepReadyPanel.Visibility == Visibility.Visible)
            BackingSuppressText.Text = $"{Math.Round(Math.Clamp(e.BackingVocalSuppress, 0, 1) * 100):0}%";

        double len = EditTimeline.OutputDuration(_s);
        var parts = new List<string> { $"/ {Library.FormatDuration(len)}" };
        if (e.Cuts.Count > 0) parts.Add($"删 {e.Cuts.Count} 段");
        if (Timeline.Selection is { } r) parts.Add($"选 {r.Length:0.0}s");
        TrimText.Text = string.Join(" · ", parts);
        TrimText.ToolTip = $"{Library.FormatTimecode(e.TrimStart)} → {Library.FormatTimecode(_s.EffectiveTrimEnd)}";

        (string label, string tip) = e.AlignMode switch
        {
            AlignMode.Auto => ("✓ 自动对齐", "从麦克风伴奏回声自动测得"),
            AlignMode.Remembered => ("沿用上次", "沿用同设备手动调好的偏移"),
            AlignMode.Calibrated => ("设备延迟", "按外放录音测得的设备延迟对齐"),
            AlignMode.Manual => ("手动", e.AutoReliable ? $"自动检测值 {-(e.AutoDelayMs ?? 0):+0;−0;0} ms" : "已为当前设备记住"),
            _ => ("", ""),
        };
        AlignBadge.Text = label;
        AlignBadge.ToolTip = string.IsNullOrEmpty(tip) ? null : tip;
        AlignBadge.Visibility = string.IsNullOrEmpty(label) ? Visibility.Collapsed : Visibility.Visible;
        TuneSummaryText.Text = e.VocalPolish ? "人声设置 · 润色" : "人声设置";
        string alignDetail = string.IsNullOrEmpty(label) ? $"{e.VocalOffsetMs:+0;−0;0} ms" : $"{e.VocalOffsetMs:+0;−0;0} ms（{label}）";
        TuneToggle.ToolTip = $"人声对齐 {alignDetail}、轻润色与输入通道（键盘 ← → ±10ms，Shift ±50ms）";

        bool suggest = !e.AutoReliable && e.AutoDelayMs is { } ad && Math.Abs(e.VocalOffsetMs + Math.Round(ad)) > 1 && Math.Abs(ad) >= 5;
        SuggestButton.Visibility = suggest ? Visibility.Visible : Visibility.Collapsed;
        if (suggest) SuggestButton.Content = $"试用 {-e.AutoDelayMs!.Value:+0;−0;0}ms";
    }

    // ---------- Export ----------

    private ExportKind SelectedKind => ExportKindBox.SelectedIndex switch
    {
        1 => ExportKind.MixAudio,
        2 => ExportKind.DryVocal,
        _ => ExportKind.MixVideo,
    };

    private async void OnExport(object sender, RoutedEventArgs e) => await ExportAsync();

    private async Task ExportAsync()
    {
        if (_exportCts != null) return;
        if (_engine.IsPlaying) TogglePlay();
        SaveNow();
        var kind = SelectedKind;
        _settings.LastExportKind = kind;
        _settings.Save();
        Directory.CreateDirectory(_settings.ExportsDir);
        var path = Path.Combine(_settings.ExportsDir, ExportBuilder.DefaultFileName(_s, _take, kind));
        double length = Math.Max(0.1, EditTimeline.OutputDuration(_s));

        ExportButton.IsEnabled = false;
        ExportProgress.Visibility = Visibility.Visible;
        ExportProgress.Value = 0;
        ExportText.Text = "导出中…";
        _exportCts = new CancellationTokenSource();
        string? tempPolishWav = null;
        try
        {
            var ct = _exportCts.Token;
            if (_s.Edit.VocalPolish)
            {
                ExportText.Text = "空间润色渲染中…";
                tempPolishWav = Path.Combine(Path.GetTempPath(), $"vpr-polish-{Guid.NewGuid():N}.wav");
                var mono = _audio.MicMono(_s.Edit.MicChannel);
                var mode = _s.Edit.SpaceMode;
                double amt = Math.Clamp(_s.Edit.SpaceAmount, 0, 1);
                await Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    var profile = BackingSpaceAnalyzer.ResolveForSession(_s, _audio, mode, _audio.BackingSpace);
                    if (mode == VocalSpaceMode.Auto && _audio.BackingSpace == null) _audio.BackingSpace = profile;
                    ct.ThrowIfCancellationRequested();
                    var rendered = kind == ExportKind.DryVocal
                        ? VocalPolish.ProcessMono(mono, SessionAudio.Rate, profile, amt, ct)
                        : VocalPolish.ProcessStereo(mono, SessionAudio.Rate, profile, amt, ct);
                    ct.ThrowIfCancellationRequested();
                    VocalPolish.WriteWavFloat32(tempPolishWav, rendered, SessionAudio.Rate, kind == ExportKind.DryVocal ? 1 : 2);
                }, ct);
            }

            PitchStripRenderer? stripRenderer = null;
            PitchStripSpec? stripSpec = null;
            if (kind == ExportKind.MixVideo && BurnPitchCheck.IsChecked == true)
            {
                ExportText.Text = "分析音高曲线…";
                var track = _pitchTrack;
                if (track == null || track.Channel != _s.Edit.MicChannel)
                {
                    var mono = _audio.MicMono(_s.Edit.MicChannel);
                    track = await Task.Run(() => VocalPitchTrack.LoadOrAnalyze(_s, mono, SessionAudio.Rate, _s.Edit.MicChannel, ct), ct);
                    _pitchTrack = track;
                    Timeline.SetVocalPitch(track);
                }
                int vw = Math.Max(64, _s.Video.Width & ~1);
                int vh = Math.Max(64, _s.Video.Height & ~1);
                int stripH = PitchStripRenderer.StripHeightFor(vh);
                stripRenderer = new PitchStripRenderer(_s, track, vw, stripH);
                stripSpec = new PitchStripSpec(stripRenderer.Width, stripRenderer.Height, stripRenderer.Fps);
            }

            ExportText.Text = "导出中…";
            string? backingInstPath = BackingSeparationCache.HasValidCache(_s) ? BackingSeparationCache.AudioPath(_s) : null;
            var args = ExportBuilder.BuildArgs(_s, kind, path, _settings.Export, tempPolishWav, stripSpec, backingInstPath);
            Log.Info("export: " + string.Join(" ", args));
            Func<Stream, CancellationToken, Task>? feedStdin = stripRenderer == null
                ? null
                : async (stdin, token) =>
                {
                    for (int f = 0; f < stripRenderer.TotalFrames; f++)
                    {
                        token.ThrowIfCancellationRequested();
                        var raw = stripRenderer.RenderFrame(f);
                        await stdin.WriteAsync(raw, 0, raw.Length, token).ConfigureAwait(false);
                    }
                };
            await Task.Run(() => Ffmpeg.RunAsync(args,
                sec => Dispatcher.BeginInvoke(() => ExportProgress.Value = Math.Clamp(sec / length, 0, 1)), ct, feedStdin));
            _s.Exports.Add(new ExportRecord { Path = path, Kind = kind, At = DateTime.Now });
            _s.Save();
            ShowExported(path);
            SessionChanged?.Invoke(_s, false);
        }
        catch (Exception ex)
        {
            Log.Error("export", ex);
            ExportText.Text = "失败：" + ex.Message.Split('\n')[0];
            MessageBox.Show(Window.GetWindow(this), ex.Message, "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            if (tempPolishWav != null) try { File.Delete(tempPolishWav); } catch { }
            ExportButton.IsEnabled = true;
            ExportProgress.Visibility = Visibility.Collapsed;
            _exportCts.Dispose();
            _exportCts = null;
        }
    }

    private void ShowExported(string path)
    {
        _lastExport = path;
        double mb = new FileInfo(path).Length / 1024.0 / 1024.0;
        ExportText.Text = $"✓ {mb:0.0} MB · {Path.GetFileName(path)}";
        ExportText.ToolTip = path;
        RevealButton.IsEnabled = true;
        CopyButton.IsEnabled = true;
        SharePhoneButton.IsEnabled = true;
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        Process.Start("explorer.exe", $"/select,\"{_lastExport}\"");
    }

    private void OnCopyFile(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        Clipboard.SetFileDropList(new StringCollection { _lastExport });
        ExportText.Text = "✓ 已复制";
    }

    private void OnSharePhone(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null || !File.Exists(_lastExport)) return;
        var owner = Window.GetWindow(this);
        bool prevTopmost = owner?.Topmost ?? false;
        if (owner != null) owner.Topmost = false;
        try
        {
            var dlg = new PhoneShareWindow(_lastExport) { Owner = owner };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            Log.Error("phone-share", ex);
            MessageBox.Show(owner, "无法启动局域网传输：" + ex.Message, "传手机失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            if (owner != null) owner.Topmost = prevTopmost;
        }
    }

    // ---------- Keyboard ----------

    public bool HandleKey(KeyEventArgs e)
    {
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); return true;
            case Key.Left: Nudge(shift ? -50 : -10); return true;
            case Key.Right: Nudge(shift ? 50 : 10); return true;
            case Key.I: SetIn(); return true;
            case Key.O: SetOut(); return true;
            case Key.Home: Seek(_s.Edit.TrimStart); return true;
            case Key.End: Seek(Math.Max(_s.Edit.TrimStart, _s.EffectiveTrimEnd - 3)); return true;
            case Key.Z when ctrl: Undo(); return true;
            case Key.E when ctrl: _ = ExportAsync(); return true;
            case Key.Delete or Key.Back: DeleteSelection(); return true;
            case Key.Escape when Timeline.Selection != null: Timeline.Selection = null; return true;
            case Key.S when !ctrl: _ = SplitAsync(); return true;
        }
        return false;
    }

    public void Shutdown()
    {
        _isShutdown = true;
        _shutdownCts.Cancel();
        _uiTimer.Stop();
        _spaceRenderTimer.Stop();
        if (_saveTimer.IsEnabled) SaveNow();
        _exportCts?.Cancel();
        _pitchCts?.Cancel();
        _inspectCts?.Cancel();
        _sepCts?.Cancel();
        _spaceCts?.Cancel();
        _engine.Dispose();
        Video.Stop();
        Video.Close();
        Video.Source = null;
        _shutdownCts.Dispose();
    }
}
