using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KHvision.App.ViewModels;
using KHvision.Core.Captions;
using KHvision.Core.Localization;
using KHvision.Core.Models;
using KHvision.Core.Updates;
using KHvision.Engine.Captions;

namespace KHvision.App.Views;

/// <summary>
/// Finestra centralizzata Impostazioni di Sistema con 6 tab (Video, Audio, KH Timer, Web Remote &amp; Tally, Captions, Generale &amp; Scorciatoie).
/// Traccia HasUnsavedChanges per rendere trasparente il salvataggio tramite EnqueueSave e applica le preferenze live.
/// </summary>
public partial class SettingsWindow : Window
{
    public const int CaptionsTabIndex = 4;

    private readonly MainWindowViewModel? _viewModel;
    private readonly List<MonitorOption> _monitorOptions = [];
    private readonly List<MonitorOption> _stageMonitorOptions = [];
    private readonly List<AudioDeviceOption> _masterDeviceOptions = [];
    private readonly List<AudioDeviceOption> _cueDeviceOptions = [];
    private readonly List<AudioDeviceOption> _captionCaptureDeviceOptions = [];
    private readonly List<CaptionOperatingModeOption> _captionOperatingModeOptions = [];
    private readonly List<CaptionLanguageOption> _captionLanguageOptions = [];
    private readonly List<CaptionInferenceModeOption> _captionInferenceModeOptions = [];
    private readonly List<CaptionPositionOption> _captionPositionOptions = [];
    private readonly ObservableCollection<CaptionModelRowViewModel> _captionModelRows = [];

    private int _selectedFps = 50;
    private string _selectedCanvasPreset = AppSettings.Canvas1080p;
    private double _selectedLimiterDb = -1.0;
    private int _selectedDskFadeMs = 350;
    private int _selectedPipFadeMs = 300;
    private int _selectedPipBorderPx = 2;
    private string _selectedCaptionModelId = CaptionModelCatalog.DefaultModelId;
    private CaptionAudioSourceMode _selectedCaptionAudioMode = CaptionAudioSourceMode.DedicatedInputDevice;
    private string? _pendingCaptionCaptureDeviceId;

    private bool _suppressWebRemoteCallbacks;
    private bool _suppressDirtyTracking;
    private bool _hasUnsavedChanges;
    private SettingsFormSnapshot? _savedSnapshot;
    private CancellationTokenSource? _bgRefreshCts;
    private CancellationTokenSource? _captionModelOpCts;
    private bool _isCaptionModelOpRunning;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(MainWindowViewModel viewModel, int initialTabIndex = 0) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        // Caricamento istantaneo usando esclusivamente gli elenchi già in cache (zero chiamate WASAPI/I/O bloccanti)
        LoadFromViewModel(viewModel);
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        Opened += OnSettingsWindowOpened;
        Closed += OnSettingsWindowClosed;
        SelectTab(Math.Clamp(initialTabIndex, 0, 5));
    }

    private void OnSettingsWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        // Aggiorna in background i dispositivi audio WASAPI (output + capture per Captions) senza bloccare la UI
        _bgRefreshCts?.Cancel();
        _bgRefreshCts?.Dispose();
        _bgRefreshCts = new CancellationTokenSource();
        _ = RefreshAudioDeviceCombosInBackgroundAsync(_bgRefreshCts.Token, announceInFooter: false);
        _ = RefreshCaptionCaptureDevicesInBackgroundAsync(_bgRefreshCts.Token, announceInFooter: false);
    }

    private void OnSettingsWindowClosed(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;

        _bgRefreshCts?.Cancel();
        _bgRefreshCts?.Dispose();
        _bgRefreshCts = null;

        _captionModelOpCts?.Cancel();
        _captionModelOpCts?.Dispose();
        _captionModelOpCts = null;
    }

    private void OnLanguageChanged(object? sender, string languageCode)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshDynamicLocalizedTexts();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshDynamicLocalizedTexts, DispatcherPriority.Normal);
        }
    }

    private void RefreshDynamicLocalizedTexts()
    {
        if (_viewModel is null)
        {
            return;
        }

        string? selectedMasterId = (DefaultMasterDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId;
        string? selectedCueId = (DefaultCueDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId;
        string? selectedLiveMon = (PreferredMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;
        string? selectedStageMon = (StageMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;
        string selectedCaptionLang = (CaptionSourceLanguageCombo.SelectedItem as CaptionLanguageOption)?.Code
            ?? CaptionLanguageHelper.AutoLanguage;
        CaptionOperatingMode selectedCaptionOperatingMode = GetSelectedCaptionOperatingMode();
        CaptionInferenceMode selectedCaptionInferenceMode = (CaptionInferenceModeCombo.SelectedItem as CaptionInferenceModeOption)?.Mode
            ?? CaptionInferenceMode.AutoGpuFallbackCpu;
        CaptionPositionPreset selectedCaptionPos = (CaptionPositionPresetCombo.SelectedItem as CaptionPositionOption)?.Preset
            ?? CaptionPositionPreset.AutoAvoidLowerThird;
        string? selectedCaptionCaptureId = (CaptionDedicatedDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId
            ?? _pendingCaptionCaptureDeviceId;

        _suppressDirtyTracking = true;
        try
        {
            PopulateMonitorCombos(_viewModel, selectedLiveMon, selectedStageMon);
            PopulateAudioDeviceCombos(_viewModel, selectedMasterId, selectedCueId);
            PopulateCaptionOperatingModeCombo(selectedCaptionOperatingMode);
            PopulateCaptionLanguageCombo(selectedCaptionLang);
            PopulateCaptionInferenceModeCombo(selectedCaptionInferenceMode);
            PopulateCaptionPositionCombo(selectedCaptionPos);
            RefreshCaptionCaptureComboLabels(selectedCaptionCaptureId);
            foreach (CaptionModelRowViewModel row in _captionModelRows)
            {
                row.RefreshLocalizedTexts();
            }
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        if (RefreshAudioDevicesBtn is not null && RefreshAudioDevicesBtn.IsEnabled)
        {
            RefreshAudioDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshDevices");
        }

        if (RefreshCaptionCaptureDevicesBtn is not null && RefreshCaptionCaptureDevicesBtn.IsEnabled)
        {
            RefreshCaptionCaptureDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshDevices");
        }

        if (CheckUpdatesNowBtn is not null && CheckUpdatesNowBtn.IsEnabled)
        {
            CheckUpdatesNowBtn.Content = LocalizationService.Instance.Get("Settings_General_CheckUpdatesNow");
        }

        if (SaveSettingsBtn is not null)
        {
            SaveSettingsBtn.Content = _hasUnsavedChanges
                ? LocalizationService.Instance.Get("Common_SaveSettings")
                : LocalizationService.Instance.Get("Common_Saved");
        }
    }

    private async Task RefreshAudioDeviceCombosInBackgroundAsync(CancellationToken ct, bool announceInFooter)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            await _viewModel.RefreshAudioDevicesInBackgroundAsync(ct);
            if (ct.IsCancellationRequested || !IsVisible)
            {
                return;
            }

            string? selectedMasterId = (DefaultMasterDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId;
            string? selectedCueId = (DefaultCueDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId;

            _suppressDirtyTracking = true;
            try
            {
                PopulateAudioDeviceCombos(_viewModel, selectedMasterId, selectedCueId);
            }
            finally
            {
                _suppressDirtyTracking = false;
            }

            if (announceInFooter)
            {
                SetFooterFeedback(
                    LocalizationService.Instance.Format("Settings_Footer_WasapiRefreshed", _masterDeviceOptions.Count - 1),
                    isAccent: false);
            }
        }
        finally
        {
            if (RefreshAudioDevicesBtn is not null)
            {
                RefreshAudioDevicesBtn.IsEnabled = true;
                RefreshAudioDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshDevices");
            }
        }
    }

    private void PopulateAudioDeviceCombos(MainWindowViewModel vm, string? selectedMasterId, string? selectedCueId)
    {
        var masterOptions = new List<AudioDeviceOption> { new(null, LocalizationService.Instance.Get("Settings_Option_WindowsDefault")) };
        foreach (AudioDeviceInfo d in vm.MasterAudioDevices)
        {
            if (d.IsDisabled) continue;
            masterOptions.Add(new AudioDeviceOption(d.Id, d.DisplayLabel));
        }

        _masterDeviceOptions.Clear();
        _masterDeviceOptions.AddRange(masterOptions);
        DefaultMasterDeviceCombo.ItemsSource = null;
        DefaultMasterDeviceCombo.ItemsSource = _masterDeviceOptions;
        DefaultMasterDeviceCombo.SelectedItem = _masterDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, selectedMasterId, StringComparison.OrdinalIgnoreCase))
            ?? _masterDeviceOptions[0];

        var cueOptions = new List<AudioDeviceOption> { new(null, LocalizationService.Instance.Get("Settings_Option_DisabledOff")) };
        foreach (AudioDeviceInfo d in vm.CueAudioDevices)
        {
            if (d.IsDisabled) continue;
            cueOptions.Add(new AudioDeviceOption(d.Id, d.DisplayLabel));
        }

        _cueDeviceOptions.Clear();
        _cueDeviceOptions.AddRange(cueOptions);
        DefaultCueDeviceCombo.ItemsSource = null;
        DefaultCueDeviceCombo.ItemsSource = _cueDeviceOptions;
        DefaultCueDeviceCombo.SelectedItem = _cueDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, selectedCueId, StringComparison.OrdinalIgnoreCase))
            ?? _cueDeviceOptions[0];
    }

    private void PopulateMonitorCombos(MainWindowViewModel vm, string? preferredLiveName, string? preferredStageName)
    {
        _monitorOptions.Clear();
        _monitorOptions.Add(new MonitorOption(null, LocalizationService.Instance.Get("Settings_Option_AutoSecondaryMonitor")));
        foreach (MonitorInfo m in vm.AvailableMonitors)
        {
            _monitorOptions.Add(new MonitorOption(m.DeviceName, m.DisplayLabel));
        }

        if (!string.IsNullOrWhiteSpace(preferredLiveName) &&
            !_monitorOptions.Any(o => string.Equals(o.DeviceName, preferredLiveName, StringComparison.OrdinalIgnoreCase)))
        {
            _monitorOptions.Add(new MonitorOption(
                preferredLiveName,
                LocalizationService.Instance.Format("Settings_Option_MonitorDisconnected", preferredLiveName)));
        }

        PreferredMonitorCombo.ItemsSource = null;
        PreferredMonitorCombo.ItemsSource = _monitorOptions;
        PreferredMonitorCombo.SelectedItem = _monitorOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceName, preferredLiveName, StringComparison.OrdinalIgnoreCase))
            ?? _monitorOptions[0];

        _stageMonitorOptions.Clear();
        _stageMonitorOptions.Add(new MonitorOption(null, LocalizationService.Instance.Get("Settings_Option_AutoFreeMonitor")));
        foreach (MonitorInfo m in vm.AvailableMonitors)
        {
            _stageMonitorOptions.Add(new MonitorOption(m.DeviceName, m.DisplayLabel));
        }

        if (!string.IsNullOrWhiteSpace(preferredStageName) &&
            !_stageMonitorOptions.Any(o => string.Equals(o.DeviceName, preferredStageName, StringComparison.OrdinalIgnoreCase)))
        {
            _stageMonitorOptions.Add(new MonitorOption(
                preferredStageName,
                LocalizationService.Instance.Format("Settings_Option_MonitorDisconnected", preferredStageName)));
        }

        StageMonitorCombo.ItemsSource = null;
        StageMonitorCombo.ItemsSource = _stageMonitorOptions;
        StageMonitorCombo.SelectedItem = _stageMonitorOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceName, preferredStageName, StringComparison.OrdinalIgnoreCase))
            ?? _stageMonitorOptions[0];

        UpdateMonitorConflictNotice();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.WebRemoteEnabled) or
            nameof(MainWindowViewModel.WebRemotePort) or
            nameof(MainWindowViewModel.WebRemoteAllowCommands) or
            nameof(MainWindowViewModel.WebRemoteIncludePipInTally) or
            nameof(MainWindowViewModel.IsWebRemoteRunning) or
            nameof(MainWindowViewModel.CanControlWebRemote))
        {
            SyncWebRemoteControlsFromViewModel();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.IsCaptionPipelineRunning) or
                 nameof(MainWindowViewModel.CaptionActiveRunningModelId))
        {
            RefreshCaptionModelsState();
        }
    }

    private void LoadFromViewModel(MainWindowViewModel vm)
    {
        _suppressDirtyTracking = true;
        try
        {
            AppSettings settings = vm.GetCurrentAppSettings();

            // Tab 1: Video
            _selectedFps = settings.Video.TargetFps == 60 ? 60 : 50;
            _selectedCanvasPreset = settings.Video.CanvasPreset;
            EscClosesOutputCheckBox.IsChecked = settings.Video.EscClosesOutput;

            PopulateMonitorCombos(vm, settings.Video.PreferredMonitorName, settings.StageMonitor.PreferredMonitorName);

            // Grafica & Transizioni (DSK / PiP)
            _selectedDskFadeMs = vm.DskFadeDurationMs is 200 or 350 or 600 ? vm.DskFadeDurationMs : 350;
            _selectedPipFadeMs = vm.PipFadeDurationMs is 200 or 300 or 500 ? vm.PipFadeDurationMs : 300;
            _selectedPipBorderPx = vm.PipBorderThicknessPx > 0 ? 2 : 0;

            StageShowClockCheckBox.IsChecked = settings.StageMonitor.ShowClock;
            StageShowKhTimerCheckBox.IsChecked = settings.StageMonitor.ShowKhTimer;
            StageShowProgramPreviewCheckBox.IsChecked = settings.StageMonitor.ShowProgramPreview;
            StageShowPartTitleCheckBox.IsChecked = settings.StageMonitor.ShowPartTitle;
            StageClock24hCheckBox.IsChecked = settings.StageMonitor.ClockFormat24h;

            UpdateVideoSelectionStyles();
            UpdateGraphicsSelectionStyles();

            // Tab 2: Audio
            _selectedLimiterDb = AppSettings.NormalizeLimiterCeilingDb(settings.Audio.LimiterCeilingDb);
            DefaultAfvCheckBox.IsChecked = settings.Audio.DefaultAfvEnabled;
            PopulateAudioDeviceCombos(vm, settings.Audio.DefaultMasterDeviceId, settings.Audio.DefaultCueDeviceId);
            UpdateLimiterSelectionStyles();

            // Tab 3: KH Timer (PIN mai precompilato o letto da disco)
            KhTimerUrlTextBox.Text = string.IsNullOrWhiteSpace(vm.KhTimerServerUrl)
                ? settings.KhTimer.ServerUrl
                : vm.KhTimerServerUrl;
            KhTimerPinTextBox.Text = string.Empty;
            ShowKhTimerOnProgramSwitch.IsChecked = vm.ShowKhTimerOnProgram;

            // Tab 4: Web Remote & Tally
            SyncWebRemoteControlsFromViewModel();

            // Tab 5: Captions / Sottotitoli
            LoadCaptionsSettingsToForm(settings.Captions);

            // Tab 6: Generale, Lingua & Aggiornamenti
            LanguageCombo.ItemsSource = SupportedLanguages.All;
            LanguageCombo.SelectedItem = SupportedLanguages.GetOption(settings.UiLanguage);
            CheckUpdatesOnStartupSwitch.IsChecked = settings.CheckUpdatesOnStartup;
            IncludeBetaUpdatesSwitch.IsChecked = settings.IncludeBetaUpdates;
            ConfirmOnCloseCheckBox.IsChecked = settings.General.ConfirmOnCloseIfDirty;
            DefaultProjectsFolderTextBox.Text = settings.General.DefaultProjectsFolder ?? string.Empty;

            _savedSnapshot = CaptureFormSnapshot();
            SetHasUnsavedChanges(false, updateFooter: true);
        }
        finally
        {
            _suppressDirtyTracking = false;
        }
    }

    private void SyncWebRemoteControlsFromViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }

        _suppressWebRemoteCallbacks = true;
        try
        {
            WebRemoteEnableSwitch.IsChecked = _viewModel.WebRemoteEnabled;
            WebRemotePortTextBox.Text = _viewModel.WebRemotePort.ToString();
            WebRemoteAllowCommandsCheckBox.IsChecked = _viewModel.WebRemoteAllowCommands;
            WebRemoteIncludePipCheckBox.IsChecked = _viewModel.WebRemoteIncludePipInTally;

            // Disabilita visivamente le opzioni secondarie quando il server è SPENTO
            bool isRunning = _viewModel.IsWebRemoteRunning;
            WebRemoteSecondaryOptionsPanel.IsEnabled = isRunning && _viewModel.CanControlWebRemote;
            WebRemoteSecondaryOptionsPanel.Opacity = isRunning ? 1.0 : 0.45;
        }
        finally
        {
            _suppressWebRemoteCallbacks = false;
        }
    }

    private SettingsFormSnapshot CaptureFormSnapshot() => new(
        Fps: _selectedFps,
        CanvasPreset: _selectedCanvasPreset,
        PreferredMonitorName: (PreferredMonitorCombo.SelectedItem as MonitorOption)?.DeviceName,
        EscClosesOutput: EscClosesOutputCheckBox.IsChecked == true,
        DskFadeMs: _selectedDskFadeMs,
        PipFadeMs: _selectedPipFadeMs,
        PipBorderPx: _selectedPipBorderPx,
        StageMonitorName: (StageMonitorCombo.SelectedItem as MonitorOption)?.DeviceName,
        StageShowClock: StageShowClockCheckBox.IsChecked == true,
        StageShowKhTimer: StageShowKhTimerCheckBox.IsChecked == true,
        StageShowProgramPreview: StageShowProgramPreviewCheckBox.IsChecked == true,
        StageShowPartTitle: StageShowPartTitleCheckBox.IsChecked == true,
        StageClock24h: StageClock24hCheckBox.IsChecked == true,
        MasterAudioDeviceId: (DefaultMasterDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId,
        CueAudioDeviceId: (DefaultCueDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId,
        LimiterDb: _selectedLimiterDb,
        DefaultAfv: DefaultAfvCheckBox.IsChecked == true,
        KhTimerUrl: StripPairingTokenForStorage(KhTimerUrlTextBox.Text?.Trim() ?? string.Empty),
        ShowKhTimerOnProgram: ShowKhTimerOnProgramSwitch.IsChecked == true,
        ConfirmOnClose: ConfirmOnCloseCheckBox.IsChecked == true,
        DefaultProjectsFolder: (DefaultProjectsFolderTextBox.Text ?? string.Empty).Trim(),
        CheckUpdatesOnStartup: CheckUpdatesOnStartupSwitch.IsChecked == true,
        IncludeBetaUpdates: IncludeBetaUpdatesSwitch.IsChecked == true,
        UiLanguage: SupportedLanguages.Normalize((LanguageCombo.SelectedItem as LanguageOption)?.Code),
        CaptionModelId: _selectedCaptionModelId,
        CaptionOperatingMode: GetSelectedCaptionOperatingMode(),
        CaptionAudioMode: _selectedCaptionAudioMode,
        CaptionDedicatedDeviceId: GetSelectedCaptionCaptureDeviceId(),
        CaptionSourceLanguage: (CaptionSourceLanguageCombo.SelectedItem as CaptionLanguageOption)?.Code ?? CaptionLanguageHelper.AutoLanguage,
        CaptionInferenceMode: (CaptionInferenceModeCombo.SelectedItem as CaptionInferenceModeOption)?.Mode ?? CaptionInferenceMode.AutoGpuFallbackCpu,
        CaptionTranslateToEnglish: CaptionTranslateToEnglishCheckBox.IsChecked == true,
        CaptionCpuThreads: GetCaptionCpuThreadsValue(),
        CaptionPositionPreset: (CaptionPositionPresetCombo.SelectedItem as CaptionPositionOption)?.Preset ?? CaptionPositionPreset.AutoAvoidLowerThird,
        CaptionFontScale: Math.Round(CaptionFontScaleSlider.Value, 2),
        CaptionBgOpacity: Math.Round(CaptionBgOpacitySlider.Value, 2),
        CaptionMaxLines: GetCaptionMaxLinesValue(),
        CaptionMaxCharsPerLine: GetCaptionMaxCharsValue(),
        CaptionAutoClearSec: Math.Round(GetCaptionAutoClearSecValue(), 1),
        CaptionShowOnStage: CaptionShowOnStageCheckBox.IsChecked == true,
        CaptionHallucinationPhrasesNormalized: NormalizeHallucinationPhrasesKey(CaptionHallucinationPhrasesTextBox.Text));

    private void EvaluateUnsavedChanges()
    {
        if (_suppressDirtyTracking || _savedSnapshot is null)
        {
            return;
        }

        bool dirty = !CaptureFormSnapshot().Equals(_savedSnapshot);
        SetHasUnsavedChanges(dirty, updateFooter: true);
    }

    private void SetHasUnsavedChanges(bool dirty, bool updateFooter)
    {
        _hasUnsavedChanges = dirty;

        if (SaveSettingsBtn is not null)
        {
            SaveSettingsBtn.IsEnabled = dirty;
            SaveSettingsBtn.Content = dirty
                ? LocalizationService.Instance.Get("Common_SaveSettings")
                : LocalizationService.Instance.Get("Common_Saved");
            SaveSettingsBtn.Classes.Set("bc-btn-confirm", dirty);
            SaveSettingsBtn.Classes.Set("bc-btn", !dirty);
        }

        if (updateFooter)
        {
            if (dirty)
            {
                FooterInfoText.Text = LocalizationService.Instance.Get("Settings_Footer_PendingChanges");
                FooterInfoText.Foreground = new SolidColorBrush(Color.Parse("#F59E0B"));
            }
            else
            {
                FooterInfoText.Text = LocalizationService.Instance.Get("Settings_Footer_AllSaved");
                FooterInfoText.Foreground = new SolidColorBrush(Color.Parse("#8E95A2"));
            }
        }
    }

    private void SetFooterFeedback(string message, bool isAccent)
    {
        FooterInfoText.Text = message;
        FooterInfoText.Foreground = new SolidColorBrush(Color.Parse(isAccent ? "#22C55E" : "#8E95A2"));
    }

    private void OnFormControlChanged(object? sender, RoutedEventArgs e) => EvaluateUnsavedChanges();
    private void OnFormSelectionChanged(object? sender, SelectionChangedEventArgs e) => EvaluateUnsavedChanges();
    private void OnFormTextChanged(object? sender, TextChangedEventArgs e) => EvaluateUnsavedChanges();

    private void SelectTab(int index)
    {
        VideoTabPanel.IsVisible = index == 0;
        AudioTabPanel.IsVisible = index == 1;
        KhTimerTabPanel.IsVisible = index == 2;
        WebRemoteTabPanel.IsVisible = index == 3;
        CaptionsTabPanel.IsVisible = index == 4;
        GeneralTabPanel.IsVisible = index == 5;

        TabVideoBtn.Classes.Set("selected", index == 0);
        TabAudioBtn.Classes.Set("selected", index == 1);
        TabKhTimerBtn.Classes.Set("selected", index == 2);
        TabWebRemoteBtn.Classes.Set("selected", index == 3);
        TabCaptionsBtn.Classes.Set("selected", index == 4);
        TabGeneralBtn.Classes.Set("selected", index == 5);
    }

    private void OnSelectTabVideo(object? sender, RoutedEventArgs e) => SelectTab(0);
    private void OnSelectTabAudio(object? sender, RoutedEventArgs e) => SelectTab(1);
    private void OnSelectTabKhTimer(object? sender, RoutedEventArgs e) => SelectTab(2);
    private void OnSelectTabWebRemote(object? sender, RoutedEventArgs e) => SelectTab(3);
    private void OnSelectTabCaptions(object? sender, RoutedEventArgs e) => SelectTab(4);
    private void OnSelectTabGeneral(object? sender, RoutedEventArgs e) => SelectTab(5);

    private void OnSelectFps50(object? sender, RoutedEventArgs e)
    {
        _selectedFps = 50;
        UpdateVideoSelectionStyles();
        EvaluateUnsavedChanges();
    }

    private void OnSelectFps60(object? sender, RoutedEventArgs e)
    {
        _selectedFps = 60;
        UpdateVideoSelectionStyles();
        EvaluateUnsavedChanges();
    }

    private void OnSelectCanvas1080(object? sender, RoutedEventArgs e)
    {
        _selectedCanvasPreset = AppSettings.Canvas1080p;
        UpdateVideoSelectionStyles();
        EvaluateUnsavedChanges();
    }

    private void OnSelectCanvas720(object? sender, RoutedEventArgs e)
    {
        _selectedCanvasPreset = AppSettings.Canvas720p;
        UpdateVideoSelectionStyles();
        EvaluateUnsavedChanges();
    }

    private void OnRefreshMonitorsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        string? currentLive = (PreferredMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;
        string? currentStage = (StageMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;

        _viewModel.RefreshMonitorsCommand.Execute(null);

        _suppressDirtyTracking = true;
        try
        {
            PopulateMonitorCombos(_viewModel, currentLive, currentStage);
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        SetFooterFeedback(
            LocalizationService.Instance.Format("Settings_Footer_DisplaysRefreshed", _viewModel.AvailableMonitors.Count),
            isAccent: false);
    }

    private void OnIdentifyMonitorsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.AvailableMonitors.Count == 0)
        {
            SetFooterFeedback(LocalizationService.Instance.Get("Settings_Footer_NoMonitorsToIdentify"), isAccent: false);
            return;
        }

        foreach (MonitorInfo monitor in _viewModel.AvailableMonitors)
        {
            var overlay = new MonitorIdentifyOverlayWindow(monitor);
            overlay.Show();
        }

        SetFooterFeedback(
            LocalizationService.Instance.Format("Settings_Footer_MonitorsIdentified", _viewModel.AvailableMonitors.Count),
            isAccent: true);
    }

    private void OnSelectDskFade200(object? sender, RoutedEventArgs e) { _selectedDskFadeMs = 200; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectDskFade350(object? sender, RoutedEventArgs e) { _selectedDskFadeMs = 350; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectDskFade600(object? sender, RoutedEventArgs e) { _selectedDskFadeMs = 600; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }

    private void OnSelectPipFade200(object? sender, RoutedEventArgs e) { _selectedPipFadeMs = 200; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectPipFade300(object? sender, RoutedEventArgs e) { _selectedPipFadeMs = 300; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectPipFade500(object? sender, RoutedEventArgs e) { _selectedPipFadeMs = 500; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }

    private void OnSelectPipBorder0(object? sender, RoutedEventArgs e) { _selectedPipBorderPx = 0; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectPipBorder2(object? sender, RoutedEventArgs e) { _selectedPipBorderPx = 2; UpdateGraphicsSelectionStyles(); EvaluateUnsavedChanges(); }

    private void UpdateGraphicsSelectionStyles()
    {
        DskFade200Btn.Classes.Set("selected", _selectedDskFadeMs == 200);
        DskFade350Btn.Classes.Set("selected", _selectedDskFadeMs == 350);
        DskFade600Btn.Classes.Set("selected", _selectedDskFadeMs == 600);

        PipFade200Btn.Classes.Set("selected", _selectedPipFadeMs == 200);
        PipFade300Btn.Classes.Set("selected", _selectedPipFadeMs == 300);
        PipFade500Btn.Classes.Set("selected", _selectedPipFadeMs == 500);

        PipBorder0Btn.Classes.Set("selected", _selectedPipBorderPx == 0);
        PipBorder2Btn.Classes.Set("selected", _selectedPipBorderPx > 0);
    }

    private void OnMonitorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateMonitorConflictNotice();
        EvaluateUnsavedChanges();
    }

    private void UpdateMonitorConflictNotice()
    {
        if (StageMonitorConflictNotice is null)
        {
            return;
        }

        string? liveDev = (PreferredMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;
        string? stageDev = (StageMonitorCombo.SelectedItem as MonitorOption)?.DeviceName;
        StageMonitorConflictNotice.IsVisible =
            !string.IsNullOrWhiteSpace(liveDev) &&
            !string.IsNullOrWhiteSpace(stageDev) &&
            string.Equals(liveDev, stageDev, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateVideoSelectionStyles()
    {
        Fps50Btn.Classes.Set("selected", _selectedFps == 50);
        Fps60Btn.Classes.Set("selected", _selectedFps == 60);
        Canvas1080Btn.Classes.Set("selected", string.Equals(_selectedCanvasPreset, AppSettings.Canvas1080p, StringComparison.OrdinalIgnoreCase));
        Canvas720Btn.Classes.Set("selected", string.Equals(_selectedCanvasPreset, AppSettings.Canvas720p, StringComparison.OrdinalIgnoreCase));

        bool restartNeeded = _viewModel is not null &&
            !string.Equals(_selectedCanvasPreset, _viewModel.StartupCanvasPreset, StringComparison.OrdinalIgnoreCase);
        CanvasRestartNotice.IsVisible = restartNeeded;
    }

    private void OnRefreshAudioDevicesClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        RefreshAudioDevicesBtn.IsEnabled = false;
        RefreshAudioDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshingDevices");

        _bgRefreshCts?.Cancel();
        _bgRefreshCts?.Dispose();
        _bgRefreshCts = new CancellationTokenSource();
        _ = RefreshAudioDeviceCombosInBackgroundAsync(_bgRefreshCts.Token, announceInFooter: true);
    }

    private void OnSelectLim05(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -0.5; UpdateLimiterSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectLim10(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -1.0; UpdateLimiterSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectLim20(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -2.0; UpdateLimiterSelectionStyles(); EvaluateUnsavedChanges(); }
    private void OnSelectLim30(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -3.0; UpdateLimiterSelectionStyles(); EvaluateUnsavedChanges(); }

    private void UpdateLimiterSelectionStyles()
    {
        Lim05Btn.Classes.Set("selected", Math.Abs(_selectedLimiterDb - (-0.5)) < 0.05);
        Lim10Btn.Classes.Set("selected", Math.Abs(_selectedLimiterDb - (-1.0)) < 0.05);
        Lim20Btn.Classes.Set("selected", Math.Abs(_selectedLimiterDb - (-2.0)) < 0.05);
        Lim30Btn.Classes.Set("selected", Math.Abs(_selectedLimiterDb - (-3.0)) < 0.05);
    }

    private async void OnKhTimerConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        string url = KhTimerUrlTextBox.Text?.Trim() ?? string.Empty;
        string pin = KhTimerPinTextBox.Text ?? string.Empty;
        SetFooterFeedback(LocalizationService.Instance.Get("Settings_Footer_KhTimerConnecting"), isAccent: false);

        KhTimerConnectResult res = await _viewModel.ConnectKhTimerAsync(url, pin);
        KhTimerPinTextBox.Text = string.Empty; // Azzera subito il campo PIN dalla UI

        if (!string.IsNullOrWhiteSpace(res.NormalizedServerUrl))
        {
            _suppressDirtyTracking = true;
            try
            {
                KhTimerUrlTextBox.Text = res.NormalizedServerUrl;
            }
            finally
            {
                _suppressDirtyTracking = false;
            }
        }

        SetFooterFeedback(
            res.Success
                ? LocalizationService.Instance.Format("Settings_Footer_KhTimerConnected", res.NormalizedServerUrl ?? string.Empty)
                : LocalizationService.Instance.Format("Settings_Footer_KhTimerError", res.Message ?? string.Empty),
            isAccent: res.Success);
    }

    private async void OnKhTimerDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        await _viewModel.DisconnectKhTimerAsync();
        SetFooterFeedback(LocalizationService.Instance.Get("Settings_Footer_KhTimerDisconnected"), isAccent: false);
    }

    private async void OnWebRemoteEnableChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressWebRemoteCallbacks || _viewModel is null)
        {
            return;
        }

        ApplyWebRemotePortIfValid();
        bool enable = WebRemoteEnableSwitch.IsChecked == true;
        SetFooterFeedback(
            enable
                ? LocalizationService.Instance.Get("Settings_Footer_WebRemoteStarting")
                : LocalizationService.Instance.Get("Settings_Footer_WebRemoteStopping"),
            isAccent: false);
        await _viewModel.SetWebRemoteEnabledAsync(enable);
        SyncWebRemoteControlsFromViewModel();
        SetFooterFeedback(
            _viewModel.IsWebRemoteRunning
                ? LocalizationService.Instance.Format("Settings_Footer_WebRemoteActive", _viewModel.WebRemoteListenUrl)
                : (_viewModel.HasWebRemoteError ? _viewModel.WebRemoteErrorMessage : LocalizationService.Instance.Get("Settings_Footer_WebRemoteStopped")),
            isAccent: _viewModel.IsWebRemoteRunning);
    }

    private void OnWebRemotePortLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_suppressWebRemoteCallbacks || _viewModel is null)
        {
            return;
        }

        ApplyWebRemotePortIfValid();
    }

    private void ApplyWebRemotePortIfValid()
    {
        if (_viewModel is null || _viewModel.IsWebRemoteRunning)
        {
            return;
        }

        if (int.TryParse(WebRemotePortTextBox.Text?.Trim(), out int port) &&
            port is >= WebRemoteSettings.MinPort and <= WebRemoteSettings.MaxPort)
        {
            if (port != _viewModel.WebRemotePort)
            {
                _viewModel.SetWebRemotePort(port);
                SetFooterFeedback(LocalizationService.Instance.Format("Settings_Footer_WebRemotePortSet", port), isAccent: false);
            }
        }
        else
        {
            WebRemotePortTextBox.Text = _viewModel.WebRemotePort.ToString();
            SetFooterFeedback(
                LocalizationService.Instance.Format("Settings_Footer_WebRemotePortInvalid", WebRemoteSettings.MinPort, WebRemoteSettings.MaxPort),
                isAccent: false);
        }
    }

    private void OnWebRemoteAllowCommandsChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressWebRemoteCallbacks || _viewModel is null)
        {
            return;
        }

        bool allow = WebRemoteAllowCommandsCheckBox.IsChecked == true;
        _viewModel.SetWebRemoteAllowCommands(allow);
        SyncWebRemoteControlsFromViewModel();
        SetFooterFeedback(
            allow
                ? LocalizationService.Instance.Get("Settings_Footer_WebRemoteCommandsOn")
                : LocalizationService.Instance.Get("Settings_Footer_WebRemoteCommandsOff"),
            isAccent: false);
    }

    private void OnWebRemoteIncludePipChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressWebRemoteCallbacks || _viewModel is null)
        {
            return;
        }

        _viewModel.SetWebRemoteIncludePipInTally(WebRemoteIncludePipCheckBox.IsChecked == true);
        SyncWebRemoteControlsFromViewModel();
    }

    private async void OnWebRemoteCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || string.IsNullOrWhiteSpace(_viewModel.WebRemoteListenUrl))
        {
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(_viewModel.WebRemoteListenUrl);
            SetFooterFeedback(LocalizationService.Instance.Get("Settings_Footer_WebRemoteUrlCopied"), isAccent: true);
        }
    }

    private async void OnCheckUpdatesNowClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        CheckUpdatesNowBtn.IsEnabled = false;
        CheckUpdatesNowBtn.Content = LocalizationService.Instance.Get("Settings_General_CheckingUpdates");
        SetFooterFeedback(LocalizationService.Instance.Get("Settings_Footer_CheckingUpdates"), isAccent: false);

        try
        {
            bool includeBeta = IncludeBetaUpdatesSwitch.IsChecked == true;
            UpdateCheckResult? result = await _viewModel.CheckForUpdatesAsync(
                isManual: true,
                includeBetaOverride: includeBeta,
                ct: _bgRefreshCts?.Token ?? default);

            if (!IsVisible || result is null)
            {
                return;
            }

            if (!result.Succeeded)
            {
                SetFooterFeedback(
                    result.ErrorMessage ?? LocalizationService.Instance.Get("Settings_Footer_UpdateCheckFailed"),
                    isAccent: false);
                return;
            }

            if (result.IsUpdateAvailable)
            {
                SetFooterFeedback(
                    result.IsMandatoryUpdate
                        ? LocalizationService.Instance.Format("Settings_Footer_MandatoryUpdate", result.TargetVersion?.ToString() ?? string.Empty)
                        : LocalizationService.Instance.Format("Settings_Footer_OptionalUpdate", result.TargetVersion?.ToString() ?? string.Empty),
                    isAccent: !result.IsMandatoryUpdate);

                await ShowUpdateDialogFromSettingsAsync(result);
            }
            else
            {
                SetFooterFeedback(
                    LocalizationService.Instance.Format("Settings_Footer_UpToDate", _viewModel.AppVersionBadge),
                    isAccent: true);
            }
        }
        finally
        {
            if (CheckUpdatesNowBtn is not null)
            {
                CheckUpdatesNowBtn.IsEnabled = true;
                CheckUpdatesNowBtn.Content = LocalizationService.Instance.Get("Settings_General_CheckUpdatesNow");
            }
        }
    }

    private async void OnOpenUpdateDetailsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel?.LatestUpdateResult is null || !_viewModel.LatestUpdateResult.IsUpdateAvailable)
        {
            return;
        }

        await ShowUpdateDialogFromSettingsAsync(_viewModel.LatestUpdateResult);
    }

    private async void OnOpenActiveNoticesClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.ActiveNotices.Count == 0)
        {
            return;
        }

        var dialog = new StartupNoticesDialog(_viewModel.ActiveNotices);
        IReadOnlyList<string>? dismissedIds = await dialog.ShowDialog<IReadOnlyList<string>?>(this);
        if (dismissedIds is not null && dismissedIds.Count > 0)
        {
            _viewModel.DismissNotices(dismissedIds);
        }
    }

    private async Task ShowUpdateDialogFromSettingsAsync(UpdateCheckResult result)
    {
        var dialog = new UpdateNotificationDialog(result);
        UpdateDialogOutcome outcome = await dialog.ShowDialog<UpdateDialogOutcome>(this);
        if (outcome == UpdateDialogOutcome.CloseApplication)
        {
            Window? ownerWindow = Owner as Window;
            Close();
            ownerWindow?.Close();
        }
    }

    private async void OnBrowseProjectsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (StorageProvider is null)
        {
            return;
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("Settings_Dialog_SelectProjectsFolderTitle"),
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            DefaultProjectsFolderTextBox.Text = path;
            EvaluateUnsavedChanges();
        }
    }

    private void OnOpenSettingsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            OpenFolderInExplorer(_viewModel.SettingsDirectoryPath);
        }
    }

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            OpenFolderInExplorer(_viewModel.LogDirectoryPath);
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || !_hasUnsavedChanges)
        {
            return;
        }

        string rawUrl = KhTimerUrlTextBox.Text?.Trim() ?? string.Empty;
        string safeUrlToSave = StripPairingTokenForStorage(rawUrl);

        var next = new AppSettings
        {
            Video = new VideoAppSettings
            {
                TargetFps = _selectedFps,
                CanvasPreset = _selectedCanvasPreset,
                PreferredMonitorName = (PreferredMonitorCombo.SelectedItem as MonitorOption)?.DeviceName,
                EscClosesOutput = EscClosesOutputCheckBox.IsChecked == true
            },
            Audio = new AudioAppSettings
            {
                DefaultMasterDeviceId = (DefaultMasterDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId,
                DefaultCueDeviceId = (DefaultCueDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId,
                LimiterCeilingDb = _selectedLimiterDb,
                DefaultAfvEnabled = DefaultAfvCheckBox.IsChecked == true
            },
            KhTimer = new KhTimerAppSettings
            {
                ServerUrl = safeUrlToSave,
                ShowOverlayOnProgram = ShowKhTimerOnProgramSwitch.IsChecked == true
            },
            General = new GeneralAppSettings
            {
                ConfirmOnCloseIfDirty = ConfirmOnCloseCheckBox.IsChecked == true,
                DefaultProjectsFolder = string.IsNullOrWhiteSpace(DefaultProjectsFolderTextBox.Text)
                    ? null
                    : DefaultProjectsFolderTextBox.Text.Trim()
            },
            StageMonitor = new StageMonitorConfig
            {
                PreferredMonitorName = (StageMonitorCombo.SelectedItem as MonitorOption)?.DeviceName,
                ShowClock = StageShowClockCheckBox.IsChecked == true,
                ShowKhTimer = StageShowKhTimerCheckBox.IsChecked == true,
                ShowProgramPreview = StageShowProgramPreviewCheckBox.IsChecked == true,
                ShowPartTitle = StageShowPartTitleCheckBox.IsChecked == true,
                ClockFormat24h = StageClock24hCheckBox.IsChecked == true
            },
            WebRemote = new WebRemoteSettings
            {
                Enabled = WebRemoteEnableSwitch.IsChecked == true,
                Port = int.TryParse(WebRemotePortTextBox.Text?.Trim(), out int wrPort) &&
                       wrPort is >= WebRemoteSettings.MinPort and <= WebRemoteSettings.MaxPort
                    ? wrPort
                    : _viewModel.WebRemotePort,
                AllowRemoteCommands = WebRemoteAllowCommandsCheckBox.IsChecked == true,
                IncludePipInTally = WebRemoteIncludePipCheckBox.IsChecked == true
            },
            Captions = BuildCaptionsSettingsFromForm(),
            CheckUpdatesOnStartup = CheckUpdatesOnStartupSwitch.IsChecked == true,
            IncludeBetaUpdates = IncludeBetaUpdatesSwitch.IsChecked == true,
            UiLanguage = SupportedLanguages.Normalize((LanguageCombo.SelectedItem as LanguageOption)?.Code),
            DismissedNoticeIds = new List<string>(_viewModel.GetCurrentAppSettings().DismissedNoticeIds)
        };

        bool restartNeeded = _viewModel.ApplyAppSettings(next, applyDefaultAudioDevicesNow: true);
        _viewModel.ApplyGraphicsSettings(_selectedDskFadeMs, _selectedPipFadeMs, _selectedPipBorderPx);

        _savedSnapshot = CaptureFormSnapshot();
        SetHasUnsavedChanges(false, updateFooter: false);
        SetFooterFeedback(
            restartNeeded
                ? LocalizationService.Instance.Get("Settings_Footer_SavedRestartCanvas")
                : LocalizationService.Instance.Get("Settings_Footer_SavedApplied"),
            isAccent: true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    // =========================================================================
    // TAB 5: CAPTIONS / SOTTOTITOLI & MODEL MANAGER (OFFLINE USB + ONLINE)
    // =========================================================================

    private void LoadCaptionsSettingsToForm(CaptionsSettings captions)
    {
        CaptionsSettings normalized = captions.Clone().Normalize();
        _selectedCaptionModelId = normalized.SelectedModelId;
        _selectedCaptionAudioMode = normalized.AudioSourceMode;
        _pendingCaptionCaptureDeviceId = normalized.DedicatedInputDeviceId;

        if (_captionModelRows.Count == 0)
        {
            foreach (CaptionModelDescriptor desc in CaptionModelCatalog.All)
            {
                _captionModelRows.Add(new CaptionModelRowViewModel(desc));
            }

            CaptionModelsList.ItemsSource = _captionModelRows;
        }

        RefreshCaptionModelsState();
        PopulateCaptionOperatingModeCombo(normalized.OperatingMode);
        UpdateCaptionAudioSourceStyles();

        // Placeholder iniziale dispositivo cattura (aggiornato subito in background su Opened)
        _captionCaptureDeviceOptions.Clear();
        _captionCaptureDeviceOptions.Add(new AudioDeviceOption(null, LocalizationService.Instance.Get("Settings_Captions_DefaultCaptureDevice")));
        if (!string.IsNullOrWhiteSpace(_pendingCaptionCaptureDeviceId))
        {
            _captionCaptureDeviceOptions.Add(new AudioDeviceOption(_pendingCaptionCaptureDeviceId, _pendingCaptionCaptureDeviceId));
        }

        CaptionDedicatedDeviceCombo.ItemsSource = null;
        CaptionDedicatedDeviceCombo.ItemsSource = _captionCaptureDeviceOptions;
        CaptionDedicatedDeviceCombo.SelectedItem = _captionCaptureDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, _pendingCaptionCaptureDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? _captionCaptureDeviceOptions[0];

        PopulateCaptionLanguageCombo(normalized.SourceLanguage);
        PopulateCaptionInferenceModeCombo(normalized.InferenceMode);
        PopulateCaptionPositionCombo(normalized.PositionPreset);

        CaptionTranslateToEnglishCheckBox.IsChecked = normalized.TranslateToEnglish;
        CaptionCpuThreadsNum.Value = normalized.CpuThreads;
        CaptionFontScaleSlider.Value = normalized.FontScale;
        CaptionBgOpacitySlider.Value = normalized.BackgroundOpacity;
        UpdateCaptionSliderReadouts();

        CaptionMaxLinesNum.Value = normalized.MaxLines;
        CaptionMaxCharsNum.Value = normalized.MaxCharsPerLine;
        CaptionAutoClearSecNum.Value = (decimal)Math.Round(normalized.AutoClearSilenceSec, 1);
        CaptionShowOnStageCheckBox.IsChecked = normalized.ShowOnStageMonitor;
        CaptionHallucinationPhrasesTextBox.Text = string.Join(Environment.NewLine, normalized.CustomHallucinationPhrases);
    }

    private void RefreshCaptionModelsState()
    {
        if (_viewModel is null)
        {
            return;
        }

        CaptionModelManager manager = _viewModel.CaptionModelManager;
        IReadOnlyList<InstalledCaptionModel> installed = manager.ListInstalledModels();
        var sizeMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (InstalledCaptionModel item in installed)
        {
            sizeMap[item.ModelId] = item.FileSizeBytes;
        }

        string runningModelId = _viewModel.CaptionActiveRunningModelId;
        foreach (CaptionModelRowViewModel row in _captionModelRows)
        {
            bool isInstalled = sizeMap.TryGetValue(row.ModelId, out long bytes) || manager.IsModelInstalled(row.Descriptor);
            row.IsInstalled = isInstalled;
            row.InstalledSizeBytes = bytes;
            row.IsSelected = string.Equals(row.ModelId, _selectedCaptionModelId, StringComparison.OrdinalIgnoreCase);
            row.IsActiveRunningModel = !string.IsNullOrWhiteSpace(runningModelId) &&
                                       string.Equals(row.ModelId, runningModelId, StringComparison.OrdinalIgnoreCase);
            row.IsAnotherOperationBusy = _isCaptionModelOpRunning && !row.IsBusy;
        }
    }

    private void SetCaptionModelFeedback(string? message, bool isError = false, bool isWarning = false)
    {
        if (CaptionModelFeedbackBanner is null || CaptionModelFeedbackText is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(message))
        {
            CaptionModelFeedbackBanner.IsVisible = false;
            return;
        }

        CaptionModelFeedbackBanner.IsVisible = true;
        CaptionModelFeedbackText.Text = message;

        if (isError)
        {
            CaptionModelFeedbackBanner.Background = new SolidColorBrush(Color.Parse("#2D1618"));
            CaptionModelFeedbackBanner.BorderBrush = new SolidColorBrush(Color.Parse("#EF4444"));
            CaptionModelFeedbackText.Foreground = new SolidColorBrush(Color.Parse("#FCA5A5"));
        }
        else if (isWarning)
        {
            CaptionModelFeedbackBanner.Background = new SolidColorBrush(Color.Parse("#2B2110"));
            CaptionModelFeedbackBanner.BorderBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
            CaptionModelFeedbackText.Foreground = new SolidColorBrush(Color.Parse("#FCD34D"));
        }
        else
        {
            CaptionModelFeedbackBanner.Background = new SolidColorBrush(Color.Parse("#13281C"));
            CaptionModelFeedbackBanner.BorderBrush = new SolidColorBrush(Color.Parse("#22C55E"));
            CaptionModelFeedbackText.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
        }
    }

    private void OnOpenCaptionModelsFolderClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
        {
            OpenFolderInExplorer(_viewModel.CaptionModelManager.ModelsDirectory);
        }
    }

    private void OnSelectCaptionModelClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string modelId } && !string.IsNullOrWhiteSpace(modelId))
        {
            _selectedCaptionModelId = modelId;
            RefreshCaptionModelsState();
            EvaluateUnsavedChanges();
        }
    }

    private async void OnDownloadCaptionModelClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.IsSafeLocked || _isCaptionModelOpRunning)
        {
            return;
        }

        if (sender is not Button { Tag: string modelId })
        {
            return;
        }

        CaptionModelRowViewModel? row = _captionModelRows.FirstOrDefault(r =>
            string.Equals(r.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return;
        }

        _isCaptionModelOpRunning = true;
        row.IsDownloading = true;
        row.IsProgressIndeterminate = true;
        row.DownloadProgressPercent = 0;
        row.DownloadStatusText = LocalizationService.Instance.Get("Settings_Captions_DownloadConnecting");
        RefreshCaptionModelsState();
        SetCaptionModelFeedback(null);

        _captionModelOpCts?.Cancel();
        _captionModelOpCts?.Dispose();
        var cts = new CancellationTokenSource();
        _captionModelOpCts = cts;

        var progress = new Progress<CaptionModelDownloadProgress>(p =>
        {
            if (cts.IsCancellationRequested || !IsVisible)
            {
                return;
            }

            if (string.Equals(p.Phase, "Verifying", StringComparison.OrdinalIgnoreCase))
            {
                row.IsProgressIndeterminate = true;
                row.DownloadProgressPercent = 100;
                row.DownloadStatusText = LocalizationService.Instance.Get("Settings_Captions_DownloadVerifying");
            }
            else if (p.ProgressRatio.HasValue && p.TotalBytes is > 0)
            {
                double pct = p.ProgressRatio.Value * 100.0;
                double dlMb = p.BytesDownloaded / (1024.0 * 1024.0);
                double totMb = p.TotalBytes.Value / (1024.0 * 1024.0);
                row.IsProgressIndeterminate = false;
                row.DownloadProgressPercent = pct;
                row.DownloadStatusText = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:0.0}% ({1:0.1} / {2:0.1} MB)",
                    pct,
                    dlMb,
                    totMb);
            }
            else
            {
                double dlMb = p.BytesDownloaded / (1024.0 * 1024.0);
                row.IsProgressIndeterminate = true;
                row.DownloadStatusText = string.Format(CultureInfo.InvariantCulture, "{0:0.1} MB...", dlMb);
            }
        });

        try
        {
            await _viewModel.CaptionModelManager.DownloadModelAsync(row.Descriptor, progress, cts.Token);
            if (!IsVisible)
            {
                return;
            }

            SetCaptionModelFeedback(
                LocalizationService.Instance.Format("Settings_Captions_DownloadCompleted", row.DisplayName));
            SetFooterFeedback(
                LocalizationService.Instance.Format("Settings_Captions_DownloadCompleted", row.DisplayName),
                isAccent: true);
            _viewModel.NotifyCaptionModelsChanged();
        }
        catch (OperationCanceledException)
        {
            if (IsVisible)
            {
                SetCaptionModelFeedback(
                    LocalizationService.Instance.Format("Settings_Captions_DownloadCanceled", row.DisplayName),
                    isWarning: true);
            }
        }
        catch (Exception ex)
        {
            if (IsVisible)
            {
                SetCaptionModelFeedback(
                    LocalizationService.Instance.Format("Settings_Captions_DownloadFailed", row.DisplayName, ex.Message),
                    isError: true);
            }
        }
        finally
        {
            row.IsDownloading = false;
            row.IsProgressIndeterminate = false;
            row.DownloadProgressPercent = 0;
            row.DownloadStatusText = string.Empty;
            _isCaptionModelOpRunning = false;
            RefreshCaptionModelsState();
        }
    }

    private void OnCancelCaptionModelDownloadClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            _captionModelOpCts?.Cancel();
        }
        catch
        {
            // Ignora
        }
    }

    private async void OnImportCaptionModelClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.IsSafeLocked || _isCaptionModelOpRunning || StorageProvider is null)
        {
            return;
        }

        if (sender is not Button { Tag: string modelId })
        {
            return;
        }

        CaptionModelRowViewModel? row = _captionModelRows.FirstOrDefault(r =>
            string.Equals(r.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (row is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("Settings_Captions_ImportPickerTitle"),
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType(LocalizationService.Instance.Get("Settings_Captions_ImportPickerFilter"))
                {
                    Patterns = ["*.bin"]
                }
            ]
        });

        string? sourcePath = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return;
        }

        _isCaptionModelOpRunning = true;
        row.IsImporting = true;
        row.IsProgressIndeterminate = true;
        row.DownloadStatusText = LocalizationService.Instance.Get("Settings_Captions_Importing");
        RefreshCaptionModelsState();
        SetCaptionModelFeedback(null);

        try
        {
            CaptionModelImportResult result = await _viewModel.CaptionModelManager
                .ImportModelFileAsync(sourcePath, row.Descriptor);

            if (!IsVisible)
            {
                return;
            }

            if (result.Succeeded)
            {
                if (!string.IsNullOrWhiteSpace(result.WarningMessage))
                {
                    SetCaptionModelFeedback(
                        LocalizationService.Instance.Format("Settings_Captions_ImportSuccessWarning", row.DisplayName, result.WarningMessage),
                        isWarning: true);
                }
                else
                {
                    SetCaptionModelFeedback(
                        LocalizationService.Instance.Format("Settings_Captions_ImportSuccess", row.DisplayName));
                }

                _viewModel.NotifyCaptionModelsChanged();
            }
            else
            {
                SetCaptionModelFeedback(
                    LocalizationService.Instance.Format("Settings_Captions_ImportFailed", result.ErrorMessage ?? string.Empty),
                    isError: true);
            }
        }
        catch (Exception ex)
        {
            if (IsVisible)
            {
                SetCaptionModelFeedback(
                    LocalizationService.Instance.Format("Settings_Captions_ImportFailed", ex.Message),
                    isError: true);
            }
        }
        finally
        {
            row.IsImporting = false;
            row.IsProgressIndeterminate = false;
            row.DownloadStatusText = string.Empty;
            _isCaptionModelOpRunning = false;
            RefreshCaptionModelsState();
        }
    }

    private void OnDeleteCaptionModelClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || _viewModel.IsSafeLocked || _isCaptionModelOpRunning)
        {
            return;
        }

        if (sender is not Button { Tag: string modelId })
        {
            return;
        }

        CaptionModelRowViewModel? row = _captionModelRows.FirstOrDefault(r =>
            string.Equals(r.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (row is null || !row.CanDelete)
        {
            return;
        }

        bool deleted = _viewModel.CaptionModelManager.DeleteModel(row.ModelId);
        RefreshCaptionModelsState();
        _viewModel.NotifyCaptionModelsChanged();

        if (deleted)
        {
            SetCaptionModelFeedback(
                LocalizationService.Instance.Format("Settings_Captions_ModelDeleted", row.DisplayName),
                isWarning: false);
        }
        else
        {
            SetCaptionModelFeedback(
                LocalizationService.Instance.Format("Settings_Captions_ModelDeleteFailed", row.DisplayName),
                isError: true);
        }
    }

    private void OnSelectCaptionAudioPreBgm(object? sender, RoutedEventArgs e)
    {
        _selectedCaptionAudioMode = CaptionAudioSourceMode.ProgramPreBgm;
        UpdateCaptionAudioSourceStyles();
        EvaluateUnsavedChanges();
    }

    private void OnSelectCaptionAudioDedicated(object? sender, RoutedEventArgs e)
    {
        _selectedCaptionAudioMode = CaptionAudioSourceMode.DedicatedInputDevice;
        UpdateCaptionAudioSourceStyles();
        EvaluateUnsavedChanges();
    }

    private void OnCaptionOperatingModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateCaptionAudioSourceStyles();
        EvaluateUnsavedChanges();
    }

    private void UpdateCaptionAudioSourceStyles()
    {
        bool isVideosOnly = GetSelectedCaptionOperatingMode() == CaptionOperatingMode.VideosOnly;
        bool isPreBgm = _selectedCaptionAudioMode == CaptionAudioSourceMode.ProgramPreBgm;
        CaptionAudioPreBgmBtn.Classes.Set("selected", isPreBgm);
        CaptionAudioDedicatedBtn.Classes.Set("selected", !isPreBgm);

        CaptionVideosOnlyNoteText.IsVisible = isVideosOnly;
        CaptionAudioSourceModeRow.IsEnabled = !isVideosOnly;
        CaptionAudioSourceModeRow.Opacity = isVideosOnly ? 0.45 : 1.0;

        CaptionDedicatedDeviceRow.IsVisible = !isPreBgm;
        CaptionDedicatedDeviceRow.IsEnabled = !isPreBgm && !isVideosOnly;
        CaptionDedicatedDeviceRow.Opacity = isVideosOnly ? 0.45 : 1.0;
    }

    private void OnRefreshCaptionCaptureDevicesClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        RefreshCaptionCaptureDevicesBtn.IsEnabled = false;
        RefreshCaptionCaptureDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshingDevices");
        _ = RefreshCaptionCaptureDevicesInBackgroundAsync(_bgRefreshCts?.Token ?? CancellationToken.None, announceInFooter: true);
    }

    private async Task RefreshCaptionCaptureDevicesInBackgroundAsync(CancellationToken ct, bool announceInFooter)
    {
        if (_viewModel is null)
        {
            return;
        }

        try
        {
            IReadOnlyList<AudioCaptureDeviceInfo> devices = await Task.Run(
                () => _viewModel.GetAudioCaptureDevicesAsync(ct),
                ct);
            if (ct.IsCancellationRequested || !IsVisible)
            {
                return;
            }

            string? currentId = GetSelectedCaptionCaptureDeviceId();
            _suppressDirtyTracking = true;
            try
            {
                PopulateCaptionCaptureDeviceCombo(devices, currentId);
            }
            finally
            {
                _suppressDirtyTracking = false;
            }

            if (announceInFooter)
            {
                int realCount = Math.Max(0, _captionCaptureDeviceOptions.Count - 1);
                SetFooterFeedback(
                    LocalizationService.Instance.Format("Settings_Captions_CaptureDevicesRefreshed", realCount),
                    isAccent: false);
            }
        }
        catch (OperationCanceledException)
        {
            // Finestra chiusa
        }
        catch
        {
            // Non bloccare la UI in caso di errore enumerazione WASAPI
        }
        finally
        {
            if (RefreshCaptionCaptureDevicesBtn is not null)
            {
                RefreshCaptionCaptureDevicesBtn.IsEnabled = true;
                RefreshCaptionCaptureDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshDevices");
            }
        }
    }

    private void PopulateCaptionCaptureDeviceCombo(IReadOnlyList<AudioCaptureDeviceInfo> devices, string? selectedId)
    {
        _captionCaptureDeviceOptions.Clear();
        _captionCaptureDeviceOptions.Add(new AudioDeviceOption(
            null,
            LocalizationService.Instance.Get("Settings_Captions_DefaultCaptureDevice")));

        foreach (AudioCaptureDeviceInfo d in devices)
        {
            if (d.IsNone || string.IsNullOrWhiteSpace(d.Id))
            {
                continue;
            }

            _captionCaptureDeviceOptions.Add(new AudioDeviceOption(d.Id, d.DisplayLabel));
        }

        if (!string.IsNullOrWhiteSpace(selectedId) &&
            !_captionCaptureDeviceOptions.Any(o => string.Equals(o.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase)))
        {
            _captionCaptureDeviceOptions.Add(new AudioDeviceOption(
                selectedId,
                LocalizationService.Instance.Format("Settings_Captions_CaptureDeviceOffline", selectedId)));
        }

        CaptionDedicatedDeviceCombo.ItemsSource = null;
        CaptionDedicatedDeviceCombo.ItemsSource = _captionCaptureDeviceOptions;
        CaptionDedicatedDeviceCombo.SelectedItem = _captionCaptureDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase))
            ?? _captionCaptureDeviceOptions[0];
    }

    private void RefreshCaptionCaptureComboLabels(string? selectedId)
    {
        if (_captionCaptureDeviceOptions.Count == 0)
        {
            return;
        }

        _captionCaptureDeviceOptions[0] = new AudioDeviceOption(
            null,
            LocalizationService.Instance.Get("Settings_Captions_DefaultCaptureDevice"));
        CaptionDedicatedDeviceCombo.ItemsSource = null;
        CaptionDedicatedDeviceCombo.ItemsSource = _captionCaptureDeviceOptions;
        CaptionDedicatedDeviceCombo.SelectedItem = _captionCaptureDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, selectedId, StringComparison.OrdinalIgnoreCase))
            ?? _captionCaptureDeviceOptions[0];
    }

    private void PopulateCaptionLanguageCombo(string selectedCode)
    {
        string normalized = CaptionLanguageHelper.NormalizeSourceLanguage(selectedCode);
        var loc = LocalizationService.Instance;

        _captionLanguageOptions.Clear();
        _captionLanguageOptions.Add(new CaptionLanguageOption("auto", loc.Get("Settings_Captions_Lang_Auto")));
        _captionLanguageOptions.Add(new CaptionLanguageOption("en", "English (en)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("it", "Italiano (it)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("es", "Español (es)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("fr", "Français (fr)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("de", "Deutsch (de)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("pt", "Português (pt)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("ro", "Română (ro)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("pl", "Polski (pl)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("uk", "Українська (uk)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("ar", "العربية (ar)"));
        _captionLanguageOptions.Add(new CaptionLanguageOption("zh", "中文 (zh)"));

        if (!_captionLanguageOptions.Any(o => string.Equals(o.Code, normalized, StringComparison.OrdinalIgnoreCase)))
        {
            _captionLanguageOptions.Add(new CaptionLanguageOption(normalized, normalized.ToUpperInvariant()));
        }

        CaptionSourceLanguageCombo.ItemsSource = null;
        CaptionSourceLanguageCombo.ItemsSource = _captionLanguageOptions;
        CaptionSourceLanguageCombo.SelectedItem = _captionLanguageOptions.FirstOrDefault(o =>
            string.Equals(o.Code, normalized, StringComparison.OrdinalIgnoreCase))
            ?? _captionLanguageOptions[0];
    }

    private void PopulateCaptionOperatingModeCombo(CaptionOperatingMode selectedMode)
    {
        var loc = LocalizationService.Instance;
        _captionOperatingModeOptions.Clear();
        _captionOperatingModeOptions.Add(new CaptionOperatingModeOption(
            CaptionOperatingMode.LiveAndVideos,
            loc.Get("Settings_Captions_Mode_LiveAndVideos")));
        _captionOperatingModeOptions.Add(new CaptionOperatingModeOption(
            CaptionOperatingMode.VideosOnly,
            loc.Get("Settings_Captions_Mode_VideosOnly")));

        CaptionOperatingModeCombo.ItemsSource = null;
        CaptionOperatingModeCombo.ItemsSource = _captionOperatingModeOptions;
        CaptionOperatingModeCombo.SelectedItem = _captionOperatingModeOptions.FirstOrDefault(o => o.Mode == selectedMode)
            ?? _captionOperatingModeOptions[0];
    }

    private CaptionOperatingMode GetSelectedCaptionOperatingMode() =>
        (CaptionOperatingModeCombo?.SelectedItem as CaptionOperatingModeOption)?.Mode
        ?? CaptionOperatingMode.LiveAndVideos;

    private void PopulateCaptionInferenceModeCombo(CaptionInferenceMode selectedMode)
    {
        var loc = LocalizationService.Instance;
        _captionInferenceModeOptions.Clear();
        _captionInferenceModeOptions.Add(new CaptionInferenceModeOption(
            CaptionInferenceMode.AutoGpuFallbackCpu,
            loc.Get("Settings_Captions_Accel_AutoGpu")));
        _captionInferenceModeOptions.Add(new CaptionInferenceModeOption(
            CaptionInferenceMode.CpuOnly,
            loc.Get("Settings_Captions_Accel_CpuOnly")));

        CaptionInferenceModeCombo.ItemsSource = null;
        CaptionInferenceModeCombo.ItemsSource = _captionInferenceModeOptions;
        CaptionInferenceModeCombo.SelectedItem = _captionInferenceModeOptions.FirstOrDefault(o => o.Mode == selectedMode)
            ?? _captionInferenceModeOptions[0];
    }

    private void PopulateCaptionPositionCombo(CaptionPositionPreset selectedPreset)
    {
        var loc = LocalizationService.Instance;
        _captionPositionOptions.Clear();
        _captionPositionOptions.Add(new CaptionPositionOption(
            CaptionPositionPreset.AutoAvoidLowerThird,
            loc.Get("Settings_Captions_Pos_AutoAvoidLowerThird")));
        _captionPositionOptions.Add(new CaptionPositionOption(
            CaptionPositionPreset.BottomSafeArea,
            loc.Get("Settings_Captions_Pos_BottomSafeArea")));
        _captionPositionOptions.Add(new CaptionPositionOption(
            CaptionPositionPreset.TopSafeArea,
            loc.Get("Settings_Captions_Pos_TopSafeArea")));

        CaptionPositionPresetCombo.ItemsSource = null;
        CaptionPositionPresetCombo.ItemsSource = _captionPositionOptions;
        CaptionPositionPresetCombo.SelectedItem = _captionPositionOptions.FirstOrDefault(o => o.Preset == selectedPreset)
            ?? _captionPositionOptions[0];
    }

    private void OnCaptionSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateCaptionSliderReadouts();
        EvaluateUnsavedChanges();
    }

    private void OnCaptionNumericChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        EvaluateUnsavedChanges();
    }

    private void UpdateCaptionSliderReadouts()
    {
        if (CaptionFontScaleValueText is not null)
        {
            CaptionFontScaleValueText.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.00}x",
                CaptionFontScaleSlider.Value);
        }

        if (CaptionBgOpacityValueText is not null)
        {
            CaptionBgOpacityValueText.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}%",
                Math.Round(CaptionBgOpacitySlider.Value * 100.0));
        }
    }

    private string? GetSelectedCaptionCaptureDeviceId() =>
        (CaptionDedicatedDeviceCombo.SelectedItem as AudioDeviceOption)?.DeviceId;

    private int GetCaptionCpuThreadsValue() =>
        CaptionCpuThreadsNum.Value.HasValue
            ? Math.Clamp((int)Math.Round(CaptionCpuThreadsNum.Value.Value), CaptionsSettings.MinCpuThreads, CaptionsSettings.MaxCpuThreads)
            : 0;

    private int GetCaptionMaxLinesValue() =>
        CaptionMaxLinesNum.Value.HasValue
            ? Math.Clamp((int)Math.Round(CaptionMaxLinesNum.Value.Value), CaptionsSettings.MinMaxLines, CaptionsSettings.MaxMaxLines)
            : CaptionsSettings.DefaultMaxLines;

    private int GetCaptionMaxCharsValue() =>
        CaptionMaxCharsNum.Value.HasValue
            ? Math.Clamp((int)Math.Round(CaptionMaxCharsNum.Value.Value), CaptionsSettings.MinMaxCharsPerLine, CaptionsSettings.MaxMaxCharsPerLine)
            : CaptionsSettings.DefaultMaxCharsPerLine;

    private double GetCaptionAutoClearSecValue() =>
        CaptionAutoClearSecNum.Value.HasValue
            ? Math.Clamp((double)CaptionAutoClearSecNum.Value.Value, CaptionsSettings.MinAutoClearSilenceSec, CaptionsSettings.MaxAutoClearSilenceSec)
            : CaptionsSettings.DefaultAutoClearSilenceSec;

    private static List<string> ParseHallucinationPhrases(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string[] lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line) && seen.Add(line))
            {
                result.Add(line);
            }
        }

        return result;
    }

    private static string NormalizeHallucinationPhrasesKey(string? text) =>
        string.Join('\n', ParseHallucinationPhrases(text));

    private CaptionsSettings BuildCaptionsSettingsFromForm() => new CaptionsSettings
    {
        SelectedModelId = _selectedCaptionModelId,
        SourceLanguage = (CaptionSourceLanguageCombo.SelectedItem as CaptionLanguageOption)?.Code ?? CaptionLanguageHelper.AutoLanguage,
        TranslateToEnglish = CaptionTranslateToEnglishCheckBox.IsChecked == true,
        OperatingMode = GetSelectedCaptionOperatingMode(),
        AudioSourceMode = _selectedCaptionAudioMode,
        DedicatedInputDeviceId = GetSelectedCaptionCaptureDeviceId(),
        InferenceMode = (CaptionInferenceModeCombo.SelectedItem as CaptionInferenceModeOption)?.Mode ?? CaptionInferenceMode.AutoGpuFallbackCpu,
        CpuThreads = GetCaptionCpuThreadsValue(),
        AutoClearSilenceSec = GetCaptionAutoClearSecValue(),
        MaxCharsPerLine = GetCaptionMaxCharsValue(),
        MaxLines = GetCaptionMaxLinesValue(),
        PositionPreset = (CaptionPositionPresetCombo.SelectedItem as CaptionPositionOption)?.Preset ?? CaptionPositionPreset.AutoAvoidLowerThird,
        FontScale = Math.Round(CaptionFontScaleSlider.Value, 2),
        BackgroundOpacity = Math.Round(CaptionBgOpacitySlider.Value, 2),
        ShowOnStageMonitor = CaptionShowOnStageCheckBox.IsChecked == true,
        CustomHallucinationPhrases = ParseHallucinationPhrases(CaptionHallucinationPhrasesTextBox.Text)
    }.Normalize();

    private static string StripPairingTokenForStorage(string rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return string.Empty;
        }

        string candidate = rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                           rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? rawUrl
            : $"http://{rawUrl}";

        if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) &&
            uri.AbsolutePath.Contains("/pair", StringComparison.OrdinalIgnoreCase))
        {
            return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        return rawUrl.TrimEnd('/');
    }

    private static void OpenFolderInExplorer(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directoryPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{directoryPath}\"")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignora errori shell esterni
        }
    }

    private sealed record MonitorOption(string? DeviceName, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record AudioDeviceOption(string? DeviceId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CaptionOperatingModeOption(CaptionOperatingMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CaptionLanguageOption(string Code, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CaptionInferenceModeOption(CaptionInferenceMode Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record CaptionPositionOption(CaptionPositionPreset Preset, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SettingsFormSnapshot(
        int Fps,
        string CanvasPreset,
        string? PreferredMonitorName,
        bool EscClosesOutput,
        int DskFadeMs,
        int PipFadeMs,
        int PipBorderPx,
        string? StageMonitorName,
        bool StageShowClock,
        bool StageShowKhTimer,
        bool StageShowProgramPreview,
        bool StageShowPartTitle,
        bool StageClock24h,
        string? MasterAudioDeviceId,
        string? CueAudioDeviceId,
        double LimiterDb,
        bool DefaultAfv,
        string KhTimerUrl,
        bool ShowKhTimerOnProgram,
        bool ConfirmOnClose,
        string DefaultProjectsFolder,
        bool CheckUpdatesOnStartup,
        bool IncludeBetaUpdates,
        string UiLanguage,
        string CaptionModelId,
        CaptionOperatingMode CaptionOperatingMode,
        CaptionAudioSourceMode CaptionAudioMode,
        string? CaptionDedicatedDeviceId,
        string CaptionSourceLanguage,
        CaptionInferenceMode CaptionInferenceMode,
        bool CaptionTranslateToEnglish,
        int CaptionCpuThreads,
        CaptionPositionPreset CaptionPositionPreset,
        double CaptionFontScale,
        double CaptionBgOpacity,
        int CaptionMaxLines,
        int CaptionMaxCharsPerLine,
        double CaptionAutoClearSec,
        bool CaptionShowOnStage,
        string CaptionHallucinationPhrasesNormalized);
}
