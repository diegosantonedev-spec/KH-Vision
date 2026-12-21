using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra centralizzata Impostazioni di macchina (%AppData%\KHvision\settings.json) con 4 tab:
/// Video (50/60 Hz, Canvas, Monitor, ESC), Audio (PGM/CUE, Limiter, AFV), KH Timer (HTTP + PIN/QR), Generale &amp; Scorciatoie.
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
    private bool _suppressWebRemoteCallbacks;

    public SettingsWindow()
    {
        InitializeComponent();
    }

    public SettingsWindow(MainWindowViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        LoadFromViewModel(viewModel);
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        SelectTab(0);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.WebRemoteEnabled) or
            nameof(MainWindowViewModel.WebRemotePort) or
            nameof(MainWindowViewModel.WebRemoteAllowCommands) or
            nameof(MainWindowViewModel.WebRemoteIncludePipInTally) or
            nameof(MainWindowViewModel.IsWebRemoteRunning))
        {
            SyncWebRemoteControlsFromViewModel();
        }
    }

    private void LoadFromViewModel(MainWindowViewModel vm)
    {
        AppSettings settings = vm.GetCurrentAppSettings();

        // Tab 1: Video
        _selectedFps = settings.Video.TargetFps == 60 ? 60 : 50;
        _selectedCanvasPreset = settings.Video.CanvasPreset;
        EscClosesOutputCheckBox.IsChecked = settings.Video.EscClosesOutput;

        _monitorOptions.Clear();
        _monitorOptions.Add(new MonitorOption(null, "Automatico (Monitor Secondario)"));
        foreach (MonitorInfo m in vm.AvailableMonitors)
        {
            _monitorOptions.Add(new MonitorOption(m.DeviceName, m.DisplayLabel));
        }

        if (!string.IsNullOrWhiteSpace(settings.Video.PreferredMonitorName) &&
            !_monitorOptions.Any(o => string.Equals(o.DeviceName, settings.Video.PreferredMonitorName, StringComparison.OrdinalIgnoreCase)))
        {
            _monitorOptions.Add(new MonitorOption(settings.Video.PreferredMonitorName, $"{settings.Video.PreferredMonitorName} (non collegato)"));
        }

        PreferredMonitorCombo.ItemsSource = _monitorOptions;
        PreferredMonitorCombo.SelectedItem = _monitorOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceName, settings.Video.PreferredMonitorName, StringComparison.OrdinalIgnoreCase))
            ?? _monitorOptions[0];

        // Monitor di Palco (Confidence Monitor)
        _stageMonitorOptions.Clear();
        _stageMonitorOptions.Add(new MonitorOption(null, "Automatico (Monitor Libero)"));
        foreach (MonitorInfo m in vm.AvailableMonitors)
        {
            _stageMonitorOptions.Add(new MonitorOption(m.DeviceName, m.DisplayLabel));
        }

        if (!string.IsNullOrWhiteSpace(settings.StageMonitor.PreferredMonitorName) &&
            !_stageMonitorOptions.Any(o => string.Equals(o.DeviceName, settings.StageMonitor.PreferredMonitorName, StringComparison.OrdinalIgnoreCase)))
        {
            _stageMonitorOptions.Add(new MonitorOption(settings.StageMonitor.PreferredMonitorName, $"{settings.StageMonitor.PreferredMonitorName} (non collegato)"));
        }

        StageMonitorCombo.ItemsSource = _stageMonitorOptions;
        StageMonitorCombo.SelectedItem = _stageMonitorOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceName, settings.StageMonitor.PreferredMonitorName, StringComparison.OrdinalIgnoreCase))
            ?? _stageMonitorOptions[0];

        StageShowClockCheckBox.IsChecked = settings.StageMonitor.ShowClock;
        StageShowKhTimerCheckBox.IsChecked = settings.StageMonitor.ShowKhTimer;
        StageShowProgramPreviewCheckBox.IsChecked = settings.StageMonitor.ShowProgramPreview;
        StageShowPartTitleCheckBox.IsChecked = settings.StageMonitor.ShowPartTitle;
        StageClock24hCheckBox.IsChecked = settings.StageMonitor.ClockFormat24h;

        UpdateVideoSelectionStyles();
        UpdateMonitorConflictNotice();

        // Tab 2: Audio
        _selectedLimiterDb = AppSettings.NormalizeLimiterCeilingDb(settings.Audio.LimiterCeilingDb);
        DefaultAfvCheckBox.IsChecked = settings.Audio.DefaultAfvEnabled;

        _masterDeviceOptions.Clear();
        _masterDeviceOptions.Add(new AudioDeviceOption(null, "Predefinito Windows"));
        foreach (AudioDeviceInfo d in vm.MasterAudioDevices)
        {
            if (d.IsDisabled) continue;
            _masterDeviceOptions.Add(new AudioDeviceOption(d.Id, d.DisplayLabel));
        }

        DefaultMasterDeviceCombo.ItemsSource = _masterDeviceOptions;
        DefaultMasterDeviceCombo.SelectedItem = _masterDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, settings.Audio.DefaultMasterDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? _masterDeviceOptions[0];

        _cueDeviceOptions.Clear();
        _cueDeviceOptions.Add(new AudioDeviceOption(null, "Disabilitato (Off)"));
        foreach (AudioDeviceInfo d in vm.CueAudioDevices)
        {
            if (d.IsDisabled) continue;
            _cueDeviceOptions.Add(new AudioDeviceOption(d.Id, d.DisplayLabel));
        }

        DefaultCueDeviceCombo.ItemsSource = _cueDeviceOptions;
        DefaultCueDeviceCombo.SelectedItem = _cueDeviceOptions.FirstOrDefault(o =>
            string.Equals(o.DeviceId, settings.Audio.DefaultCueDeviceId, StringComparison.OrdinalIgnoreCase))
            ?? _cueDeviceOptions[0];

        UpdateLimiterSelectionStyles();

        // Tab 3: KH Timer (PIN mai precompilato o letto da disco)
        KhTimerUrlTextBox.Text = string.IsNullOrWhiteSpace(vm.KhTimerServerUrl)
            ? settings.KhTimer.ServerUrl
            : vm.KhTimerServerUrl;
        KhTimerPinTextBox.Text = string.Empty;
        ShowKhTimerOnProgramCheckBox.IsChecked = vm.ShowKhTimerOnProgram;

        // Tab 4: Web Remote & Tally
        SyncWebRemoteControlsFromViewModel();

        // Tab 5: Generale
        ConfirmOnCloseCheckBox.IsChecked = settings.General.ConfirmOnCloseIfDirty;
        DefaultProjectsFolderTextBox.Text = settings.General.DefaultProjectsFolder ?? string.Empty;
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
            WebRemoteEnableCheckBox.IsChecked = _viewModel.WebRemoteEnabled;
            WebRemotePortTextBox.Text = _viewModel.WebRemotePort.ToString();
            WebRemoteAllowCommandsCheckBox.IsChecked = _viewModel.WebRemoteAllowCommands;
            WebRemoteIncludePipCheckBox.IsChecked = _viewModel.WebRemoteIncludePipInTally;
        }
        finally
        {
            _suppressWebRemoteCallbacks = false;
        }
    }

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
    }

    private void OnSelectFps60(object? sender, RoutedEventArgs e)
    {
        _selectedFps = 60;
        UpdateVideoSelectionStyles();
    }

    private void OnSelectCanvas1080(object? sender, RoutedEventArgs e)
    {
        _selectedCanvasPreset = AppSettings.Canvas1080p;
        UpdateVideoSelectionStyles();
    }

    private void OnSelectCanvas720(object? sender, RoutedEventArgs e)
    {
        _selectedCanvasPreset = AppSettings.Canvas720p;
        UpdateVideoSelectionStyles();
    }

    private void OnMonitorSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        UpdateMonitorConflictNotice();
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

    private void OnSelectLim05(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -0.5; UpdateLimiterSelectionStyles(); }
    private void OnSelectLim10(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -1.0; UpdateLimiterSelectionStyles(); }
    private void OnSelectLim20(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -2.0; UpdateLimiterSelectionStyles(); }
    private void OnSelectLim30(object? sender, RoutedEventArgs e) { _selectedLimiterDb = -3.0; UpdateLimiterSelectionStyles(); }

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
        FooterInfoText.Text = "Connessione a KH Timer in corso...";

        KhTimerConnectResult res = await _viewModel.ConnectKhTimerAsync(url, pin);
        KhTimerPinTextBox.Text = string.Empty; // Azzera subito il campo PIN dalla UI

        if (!string.IsNullOrWhiteSpace(res.NormalizedServerUrl))
        {
            KhTimerUrlTextBox.Text = res.NormalizedServerUrl;
        }

        FooterInfoText.Text = res.Success
            ? $"KH Timer connesso: {res.NormalizedServerUrl}"
            : $"KH Timer: {res.Message}";
    }

    private async void OnKhTimerDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        await _viewModel.DisconnectKhTimerAsync();
        FooterInfoText.Text = "KH Timer disconnesso.";
    }

    private async void OnWebRemoteEnableChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressWebRemoteCallbacks || _viewModel is null)
        {
            return;
        }

        ApplyWebRemotePortIfValid();
        bool enable = WebRemoteEnableCheckBox.IsChecked == true;
        FooterInfoText.Text = enable ? "Avvio server Web-Remote..." : "Arresto server Web-Remote...";
        await _viewModel.SetWebRemoteEnabledAsync(enable);
        SyncWebRemoteControlsFromViewModel();
        FooterInfoText.Text = _viewModel.IsWebRemoteRunning
            ? $"Web-Remote attivo su {_viewModel.WebRemoteListenUrl}"
            : (_viewModel.HasWebRemoteError ? _viewModel.WebRemoteErrorMessage : "Web-Remote arrestato.");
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
                FooterInfoText.Text = $"Porta Web-Remote impostata su {port}.";
            }
        }
        else
        {
            WebRemotePortTextBox.Text = _viewModel.WebRemotePort.ToString();
            FooterInfoText.Text = $"Porta non valida: usa un valore tra {WebRemoteSettings.MinPort} e {WebRemoteSettings.MaxPort}.";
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
        FooterInfoText.Text = allow
            ? "Web-Remote: Comandi Regia abilitati."
            : "Web-Remote: Solo Tally Light (sola lettura).";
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
            FooterInfoText.Text = "URL Web-Remote copiato negli appunti.";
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
            Title = "Seleziona cartella predefinita progetti KHvision",
            AllowMultiple = false
        });

        string? path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            DefaultProjectsFolderTextBox.Text = path;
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
        if (_viewModel is null)
        {
            Close();
            return;
        }

        string rawUrl = KhTimerUrlTextBox.Text?.Trim() ?? string.Empty;
        // SICUREZZA: se l'utente ha lasciato incollato un URL QR /pair?t=..., salva solo l'URL base senza token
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
                ShowOverlayOnProgram = ShowKhTimerOnProgramCheckBox.IsChecked == true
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
                Enabled = WebRemoteEnableCheckBox.IsChecked == true,
                Port = int.TryParse(WebRemotePortTextBox.Text?.Trim(), out int wrPort) &&
                       wrPort is >= WebRemoteSettings.MinPort and <= WebRemoteSettings.MaxPort
                    ? wrPort
                    : _viewModel.WebRemotePort,
                AllowRemoteCommands = WebRemoteAllowCommandsCheckBox.IsChecked == true,
                IncludePipInTally = WebRemoteIncludePipCheckBox.IsChecked == true
            }
        };

        _viewModel.ApplyAppSettings(next, applyDefaultAudioDevicesNow: false);
        Close();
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
}
