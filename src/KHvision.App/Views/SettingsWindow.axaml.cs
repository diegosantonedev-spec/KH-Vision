using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using KHvision.App.ViewModels;
using KHvision.Core.Localization;
using KHvision.Core.Models;
using KHvision.Core.Updates;

namespace KHvision.App.Views;

/// <summary>
/// Finestra centralizzata Impostazioni di Sistema con 5 tab (Video, Audio, KH Timer, Web Remote &amp; Tally, Generale &amp; Scorciatoie).
/// Traccia HasUnsavedChanges per rendere trasparente il salvataggio tramite EnqueueSave e applica le preferenze live.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainWindowViewModel? _viewModel;
    private readonly List<MonitorOption> _monitorOptions = [];
    private readonly List<MonitorOption> _stageMonitorOptions = [];
    private readonly List<AudioDeviceOption> _masterDeviceOptions = [];
    private readonly List<AudioDeviceOption> _cueDeviceOptions = [];

    private int _selectedFps = 50;
    private string _selectedCanvasPreset = AppSettings.Canvas1080p;
    private double _selectedLimiterDb = -1.0;
    private int _selectedDskFadeMs = 350;
    private int _selectedPipFadeMs = 300;
    private int _selectedPipBorderPx = 2;

    private bool _suppressWebRemoteCallbacks;
    private bool _suppressDirtyTracking;
    private bool _hasUnsavedChanges;
    private SettingsFormSnapshot? _savedSnapshot;
    private CancellationTokenSource? _bgRefreshCts;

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
        SelectTab(Math.Clamp(initialTabIndex, 0, 4));
    }

    private void OnSettingsWindowOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        // Aggiorna in background i dispositivi audio WASAPI senza bloccare il rendering di Avalonia
        _bgRefreshCts?.Cancel();
        _bgRefreshCts?.Dispose();
        _bgRefreshCts = new CancellationTokenSource();
        _ = RefreshAudioDeviceCombosInBackgroundAsync(_bgRefreshCts.Token, announceInFooter: false);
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

        _suppressDirtyTracking = true;
        try
        {
            PopulateMonitorCombos(_viewModel, selectedLiveMon, selectedStageMon);
            PopulateAudioDeviceCombos(_viewModel, selectedMasterId, selectedCueId);
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        if (RefreshAudioDevicesBtn is not null && RefreshAudioDevicesBtn.IsEnabled)
        {
            RefreshAudioDevicesBtn.Content = LocalizationService.Instance.Get("Settings_Audio_RefreshDevices");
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

            // Tab 5: Generale, Lingua & Aggiornamenti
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
        UiLanguage: SupportedLanguages.Normalize((LanguageCombo.SelectedItem as LanguageOption)?.Code));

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
        GeneralTabPanel.IsVisible = index == 4;

        TabVideoBtn.Classes.Set("selected", index == 0);
        TabAudioBtn.Classes.Set("selected", index == 1);
        TabKhTimerBtn.Classes.Set("selected", index == 2);
        TabWebRemoteBtn.Classes.Set("selected", index == 3);
        TabGeneralBtn.Classes.Set("selected", index == 4);
    }

    private void OnSelectTabVideo(object? sender, RoutedEventArgs e) => SelectTab(0);
    private void OnSelectTabAudio(object? sender, RoutedEventArgs e) => SelectTab(1);
    private void OnSelectTabKhTimer(object? sender, RoutedEventArgs e) => SelectTab(2);
    private void OnSelectTabWebRemote(object? sender, RoutedEventArgs e) => SelectTab(3);
    private void OnSelectTabGeneral(object? sender, RoutedEventArgs e) => SelectTab(4);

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
        string UiLanguage);
}
