using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel principale della console di regia KHvision.
/// Coordina il compositor GPU Direct3D 11, il motore audio WASAPI,
/// le sorgenti dinamiche (Immagini + Video FFmpeg), il Media Transport e la telemetria live.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly ISourceProvider _sourceProvider;
    private readonly IVideoSwitcherEngine _switcherEngine;
    private readonly IAudioEngine _audioEngine;
    private readonly IProjectService _projectService;
    private readonly IAppLogger _logger;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly Stopwatch _clockWatch = Stopwatch.StartNew();

    private double _lastTickSeconds;
    private double _ftbBlinkAccumulator;
    private double _telemetryAccumulator;
    private long _lastPreviewFrameSeq;
    private long _lastProgramFrameSeq;
    private bool _suppressOutputEvent;
    private bool _suppressMonitorDirty;
    private bool _suppressAudioDeviceEvents;
    private bool _suppressTransportCallbacks;
    private bool _suppressWindowCaptureCallbacks;
    private bool _suppressCameraCallbacks;
    private bool _suppressDirtyTracking;
    private bool _isUserSeeking;
    private string? _activeTransportSourceId;
    private string? _activeWindowCaptureSourceId;
    private string? _activeCameraSourceId;
    private MonitorInfo? _activeLiveMonitor;
    private MonitorInfo? _disconnectedLiveMonitor;
    private bool _disposed;

    [ObservableProperty]
    private string? _currentProjectPath;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isStatusWarning;

    [ObservableProperty]
    private bool _isOutputWaitingReconnect;

    [ObservableProperty]
    private bool _isWindowCaptureReconnecting;

    [ObservableProperty]
    private MonitorInfo? _selectedMonitor;

    [ObservableProperty]
    private bool _isOutputLive;

    [ObservableProperty]
    private InputSource? _previewSource;

    [ObservableProperty]
    private InputSource? _programSource;

    [ObservableProperty]
    private double _transitionProgress = 1.0;

    [ObservableProperty]
    private bool _isTransitioning;

    [ObservableProperty]
    private int _fadeDurationMs = 500;

    [ObservableProperty]
    private bool _isFadeToBlack;

    [ObservableProperty]
    private bool _isFtbBlinkLit;

    [ObservableProperty]
    private long _previewFrameVersion;

    [ObservableProperty]
    private long _programFrameVersion;

    [ObservableProperty]
    private AudioMeterLevels _previewAudioLevels = AudioMeterLevels.Silent;

    [ObservableProperty]
    private AudioMeterLevels _programAudioLevels = AudioMeterLevels.Silent;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedMasterAudioDevice;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedCueAudioDevice;

    [ObservableProperty]
    private bool _isTestToneEnabled;

    // Stato Barra Media Transport
    [ObservableProperty]
    private bool _hasActiveMediaTransport;

    [ObservableProperty]
    private string _transportSourceName = "NESSUN VIDEO ATTIVO";

    [ObservableProperty]
    private string _transportBusTag = "—";

    [ObservableProperty]
    private bool _isTransportProgramBus;

    [ObservableProperty]
    private bool _isTransportPlaying;

    [ObservableProperty]
    private double _transportDurationSeconds = 1.0;

    [ObservableProperty]
    private double _transportPositionSeconds;

    [ObservableProperty]
    private string _transportElapsedDurationText = "00:00 / 00:00";

    [ObservableProperty]
    private string _transportRemainingText = "-00:00";

    [ObservableProperty]
    private bool _isTransportEndingSoon;

    [ObservableProperty]
    private bool _transportAutoStartOnLive = true;

    [ObservableProperty]
    private MediaEndAction _transportEndAction = MediaEndAction.HoldLastFrame;

    // Stato Barra Contestuale Cattura Finestra / App (WGC)
    [ObservableProperty]
    private bool _hasActiveWindowCaptureBar;

    [ObservableProperty]
    private string _windowCaptureName = string.Empty;

    [ObservableProperty]
    private string _windowCaptureBusTag = "—";

    [ObservableProperty]
    private bool _isWindowCaptureProgramBus;

    [ObservableProperty]
    private bool _isWindowCaptureSignalLost;

    [ObservableProperty]
    private bool _windowCaptureCursorEnabled;

    // Stato Barra Contestuale Telecamera / Capture Card HDMI
    [ObservableProperty]
    private bool _hasActiveCameraBar;

    [ObservableProperty]
    private string _cameraBarName = string.Empty;

    [ObservableProperty]
    private string _cameraBarBusTag = "—";

    [ObservableProperty]
    private bool _isCameraBarProgramBus;

    [ObservableProperty]
    private string _cameraBarResolutionText = string.Empty;

    [ObservableProperty]
    private bool _isCameraBarSignalLost;

    [ObservableProperty]
    private bool _cameraBarFlipHorizontal;

    [ObservableProperty]
    private bool _isCameraReconnecting;

    [ObservableProperty]
    private string _telemetryStatusText = "Engine: D3D11 Hardware | Initializing...";

    [ObservableProperty]
    private string _statusMessage = "Pronto · Compositor D3D11 (60fps) + Audio WASAPI attivi";

    [ObservableProperty]
    private string _clockText = DateTime.Now.ToString("HH:mm:ss");

    public MainWindowViewModel(
        ISourceProvider sourceProvider,
        IVideoSwitcherEngine switcherEngine,
        IAudioEngine audioEngine,
        IProjectService projectService,
        IAppLogger logger)
    {
        _sourceProvider = sourceProvider;
        _switcherEngine = switcherEngine;
        _audioEngine = audioEngine;
        _projectService = projectService;
        _logger = logger;

        AppVersionBadge = ResolveAppVersionBadge();

        var initialSources = _sourceProvider.GetInitialSources();
        foreach (var src in initialSources)
        {
            Sources.Add(new SourceTileViewModel(src, SelectPreviewSource));
        }

        // Avvio sicuro: SAFE SLATE in Program, TEST BARS in Preview
        var initialProgram = initialSources.FirstOrDefault(s => s.Kind == SourceKind.SafeSlate) ?? initialSources[0];
        var initialPreview = initialSources.FirstOrDefault(s => s.Kind == SourceKind.TestBars) ?? initialSources[0];
        _switcherEngine.Initialize(initialPreview, initialProgram);

        // Prealloca i due WriteableBitmap BGRA32 (640x360) riutilizzati per tutta la sessione
        var previewPixelSize = new PixelSize(_switcherEngine.PreviewFrameWidth, _switcherEngine.PreviewFrameHeight);
        var dpi = new Vector(96, 96);
        PreviewFrameBitmap = new WriteableBitmap(previewPixelSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
        ProgramFrameBitmap = new WriteableBitmap(previewPixelSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);

        PreviewAudioStrip = new AudioStripViewModel(AudioBusType.Preview, "PVW", "CUE", isProgramBus: false, _audioEngine);
        ProgramAudioStrip = new AudioStripViewModel(AudioBusType.Program, "PGM", "MASTER", isProgramBus: true, _audioEngine);
        PreviewAudioStrip.UserModified += MarkDirty;
        ProgramAudioStrip.UserModified += MarkDirty;

        // Sincronizzazione 60Hz dello switcher video -> motore audio WASAPI
        _switcherEngine.SwitcherStateUpdated += OnSwitcherStateUpdated;
        _switcherEngine.MediaAlert += OnMediaAlert;
        _switcherEngine.SourceSignalLost += OnSourceSignalLost;
        _switcherEngine.OutputFaulted += OnOutputFaulted;
        _audioEngine.AudioAlert += OnAudioEngineAlert;

        _audioEngine.IsTestToneEnabled = false;
        _audioEngine.Start();
        PopulateAudioDevices(announceStatus: false);

        _switcherEngine.Start();
        SyncSwitcherState();
        UpdateTelemetryText();

        // Loop UI ~30Hz
        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiRefreshTimer.Tick += OnUiTimerTick;
        _uiRefreshTimer.Start();
    }

    public event Action? MonitorRefreshRequested;
    public event Action<bool, MonitorInfo?>? OutputLiveStateChanged;
    public event Action? AddImageFileRequested;
    public event Action? AddVideoFileRequested;
    public event Action? AddWindowCaptureRequested;
    public event Action? AddCameraRequested;
    public event Action? NewProjectRequested;
    public event Action? OpenProjectRequested;
    public event Action? SaveProjectRequested;
    public event Action? SaveProjectAsRequested;
    public event Action? OpenDiagnosticsRequested;

    public string AppVersionBadge { get; }
    public string LogDirectoryPath => _logger.LogDirectoryPath;

    public string ProjectDisplayName => string.IsNullOrWhiteSpace(CurrentProjectPath)
        ? "Senza titolo"
        : Path.GetFileName(CurrentProjectPath);

    public string ProjectTitleBadge => IsDirty ? $"{ProjectDisplayName}*" : ProjectDisplayName;
    public string WindowTitle => $"KHvision — {ProjectTitleBadge}";

    public ObservableCollection<MonitorInfo> AvailableMonitors { get; } = [];
    public ObservableCollection<SourceTileViewModel> Sources { get; } = [];
    public ObservableCollection<AudioDeviceInfo> MasterAudioDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> CueAudioDevices { get; } = [];

    public WriteableBitmap PreviewFrameBitmap { get; }
    public WriteableBitmap ProgramFrameBitmap { get; }

    public AudioStripViewModel PreviewAudioStrip { get; }
    public AudioStripViewModel ProgramAudioStrip { get; }

    public string OutputLiveLabel => IsOutputWaitingReconnect
        ? "HDMI ATTESA..."
        : (IsOutputLive ? "OUTPUT LIVE: ON" : "OUTPUT LIVE: OFF");

    public string TargetOutputResolution => SelectedMonitor is not null
        ? $"Target Output: {SelectedMonitor.ResolutionText} (Display {SelectedMonitor.Index})"
        : "Target Output: Nessun monitor";

    public string PreviewHeaderName => PreviewSource?.Name ?? "—";
    public string ProgramHeaderName => ProgramSource?.Name ?? "—";
    public string ProgramStateBadge => IsFadeToBlack ? "FTB" : "ON AIR";

    public bool IsFade300Selected => FadeDurationMs == 300;
    public bool IsFade500Selected => FadeDurationMs == 500;
    public bool IsFade1000Selected => FadeDurationMs == 1000;

    public string TransportPlayPauseLabel => IsTransportPlaying ? "PAUSE" : "PLAY";
    public bool IsEndActionHold => TransportEndAction == MediaEndAction.HoldLastFrame;
    public bool IsEndActionLoop => TransportEndAction == MediaEndAction.Loop;
    public bool IsEndActionSafe => TransportEndAction == MediaEndAction.FadeToSafeSlate;

    public bool ShowMediaTransportBar => !HasActiveWindowCaptureBar && !HasActiveCameraBar;
    public string WindowCaptureStatusText => IsWindowCaptureSignalLost ? "FINESTRA CHIUSA / OFFLINE" : "LIVE · WGC 60FPS";
    public string WindowCaptureCursorLabel => WindowCaptureCursorEnabled ? "CURSORE ON" : "CURSORE OFF";
    public bool CanToggleWindowCaptureCursor => !IsWindowCaptureSignalLost;
    public string WindowCaptureReconnectLabel => IsWindowCaptureReconnecting ? "CONN..." : "RICONNETTI";
    public bool CanReconnectWindowCapture => !IsWindowCaptureReconnecting;

    public string CameraBarStatusText => IsCameraBarSignalLost ? "SEGNALE PERSO" : "LIVE";
    public string CameraReconnectLabel => IsCameraReconnecting ? "CONN..." : "RICONNETTI";
    public bool CanReconnectCamera => !IsCameraReconnecting;

    public DiagnosticsSnapshot GetDiagnosticsSnapshot() => _switcherEngine.GetDiagnosticsSnapshot();

    public void LogInfo(string category, string message) => _logger.Info(category, message);
    public void LogWarn(string category, string message) => _logger.Warn(category, message);
    public void LogError(string category, string message, Exception? ex = null) => _logger.Error(category, message, ex);

    public void AttachOutputWindow(nint hwnd, int width, int height) =>
        _switcherEngine.AttachOutputWindow(hwnd, width, height);

    public void ResizeOutputWindow(int width, int height) =>
        _switcherEngine.ResizeOutputWindow(width, height);

    public void DetachOutputWindow() =>
        _switcherEngine.DetachOutputWindow();

    public void ImportImageFromFile(string filePath)
    {
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = _switcherEngine.AddImageSource(filePath, nextSlot);

        if (!result.Success || result.Source is null)
        {
            StatusMessage = result.ErrorMessage ?? "Errore durante il caricamento dell'immagine.";
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        MarkDirty();
        SetStatus($"Immagine aggiunta in PREVIEW: {result.Source.Name} ({result.Source.SourceWidth}x{result.Source.SourceHeight})");
    }

    public void ImportVideoFromFile(string filePath)
    {
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = _switcherEngine.AddVideoSource(filePath, nextSlot);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? "Errore durante il caricamento del video.", isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        MarkDirty();
        SetStatus($"Video caricato in PREVIEW: {result.Source.Name} ({result.Source.TechnicalSpec})");
    }

    public IReadOnlyList<WindowCaptureTarget> GetCapturableWindows() =>
        _switcherEngine.GetCapturableWindows();

    public void ImportWindowCapture(WindowCaptureTarget target, bool captureCursor)
    {
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = _switcherEngine.AddWindowCaptureSource(target, nextSlot, captureCursor);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? "Errore durante l'avvio della cattura finestra WGC.", isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        long thumbVer = _switcherEngine.GetSourceThumbnailVersion(result.Source.Id);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        MarkDirty();
        SetStatus($"Finestra aggiunta in PREVIEW (WGC 60fps): {target.ProcessName} — {target.Title}");
    }

    public Task<IReadOnlyList<CameraDeviceInfo>> GetCameraDevicesAsync(CancellationToken ct = default) =>
        _switcherEngine.GetCameraDevicesAsync(ct);

    public IReadOnlyList<AudioCaptureDeviceInfo> GetAudioCaptureDevices() =>
        _audioEngine.GetCaptureDevices();

    public async Task ImportCameraAsync(
        CameraDeviceInfo device,
        CameraFormatOption? format,
        string? audioCaptureDeviceId,
        bool flipHorizontal)
    {
        SetStatus($"Avvio telecamera '{device.DisplayName}'...");
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = await _switcherEngine.AddCameraSourceAsync(
            device,
            nextSlot,
            format,
            audioCaptureDeviceId,
            flipHorizontal);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? "Errore durante l'apertura della telecamera.", isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        long thumbVer = _switcherEngine.GetSourceThumbnailVersion(result.Source.Id);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        MarkDirty();
        SetStatus($"Telecamera aggiunta in PREVIEW: {result.Source.Name} ({result.Source.TechnicalSpec})");
    }

    // =========================================================================
    // GESTIONE PROGETTI .khv.json (NUOVO / APRI / SALVA / VERIFICA INTEGRITÀ)
    // =========================================================================

    public void ResetToNewProject()
    {
        _suppressDirtyTracking = true;
        try
        {
            _switcherEngine.ClearUserSources();
            RemoveAllUserTiles();

            var safeSlate = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.SafeSlate)?.Source;
            var testBars = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.TestBars)?.Source;
            if (safeSlate is not null && testBars is not null)
            {
                _switcherEngine.Initialize(testBars, safeSlate);
            }

            FadeDurationMs = 500;
            PreviewAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: true);
            ProgramAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: true);

            CurrentProjectPath = null;
            IsDirty = false;
            SyncSwitcherState();
            UpdateMediaTransportState();
            _logger.Info("Project", "Nuovo progetto pulito inizializzato");
            SetStatus("Nuovo progetto pronto — sorgenti utente azzerate in sicurezza su SAFE SLATE");
        }
        finally
        {
            _suppressDirtyTracking = false;
        }
    }

    public ProjectDocument BuildProjectDocument(string targetFilePath)
    {
        string projName = Path.GetFileName(targetFilePath);
        const string ext = ".khv.json";
        if (projName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
        {
            projName = projName[..^ext.Length];
        }
        else
        {
            projName = Path.GetFileNameWithoutExtension(projName);
        }

        var monitor = SelectedMonitor;
        var masterDev = SelectedMasterAudioDevice;
        var cueDev = SelectedCueAudioDevice;

        var doc = new ProjectDocument
        {
            SchemaVersion = 1,
            ProjectName = string.IsNullOrWhiteSpace(projName) ? "Progetto KHvision" : projName,
            SavedAtUtc = DateTime.UtcNow,
            OutputPreferences = new ProjectOutputPreferences
            {
                PreferredMonitorName = monitor?.DeviceName,
                PreferredMonitorWidth = monitor?.Width ?? 1920,
                PreferredMonitorHeight = monitor?.Height ?? 1080,
                PreferredMonitorX = monitor?.X ?? 0,
                PreferredMonitorY = monitor?.Y ?? 0,
                TransitionDurationMs = FadeDurationMs
            },
            AudioPreferences = new ProjectAudioPreferences
            {
                MasterDeviceId = masterDev?.Id,
                MasterDeviceName = masterDev?.Name,
                CueDeviceId = cueDev?.Id,
                CueDeviceName = cueDev?.Name,
                PgmVolume = Math.Clamp(ProgramAudioStrip.VolumePercent / 100.0, 0.0, 1.0),
                PgmMuted = ProgramAudioStrip.IsMuted,
                PgmAfv = ProgramAudioStrip.AudioFollowsVideo,
                PvwVolume = Math.Clamp(PreviewAudioStrip.VolumePercent / 100.0, 0.0, 1.0),
                PvwMuted = PreviewAudioStrip.IsMuted,
                PvwAfv = PreviewAudioStrip.AudioFollowsVideo
            }
        };

        foreach (var tile in Sources)
        {
            InputSource src = tile.Source;
            if (src.IsSystemSource)
            {
                continue;
            }

            switch (src.Kind)
            {
                case SourceKind.Image:
                    doc.Sources.Add(new ProjectSourceEntry
                    {
                        Id = src.Id,
                        Name = src.Name,
                        Kind = ProjectSourceKind.Image,
                        AbsolutePath = src.FilePath,
                        RelativePath = _projectService.ComputeRelativePath(targetFilePath, src.FilePath)
                    });
                    break;

                case SourceKind.Media:
                    var transport = _switcherEngine.GetMediaTransportState(src.Id);
                    doc.Sources.Add(new ProjectSourceEntry
                    {
                        Id = src.Id,
                        Name = src.Name,
                        Kind = ProjectSourceKind.Video,
                        AbsolutePath = src.FilePath,
                        RelativePath = _projectService.ComputeRelativePath(targetFilePath, src.FilePath),
                        AutoStartOnLive = transport?.AutoStartOnLive ?? src.AutoStartOnLive,
                        EndAction = transport?.EndAction ?? src.EndAction
                    });
                    break;

                case SourceKind.AppCapture:
                    doc.Sources.Add(new ProjectSourceEntry
                    {
                        Id = src.Id,
                        Name = src.Name,
                        Kind = ProjectSourceKind.WindowCapture,
                        WindowProcessName = src.WindowProcessName,
                        WindowTitle = src.WindowTitle,
                        CaptureCursor = _switcherEngine.GetWindowCaptureCursor(src.Id)
                    });
                    break;

                case SourceKind.Camera:
                    doc.Sources.Add(new ProjectSourceEntry
                    {
                        Id = src.Id,
                        Name = src.Name,
                        Kind = ProjectSourceKind.Camera,
                        CameraDeviceId = src.DeviceId,
                        CameraDisplayName = src.CameraDisplayName ?? src.Name,
                        PreferredFormatId = src.PreferredFormatId,
                        AudioCaptureDeviceId = src.AudioCaptureDeviceId,
                        FlipHorizontal = _switcherEngine.GetCameraFlipHorizontal(src.Id)
                    });
                    break;
            }
        }

        return doc;
    }

    public async Task<bool> SaveProjectToFileAsync(string filePath)
    {
        try
        {
            ProjectDocument doc = BuildProjectDocument(filePath);
            await _projectService.SaveAsync(filePath, doc);
            CurrentProjectPath = Path.GetFullPath(filePath);
            IsDirty = false;
            SetStatus($"Progetto salvato: {ProjectDisplayName} ({doc.Sources.Count} sorgenti utente)");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Project", $"Salvataggio fallito su '{filePath}'", ex);
            SetStatus($"Errore salvataggio progetto: {ex.Message}", isWarning: true);
            return false;
        }
    }

    public async Task<ProjectLoadReport> InspectProjectFileAsync(string filePath)
    {
        ProjectDocument doc = await _projectService.LoadAsync(filePath);
        var missing = new List<MissingMediaItem>();

        foreach (var entry in doc.Sources)
        {
            if (entry.Kind is not (ProjectSourceKind.Image or ProjectSourceKind.Video))
            {
                continue;
            }

            string? resolved = _projectService.ResolveMediaPath(filePath, entry.RelativePath, entry.AbsolutePath);
            if (resolved is null)
            {
                string original = !string.IsNullOrWhiteSpace(entry.AbsolutePath)
                    ? entry.AbsolutePath
                    : (entry.RelativePath ?? entry.Name);

                missing.Add(new MissingMediaItem(
                    SourceId: string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id,
                    SourceName: string.IsNullOrWhiteSpace(entry.Name) ? Path.GetFileNameWithoutExtension(original) : entry.Name,
                    Kind: entry.Kind,
                    OriginalPath: original,
                    RelativePath: entry.RelativePath));
            }
        }

        return new ProjectLoadReport(filePath, doc, missing, []);
    }

    public async Task<ProjectLoadReport> ApplyLoadedProjectAsync(
        string filePath,
        ProjectDocument doc,
        IReadOnlyDictionary<string, string>? relinkedPaths = null,
        IReadOnlySet<string>? skippedSourceIds = null)
    {
        var warnings = new List<string>();
        var missingFinal = new List<MissingMediaItem>();

        _suppressDirtyTracking = true;
        try
        {
            SetStatus($"Caricamento progetto '{Path.GetFileName(filePath)}'...");

            // 1. Pulizia deterministica di tutte le sorgenti utente esistenti (zero leak D3D11/FFmpeg/WGC/Camera)
            _switcherEngine.ClearUserSources();
            RemoveAllUserTiles();

            // 2. Preferenze Output (Fade duration + monitor preferito)
            int duration = doc.OutputPreferences.TransitionDurationMs;
            FadeDurationMs = duration is 300 or 500 or 1000 ? duration : 500;

            ApplyPreferredMonitorFromProject(doc.OutputPreferences, warnings);

            // 3. Preferenze Audio WASAPI (dispositivi + fader/mute/AFV)
            ApplyAudioPreferencesFromProject(doc.AudioPreferences, warnings);

            // 4. Pre-enumerazione finestre e telecamere una sola volta per caricamento rapido
            IReadOnlyList<WindowCaptureTarget>? openWindows = doc.Sources.Any(s => s.Kind == ProjectSourceKind.WindowCapture)
                ? _switcherEngine.GetCapturableWindows()
                : null;

            IReadOnlyList<CameraDeviceInfo>? cameras = doc.Sources.Any(s => s.Kind == ProjectSourceKind.Camera)
                ? await _switcherEngine.GetCameraDevicesAsync()
                : null;

            IReadOnlyList<AudioCaptureDeviceInfo>? audioCaptures = doc.Sources.Any(s => s.Kind == ProjectSourceKind.Camera && !string.IsNullOrWhiteSpace(s.AudioCaptureDeviceId))
                ? _audioEngine.GetCaptureDevices()
                : null;

            int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;

            foreach (var entry in doc.Sources)
            {
                string entryId = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id;

                if (skippedSourceIds is not null && skippedSourceIds.Contains(entryId))
                {
                    warnings.Add($"File mancante saltato: '{entry.Name}'");
                    continue;
                }

                switch (entry.Kind)
                {
                    case ProjectSourceKind.Image:
                    {
                        string? resolvedPath = null;
                        if (relinkedPaths is not null && relinkedPaths.TryGetValue(entryId, out string? relinked))
                        {
                            resolvedPath = relinked;
                        }
                        else
                        {
                            resolvedPath = _projectService.ResolveMediaPath(filePath, entry.RelativePath, entry.AbsolutePath);
                        }

                        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                        {
                            string orig = entry.AbsolutePath ?? entry.RelativePath ?? entry.Name;
                            missingFinal.Add(new MissingMediaItem(entryId, entry.Name, ProjectSourceKind.Image, orig, entry.RelativePath));
                            warnings.Add($"Immagine non trovata: '{entry.Name}'");
                            continue;
                        }

                        var res = _switcherEngine.AddImageSource(resolvedPath, nextSlot, entry.Name, entryId);
                        if (res.Success && res.Source is not null)
                        {
                            _switcherEngine.TryGetSourceThumbnail(res.Source.Id, out byte[] thumb, out int tw, out int th);
                            Sources.Add(new SourceTileViewModel(res.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th));
                            nextSlot++;
                        }
                        else
                        {
                            warnings.Add($"Immagine '{entry.Name}': {res.ErrorMessage}");
                        }

                        break;
                    }

                    case ProjectSourceKind.Video:
                    {
                        string? resolvedPath = null;
                        if (relinkedPaths is not null && relinkedPaths.TryGetValue(entryId, out string? relinked))
                        {
                            resolvedPath = relinked;
                        }
                        else
                        {
                            resolvedPath = _projectService.ResolveMediaPath(filePath, entry.RelativePath, entry.AbsolutePath);
                        }

                        if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                        {
                            string orig = entry.AbsolutePath ?? entry.RelativePath ?? entry.Name;
                            missingFinal.Add(new MissingMediaItem(entryId, entry.Name, ProjectSourceKind.Video, orig, entry.RelativePath));
                            warnings.Add($"Video non trovato: '{entry.Name}'");
                            continue;
                        }

                        var res = _switcherEngine.AddVideoSource(
                            resolvedPath,
                            nextSlot,
                            entry.AutoStartOnLive,
                            entry.EndAction,
                            entry.Name,
                            entryId);

                        if (res.Success && res.Source is not null)
                        {
                            _switcherEngine.TryGetSourceThumbnail(res.Source.Id, out byte[] thumb, out int tw, out int th);
                            Sources.Add(new SourceTileViewModel(res.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th));
                            nextSlot++;
                        }
                        else
                        {
                            warnings.Add($"Video '{entry.Name}': {res.ErrorMessage}");
                        }

                        break;
                    }

                    case ProjectSourceKind.WindowCapture:
                    {
                        WindowCaptureTarget? winMatch = MatchWindowTarget(openWindows ?? [], entry.WindowProcessName, entry.WindowTitle);
                        SourceOperationResult res;
                        if (winMatch is not null)
                        {
                            res = _switcherEngine.AddWindowCaptureSource(winMatch, nextSlot, entry.CaptureCursor, entry.Name, entryId);
                            if (!res.Success)
                            {
                                warnings.Add($"Finestra '{entry.Name}' non catturabile: caricata come OFFLINE");
                                res = _switcherEngine.AddOfflineWindowCapturePlaceholder(
                                    entry.WindowProcessName ?? string.Empty,
                                    entry.WindowTitle ?? entry.Name,
                                    nextSlot,
                                    entry.CaptureCursor,
                                    entry.Name,
                                    entryId);
                            }
                        }
                        else
                        {
                            warnings.Add($"Finestra non ancora aperta ('{entry.Name}'): slot pronto in stato OFFLINE");
                            res = _switcherEngine.AddOfflineWindowCapturePlaceholder(
                                entry.WindowProcessName ?? string.Empty,
                                entry.WindowTitle ?? entry.Name,
                                nextSlot,
                                entry.CaptureCursor,
                                entry.Name,
                                entryId);
                        }

                        if (res.Success && res.Source is not null)
                        {
                            _switcherEngine.TryGetSourceThumbnail(res.Source.Id, out byte[] thumb, out int tw, out int th);
                            long thumbVer = _switcherEngine.GetSourceThumbnailVersion(res.Source.Id);
                            Sources.Add(new SourceTileViewModel(res.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer));
                            nextSlot++;
                        }

                        break;
                    }

                    case ProjectSourceKind.Camera:
                    {
                        CameraDeviceInfo? camMatch = MatchCameraDevice(cameras ?? [], entry.CameraDeviceId, entry.CameraDisplayName);
                        SourceOperationResult res;
                        if (camMatch is not null)
                        {
                            CameraFormatOption? fmt = !string.IsNullOrWhiteSpace(entry.PreferredFormatId)
                                ? camMatch.SupportedFormats.FirstOrDefault(f => string.Equals(f.FormatId, entry.PreferredFormatId, StringComparison.OrdinalIgnoreCase))
                                : null;

                            string? audioId = entry.AudioCaptureDeviceId;
                            if (!string.IsNullOrWhiteSpace(audioId) &&
                                audioCaptures is not null &&
                                !audioCaptures.Any(a => string.Equals(a.Id, audioId, StringComparison.OrdinalIgnoreCase)))
                            {
                                warnings.Add($"Audio ingresso camera '{entry.Name}' non trovato: disabilitato");
                                audioId = null;
                            }

                            res = await _switcherEngine.AddCameraSourceAsync(
                                camMatch,
                                nextSlot,
                                fmt ?? camMatch.RecommendedFormat,
                                audioId,
                                entry.FlipHorizontal,
                                entry.Name,
                                entryId);

                            if (!res.Success)
                            {
                                warnings.Add($"Telecamera '{entry.Name}' occupata o non avviabile: caricata come OFFLINE");
                                res = _switcherEngine.AddOfflineCameraPlaceholder(
                                    entry.CameraDeviceId ?? camMatch.DeviceId,
                                    entry.CameraDisplayName ?? camMatch.DisplayName,
                                    nextSlot,
                                    entry.PreferredFormatId,
                                    entry.AudioCaptureDeviceId,
                                    entry.FlipHorizontal,
                                    entry.Name,
                                    entryId);
                            }
                        }
                        else
                        {
                            warnings.Add($"Telecamera non collegata ('{entry.CameraDisplayName ?? entry.Name}'): slot pronto in stato OFFLINE");
                            res = _switcherEngine.AddOfflineCameraPlaceholder(
                                entry.CameraDeviceId ?? string.Empty,
                                entry.CameraDisplayName ?? entry.Name,
                                nextSlot,
                                entry.PreferredFormatId,
                                entry.AudioCaptureDeviceId,
                                entry.FlipHorizontal,
                                entry.Name,
                                entryId);
                        }

                        if (res.Success && res.Source is not null)
                        {
                            _switcherEngine.TryGetSourceThumbnail(res.Source.Id, out byte[] thumb, out int tw, out int th);
                            long thumbVer = _switcherEngine.GetSourceThumbnailVersion(res.Source.Id);
                            Sources.Add(new SourceTileViewModel(res.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer));
                            nextSlot++;
                        }

                        break;
                    }
                }
            }

            // 5. Stato iniziale sicuro: SAFE SLATE in Program, TEST BARS in Preview
            var safeSlate = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.SafeSlate)?.Source;
            var testBars = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.TestBars)?.Source;
            if (safeSlate is not null && testBars is not null)
            {
                _switcherEngine.Initialize(testBars, safeSlate);
            }

            CurrentProjectPath = Path.GetFullPath(filePath);
            IsDirty = relinkedPaths is { Count: > 0 };
            SyncSwitcherState();
            UpdateMediaTransportState();

            foreach (string w in warnings)
            {
                _logger.Warn("Project", w);
            }

            string loadedSummary = warnings.Count > 0
                ? $"Progetto '{ProjectDisplayName}' caricato ({warnings.Count} avvisi: {warnings[0]})"
                : $"Progetto '{ProjectDisplayName}' caricato ({doc.Sources.Count} sorgenti utente)";
            SetStatus(loadedSummary, isWarning: warnings.Count > 0);
        }
        finally
        {
            _suppressDirtyTracking = false;
        }

        return new ProjectLoadReport(filePath, doc, missingFinal, warnings);
    }

    public void BeginMediaSeek()
    {
        _isUserSeeking = true;
    }

    public void CommitMediaSeek(double seconds)
    {
        _isUserSeeking = false;
        if (!string.IsNullOrEmpty(_activeTransportSourceId))
        {
            _switcherEngine.MediaSeek(_activeTransportSourceId, TimeSpan.FromSeconds(Math.Max(0.0, seconds)));
        }
    }

    public void UpdateMonitors(IReadOnlyList<MonitorInfo> monitors, bool announceStatus = false)
    {
        MonitorInfo? previousSelected = SelectedMonitor;

        _suppressMonitorDirty = true;
        _suppressOutputEvent = true;
        try
        {
            AvailableMonitors.Clear();
            foreach (var monitor in monitors)
            {
                AvailableMonitors.Add(monitor);
            }

            if (AvailableMonitors.Count == 0)
            {
                SelectedMonitor = null;
            }
            else
            {
                MonitorInfo? preserved = previousSelected is not null
                    ? FindMatchingMonitor(AvailableMonitors, previousSelected)
                    : AvailableMonitors.FirstOrDefault(m => !m.IsPrimary);

                SelectedMonitor = preserved ?? AvailableMonitors[0];
            }
        }
        finally
        {
            _suppressOutputEvent = false;
            _suppressMonitorDirty = false;
        }

        OnPropertyChanged(nameof(TargetOutputResolution));

        // Watchdog HDMI/EDID:
        // 1. Se OUTPUT LIVE è attivo e il monitor su cui stavamo trasmettendo è sparito -> parcheggia in sicurezza senza crash
        if (IsOutputLive && _activeLiveMonitor is not null)
        {
            MonitorInfo? stillPresent = FindMatchingMonitor(AvailableMonitors, _activeLiveMonitor);
            if (stillPresent is null)
            {
                HandleLiveMonitorDisconnected(_activeLiveMonitor, "Monitor HDMI scollegato — in attesa di riconnessione...");
                return;
            }

            // Aggiorna riferimento (es. cambio risoluzione/posizione sullo stesso monitor)
            _activeLiveMonitor = stillPresent;
        }

        // 2. Se eravamo in attesa di riconnessione HDMI e il monitor è riapparso -> riapri automaticamente fullscreen!
        if (IsOutputWaitingReconnect && _disconnectedLiveMonitor is not null)
        {
            MonitorInfo? reconnected = FindMatchingMonitor(AvailableMonitors, _disconnectedLiveMonitor);
            if (reconnected is not null)
            {
                _disconnectedLiveMonitor = null;
                IsOutputWaitingReconnect = false;

                _suppressMonitorDirty = true;
                _suppressOutputEvent = true;
                try
                {
                    SelectedMonitor = reconnected;
                }
                finally
                {
                    _suppressOutputEvent = false;
                    _suppressMonitorDirty = false;
                }

                _activeLiveMonitor = reconnected;
                SetOutputLiveWithoutEvent(true);
                OutputLiveStateChanged?.Invoke(true, reconnected);
                _logger.Info("Watchdog", $"Monitor HDMI riconnesso ({reconnected.DeviceName} {reconnected.ResolutionText}) — Output LIVE ripristinato automaticamente");
                SetStatus($"Monitor HDMI riconnesso — Output LIVE ripristinato su Display {reconnected.Index} ({reconnected.ResolutionText})");
                return;
            }
        }

        if (announceStatus)
        {
            SetStatus($"Monitor aggiornati: {AvailableMonitors.Count} display rilevati");
        }
    }

    public void NotifyOutputClosedByEscape()
    {
        _activeLiveMonitor = null;
        _disconnectedLiveMonitor = null;
        IsOutputWaitingReconnect = false;
        SetOutputLiveWithoutEvent(false);
        _logger.Info("Output", "Output LIVE interrotto tramite tasto ESC");
        SetStatus("Output LIVE interrotto tramite tasto ESC");
    }

    public void NotifyOutputClosedExternally()
    {
        if (IsOutputLive)
        {
            _activeLiveMonitor = null;
            SetOutputLiveWithoutEvent(false);
            if (!IsOutputWaitingReconnect)
            {
                SetStatus("Output LIVE disattivato");
            }
        }
    }

    [RelayCommand]
    private void RefreshMonitors() => MonitorRefreshRequested?.Invoke();

    [RelayCommand]
    private void RefreshAudioDevices() => PopulateAudioDevices(announceStatus: true);

    [RelayCommand]
    private void RequestAddImage() => AddImageFileRequested?.Invoke();

    [RelayCommand]
    private void RequestAddVideo() => AddVideoFileRequested?.Invoke();

    [RelayCommand]
    private void RequestAddWindowCapture() => AddWindowCaptureRequested?.Invoke();

    [RelayCommand]
    private void RequestAddCamera() => AddCameraRequested?.Invoke();

    [RelayCommand]
    private void RequestNewProject() => NewProjectRequested?.Invoke();

    [RelayCommand]
    private void RequestOpenProject() => OpenProjectRequested?.Invoke();

    [RelayCommand]
    private void RequestSaveProject() => SaveProjectRequested?.Invoke();

    [RelayCommand]
    private void RequestSaveProjectAs() => SaveProjectAsRequested?.Invoke();

    [RelayCommand]
    private void RequestOpenDiagnostics() => OpenDiagnosticsRequested?.Invoke();

    [RelayCommand]
    private async Task ReconnectActiveWindowCaptureAsync()
    {
        string? sourceId = _activeWindowCaptureSourceId;
        if (string.IsNullOrEmpty(sourceId) || IsWindowCaptureReconnecting)
        {
            return;
        }

        IsWindowCaptureReconnecting = true;
        SetStatus($"Ricerca finestra '{WindowCaptureName}' per riconnessione...");
        try
        {
            var result = await _switcherEngine.ReconnectWindowCaptureSourceAsync(sourceId);
            var tile = Sources.FirstOrDefault(s => s.Source.Id == sourceId);

            if (result.Success && result.Source is not null)
            {
                tile?.UpdateSource(result.Source);
                if (tile is not null)
                {
                    tile.IsSignalLost = false;
                }

                UpdateMediaTransportState();
                SetStatus($"Finestra '{result.Source.Name}' riconnessa (WGC 60fps)");
            }
            else
            {
                SetStatus(result.ErrorMessage ?? $"Finestra '{WindowCaptureName}' non ancora aperta", isWarning: true);
            }
        }
        finally
        {
            IsWindowCaptureReconnecting = false;
        }
    }

    [RelayCommand]
    private async Task ReconnectActiveCameraAsync()
    {
        string? sourceId = _activeCameraSourceId;
        if (string.IsNullOrEmpty(sourceId) || IsCameraReconnecting)
        {
            return;
        }

        IsCameraReconnecting = true;
        SetStatus($"Riconnessione telecamera '{CameraBarName}' in corso...");
        try
        {
            var result = await _switcherEngine.ReconnectCameraSourceAsync(sourceId);
            var tile = Sources.FirstOrDefault(s => s.Source.Id == sourceId);

            if (result.Success)
            {
                if (tile is not null)
                {
                    if (result.Source is not null)
                    {
                        tile.UpdateSource(result.Source);
                    }

                    tile.IsSignalLost = false;
                }

                UpdateMediaTransportState();
                SetStatus($"Telecamera '{CameraBarName}' riconnessa ({CameraBarResolutionText})");
            }
            else
            {
                SetStatus(result.ErrorMessage ?? $"Riconnessione fallita per '{CameraBarName}'", isWarning: true);
            }
        }
        finally
        {
            IsCameraReconnecting = false;
        }
    }

    [RelayCommand]
    private void Cut()
    {
        _switcherEngine.Cut();
        SyncSwitcherState();
        UpdateMediaTransportState();
        StatusMessage = $"CUT -> {ProgramSource?.Name}";
    }

    [RelayCommand]
    private void Fade()
    {
        _switcherEngine.StartFade(FadeDurationMs);
        SyncSwitcherState();
        UpdateMediaTransportState();
        StatusMessage = $"FADE ({FadeDurationMs}ms) -> {ProgramSource?.Name}";
    }

    [RelayCommand]
    private void SetFadeDuration(string durationMsText)
    {
        if (int.TryParse(durationMsText, out int ms) && ms is 300 or 500 or 1000)
        {
            if (FadeDurationMs != ms)
            {
                FadeDurationMs = ms;
                MarkDirty();
            }

            SetStatus($"Durata transizione FADE impostata a {ms}ms");
        }
    }

    [RelayCommand]
    private void ToggleFtb()
    {
        _switcherEngine.ToggleFadeToBlack();
        _ftbBlinkAccumulator = 0.0;
        IsFtbBlinkLit = _switcherEngine.IsFadeToBlack;
        SyncSwitcherState();
        StatusMessage = IsFadeToBlack
            ? "FTB ATTIVO — Uscita Program oscurata a nero"
            : "FTB disattivato — Program ripristinato";
    }

    [RelayCommand]
    private void ToggleMediaPlayPause()
    {
        if (string.IsNullOrEmpty(_activeTransportSourceId))
        {
            return;
        }

        if (IsTransportPlaying)
        {
            _switcherEngine.MediaPause(_activeTransportSourceId);
        }
        else
        {
            _switcherEngine.MediaPlay(_activeTransportSourceId);
        }

        UpdateMediaTransportState();
    }

    [RelayCommand]
    private void StopMedia()
    {
        if (string.IsNullOrEmpty(_activeTransportSourceId))
        {
            return;
        }

        _switcherEngine.MediaStopAndReset(_activeTransportSourceId);
        UpdateMediaTransportState();
    }

    [RelayCommand]
    private void SetMediaEndAction(string actionKey)
    {
        if (string.IsNullOrEmpty(_activeTransportSourceId))
        {
            return;
        }

        MediaEndAction action = actionKey switch
        {
            "Loop" => MediaEndAction.Loop,
            "Safe" => MediaEndAction.FadeToSafeSlate,
            _ => MediaEndAction.HoldLastFrame
        };

        _switcherEngine.MediaSetEndAction(_activeTransportSourceId, action);
        if (TransportEndAction != action)
        {
            TransportEndAction = action;
            MarkDirty();
        }
    }

    private void SelectPreviewSource(InputSource source)
    {
        _switcherEngine.SetPreview(source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        StatusMessage = $"PREVIEW impostato su {source.Name}";
    }

    private void RemoveUserSource(SourceTileViewModel tile)
    {
        if (!tile.IsRemovable)
        {
            return;
        }

        bool wasOnAir = ProgramSource?.Id == tile.Source.Id;
        if (_switcherEngine.RemoveSource(tile.Source.Id))
        {
            Sources.Remove(tile);
            tile.Dispose();
            SyncSwitcherState();
            UpdateMediaTransportState();
            MarkDirty();
            SetStatus(
                wasOnAir
                    ? $"Sorgente '{tile.Name}' rimossa — Program riportato in sicurezza su SAFE SLATE"
                    : $"Sorgente '{tile.Name}' rimossa dal deck",
                isWarning: wasOnAir);
        }
    }

    partial void OnSelectedMonitorChanged(MonitorInfo? value)
    {
        OnPropertyChanged(nameof(TargetOutputResolution));

        if (!_suppressMonitorDirty && value is not null)
        {
            MarkDirty();
        }

        if (IsOutputLive && !_suppressOutputEvent)
        {
            _activeLiveMonitor = value;
            OutputLiveStateChanged?.Invoke(true, value);
            if (value is not null)
            {
                _logger.Info("Output", $"Output LIVE spostato su Display {value.Index} ({value.DeviceName} {value.ResolutionText})");
                SetStatus($"Output LIVE spostato su Display {value.Index} ({value.ResolutionText}) — ESC per chiudere");
            }
        }
    }

    partial void OnIsOutputLiveChanged(bool value)
    {
        OnPropertyChanged(nameof(OutputLiveLabel));

        if (_suppressOutputEvent)
        {
            return;
        }

        // L'operatore ha cliccato manualmente OUTPUT LIVE: annulla eventuale attesa auto-reconnect
        if (IsOutputWaitingReconnect)
        {
            _disconnectedLiveMonitor = null;
            IsOutputWaitingReconnect = false;
        }

        if (value && SelectedMonitor is null)
        {
            SetOutputLiveWithoutEvent(false);
            SetStatus("Nessun monitor disponibile per Output LIVE", isWarning: true);
            return;
        }

        _activeLiveMonitor = value ? SelectedMonitor : null;
        OutputLiveStateChanged?.Invoke(value, SelectedMonitor);

        if (value && SelectedMonitor is not null)
        {
            _logger.Info("Output", $"OUTPUT LIVE ATTIVO su Display {SelectedMonitor.Index} ({SelectedMonitor.DeviceName} {SelectedMonitor.ResolutionText})");
            SetStatus($"OUTPUT LIVE ATTIVO (D3D11 SwapChain) su Display {SelectedMonitor.Index} ({SelectedMonitor.ResolutionText}) — Premi ESC per uscire");
        }
        else
        {
            _logger.Info("Output", "Output LIVE disattivato dall'operatore");
            SetStatus("Output LIVE disattivato");
        }
    }

    partial void OnSelectedMasterAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        if (_audioEngine.SetMasterOutputDevice(value.Id))
        {
            MarkDirty();
            SetStatus(value.IsDisabled
                ? "Audio PGM OUT (Master) disabilitato"
                : $"Audio PGM OUT (Master): {value.Name} ({value.SampleRate} Hz)");
        }
    }

    partial void OnSelectedCueAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        if (_audioEngine.SetCueOutputDevice(value.Id))
        {
            MarkDirty();
            SetStatus(value.IsDisabled
                ? "Audio CUE OUT (Monitor/Cuffie) disabilitato"
                : $"Audio CUE OUT (Monitor/Cuffie): {value.Name}");
        }
    }

    partial void OnIsTestToneEnabledChanged(bool value)
    {
        _audioEngine.IsTestToneEnabled = value;
        StatusMessage = value
            ? "1kHz TONE (-20 dBFS) ATTIVO su sorgente TEST BARS"
            : "1kHz TONE disattivato";
    }

    partial void OnTransportAutoStartOnLiveChanged(bool value)
    {
        if (_suppressTransportCallbacks || string.IsNullOrEmpty(_activeTransportSourceId))
        {
            return;
        }

        _switcherEngine.MediaSetAutoStart(_activeTransportSourceId, value);
        MarkDirty();
    }

    partial void OnIsTransportPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(TransportPlayPauseLabel));
    }

    partial void OnTransportEndActionChanged(MediaEndAction value)
    {
        OnPropertyChanged(nameof(IsEndActionHold));
        OnPropertyChanged(nameof(IsEndActionLoop));
        OnPropertyChanged(nameof(IsEndActionSafe));
    }

    partial void OnHasActiveWindowCaptureBarChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMediaTransportBar));
    }

    partial void OnHasActiveCameraBarChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMediaTransportBar));
    }

    partial void OnIsCameraBarSignalLostChanged(bool value)
    {
        OnPropertyChanged(nameof(CameraBarStatusText));
    }

    partial void OnIsCameraReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(CameraReconnectLabel));
        OnPropertyChanged(nameof(CanReconnectCamera));
    }

    partial void OnCameraBarFlipHorizontalChanged(bool value)
    {
        if (_suppressCameraCallbacks || string.IsNullOrEmpty(_activeCameraSourceId))
        {
            return;
        }

        _switcherEngine.SetCameraFlipHorizontal(_activeCameraSourceId, value);
        MarkDirty();
        SetStatus(value
            ? $"Specchiatura orizzontale (Flip H) ATTIVATA su '{CameraBarName}'"
            : $"Specchiatura orizzontale (Flip H) DISATTIVATA su '{CameraBarName}'");
    }

    partial void OnIsWindowCaptureSignalLostChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowCaptureStatusText));
        OnPropertyChanged(nameof(CanToggleWindowCaptureCursor));
    }

    partial void OnIsWindowCaptureReconnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowCaptureReconnectLabel));
        OnPropertyChanged(nameof(CanReconnectWindowCapture));
    }

    partial void OnWindowCaptureCursorEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(WindowCaptureCursorLabel));

        if (_suppressWindowCaptureCallbacks || string.IsNullOrEmpty(_activeWindowCaptureSourceId))
        {
            return;
        }

        _switcherEngine.SetWindowCaptureCursor(_activeWindowCaptureSourceId, value);
        MarkDirty();
        SetStatus(value
            ? $"Cursore mouse ATTIVATO su '{WindowCaptureName}'"
            : $"Cursore mouse NASCOSTO su '{WindowCaptureName}'");
    }

    partial void OnCurrentProjectPathChanged(string? value)
    {
        OnPropertyChanged(nameof(ProjectDisplayName));
        OnPropertyChanged(nameof(ProjectTitleBadge));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(ProjectTitleBadge));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnIsOutputWaitingReconnectChanged(bool value)
    {
        OnPropertyChanged(nameof(OutputLiveLabel));
    }

    partial void OnFadeDurationMsChanged(int value)
    {
        OnPropertyChanged(nameof(IsFade300Selected));
        OnPropertyChanged(nameof(IsFade500Selected));
        OnPropertyChanged(nameof(IsFade1000Selected));
    }

    partial void OnIsFadeToBlackChanged(bool value)
    {
        OnPropertyChanged(nameof(ProgramStateBadge));
        if (!value)
        {
            IsFtbBlinkLit = false;
        }
    }

    private void OnSwitcherStateUpdated(AudioSwitcherSyncState state)
    {
        _audioEngine.UpdateSwitcherState(in state);
    }

    private void OnMediaAlert(string alertMessage)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                SetStatus(alertMessage, isWarning: true);
            }
        });
    }

    private void OnSourceSignalLost(string sourceId, string alertMessage)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            var tile = Sources.FirstOrDefault(s => s.Source.Id == sourceId);
            if (tile is not null)
            {
                tile.IsSignalLost = true;
            }

            SyncSwitcherState();
            UpdateMediaTransportState();
            SetStatus(alertMessage, isWarning: true);
        });
    }

    private void OnAudioEngineAlert(string alertMessage)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                SetStatus(alertMessage, isWarning: true);
            }
        });
    }

    private void OnOutputFaulted(string reason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (IsOutputLive && _activeLiveMonitor is not null)
            {
                HandleLiveMonitorDisconnected(
                    _activeLiveMonitor,
                    $"Monitor HDMI scollegato / superficie output persa ({reason}) — in attesa di riconnessione...");
            }
            else
            {
                OutputLiveStateChanged?.Invoke(false, null);
                SetOutputLiveWithoutEvent(false);
                SetStatus($"Errore uscita GPU: {reason}", isWarning: true);
            }
        });
    }

    private void HandleLiveMonitorDisconnected(MonitorInfo lostMonitor, string warningMessage)
    {
        _disconnectedLiveMonitor = lostMonitor;
        _activeLiveMonitor = null;
        IsOutputWaitingReconnect = true;
        SetOutputLiveWithoutEvent(false);
        OutputLiveStateChanged?.Invoke(false, null);
        _logger.Warn("Watchdog", $"Monitor LIVE scollegato ({lostMonitor.DeviceName} {lostMonitor.ResolutionText}) — OutputWindow parcheggiata, PVW/PGM/Audio mantenuti attivi");
        SetStatus(warningMessage, isWarning: true);
    }

    private void MarkDirty()
    {
        if (!_suppressDirtyTracking && !IsDirty)
        {
            IsDirty = true;
        }
    }

    private void SetStatus(string message, bool isWarning = false)
    {
        IsStatusWarning = isWarning;
        StatusMessage = message;
    }

    private void RemoveAllUserTiles()
    {
        for (int i = Sources.Count - 1; i >= 0; i--)
        {
            var tile = Sources[i];
            if (!tile.IsSystemSource)
            {
                Sources.RemoveAt(i);
                tile.Dispose();
            }
        }
    }

    private void ApplyPreferredMonitorFromProject(ProjectOutputPreferences prefs, List<string> warnings)
    {
        if (AvailableMonitors.Count == 0)
        {
            return;
        }

        MonitorInfo? matched = null;
        if (!string.IsNullOrWhiteSpace(prefs.PreferredMonitorName))
        {
            matched = AvailableMonitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, prefs.PreferredMonitorName, StringComparison.OrdinalIgnoreCase));
        }

        if (matched is null && prefs.PreferredMonitorWidth > 0 && prefs.PreferredMonitorHeight > 0)
        {
            matched = AvailableMonitors.FirstOrDefault(m =>
                m.Width == prefs.PreferredMonitorWidth &&
                m.Height == prefs.PreferredMonitorHeight &&
                m.X == prefs.PreferredMonitorX &&
                m.Y == prefs.PreferredMonitorY);
        }

        if (matched is not null)
        {
            _suppressMonitorDirty = true;
            try
            {
                SelectedMonitor = matched;
            }
            finally
            {
                _suppressMonitorDirty = false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(prefs.PreferredMonitorName))
        {
            warnings.Add($"Monitor preferito '{prefs.PreferredMonitorName}' non collegato: mantenuto display corrente");
        }
    }

    private void ApplyAudioPreferencesFromProject(ProjectAudioPreferences prefs, List<string> warnings)
    {
        PopulateAudioDevices(announceStatus: false);

        // 1. Dispositivo PGM Master
        AudioDeviceInfo? targetMaster = MatchAudioDevice(MasterAudioDevices, prefs.MasterDeviceId, prefs.MasterDeviceName);
        if (targetMaster is null)
        {
            if (!string.IsNullOrWhiteSpace(prefs.MasterDeviceName) &&
                prefs.MasterDeviceId != AudioDeviceInfo.DisabledDeviceId)
            {
                warnings.Add($"Dispositivo audio PGM '{prefs.MasterDeviceName}' non trovato: usato dispositivo predefinito");
            }

            targetMaster = MasterAudioDevices.FirstOrDefault(d => !d.IsDisabled && d.IsDefault)
                ?? MasterAudioDevices.FirstOrDefault(d => !d.IsDisabled)
                ?? AudioDeviceInfo.Disabled;
        }

        // 2. Dispositivo PVW Cue
        AudioDeviceInfo? targetCue = MatchAudioDevice(CueAudioDevices, prefs.CueDeviceId, prefs.CueDeviceName);
        if (targetCue is null)
        {
            if (!string.IsNullOrWhiteSpace(prefs.CueDeviceName) &&
                prefs.CueDeviceId != AudioDeviceInfo.DisabledDeviceId)
            {
                warnings.Add($"Dispositivo audio CUE '{prefs.CueDeviceName}' non trovato: CUE impostato su Off");
            }

            targetCue = AudioDeviceInfo.Disabled;
        }

        _suppressAudioDeviceEvents = true;
        try
        {
            SelectedMasterAudioDevice = targetMaster;
            SelectedCueAudioDevice = targetCue;
        }
        finally
        {
            _suppressAudioDeviceEvents = false;
        }

        _audioEngine.SetMasterOutputDevice(targetMaster.Id);
        _audioEngine.SetCueOutputDevice(targetCue.Id);

        // 3. Fader, Mute, AFV
        ProgramAudioStrip.ApplyState(prefs.PgmVolume, prefs.PgmMuted, prefs.PgmAfv);
        PreviewAudioStrip.ApplyState(prefs.PvwVolume, prefs.PvwMuted, prefs.PvwAfv);
    }

    private static AudioDeviceInfo? MatchAudioDevice(
        IEnumerable<AudioDeviceInfo> devices,
        string? deviceId,
        string? deviceName)
    {
        if (string.Equals(deviceId, AudioDeviceInfo.DisabledDeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return AudioDeviceInfo.Disabled;
        }

        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var byId = devices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return byId;
            }
        }

        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var byName = devices.FirstOrDefault(d =>
                !d.IsDisabled && string.Equals(d.Name, deviceName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        return null;
    }

    private static MonitorInfo? FindMatchingMonitor(IReadOnlyList<MonitorInfo> monitors, MonitorInfo target)
    {
        if (monitors.Count == 0)
        {
            return null;
        }

        // 1. Nome dispositivo + posizione/risoluzione
        var exact = monitors.FirstOrDefault(m =>
            string.Equals(m.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase) &&
            m.Width == target.Width &&
            m.Height == target.Height &&
            m.X == target.X &&
            m.Y == target.Y);
        if (exact is not null)
        {
            return exact;
        }

        // 2. Nome dispositivo reale (escluso placeholder generico)
        if (!string.IsNullOrWhiteSpace(target.DeviceName) && !target.DeviceName.StartsWith("Display ", StringComparison.OrdinalIgnoreCase))
        {
            var byName = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, target.DeviceName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        // 3. Geometria identica (risoluzione + coordinate desktop)
        var byGeom = monitors.FirstOrDefault(m =>
            m.Width == target.Width &&
            m.Height == target.Height &&
            m.X == target.X &&
            m.Y == target.Y);
        if (byGeom is not null)
        {
            return byGeom;
        }

        // 4. Stesso flag secondario + risoluzione identica (utile quando Windows assegna un nuovo X dopo hotplug HDMI)
        if (!target.IsPrimary)
        {
            var secondarySameRes = monitors.FirstOrDefault(m =>
                !m.IsPrimary &&
                m.Width == target.Width &&
                m.Height == target.Height);
            if (secondarySameRes is not null)
            {
                return secondarySameRes;
            }
        }

        return null;
    }

    private static WindowCaptureTarget? MatchWindowTarget(
        IReadOnlyList<WindowCaptureTarget> windows,
        string? processName,
        string? windowTitle)
    {
        if (windows.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(windowTitle))
        {
            var exact = windows.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.Title, windowTitle, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            var partial = windows.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                (w.Title.Contains(windowTitle, StringComparison.OrdinalIgnoreCase) ||
                 windowTitle.Contains(w.Title, StringComparison.OrdinalIgnoreCase)));
            if (partial is not null)
            {
                return partial;
            }
        }

        if (!string.IsNullOrWhiteSpace(processName))
        {
            var byProc = windows.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase));
            if (byProc is not null)
            {
                return byProc;
            }
        }

        return null;
    }

    private static CameraDeviceInfo? MatchCameraDevice(
        IReadOnlyList<CameraDeviceInfo> cameras,
        string? deviceId,
        string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var byId = cameras.FirstOrDefault(c => string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return byId;
            }
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            var byName = cameras.FirstOrDefault(c => string.Equals(c.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null)
            {
                return byName;
            }
        }

        return null;
    }

    private void PopulateAudioDevices(bool announceStatus)
    {
        var devices = _audioEngine.RefreshDevices();

        string? activeMasterId = _audioEngine.ActiveMasterDevice?.Id;
        string activeCueId = _audioEngine.ActiveCueDevice.Id;

        _suppressAudioDeviceEvents = true;
        try
        {
            MasterAudioDevices.Clear();
            MasterAudioDevices.Add(AudioDeviceInfo.Disabled);
            foreach (var d in devices)
            {
                MasterAudioDevices.Add(d);
            }

            CueAudioDevices.Clear();
            CueAudioDevices.Add(AudioDeviceInfo.Disabled);
            foreach (var d in devices)
            {
                CueAudioDevices.Add(d);
            }

            SelectedMasterAudioDevice = !string.IsNullOrEmpty(activeMasterId)
                ? MasterAudioDevices.FirstOrDefault(d => d.Id == activeMasterId) ?? AudioDeviceInfo.Disabled
                : AudioDeviceInfo.Disabled;

            SelectedCueAudioDevice = CueAudioDevices.FirstOrDefault(d => d.Id == activeCueId)
                ?? AudioDeviceInfo.Disabled;
        }
        finally
        {
            _suppressAudioDeviceEvents = false;
        }

        if (announceStatus)
        {
            StatusMessage = $"Dispositivi audio WASAPI aggiornati: {devices.Count} output rilevati";
        }
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        double now = _clockWatch.Elapsed.TotalSeconds;
        double delta = _lastTickSeconds <= 0 ? 0.033 : Math.Clamp(now - _lastTickSeconds, 0.001, 0.1);
        _lastTickSeconds = now;

        // 1. Copia in-place (zero allocazioni) dei frame GPU PVW e PGM
        if (TryUpdateBitmap(PreviewFrameBitmap, isProgram: false, ref _lastPreviewFrameSeq))
        {
            PreviewFrameVersion = _lastPreviewFrameSeq;
        }

        if (TryUpdateBitmap(ProgramFrameBitmap, isProgram: true, ref _lastProgramFrameSeq))
        {
            ProgramFrameVersion = _lastProgramFrameSeq;
        }

        // 2. Sincronizza stato switcher e barra Media Transport
        SyncSwitcherState();
        UpdateMediaTransportState();

        // 3. Livelli audio reali dBFS e stato Safety Limiter
        PreviewAudioLevels = _audioEngine.PreviewLevels;
        ProgramAudioLevels = _audioEngine.ProgramLevels;
        ProgramAudioStrip.IsLimiting = _audioEngine.Telemetry.IsLimiting;

        // 4. Lampeggio FTB 1Hz
        if (IsFadeToBlack)
        {
            _ftbBlinkAccumulator += delta;
            if (_ftbBlinkAccumulator >= 0.5)
            {
                _ftbBlinkAccumulator = 0.0;
                IsFtbBlinkLit = !IsFtbBlinkLit;
            }
        }

        // 5. Telemetria Status Bar ogni ~500ms
        _telemetryAccumulator += delta;
        if (_telemetryAccumulator >= 0.5)
        {
            _telemetryAccumulator = 0.0;
            UpdateTelemetryText();
        }

        string clockNow = DateTime.Now.ToString("HH:mm:ss");
        if (clockNow != ClockText)
        {
            ClockText = clockNow;
        }
    }

    private void UpdateMediaTransportState()
    {
        // Aggiorna badge PLAY sui video e stato OFFLINE / miniatura live sulle sorgenti WGC e Camera
        foreach (var tile in Sources)
        {
            if (tile.IsVideo)
            {
                var st = _switcherEngine.GetMediaTransportState(tile.Source.Id);
                tile.IsPlaying = st.HasValue && st.Value.IsPlaying;
            }
            else if (tile.IsWindowCapture || tile.IsCamera)
            {
                bool lost = _switcherEngine.IsSourceSignalLost(tile.Source.Id);
                if (tile.IsSignalLost != lost)
                {
                    tile.IsSignalLost = lost;
                }

                long ver = _switcherEngine.GetSourceThumbnailVersion(tile.Source.Id);
                if (ver > 0 && ver != tile.ThumbnailVersion &&
                    _switcherEngine.TryGetSourceThumbnail(tile.Source.Id, out byte[] thumb, out int tw, out int th))
                {
                    tile.UpdateThumbnail(thumb, tw, th, ver);
                }
            }
        }

        // Priorità barra contestuale sopra il deck:
        // controlla prima la sorgente in PGM (se Media, AppCapture o Camera), altrimenti quella in PVW.
        InputSource? contextualSource = null;
        bool isProgram = false;

        if (ProgramSource?.Kind is SourceKind.Media or SourceKind.AppCapture or SourceKind.Camera)
        {
            contextualSource = ProgramSource;
            isProgram = true;
        }
        else if (PreviewSource?.Kind is SourceKind.Media or SourceKind.AppCapture or SourceKind.Camera)
        {
            contextualSource = PreviewSource;
            isProgram = false;
        }

        if (contextualSource?.Kind == SourceKind.AppCapture)
        {
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            _activeCameraSourceId = null;
            HasActiveCameraBar = false;

            _activeWindowCaptureSourceId = contextualSource.Id;
            HasActiveWindowCaptureBar = true;
            WindowCaptureName = contextualSource.Name;
            WindowCaptureBusTag = isProgram ? "PGM" : "PVW";
            IsWindowCaptureProgramBus = isProgram;
            IsWindowCaptureSignalLost = _switcherEngine.IsSourceSignalLost(contextualSource.Id);

            _suppressWindowCaptureCallbacks = true;
            try
            {
                WindowCaptureCursorEnabled = _switcherEngine.GetWindowCaptureCursor(contextualSource.Id);
            }
            finally
            {
                _suppressWindowCaptureCallbacks = false;
            }

            return;
        }

        if (contextualSource?.Kind == SourceKind.Camera)
        {
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            _activeWindowCaptureSourceId = null;
            HasActiveWindowCaptureBar = false;

            _activeCameraSourceId = contextualSource.Id;
            HasActiveCameraBar = true;
            CameraBarName = contextualSource.Name;
            CameraBarBusTag = isProgram ? "PGM" : "PVW";
            IsCameraBarProgramBus = isProgram;
            IsCameraBarSignalLost = _switcherEngine.IsSourceSignalLost(contextualSource.Id);
            CameraBarResolutionText = _switcherEngine.GetCameraActualResolutionLabel(contextualSource.Id)
                ?? contextualSource.ActualResolutionLabel
                ?? string.Empty;

            _suppressCameraCallbacks = true;
            try
            {
                CameraBarFlipHorizontal = _switcherEngine.GetCameraFlipHorizontal(contextualSource.Id);
            }
            finally
            {
                _suppressCameraCallbacks = false;
            }

            return;
        }

        _activeWindowCaptureSourceId = null;
        HasActiveWindowCaptureBar = false;
        _activeCameraSourceId = null;
        HasActiveCameraBar = false;

        InputSource? targetVideo = contextualSource?.Kind == SourceKind.Media ? contextualSource : null;

        if (targetVideo is null)
        {
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            TransportSourceName = "NESSUN VIDEO ATTIVO";
            TransportBusTag = "—";
            IsTransportProgramBus = false;
            IsTransportPlaying = false;
            TransportDurationSeconds = 1.0;
            if (!_isUserSeeking)
            {
                TransportPositionSeconds = 0.0;
            }

            TransportElapsedDurationText = "00:00 / 00:00";
            TransportRemainingText = "-00:00";
            IsTransportEndingSoon = false;
            return;
        }

        var stateOpt = _switcherEngine.GetMediaTransportState(targetVideo.Id);
        if (!stateOpt.HasValue)
        {
            return;
        }

        var st2 = stateOpt.Value;
        _activeTransportSourceId = targetVideo.Id;
        HasActiveMediaTransport = true;
        TransportSourceName = targetVideo.Name;
        TransportBusTag = isProgram ? "PGM" : "PVW";
        IsTransportProgramBus = isProgram;
        IsTransportPlaying = st2.IsPlaying;

        double durSec = Math.Max(0.1, st2.Duration.TotalSeconds);
        TransportDurationSeconds = durSec;
        if (!_isUserSeeking)
        {
            TransportPositionSeconds = Math.Clamp(st2.Position.TotalSeconds, 0.0, durSec);
        }

        TransportElapsedDurationText = $"{FormatTimecode(st2.Position)} / {FormatTimecode(st2.Duration)}";
        TransportRemainingText = $"-{FormatTimecode(st2.Remaining)}";
        IsTransportEndingSoon = st2.Duration.TotalSeconds > 0.5 &&
                                st2.Remaining.TotalSeconds <= 15.0 &&
                                st2.Remaining.TotalSeconds > 0.05;

        _suppressTransportCallbacks = true;
        try
        {
            TransportAutoStartOnLive = st2.AutoStartOnLive;
            TransportEndAction = st2.EndAction;
        }
        finally
        {
            _suppressTransportCallbacks = false;
        }
    }

    private static string FormatTimecode(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private unsafe bool TryUpdateBitmap(WriteableBitmap bitmap, bool isProgram, ref long lastSeq)
    {
        using var fb = bitmap.Lock();
        int byteCount = fb.RowBytes * fb.Size.Height;
        var destSpan = new Span<byte>((void*)fb.Address, byteCount);

        return isProgram
            ? _switcherEngine.TryCopyProgramFrame(destSpan, ref lastSeq, out _)
            : _switcherEngine.TryCopyPreviewFrame(destSpan, ref lastSeq, out _);
    }

    private void UpdateTelemetryText()
    {
        EngineTelemetry t = _switcherEngine.Telemetry;
        AudioEngineTelemetry a = _audioEngine.Telemetry;
        string mode = t.IsHardwareAccelerated ? "D3D11 Hardware" : "D3D11 WARP";
        string fpsText = t.Fps.ToString("0.0", CultureInfo.InvariantCulture);
        string frameMsText = t.FrameTimeMs.ToString("0.00", CultureInfo.InvariantCulture);
        string audioTag = a.IsMasterActive ? $"WASAPI {a.SampleRate / 1000.0:0.#}kHz" : "WASAPI Off";

        TelemetryStatusText =
            $"Engine: {mode} | GPU: {t.GpuAdapterName} | {t.CanvasWidth}x{t.CanvasHeight} @ {fpsText} fps | Frame: {frameMsText} ms | Drops: {t.DroppedFrames} | {audioTag}";
    }

    private void SyncSwitcherState()
    {
        var pvw = _switcherEngine.PreviewSource;
        var pgm = _switcherEngine.ProgramSource;

        bool previewChanged = PreviewSource?.Id != pvw?.Id;
        bool programChanged = ProgramSource?.Id != pgm?.Id;

        PreviewSource = pvw;
        ProgramSource = pgm;
        TransitionProgress = _switcherEngine.TransitionProgress;
        IsTransitioning = _switcherEngine.IsTransitioning;
        IsFadeToBlack = _switcherEngine.IsFadeToBlack;

        if (previewChanged)
        {
            OnPropertyChanged(nameof(PreviewHeaderName));
        }

        if (programChanged)
        {
            OnPropertyChanged(nameof(ProgramHeaderName));
        }

        if (previewChanged || programChanged)
        {
            string? pvwId = pvw?.Id;
            string? pgmId = pgm?.Id;

            foreach (var tile in Sources)
            {
                tile.IsPreview = tile.Source.Id == pvwId;
                tile.IsProgram = tile.Source.Id == pgmId;
            }
        }
    }

    private void SetOutputLiveWithoutEvent(bool value)
    {
        _suppressOutputEvent = true;
        try
        {
            IsOutputLive = value;
        }
        finally
        {
            _suppressOutputEvent = false;
        }
    }

    private static string ResolveAppVersionBadge()
    {
        var assembly = Assembly.GetExecutingAssembly();
        string? infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return $"v{infoVersion}";
        }

        Version? fallback = assembly.GetName().Version;
        return fallback is not null
            ? $"v{fallback.Major}.{fallback.Minor}.{fallback.Build}"
            : "v0.0.0";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uiRefreshTimer.Stop();
        _uiRefreshTimer.Tick -= OnUiTimerTick;

        PreviewAudioStrip.UserModified -= MarkDirty;
        ProgramAudioStrip.UserModified -= MarkDirty;

        _switcherEngine.SwitcherStateUpdated -= OnSwitcherStateUpdated;
        _switcherEngine.MediaAlert -= OnMediaAlert;
        _switcherEngine.SourceSignalLost -= OnSourceSignalLost;
        _switcherEngine.OutputFaulted -= OnOutputFaulted;
        _audioEngine.AudioAlert -= OnAudioEngineAlert;

        _switcherEngine.DetachOutputWindow();
        _switcherEngine.Stop();
        _switcherEngine.Dispose();

        _audioEngine.Stop();
        _audioEngine.Dispose();

        foreach (var tile in Sources)
        {
            tile.Dispose();
        }

        PreviewFrameBitmap.Dispose();
        ProgramFrameBitmap.Dispose();
    }
}
