using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KHvision.App.ViewModels;
using KHvision.Core.Localization;
using KHvision.Core.Models;
using KHvision.Core.Updates;

namespace KHvision.App.Views;

/// <summary>
/// Finestra principale di regia KHvision.
/// Gestisce monitor fisici + watchdog HDMI/EDID (1.5s), ciclo di vita OutputWindow,
/// progetti .khv.json (Nuovo/Apri/Salva/Relink/Protezione chiusura), scorciatoie tastiera broadcast e diagnostica.
/// </summary>
public partial class MainWindow : Window
{
    private static FilePickerFileType CreateImageFileFilter() => new(LocalizationService.Instance.Get("FilePicker_ImagesFilter"))
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"]
    };

    private static FilePickerFileType CreateVideoFileFilter() => new(LocalizationService.Instance.Get("FilePicker_VideosFilter"))
    {
        Patterns = ["*.mp4", "*.mov", "*.mkv", "*.webm", "*.m4v", "*.avi"]
    };

    private static FilePickerFileType CreateAudioFileFilter() => new(LocalizationService.Instance.Get("FilePicker_AudioFilter"))
    {
        Patterns = ["*.mp3", "*.wav", "*.aac", "*.m4a", "*.flac", "*.ogg", "*.wma"]
    };

    private static FilePickerFileType CreateSaveProjectFileFilter() => new(LocalizationService.Instance.Get("FilePicker_SaveProjectFilter"))
    {
        Patterns = ["*.khv"]
    };

    private static FilePickerFileType CreateOpenProjectFileFilter() => new(LocalizationService.Instance.Get("FilePicker_OpenProjectFilter"))
    {
        Patterns = ["*.khv", "*.khv.json"]
    };

    private static FilePickerFileType CreateLegacyProjectFileFilter() => new(LocalizationService.Instance.Get("FilePicker_LegacyProjectFilter"))
    {
        Patterns = ["*.khv.json"]
    };

    private readonly DispatcherTimer _monitorWatchdogTimer;
    private List<MonitorInfo> _lastKnownMonitors = [];

    private OutputWindow? _outputWindow;
    private StageMonitorWindow? _stageMonitorWindow;
    private DiagnosticsWindow? _diagnosticsWindow;
    private MainWindowViewModel? _boundViewModel;
    private string? _pendingStartupProjectPath;
    private bool _isHandlingProjectAction;
    private bool _allowCloseAfterDirtyCheck;
    private bool _isWindowClosed;
    private bool _isShowingUpdateOrNoticeDialog;
    private double _lastCueDockWidth = 356;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnMainWindowOpened;
        Closing += OnMainWindowClosing;
        Closed += OnMainWindowClosed;

        AddHandler(KeyDownEvent, OnMainWindowKeyDown, RoutingStrategies.Tunnel);

        MediaSeekSlider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel);
        MediaSeekSlider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel);
        MediaSeekSlider.PointerCaptureLost += OnSeekPointerCaptureLost;

        // Watchdog periodico HDMI/EDID (1.5s) per rilevare hotplug / scollegamento monitor
        _monitorWatchdogTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1500)
        };
        _monitorWatchdogTimer.Tick += OnMonitorWatchdogTick;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested -= OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged -= OnOutputLiveStateChanged;
            _boundViewModel.StageMonitorLiveStateChanged -= OnStageMonitorLiveStateChanged;
            _boundViewModel.AddImageFileRequested -= OnAddImageFileRequested;
            _boundViewModel.AddVideoFileRequested -= OnAddVideoFileRequested;
            _boundViewModel.AddAudioFilesRequested -= OnAddAudioFilesRequested;
            _boundViewModel.AddWindowCaptureRequested -= OnAddWindowCaptureRequested;
            _boundViewModel.AddCameraRequested -= OnAddCameraRequested;
            _boundViewModel.RenameSourceRequested -= OnRenameSourceRequested;
            _boundViewModel.KhTimerPresetImportConflictRequested -= OnKhTimerPresetImportConflictRequested;
            _boundViewModel.NewProjectRequested -= OnNewProjectRequested;
            _boundViewModel.OpenProjectRequested -= OnOpenProjectRequested;
            _boundViewModel.SaveProjectRequested -= OnSaveProjectRequested;
            _boundViewModel.SaveProjectAsRequested -= OnSaveProjectAsRequested;
            _boundViewModel.OpenDiagnosticsRequested -= OnOpenDiagnosticsRequested;
            _boundViewModel.OpenSettingsRequested -= OnOpenSettingsRequested;
            _boundViewModel.RenameProjectRequested -= OnRenameProjectRequested;
            _boundViewModel.OpenKhTimerRequested -= OnOpenKhTimerRequested;
            _boundViewModel.OpenWebRemoteRequested -= OnOpenWebRemoteRequested;
            _boundViewModel.PickDskLogoRequested -= OnPickDskLogoRequested;
            _boundViewModel.OpenUpdateDialogRequested -= OnOpenUpdateDialogRequested;
            _boundViewModel.OpenNoticesDialogRequested -= OnOpenNoticesDialogRequested;
            _boundViewModel.CueDock.PropertyChanged -= OnCueDockPropertyChanged;
        }

        _boundViewModel = DataContext as MainWindowViewModel;

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested += OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged += OnOutputLiveStateChanged;
            _boundViewModel.StageMonitorLiveStateChanged += OnStageMonitorLiveStateChanged;
            _boundViewModel.AddImageFileRequested += OnAddImageFileRequested;
            _boundViewModel.AddVideoFileRequested += OnAddVideoFileRequested;
            _boundViewModel.AddAudioFilesRequested += OnAddAudioFilesRequested;
            _boundViewModel.AddWindowCaptureRequested += OnAddWindowCaptureRequested;
            _boundViewModel.AddCameraRequested += OnAddCameraRequested;
            _boundViewModel.RenameSourceRequested += OnRenameSourceRequested;
            _boundViewModel.KhTimerPresetImportConflictRequested += OnKhTimerPresetImportConflictRequested;
            _boundViewModel.NewProjectRequested += OnNewProjectRequested;
            _boundViewModel.OpenProjectRequested += OnOpenProjectRequested;
            _boundViewModel.SaveProjectRequested += OnSaveProjectRequested;
            _boundViewModel.SaveProjectAsRequested += OnSaveProjectAsRequested;
            _boundViewModel.OpenDiagnosticsRequested += OnOpenDiagnosticsRequested;
            _boundViewModel.OpenSettingsRequested += OnOpenSettingsRequested;
            _boundViewModel.RenameProjectRequested += OnRenameProjectRequested;
            _boundViewModel.OpenKhTimerRequested += OnOpenKhTimerRequested;
            _boundViewModel.OpenWebRemoteRequested += OnOpenWebRemoteRequested;
            _boundViewModel.PickDskLogoRequested += OnPickDskLogoRequested;
            _boundViewModel.OpenUpdateDialogRequested += OnOpenUpdateDialogRequested;
            _boundViewModel.OpenNoticesDialogRequested += OnOpenNoticesDialogRequested;
            _boundViewModel.CueDock.PropertyChanged += OnCueDockPropertyChanged;
            ApplyCueDockColumnLayout(_boundViewModel.CueDock.IsCueDockVisible);
        }
    }

    private void OnCueDockPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CueDockViewModel.IsCueDockVisible) && _boundViewModel is not null)
        {
            ApplyCueDockColumnLayout(_boundViewModel.CueDock.IsCueDockVisible);
        }
    }

    private void ApplyCueDockColumnLayout(bool isVisible)
    {
        if (WorkspaceGrid is null || WorkspaceGrid.ColumnDefinitions.Count < 3)
        {
            return;
        }

        ColumnDefinition dockCol = WorkspaceGrid.ColumnDefinitions[0];
        ColumnDefinition splitterCol = WorkspaceGrid.ColumnDefinitions[1];

        if (isVisible)
        {
            double width = Math.Clamp(_lastCueDockWidth, 320, 440);
            dockCol.MinWidth = 310;
            dockCol.MaxWidth = 460;
            dockCol.Width = new GridLength(width, GridUnitType.Pixel);
            splitterCol.Width = new GridLength(8, GridUnitType.Pixel);
        }
        else
        {
            if (dockCol.ActualWidth >= 300)
            {
                _lastCueDockWidth = dockCol.ActualWidth;
            }

            dockCol.MinWidth = 0;
            dockCol.MaxWidth = double.PositiveInfinity;
            dockCol.Width = new GridLength(0, GridUnitType.Pixel);
            splitterCol.Width = new GridLength(0, GridUnitType.Pixel);
        }
    }

    public void QueueStartupProjectOpen(string projectFilePath)
    {
        if (!string.IsNullOrWhiteSpace(projectFilePath))
        {
            _pendingStartupProjectPath = projectFilePath;
        }
    }

    private void OnMainWindowOpened(object? sender, EventArgs e)
    {
        PopulateMonitors(announceStatus: false, forceUpdate: true);
        _monitorWatchdogTimer.Start();

        if (!string.IsNullOrWhiteSpace(_pendingStartupProjectPath))
        {
            string startupPath = _pendingStartupProjectPath;
            _pendingStartupProjectPath = null;

            // Avvia il caricamento progetto subito dopo il primo render senza bloccare lo startup
            Dispatcher.UIThread.Post(
                () => _ = OpenProjectFromFilePathAsync(startupPath, confirmUnsaved: false),
                DispatcherPriority.Background);
        }

        // Controllo aggiornamenti & avvisi una sola volta all'avvio in background (zero polling durante la diretta)
        if (_boundViewModel?.CheckUpdatesOnStartup == true)
        {
            Dispatcher.UIThread.Post(
                () => _ = RunStartupUpdateCheckAsync(),
                DispatcherPriority.Background);
        }
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        if (_boundViewModel is null || _isWindowClosed)
        {
            return;
        }

        UpdateCheckResult? result = await _boundViewModel.CheckForUpdatesAsync(isManual: false);
        if (_isWindowClosed || _boundViewModel is null || result is null || !result.Succeeded)
        {
            return;
        }

        if (_isShowingUpdateOrNoticeDialog)
        {
            return;
        }

        _isShowingUpdateOrNoticeDialog = true;
        try
        {
            if (result.IsUpdateAvailable)
            {
                bool shouldCloseApp = await ShowUpdateDialogCoreAsync(result);
                if (shouldCloseApp)
                {
                    _allowCloseAfterDirtyCheck = true;
                    Close();
                    return;
                }
            }

            if (!_isWindowClosed && _boundViewModel.ActiveNotices.Count > 0)
            {
                await ShowNoticesDialogCoreAsync(_boundViewModel.ActiveNotices);
            }
        }
        finally
        {
            _isShowingUpdateOrNoticeDialog = false;
        }
    }

    private async void OnOpenUpdateDialogRequested(UpdateCheckResult result)
    {
        if (_boundViewModel is null || _isWindowClosed || _isShowingUpdateOrNoticeDialog)
        {
            return;
        }

        _isShowingUpdateOrNoticeDialog = true;
        try
        {
            bool shouldCloseApp = await ShowUpdateDialogCoreAsync(result);
            if (shouldCloseApp)
            {
                _allowCloseAfterDirtyCheck = true;
                Close();
            }
        }
        finally
        {
            _isShowingUpdateOrNoticeDialog = false;
        }
    }

    private async void OnOpenNoticesDialogRequested(IReadOnlyList<RemoteNotice> notices)
    {
        if (_boundViewModel is null || _isWindowClosed || _isShowingUpdateOrNoticeDialog || notices.Count == 0)
        {
            return;
        }

        _isShowingUpdateOrNoticeDialog = true;
        try
        {
            await ShowNoticesDialogCoreAsync(notices);
        }
        finally
        {
            _isShowingUpdateOrNoticeDialog = false;
        }
    }

    private async Task<bool> ShowUpdateDialogCoreAsync(UpdateCheckResult result)
    {
        var dialog = new UpdateNotificationDialog(result);
        UpdateDialogOutcome outcome = await dialog.ShowDialog<UpdateDialogOutcome>(this);
        return outcome == UpdateDialogOutcome.CloseApplication;
    }

    private async Task ShowNoticesDialogCoreAsync(IReadOnlyList<RemoteNotice> notices)
    {
        var dialog = new StartupNoticesDialog(notices);
        IReadOnlyList<string>? dismissedIds = await dialog.ShowDialog<IReadOnlyList<string>?>(this);
        if (dismissedIds is not null && dismissedIds.Count > 0)
        {
            _boundViewModel?.DismissNotices(dismissedIds);
        }
    }

    private void OnMonitorRefreshRequested()
    {
        PopulateMonitors(announceStatus: true, forceUpdate: true);
    }

    private void OnMonitorWatchdogTick(object? sender, EventArgs e)
    {
        PopulateMonitors(announceStatus: false, forceUpdate: false);
    }

    // =========================================================================
    // SCORCIATOIE TASTIERA BROADCAST (NON INVASIVE)
    // =========================================================================

    private void OnMainWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (_boundViewModel is null || _isHandlingProjectAction || !IsActive)
        {
            return;
        }

        KeyModifiers mods = e.KeyModifiers;
        bool ctrl = mods.HasFlag(KeyModifiers.Control);
        bool shift = mods.HasFlag(KeyModifiers.Shift);
        bool alt = mods.HasFlag(KeyModifiers.Alt);

        // Scorciatoie SAFE LOCK (Ctrl+L) e Progetto (Ctrl+N / Ctrl+O / Ctrl+S / Ctrl+Shift+S)
        if (ctrl && !alt)
        {
            if (e.Key == Key.L && !shift)
            {
                e.Handled = true;
                _boundViewModel.ToggleSafeLockCommand.Execute(null);
                return;
            }

            if (e.Key == Key.S && shift)
            {
                e.Handled = true;
                OnSaveProjectAsRequested();
                return;
            }

            if (e.Key == Key.S && !shift)
            {
                e.Handled = true;
                OnSaveProjectRequested();
                return;
            }

            if (e.Key == Key.O && !shift)
            {
                e.Handled = true;
                if (_boundViewModel.IsSafeLocked)
                {
                    _boundViewModel.RequestOpenProjectCommand.Execute(null);
                    return;
                }

                OnOpenProjectRequested();
                return;
            }

            if (e.Key == Key.N && !shift)
            {
                e.Handled = true;
                if (_boundViewModel.IsSafeLocked)
                {
                    _boundViewModel.RequestNewProjectCommand.Execute(null);
                    return;
                }

                OnNewProjectRequested();
                return;
            }
        }

        // Nessun modificatore per i tasti regia
        if (ctrl || alt || shift)
        {
            return;
        }

        if (e.Key == Key.F12)
        {
            e.Handled = true;
            _boundViewModel.ToggleFtbCommand.Execute(null);
            return;
        }

        // Scorciatoia SPAZIO protetta (fase Tunnel):
        // - Con Cue Dock aperto: esegue Cue GO (solo se nessun dialog/controllo input focalizzato e Standby valido)
        // - Con Cue Dock chiuso: esegue FADE come in modalità switcher libero
        if (e.Key == Key.Space)
        {
            if (HasOpenChildOrModalDialog() || IsInputOrSelectionControlFocused(e.Source))
            {
                return;
            }

            if (_boundViewModel.CueDock.IsCueDockVisible)
            {
                // Consuma sempre SPAZIO con scaletta aperta (anche a fine scaletta / Standby null)
                // per evitare ricadute accidentali sul fallback FADE o su controlli focalizzati.
                e.Handled = true;
                if (_boundViewModel.CueDock.CanGo && _boundViewModel.CueDock.GoCommand.CanExecute(null))
                {
                    _boundViewModel.CueDock.GoCommand.Execute(null);
                }

                return;
            }

            e.Handled = true;
            if (_boundViewModel.FadeCommand.CanExecute(null))
            {
                _boundViewModel.FadeCommand.Execute(null);
            }

            return;
        }

        // Disattiva Invio se il focus è dentro una TextBox o un menu ComboBox aperto
        if (IsTextInputOrDropdownFocused(e.Source))
        {
            return;
        }

        if (e.Key == Key.Enter || e.Key == Key.Return)
        {
            e.Handled = true;
            if (_boundViewModel.CutCommand.CanExecute(null))
            {
                _boundViewModel.CutCommand.Execute(null);
            }
        }
    }

    private bool HasOpenChildOrModalDialog()
    {
        if (_isShowingUpdateOrNoticeDialog || _isHandlingProjectAction)
        {
            return true;
        }

        foreach (Window owned in OwnedWindows)
        {
            if (owned.IsVisible)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsInputOrSelectionControlFocused(object? eventSource)
    {
        if (IsProtectedInputControl(eventSource))
        {
            return true;
        }

        IInputElement? focused = FocusManager?.GetFocusedElement();
        return IsProtectedInputControl(focused);
    }

    private static bool IsProtectedInputControl(object? candidate)
    {
        if (candidate is TextBox or NumericUpDown or ComboBox or AutoCompleteBox or Slider or CheckBox or ToggleSwitch)
        {
            return true;
        }

        if (candidate is Visual visual)
        {
            if (visual.FindAncestorOfType<TextBox>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<NumericUpDown>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<ComboBox>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<Slider>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<CheckBox>(includeSelf: true) is not null ||
                visual.FindAncestorOfType<ToggleSwitch>(includeSelf: true) is not null)
            {
                return true;
            }
        }

        return false;
    }

    private bool IsTextInputOrDropdownFocused(object? eventSource)
    {
        if (eventSource is TextBox)
        {
            return true;
        }

        if (eventSource is Visual srcVisual)
        {
            if (srcVisual.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            {
                return true;
            }

            var combo = srcVisual.FindAncestorOfType<ComboBox>(includeSelf: true);
            if (combo is not null && combo.IsDropDownOpen)
            {
                return true;
            }
        }

        var focused = FocusManager?.GetFocusedElement();
        if (focused is TextBox)
        {
            return true;
        }

        if (focused is Visual focusedVisual)
        {
            if (focusedVisual.FindAncestorOfType<TextBox>(includeSelf: true) is not null)
            {
                return true;
            }

            var combo = focusedVisual.FindAncestorOfType<ComboBox>(includeSelf: true);
            if (combo is not null && combo.IsDropDownOpen)
            {
                return true;
            }
        }

        return false;
    }

    // =========================================================================
    // GESTIONE PROGETTI .khv / .khv.json + PROTEZIONE MODIFICHE NON SALVATE
    // =========================================================================

    private async void OnNewProjectRequested()
    {
        if (_boundViewModel is null || _isHandlingProjectAction)
        {
            return;
        }

        _isHandlingProjectAction = true;
        try
        {
            if (!await ConfirmUnsavedChangesAsync())
            {
                return;
            }

            _boundViewModel.ResetToNewProject();
        }
        finally
        {
            _isHandlingProjectAction = false;
        }
    }

    private async void OnOpenProjectRequested()
    {
        if (_boundViewModel is null || StorageProvider is null || _isHandlingProjectAction)
        {
            return;
        }

        string? selectedPath = null;
        _isHandlingProjectAction = true;
        try
        {
            if (!await ConfirmUnsavedChangesAsync())
            {
                return;
            }

            IStorageFolder? startFolder = await ResolveDefaultProjectsFolderAsync();
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LocalizationService.Instance.Get("FilePicker_OpenProjectTitle"),
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
                FileTypeFilter = [CreateOpenProjectFileFilter(), CreateSaveProjectFileFilter(), CreateLegacyProjectFileFilter()]
            });

            selectedPath = files.FirstOrDefault()?.TryGetLocalPath();
        }
        finally
        {
            _isHandlingProjectAction = false;
        }

        if (!string.IsNullOrWhiteSpace(selectedPath))
        {
            await OpenProjectFromFilePathAsync(selectedPath, confirmUnsaved: false);
        }
    }

    private async Task OpenProjectFromFilePathAsync(string path, bool confirmUnsaved)
    {
        if (_boundViewModel is null || string.IsNullOrWhiteSpace(path) || _isHandlingProjectAction)
        {
            return;
        }

        _isHandlingProjectAction = true;
        try
        {
            if (confirmUnsaved && !await ConfirmUnsavedChangesAsync())
            {
                return;
            }

            ProjectLoadReport inspection;
            try
            {
                inspection = await _boundViewModel.InspectProjectFileAsync(path);
            }
            catch (Exception ex)
            {
                _boundViewModel.LogError("Project", $"Errore apertura progetto '{path}'", ex);
                _boundViewModel.IsStatusWarning = true;
                _boundViewModel.StatusMessage = LocalizationService.Instance.Format("Main_Status_ProjectOpenError", ex.Message);
                return;
            }

            IReadOnlyDictionary<string, string>? relinkedPaths = null;
            IReadOnlySet<string>? skippedIds = null;

            if (inspection.MissingMedia.Count > 0)
            {
                var relinkDialog = new MissingMediaDialog(inspection.MissingMedia);
                MissingMediaDialogResult? relinkResult = await relinkDialog.ShowDialog<MissingMediaDialogResult?>(this);
                if (relinkResult is null)
                {
                    _boundViewModel.StatusMessage = LocalizationService.Instance.Get("Main_Status_ProjectOpenCanceled");
                    return;
                }

                relinkedPaths = relinkResult.RelinkedPaths;
                skippedIds = relinkResult.SkippedSourceIds;
            }

            await _boundViewModel.ApplyLoadedProjectAsync(path, inspection.Document, relinkedPaths, skippedIds);
        }
        finally
        {
            _isHandlingProjectAction = false;
        }
    }

    private async void OnSaveProjectRequested()
    {
        if (_boundViewModel is null || _isHandlingProjectAction)
        {
            return;
        }

        _isHandlingProjectAction = true;
        try
        {
            await SaveProjectCoreAsync(forceSaveAs: false);
        }
        finally
        {
            _isHandlingProjectAction = false;
        }
    }

    private async void OnSaveProjectAsRequested()
    {
        if (_boundViewModel is null || _isHandlingProjectAction)
        {
            return;
        }

        _isHandlingProjectAction = true;
        try
        {
            await SaveProjectCoreAsync(forceSaveAs: true);
        }
        finally
        {
            _isHandlingProjectAction = false;
        }
    }

    private async Task<bool> SaveProjectCoreAsync(bool forceSaveAs)
    {
        if (_boundViewModel is null)
        {
            return false;
        }

        string? targetPath = forceSaveAs ? null : _boundViewModel.CurrentProjectPath;
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            if (StorageProvider is null)
            {
                return false;
            }

            string suggested;
            if (string.IsNullOrWhiteSpace(_boundViewModel.CurrentProjectPath))
            {
                string baseName = _boundViewModel.ProjectDisplayName;
                if (string.IsNullOrWhiteSpace(baseName) ||
                    string.Equals(baseName, "Senza titolo", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(baseName, "Untitled", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(baseName, LocalizationService.Instance.Get("Common_Untitled"), StringComparison.OrdinalIgnoreCase))
                {
                    suggested = LocalizationService.Instance.Get("Common_SuggestedProjectFileName");
                }
                else
                {
                    foreach (char invalid in Path.GetInvalidFileNameChars())
                    {
                        baseName = baseName.Replace(invalid, '_');
                    }

                    suggested = baseName.EndsWith(".khv", StringComparison.OrdinalIgnoreCase)
                        ? baseName
                        : $"{baseName}.khv";
                }
            }
            else
            {
                string existingName = Path.GetFileName(_boundViewModel.CurrentProjectPath);
                const string legacyExt = ".khv.json";
                suggested = existingName.EndsWith(legacyExt, StringComparison.OrdinalIgnoreCase)
                    ? $"{existingName[..^legacyExt.Length]}.khv"
                    : existingName;
            }

            IStorageFolder? startFolder = await ResolveDefaultProjectsFolderAsync();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = LocalizationService.Instance.Get("FilePicker_SaveProjectTitle"),
                SuggestedFileName = suggested,
                DefaultExtension = "khv",
                SuggestedStartLocation = startFolder,
                FileTypeChoices = [CreateSaveProjectFileFilter(), CreateLegacyProjectFileFilter()]
            });

            targetPath = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return false;
            }

            if (!targetPath.EndsWith(".khv", StringComparison.OrdinalIgnoreCase) &&
                !targetPath.EndsWith(".khv.json", StringComparison.OrdinalIgnoreCase))
            {
                targetPath = $"{targetPath}.khv";
            }
        }

        return await _boundViewModel.SaveProjectToFileAsync(targetPath);
    }

    private async Task<bool> ConfirmUnsavedChangesAsync()
    {
        if (_boundViewModel is null || !_boundViewModel.IsDirty)
        {
            return true;
        }

        var dialog = new UnsavedChangesDialog(_boundViewModel.ProjectDisplayName);
        UnsavedChangesChoice choice = await dialog.ShowDialog<UnsavedChangesChoice>(this);

        return choice switch
        {
            UnsavedChangesChoice.Discard => true,
            UnsavedChangesChoice.Save => await SaveProjectCoreAsync(forceSaveAs: false),
            _ => false
        };
    }

    private async void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowCloseAfterDirtyCheck || _boundViewModel is null || !_boundViewModel.IsDirty || !_boundViewModel.ConfirmOnCloseIfDirty)
        {
            return;
        }

        e.Cancel = true;
        if (_isHandlingProjectAction)
        {
            return;
        }

        _isHandlingProjectAction = true;
        try
        {
            bool canClose = await ConfirmUnsavedChangesAsync();
            if (canClose)
            {
                _allowCloseAfterDirtyCheck = true;
                Close();
            }
        }
        finally
        {
            _isHandlingProjectAction = false;
        }
    }

    private void OnOpenDiagnosticsRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        if (_diagnosticsWindow is not null)
        {
            _diagnosticsWindow.Activate();
            return;
        }

        _diagnosticsWindow = new DiagnosticsWindow(
            _boundViewModel.GetDiagnosticsSnapshot,
            _boundViewModel.GetExtendedDiagnosticsSummary,
            _boundViewModel.LogDirectoryPath);

        _diagnosticsWindow.Closed += (_, _) => _diagnosticsWindow = null;
        _diagnosticsWindow.Show(this);
    }

    private async void OnOpenSettingsRequested(int initialTabIndex)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new SettingsWindow(_boundViewModel, initialTabIndex);
        await dialog.ShowDialog(this);
    }

    private async void OnRenameProjectRequested(string currentName)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        string initial = string.Equals(currentName, "Senza titolo", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(currentName, "Untitled", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(currentName, LocalizationService.Instance.Get("Common_Untitled"), StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : currentName;

        var dialog = new RenameSourceDialog(
            initial,
            windowTitle: LocalizationService.Instance.Get("Rename_ProjectWindowTitle"),
            headerTitle: LocalizationService.Instance.Get("Rename_ProjectHeaderTitle"),
            fieldLabel: LocalizationService.Instance.Get("Rename_ProjectFieldLabel"),
            watermark: LocalizationService.Instance.Get("Rename_ProjectWatermark"));

        string? newName = await dialog.ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(newName))
        {
            _boundViewModel.ApplyRenameProject(newName);
        }
    }

    private async Task<IStorageFolder?> ResolveDefaultProjectsFolderAsync()
    {
        if (StorageProvider is null || _boundViewModel is null)
        {
            return null;
        }

        string? folder = _boundViewModel.DefaultProjectsFolder;
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
        {
            return null;
        }

        try
        {
            return await StorageProvider.TryGetFolderFromPathAsync(folder);
        }
        catch
        {
            return null;
        }
    }

    private async void OnOpenKhTimerRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new KhTimerDialog(_boundViewModel);
        await dialog.ShowDialog(this);
    }

    private async void OnOpenWebRemoteRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new WebRemoteDialog(_boundViewModel);
        await dialog.ShowDialog(this);
    }

    private async void OnPickDskLogoRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("FilePicker_PickDskLogoTitle"),
            AllowMultiple = false,
            FileTypeFilter = [CreateImageFileFilter()]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _boundViewModel.SetDskLogoFromFile(path);
        }
    }

    // =========================================================================
    // AGGIUNTA SORGENTI DINAMICHE
    // =========================================================================

    private async void OnAddImageFileRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("FilePicker_PickImageTitle"),
            AllowMultiple = false,
            FileTypeFilter = [CreateImageFileFilter()]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _boundViewModel.ImportImageFromFile(path);
        }
    }

    private async void OnAddVideoFileRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("FilePicker_PickVideoTitle"),
            AllowMultiple = false,
            FileTypeFilter = [CreateVideoFileFilter()]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _boundViewModel.ImportVideoFromFile(path);
        }
    }

    private async void OnAddAudioFilesRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationService.Instance.Get("FilePicker_PickAudioTitle"),
            AllowMultiple = true,
            FileTypeFilter = [CreateAudioFileFilter()]
        });

        var localPaths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (localPaths.Count > 0)
        {
            _boundViewModel.ImportAudioFiles(localPaths);
        }
    }

    private async void OnRenameSourceRequested(string sourceId, string currentName)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new RenameSourceDialog(currentName);
        string? newName = await dialog.ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(newName))
        {
            _boundViewModel.ApplyRenameSource(sourceId, newName);
        }
    }

    private async void OnKhTimerPresetImportConflictRequested(
        IReadOnlyList<DskPresetItem> candidates,
        int newCount,
        int duplicateCount)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new KhTimerImportModeDialog(newCount, duplicateCount);
        KhTimerPresetImportMode choice = await dialog.ShowDialog<KhTimerPresetImportMode>(this);

        if (choice == KhTimerPresetImportMode.AddNewOnly)
        {
            _boundViewModel.ApplyKhTimerPresetImport(candidates, replaceExisting: false);
        }
        else if (choice == KhTimerPresetImportMode.ReplaceExisting)
        {
            _boundViewModel.ApplyKhTimerPresetImport(candidates, replaceExisting: true);
        }
    }

    private void OnContextualSourceNameDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_boundViewModel is not null && _boundViewModel.CanRenameActiveContextualSource)
        {
            _boundViewModel.RequestRenameContextualSourceCommand.Execute(null);
        }
    }

    private void OnContextualGainDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetContextualSourceGainCommand.Execute(null);
    }

    private void OnPreviewFaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPreviewAudioStripVolumeCommand.Execute(null);
    }

    private void OnProgramFaderDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetProgramAudioStripVolumeCommand.Execute(null);
    }

    private void OnDskLogoScaleDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetDskLogoScale();
    }

    private void OnDskLogoOpacityDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetDskLogoOpacity();
    }

    private void OnPipScaleDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPipScale();
    }

    private void OnPipCropLeftDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPipCropSide("Left");
    }

    private void OnPipCropRightDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPipCropSide("Right");
    }

    private void OnPipCropTopDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPipCropSide("Top");
    }

    private void OnPipCropBottomDoubleTapped(object? sender, TappedEventArgs e)
    {
        _boundViewModel?.ResetPipCropSide("Bottom");
    }

    private void OnProjectCaptionsGlossaryLostFocus(object? sender, RoutedEventArgs e)
    {
        _boundViewModel?.CommitProjectCaptionsGlossaryChanges();
    }

    private async void OnAddWindowCaptureRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new WindowPickerDialog(_boundViewModel.GetCapturableWindows);
        WindowPickerResult? result = await dialog.ShowDialog<WindowPickerResult?>(this);
        if (result is not null)
        {
            _boundViewModel.ImportWindowCapture(result.Target, result.CaptureCursor);
        }
    }

    private async void OnAddCameraRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new CameraPickerDialog(
            _boundViewModel.GetCameraDevicesAsync,
            _boundViewModel.GetAudioCaptureDevicesAsync);

        CameraPickerResult? result = await dialog.ShowDialog<CameraPickerResult?>(this);
        if (result is not null)
        {
            await _boundViewModel.ImportCameraAsync(
                result.Device,
                result.SelectedFormat,
                result.AudioCaptureDeviceId,
                result.FlipHorizontal);
        }
    }

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _boundViewModel?.BeginMediaSeek();
    }

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _boundViewModel?.CommitMediaSeek(MediaSeekSlider.Value);
    }

    private void OnSeekPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _boundViewModel?.CommitMediaSeek(MediaSeekSlider.Value);
    }

    // =========================================================================
    // RILEVAMENTO MONITOR & WATCHDOG HDMI/EDID
    // =========================================================================

    private void PopulateMonitors(bool announceStatus, bool forceUpdate)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var monitors = CaptureCurrentMonitors();
        bool changed = !AreMonitorListsEqual(_lastKnownMonitors, monitors);

        if (!forceUpdate && !changed)
        {
            return;
        }

        if (changed && _lastKnownMonitors.Count > 0)
        {
            _boundViewModel.LogInfo(
                "Watchdog",
                $"Configurazione display modificata: {_lastKnownMonitors.Count} -> {monitors.Count} monitor rilevati");
        }

        _lastKnownMonitors = monitors;
        _boundViewModel.UpdateMonitors(monitors, announceStatus);
    }

    private List<MonitorInfo> CaptureCurrentMonitors()
    {
        var monitors = new List<MonitorInfo>();
        var screens = Screens.All;

        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            monitors.Add(new MonitorInfo
            {
                Index = i + 1,
                DeviceName = string.IsNullOrWhiteSpace(s.DisplayName) ? $"Display {i + 1}" : s.DisplayName,
                X = s.Bounds.X,
                Y = s.Bounds.Y,
                Width = s.Bounds.Width,
                Height = s.Bounds.Height,
                Scaling = s.Scaling,
                IsPrimary = s.IsPrimary
            });
        }

        return monitors;
    }

    private static bool AreMonitorListsEqual(IReadOnlyList<MonitorInfo> a, IReadOnlyList<MonitorInfo> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            var ma = a[i];
            var mb = b[i];
            if (ma.Index != mb.Index ||
                !string.Equals(ma.DeviceName, mb.DeviceName, StringComparison.OrdinalIgnoreCase) ||
                ma.X != mb.X ||
                ma.Y != mb.Y ||
                ma.Width != mb.Width ||
                ma.Height != mb.Height ||
                ma.IsPrimary != mb.IsPrimary ||
                Math.Abs(ma.Scaling - mb.Scaling) > 0.001)
            {
                return false;
            }
        }

        return true;
    }

    private void OnOutputLiveStateChanged(bool isLive, MonitorInfo? monitor)
    {
        if (!isLive || monitor is null)
        {
            CloseOutputWindow(notifyViewModel: false);
            return;
        }

        if (_outputWindow is not null)
        {
            CloseOutputWindow(notifyViewModel: false);
        }

        _outputWindow = new OutputWindow
        {
            DataContext = _boundViewModel
        };

        _outputWindow.EscapePressed += OnOutputEscapePressed;
        _outputWindow.Closed += OnOutputWindowClosed;
        _outputWindow.ApplyMonitorBounds(monitor);
        _outputWindow.Show();
    }

    private void OnOutputEscapePressed()
    {
        _boundViewModel?.NotifyOutputClosedByEscape();
    }

    private void OnOutputWindowClosed(object? sender, EventArgs e)
    {
        if (_outputWindow is not null)
        {
            _outputWindow.EscapePressed -= OnOutputEscapePressed;
            _outputWindow.Closed -= OnOutputWindowClosed;
            _outputWindow = null;
        }

        _boundViewModel?.NotifyOutputClosedExternally();
        Activate();
    }

    private void CloseOutputWindow(bool notifyViewModel)
    {
        if (_outputWindow is null)
        {
            return;
        }

        var win = _outputWindow;
        _outputWindow = null;

        win.EscapePressed -= OnOutputEscapePressed;
        win.Closed -= OnOutputWindowClosed;
        win.Close();

        if (notifyViewModel)
        {
            _boundViewModel?.NotifyOutputClosedExternally();
        }
    }

    private void OnStageMonitorLiveStateChanged(bool isLive, MonitorInfo? monitor)
    {
        if (!isLive || monitor is null)
        {
            CloseStageMonitorWindow(notifyViewModel: false);
            return;
        }

        if (_stageMonitorWindow is not null)
        {
            _stageMonitorWindow.ApplyMonitorBounds(monitor);
            return;
        }

        _stageMonitorWindow = new StageMonitorWindow
        {
            DataContext = _boundViewModel
        };

        _stageMonitorWindow.EscapePressed += OnStageMonitorEscapePressed;
        _stageMonitorWindow.Closed += OnStageMonitorWindowClosed;
        _stageMonitorWindow.ApplyMonitorBounds(monitor);
        _stageMonitorWindow.Show();
    }

    private void OnStageMonitorEscapePressed()
    {
        _boundViewModel?.NotifyStageMonitorClosedByEscape();
    }

    private void OnStageMonitorWindowClosed(object? sender, EventArgs e)
    {
        if (_stageMonitorWindow is not null)
        {
            _stageMonitorWindow.EscapePressed -= OnStageMonitorEscapePressed;
            _stageMonitorWindow.Closed -= OnStageMonitorWindowClosed;
            _stageMonitorWindow = null;
        }

        _boundViewModel?.NotifyStageMonitorClosedExternally();
        Activate();
    }

    private void CloseStageMonitorWindow(bool notifyViewModel)
    {
        if (_stageMonitorWindow is null)
        {
            return;
        }

        var win = _stageMonitorWindow;
        _stageMonitorWindow = null;

        win.EscapePressed -= OnStageMonitorEscapePressed;
        win.Closed -= OnStageMonitorWindowClosed;
        win.Close();

        if (notifyViewModel)
        {
            _boundViewModel?.NotifyStageMonitorClosedExternally();
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        _isWindowClosed = true;
        _monitorWatchdogTimer.Stop();
        _monitorWatchdogTimer.Tick -= OnMonitorWatchdogTick;

        _diagnosticsWindow?.Close();
        _diagnosticsWindow = null;

        CloseOutputWindow(notifyViewModel: false);
        CloseStageMonitorWindow(notifyViewModel: false);
        _boundViewModel?.Dispose();
    }
}
