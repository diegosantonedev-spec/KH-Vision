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
using KHvision.App.Services;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;
using KHvision.Core.Updates;
using KHvision.Engine.Captions;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel principale della console di regia KHvision.
/// Coordina il compositor GPU Direct3D 11, il motore audio WASAPI,
/// le sorgenti dinamiche (Immagini + Video FFmpeg), il Media Transport e la telemetria live.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, ICueBridgeHost, IDisposable
{
    private readonly ISourceProvider _sourceProvider;
    private readonly IVideoSwitcherEngine _switcherEngine;
    private readonly IAudioEngine _audioEngine;
    private readonly IProjectService _projectService;
    private readonly IKhTimerConnector _khTimerConnector;
    private readonly IWebRemoteServer _webRemoteServer;
    private readonly IAppSettingsService _settingsService;
    private readonly IUpdateCheckService _updateCheckService;
    private readonly IAppLogger _logger;
    private readonly CaptionModelManager _captionModelManager;
    private readonly CaptionPipelineService _captionPipeline;
    private readonly CueExecutionBridge _cueBridge;
    private readonly ShowCueEngine _cueEngine;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly Stopwatch _clockWatch = Stopwatch.StartNew();
    private readonly string _startupCanvasPreset;
    private AppSettings _appSettings;

    private const long StagePreviewMinIntervalMs = 85; // ~11.8 fps (throttling Monitor di Palco <= 12 fps)

    private readonly Action _applyPreviewFrameAction;
    private readonly Action _applyProgramFrameAction;
    private readonly Action _applyStagePreviewFrameAction;

    private double _lastTickSeconds;
    private double _ftbBlinkAccumulator;
    private double _telemetryAccumulator;
    private double _cueProgressAccumulator;
    private double _webRemoteSnapshotAccumulator;
    private long _webRemoteSnapshotVersion;
    private long _webRemoteCuesVersion;
    private WebRemoteStateSnapshot? _lastWebRemoteSnapshot;
    private WebRemoteCuesSnapshot? _lastWebRemoteCuesSnapshot;
    private string? _lastWebRemoteQrPayload;
    private readonly CueMediaSeekGuard _cueMediaSeekGuard = new();
    private readonly CueLocalCountdownTracker _cueLocalCountdown = new();
    private int _cueProgressReportInFlight;
    private Guid _lastActiveCueRunToken = Guid.Empty;
    private long _lastPreviewFrameSeq;
    private long _lastProgramFrameSeq;
    private long _latestPreviewReadySeq;
    private long _latestProgramReadySeq;
    private int _pvwUiDispatchPending;
    private int _pgmUiDispatchPending;
    private int _stageUiDispatchPending;
    private long _lastStagePreviewTickMs;
    private volatile bool _isStageMonitorWindowVisible;
    private int _lastClockSecond = -1;

    // Cache dei valori computati del Monitor di Palco e KH Timer per evitare PropertyChanged ridondanti
    private bool _stageComputedCacheInitialized;
    private string? _cachedStageButtonLabel;
    private string? _cachedStageTooltipText;
    private bool _cachedStageShowClock;
    private bool _cachedStageShowKhTimer;
    private bool _cachedStageShowProgramPreview;
    private bool _cachedStageShowPartTitleSetting;
    private bool _cachedStageShowTimerHero;
    private bool _cachedStageShowTopClock;
    private bool _cachedStageShowHeroClock;
    private bool _cachedStageShowLeftColumn;
    private bool _cachedStageShowPartTitle;
    private bool _cachedStageHasScheduleBadge;
    private bool _cachedStageShowTopStrip;
    private string? _cachedStageProgramBadgeText;

    private bool _khTimerComputedCacheInitialized;
    private bool _cachedCanConnectKhTimer;
    private bool _cachedCanDisconnectKhTimer;
    private bool _cachedIsKhTimerBadgeWarning;
    private bool _cachedIsKhTimerBadgeError;
    private bool _suppressOutputEvent;
    private bool _suppressStageEvent;
    private bool _suppressMonitorDirty;
    private bool _suppressAudioDeviceEvents;
    private bool _suppressTransportCallbacks;
    private bool _suppressWindowCaptureCallbacks;
    private bool _suppressCameraCallbacks;
    private bool _suppressDskCallbacks;
    private bool _suppressDskPresetSelection;
    private bool _suppressPipCallbacks;
    private bool _suppressGainCallbacks;
    private bool _suppressBgmCallbacks;
    private bool _suppressDirtyTracking;
    private bool _isUserSeeking;
    private string? _activeTransportSourceId;
    private string? _activeWindowCaptureSourceId;
    private string? _activeCameraSourceId;
    private string? _activeGainSourceId;
    private string? _activeContextualSourceId;
    private MonitorInfo? _activeLiveMonitor;
    private MonitorInfo? _disconnectedLiveMonitor;
    private MonitorInfo? _activeStageMonitor;
    private MonitorInfo? _disconnectedStageMonitor;
    private double _stageOvertimeBlinkAccumulator;
    private Bitmap? _customDskLogoPreviewBitmap;
    private UpdateCheckResult? _latestUpdateResult;
    private IReadOnlyList<RemoteNotice> _activeNotices = [];
    private ProjectCaptionsOverrides? _projectCaptionsOverrides;
    private CaptionDisplayState _latestCaptionDisplayState = CaptionDisplayState.CreateInitial(DateTimeOffset.UtcNow);
    private int _captionUiDispatchPending;
    private int _captionRestartGeneration;
    private bool _suppressCaptionsGlossaryDirty;
    private bool _projectGlossaryRestartPending;
    private string? _lastVideoCaptionTargetsKey;
    private int _videoCaptionTargetsPushGen;
    private long _lastCpuSampleWallMs;
    private double _lastCpuTotalProcessorMs;
    private int _lastCpuPercent;
    private bool _disposed;

    [ObservableProperty]
    private string? _currentProjectPath;

    [ObservableProperty]
    private string? _customProjectName;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    private bool _isStatusWarning;

    [ObservableProperty]
    private bool _isOutputWaitingReconnect;

    [ObservableProperty]
    private bool _isStageMonitorLive;

    [ObservableProperty]
    private bool _isStageMonitorWaitingReconnect;

    [ObservableProperty]
    private string _stageClockText = DateTime.Now.ToString("HH:mm:ss");

    [ObservableProperty]
    private bool _isStageOvertimeBlinkLit;

    [ObservableProperty]
    private bool _isWindowCaptureReconnecting;

    // Modalità Blocco Operatore (SAFE LOCK - Ctrl+L)
    [ObservableProperty]
    private bool _isSafeLocked;

    // Stato Widget & Connettore HTTP KH Timer
    [ObservableProperty]
    private KhTimerConnectionStatus _khTimerConnectionStatus = KhTimerConnectionStatus.Disconnected;

    [ObservableProperty]
    private bool _isKhTimerConnected;

    [ObservableProperty]
    private bool _isKhTimerConnecting;

    [ObservableProperty]
    private bool _isKhTimerWarning;

    [ObservableProperty]
    private bool _isKhTimerOvertime;

    [ObservableProperty]
    private bool _isKhTimerErrorState;

    [ObservableProperty]
    private string _khTimerServerUrl = string.Empty;

    [ObservableProperty]
    private string _khTimerWidgetMainText = "OFF";

    [ObservableProperty]
    private string _khTimerWidgetSubText = string.Empty;

    [ObservableProperty]
    private string _khTimerTooltipText = LocalizationService.Instance.Get("KhTimer_TooltipDisconnected");

    [ObservableProperty]
    private string _khTimerTimeText = "--:--";

    [ObservableProperty]
    private string _khTimerPartTitle = string.Empty;

    [ObservableProperty]
    private string _khTimerStatusLabel = LocalizationService.Instance.Get("KhTimer_Status_Disconnected");

    [ObservableProperty]
    private string _khTimerStatusDetail = LocalizationService.Instance.Get("KhTimer_Status_DisconnectedDetail");

    [ObservableProperty]
    private string _khTimerScheduleSummary = string.Empty;

    [ObservableProperty]
    private string _khTimerProgramSummary = LocalizationService.Instance.Get("KhTimer_NoProgramSynced");

    [ObservableProperty]
    private string _khTimerActivePartSummary = string.Empty;

    [ObservableProperty]
    private bool _showKhTimerOnProgram;

    // Stato Micro Web-Remote & Tally Light (LAN protetto da PIN + QR Code solo in RAM)
    [ObservableProperty]
    private bool _webRemoteEnabled;

    [ObservableProperty]
    private int _webRemotePort = WebRemoteSettings.DefaultPort;

    [ObservableProperty]
    private bool _webRemoteAllowCommands;

    [ObservableProperty]
    private bool _webRemoteIncludePipInTally = true;

    [ObservableProperty]
    private bool _isWebRemoteRunning;

    [ObservableProperty]
    private bool _isWebRemoteBusy;

    [ObservableProperty]
    private string _webRemoteListenUrl = string.Empty;

    [ObservableProperty]
    private string _webRemotePairUrl = string.Empty;

    [ObservableProperty]
    private string _webRemotePin = string.Empty;

    [ObservableProperty]
    private int _webRemoteActiveClientsCount;

    [ObservableProperty]
    private string _webRemoteErrorMessage = string.Empty;

    [ObservableProperty]
    private Bitmap? _webRemoteQrBitmap;

    // Stato Downstream Keyer (DSK), Audio BGM & Tab Deck (SORGENTI | AUDIO / BGM | DSK OVERLAY)
    // 0 = SORGENTI, 1 = AUDIO / BGM, 2 = DSK OVERLAY
    [ObservableProperty]
    private int _activeDeckTabIndex;

    [ObservableProperty]
    private bool _bgmFollowsFtb = true;

    [ObservableProperty]
    private bool _isAnyBgmPlaying;

    [ObservableProperty]
    private DskPresetViewModel? _selectedDskPreset;

    // Stato Gain / Trim dB live per sorgente contestuale (Video / Camera con audio)
    [ObservableProperty]
    private bool _hasContextualSourceAudio;

    [ObservableProperty]
    private double _contextualSourceGainDb;

    [ObservableProperty]
    private string _contextualSourceAudioName = string.Empty;

    // Stato Barra Contestuale Immagine (per rinomina/info rapide)
    [ObservableProperty]
    private bool _hasActiveImageBar;

    [ObservableProperty]
    private string _imageBarName = string.Empty;

    [ObservableProperty]
    private string _imageBarBusTag = "—";

    [ObservableProperty]
    private bool _isImageBarProgramBus;

    [ObservableProperty]
    private string _imageBarResolutionText = string.Empty;

    [ObservableProperty]
    private bool _isDskOnAir;

    [ObservableProperty]
    private bool _isDskTransitioning;

    [ObservableProperty]
    private double _dskFadeProgress;

    [ObservableProperty]
    private int _dskFadeDurationMs = 350;

    [ObservableProperty]
    private DskOverlayKind _dskActiveKind = DskOverlayKind.LowerThird;

    [ObservableProperty]
    private string _dskTitle = string.Empty;

    [ObservableProperty]
    private string _dskSubtitle = string.Empty;

    [ObservableProperty]
    private DskLowerThirdPosition _dskPosition = DskLowerThirdPosition.BottomLeft;

    [ObservableProperty]
    private string _dskAccentColorHex = "#E6E8EC";

    [ObservableProperty]
    private string? _dskLogoImagePath;

    [ObservableProperty]
    private bool _dskLogoUseOfficialBrand;

    [ObservableProperty]
    private Bitmap? _dskLogoPreviewBitmap;

    [ObservableProperty]
    private DskLogoCorner _dskLogoCorner = DskLogoCorner.TopRight;

    [ObservableProperty]
    private double _dskLogoScalePercent = 14.0;

    [ObservableProperty]
    private double _dskLogoOpacityPercent = 90.0;

    // Stato Picture-in-Picture (PiP / LIS) hardware GPU
    [ObservableProperty]
    private bool _isPipOnAir;

    [ObservableProperty]
    private bool _isPipTransitioning;

    [ObservableProperty]
    private double _pipFadeProgress;

    [ObservableProperty]
    private PipSourceOption? _selectedPipSourceOption;

    [ObservableProperty]
    private PipCornerPreset _pipCornerPreset = PipCornerPreset.BottomRight;

    [ObservableProperty]
    private double _pipPosX = 0.97;

    [ObservableProperty]
    private double _pipPosY = 0.97;

    [ObservableProperty]
    private double _pipScalePercent = 28.0;

    [ObservableProperty]
    private double _pipCropLeftPercent;

    [ObservableProperty]
    private double _pipCropRightPercent;

    [ObservableProperty]
    private double _pipCropTopPercent;

    [ObservableProperty]
    private double _pipCropBottomPercent;

    [ObservableProperty]
    private int _pipBorderThicknessPx = 2;

    [ObservableProperty]
    private string _pipBorderColorHex = PipConfig.DefaultBorderColorHex;

    [ObservableProperty]
    private double _pipMarginPercent = 3.0;

    [ObservableProperty]
    private int _pipFadeDurationMs = 300;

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
    [NotifyCanExecuteChangedFor(nameof(FadeCommand))]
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
    private long _stageProgramFrameVersion;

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
    private string _transportSourceName = LocalizationService.Instance.Get("Main_Transport_NoActiveVideo");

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
    private string _statusFpsText = "0.0 FPS";

    [ObservableProperty]
    private string _statusDropsText = "Drops: 0";

    [ObservableProperty]
    private bool _hasFrameDrops;

    [ObservableProperty]
    private string _statusLoadText = "GPU 0% · CPU 0%";

    [ObservableProperty]
    private string _statusMessage = LocalizationService.Instance.Get("Main_Status_ReadyInit");

    [ObservableProperty]
    private string _clockText = DateTime.Now.ToString("HH:mm:ss");

    // Stato Controllo Aggiornamenti & Avvisi Operativi (npoint.io)
    [ObservableProperty]
    private bool _isCheckingUpdates;

    [ObservableProperty]
    private bool _isUpdateAvailable;

    [ObservableProperty]
    private bool _isMandatoryUpdate;

    [ObservableProperty]
    private string _updateTargetVersion = string.Empty;

    [ObservableProperty]
    private string _updateLastCheckSummary = LocalizationService.Instance.Get("Update_Summary_NeverChecked");

    [ObservableProperty]
    private bool _hasActiveNotices;

    [ObservableProperty]
    private int _activeNoticesCount;

    [ObservableProperty]
    private bool _hasCriticalActiveNotice;

    [ObservableProperty]
    private bool _hasWarningActiveNotice;

    // Messaggio breve e fascia Cue Strip per il Monitor di Palco (Step 7C)
    [ObservableProperty]
    private string _currentCueStageMessage = string.Empty;

    [ObservableProperty]
    private bool _stageShowCueStrip;

    [ObservableProperty]
    private string _stageCueNowBadgeText = "IDLE";

    [ObservableProperty]
    private bool _stageCueIsActive;

    [ObservableProperty]
    private bool _stageCueIsOverridden;

    [ObservableProperty]
    private string _stageCueNowText = string.Empty;

    [ObservableProperty]
    private string _stageCueNextText = string.Empty;

    [ObservableProperty]
    private bool _stageCueIsEndOfSheet;

    [ObservableProperty]
    private bool _stageCueHasRemaining;

    [ObservableProperty]
    private string _stageCueRemainingText = string.Empty;

    [ObservableProperty]
    private bool _stageCueIsRemainingWarning;

    [ObservableProperty]
    private bool _stageCueIsRemainingCritical;

    // Stato Live Captions Offline (Step 8C)
    [ObservableProperty]
    private CaptionDisplayState _captionDisplayState = CaptionDisplayState.CreateInitial(DateTimeOffset.UtcNow);

    [ObservableProperty]
    private bool _isCaptionsBusy;

    [ObservableProperty]
    private bool _isCaptionsDebugWavRecording;

    [ObservableProperty]
    private string _captionsTelemetryLine = LocalizationService.Instance.Get("Captions_Telemetry_Idle");

    [ObservableProperty]
    private string _captionsTelemetryTooltip = LocalizationService.Instance.Get("Captions_Telemetry_Idle");

    [ObservableProperty]
    private string _captionsTelemetryModeChip = LocalizationService.Instance.Get("Captions_Telemetry_ModeIdle");

    [ObservableProperty]
    private string _captionsTelemetryInputChip = "IN: -- dB";

    [ObservableProperty]
    private string _captionsTelemetryVadChip = "VAD: IDLE";

    [ObservableProperty]
    private string _captionsTelemetryInfChip = "INF: -- ms";

    [ObservableProperty]
    private string _captionsTelemetrySyncSourceName = string.Empty;

    [ObservableProperty]
    private bool _hasCaptionsTelemetrySyncSource;

    [ObservableProperty]
    private string _captionsTelemetryWorkerChip = string.Empty;

    [ObservableProperty]
    private bool _hasCaptionsTelemetryWorkerChip;

    [ObservableProperty]
    private bool _isCaptionsTelemetryWorkerChipActive;

    [ObservableProperty]
    private bool _isCaptionsTelemetryModeWarning;

    [ObservableProperty]
    private bool _isCaptionsTelemetryLiveMode = true;

    [ObservableProperty]
    private bool _isCaptionsTelemetryEngineActive;

    [ObservableProperty]
    private bool _isCaptionsTelemetryInputWarning;

    [ObservableProperty]
    private bool _isCaptionsTelemetryVadSpeech;

    [ObservableProperty]
    private bool _isCaptionsTelemetryInfWarning;

    [ObservableProperty]
    private bool _isCaptionsTelemetryWarning;

    [ObservableProperty]
    private bool _isCaptionsTelemetrySyncSrt;

    [ObservableProperty]
    private bool _isCaptionsTelemetrySyncPreRendered;

    [ObservableProperty]
    private bool _isCaptionsPreRenderingActive;

    [ObservableProperty]
    private string _captionsPreRenderStatusLine = string.Empty;

    [ObservableProperty]
    private double _captionsPreRenderProgressPercent;

    [ObservableProperty]
    private bool _hasCaptionsVideoStatusBar;

    [ObservableProperty]
    private string _captionsVideoStatusTitle = string.Empty;

    [ObservableProperty]
    private string _captionsVideoStatusMetric = string.Empty;

    [ObservableProperty]
    private string _captionsVideoStatusDetail = string.Empty;

    [ObservableProperty]
    private bool _hasCaptionsVideoStatusDetail;

    [ObservableProperty]
    private bool _isCaptionsVideoStatusPreRendering;

    [ObservableProperty]
    private bool _isCaptionsVideoStatusReady;

    [ObservableProperty]
    private bool _isCaptionsVideoStatusSrt;

    [ObservableProperty]
    private bool _isCaptionsVideoStatusError;

    [ObservableProperty]
    private string _captionsVideoStatusTooltip = string.Empty;

    [ObservableProperty]
    private string _projectCaptionsGlossaryText = string.Empty;

    public bool StageCueHasStageNote => StageShowCueStrip && !string.IsNullOrWhiteSpace(CurrentCueStageMessage);

    partial void OnCurrentCueStageMessageChanged(string value)
    {
        OnPropertyChanged(nameof(StageCueHasStageNote));
        PushWebRemoteSnapshot();
    }

    partial void OnStageShowCueStripChanged(bool value)
    {
        OnPropertyChanged(nameof(StageCueHasStageNote));
    }

    public MainWindowViewModel(
        ISourceProvider sourceProvider,
        IVideoSwitcherEngine switcherEngine,
        IAudioEngine audioEngine,
        IProjectService projectService,
        IKhTimerConnector khTimerConnector,
        IWebRemoteServer webRemoteServer,
        IAppSettingsService settingsService,
        IUpdateCheckService updateCheckService,
        AppSettings appSettings,
        IAppLogger logger)
    {
        _sourceProvider = sourceProvider;
        _switcherEngine = switcherEngine;
        _audioEngine = audioEngine;
        _projectService = projectService;
        _khTimerConnector = khTimerConnector;
        _webRemoteServer = webRemoteServer;
        _settingsService = settingsService;
        _updateCheckService = updateCheckService;
        _appSettings = appSettings.Clone().Normalize();
        _startupCanvasPreset = _appSettings.Video.CanvasPreset;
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

        // Delegati preallocati per il dispatch zero-allocation dei frame PVW / PGM / Stage Monitor
        _applyPreviewFrameAction = ApplyPreviewFrameOnUiThread;
        _applyProgramFrameAction = ApplyProgramFrameOnUiThread;
        _applyStagePreviewFrameAction = ApplyStagePreviewFrameOnUiThread;

        PreviewAudioStrip = new AudioStripViewModel(AudioBusType.Preview, "PVW", "CUE", isProgramBus: false, _audioEngine);
        ProgramAudioStrip = new AudioStripViewModel(AudioBusType.Program, "PGM", "MASTER", isProgramBus: true, _audioEngine);
        PreviewAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: _appSettings.Audio.DefaultAfvEnabled);
        ProgramAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: _appSettings.Audio.DefaultAfvEnabled);
        PreviewAudioStrip.UserModified += MarkDirty;
        ProgramAudioStrip.UserModified += MarkDirty;

        // Sincronizzazione dello switcher video -> motore audio WASAPI & anteprime UI non bloccanti
        _switcherEngine.SwitcherStateUpdated += OnSwitcherStateUpdated;
        _switcherEngine.PreviewFrameReady += OnPreviewFrameReady;
        _switcherEngine.ProgramFrameReady += OnProgramFrameReady;
        _switcherEngine.MediaAlert += OnMediaAlert;
        _switcherEngine.SourceSignalLost += OnSourceSignalLost;
        _switcherEngine.OutputFaulted += OnOutputFaulted;
        _switcherEngine.PipAlert += OnPipAlert;
        _audioEngine.AudioAlert += OnAudioEngineAlert;
        _khTimerConnector.StateChanged += OnKhTimerStateChanged;
        _khTimerConnector.ProgramChanged += OnKhTimerProgramChanged;
        _khTimerConnector.ConnectorAlert += OnKhTimerAlert;
        _webRemoteServer.StatusChanged += OnWebRemoteStatusChanged;
        _webRemoteServer.CommandReceived += OnWebRemoteCommandReceived;

        _audioEngine.IsTestToneEnabled = false;
        _audioEngine.BgmFollowsFtb = true;
        _audioEngine.SetLimiterCeilingDb(_appSettings.Audio.LimiterCeilingDb);
        _audioEngine.Start();
        ApplyAudioDevicesToUi(_audioEngine.GetOutputDevices(), announceStatus: false);
        _ = ApplyDefaultAudioDevicesFromSettingsAsync();

        KhTimerServerUrl = _appSettings.KhTimer.ServerUrl;
        ShowKhTimerOnProgram = _appSettings.KhTimer.ShowOverlayOnProgram;
        WebRemoteEnabled = _appSettings.WebRemote.Enabled;
        WebRemotePort = _appSettings.WebRemote.Port;
        WebRemoteAllowCommands = _appSettings.WebRemote.AllowRemoteCommands;
        WebRemoteIncludePipInTally = _appSettings.WebRemote.IncludePipInTally;
        ApplyKhTimerStateToUi(_khTimerConnector.CurrentState);
        ApplyKhTimerProgramToUi(_khTimerConnector.CurrentProgram);
        PushDskStateToEngine(markDirty: false);
        RebuildPipSourceOptions();
        PushPipConfigToEngine(markDirty: false);
        UpdateStageClockText();

        // Pipeline Offline Live Captions (Step 8C: worker isolato + tap WASAPI Pre-BGM)
        _captionModelManager = new CaptionModelManager(logger: _logger);
        _captionPipeline = new CaptionPipelineService(
            _captionModelManager,
            programAudioTapSource: _audioEngine as ICaptionAudioTapSource,
            logger: _logger);
        _captionPipeline.DisplayStateChanged += OnCaptionDisplayStateChanged;
        _captionPipeline.VideoCaptionStatusChanged += OnVideoCaptionStatusChanged;
        CaptionsSettings initialCaptionsEffective = _captionPipeline.UpdateLiveConfiguration(
            _appSettings.Captions,
            _projectCaptionsOverrides,
            out _);
        _latestCaptionDisplayState = _captionPipeline.CurrentState;
        CaptionDisplayState = _latestCaptionDisplayState;
        _switcherEngine.SetCaptionOverlay(_latestCaptionDisplayState, initialCaptionsEffective);

        // Motore Cue-Driven & Cue Dock (Step 7B + 7C)
        _cueBridge = new CueExecutionBridge(this, _audioEngine, _logger);
        _cueEngine = new ShowCueEngine(_cueBridge);
        CueDock = new CueDockViewModel(
            _cueEngine,
            ResolveCueSourceName,
            _cueBridge.IsSourceAvailable,
            CaptureLiveConsoleSnapshot,
            SetStatus,
            MarkDirty);
        CueDock.SyncSourcesAndPresets(Sources, DskPresets);
        _cueEngine.StateChanged += OnCueEngineStateChanged;
        CueDock.SheetContentChanged += OnCueSheetContentChanged;
        LocalizationService.Instance.LanguageChanged += OnUiLanguageChanged;
        _webRemoteServer.CueGoHandler = HandleWebRemoteCueGoAsync;
        _webRemoteServer.CueToggleHoldAutoHandler = HandleWebRemoteCueToggleHoldAutoAsync;
        UpdateStageCueStripState(remainingSeconds: null);

        _switcherEngine.Start();
        SyncSwitcherState();
        PushActiveVideoCaptionTargets(force: true);
        PushWebRemoteSnapshot(force: true);
        if (_appSettings.WebRemote.Enabled)
        {
            _ = StartWebRemoteOnStartupAsync();
        }
        UpdateTelemetryText();
        StatusMessage = LocalizationService.Instance.Format("Main_Status_ReadyFps", _switcherEngine.TargetFps);

        // Loop UI ~30Hz per telemetria, VU meter e transport (priorità Background per non bloccare mai input o render)
        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiRefreshTimer.Tick += OnUiTimerTick;
        _uiRefreshTimer.Start();
    }

    public event Action? MonitorRefreshRequested;
    public event Action<bool, MonitorInfo?>? OutputLiveStateChanged;
    public event Action<bool, MonitorInfo?>? StageMonitorLiveStateChanged;
    public event Action? AddImageFileRequested;
    public event Action? AddVideoFileRequested;
    public event Action? AddAudioFilesRequested;
    public event Action? AddWindowCaptureRequested;
    public event Action? AddCameraRequested;
    public event Action<string, string>? RenameSourceRequested;
    public event Action<IReadOnlyList<DskPresetItem>, int, int>? KhTimerPresetImportConflictRequested;
    public event Action? NewProjectRequested;
    public event Action? OpenProjectRequested;
    public event Action? SaveProjectRequested;
    public event Action? SaveProjectAsRequested;
    public event Action? OpenDiagnosticsRequested;
    public event Action<int>? OpenSettingsRequested;
    public event Action<string>? RenameProjectRequested;
    public event Action? OpenKhTimerRequested;
    public event Action? OpenWebRemoteRequested;
    public event Action? PickDskLogoRequested;
    public event Action<UpdateCheckResult>? OpenUpdateDialogRequested;
    public event Action<IReadOnlyList<RemoteNotice>>? OpenNoticesDialogRequested;

    public bool CheckUpdatesOnStartup => _appSettings.CheckUpdatesOnStartup;
    public bool IncludeBetaUpdates => _appSettings.IncludeBetaUpdates;
    public UpdateCheckResult? LatestUpdateResult => _latestUpdateResult;
    public IReadOnlyList<RemoteNotice> ActiveNotices => _activeNotices;

    public string UpdateBadgeLabel => IsMandatoryUpdate
        ? LocalizationService.Instance.Get("Main_UpdateBadge_Mandatory")
        : string.IsNullOrWhiteSpace(UpdateTargetVersion)
            ? LocalizationService.Instance.Get("Main_UpdateBadge_Generic")
            : LocalizationService.Instance.Format("Main_UpdateBadge_Version", UpdateTargetVersion);

    public string UpdateBadgeTooltip => IsMandatoryUpdate
        ? LocalizationService.Instance.Format("Main_UpdateBadge_TooltipMandatory", UpdateTargetVersion)
        : LocalizationService.Instance.Format("Main_UpdateBadge_TooltipOptional", UpdateTargetVersion);

    public string ActiveNoticesBadgeLabel => ActiveNoticesCount == 1
        ? LocalizationService.Instance.Get("Main_NoticesBadge_Single")
        : LocalizationService.Instance.Format("Main_NoticesBadge_Multiple", ActiveNoticesCount);

    public bool IsNotSafeLocked => !IsSafeLocked;
    public string SafeLockLabel => IsSafeLocked ? "LOCKED" : "SAFE LOCK";

    public bool IsSourcesTabSelected => ActiveDeckTabIndex == 0;
    public bool IsBgmTabSelected => ActiveDeckTabIndex == 1;
    public bool IsDskTabSelected => ActiveDeckTabIndex == 2;
    public bool IsPipTabSelected => ActiveDeckTabIndex == 3;
    public bool IsCaptionsTabSelected => ActiveDeckTabIndex == 4;

    // Accessori Captions per SettingsWindow e futuri sink Step 8D (RegisterBroadcastSink)
    public CaptionModelManager CaptionModelManager => _captionModelManager;
    public ICaptionPipeline CaptionPipeline => _captionPipeline;
    public bool IsCaptionPipelineRunning => _captionPipeline.IsRunning;
    public bool IsCaptionsVideosOnlyMode => _captionPipeline.EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly;
    public string CaptionActiveRunningModelId => _captionPipeline.IsWorkerRunning
        ? _captionPipeline.EffectiveSettings.SelectedModelId
        : string.Empty;

    public CaptionPipelineStatus CaptionsStatus => CaptionDisplayState.Status;
    public bool IsCaptionsOnAir => CaptionDisplayState.IsOnAir;
    public bool IsCaptionsPanicMuted => CaptionDisplayState.IsPanicMuted;
    public bool IsCaptionsEngineActive => CaptionsStatus is
        CaptionPipelineStatus.Running or
        CaptionPipelineStatus.Starting or
        CaptionPipelineStatus.Restarting or
        CaptionPipelineStatus.PanicMuted;

    public bool IsCaptionsTabTallyOnAir => IsCaptionsOnAir && !IsCaptionsPanicMuted;
    public bool IsCaptionsTabTallyPanic => IsCaptionsPanicMuted;
    public bool IsCaptionsTabTallyRunning => !IsCaptionsOnAir && !IsCaptionsPanicMuted && CaptionsStatus == CaptionPipelineStatus.Running;

    public bool IsCaptionsStatusLive => CaptionsStatus == CaptionPipelineStatus.Running && !IsCaptionsPanicMuted;
    public bool IsCaptionsStatusWarning => CaptionsStatus is
        CaptionPipelineStatus.Starting or
        CaptionPipelineStatus.Restarting or
        CaptionPipelineStatus.ModelMissing or
        CaptionPipelineStatus.Paused;
    public bool IsCaptionsStatusError => CaptionsStatus is
        CaptionPipelineStatus.Faulted or
        CaptionPipelineStatus.PanicMuted;

    public string CaptionsStatusBadgeText => CaptionsStatus switch
    {
        CaptionPipelineStatus.ModelMissing => LocalizationService.Instance.Get("Captions_Status_ModelMissing"),
        CaptionPipelineStatus.Starting => LocalizationService.Instance.Get("Captions_Status_Starting"),
        CaptionPipelineStatus.Running => IsCaptionsVideosOnlyMode
            ? LocalizationService.Instance.Get("Captions_Status_VideosOnlyArmed")
            : LocalizationService.Instance.Get("Captions_Status_Live"),
        CaptionPipelineStatus.Paused => LocalizationService.Instance.Get("Captions_Status_Paused"),
        CaptionPipelineStatus.Restarting => LocalizationService.Instance.Get("Captions_Status_Restarting"),
        CaptionPipelineStatus.PanicMuted => LocalizationService.Instance.Get("Captions_Status_PanicMuted"),
        CaptionPipelineStatus.Faulted => LocalizationService.Instance.Get("Captions_Status_Faulted"),
        _ => LocalizationService.Instance.Get("Captions_Status_Off")
    };

    public string CaptionsDetectedLanguageBadge => string.IsNullOrWhiteSpace(CaptionDisplayState.DetectedLanguage)
        ? string.Empty
        : CaptionDisplayState.DetectedLanguage.Trim().ToUpperInvariant();

    public bool HasCaptionsDetectedLanguage => !string.IsNullOrWhiteSpace(CaptionsDetectedLanguageBadge);

    public bool IsCaptionsModelMissing =>
        CaptionsStatus == CaptionPipelineStatus.ModelMissing ||
        (!IsCaptionsVideosOnlyMode && !IsCaptionsEngineActive && !_captionModelManager.IsModelInstalled(_appSettings.Captions.SelectedModelId));

    public string CaptionsStartStopButtonLabel => IsCaptionsBusy
        ? LocalizationService.Instance.Get("Captions_Btn_Working")
        : IsCaptionsVideosOnlyMode
            ? (IsCaptionsEngineActive
                ? LocalizationService.Instance.Get("Captions_Btn_StopVideoCc")
                : LocalizationService.Instance.Get("Captions_Btn_EnableVideoCc"))
            : (IsCaptionsEngineActive
                ? LocalizationService.Instance.Get("Captions_Btn_Stop")
                : LocalizationService.Instance.Get("Captions_Btn_Start"));

    public string CaptionsStartStopTooltip => IsCaptionsVideosOnlyMode
        ? LocalizationService.Instance.Get("Captions_Btn_StartStopTooltipVideosOnly")
        : LocalizationService.Instance.Get("Captions_Btn_StartStopTooltip");

    // SAFE LOCK: START/STOP motore, WAV diagnostico e modifica glossario/impostazioni sono bloccati; ON AIR e PANIC CLEAR restano sempre operativi
    public bool CanToggleCaptionsEngine => !IsSafeLocked && !IsCaptionsBusy;

    public bool CanCaptureCaptionsDebugWav =>
        !IsSafeLocked &&
        !IsCaptionsBusy &&
        !IsCaptionsDebugWavRecording &&
        !IsCaptionsVideosOnlyMode &&
        CaptionsStatus == CaptionPipelineStatus.Running;

    public string CaptionsDebugWavTooltip => IsCaptionsVideosOnlyMode
        ? LocalizationService.Instance.Get("Captions_Btn_SaveDebugWavTooltipVideosOnly")
        : LocalizationService.Instance.Get("Captions_Btn_SaveDebugWavTooltip");

    public string CaptionsDebugWavButtonLabel => IsCaptionsDebugWavRecording
        ? LocalizationService.Instance.Get("Captions_Btn_SaveDebugWavRecording")
        : LocalizationService.Instance.Get("Captions_Btn_SaveDebugWav");

    public string CaptionsOnAirButtonLabel => IsCaptionsOnAir
        ? LocalizationService.Instance.Get("Captions_Btn_OnAir")
        : LocalizationService.Instance.Get("Captions_Btn_OffAir");

    public string CaptionsPanicButtonLabel => IsCaptionsPanicMuted
        ? LocalizationService.Instance.Get("Captions_Btn_Resume")
        : LocalizationService.Instance.Get("Captions_Btn_PanicClear");

    public bool HasCaptionsPreviewText => CaptionDisplayState.HasVisibleText;
    public string CaptionsPreviewLine1 => CaptionDisplayState.Line1;
    public string CaptionsPreviewLine2 => CaptionDisplayState.Line2;
    public string CaptionsPreviewLine3 => CaptionDisplayState.Line3;
    public bool HasCaptionsPreviewLine2 => !string.IsNullOrWhiteSpace(CaptionDisplayState.Line2);
    public bool HasCaptionsPreviewLine3 => !string.IsNullOrWhiteSpace(CaptionDisplayState.Line3);

    public string CaptionsPreviewPlaceholderText
    {
        get
        {
            if (IsCaptionsPanicMuted)
            {
                return LocalizationService.Instance.Get("Captions_Preview_PanicMuted");
            }

            if (IsCaptionsModelMissing)
            {
                return LocalizationService.Instance.Get("Captions_Preview_ModelMissing");
            }

            if (CaptionsStatus == CaptionPipelineStatus.Starting)
            {
                return LocalizationService.Instance.Get("Captions_Preview_Starting");
            }

            if (CaptionsStatus == CaptionPipelineStatus.Restarting)
            {
                return LocalizationService.Instance.Get("Captions_Preview_Restarting");
            }

            if (CaptionsStatus == CaptionPipelineStatus.Running)
            {
                return IsCaptionsVideosOnlyMode
                    ? LocalizationService.Instance.Get("Captions_Preview_VideosOnlyArmed")
                    : LocalizationService.Instance.Get("Captions_Preview_Listening");
            }

            return IsCaptionsVideosOnlyMode
                ? LocalizationService.Instance.Get("Captions_Preview_VideosOnlyOff")
                : LocalizationService.Instance.Get("Captions_Preview_EngineOff");
        }
    }

    public bool HasCaptionsLastError => !string.IsNullOrWhiteSpace(CaptionDisplayState.LastError);
    public string CaptionsLastErrorText => CaptionDisplayState.LastError ?? string.Empty;

    public string CaptionsActiveProfileSummary
    {
        get
        {
            CaptionsSettings cfg = _captionPipeline.EffectiveSettings;
            CaptionModelDescriptor model = CaptionModelCatalog.ResolveOrDefault(cfg.SelectedModelId);
            string audioLabel = cfg.OperatingMode == CaptionOperatingMode.VideosOnly
                ? LocalizationService.Instance.Get("Captions_AudioShort_VideosOnly")
                : (cfg.AudioSourceMode == CaptionAudioSourceMode.ProgramPreBgm
                    ? LocalizationService.Instance.Get("Captions_AudioShort_PreBgm")
                    : LocalizationService.Instance.Get("Captions_AudioShort_Dedicated"));
            string langLabel = string.Equals(cfg.SourceLanguage, CaptionLanguageHelper.AutoLanguage, StringComparison.OrdinalIgnoreCase)
                ? "AUTO"
                : cfg.SourceLanguage.ToUpperInvariant();
            if (cfg.TranslateToEnglish)
            {
                langLabel += " → EN";
            }

            return $"{model.DisplayName} · {langLabel} · {audioLabel}";
        }
    }

    // Monitor di Palco: fascia sottotitoli visibile SOLO se ShowOnStageMonitor && IsOnAir && !IsPanicMuted && HasVisibleText
    public bool StageShowCaptionsStrip =>
        _appSettings.Captions.ShowOnStageMonitor &&
        CaptionDisplayState.IsOnAir &&
        !CaptionDisplayState.IsPanicMuted &&
        CaptionDisplayState.HasVisibleText;

    public string StageCaptionsLine1 => CaptionDisplayState.Line1;
    public string StageCaptionsLine2 => CaptionDisplayState.Line2;
    public string StageCaptionsLine3 => CaptionDisplayState.Line3;
    public bool StageCaptionsHasLine2 => !string.IsNullOrWhiteSpace(CaptionDisplayState.Line2);
    public bool StageCaptionsHasLine3 => !string.IsNullOrWhiteSpace(CaptionDisplayState.Line3);

    // Stato & Label Picture-in-Picture (PiP / LIS)
    public string PipOnAirButtonLabel => IsPipOnAir ? "PiP ON AIR" : "PiP OFF";
    public string PipStatusBadge => IsPipTransitioning ? "FADING" : (IsPipOnAir ? "ON AIR" : "OFF");
    public bool IsPipCornerTopLeftSelected => PipCornerPreset == PipCornerPreset.TopLeft;
    public bool IsPipCornerTopRightSelected => PipCornerPreset == PipCornerPreset.TopRight;
    public bool IsPipCornerBottomLeftSelected => PipCornerPreset == PipCornerPreset.BottomLeft;
    public bool IsPipCornerBottomRightSelected => PipCornerPreset == PipCornerPreset.BottomRight;
    public bool IsPipBorder0Selected => PipBorderThicknessPx == 0;
    public bool IsPipBorder2Selected => PipBorderThicknessPx > 0;
    public bool IsPipFade200Selected => PipFadeDurationMs == 200;
    public bool IsPipFade300Selected => PipFadeDurationMs == 300;
    public bool IsPipFade500Selected => PipFadeDurationMs == 500;
    public string PipScaleLabel => $"{Math.Round(PipScalePercent):0}%";
    public string PipCropLeftLabel => $"{Math.Round(PipCropLeftPercent):0}%";
    public string PipCropRightLabel => $"{Math.Round(PipCropRightPercent):0}%";
    public string PipCropTopLabel => $"{Math.Round(PipCropTopPercent):0}%";
    public string PipCropBottomLabel => $"{Math.Round(PipCropBottomPercent):0}%";
    public bool IsPipCrop16x9Selected =>
        Math.Abs(PipCropLeftPercent) < 0.5 &&
        Math.Abs(PipCropRightPercent) < 0.5 &&
        Math.Abs(PipCropTopPercent) < 0.5 &&
        Math.Abs(PipCropBottomPercent) < 0.5;
    public bool IsPipCropLisSelected =>
        Math.Abs(PipCropLeftPercent - 25.0) < 0.5 &&
        Math.Abs(PipCropRightPercent - 25.0) < 0.5 &&
        Math.Abs(PipCropTopPercent) < 0.5 &&
        Math.Abs(PipCropBottomPercent) < 0.5;
    public bool IsPipCrop1x1Selected =>
        Math.Abs(PipCropLeftPercent - 22.0) < 0.5 &&
        Math.Abs(PipCropRightPercent - 22.0) < 0.5 &&
        Math.Abs(PipCropTopPercent) < 0.5 &&
        Math.Abs(PipCropBottomPercent) < 0.5;
    public string PipCornerDisplayLabel => PipCornerPreset switch
    {
        PipCornerPreset.TopLeft => LocalizationService.Instance.Get("Main_Pip_CornerTopLeft"),
        PipCornerPreset.TopRight => LocalizationService.Instance.Get("Main_Pip_CornerTopRight"),
        PipCornerPreset.BottomLeft => LocalizationService.Instance.Get("Main_Pip_CornerBottomLeft"),
        _ => LocalizationService.Instance.Get("Main_Pip_CornerBottomRight")
    };
    public string PipBorderDisplayLabel => PipBorderThicknessPx > 0
        ? $"{PipBorderThicknessPx} px"
        : LocalizationService.Instance.Get("Common_None");
    public string PipFadeDisplayLabel => $"{PipFadeDurationMs} ms";

    // Stato & Layout Monitor di Palco (Confidence Monitor)
    public string StageMonitorButtonLabel => IsStageMonitorWaitingReconnect
        ? LocalizationService.Instance.Get("Main_StageButton_Wait")
        : (IsStageMonitorLive
            ? LocalizationService.Instance.Get("Main_StageButton_On")
            : LocalizationService.Instance.Get("Main_StageButton_Off"));

    public string StageMonitorTooltipText
    {
        get
        {
            string target = string.IsNullOrWhiteSpace(_appSettings.StageMonitor.PreferredMonitorName)
                ? LocalizationService.Instance.Get("Settings_Option_AutoFreeMonitor")
                : _appSettings.StageMonitor.PreferredMonitorName;
            return LocalizationService.Instance.Format("Main_StageMonitor_Tooltip", target);
        }
    }

    public bool StageMonitorShowClock => _appSettings.StageMonitor.ShowClock;
    public bool StageMonitorShowKhTimer => _appSettings.StageMonitor.ShowKhTimer;
    public bool StageMonitorShowProgramPreview => _appSettings.StageMonitor.ShowProgramPreview;
    public bool StageMonitorShowPartTitle => _appSettings.StageMonitor.ShowPartTitle;
    public bool StageShowTimerHero => StageMonitorShowKhTimer && IsKhTimerConnected;
    public bool StageShowTopClock => StageMonitorShowClock && StageShowTimerHero;
    public bool StageShowHeroClock => StageMonitorShowClock && !StageShowTimerHero;
    public bool StageShowLeftColumn => StageShowTimerHero || StageShowHeroClock;
    public bool StageShowProgramPreview => StageMonitorShowProgramPreview;
    public bool StageShowPartTitle => StageShowTimerHero && StageMonitorShowPartTitle && !string.IsNullOrWhiteSpace(KhTimerPartTitle);
    public bool StageHasScheduleBadge => StageShowTimerHero && !string.IsNullOrWhiteSpace(KhTimerScheduleSummary);
    public bool StageShowTopStrip => StageShowTopClock || StageHasScheduleBadge;
    public string StageProgramBadgeText => IsFadeToBlack
        ? LocalizationService.Instance.Get("Stage_OnAirFtb")
        : LocalizationService.Instance.Get("Stage_OnAir");

    public bool HasBgmTracks => BgmTracks.Count > 0;
    public bool HasNoBgmTracks => BgmTracks.Count == 0;
    public string BgmTabLabel => BgmTracks.Count > 0 ? $"AUDIO / BGM ({BgmTracks.Count})" : "AUDIO / BGM";

    public bool HasNoDskPresets => DskPresets.Count == 0;
    public bool CanModifyDskPresets => IsNotSafeLocked;
    public bool CanUpdateOrDeleteDskPreset => IsNotSafeLocked && SelectedDskPreset is not null;
    public bool CanImportKhTimerPresets => IsNotSafeLocked && _khTimerConnector.CurrentProgram.Parts.Count > 0;

    public string ContextualSourceGainText =>
        string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} dB", Math.Round(ContextualSourceGainDb, 1));
    public bool IsContextualGainNonZero => Math.Abs(ContextualSourceGainDb) >= 0.05;

    public bool CanRenamePreviewSource => IsNotSafeLocked && PreviewSource is not null && !PreviewSource.IsSystemSource;
    public bool CanMovePreviewSourceLeft => IsNotSafeLocked && GetPreviewSourceIndex() > 2;
    public bool CanMovePreviewSourceRight
    {
        get
        {
            if (IsSafeLocked)
            {
                return false;
            }

            int idx = GetPreviewSourceIndex();
            return idx >= 2 && idx < Sources.Count - 1;
        }
    }
    public bool CanRenameActiveContextualSource =>
        IsNotSafeLocked && !string.IsNullOrEmpty(_activeContextualSourceId);
    public string DskOnAirButtonLabel => IsDskOnAir ? "DSK ON AIR" : "DSK OFF";
    public string DskStatusBadge => IsDskTransitioning ? "FADING" : (IsDskOnAir ? "ON AIR" : "OFF");
    public bool IsDskLowerThirdSelected => DskActiveKind == DskOverlayKind.LowerThird;
    public bool IsDskNoticeBannerSelected => DskActiveKind == DskOverlayKind.NoticeBanner;
    public bool IsDskEventLogoSelected => DskActiveKind == DskOverlayKind.EventLogo;
    public bool IsDskTextModeSelected => DskActiveKind is DskOverlayKind.LowerThird or DskOverlayKind.NoticeBanner;
    public bool IsDskFade200Selected => DskFadeDurationMs == 200;
    public bool IsDskFade350Selected => DskFadeDurationMs == 350;
    public bool IsDskFade600Selected => DskFadeDurationMs == 600;
    public bool IsDskPosLeftSelected => DskPosition == DskLowerThirdPosition.BottomLeft;
    public bool IsDskPosCenterSelected => DskPosition == DskLowerThirdPosition.BottomCenter;
    public bool IsDskPosRightSelected => DskPosition == DskLowerThirdPosition.BottomRight;
    public string DskTitleFieldLabel => DskActiveKind == DskOverlayKind.NoticeBanner
        ? LocalizationService.Instance.Get("Main_Dsk_TitleLabel_Notice")
        : LocalizationService.Instance.Get("Main_Dsk_TitleLabel_LowerThird");
    public string DskSubtitleFieldLabel => DskActiveKind == DskOverlayKind.NoticeBanner
        ? LocalizationService.Instance.Get("Main_Dsk_SubtitleLabel_Notice")
        : LocalizationService.Instance.Get("Main_Dsk_SubtitleLabel_LowerThird");
    public string DskTitleWatermark => DskActiveKind == DskOverlayKind.NoticeBanner
        ? LocalizationService.Instance.Get("Main_Dsk_TitleWatermark_Notice")
        : LocalizationService.Instance.Get("Main_Dsk_TitleWatermark_LowerThird");
    public string DskSubtitleWatermark => DskActiveKind == DskOverlayKind.NoticeBanner
        ? LocalizationService.Instance.Get("Main_Dsk_SubtitleWatermark_Notice")
        : LocalizationService.Instance.Get("Main_Dsk_SubtitleWatermark_LowerThird");
    public bool HasDskLogoPreview => DskLogoPreviewBitmap is not null;
    public string DskPosLeftLabel => LocalizationService.Instance.Get("Common_Pos_BottomLeftShort");
    public string DskPosCenterLabel => LocalizationService.Instance.Get("Common_Pos_BottomCenterShort");
    public string DskPosRightLabel => DskActiveKind == DskOverlayKind.NoticeBanner
        ? LocalizationService.Instance.Get("Common_Pos_TopShort")
        : LocalizationService.Instance.Get("Common_Pos_BottomRightShort");
    public bool IsDskAccentWhiteSelected => string.Equals(DskAccentColorHex, "#E6E8EC", StringComparison.OrdinalIgnoreCase);
    public bool IsDskAccentBlueSelected => string.Equals(DskAccentColorHex, "#3B82F6", StringComparison.OrdinalIgnoreCase);
    public bool IsDskAccentGreenSelected => string.Equals(DskAccentColorHex, "#22C55E", StringComparison.OrdinalIgnoreCase);
    public bool IsDskAccentAmberSelected => string.Equals(DskAccentColorHex, "#F59E0B", StringComparison.OrdinalIgnoreCase);
    public bool IsDskCornerTopRightSelected => DskLogoCorner == DskLogoCorner.TopRight;
    public bool IsDskCornerTopLeftSelected => DskLogoCorner == DskLogoCorner.TopLeft;
    public bool IsDskCornerBottomRightSelected => DskLogoCorner == DskLogoCorner.BottomRight;
    public bool IsDskCornerBottomLeftSelected => DskLogoCorner == DskLogoCorner.BottomLeft;
    public string DskLogoDisplayName => DskLogoUseOfficialBrand
        ? LocalizationService.Instance.Get("Main_Dsk_OfficialLogoName")
        : (!string.IsNullOrWhiteSpace(DskLogoImagePath)
            ? Path.GetFileName(DskLogoImagePath)
            : LocalizationService.Instance.Get("Main_Dsk_NoLogoSelected"));
    public string DskLogoScaleLabel => $"{Math.Round(DskLogoScalePercent):0}%";
    public string DskLogoOpacityLabel => $"{Math.Round(DskLogoOpacityPercent):0}%";

    public string AppVersionBadge { get; }
    public string LogDirectoryPath => _logger.LogDirectoryPath;
    public string SettingsDirectoryPath => _settingsService.SettingsDirectoryPath;
    public string StartupCanvasPreset => _startupCanvasPreset;
    public bool EscClosesOutput => _appSettings.Video.EscClosesOutput;
    public bool ConfirmOnCloseIfDirty => _appSettings.General.ConfirmOnCloseIfDirty;
    public string? DefaultProjectsFolder => _appSettings.General.DefaultProjectsFolder;
    public string LimiterTooltipText => $"Master Safety Limiter ({_audioEngine.LimiterCeilingDb.ToString("0.0", CultureInfo.InvariantCulture)} dBFS)";
    public bool CanConnectKhTimer => IsNotSafeLocked && !IsKhTimerConnecting;
    public bool CanDisconnectKhTimer => IsNotSafeLocked && (IsKhTimerConnected || IsKhTimerConnecting);
    public bool IsKhTimerBadgeWarning => KhTimerConnectionStatus is KhTimerConnectionStatus.AuthExpired or KhTimerConnectionStatus.RateLimited or KhTimerConnectionStatus.Connecting || IsKhTimerWarning;
    public bool IsKhTimerBadgeError => KhTimerConnectionStatus == KhTimerConnectionStatus.Error || IsKhTimerOvertime;

    // Stato & Label Web-Remote & Tally Light
    public string WebRemoteTopBarLabel => IsWebRemoteRunning
        ? (WebRemoteActiveClientsCount > 0 ? $"REMOTE · ON ({WebRemoteActiveClientsCount})" : "REMOTE · ON")
        : "REMOTE · OFF";

    public string WebRemoteStatusBadgeLabel => IsWebRemoteRunning
        ? LocalizationService.Instance.Get("Main_WebRemote_StatusRunning")
        : LocalizationService.Instance.Get("Main_WebRemote_StatusStopped");
    public string WebRemoteModeLabel => WebRemoteAllowCommands
        ? LocalizationService.Instance.Get("Main_WebRemote_ModeControl")
        : LocalizationService.Instance.Get("Main_WebRemote_ModeReadOnly");
    public string WebRemoteClientsLabel => WebRemoteActiveClientsCount == 1
        ? LocalizationService.Instance.Get("Main_WebRemote_ClientsSingle")
        : LocalizationService.Instance.Format("Main_WebRemote_ClientsMultiple", WebRemoteActiveClientsCount);
    public string WebRemoteTooltipText => IsWebRemoteRunning
        ? LocalizationService.Instance.Format("Main_WebRemote_TooltipOn", WebRemoteListenUrl, WebRemoteModeLabel, WebRemoteClientsLabel)
        : LocalizationService.Instance.Get("Main_WebRemote_TooltipOff");
    public bool CanEditWebRemotePort => IsNotSafeLocked && !IsWebRemoteRunning && !IsWebRemoteBusy;
    public bool CanControlWebRemote => IsNotSafeLocked && !IsWebRemoteBusy;
    public bool CanRegenerateWebRemotePin => IsNotSafeLocked && IsWebRemoteRunning && !IsWebRemoteBusy;
    public bool HasWebRemoteError => !string.IsNullOrWhiteSpace(WebRemoteErrorMessage);

    public bool ShowKhTimerStatusDetail =>
        !string.IsNullOrWhiteSpace(KhTimerStatusDetail) &&
        !string.Equals(KhTimerStatusDetail.Trim(), KhTimerStatusLabel.Trim(), StringComparison.OrdinalIgnoreCase);

    public string ProjectDisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(CustomProjectName))
            {
                return CustomProjectName;
            }

            return string.IsNullOrWhiteSpace(CurrentProjectPath)
                ? LocalizationService.Instance.Get("Common_Untitled")
                : Path.GetFileName(CurrentProjectPath);
        }
    }

    public string ProjectTitleBadge => IsDirty ? $"{ProjectDisplayName}*" : ProjectDisplayName;
    public string WindowTitle => $"KHvision — {ProjectTitleBadge}";

    public ObservableCollection<MonitorInfo> AvailableMonitors { get; } = [];
    public ObservableCollection<SourceTileViewModel> Sources { get; } = [];
    public ObservableCollection<PipSourceOption> PipSourceOptions { get; } = [];
    public ObservableCollection<BgmTrackViewModel> BgmTracks { get; } = [];
    public ObservableCollection<DskPresetViewModel> DskPresets { get; } = [];
    public ObservableCollection<AudioDeviceInfo> MasterAudioDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> CueAudioDevices { get; } = [];

    public WriteableBitmap PreviewFrameBitmap { get; }
    public WriteableBitmap ProgramFrameBitmap { get; }

    public AudioStripViewModel PreviewAudioStrip { get; }
    public AudioStripViewModel ProgramAudioStrip { get; }
    public CueDockViewModel CueDock { get; }

    public string OutputLiveLabel => IsOutputWaitingReconnect
        ? LocalizationService.Instance.Get("Main_OutputLive_Wait")
        : (IsOutputLive
            ? LocalizationService.Instance.Get("Main_OutputLive_On")
            : LocalizationService.Instance.Get("Main_OutputLive_Off"));

    public string OutputLiveTooltipText => SelectedMonitor is not null
        ? LocalizationService.Instance.Format("Main_OutputLive_Tooltip", SelectedMonitor.Index, SelectedMonitor.ResolutionText, SelectedMonitor.DeviceName)
        : LocalizationService.Instance.Get("Main_OutputLive_TooltipNone");

    public string TargetOutputResolution => SelectedMonitor is not null
        ? LocalizationService.Instance.Format("Monitor_TargetOutput", SelectedMonitor.ResolutionText, SelectedMonitor.Index)
        : LocalizationService.Instance.Get("Monitor_TargetOutputNone");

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

    public bool ShowMediaTransportBar => HasActiveMediaTransport;
    public bool HasAnyContextualBar =>
        HasActiveMediaTransport || HasActiveWindowCaptureBar || HasActiveCameraBar || HasActiveImageBar;
    public string WindowCaptureStatusText => IsWindowCaptureSignalLost
        ? LocalizationService.Instance.Get("Main_Wgc_StatusOffline")
        : "LIVE · WGC 60FPS";
    public string WindowCaptureCursorLabel => WindowCaptureCursorEnabled
        ? LocalizationService.Instance.Get("Main_Wgc_CursorOn")
        : LocalizationService.Instance.Get("Main_Wgc_CursorOff");
    public bool CanToggleWindowCaptureCursor => !IsWindowCaptureSignalLost;
    public string WindowCaptureReconnectLabel => IsWindowCaptureReconnecting
        ? "CONN..."
        : LocalizationService.Instance.Get("Main_Reconnect");
    public bool CanReconnectWindowCapture => !IsWindowCaptureReconnecting;

    public string CameraBarStatusText => IsCameraBarSignalLost
        ? LocalizationService.Instance.Get("Main_Camera_SignalLost")
        : "LIVE";
    public string CameraReconnectLabel => IsCameraReconnecting
        ? "CONN..."
        : LocalizationService.Instance.Get("Main_Reconnect");
    public bool CanReconnectCamera => !IsCameraReconnecting;

    public DiagnosticsSnapshot GetDiagnosticsSnapshot() => _switcherEngine.GetDiagnosticsSnapshot();

    public string GetExtendedDiagnosticsSummary() => TelemetryStatusText;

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
            StatusMessage = result.ErrorMessage ?? LocalizationService.Instance.Get("Main_Status_ImageLoadError");
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_ImageAdded", result.Source.Name, result.Source.SourceWidth, result.Source.SourceHeight));
    }

    public void ImportVideoFromFile(string filePath)
    {
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = _switcherEngine.AddVideoSource(filePath, nextSlot);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? LocalizationService.Instance.Get("Main_Status_VideoLoadError"), isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_VideoAdded", result.Source.Name, result.Source.TechnicalSpec));
    }

    public IReadOnlyList<WindowCaptureTarget> GetCapturableWindows() =>
        _switcherEngine.GetCapturableWindows();

    public void ImportWindowCapture(WindowCaptureTarget target, bool captureCursor)
    {
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = _switcherEngine.AddWindowCaptureSource(target, nextSlot, captureCursor);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? LocalizationService.Instance.Get("Main_Status_WgcStartError"), isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        long thumbVer = _switcherEngine.GetSourceThumbnailVersion(result.Source.Id);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_WgcAdded", target.ProcessName, target.Title));
    }

    public Task<IReadOnlyList<CameraDeviceInfo>> GetCameraDevicesAsync(CancellationToken ct = default) =>
        _switcherEngine.GetCameraDevicesAsync(ct);

    public IReadOnlyList<AudioCaptureDeviceInfo> GetAudioCaptureDevices() =>
        _audioEngine.GetCachedCaptureDevices();

    public Task<IReadOnlyList<AudioCaptureDeviceInfo>> GetAudioCaptureDevicesAsync(CancellationToken ct = default) =>
        _audioEngine.GetCaptureDevicesAsync(ct);

    public async Task ImportCameraAsync(
        CameraDeviceInfo device,
        CameraFormatOption? format,
        string? audioCaptureDeviceId,
        bool flipHorizontal)
    {
        SetStatus(LocalizationService.Instance.Format("Main_Status_CameraStarting", device.DisplayName));
        int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;
        var result = await _switcherEngine.AddCameraSourceAsync(
            device,
            nextSlot,
            format,
            audioCaptureDeviceId,
            flipHorizontal);

        if (!result.Success || result.Source is null)
        {
            SetStatus(result.ErrorMessage ?? LocalizationService.Instance.Get("Main_Status_CameraOpenError"), isWarning: true);
            return;
        }

        _switcherEngine.TryGetSourceThumbnail(result.Source.Id, out byte[] thumb, out int tw, out int th);
        long thumbVer = _switcherEngine.GetSourceThumbnailVersion(result.Source.Id);
        var tile = new SourceTileViewModel(result.Source, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer);
        Sources.Add(tile);

        _switcherEngine.SetPreview(result.Source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_CameraAdded", result.Source.Name, result.Source.TechnicalSpec));
    }

    public void ImportAudioFiles(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0)
        {
            return;
        }

        int added = 0;
        string? lastAddedName = null;
        string? lastError = null;

        foreach (string path in filePaths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (_audioEngine.AddBgmTrack(path, out BgmTrackInfo? info, out string? error) && info is not null)
            {
                AddBgmTrackViewModel(info);
                added++;
                lastAddedName = info.Name;
            }
            else
            {
                lastError = error ?? LocalizationService.Instance.Format("Main_Status_AudioLoadError", Path.GetFileName(path));
            }
        }

        if (added > 0)
        {
            ActiveDeckTabIndex = 1; // Mostra subito il tab AUDIO / BGM
            MarkDirty();
            NotifyBgmCollectionChanged();
            SetStatus(added == 1
                ? LocalizationService.Instance.Format("Main_Status_BgmAddedSingle", lastAddedName ?? string.Empty)
                : LocalizationService.Instance.Format("Main_Status_BgmAddedMultiple", added));
        }
        else if (!string.IsNullOrWhiteSpace(lastError))
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_BgmError", lastError), isWarning: true);
        }
    }

    private void AddBgmTrackViewModel(BgmTrackInfo info)
    {
        var vm = new BgmTrackViewModel(info, _audioEngine, RemoveBgmTrack, IsSafeLocked);
        vm.UserModified += MarkDirty;
        BgmTracks.Add(vm);
    }

    private void RemoveBgmTrack(BgmTrackViewModel trackVm)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_BgmRemove"), isWarning: true);
            return;
        }

        if (_audioEngine.RemoveBgmTrack(trackVm.TrackId))
        {
            trackVm.UserModified -= MarkDirty;
            BgmTracks.Remove(trackVm);
            trackVm.Dispose();
            NotifyBgmCollectionChanged();
            MarkDirty();
            SetStatus(LocalizationService.Instance.Format("Main_Status_BgmRemoved", trackVm.Name));
        }
    }

    private void ClearBgmTracksUi()
    {
        foreach (var vm in BgmTracks)
        {
            vm.UserModified -= MarkDirty;
            vm.Dispose();
        }

        BgmTracks.Clear();
        IsAnyBgmPlaying = false;
        NotifyBgmCollectionChanged();
    }

    private void ClearDskPresetsUi()
    {
        foreach (var preset in DskPresets)
        {
            preset.Dispose();
        }

        DskPresets.Clear();
        SelectedDskPreset = null;
        NotifyDskPresetsChanged();
    }

    private void NotifyBgmCollectionChanged()
    {
        OnPropertyChanged(nameof(HasBgmTracks));
        OnPropertyChanged(nameof(HasNoBgmTracks));
        OnPropertyChanged(nameof(BgmTabLabel));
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

            _audioEngine.ClearBgmTracks();
            ClearBgmTracksUi();
            _suppressBgmCallbacks = true;
            try
            {
                BgmFollowsFtb = true;
                _audioEngine.BgmFollowsFtb = true;
            }
            finally
            {
                _suppressBgmCallbacks = false;
            }

            ClearDskPresetsUi();

            var safeSlate = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.SafeSlate)?.Source;
            var testBars = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.TestBars)?.Source;
            if (safeSlate is not null && testBars is not null)
            {
                _switcherEngine.Initialize(testBars, safeSlate);
            }

            FadeDurationMs = 500;
            bool defaultAfv = _appSettings.Audio.DefaultAfvEnabled;
            PreviewAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: defaultAfv);
            ProgramAudioStrip.ApplyState(0.75, isMuted: false, audioFollowsVideo: defaultAfv);

            ResetDskToDefaults();
            ResetPipToDefaults();
            RebuildPipSourceOptions();

            _cueBridge.ResetBgmDuckState();
            CurrentCueStageMessage = string.Empty;
            CueDock.ResetToEmpty(closeDock: true);
            CueDock.SyncSourcesAndPresets(Sources, DskPresets);

            _projectCaptionsOverrides = null;
            SyncProjectCaptionsGlossaryTextFromOverrides();
            ApplyProjectCaptionsOverridesToPipeline(allowBackgroundRestart: true);

            CurrentProjectPath = null;
            CustomProjectName = null;
            IsDirty = false;
            SyncSwitcherState();
            UpdateMediaTransportState();
            NotifyDeckManagementStates();
            _logger.Info("Project", "Nuovo progetto pulito inizializzato");
            SetStatus(LocalizationService.Instance.Get("Main_Status_NewProjectReady"));
        }
        finally
        {
            _suppressDirtyTracking = false;
        }
    }

    public ProjectDocument BuildProjectDocument(string targetFilePath)
    {
        string projName = Path.GetFileName(targetFilePath);
        const string legacyExt = ".khv.json";
        const string primaryExt = ".khv";
        if (projName.EndsWith(legacyExt, StringComparison.OrdinalIgnoreCase))
        {
            projName = projName[..^legacyExt.Length];
        }
        else if (projName.EndsWith(primaryExt, StringComparison.OrdinalIgnoreCase))
        {
            projName = projName[..^primaryExt.Length];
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
            ProjectName = !string.IsNullOrWhiteSpace(CustomProjectName)
                ? CustomProjectName
                : (string.IsNullOrWhiteSpace(projName) ? LocalizationService.Instance.Get("Common_DefaultProjectName") : projName),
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
                PvwAfv = PreviewAudioStrip.AudioFollowsVideo,
                BgmFollowsFtb = BgmFollowsFtb
            },
            DskPreferences = new ProjectDskPreferences
            {
                ActiveKind = DskActiveKind,
                FadeDurationMs = DskFadeDurationMs,
                LowerThirdTitle = DskTitle,
                LowerThirdSubtitle = DskSubtitle,
                LowerThirdPosition = DskPosition,
                AccentColorHex = DskAccentColorHex,
                LogoImageAbsolutePath = DskLogoImagePath,
                LogoImageRelativePath = _projectService.ComputeRelativePath(targetFilePath, DskLogoImagePath),
                LogoUseOfficialBrand = DskLogoUseOfficialBrand,
                LogoCorner = DskLogoCorner,
                LogoScalePercent = DskLogoScalePercent,
                LogoOpacity = Math.Clamp(DskLogoOpacityPercent / 100.0, 0.1, 1.0),
                ShowKhTimerOnProgram = ShowKhTimerOnProgram
            },
            KhTimerPreferences = new ProjectKhTimerPreferences
            {
                ServerUrl = string.IsNullOrWhiteSpace(KhTimerServerUrl) ? null : KhTimerServerUrl,
                ShowOverlayOnProgram = ShowKhTimerOnProgram
            },
            PipConfig = BuildCurrentPipConfig(),
            ShowCueSheet = CueDock.ExportSheetForProject(),
            Captions = CloneProjectCaptionsOverrides(_projectCaptionsOverrides)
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
                        EndAction = transport?.EndAction ?? src.EndAction,
                        InputGainDb = Math.Round(_audioEngine.GetSourceInputGainDb(src.Id), 2)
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
                        FlipHorizontal = _switcherEngine.GetCameraFlipHorizontal(src.Id),
                        InputGainDb = Math.Round(_audioEngine.GetSourceInputGainDb(src.Id), 2)
                    });
                    break;
            }
        }

        // Salva tracce solo-audio (BGM / Cantici)
        foreach (var bgm in BgmTracks)
        {
            doc.BgmTracks.Add(new ProjectBgmTrackEntry
            {
                Id = bgm.TrackId,
                Name = bgm.Name,
                AbsolutePath = bgm.FilePath,
                RelativePath = _projectService.ComputeRelativePath(targetFilePath, bgm.FilePath),
                VolumeDb = Math.Round(bgm.VolumeDb, 2),
                Loop = bgm.Loop
            });
        }

        // Salva scaletta Preset DSK
        foreach (var presetVm in DskPresets)
        {
            var clone = presetVm.Item.Clone();
            clone.LogoRelativePath = _projectService.ComputeRelativePath(targetFilePath, clone.LogoPath);
            doc.DskPresets.Add(clone);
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
            SetStatus(LocalizationService.Instance.Format("Main_Status_ProjectSaved", ProjectDisplayName, doc.Sources.Count));
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error("Project", $"Salvataggio fallito su '{filePath}'", ex);
            SetStatus(LocalizationService.Instance.Format("Main_Status_ProjectSaveError", ex.Message), isWarning: true);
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

        // Verifica anche eventuali file solo-audio (BGM / Cantici) mancanti
        foreach (var bgm in doc.BgmTracks)
        {
            string? resolved = _projectService.ResolveMediaPath(filePath, bgm.RelativePath, bgm.AbsolutePath);
            if (resolved is null)
            {
                string original = !string.IsNullOrWhiteSpace(bgm.AbsolutePath)
                    ? bgm.AbsolutePath
                    : (bgm.RelativePath ?? bgm.Name);

                string bgmId = string.IsNullOrWhiteSpace(bgm.Id) ? Guid.NewGuid().ToString("N") : bgm.Id;
                bgm.Id = bgmId;

                missing.Add(new MissingMediaItem(
                    SourceId: bgmId,
                    SourceName: string.IsNullOrWhiteSpace(bgm.Name) ? Path.GetFileNameWithoutExtension(original) : bgm.Name,
                    Kind: ProjectSourceKind.Audio,
                    OriginalPath: original,
                    RelativePath: bgm.RelativePath));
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
            SetStatus(LocalizationService.Instance.Format("Main_Status_ProjectLoading", Path.GetFileName(filePath)));

            // 1. Pulizia deterministica di tutte le sorgenti utente esistenti (zero leak D3D11/FFmpeg/WGC/Camera/BGM)
            _switcherEngine.ClearUserSources();
            RemoveAllUserTiles();
            _audioEngine.ClearBgmTracks();
            ClearBgmTracksUi();
            ClearDskPresetsUi();

            // 2. Preferenze Output (Fade duration + monitor preferito)
            int duration = doc.OutputPreferences.TransitionDurationMs;
            FadeDurationMs = duration is 300 or 500 or 1000 ? duration : 500;

            ApplyPreferredMonitorFromProject(doc.OutputPreferences, warnings);

            // 3. Preferenze Audio WASAPI (dispositivi + fader/mute/AFV) — fuori dal thread UI
            await ApplyAudioPreferencesFromProjectAsync(doc.AudioPreferences, warnings);

            // 3b. Preferenze opzionali DSK & KH Timer (piena retrocompatibilità con file .khv / .khv.json)
            ApplyDskAndKhTimerPreferencesFromProject(filePath, doc.DskPreferences, doc.KhTimerPreferences, warnings);

            // 4. Pre-enumerazione finestre e telecamere una sola volta per caricamento rapido
            IReadOnlyList<WindowCaptureTarget>? openWindows = doc.Sources.Any(s => s.Kind == ProjectSourceKind.WindowCapture)
                ? _switcherEngine.GetCapturableWindows()
                : null;

            IReadOnlyList<CameraDeviceInfo>? cameras = doc.Sources.Any(s => s.Kind == ProjectSourceKind.Camera)
                ? await _switcherEngine.GetCameraDevicesAsync()
                : null;

            IReadOnlyList<AudioCaptureDeviceInfo>? audioCaptures = doc.Sources.Any(s => s.Kind == ProjectSourceKind.Camera && !string.IsNullOrWhiteSpace(s.AudioCaptureDeviceId))
                ? await _audioEngine.GetCaptureDevicesAsync()
                : null;

            int nextSlot = Sources.Count > 0 ? Sources.Max(s => s.Source.SlotNumber) + 1 : 1;

            foreach (var entry in doc.Sources)
            {
                string entryId = string.IsNullOrWhiteSpace(entry.Id) ? Guid.NewGuid().ToString("N") : entry.Id;

                if (skippedSourceIds is not null && skippedSourceIds.Contains(entryId))
                {
                    warnings.Add(LocalizationService.Instance.Format("Main_Warn_MissingSkipped", entry.Name));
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
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_ImageNotFound", entry.Name));
                            continue;
                        }

                        var res = _switcherEngine.AddImageSource(resolvedPath, nextSlot, entry.Name, entryId);
                        if (res.Success && res.Source is not null)
                        {
                            double gainDb = Math.Clamp(entry.InputGainDb, -24.0, 12.0);
                            var loadedSource = res.Source;
                            if (Math.Abs(gainDb) >= 0.01)
                            {
                                _switcherEngine.SetSourceInputGainDb(loadedSource.Id, gainDb);
                                loadedSource = loadedSource with { InputGainDb = gainDb };
                            }

                            _switcherEngine.TryGetSourceThumbnail(loadedSource.Id, out byte[] thumb, out int tw, out int th);
                            Sources.Add(new SourceTileViewModel(loadedSource, SelectPreviewSource, RemoveUserSource, thumb, tw, th));
                            nextSlot++;
                        }
                        else
                        {
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_ImageError", entry.Name, res.ErrorMessage ?? string.Empty));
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
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_VideoNotFound", entry.Name));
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
                            double gainDb = Math.Clamp(entry.InputGainDb, -24.0, 12.0);
                            var loadedSource = res.Source;
                            if (Math.Abs(gainDb) >= 0.01)
                            {
                                _switcherEngine.SetSourceInputGainDb(loadedSource.Id, gainDb);
                                loadedSource = loadedSource with { InputGainDb = gainDb };
                            }

                            _switcherEngine.TryGetSourceThumbnail(loadedSource.Id, out byte[] thumb, out int tw, out int th);
                            Sources.Add(new SourceTileViewModel(loadedSource, SelectPreviewSource, RemoveUserSource, thumb, tw, th));
                            nextSlot++;
                        }
                        else
                        {
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_VideoError", entry.Name, res.ErrorMessage ?? string.Empty));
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
                                warnings.Add(LocalizationService.Instance.Format("Main_Warn_WindowUncapturable", entry.Name));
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
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_WindowNotOpen", entry.Name));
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
                            double gainDb = Math.Clamp(entry.InputGainDb, -24.0, 12.0);
                            var loadedSource = res.Source;
                            if (Math.Abs(gainDb) >= 0.01)
                            {
                                _switcherEngine.SetSourceInputGainDb(loadedSource.Id, gainDb);
                                loadedSource = loadedSource with { InputGainDb = gainDb };
                            }

                            _switcherEngine.TryGetSourceThumbnail(loadedSource.Id, out byte[] thumb, out int tw, out int th);
                            long thumbVer = _switcherEngine.GetSourceThumbnailVersion(loadedSource.Id);
                            Sources.Add(new SourceTileViewModel(loadedSource, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer));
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
                                warnings.Add(LocalizationService.Instance.Format("Main_Warn_CameraAudioNotFound", entry.Name));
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
                                warnings.Add(LocalizationService.Instance.Format("Main_Warn_CameraBusy", entry.Name));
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
                            warnings.Add(LocalizationService.Instance.Format("Main_Warn_CameraNotConnected", entry.CameraDisplayName ?? entry.Name));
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
                            double gainDb = Math.Clamp(entry.InputGainDb, -24.0, 12.0);
                            var loadedSource = res.Source;
                            if (Math.Abs(gainDb) >= 0.01)
                            {
                                _switcherEngine.SetSourceInputGainDb(loadedSource.Id, gainDb);
                                loadedSource = loadedSource with { InputGainDb = gainDb };
                            }

                            _switcherEngine.TryGetSourceThumbnail(loadedSource.Id, out byte[] thumb, out int tw, out int th);
                            long thumbVer = _switcherEngine.GetSourceThumbnailVersion(loadedSource.Id);
                            Sources.Add(new SourceTileViewModel(loadedSource, SelectPreviewSource, RemoveUserSource, thumb, tw, th, thumbVer));
                            nextSlot++;
                        }

                        break;
                    }
                }
            }

            // 4b. Caricamento tracce solo-audio (BGM / Cantici)
            foreach (var bgm in doc.BgmTracks)
            {
                string bgmId = string.IsNullOrWhiteSpace(bgm.Id) ? Guid.NewGuid().ToString("N") : bgm.Id;
                if (skippedSourceIds is not null && skippedSourceIds.Contains(bgmId))
                {
                    warnings.Add(LocalizationService.Instance.Format("Main_Warn_AudioSkipped", bgm.Name));
                    continue;
                }

                string? resolvedPath = relinkedPaths is not null && relinkedPaths.TryGetValue(bgmId, out string? relinked)
                    ? relinked
                    : _projectService.ResolveMediaPath(filePath, bgm.RelativePath, bgm.AbsolutePath);

                if (string.IsNullOrWhiteSpace(resolvedPath) || !File.Exists(resolvedPath))
                {
                    string orig = bgm.AbsolutePath ?? bgm.RelativePath ?? bgm.Name;
                    missingFinal.Add(new MissingMediaItem(bgmId, bgm.Name, ProjectSourceKind.Audio, orig, bgm.RelativePath));
                    warnings.Add(LocalizationService.Instance.Format("Main_Warn_AudioNotFound", bgm.Name));
                    continue;
                }

                if (_audioEngine.AddBgmTrack(
                        resolvedPath,
                        out BgmTrackInfo? info,
                        out string? bgmErr,
                        customName: bgm.Name,
                        preferredId: bgmId,
                        volumeDb: bgm.VolumeDb,
                        loop: bgm.Loop) && info is not null)
                {
                    AddBgmTrackViewModel(info);
                }
                else
                {
                    warnings.Add(LocalizationService.Instance.Format(
                        "Main_Warn_AudioOpenError",
                        bgm.Name,
                        bgmErr ?? LocalizationService.Instance.Get("Main_Warn_OpenErrorShort")));
                }
            }

            NotifyBgmCollectionChanged();

            // 4c. Caricamento scaletta Preset DSK salvati nel progetto
            foreach (var preset in doc.DskPresets)
            {
                var clone = preset.Clone();
                if (string.IsNullOrWhiteSpace(clone.Id))
                {
                    clone.Id = Guid.NewGuid().ToString("N");
                }

                if (!clone.LogoUseOfficialBrand &&
                    (!string.IsNullOrWhiteSpace(clone.LogoRelativePath) || !string.IsNullOrWhiteSpace(clone.LogoPath)))
                {
                    clone.LogoPath = _projectService.ResolveMediaPath(filePath, clone.LogoRelativePath, clone.LogoPath) ?? clone.LogoPath;
                }

                DskPresets.Add(new DskPresetViewModel(clone));
            }

            NotifyDskPresetsChanged();

            // 4d. Ripristino configurazione Picture-in-Picture (PiP / LIS) dal progetto (sempre OFF all'apertura per sicurezza)
            RebuildPipSourceOptions();
            ApplyPipConfigFromProject(doc.PipConfig);

            // 4e. Caricamento scaletta Cue (.khv / .khv.json — retrocompatibile con progetti v0.6 privi di ShowCueSheet)
            _cueBridge.ResetBgmDuckState();
            CurrentCueStageMessage = string.Empty;
            CueDock.SyncSourcesAndPresets(Sources, DskPresets);
            CueDock.LoadFromProject(doc.ShowCueSheet);

            // 4f. Caricamento override progetto Captions (.khv — retrocompatibile)
            _projectCaptionsOverrides = CloneProjectCaptionsOverrides(doc.Captions)?.Normalize();
            SyncProjectCaptionsGlossaryTextFromOverrides();
            ApplyProjectCaptionsOverridesToPipeline(allowBackgroundRestart: true);

            // 5. Stato iniziale sicuro: SAFE SLATE in Program, TEST BARS in Preview
            var safeSlate = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.SafeSlate)?.Source;
            var testBars = Sources.FirstOrDefault(s => s.Source.Kind == SourceKind.TestBars)?.Source;
            if (safeSlate is not null && testBars is not null)
            {
                _switcherEngine.Initialize(testBars, safeSlate);
            }

            CurrentProjectPath = Path.GetFullPath(filePath);
            string loadedStem = Path.GetFileName(filePath);
            if (loadedStem.EndsWith(".khv.json", StringComparison.OrdinalIgnoreCase))
            {
                loadedStem = loadedStem[..^".khv.json".Length];
            }
            else if (loadedStem.EndsWith(".khv", StringComparison.OrdinalIgnoreCase))
            {
                loadedStem = loadedStem[..^".khv".Length];
            }

            CustomProjectName = !string.IsNullOrWhiteSpace(doc.ProjectName) &&
                                !string.Equals(doc.ProjectName, "Nuovo Progetto", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(doc.ProjectName, "Progetto KHvision", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(doc.ProjectName, "Progetto KH-Vision", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(doc.ProjectName, "KH-Vision Project", StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(doc.ProjectName, loadedStem, StringComparison.OrdinalIgnoreCase)
                ? doc.ProjectName.Trim()
                : null;
            IsDirty = relinkedPaths is { Count: > 0 };
            SyncSwitcherState();
            PushActiveVideoCaptionTargets(force: true);
            UpdateMediaTransportState();
            NotifyDeckManagementStates();

            foreach (string w in warnings)
            {
                _logger.Warn("Project", w);
            }

            string loadedSummary = warnings.Count > 0
                ? LocalizationService.Instance.Format("Main_Status_ProjectLoadedWarnings", ProjectDisplayName, warnings.Count, warnings[0])
                : LocalizationService.Instance.Format("Main_Status_ProjectLoaded", ProjectDisplayName, doc.Sources.Count);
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
                    : FindPreferredMonitorFromSettings(AvailableMonitors);

                SelectedMonitor = preserved ?? AvailableMonitors[0];
            }
        }
        finally
        {
            _suppressOutputEvent = false;
            _suppressMonitorDirty = false;
        }

        OnPropertyChanged(nameof(TargetOutputResolution));
        OnPropertyChanged(nameof(OutputLiveTooltipText));

        // Watchdog HDMI/EDID:
        // 1. OUTPUT LIVE: se il monitor su cui stavamo trasmettendo è sparito -> parcheggia in sicurezza senza crash
        bool watchdogHandledStatus = false;
        if (IsOutputLive && _activeLiveMonitor is not null)
        {
            MonitorInfo? stillPresent = FindMatchingMonitor(AvailableMonitors, _activeLiveMonitor);
            if (stillPresent is null)
            {
                HandleLiveMonitorDisconnected(_activeLiveMonitor, LocalizationService.Instance.Get("Main_Status_HdmiDisconnected"));
                watchdogHandledStatus = true;
            }
            else
            {
                // Aggiorna riferimento (es. cambio risoluzione/posizione sullo stesso monitor)
                _activeLiveMonitor = stillPresent;
            }
        }

        // 2. OUTPUT LIVE: se eravamo in attesa di riconnessione HDMI e il monitor è riapparso -> riapri fullscreen!
        if (IsOutputWaitingReconnect && _disconnectedLiveMonitor is not null)
        {
            MonitorInfo? reconnected = FindMatchingMonitor(AvailableMonitors, _disconnectedLiveMonitor);
            if (reconnected is not null)
            {
                if (IsStageMonitorLive && _activeStageMonitor is not null && AreSamePhysicalMonitor(reconnected, _activeStageMonitor))
                {
                    _logger.Warn("Watchdog", $"Monitor HDMI riconnesso ({reconnected.DeviceName}) ma occupato da PALCO — ripristino manuale richiesto");
                    SetStatus(LocalizationService.Instance.Format("Main_Status_HdmiReconnectedConflict", reconnected.Index), isWarning: true);
                    watchdogHandledStatus = true;
                }
                else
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
                    SetStatus(LocalizationService.Instance.Format("Main_Status_HdmiReconnected", reconnected.Index, reconnected.ResolutionText));
                    watchdogHandledStatus = true;
                }
            }
        }

        // 3. MONITOR DI PALCO (StageMonitorWindow): watchdog scollegamento/riconnessione HDMI
        if (IsStageMonitorLive && _activeStageMonitor is not null)
        {
            MonitorInfo? stageStillPresent = FindMatchingMonitor(AvailableMonitors, _activeStageMonitor);
            if (stageStillPresent is null)
            {
                HandleStageMonitorDisconnected(_activeStageMonitor, LocalizationService.Instance.Get("Main_Status_StageDisconnected"));
                watchdogHandledStatus = true;
            }
            else
            {
                bool boundsChanged = stageStillPresent.X != _activeStageMonitor.X ||
                                     stageStillPresent.Y != _activeStageMonitor.Y ||
                                     stageStillPresent.Width != _activeStageMonitor.Width ||
                                     stageStillPresent.Height != _activeStageMonitor.Height ||
                                     Math.Abs(stageStillPresent.Scaling - _activeStageMonitor.Scaling) > 0.001;
                _activeStageMonitor = stageStillPresent;
                if (boundsChanged)
                {
                    StageMonitorLiveStateChanged?.Invoke(true, stageStillPresent);
                }
            }
        }

        if (IsStageMonitorWaitingReconnect && _disconnectedStageMonitor is not null)
        {
            MonitorInfo? stageReconnected = FindMatchingMonitor(AvailableMonitors, _disconnectedStageMonitor);
            if (stageReconnected is not null)
            {
                if (IsOutputLive && _activeLiveMonitor is not null && AreSamePhysicalMonitor(stageReconnected, _activeLiveMonitor))
                {
                    _logger.Warn("Watchdog", $"Monitor PALCO riconnesso ({stageReconnected.DeviceName}) ma occupato da OUTPUT LIVE");
                    SetStatus(LocalizationService.Instance.Format("Main_Status_StageReconnectedConflict", stageReconnected.Index), isWarning: true);
                    watchdogHandledStatus = true;
                }
                else
                {
                    _disconnectedStageMonitor = null;
                    IsStageMonitorWaitingReconnect = false;
                    _activeStageMonitor = stageReconnected;
                    SetStageMonitorLiveWithoutEvent(true);
                    StageMonitorLiveStateChanged?.Invoke(true, stageReconnected);
                    _logger.Info("Watchdog", $"Monitor PALCO riconnesso ({stageReconnected.DeviceName} {stageReconnected.ResolutionText}) — ripristinato automaticamente");
                    if (!watchdogHandledStatus)
                    {
                        SetStatus(LocalizationService.Instance.Format("Main_Status_StageReconnected", stageReconnected.Index, stageReconnected.ResolutionText));
                        watchdogHandledStatus = true;
                    }
                }
            }
        }

        if (watchdogHandledStatus)
        {
            return;
        }

        if (announceStatus)
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_MonitorsRefreshed", AvailableMonitors.Count));
        }
    }

    public void NotifyOutputClosedByEscape()
    {
        _activeLiveMonitor = null;
        _disconnectedLiveMonitor = null;
        IsOutputWaitingReconnect = false;
        SetOutputLiveWithoutEvent(false);
        _logger.Info("Output", "Output LIVE interrotto tramite Shift+ESC");
        SetStatus(LocalizationService.Instance.Get("Main_Status_OutputStoppedEsc"));
    }

    public void NotifyOutputClosedExternally()
    {
        if (IsOutputLive)
        {
            _activeLiveMonitor = null;
            SetOutputLiveWithoutEvent(false);
            if (!IsOutputWaitingReconnect)
            {
                SetStatus(LocalizationService.Instance.Get("Main_Status_OutputStopped"));
            }
        }
    }

    public void NotifyStageMonitorClosedByEscape()
    {
        _activeStageMonitor = null;
        _disconnectedStageMonitor = null;
        IsStageMonitorWaitingReconnect = false;
        SetStageMonitorLiveWithoutEvent(false);
        _logger.Info("StageMonitor", "Monitor di Palco chiuso tramite Shift+ESC");
        SetStatus(LocalizationService.Instance.Get("Main_Status_StageStoppedEsc"));
    }

    public void NotifyStageMonitorClosedExternally()
    {
        if (IsStageMonitorLive)
        {
            _activeStageMonitor = null;
            SetStageMonitorLiveWithoutEvent(false);
            if (!IsStageMonitorWaitingReconnect)
            {
                SetStatus(LocalizationService.Instance.Get("Main_Status_StageStopped"));
            }
        }
    }

    [RelayCommand]
    private void ToggleSafeLock()
    {
        IsSafeLocked = !IsSafeLocked;
    }

    [RelayCommand]
    private void SelectSourcesTab() => ActiveDeckTabIndex = 0;

    [RelayCommand]
    private void SelectBgmTab() => ActiveDeckTabIndex = 1;

    [RelayCommand]
    private void SelectDskTab() => ActiveDeckTabIndex = 2;

    [RelayCommand]
    private void SelectPipTab() => ActiveDeckTabIndex = 3;

    [RelayCommand]
    private void SelectCaptionsTab() => ActiveDeckTabIndex = 4;

    [RelayCommand]
    private async Task ToggleCaptionsEngineAsync()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_CaptionsEngine"), isWarning: true);
            return;
        }

        if (IsCaptionsBusy)
        {
            return;
        }

        IsCaptionsBusy = true;
        NotifyCaptionsComputedProperties();
        try
        {
            bool isVideosOnly = _appSettings.Captions.OperatingMode == CaptionOperatingMode.VideosOnly;
            if (IsCaptionsEngineActive)
            {
                await _captionPipeline.StopAsync();
                SetStatus(LocalizationService.Instance.Get(isVideosOnly
                    ? "Captions_StatusMsg_VideosOnlyStopped"
                    : "Captions_StatusMsg_Stopped"));
            }
            else
            {
                if (!isVideosOnly && !_captionModelManager.IsModelInstalled(_appSettings.Captions.SelectedModelId))
                {
                    await _captionPipeline.StartAsync(_appSettings.Captions, _projectCaptionsOverrides);
                    SetStatus(LocalizationService.Instance.Get("Captions_StatusMsg_ModelMissing"), isWarning: true);
                    return;
                }

                if (!isVideosOnly)
                {
                    SetStatus(LocalizationService.Instance.Get("Captions_StatusMsg_Starting"));
                }

                await _captionPipeline.StartAsync(_appSettings.Captions, _projectCaptionsOverrides);

                if (_captionPipeline.CurrentState.Status == CaptionPipelineStatus.Running)
                {
                    SetStatus(LocalizationService.Instance.Get(isVideosOnly
                        ? "Captions_StatusMsg_VideosOnlyArmed"
                        : "Captions_StatusMsg_Started"));
                }
                else if (!string.IsNullOrWhiteSpace(_captionPipeline.CurrentState.LastError))
                {
                    SetStatus(_captionPipeline.CurrentState.LastError!, isWarning: true);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Captions", "Errore avvio/arresto pipeline Captions", ex);
            SetStatus(LocalizationService.Instance.Format("Captions_StatusMsg_Error", ex.Message), isWarning: true);
        }
        finally
        {
            IsCaptionsBusy = false;
            PushActiveVideoCaptionTargets(force: true);
            NotifyCaptionsComputedProperties();
        }
    }

    /// <summary>
    /// Registra on-demand 10s di WAV diagnostico 16 kHz mono dello stream post-resampler/post-conditioner.
    /// Disabilitato se la pipeline non è Running o se SAFE LOCK è attivo.
    /// </summary>
    [RelayCommand]
    private async Task CaptureCaptionsDebugWavAsync()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_CaptionsDebugWav"), isWarning: true);
            return;
        }

        if (!CanCaptureCaptionsDebugWav)
        {
            return;
        }

        IsCaptionsDebugWavRecording = true;
        NotifyCaptionsComputedProperties();
        SetStatus(LocalizationService.Instance.Get("Captions_StatusMsg_DebugWavRecording"));

        try
        {
            string savedPath = await _captionPipeline.CaptureDebugAudioSampleAsync(TimeSpan.FromSeconds(10));
            SetStatus(LocalizationService.Instance.Format("Captions_StatusMsg_DebugWavSaved", savedPath));
        }
        catch (OperationCanceledException)
        {
            SetStatus(LocalizationService.Instance.Format("Captions_StatusMsg_DebugWavFailed", "canceled"), isWarning: true);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Registrazione WAV diagnostico fallita: {ex.Message}");
            SetStatus(LocalizationService.Instance.Format("Captions_StatusMsg_DebugWavFailed", ex.Message), isWarning: true);
        }
        finally
        {
            IsCaptionsDebugWavRecording = false;
            NotifyCaptionsComputedProperties();
        }
    }

    private void UpdateCaptionsTelemetryTick()
    {
        CaptionRuntimeTelemetry telemetry = _captionPipeline.CurrentTelemetry;
        VideoCaptionStatusSnapshot? activeJob = _captionPipeline.ActivePreRenderJob;
        bool isVideosOnly = telemetry.OperatingMode == CaptionOperatingMode.VideosOnly;
        string backendStr = string.IsNullOrWhiteSpace(telemetry.ActiveBackend)
            ? "CPU"
            : telemetry.ActiveBackend.Trim().ToUpperInvariant();

        string line;
        string tooltip;
        string modeChip;
        string inputChip = LocalizationService.Instance.Format("Captions_Telemetry_ChipInputFormat", "--");
        string vadChip = LocalizationService.Instance.Format(
            "Captions_Telemetry_ChipVadFormat",
            LocalizationService.Instance.Get("Captions_Telemetry_VadIdle"));
        string infChip = LocalizationService.Instance.Format("Captions_Telemetry_ChipInfFormat", "--");
        string syncSourceName = string.Empty;
        bool hasSyncSource = false;
        string workerChip = string.Empty;
        bool hasWorkerChip = false;
        bool workerChipActive = false;
        bool modeWarning = false;
        bool isLiveMode = !isVideosOnly;
        bool isEngineActive = false;
        bool inputWarning = false;
        bool vadSpeech = false;
        bool infWarning = false;
        bool warning = false;
        bool isSyncSrt = false;
        bool isSyncPre = false;

        if (telemetry.PlaybackMode == CaptionPlaybackMode.SyncSidecarSrt)
        {
            syncSourceName = string.IsNullOrWhiteSpace(telemetry.ActiveSyncSourceName)
                ? (ProgramSource?.Name ?? string.Empty)
                : telemetry.ActiveSyncSourceName;
            hasSyncSource = !string.IsNullOrWhiteSpace(syncSourceName);
            line = LocalizationService.Instance.Format("Captions_Telemetry_SyncSrtFormat", syncSourceName);
            tooltip = LocalizationService.Instance.Format("Captions_Telemetry_SyncSrtTooltip", syncSourceName);
            modeChip = LocalizationService.Instance.Get("Captions_Telemetry_ModeSyncSrt");
            isLiveMode = false;
            isSyncSrt = true;

            if (isVideosOnly)
            {
                hasWorkerChip = true;
                if (activeJob is { State: VideoCaptionPreRenderState.PreRendering } && telemetry.IsWorkerRunning)
                {
                    workerChip = LocalizationService.Instance.Format("Captions_Telemetry_WorkerPreRenderFormat", backendStr);
                    workerChipActive = true;
                }
                else if (telemetry.IsWorkerRunning)
                {
                    workerChip = backendStr;
                    workerChipActive = true;
                }
                else
                {
                    workerChip = LocalizationService.Instance.Get("Captions_Telemetry_WorkerOff");
                }
            }
        }
        else if (telemetry.PlaybackMode == CaptionPlaybackMode.SyncPreRendered)
        {
            syncSourceName = string.IsNullOrWhiteSpace(telemetry.ActiveSyncSourceName)
                ? (ProgramSource?.Name ?? string.Empty)
                : telemetry.ActiveSyncSourceName;
            hasSyncSource = !string.IsNullOrWhiteSpace(syncSourceName);
            line = LocalizationService.Instance.Format("Captions_Telemetry_SyncPreRenderedFormat", syncSourceName);
            tooltip = LocalizationService.Instance.Format("Captions_Telemetry_SyncPreRenderedTooltip", syncSourceName);
            modeChip = LocalizationService.Instance.Get("Captions_Telemetry_ModeSyncPreRendered");
            isLiveMode = false;
            isSyncPre = true;

            if (isVideosOnly)
            {
                hasWorkerChip = true;
                if (activeJob is { State: VideoCaptionPreRenderState.PreRendering } && telemetry.IsWorkerRunning)
                {
                    workerChip = LocalizationService.Instance.Format("Captions_Telemetry_WorkerPreRenderFormat", backendStr);
                    workerChipActive = true;
                }
                else if (telemetry.IsWorkerRunning)
                {
                    workerChip = backendStr;
                    workerChipActive = true;
                }
                else
                {
                    workerChip = LocalizationService.Instance.Get("Captions_Telemetry_WorkerOff");
                }
            }
        }
        else if (isVideosOnly)
        {
            isLiveMode = false;
            if (activeJob is { State: VideoCaptionPreRenderState.PreRendering })
            {
                modeChip = LocalizationService.Instance.Format("Captions_Telemetry_VideosOnlyPreRenderingFormat", backendStr);
                line = modeChip;
                tooltip = LocalizationService.Instance.Format("Captions_Telemetry_VideosOnlyPreRenderingTooltip", backendStr);
                modeWarning = true;
            }
            else if (telemetry.IsWorkerRunning)
            {
                modeChip = LocalizationService.Instance.Format("Captions_Telemetry_VideosOnlyStandbyFormat", backendStr);
                line = modeChip;
                tooltip = LocalizationService.Instance.Format("Captions_Telemetry_VideosOnlyPreRenderingTooltip", backendStr);
                isEngineActive = true;
            }
            else
            {
                modeChip = LocalizationService.Instance.Get("Captions_Telemetry_VideosOnlyEngineOff");
                line = modeChip;
                tooltip = LocalizationService.Instance.Get("Captions_Telemetry_VideosOnlyEngineOffTooltip");
            }
        }
        else if (!_captionPipeline.IsRunning || CaptionsStatus != CaptionPipelineStatus.Running)
        {
            line = LocalizationService.Instance.Get("Captions_Telemetry_Idle");
            tooltip = line;
            modeChip = LocalizationService.Instance.Get("Captions_Telemetry_ModeIdle");
        }
        else
        {
            string inputDbStr = Math.Round(telemetry.InputLevelDb).ToString("0", CultureInfo.InvariantCulture);
            string vadStr = telemetry.IsSpeechActive
                ? LocalizationService.Instance.Get("Captions_Telemetry_VadSpeech")
                : LocalizationService.Instance.Get("Captions_Telemetry_VadIdle");
            string infStr = telemetry.LastInferenceMs > 0
                ? telemetry.LastInferenceMs.ToString(CultureInfo.InvariantCulture)
                : "--";

            line = LocalizationService.Instance.Format(
                "Captions_Telemetry_LiveFormat",
                backendStr,
                inputDbStr,
                vadStr,
                infStr);
            tooltip = LocalizationService.Instance.Format(
                "Captions_Telemetry_TooltipFormat",
                backendStr,
                inputDbStr,
                vadStr,
                infStr,
                telemetry.DroppedAudioSamples,
                telemetry.DroppedWorkerChunks);

            modeChip = LocalizationService.Instance.Format("Captions_Telemetry_ModeLiveFormat", backendStr);
            inputChip = LocalizationService.Instance.Format("Captions_Telemetry_ChipInputFormat", inputDbStr);
            vadChip = LocalizationService.Instance.Format("Captions_Telemetry_ChipVadFormat", vadStr);
            infChip = LocalizationService.Instance.Format("Captions_Telemetry_ChipInfFormat", infStr);
            isEngineActive = true;
            inputWarning = telemetry.InputLevelDb < -38.0;
            vadSpeech = telemetry.IsSpeechActive;
            infWarning = telemetry.LastInferenceMs > 1200;
            warning = infWarning || inputWarning;
        }

        if (!string.Equals(CaptionsTelemetryLine, line, StringComparison.Ordinal)) CaptionsTelemetryLine = line;
        if (!string.Equals(CaptionsTelemetryTooltip, tooltip, StringComparison.Ordinal)) CaptionsTelemetryTooltip = tooltip;
        if (!string.Equals(CaptionsTelemetryModeChip, modeChip, StringComparison.Ordinal)) CaptionsTelemetryModeChip = modeChip;
        if (!string.Equals(CaptionsTelemetryInputChip, inputChip, StringComparison.Ordinal)) CaptionsTelemetryInputChip = inputChip;
        if (!string.Equals(CaptionsTelemetryVadChip, vadChip, StringComparison.Ordinal)) CaptionsTelemetryVadChip = vadChip;
        if (!string.Equals(CaptionsTelemetryInfChip, infChip, StringComparison.Ordinal)) CaptionsTelemetryInfChip = infChip;
        if (!string.Equals(CaptionsTelemetrySyncSourceName, syncSourceName, StringComparison.Ordinal)) CaptionsTelemetrySyncSourceName = syncSourceName;
        if (HasCaptionsTelemetrySyncSource != hasSyncSource) HasCaptionsTelemetrySyncSource = hasSyncSource;
        if (!string.Equals(CaptionsTelemetryWorkerChip, workerChip, StringComparison.Ordinal)) CaptionsTelemetryWorkerChip = workerChip;
        if (HasCaptionsTelemetryWorkerChip != hasWorkerChip) HasCaptionsTelemetryWorkerChip = hasWorkerChip;
        if (IsCaptionsTelemetryWorkerChipActive != workerChipActive) IsCaptionsTelemetryWorkerChipActive = workerChipActive;
        if (IsCaptionsTelemetryModeWarning != modeWarning) IsCaptionsTelemetryModeWarning = modeWarning;
        if (IsCaptionsTelemetryLiveMode != isLiveMode) IsCaptionsTelemetryLiveMode = isLiveMode;
        if (IsCaptionsTelemetryEngineActive != isEngineActive) IsCaptionsTelemetryEngineActive = isEngineActive;
        if (IsCaptionsTelemetryInputWarning != inputWarning) IsCaptionsTelemetryInputWarning = inputWarning;
        if (IsCaptionsTelemetryVadSpeech != vadSpeech) IsCaptionsTelemetryVadSpeech = vadSpeech;
        if (IsCaptionsTelemetryInfWarning != infWarning) IsCaptionsTelemetryInfWarning = infWarning;
        if (IsCaptionsTelemetryWarning != warning) IsCaptionsTelemetryWarning = warning;
        if (IsCaptionsTelemetrySyncSrt != isSyncSrt) IsCaptionsTelemetrySyncSrt = isSyncSrt;
        if (IsCaptionsTelemetrySyncPreRendered != isSyncPre) IsCaptionsTelemetrySyncPreRendered = isSyncPre;

        UpdateCaptionsVideoStatusBar(activeJob);
    }

    private void UpdateCaptionsVideoStatusBar(VideoCaptionStatusSnapshot? activeJob)
    {
        // Priorità visualizzazione nel tab CAPTIONS:
        // 1) Job PRE-RENDER attivo (PGM / PVW / STANDBY)
        // 2) Stato video di PGM (Ready / SidecarSrt / Failed)
        // 3) Stato video di PVW (Ready / SidecarSrt / Failed)
        // 4) Stato video di STANDBY (Ready / SidecarSrt / Failed)
        VideoCaptionStatusSnapshot? chosen = null;
        VideoCaptionTargetRole chosenRole = VideoCaptionTargetRole.Pvw;
        string chosenFallbackName = string.Empty;

        if (activeJob is { State: VideoCaptionPreRenderState.PreRendering })
        {
            chosen = activeJob;
            chosenRole = activeJob.ActiveRole ?? VideoCaptionTargetRole.Pvw;
            chosenFallbackName = activeJob.DisplayName ?? activeJob.SourceId;
        }
        else
        {
            if (ProgramSource is { Kind: SourceKind.Media } pgmMedia)
            {
                VideoCaptionStatusSnapshot snap = _captionPipeline.GetVideoCaptionStatus(pgmMedia.Id);
                if (snap.State is VideoCaptionPreRenderState.Ready or VideoCaptionPreRenderState.SidecarSrt or VideoCaptionPreRenderState.Failed or VideoCaptionPreRenderState.PreRendering)
                {
                    chosen = snap;
                    chosenRole = VideoCaptionTargetRole.Pgm;
                    chosenFallbackName = pgmMedia.Name;
                }
            }

            if (chosen is null && PreviewSource is { Kind: SourceKind.Media } pvwMedia)
            {
                VideoCaptionStatusSnapshot snap = _captionPipeline.GetVideoCaptionStatus(pvwMedia.Id);
                if (snap.State is VideoCaptionPreRenderState.Ready or VideoCaptionPreRenderState.SidecarSrt or VideoCaptionPreRenderState.Failed or VideoCaptionPreRenderState.PreRendering)
                {
                    chosen = snap;
                    chosenRole = VideoCaptionTargetRole.Pvw;
                    chosenFallbackName = pvwMedia.Name;
                }
            }

            if (chosen is null)
            {
                VideoCaptionTarget? standbyTarget = ResolveStandbyCueVideoCaptionTarget();
                if (standbyTarget is not null)
                {
                    VideoCaptionStatusSnapshot snap = _captionPipeline.GetVideoCaptionStatus(standbyTarget.SourceId);
                    if (snap.State is VideoCaptionPreRenderState.Ready or VideoCaptionPreRenderState.SidecarSrt or VideoCaptionPreRenderState.Failed or VideoCaptionPreRenderState.PreRendering)
                    {
                        chosen = snap;
                        chosenRole = VideoCaptionTargetRole.Standby;
                        chosenFallbackName = standbyTarget.DisplayName;
                    }
                }
            }
        }

        if (chosen is null || chosen.State == VideoCaptionPreRenderState.None)
        {
            if (IsCaptionsPreRenderingActive) IsCaptionsPreRenderingActive = false;
            if (CaptionsPreRenderStatusLine.Length > 0) CaptionsPreRenderStatusLine = string.Empty;
            if (CaptionsPreRenderProgressPercent != 0.0) CaptionsPreRenderProgressPercent = 0.0;
            if (HasCaptionsVideoStatusBar) HasCaptionsVideoStatusBar = false;
            if (CaptionsVideoStatusTitle.Length > 0) CaptionsVideoStatusTitle = string.Empty;
            if (CaptionsVideoStatusMetric.Length > 0) CaptionsVideoStatusMetric = string.Empty;
            if (CaptionsVideoStatusDetail.Length > 0) CaptionsVideoStatusDetail = string.Empty;
            if (HasCaptionsVideoStatusDetail) HasCaptionsVideoStatusDetail = false;
            if (IsCaptionsVideoStatusPreRendering) IsCaptionsVideoStatusPreRendering = false;
            if (IsCaptionsVideoStatusReady) IsCaptionsVideoStatusReady = false;
            if (IsCaptionsVideoStatusSrt) IsCaptionsVideoStatusSrt = false;
            if (IsCaptionsVideoStatusError) IsCaptionsVideoStatusError = false;
            if (CaptionsVideoStatusTooltip.Length > 0) CaptionsVideoStatusTooltip = string.Empty;
            return;
        }

        string roleLabel = chosenRole switch
        {
            VideoCaptionTargetRole.Pgm => LocalizationService.Instance.Get("Captions_PreRender_RolePgm"),
            VideoCaptionTargetRole.Pvw => LocalizationService.Instance.Get("Captions_PreRender_RolePvw"),
            _ => LocalizationService.Instance.Get("Captions_PreRender_RoleStandby")
        };

        string displayName = !string.IsNullOrWhiteSpace(chosen.DisplayName)
            ? chosen.DisplayName
            : (!string.IsNullOrWhiteSpace(chosenFallbackName) ? chosenFallbackName : chosen.SourceId);

        string title;
        string metric;
        string detail = string.Empty;
        bool isPre = false;
        bool isReady = false;
        bool isSrt = false;
        bool isErr = false;
        double progressPct = 0.0;
        string legacyPreLine = string.Empty;

        switch (chosen.State)
        {
            case VideoCaptionPreRenderState.PreRendering:
            {
                isPre = true;
                int pct = Math.Clamp((int)Math.Round(chosen.Progress01 * 100.0), 0, 100);
                progressPct = Math.Clamp(chosen.Progress01 * 100.0, 0.0, 100.0);
                title = LocalizationService.Instance.Format("Captions_PreRender_TitleFormat", roleLabel, displayName);
                metric = chosen.TotalDuration > TimeSpan.Zero
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"{pct}% ({SourceTileViewModel.FormatDurationShort(chosen.CoveredDuration)} / {SourceTileViewModel.FormatDurationShort(chosen.TotalDuration)})")
                    : string.Create(CultureInfo.InvariantCulture, $"{pct}%");
                legacyPreLine = chosen.TotalDuration > TimeSpan.Zero
                    ? LocalizationService.Instance.Format(
                        "Captions_PreRender_ProgressFormat",
                        roleLabel,
                        displayName,
                        pct,
                        SourceTileViewModel.FormatDurationShort(chosen.CoveredDuration),
                        SourceTileViewModel.FormatDurationShort(chosen.TotalDuration))
                    : LocalizationService.Instance.Format(
                        "Captions_PreRender_ProgressNoDurFormat",
                        roleLabel,
                        displayName,
                        pct);
                break;
            }

            case VideoCaptionPreRenderState.Ready:
            {
                isReady = true;
                title = LocalizationService.Instance.Format("Captions_PreRender_ReadyTitleFormat", roleLabel, displayName);
                metric = LocalizationService.Instance.Format("Captions_PreRender_LinesCountFormat", chosen.EntryCount);
                break;
            }

            case VideoCaptionPreRenderState.SidecarSrt:
            {
                isSrt = true;
                title = LocalizationService.Instance.Format("Captions_PreRender_SrtTitleFormat", roleLabel, displayName);
                metric = chosen.EntryCount > 0
                    ? LocalizationService.Instance.Format("Captions_PreRender_LinesCountFormat", chosen.EntryCount)
                    : ".SRT";
                break;
            }

            case VideoCaptionPreRenderState.Failed:
            {
                isErr = true;
                title = LocalizationService.Instance.Format("Captions_PreRender_ErrorTitleFormat", roleLabel, displayName);
                metric = "ERR";
                detail = SourceTileViewModel.LocalizePreRenderError(chosen.ErrorMessage);
                break;
            }

            default:
                return;
        }

        string statusTooltip = SourceTileViewModel.FormatVideoCaptionTooltip(chosen);
        if (string.IsNullOrWhiteSpace(statusTooltip))
        {
            statusTooltip = string.IsNullOrWhiteSpace(detail) ? $"{title} · {metric}" : $"{title} — {detail}";
        }

        bool hasDetail = !string.IsNullOrWhiteSpace(detail);

        if (IsCaptionsPreRenderingActive != isPre) IsCaptionsPreRenderingActive = isPre;
        if (!string.Equals(CaptionsPreRenderStatusLine, legacyPreLine, StringComparison.Ordinal)) CaptionsPreRenderStatusLine = legacyPreLine;
        if (Math.Abs(CaptionsPreRenderProgressPercent - progressPct) >= 0.25 || (!isPre && CaptionsPreRenderProgressPercent != 0.0)) CaptionsPreRenderProgressPercent = progressPct;

        if (!HasCaptionsVideoStatusBar) HasCaptionsVideoStatusBar = true;
        if (!string.Equals(CaptionsVideoStatusTitle, title, StringComparison.Ordinal)) CaptionsVideoStatusTitle = title;
        if (!string.Equals(CaptionsVideoStatusMetric, metric, StringComparison.Ordinal)) CaptionsVideoStatusMetric = metric;
        if (!string.Equals(CaptionsVideoStatusDetail, detail, StringComparison.Ordinal)) CaptionsVideoStatusDetail = detail;
        if (HasCaptionsVideoStatusDetail != hasDetail) HasCaptionsVideoStatusDetail = hasDetail;
        if (IsCaptionsVideoStatusPreRendering != isPre) IsCaptionsVideoStatusPreRendering = isPre;
        if (IsCaptionsVideoStatusReady != isReady) IsCaptionsVideoStatusReady = isReady;
        if (IsCaptionsVideoStatusSrt != isSrt) IsCaptionsVideoStatusSrt = isSrt;
        if (IsCaptionsVideoStatusError != isErr) IsCaptionsVideoStatusError = isErr;
        if (!string.Equals(CaptionsVideoStatusTooltip, statusTooltip, StringComparison.Ordinal)) CaptionsVideoStatusTooltip = statusTooltip;
    }

    private void OnVideoCaptionStatusChanged(object? sender, VideoCaptionStatusSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            SourceTileViewModel? tile = Sources.FirstOrDefault(t =>
                string.Equals(t.Source.Id, snapshot.SourceId, StringComparison.Ordinal));
            tile?.UpdateCaptionStatus(snapshot);

            CueDock?.UpdateVideoCaptionStatusForSource(snapshot);
            UpdateCaptionsTelemetryTick();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Trigger rigoroso del pre-render video (Step 8C.4):
    /// invia al coordinatore ESCLUSIVAMENTE i 3 slot attivi (PGM &gt; PVW &gt; STANDBY).
    /// Eseguito su ThreadPool per garantire zero I/O filesystem sul thread UI.
    /// Pienamente operativo anche in SAFE LOCK.
    /// </summary>
    private void PushActiveVideoCaptionTargets(bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        VideoCaptionTarget? pgmTarget = TryCreateVideoCaptionTarget(ProgramSource, VideoCaptionTargetRole.Pgm);
        VideoCaptionTarget? pvwTarget = TryCreateVideoCaptionTarget(PreviewSource, VideoCaptionTargetRole.Pvw);
        VideoCaptionTarget? standbyTarget = ResolveStandbyCueVideoCaptionTarget();

        string key = string.Join('|',
            pgmTarget?.SourceId ?? string.Empty,
            pgmTarget?.MediaFilePath ?? string.Empty,
            pvwTarget?.SourceId ?? string.Empty,
            pvwTarget?.MediaFilePath ?? string.Empty,
            standbyTarget?.SourceId ?? string.Empty,
            standbyTarget?.MediaFilePath ?? string.Empty);

        if (!force && string.Equals(key, _lastVideoCaptionTargetsKey, StringComparison.Ordinal))
        {
            return;
        }

        _lastVideoCaptionTargetsKey = key;
        int gen = Interlocked.Increment(ref _videoCaptionTargetsPushGen);

        _ = Task.Run(() =>
        {
            if (_disposed || gen != Volatile.Read(ref _videoCaptionTargetsPushGen))
            {
                return;
            }

            try
            {
                _captionPipeline.UpdateVideoCaptionTargets(pgmTarget, pvwTarget, standbyTarget);
            }
            catch (Exception ex)
            {
                _logger.Warn("Captions", $"Errore aggiornamento target video pre-render: {ex.Message}");
            }
        });
    }

    private VideoCaptionTarget? ResolveStandbyCueVideoCaptionTarget()
    {
        if (_cueEngine is null)
        {
            return null;
        }

        Guid? standbyCueId = _cueEngine.CurrentSnapshot.StandbyCueId;
        if (!standbyCueId.HasValue)
        {
            return null;
        }

        CueItem? standbyCue = FindActiveCueModel(standbyCueId);
        if (standbyCue is null ||
            standbyCue.Type != CueItemType.Standard ||
            string.IsNullOrWhiteSpace(standbyCue.Video?.TargetSourceId))
        {
            return null;
        }

        string targetId = standbyCue.Video.TargetSourceId.Trim();
        SourceTileViewModel? tile = Sources.FirstOrDefault(t =>
            string.Equals(t.Source.Id, targetId, StringComparison.Ordinal));
        return TryCreateVideoCaptionTarget(tile?.Source, VideoCaptionTargetRole.Standby);
    }

    private static VideoCaptionTarget? TryCreateVideoCaptionTarget(
        InputSource? source,
        VideoCaptionTargetRole role)
    {
        if (source is null ||
            source.Kind != SourceKind.Media ||
            string.IsNullOrWhiteSpace(source.FilePath))
        {
            return null;
        }

        return new VideoCaptionTarget(
            SourceId: source.Id,
            MediaFilePath: source.FilePath,
            DisplayName: source.Name,
            Role: role,
            HasAudio: source.HasAudio);
    }

    private void SyncProgramVideoCaptionsTick()
    {
        if (_disposed)
        {
            return;
        }

        if (ProgramSource is { Kind: SourceKind.Media } pgmVideo)
        {
            MediaTransportState? state = _switcherEngine.GetMediaTransportState(pgmVideo.Id);
            if (state.HasValue)
            {
                _captionPipeline.SyncProgramVideoPosition(pgmVideo.Id, state.Value.Position, state.Value.IsPlaying);
                return;
            }
        }

        _captionPipeline.SyncProgramVideoPosition(null, TimeSpan.Zero, isPlaying: false);
    }

    /// <summary>
    /// Toggle CAPTIONS ON AIR sul layer GPU — SEMPRE operativo anche in SAFE LOCK.
    /// </summary>
    [RelayCommand]
    private void ToggleCaptionsOnAir()
    {
        bool next = !IsCaptionsOnAir;
        _captionPipeline.SetOnAir(next);
        if (next && IsCaptionsVideosOnlyMode)
        {
            PushActiveVideoCaptionTargets(force: true);
        }

        NotifyCaptionsComputedProperties();
        SetStatus(next
            ? LocalizationService.Instance.Get("Captions_StatusMsg_OnAir")
            : LocalizationService.Instance.Get("Captions_StatusMsg_OffAir"));
    }

    /// <summary>
    /// PANIC CLEAR / RESUME — SEMPRE operativo anche in SAFE LOCK: pulisce lo schermo in 1 frame.
    /// </summary>
    [RelayCommand]
    private void ToggleCaptionsPanicClear()
    {
        if (IsCaptionsPanicMuted)
        {
            _captionPipeline.ResumeFromPanic();
            SetStatus(LocalizationService.Instance.Get("Captions_StatusMsg_Resumed"));
        }
        else
        {
            _captionPipeline.TriggerPanicClear();
            SetStatus(LocalizationService.Instance.Get("Captions_StatusMsg_PanicCleared"), isWarning: true);
        }
    }

    public void NotifyCaptionModelsChanged()
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyCaptionsComputedProperties();
        }
        else
        {
            Dispatcher.UIThread.Post(NotifyCaptionsComputedProperties, DispatcherPriority.Normal);
        }
    }

    private void OnCaptionDisplayStateChanged(object? sender, CaptionDisplayState state)
    {
        if (_disposed)
        {
            return;
        }

        // Aggiorna immediatamente il layer GPU (lock-free, 1 frame latency per PANIC CLEAR / ON AIR)
        Volatile.Write(ref _latestCaptionDisplayState, state);
        _switcherEngine.SetCaptionOverlay(state, _captionPipeline.EffectiveSettings);

        if (Interlocked.CompareExchange(ref _captionUiDispatchPending, 1, 0) == 0)
        {
            Dispatcher.UIThread.Post(ApplyLatestCaptionStateOnUiThread, DispatcherPriority.Normal);
        }
    }

    private void ApplyLatestCaptionStateOnUiThread()
    {
        Volatile.Write(ref _captionUiDispatchPending, 0);
        if (_disposed)
        {
            return;
        }

        CaptionDisplayState latest = Volatile.Read(ref _latestCaptionDisplayState);
        CaptionDisplayState = latest;
        NotifyCaptionsComputedProperties();
    }

    private void NotifyCaptionsComputedProperties()
    {
        OnPropertyChanged(nameof(IsCaptionPipelineRunning));
        OnPropertyChanged(nameof(IsCaptionsVideosOnlyMode));
        OnPropertyChanged(nameof(CaptionActiveRunningModelId));
        OnPropertyChanged(nameof(CaptionsStatus));
        OnPropertyChanged(nameof(IsCaptionsOnAir));
        OnPropertyChanged(nameof(IsCaptionsPanicMuted));
        OnPropertyChanged(nameof(IsCaptionsEngineActive));
        OnPropertyChanged(nameof(IsCaptionsTabTallyOnAir));
        OnPropertyChanged(nameof(IsCaptionsTabTallyPanic));
        OnPropertyChanged(nameof(IsCaptionsTabTallyRunning));
        OnPropertyChanged(nameof(IsCaptionsStatusLive));
        OnPropertyChanged(nameof(IsCaptionsStatusWarning));
        OnPropertyChanged(nameof(IsCaptionsStatusError));
        OnPropertyChanged(nameof(CaptionsStatusBadgeText));
        OnPropertyChanged(nameof(CaptionsDetectedLanguageBadge));
        OnPropertyChanged(nameof(HasCaptionsDetectedLanguage));
        OnPropertyChanged(nameof(IsCaptionsModelMissing));
        OnPropertyChanged(nameof(CaptionsStartStopButtonLabel));
        OnPropertyChanged(nameof(CaptionsStartStopTooltip));
        OnPropertyChanged(nameof(CanToggleCaptionsEngine));
        OnPropertyChanged(nameof(CanCaptureCaptionsDebugWav));
        OnPropertyChanged(nameof(CaptionsDebugWavButtonLabel));
        OnPropertyChanged(nameof(CaptionsDebugWavTooltip));
        UpdateCaptionsTelemetryTick();
        OnPropertyChanged(nameof(CaptionsOnAirButtonLabel));
        OnPropertyChanged(nameof(CaptionsPanicButtonLabel));
        OnPropertyChanged(nameof(HasCaptionsPreviewText));
        OnPropertyChanged(nameof(CaptionsPreviewLine1));
        OnPropertyChanged(nameof(CaptionsPreviewLine2));
        OnPropertyChanged(nameof(CaptionsPreviewLine3));
        OnPropertyChanged(nameof(HasCaptionsPreviewLine2));
        OnPropertyChanged(nameof(HasCaptionsPreviewLine3));
        OnPropertyChanged(nameof(CaptionsPreviewPlaceholderText));
        OnPropertyChanged(nameof(HasCaptionsLastError));
        OnPropertyChanged(nameof(CaptionsLastErrorText));
        OnPropertyChanged(nameof(CaptionsActiveProfileSummary));
        OnPropertyChanged(nameof(StageShowCaptionsStrip));
        OnPropertyChanged(nameof(StageCaptionsLine1));
        OnPropertyChanged(nameof(StageCaptionsLine2));
        OnPropertyChanged(nameof(StageCaptionsLine3));
        OnPropertyChanged(nameof(StageCaptionsHasLine2));
        OnPropertyChanged(nameof(StageCaptionsHasLine3));
    }

    partial void OnProjectCaptionsGlossaryTextChanged(string value)
    {
        if (_suppressCaptionsGlossaryDirty || IsSafeLocked)
        {
            return;
        }

        List<string> terms = ParseGlossaryTerms(value);
        if (terms.Count == 0)
        {
            if (_projectCaptionsOverrides is not null)
            {
                _projectCaptionsOverrides.CustomGlossary = null;
                if (IsProjectCaptionsOverridesEmpty(_projectCaptionsOverrides))
                {
                    _projectCaptionsOverrides = null;
                }
            }
        }
        else
        {
            _projectCaptionsOverrides ??= new ProjectCaptionsOverrides();
            _projectCaptionsOverrides.CustomGlossary = terms;
            _projectCaptionsOverrides.Normalize();
        }

        MarkDirty();
        CaptionsSettings effective = _captionPipeline.UpdateLiveConfiguration(
            _appSettings.Captions,
            _projectCaptionsOverrides,
            out bool restartRequired);
        _switcherEngine.SetCaptionOverlay(_captionPipeline.CurrentState, effective);
        NotifyCaptionsComputedProperties();
        if (restartRequired)
        {
            _projectGlossaryRestartPending = true;
        }
    }

    public void CommitProjectCaptionsGlossaryChanges()
    {
        if (_disposed || IsSafeLocked || !_projectGlossaryRestartPending)
        {
            return;
        }

        _projectGlossaryRestartPending = false;
        if (_captionPipeline.IsRunning)
        {
            TriggerCaptionPipelineRestartInBackground();
        }
    }

    private void SyncProjectCaptionsGlossaryTextFromOverrides()
    {
        _suppressCaptionsGlossaryDirty = true;
        try
        {
            ProjectCaptionsGlossaryText = _projectCaptionsOverrides?.CustomGlossary is { Count: > 0 } list
                ? string.Join(", ", list)
                : string.Empty;
        }
        finally
        {
            _suppressCaptionsGlossaryDirty = false;
        }
    }

    private void ApplyProjectCaptionsOverridesToPipeline(bool allowBackgroundRestart)
    {
        CaptionsSettings effective = _captionPipeline.UpdateLiveConfiguration(
            _appSettings.Captions,
            _projectCaptionsOverrides,
            out bool restartRequired);

        _switcherEngine.SetCaptionOverlay(_captionPipeline.CurrentState, effective);
        PushActiveVideoCaptionTargets(force: true);
        NotifyCaptionsComputedProperties();

        if (allowBackgroundRestart && restartRequired)
        {
            TriggerCaptionPipelineRestartInBackground();
        }
    }

    private void TriggerCaptionPipelineRestartInBackground()
    {
        if (_disposed)
        {
            return;
        }

        int generation = Interlocked.Increment(ref _captionRestartGeneration);
        CaptionsSettings settingsSnapshot = _appSettings.Captions.Clone().Normalize();
        ProjectCaptionsOverrides? overridesSnapshot = CloneProjectCaptionsOverrides(_projectCaptionsOverrides);

        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed || generation != Volatile.Read(ref _captionRestartGeneration))
                {
                    return;
                }

                await _captionPipeline.StartAsync(settingsSnapshot, overridesSnapshot).ConfigureAwait(false);
                if (!_disposed)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        PushActiveVideoCaptionTargets(force: true);
                        NotifyCaptionsComputedProperties();
                    }, DispatcherPriority.Background);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("Captions", $"Errore riavvio in background pipeline Captions: {ex.Message}");
            }
        });
    }

    private static List<string> ParseGlossaryTerms(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        string[] parts = raw.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in parts)
        {
            if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
            {
                result.Add(p);
                if (result.Count >= 200)
                {
                    break;
                }
            }
        }

        return result;
    }

    private static ProjectCaptionsOverrides? CloneProjectCaptionsOverrides(ProjectCaptionsOverrides? source)
    {
        if (source is null)
        {
            return null;
        }

        var clone = new ProjectCaptionsOverrides
        {
            SourceLanguage = source.SourceLanguage,
            TranslateToEnglish = source.TranslateToEnglish,
            PositionPreset = source.PositionPreset,
            CustomGlossary = source.CustomGlossary is { Count: > 0 } ? new List<string>(source.CustomGlossary) : null
        }.Normalize();

        return IsProjectCaptionsOverridesEmpty(clone) ? null : clone;
    }

    private static bool IsProjectCaptionsOverridesEmpty(ProjectCaptionsOverrides overrides) =>
        string.IsNullOrWhiteSpace(overrides.SourceLanguage) &&
        !overrides.TranslateToEnglish.HasValue &&
        !overrides.PositionPreset.HasValue &&
        (overrides.CustomGlossary is null || overrides.CustomGlossary.Count == 0);

    // =========================================================================
    // PRESET DSK & IMPORTAZIONE 1-CLIC DA KH TIMER (/api/program)
    // =========================================================================

    [RelayCommand]
    private void SaveNewDskPreset()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_DskPresetSave"), isWarning: true);
            return;
        }

        var item = CaptureCurrentEditorAsDskPreset(existingId: null, isImported: false);
        var vm = new DskPresetViewModel(item);
        DskPresets.Add(vm);

        _suppressDskPresetSelection = true;
        try
        {
            SelectedDskPreset = vm;
        }
        finally
        {
            _suppressDskPresetSelection = false;
        }

        NotifyDskPresetsChanged();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_DskPresetSaved", vm.DisplayTitle));
    }

    [RelayCommand]
    private void UpdateSelectedDskPreset()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_DskPresetUpdate"), isWarning: true);
            return;
        }

        if (SelectedDskPreset is null)
        {
            return;
        }

        var updated = CaptureCurrentEditorAsDskPreset(
            existingId: SelectedDskPreset.Id,
            isImported: SelectedDskPreset.IsImportedFromKhTimer);
        SelectedDskPreset.UpdateFrom(updated);
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_DskPresetUpdated", SelectedDskPreset.DisplayTitle));
    }

    [RelayCommand]
    private void DeleteSelectedDskPreset()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_DskPresetDelete"), isWarning: true);
            return;
        }

        if (SelectedDskPreset is null)
        {
            return;
        }

        DskPresetViewModel removed = SelectedDskPreset;
        string title = removed.DisplayTitle;
        int idx = DskPresets.IndexOf(removed);
        DskPresets.Remove(removed);
        removed.Dispose();

        _suppressDskPresetSelection = true;
        try
        {
            SelectedDskPreset = DskPresets.Count > 0
                ? DskPresets[Math.Clamp(idx, 0, DskPresets.Count - 1)]
                : null;
        }
        finally
        {
            _suppressDskPresetSelection = false;
        }

        NotifyDskPresetsChanged();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_DskPresetDeleted", title));
    }

    [RelayCommand]
    private void ImportDskPresetsFromKhTimer()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_KhTimerImport"), isWarning: true);
            return;
        }

        KhTimerProgramSnapshot program = _khTimerConnector.CurrentProgram;
        if (program.Parts.Count == 0)
        {
            SetStatus(LocalizationService.Instance.Get("Main_Status_KhTimerNoProgram"), isWarning: true);
            return;
        }

        List<DskPresetItem> candidates = BuildDskPresetsFromKhTimerProgram(program);
        if (candidates.Count == 0)
        {
            SetStatus(LocalizationService.Instance.Get("Main_Status_KhTimerNoValidParts"), isWarning: true);
            return;
        }

        int duplicateCount = 0;
        int newCount = 0;
        foreach (var candidate in candidates)
        {
            if (FindMatchingDskPreset(candidate) is not null)
            {
                duplicateCount++;
            }
            else
            {
                newCount++;
            }
        }

        if (duplicateCount == 0)
        {
            ApplyKhTimerPresetImport(candidates, replaceExisting: false);
            return;
        }

        // Se ci sono duplicati, lascia scegliere all'operatore se aggiungere solo i nuovi o sostituire gli esistenti
        KhTimerPresetImportConflictRequested?.Invoke(candidates, newCount, duplicateCount);
    }

    public void ApplyKhTimerPresetImport(IReadOnlyList<DskPresetItem> candidates, bool replaceExisting)
    {
        if (candidates.Count == 0)
        {
            return;
        }

        int added = 0;
        int updated = 0;
        int skipped = 0;

        foreach (var candidate in candidates)
        {
            DskPresetViewModel? existing = FindMatchingDskPreset(candidate);
            if (existing is not null)
            {
                if (replaceExisting)
                {
                    var replacement = candidate.Clone();
                    replacement.Id = existing.Id;
                    existing.UpdateFrom(replacement);
                    updated++;
                }
                else
                {
                    skipped++;
                }
            }
            else
            {
                DskPresets.Add(new DskPresetViewModel(candidate.Clone()));
                added++;
            }
        }

        NotifyDskPresetsChanged();

        if (added > 0 || updated > 0)
        {
            MarkDirty();
        }

        if (replaceExisting)
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_KhTimerImportAddedUpdated", added, updated));
        }
        else if (added > 0 && skipped > 0)
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_KhTimerImportAddedSkipped", added, skipped));
        }
        else if (added > 0)
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_KhTimerImportAdded", added));
        }
        else
        {
            SetStatus(LocalizationService.Instance.Format("Main_Status_KhTimerImportNone", skipped));
        }
    }

    private DskPresetItem CaptureCurrentEditorAsDskPreset(string? existingId, bool isImported)
    {
        string title = (DskTitle ?? string.Empty).Trim();
        string subtitle = (DskSubtitle ?? string.Empty).Trim();
        string label = DskActiveKind switch
        {
            DskOverlayKind.EventLogo => DskLogoUseOfficialBrand
                ? LocalizationService.Instance.Get("Main_Dsk_OfficialBrandShort")
                : (!string.IsNullOrWhiteSpace(DskLogoImagePath)
                    ? Path.GetFileNameWithoutExtension(DskLogoImagePath)
                    : LocalizationService.Instance.Get("Main_Dsk_EventLogo")),
            DskOverlayKind.NoticeBanner => !string.IsNullOrWhiteSpace(title)
                ? title
                : (!string.IsNullOrWhiteSpace(subtitle)
                    ? TruncateLabel(subtitle, 36)
                    : LocalizationService.Instance.Get("Main_Dsk_NoticeBanner")),
            _ => !string.IsNullOrWhiteSpace(title)
                ? title
                : (!string.IsNullOrWhiteSpace(subtitle)
                    ? TruncateLabel(subtitle, 36)
                    : LocalizationService.Instance.Format("Main_Dsk_PresetFallbackName", DskPresets.Count + 1))
        };

        return new DskPresetItem
        {
            Id = string.IsNullOrWhiteSpace(existingId) ? Guid.NewGuid().ToString("N") : existingId,
            Label = label,
            Kind = DskActiveKind,
            Title = title,
            Subtitle = subtitle,
            Position = DskPosition,
            AccentColorHex = string.IsNullOrWhiteSpace(DskAccentColorHex) ? "#E6E8EC" : DskAccentColorHex,
            LogoPath = DskLogoImagePath,
            LogoUseOfficialBrand = DskLogoUseOfficialBrand,
            LogoCorner = DskLogoCorner,
            LogoScalePercent = Math.Clamp(DskLogoScalePercent, 5.0, 25.0),
            LogoOpacity = Math.Clamp(DskLogoOpacityPercent / 100.0, 0.1, 1.0),
            IsImportedFromKhTimer = isImported
        };
    }

    private void LoadDskPresetIntoEditor(DskPresetItem preset)
    {
        _suppressDskCallbacks = true;
        try
        {
            DskActiveKind = preset.Kind == DskOverlayKind.None ? DskOverlayKind.LowerThird : preset.Kind;
            DskTitle = preset.Title ?? string.Empty;
            DskSubtitle = preset.Subtitle ?? string.Empty;
            DskPosition = preset.Position;
            DskAccentColorHex = string.IsNullOrWhiteSpace(preset.AccentColorHex) ? "#E6E8EC" : preset.AccentColorHex;

            if (preset.Kind == DskOverlayKind.EventLogo)
            {
                DskLogoUseOfficialBrand = preset.LogoUseOfficialBrand;
                DskLogoCorner = preset.LogoCorner;
                DskLogoScalePercent = Math.Clamp(preset.LogoScalePercent, 5.0, 25.0);
                DskLogoOpacityPercent = Math.Round(Math.Clamp(preset.LogoOpacity, 0.1, 1.0) * 100.0);

                if (preset.LogoUseOfficialBrand)
                {
                    DskLogoImagePath = null;
                    _switcherEngine.SetDskLogoImage(null, out _);
                }
                else if (!string.IsNullOrWhiteSpace(preset.LogoPath) && File.Exists(preset.LogoPath))
                {
                    if (_switcherEngine.SetDskLogoImage(preset.LogoPath, out _))
                    {
                        DskLogoImagePath = preset.LogoPath;
                    }
                }
                else
                {
                    DskLogoImagePath = null;
                    _switcherEngine.SetDskLogoImage(null, out _);
                }
            }
        }
        finally
        {
            _suppressDskCallbacks = false;
        }

        PushDskStateToEngine(markDirty: false);
        if (IsDskOnAir)
        {
            NotifyManualConsoleOverride();
        }
        SetStatus(IsDskOnAir
            ? LocalizationService.Instance.Format("Main_Status_DskPresetAppliedLive", preset.Label)
            : LocalizationService.Instance.Format("Main_Status_DskPresetLoaded", preset.Label));
    }

    private DskPresetViewModel? FindMatchingDskPreset(DskPresetItem candidate)
    {
        return DskPresets.FirstOrDefault(p =>
            p.Item.Kind == candidate.Kind &&
            string.Equals(p.Item.Title.Trim(), candidate.Title.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static List<DskPresetItem> BuildDskPresetsFromKhTimerProgram(KhTimerProgramSnapshot program)
    {
        var results = new List<DskPresetItem>();
        var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in program.Parts)
        {
            // Esclude marcatori di sistema, intestazioni di sezione e transizioni intro brevi (<= 20s)
            if (part.IsInizio || part.IsFine || part.IsSectionHeader)
            {
                continue;
            }

            if (part.IsIntro && part.DurationSec <= 20)
            {
                continue;
            }

            string cleanedName = CollapseSpaces(part.Name);
            string title;
            string subtitle;

            if (part.IsSong && !string.IsNullOrWhiteSpace(part.SongNumber))
            {
                string songNum = part.SongNumber.Trim();
                title = LocalizationService.Instance.Format("KhTimer_Mode_SongTitle", songNum);

                if (!string.IsNullOrWhiteSpace(cleanedName) &&
                    !string.Equals(cleanedName, title, StringComparison.OrdinalIgnoreCase))
                {
                    subtitle = cleanedName;
                }
                else
                {
                    subtitle = !string.IsNullOrWhiteSpace(part.ScheduledStart)
                        ? part.ScheduledStart.Trim()
                        : string.Empty;
                }
            }
            else
            {
                if (string.IsNullOrWhiteSpace(cleanedName))
                {
                    continue;
                }

                title = cleanedName;
                if (!string.IsNullOrWhiteSpace(part.ScheduledStart))
                {
                    string start = part.ScheduledStart.Trim();
                    string? end = string.IsNullOrWhiteSpace(part.ScheduledEnd) ? null : part.ScheduledEnd.Trim();
                    subtitle = end is not null ? $"{start} – {end}" : start;
                }
                else
                {
                    subtitle = string.Empty;
                }
            }

            if (!seenTitles.Add(title))
            {
                continue;
            }

            results.Add(new DskPresetItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Label = title,
                Kind = DskOverlayKind.LowerThird,
                Title = title,
                Subtitle = subtitle,
                Position = DskLowerThirdPosition.BottomLeft,
                AccentColorHex = "#E6E8EC",
                IsImportedFromKhTimer = true
            });
        }

        return results;
    }

    private static string CollapseSpaces(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        return string.Join(' ', input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private void NotifyDskPresetsChanged()
    {
        OnPropertyChanged(nameof(HasNoDskPresets));
        OnPropertyChanged(nameof(CanModifyDskPresets));
        OnPropertyChanged(nameof(CanUpdateOrDeleteDskPreset));
        OnPropertyChanged(nameof(CanImportKhTimerPresets));
        CueDock?.SyncSourcesAndPresets(Sources, DskPresets);
    }

    // =========================================================================
    // GESTIONE DECK PROFESSIONALE (RINOMINA + RIORDINO) & GAIN LIVE
    // =========================================================================

    [RelayCommand]
    private void RequestRenamePreviewSource()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceRename"), isWarning: true);
            return;
        }

        if (PreviewSource is null || PreviewSource.IsSystemSource)
        {
            return;
        }

        RenameSourceRequested?.Invoke(PreviewSource.Id, PreviewSource.Name);
    }

    [RelayCommand]
    private void RequestRenameContextualSource()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceRename"), isWarning: true);
            return;
        }

        if (string.IsNullOrEmpty(_activeContextualSourceId))
        {
            return;
        }

        var tile = Sources.FirstOrDefault(s => s.Source.Id == _activeContextualSourceId);
        if (tile is null || tile.IsSystemSource)
        {
            return;
        }

        RenameSourceRequested?.Invoke(tile.Source.Id, tile.Source.Name);
    }

    public void ApplyRenameSource(string sourceId, string newName)
    {
        if (IsSafeLocked || string.IsNullOrWhiteSpace(sourceId) || string.IsNullOrWhiteSpace(newName))
        {
            return;
        }

        var tile = Sources.FirstOrDefault(s => s.Source.Id == sourceId);
        if (tile is null || tile.IsSystemSource)
        {
            return;
        }

        string trimmed = newName.Trim();
        if (trimmed.Length == 0 || string.Equals(tile.Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        if (!_switcherEngine.RenameSource(sourceId, trimmed))
        {
            return;
        }

        tile.UpdateSource(tile.Source with { Name = trimmed });
        SyncSwitcherState();
        UpdateMediaTransportState();
        MarkDirty();
        RebuildPipSourceOptions();
        SetStatus(LocalizationService.Instance.Format("Main_Status_SourceRenamed", trimmed));
    }

    [RelayCommand]
    private void MovePreviewSourceLeft()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceReorder"), isWarning: true);
            return;
        }

        int idx = GetPreviewSourceIndex();
        // Indici 0 (SAFE SLATE) e 1 (TEST BARS) restano sempre bloccati in testa
        if (idx <= 2)
        {
            return;
        }

        Sources.Move(idx, idx - 1);
        RenumberDeckSlots();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_SourceMoved", Sources[idx - 1].Name, Sources[idx - 1].SlotIndexLabel));
    }

    [RelayCommand]
    private void MovePreviewSourceRight()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceReorder"), isWarning: true);
            return;
        }

        int idx = GetPreviewSourceIndex();
        if (idx < 2 || idx >= Sources.Count - 1)
        {
            return;
        }

        Sources.Move(idx, idx + 1);
        RenumberDeckSlots();
        NotifyDeckManagementStates();
        RebuildPipSourceOptions();
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_SourceMoved", Sources[idx + 1].Name, Sources[idx + 1].SlotIndexLabel));
    }

    [RelayCommand]
    private void ResetContextualSourceGain()
    {
        if (!HasContextualSourceAudio || string.IsNullOrEmpty(_activeGainSourceId))
        {
            return;
        }

        ContextualSourceGainDb = 0.0;
    }

    private int GetPreviewSourceIndex()
    {
        string? pvwId = PreviewSource?.Id;
        if (string.IsNullOrEmpty(pvwId))
        {
            return -1;
        }

        for (int i = 0; i < Sources.Count; i++)
        {
            if (Sources[i].Source.Id == pvwId)
            {
                return i;
            }
        }

        return -1;
    }

    private void RenumberDeckSlots()
    {
        for (int i = 0; i < Sources.Count; i++)
        {
            int slot = i + 1;
            var tile = Sources[i];
            if (tile.Source.SlotNumber != slot)
            {
                tile.UpdateSource(tile.Source with { SlotNumber = slot });
                if (!tile.IsSystemSource)
                {
                    _switcherEngine.UpdateSourceSlotNumber(tile.Source.Id, slot);
                }
            }
        }
    }

    private void NotifyDeckManagementStates()
    {
        OnPropertyChanged(nameof(CanRenamePreviewSource));
        OnPropertyChanged(nameof(CanMovePreviewSourceLeft));
        OnPropertyChanged(nameof(CanMovePreviewSourceRight));
        OnPropertyChanged(nameof(CanRenameActiveContextualSource));
    }

    [RelayCommand]
    private void RequestOpenKhTimer() => OpenKhTimerRequested?.Invoke();

    [RelayCommand]
    private void RequestOpenWebRemote() => OpenWebRemoteRequested?.Invoke();

    [RelayCommand]
    private void RegenerateWebRemotePin()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_WebRemotePin"), isWarning: true);
            return;
        }

        if (!IsWebRemoteRunning || IsWebRemoteBusy)
        {
            return;
        }

        _webRemoteServer.RegeneratePin();
        SetStatus(LocalizationService.Instance.Get("Main_Status_WebRemotePinRegenerated"));
    }

    public async Task SetWebRemoteEnabledAsync(bool enabled)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_WebRemotePower"), isWarning: true);
            return;
        }

        if (IsWebRemoteBusy)
        {
            return;
        }

        IsWebRemoteBusy = true;
        NotifyWebRemoteComputedProperties();
        try
        {
            _appSettings.WebRemote.Enabled = enabled;
            _appSettings.WebRemote.Normalize();
            WebRemoteEnabled = enabled;
            SaveAppSettingsSilently("WebRemote.Enabled");

            if (enabled)
            {
                PushWebRemoteSnapshot(force: true);
                await _webRemoteServer.StartAsync(_appSettings.WebRemote);
                if (!_webRemoteServer.Status.IsRunning)
                {
                    _appSettings.WebRemote.Enabled = false;
                    WebRemoteEnabled = false;
                    SaveAppSettingsSilently("WebRemote.StartFailed");
                    SetStatus(
                        LocalizationService.Instance.Format(
                            "Main_Status_WebRemoteStartFailed",
                            _webRemoteServer.Status.ErrorMessage ?? LocalizationService.Instance.Get("Main_Status_NetworkError")),
                        isWarning: true);
                }
                else
                {
                    SetStatus(LocalizationService.Instance.Format("Main_Status_WebRemoteStarted", _webRemoteServer.Status.ListenUrl));
                }
            }
            else
            {
                await _webRemoteServer.StopAsync();
                SetStatus(LocalizationService.Instance.Get("Main_Status_WebRemoteStopped"));
            }
        }
        finally
        {
            IsWebRemoteBusy = false;
            NotifyWebRemoteComputedProperties();
        }
    }

    public void SetWebRemotePort(int port)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_WebRemotePort"), isWarning: true);
            return;
        }

        if (IsWebRemoteRunning)
        {
            SetStatus(LocalizationService.Instance.Get("Main_Status_WebRemoteStopToChangePort"), isWarning: true);
            return;
        }

        if (port is < WebRemoteSettings.MinPort or > WebRemoteSettings.MaxPort)
        {
            return;
        }

        _appSettings.WebRemote.Port = port;
        WebRemotePort = port;
        SaveAppSettingsSilently("WebRemote.Port");
    }

    public void SetWebRemoteAllowCommands(bool allow)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_WebRemoteCommands"), isWarning: true);
            return;
        }

        _appSettings.WebRemote.AllowRemoteCommands = allow;
        WebRemoteAllowCommands = allow;
        SaveAppSettingsSilently("WebRemote.AllowRemoteCommands");
        PushWebRemoteSnapshot();
        NotifyWebRemoteComputedProperties();
        SetStatus(allow
            ? LocalizationService.Instance.Get("Main_Status_WebRemoteCommandsOn")
            : LocalizationService.Instance.Get("Main_Status_WebRemoteCommandsOff"));
    }

    public void SetWebRemoteIncludePipInTally(bool include)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_WebRemoteTally"), isWarning: true);
            return;
        }

        _appSettings.WebRemote.IncludePipInTally = include;
        WebRemoteIncludePipInTally = include;
        SaveAppSettingsSilently("WebRemote.IncludePipInTally");
        PushWebRemoteSnapshot();
    }

    private async Task StartWebRemoteOnStartupAsync()
    {
        if (_disposed || !_appSettings.WebRemote.Enabled)
        {
            return;
        }

        await _webRemoteServer.StartAsync(_appSettings.WebRemote).ConfigureAwait(false);
        if (!_webRemoteServer.Status.IsRunning && !_disposed)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                _appSettings.WebRemote.Enabled = false;
                WebRemoteEnabled = false;
                NotifyWebRemoteComputedProperties();
            }, DispatcherPriority.Background);
        }
    }

    private void SaveAppSettingsSilently(string context)
    {
        try
        {
            _settingsService.EnqueueSave(_appSettings);
        }
        catch (Exception ex)
        {
            _logger.Warn("Settings", $"Impossibile accodare salvataggio {context}: {ex.Message}");
        }
    }

    private void OnWebRemoteStatusChanged(WebRemoteStatus status)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ApplyWebRemoteStatusOnUiThread(status), DispatcherPriority.Background);
    }

    private void ApplyWebRemoteStatusOnUiThread(WebRemoteStatus status)
    {
        if (_disposed)
        {
            return;
        }

        IsWebRemoteRunning = status.IsRunning;
        WebRemoteListenUrl = status.ListenUrl;
        WebRemotePairUrl = status.PairUrl;
        WebRemotePin = status.Pin;
        WebRemoteActiveClientsCount = status.ActiveClientsCount;
        WebRemoteErrorMessage = status.ErrorMessage ?? string.Empty;

        string nextPayload = status.IsRunning ? status.PairUrl : string.Empty;
        if (!string.Equals(_lastWebRemoteQrPayload, nextPayload, StringComparison.Ordinal))
        {
            _lastWebRemoteQrPayload = nextPayload;
            Bitmap? oldBitmap = WebRemoteQrBitmap;
            Bitmap? newBitmap = null;
            if (!string.IsNullOrWhiteSpace(nextPayload))
            {
                try
                {
                    newBitmap = QrCodeBitmapGenerator.CreateQrBitmap(nextPayload, pixelsPerModule: 10);
                }
                catch (Exception ex)
                {
                    _logger.Warn("WebRemote", $"Errore generazione QR Code: {ex.Message}");
                }
            }

            WebRemoteQrBitmap = newBitmap;
            oldBitmap?.Dispose();
        }

        NotifyWebRemoteComputedProperties();
    }

    private void NotifyWebRemoteComputedProperties()
    {
        OnPropertyChanged(nameof(WebRemoteTopBarLabel));
        OnPropertyChanged(nameof(WebRemoteStatusBadgeLabel));
        OnPropertyChanged(nameof(WebRemoteModeLabel));
        OnPropertyChanged(nameof(WebRemoteClientsLabel));
        OnPropertyChanged(nameof(WebRemoteTooltipText));
        OnPropertyChanged(nameof(CanEditWebRemotePort));
        OnPropertyChanged(nameof(CanControlWebRemote));
        OnPropertyChanged(nameof(CanRegenerateWebRemotePin));
        OnPropertyChanged(nameof(HasWebRemoteError));
    }

    private void OnWebRemoteCommandReceived(string command, string? sourceId)
    {
        if (_disposed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() => ExecuteWebRemoteCommandOnUiThread(command, sourceId), DispatcherPriority.Normal);
    }

    private void ExecuteWebRemoteCommandOnUiThread(string command, string? sourceId)
    {
        if (_disposed || !_appSettings.WebRemote.AllowRemoteCommands)
        {
            return;
        }

        switch (command)
        {
            case "preview":
                if (!IsTransitioning && !_switcherEngine.IsTransitioning && !string.IsNullOrWhiteSpace(sourceId))
                {
                    SourceTileViewModel? tile = Sources.FirstOrDefault(t =>
                        string.Equals(t.Source.Id, sourceId, StringComparison.Ordinal));
                    if (tile is not null)
                    {
                        SelectPreviewSource(tile.Source);
                        _logger.Info("WebRemote", $"Comando remoto: PREVIEW -> '{tile.Source.Name}'");
                    }
                }
                break;

            case "cut":
                Cut();
                _logger.Info("WebRemote", $"Comando remoto: CUT -> '{ProgramSource?.Name}'");
                break;

            case "fade":
                if (FadeCommand.CanExecute(null) && !_switcherEngine.IsTransitioning)
                {
                    string? fadeTarget = _switcherEngine.PreviewSource?.Name;
                    Fade();
                    if (IsTransitioning)
                    {
                        _logger.Info("WebRemote", $"Comando remoto: FADE ({FadeDurationMs}ms) -> '{fadeTarget}'");
                    }
                }
                break;

            case "ftb":
                ToggleFtb();
                _logger.Info("WebRemote", $"Comando remoto: FTB -> {(IsFadeToBlack ? "ON" : "OFF")}");
                break;

            case "dsk_toggle":
                ToggleDskOnAir();
                _logger.Info("WebRemote", $"Comando remoto: DSK -> {(IsDskOnAir ? "ON AIR" : "OFF")}");
                break;

            case "pip_toggle":
                TogglePipOnAir();
                _logger.Info("WebRemote", $"Comando remoto: PiP -> {(IsPipOnAir ? "ON AIR" : "OFF")}");
                break;

            case "media_playpause":
                ToggleMediaPlayPause();
                _logger.Info("WebRemote", "Comando remoto: MEDIA PLAY/PAUSE");
                break;

            case "media_stop":
                StopMedia();
                _logger.Info("WebRemote", "Comando remoto: MEDIA STOP");
                break;

            case "pgm_mute":
                ProgramAudioStrip.IsMuted = !ProgramAudioStrip.IsMuted;
                SetStatus(ProgramAudioStrip.IsMuted
                    ? LocalizationService.Instance.Get("Main_Status_WebRemotePgmMuted")
                    : LocalizationService.Instance.Get("Main_Status_WebRemotePgmUnmuted"));
                _logger.Info("WebRemote", $"Comando remoto: PGM MUTE -> {(ProgramAudioStrip.IsMuted ? "ON" : "OFF")}");
                break;
        }

        PushWebRemoteSnapshot();
    }

    private void PushWebRemoteSnapshot(bool force = false)
    {
        if (_disposed)
        {
            return;
        }

        var sourceItems = new List<WebRemoteSourceItem>(Sources.Count);
        foreach (SourceTileViewModel tile in Sources)
        {
            sourceItems.Add(new WebRemoteSourceItem(
                Id: tile.Source.Id,
                Name: tile.Source.Name,
                Kind: tile.Source.Kind switch
                {
                    SourceKind.SafeSlate => "SYSTEM",
                    SourceKind.TestBars => "SYSTEM",
                    SourceKind.Image => "IMG",
                    SourceKind.Media => "VIDEO",
                    SourceKind.AppCapture => "APP",
                    SourceKind.Camera => "CAM",
                    _ => tile.Source.Kind.ToString().ToUpperInvariant()
                },
                IsSystemSource: tile.Source.IsSystemSource,
                IsSignalLost: tile.IsSignalLost,
                IsPlaying: tile.IsPlaying));
        }

        WebRemoteActiveMediaInfo? activeMedia = HasActiveMediaTransport
            ? new WebRemoteActiveMediaInfo(
                SourceName: TransportSourceName,
                IsPlaying: IsTransportPlaying,
                ElapsedText: TransportElapsedDurationText,
                RemainingText: TransportRemainingText)
            : null;

        WebRemoteKhTimerInfo? khTimer = IsKhTimerConnected
            ? new WebRemoteKhTimerInfo(
                TimeText: KhTimerTimeText,
                PartTitle: KhTimerPartTitle,
                IsWarning: IsKhTimerWarning,
                IsOvertime: IsKhTimerOvertime)
            : null;

        string? pipSourceId = SelectedPipSourceOption?.SourceId;
        WebRemoteCuesSnapshot cuesSnapshot = BuildWebRemoteCuesSnapshot();
        if (force || _lastWebRemoteCuesSnapshot is null || !AreCuesSnapshotsEqual(_lastWebRemoteCuesSnapshot, cuesSnapshot))
        {
            _lastWebRemoteCuesSnapshot = cuesSnapshot;
            _webRemoteCuesVersion++;
        }

        var candidate = new WebRemoteStateSnapshot(
            Version: _webRemoteSnapshotVersion,
            ServerTimeUtcMs: 0,
            PreviewSourceId: PreviewSource?.Id,
            ProgramSourceId: ProgramSource?.Id,
            PipSourceId: pipSourceId,
            IsPipOnAir: IsPipOnAir,
            IncludePipInTally: _appSettings.WebRemote.IncludePipInTally,
            IsDskOnAir: IsDskOnAir,
            IsFtbActive: IsFadeToBlack,
            IsSafeLockActive: IsSafeLocked,
            AllowRemoteCommands: _appSettings.WebRemote.AllowRemoteCommands,
            PgmMuted: ProgramAudioStrip.IsMuted,
            IsTransitioning: IsTransitioning,
            TransitionDurationMs: FadeDurationMs,
            Sources: sourceItems,
            ActiveMedia: activeMedia,
            KhTimer: khTimer,
            HasCueSheet: cuesSnapshot.HasSheet,
            CueEngineState: cuesSnapshot.EngineState,
            CuesVersion: _webRemoteCuesVersion,
            Cues: cuesSnapshot,
            UiLanguage: LocalizationService.Instance.CurrentLanguage);

        if (!force && _lastWebRemoteSnapshot is not null && AreSnapshotsSemanticallyEqual(_lastWebRemoteSnapshot, candidate))
        {
            return;
        }

        long nextVersion = ++_webRemoteSnapshotVersion;
        WebRemoteStateSnapshot finalSnapshot = candidate with
        {
            Version = nextVersion,
            ServerTimeUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };

        _lastWebRemoteSnapshot = finalSnapshot;
        _webRemoteServer.UpdateSnapshot(finalSnapshot);
    }

    private WebRemoteCuesSnapshot BuildWebRemoteCuesSnapshot()
    {
        if (CueDock is null || CueDock.Cues.Count == 0)
        {
            return WebRemoteCuesSnapshot.Empty with
            {
                AllowRemoteCommands = _appSettings.WebRemote.AllowRemoteCommands
            };
        }

        CueRuntimeSnapshot snap = _cueEngine.CurrentSnapshot;
        var cueItems = new List<WebRemoteCueItem>(CueDock.Cues.Count);
        foreach (CueItemViewModel item in CueDock.Cues)
        {
            cueItems.Add(new WebRemoteCueItem(
                Id: item.Id.ToString("D"),
                Number: item.Number ?? string.Empty,
                Type: item.Type.ToString(),
                Title: item.DisplayTitle,
                OperatorNote: string.IsNullOrWhiteSpace(item.OperatorNote) ? null : item.OperatorNote,
                ColorHex: string.IsNullOrWhiteSpace(item.ColorHex) ? null : item.ColorHex,
                IsSourceMissing: item.IsTargetSourceMissing));
        }

        double? roundedRemaining = snap.State == CueEngineState.AutoFollowArmed && snap.AutoFollowRemainingSec.HasValue
            ? Math.Round(Math.Max(0.0, snap.AutoFollowRemainingSec.Value), 1)
            : null;

        return new WebRemoteCuesSnapshot(
            HasSheet: true,
            SheetName: CueDock.SheetName,
            EngineState: snap.State.ToString(),
            ActiveCueId: snap.ActiveCueId?.ToString("D"),
            StandbyCueId: snap.StandbyCueId?.ToString("D"),
            AutoFollowRemainingSec: roundedRemaining,
            IsAutoFollowHeld: snap.State == CueEngineState.AutoFollowArmed && snap.IsAutoFollowHeld,
            StageMessage: string.IsNullOrWhiteSpace(CurrentCueStageMessage) ? null : CurrentCueStageMessage,
            LastWarning: string.IsNullOrWhiteSpace(snap.LastWarning) ? null : snap.LastWarning,
            AllowRemoteCommands: _appSettings.WebRemote.AllowRemoteCommands,
            Cues: cueItems);
    }

    private static bool AreCuesSnapshotsEqual(WebRemoteCuesSnapshot a, WebRemoteCuesSnapshot b)
    {
        if (a.HasSheet != b.HasSheet ||
            a.SheetName != b.SheetName ||
            a.EngineState != b.EngineState ||
            a.ActiveCueId != b.ActiveCueId ||
            a.StandbyCueId != b.StandbyCueId ||
            a.AutoFollowRemainingSec != b.AutoFollowRemainingSec ||
            a.IsAutoFollowHeld != b.IsAutoFollowHeld ||
            a.StageMessage != b.StageMessage ||
            a.LastWarning != b.LastWarning ||
            a.AllowRemoteCommands != b.AllowRemoteCommands ||
            a.Cues.Count != b.Cues.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Cues.Count; i++)
        {
            if (a.Cues[i] != b.Cues[i])
            {
                return false;
            }
        }

        return true;
    }

    private async Task<WebRemoteCueActionResult> HandleWebRemoteCueGoAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return new WebRemoteCueActionResult(Ok: false, Executed: false, Message: LocalizationService.Instance.Get("WebRemote_Err_AppClosing"));
        }

        if (!_appSettings.WebRemote.AllowRemoteCommands)
        {
            return new WebRemoteCueActionResult(Ok: false, Executed: false, BlockReason: "ReadOnly", Message: LocalizationService.Instance.Get("WebRemote_Err_ReadOnly"));
        }

        CueGoResult result = await CueDock.ExecuteRemoteGoAsync(ct).ConfigureAwait(false);

        if (!_disposed)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (!result.Executed && result.BlockReason != CueGoBlockReason.Debounced && !string.IsNullOrWhiteSpace(result.Message))
                {
                    SetStatus(result.Message, isWarning: true);
                }

                PushWebRemoteSnapshot(force: true);
            }, DispatcherPriority.Normal);
        }

        if (result.Executed && result.ExecutedCue is not null)
        {
            _logger.Info("WebRemote", $"Comando remoto CUE GO -> [{result.ExecutedCue.Number}] '{result.ExecutedCue.Title}'");
        }

        return new WebRemoteCueActionResult(
            Ok: true,
            Executed: result.Executed,
            BlockReason: result.BlockReason == CueGoBlockReason.None ? null : result.BlockReason.ToString(),
            ExecutedCueId: result.ExecutedCue?.Id.ToString("D"),
            ExecutedCueNumber: result.ExecutedCue?.Number,
            ExecutedCueTitle: result.ExecutedCue?.Title,
            Message: result.Message);
    }

    private Task<WebRemoteCueActionResult> HandleWebRemoteCueToggleHoldAutoAsync(CancellationToken ct)
    {
        if (_disposed)
        {
            return Task.FromResult(new WebRemoteCueActionResult(Ok: false, Executed: false, Message: LocalizationService.Instance.Get("WebRemote_Err_AppClosing")));
        }

        if (!_appSettings.WebRemote.AllowRemoteCommands)
        {
            return Task.FromResult(new WebRemoteCueActionResult(Ok: false, Executed: false, BlockReason: "ReadOnly", Message: LocalizationService.Instance.Get("WebRemote_Err_ReadOnly")));
        }

        CueRuntimeSnapshot snap = CueDock.ExecuteRemoteToggleAutoFollowHold();
        _logger.Info("WebRemote", $"Comando remoto HOLD AUTO -> {(snap.IsAutoFollowHeld ? "ON" : "OFF")}");

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            SetStatus(
                snap.IsAutoFollowHeld
                    ? LocalizationService.Instance.Get("Main_Status_WebRemoteAutoFollowHeld")
                    : LocalizationService.Instance.Get("Main_Status_WebRemoteAutoFollowResumed"),
                isWarning: snap.IsAutoFollowHeld);
            PushWebRemoteSnapshot(force: true);
        }, DispatcherPriority.Normal);

        return Task.FromResult(new WebRemoteCueActionResult(
            Ok: true,
            Executed: true,
            IsAutoFollowHeld: snap.IsAutoFollowHeld,
            Message: snap.IsAutoFollowHeld
                ? LocalizationService.Instance.Get("WebRemote_Cue_AutoFollowHeld")
                : LocalizationService.Instance.Get("WebRemote_Cue_AutoFollowActive")));
    }

    private static bool AreSnapshotsSemanticallyEqual(WebRemoteStateSnapshot a, WebRemoteStateSnapshot b)
    {
        if (a.PreviewSourceId != b.PreviewSourceId ||
            a.ProgramSourceId != b.ProgramSourceId ||
            a.PipSourceId != b.PipSourceId ||
            a.IsPipOnAir != b.IsPipOnAir ||
            a.IncludePipInTally != b.IncludePipInTally ||
            a.IsDskOnAir != b.IsDskOnAir ||
            a.IsFtbActive != b.IsFtbActive ||
            !string.Equals(a.UiLanguage, b.UiLanguage, StringComparison.Ordinal) ||
            a.IsSafeLockActive != b.IsSafeLockActive ||
            a.AllowRemoteCommands != b.AllowRemoteCommands ||
            a.PgmMuted != b.PgmMuted ||
            a.IsTransitioning != b.IsTransitioning ||
            a.TransitionDurationMs != b.TransitionDurationMs ||
            a.ActiveMedia != b.ActiveMedia ||
            a.KhTimer != b.KhTimer ||
            a.HasCueSheet != b.HasCueSheet ||
            a.CueEngineState != b.CueEngineState ||
            a.CuesVersion != b.CuesVersion ||
            a.Sources.Count != b.Sources.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Sources.Count; i++)
        {
            if (a.Sources[i] != b.Sources[i])
            {
                return false;
            }
        }

        return true;
    }

    [RelayCommand]
    private void RequestOpenSettings()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_OpenSettings"), isWarning: true);
            return;
        }

        OpenSettingsRequested?.Invoke(0);
    }

    [RelayCommand]
    private void RequestOpenUpdateDialog()
    {
        if (_latestUpdateResult is not null && _latestUpdateResult.IsUpdateAvailable)
        {
            OpenUpdateDialogRequested?.Invoke(_latestUpdateResult);
        }
    }

    [RelayCommand]
    private void RequestOpenNoticesDialog()
    {
        if (_activeNotices.Count > 0)
        {
            OpenNoticesDialogRequested?.Invoke(_activeNotices);
        }
    }

    public async Task<UpdateCheckResult?> CheckForUpdatesAsync(
        bool isManual,
        bool? includeBetaOverride = null,
        CancellationToken ct = default)
    {
        if (_disposed || IsCheckingUpdates)
        {
            return _latestUpdateResult;
        }

        IsCheckingUpdates = true;
        if (isManual)
        {
            UpdateLastCheckSummary = LocalizationService.Instance.Get("Update_Summary_Checking");
        }

        try
        {
            bool includeBeta = includeBetaOverride ?? _appSettings.IncludeBetaUpdates;
            string[] dismissedSnapshot = _appSettings.DismissedNoticeIds.ToArray();
            string currentVer = AppVersionBadge.TrimStart('v', 'V');

            UpdateCheckResult result = await Task.Run(
                () => _updateCheckService.CheckAsync(currentVer, includeBeta, dismissedSnapshot, ct),
                ct);

            if (_disposed)
            {
                return null;
            }

            ApplyUpdateCheckResult(result, isManual);
            return result;
        }
        catch (OperationCanceledException)
        {
            if (isManual && !_disposed)
            {
                UpdateLastCheckSummary = LocalizationService.Instance.Get("Update_Summary_Canceled");
            }
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warn("Updates", $"Errore durante il controllo aggiornamenti: {ex.Message}");
            if (isManual && !_disposed)
            {
                UpdateLastCheckSummary = LocalizationService.Instance.Format("Update_Summary_FailedAt", DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture));
            }
            return null;
        }
        finally
        {
            if (!_disposed)
            {
                IsCheckingUpdates = false;
            }
        }
    }

    public void DismissNotices(IEnumerable<string> noticeIds)
    {
        if (noticeIds is null)
        {
            return;
        }

        var newlyDismissed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawId in noticeIds)
        {
            string trimmed = (rawId ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                newlyDismissed.Add(trimmed);
            }
        }

        if (newlyDismissed.Count == 0)
        {
            return;
        }

        bool changed = false;
        var existing = new HashSet<string>(_appSettings.DismissedNoticeIds, StringComparer.OrdinalIgnoreCase);
        foreach (string id in newlyDismissed)
        {
            if (existing.Add(id))
            {
                _appSettings.DismissedNoticeIds.Add(id);
                changed = true;
            }
        }

        if (changed)
        {
            _appSettings.Normalize();
            _settingsService.EnqueueSave(_appSettings);
        }

        if (_activeNotices.Count > 0)
        {
            var remaining = _activeNotices
                .Where(n => !newlyDismissed.Contains(n.Id))
                .ToList();
            UpdateActiveNoticesState(remaining);
        }
    }

    private void ApplyUpdateCheckResult(UpdateCheckResult result, bool isManual)
    {
        string timeStamp = result.CheckedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);

        if (!result.Succeeded)
        {
            string reason = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? LocalizationService.Instance.Get("Update_Summary_OfflineOrTimeout")
                : result.ErrorMessage;
            UpdateLastCheckSummary = LocalizationService.Instance.Format("Update_Summary_FailedDetail", timeStamp, reason);
            return;
        }

        _latestUpdateResult = result;
        IsUpdateAvailable = result.IsUpdateAvailable;
        IsMandatoryUpdate = result.IsMandatoryUpdate;
        UpdateTargetVersion = result.TargetVersion ?? string.Empty;
        OnPropertyChanged(nameof(LatestUpdateResult));
        OnPropertyChanged(nameof(UpdateBadgeLabel));
        OnPropertyChanged(nameof(UpdateBadgeTooltip));

        UpdateActiveNoticesState(result.ActiveNotices);

        if (result.IsMandatoryUpdate)
        {
            UpdateLastCheckSummary = LocalizationService.Instance.Format("Update_Summary_Mandatory", timeStamp, result.TargetVersion ?? string.Empty);
        }
        else if (result.IsUpdateAvailable)
        {
            string channelLabel = string.Equals(result.TargetChannel, "beta", StringComparison.OrdinalIgnoreCase)
                ? LocalizationService.Instance.Get("Update_Summary_ChannelBeta")
                : LocalizationService.Instance.Get("Update_Summary_ChannelStable");
            UpdateLastCheckSummary = LocalizationService.Instance.Format("Update_Summary_NewAvailable", timeStamp, channelLabel, result.TargetVersion ?? string.Empty);
        }
        else
        {
            UpdateLastCheckSummary = LocalizationService.Instance.Format("Update_Summary_UpToDate", timeStamp, AppVersionBadge);
            if (isManual)
            {
                SetStatus(LocalizationService.Instance.Format("Main_Status_UpToDate", AppVersionBadge));
            }
        }
    }

    private void UpdateActiveNoticesState(IReadOnlyList<RemoteNotice> notices)
    {
        _activeNotices = notices ?? [];
        ActiveNoticesCount = _activeNotices.Count;
        HasActiveNotices = ActiveNoticesCount > 0;
        HasCriticalActiveNotice = _activeNotices.Any(n => string.Equals(n.Severity, "critical", StringComparison.OrdinalIgnoreCase));
        HasWarningActiveNotice = !HasCriticalActiveNotice &&
            _activeNotices.Any(n => string.Equals(n.Severity, "warning", StringComparison.OrdinalIgnoreCase));
        OnPropertyChanged(nameof(ActiveNotices));
        OnPropertyChanged(nameof(ActiveNoticesBadgeLabel));
    }

    [RelayCommand]
    private void RequestOpenAudioSettings()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_OpenAudioSettings"), isWarning: true);
            return;
        }

        OpenSettingsRequested?.Invoke(1);
    }

    [RelayCommand]
    private void RequestOpenVideoSettings()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_OpenVideoSettings"), isWarning: true);
            return;
        }

        OpenSettingsRequested?.Invoke(0);
    }

    [RelayCommand]
    private void RequestOpenCaptionsSettings()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_OpenCaptionsSettings"), isWarning: true);
            return;
        }

        OpenSettingsRequested?.Invoke(4);
    }

    [RelayCommand]
    private void RequestRenameProject()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_ProjectRename"), isWarning: true);
            return;
        }

        RenameProjectRequested?.Invoke(ProjectDisplayName);
    }

    public void ApplyRenameProject(string newName)
    {
        string trimmed = newName.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        CustomProjectName = trimmed;
        MarkDirty();
        SetStatus(LocalizationService.Instance.Format("Main_Status_ProjectRenamed", trimmed));
    }

    [RelayCommand]
    private void ResetPreviewAudioStripVolume()
    {
        PreviewAudioStrip.VolumePercent = 75;
    }

    [RelayCommand]
    private void ResetProgramAudioStripVolume()
    {
        ProgramAudioStrip.VolumePercent = 75;
    }

    public void ResetDskLogoScale()
    {
        DskLogoScalePercent = 14.0;
    }

    public void ResetDskLogoOpacity()
    {
        DskLogoOpacityPercent = 90.0;
    }

    public void ResetPipScale()
    {
        if (IsSafeLocked) return;
        PipScalePercent = 28.0;
    }

    public void ResetPipCropSide(string side)
    {
        if (IsSafeLocked) return;
        switch (side)
        {
            case "Left": PipCropLeftPercent = 0.0; break;
            case "Right": PipCropRightPercent = 0.0; break;
            case "Top": PipCropTopPercent = 0.0; break;
            case "Bottom": PipCropBottomPercent = 0.0; break;
        }
    }

    [RelayCommand]
    private void ToggleDskOnAir()
    {
        _switcherEngine.ToggleDskOnAir(DskFadeDurationMs);
        DskState current = _switcherEngine.CurrentDskState;
        IsDskOnAir = current.IsOnAir;
        IsDskTransitioning = current.IsTransitioning;
        DskFadeProgress = current.FadeProgress;
        NotifyManualConsoleOverride();
        _logger.Info("DSK", $"DSK {(IsDskOnAir ? "ON AIR" : "OFF")} (Kind={DskActiveKind}, Fade={DskFadeDurationMs}ms)");
        SetStatus(IsDskOnAir
            ? LocalizationService.Instance.Format("Main_Status_DskOnAir", DskActiveKind, DskFadeDurationMs)
            : LocalizationService.Instance.Get("Main_Status_DskOff"));
    }

    // =========================================================================
    // PICTURE-IN-PICTURE (PiP / LIS) IN GPU D3D11
    // =========================================================================

    [RelayCommand]
    private void TogglePipOnAir()
    {
        // Regola SAFE LOCK: il toggle live PiP ON AIR rimane SEMPRE operativo anche in SAFE LOCK
        bool wasOnAir = IsPipOnAir;
        _switcherEngine.TogglePipOnAir();
        PipRuntimeState current = _switcherEngine.CurrentPipState;
        IsPipOnAir = current.IsOnAir;
        IsPipTransitioning = current.IsTransitioning;
        PipFadeProgress = current.FadeProgress;

        if (IsPipOnAir != wasOnAir)
        {
            NotifyManualConsoleOverride();
            string srcLabel = SelectedPipSourceOption?.DisplayLabel ?? LocalizationService.Instance.Get("Common_Source");
            _logger.Info("PiP", $"PiP {(IsPipOnAir ? "ON AIR" : "OFF")} ({srcLabel}, Scale={Math.Round(PipScalePercent):0}%, Fade={PipFadeDurationMs}ms)");
            SetStatus(IsPipOnAir
                ? LocalizationService.Instance.Format("Main_Status_PipOnAir", srcLabel, PipFadeDurationMs)
                : LocalizationService.Instance.Get("Main_Status_PipOff"));
        }
    }

    [RelayCommand]
    private void SetPipCorner(string? cornerKey)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipPosition"), isWarning: true);
            return;
        }

        PipCornerPreset preset = cornerKey switch
        {
            "TopLeft" => PipCornerPreset.TopLeft,
            "TopRight" => PipCornerPreset.TopRight,
            "BottomLeft" => PipCornerPreset.BottomLeft,
            "Custom" => PipCornerPreset.Custom,
            _ => PipCornerPreset.BottomRight
        };

        if (PipCornerPreset != preset)
        {
            PipCornerPreset = preset;
            PushPipConfigToEngine(markDirty: true);
        }
    }

    [RelayCommand]
    private void ApplyPipCropPreset(string? presetKey)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipCrop"), isWarning: true);
            return;
        }

        switch (presetKey)
        {
            case "LIS":
                ApplyPipLisVerticalPreset();
                return;

            case "1:1":
                _suppressPipCallbacks = true;
                try
                {
                    PipCropLeftPercent = 22.0;
                    PipCropRightPercent = 22.0;
                    PipCropTopPercent = 0.0;
                    PipCropBottomPercent = 0.0;
                }
                finally
                {
                    _suppressPipCallbacks = false;
                }

                PushPipConfigToEngine(markDirty: true);
                SetStatus(LocalizationService.Instance.Get("Main_Status_PipCropSquare"));
                return;

            default:
                ResetPipCrop();
                return;
        }
    }

    [RelayCommand]
    private void ApplyPipLisVerticalPreset()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipPreset"), isWarning: true);
            return;
        }

        PipConfig lis = PipConfig.CreateLisVerticalPreset(SelectedPipSourceOption?.SourceId);
        ApplyPipConfigToUi(lis);
        PushPipConfigToEngine(markDirty: true);
        SetStatus(LocalizationService.Instance.Get("Main_Status_PipLisPreset"));
    }

    [RelayCommand]
    private void ResetPipCrop()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipCrop"), isWarning: true);
            return;
        }

        _suppressPipCallbacks = true;
        try
        {
            PipCropLeftPercent = 0.0;
            PipCropRightPercent = 0.0;
            PipCropTopPercent = 0.0;
            PipCropBottomPercent = 0.0;
        }
        finally
        {
            _suppressPipCallbacks = false;
        }

        PushPipConfigToEngine(markDirty: true);
        SetStatus(LocalizationService.Instance.Get("Main_Status_PipCropReset"));
    }

    [RelayCommand]
    private void SetPipBorderThickness(string? pxText)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipBorder"), isWarning: true);
            return;
        }

        if (int.TryParse(pxText, out int px))
        {
            int clamped = Math.Clamp(px, 0, 4);
            if (PipBorderThicknessPx != clamped)
            {
                PipBorderThicknessPx = clamped;
                PushPipConfigToEngine(markDirty: true);
            }
        }
    }

    [RelayCommand]
    private void SetPipFadeDuration(string? msText)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipFade"), isWarning: true);
            return;
        }

        if (int.TryParse(msText, out int ms) && ms is 200 or 300 or 500)
        {
            if (PipFadeDurationMs != ms)
            {
                PipFadeDurationMs = ms;
                PushPipConfigToEngine(markDirty: true);
            }
        }
    }

    private PipConfig BuildCurrentPipConfig() => new PipConfig(
        SourceId: SelectedPipSourceOption?.SourceId,
        CornerPreset: PipCornerPreset,
        PosX: PipPosX,
        PosY: PipPosY,
        ScalePercent: PipScalePercent,
        CropLeft: Math.Round(PipCropLeftPercent / 100.0, 4),
        CropRight: Math.Round(PipCropRightPercent / 100.0, 4),
        CropTop: Math.Round(PipCropTopPercent / 100.0, 4),
        CropBottom: Math.Round(PipCropBottomPercent / 100.0, 4),
        BorderThicknessPx: PipBorderThicknessPx,
        BorderColorHex: PipBorderColorHex,
        MarginPercent: PipMarginPercent,
        FadeDurationMs: PipFadeDurationMs).Normalize();

    private void PushPipConfigToEngine(bool markDirty)
    {
        PipConfig cfg = BuildCurrentPipConfig();
        _switcherEngine.UpdatePipConfig(cfg);

        if (markDirty)
        {
            MarkDirty();
            if (IsPipOnAir)
            {
                NotifyManualConsoleOverride();
            }
        }
    }

    private void ApplyPipConfigToUi(PipConfig config)
    {
        PipConfig norm = config.Normalize();
        _suppressPipCallbacks = true;
        try
        {
            PipCornerPreset = norm.CornerPreset;
            PipPosX = norm.PosX;
            PipPosY = norm.PosY;
            PipScalePercent = norm.ScalePercent;
            PipCropLeftPercent = Math.Round(norm.CropLeft * 100.0, 1);
            PipCropRightPercent = Math.Round(norm.CropRight * 100.0, 1);
            PipCropTopPercent = Math.Round(norm.CropTop * 100.0, 1);
            PipCropBottomPercent = Math.Round(norm.CropBottom * 100.0, 1);
            PipBorderThicknessPx = norm.BorderThicknessPx;
            PipBorderColorHex = norm.BorderColorHex;
            PipMarginPercent = norm.MarginPercent;
            PipFadeDurationMs = norm.FadeDurationMs;

            SelectedPipSourceOption = !string.IsNullOrWhiteSpace(norm.SourceId)
                ? PipSourceOptions.FirstOrDefault(o => string.Equals(o.SourceId, norm.SourceId, StringComparison.Ordinal))
                  ?? PipSourceOptions.FirstOrDefault()
                : PipSourceOptions.FirstOrDefault();
        }
        finally
        {
            _suppressPipCallbacks = false;
        }

        CueDock?.SyncSourcesAndPresets(Sources, DskPresets);
    }

    private void ResetPipToDefaults()
    {
        _switcherEngine.SetPipOnAir(false);
        ApplyPipConfigToUi(PipConfig.Default);
        PushPipConfigToEngine(markDirty: false);
    }

    private void ApplyPipConfigFromProject(PipConfig? projectPip)
    {
        _switcherEngine.SetPipOnAir(false);
        if (projectPip is null)
        {
            ApplyPipConfigToUi(PipConfig.Default);
            PushPipConfigToEngine(markDirty: false);
            return;
        }

        PipConfig norm = projectPip.Normalize();
        bool exists = !string.IsNullOrWhiteSpace(norm.SourceId) &&
                      Sources.Any(s => string.Equals(s.Source.Id, norm.SourceId, StringComparison.Ordinal));
        if (!exists)
        {
            norm = norm with { SourceId = null };
        }

        ApplyPipConfigToUi(norm);
        PushPipConfigToEngine(markDirty: false);
    }

    private void RebuildPipSourceOptions()
    {
        string? currentId = SelectedPipSourceOption?.SourceId ?? _switcherEngine.CurrentPipState.Config.SourceId;
        _suppressPipCallbacks = true;
        try
        {
            PipSourceOptions.Clear();
            PipSourceOptions.Add(PipSourceOption.None);
            foreach (var tile in Sources)
            {
                string label = $"{tile.SlotIndexLabel} {tile.Name} [{tile.Source.ShortTag}]";
                PipSourceOptions.Add(new PipSourceOption(tile.Source.Id, label));
            }

            SelectedPipSourceOption = !string.IsNullOrWhiteSpace(currentId)
                ? PipSourceOptions.FirstOrDefault(o => string.Equals(o.SourceId, currentId, StringComparison.Ordinal))
                  ?? PipSourceOptions[0]
                : PipSourceOptions[0];
        }
        finally
        {
            _suppressPipCallbacks = false;
        }

        CueDock?.SyncSourcesAndPresets(Sources, DskPresets);
    }

    [RelayCommand]
    private void SetDskOverlayKind(string kindKey)
    {
        DskOverlayKind kind = kindKey switch
        {
            "NoticeBanner" => DskOverlayKind.NoticeBanner,
            "EventLogo" => DskOverlayKind.EventLogo,
            _ => DskOverlayKind.LowerThird
        };

        if (DskActiveKind != kind)
        {
            DskActiveKind = kind;
            PushDskStateToEngine(markDirty: true);
        }
    }

    [RelayCommand]
    private void SetDskFadeDuration(string durationMsText)
    {
        if (int.TryParse(durationMsText, out int ms) && ms is 200 or 350 or 600)
        {
            if (DskFadeDurationMs != ms)
            {
                DskFadeDurationMs = ms;
                _switcherEngine.SetDskFadeDuration(ms);
                MarkDirty();
            }

            SetStatus(LocalizationService.Instance.Format("Main_Status_DskFadeSet", ms));
        }
    }

    [RelayCommand]
    private void SetDskPosition(string posKey)
    {
        DskLowerThirdPosition pos = posKey switch
        {
            "Center" => DskLowerThirdPosition.BottomCenter,
            "Right" => DskLowerThirdPosition.BottomRight,
            _ => DskLowerThirdPosition.BottomLeft
        };

        if (DskPosition != pos)
        {
            DskPosition = pos;
            PushDskStateToEngine(markDirty: true);
        }
    }

    [RelayCommand]
    private void SetDskAccentColor(string hex)
    {
        if (!string.IsNullOrWhiteSpace(hex) && !string.Equals(DskAccentColorHex, hex, StringComparison.OrdinalIgnoreCase))
        {
            DskAccentColorHex = hex;
            PushDskStateToEngine(markDirty: true);
        }
    }

    [RelayCommand]
    private void SetDskLogoCorner(string cornerKey)
    {
        DskLogoCorner corner = cornerKey switch
        {
            "TopLeft" => DskLogoCorner.TopLeft,
            "BottomRight" => DskLogoCorner.BottomRight,
            "BottomLeft" => DskLogoCorner.BottomLeft,
            _ => DskLogoCorner.TopRight
        };

        if (DskLogoCorner != corner)
        {
            DskLogoCorner = corner;
            PushDskStateToEngine(markDirty: true);
        }
    }

    [RelayCommand]
    private void RequestPickDskLogo() => PickDskLogoRequested?.Invoke();

    [RelayCommand]
    private void UseOfficialDskLogo()
    {
        DskLogoUseOfficialBrand = true;
        DskLogoImagePath = null;
        _switcherEngine.SetDskLogoImage(null, out _);
        PushDskStateToEngine(markDirty: true);
        SetStatus(LocalizationService.Instance.Get("Main_Status_DskOfficialLogoSet"));
    }

    [RelayCommand]
    private void ClearDskLogo()
    {
        DskLogoUseOfficialBrand = false;
        DskLogoImagePath = null;
        _switcherEngine.SetDskLogoImage(null, out _);
        PushDskStateToEngine(markDirty: true);
        SetStatus(LocalizationService.Instance.Get("Main_Status_DskLogoRemoved"));
    }

    public void SetDskLogoFromFile(string filePath)
    {
        if (!_switcherEngine.SetDskLogoImage(filePath, out string? error))
        {
            SetStatus(error ?? LocalizationService.Instance.Get("Main_Status_DskLogoLoadError"), isWarning: true);
            return;
        }

        DskLogoUseOfficialBrand = false;
        DskLogoImagePath = filePath;
        PushDskStateToEngine(markDirty: true);
        SetStatus(LocalizationService.Instance.Format("Main_Status_DskLogoLoaded", Path.GetFileName(filePath)));
    }

    public void ApplyGraphicsSettings(int dskFadeDurationMs, int pipFadeDurationMs, int pipBorderThicknessPx)
    {
        if (IsSafeLocked)
        {
            return;
        }

        int clampedDsk = dskFadeDurationMs is 200 or 350 or 600 ? dskFadeDurationMs : 350;
        if (DskFadeDurationMs != clampedDsk)
        {
            DskFadeDurationMs = clampedDsk;
            _switcherEngine.SetDskFadeDuration(clampedDsk);
            MarkDirty();
        }

        int clampedPipFade = pipFadeDurationMs is 200 or 300 or 500 ? pipFadeDurationMs : 300;
        int clampedPipBorder = Math.Clamp(pipBorderThicknessPx, 0, 4);
        bool pipChanged = PipFadeDurationMs != clampedPipFade || PipBorderThicknessPx != clampedPipBorder;
        if (pipChanged)
        {
            _suppressPipCallbacks = true;
            try
            {
                PipFadeDurationMs = clampedPipFade;
                PipBorderThicknessPx = clampedPipBorder;
            }
            finally
            {
                _suppressPipCallbacks = false;
            }

            PushPipConfigToEngine(markDirty: true);
        }
    }

    public AppSettings GetCurrentAppSettings() => _appSettings.Clone().Normalize();

    public bool ApplyAppSettings(AppSettings updated, bool applyDefaultAudioDevicesNow = false)
    {
        ArgumentNullException.ThrowIfNull(updated);

        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_EditSettings"), isWarning: true);
            return false;
        }

        AppSettings normalized = updated.Clone().Normalize();
        // Preserva gli ID degli avvisi già chiusi qualora il chiamante abbia passato una lista vuota non intenzionale
        if (normalized.DismissedNoticeIds.Count == 0 && _appSettings.DismissedNoticeIds.Count > 0)
        {
            normalized.DismissedNoticeIds = new List<string>(_appSettings.DismissedNoticeIds);
            normalized.Normalize();
        }
        _appSettings = normalized;
        _settingsService.EnqueueSave(normalized);
        LocalizationService.Instance.SetLanguage(normalized.UiLanguage);
        OnPropertyChanged(nameof(CheckUpdatesOnStartup));
        OnPropertyChanged(nameof(IncludeBetaUpdates));

        // Video: frequenza 50/60 Hz applicata subito a caldo senza ricreare la device GPU
        _switcherEngine.SetTargetFps(normalized.Video.TargetFps);

        // Monitor Output Preferito: aggiorna subito la selezione attiva se disponibile
        if (AvailableMonitors.Count > 0)
        {
            MonitorInfo? preferred = FindPreferredMonitorFromSettings(AvailableMonitors) ?? AvailableMonitors[0];
            if (preferred is not null && (SelectedMonitor is null || !AreSamePhysicalMonitor(SelectedMonitor, preferred)))
            {
                _suppressMonitorDirty = true;
                try
                {
                    SelectedMonitor = preferred;
                }
                finally
                {
                    _suppressMonitorDirty = false;
                }
            }
        }

        // Audio: soglia Limiter Master applicata subito a caldo
        _audioEngine.SetLimiterCeilingDb(normalized.Audio.LimiterCeilingDb);
        OnPropertyChanged(nameof(LimiterTooltipText));

        if (applyDefaultAudioDevicesNow)
        {
            _ = ApplyDefaultAudioDevicesFromSettingsAsync();
        }

        // KH Timer: URL server (mai PIN/cookie!) + overlay Program
        KhTimerServerUrl = normalized.KhTimer.ServerUrl;
        if (ShowKhTimerOnProgram != normalized.KhTimer.ShowOverlayOnProgram)
        {
            ShowKhTimerOnProgram = normalized.KhTimer.ShowOverlayOnProgram;
            PushDskStateToEngine(markDirty: false);
        }

        // Web-Remote & Tally Light: aggiorna opzioni live e avvia/arresta server se necessario
        bool prevWebRemoteEnabled = WebRemoteEnabled;
        int prevWebRemotePort = WebRemotePort;
        WebRemoteEnabled = normalized.WebRemote.Enabled;
        WebRemotePort = normalized.WebRemote.Port;
        WebRemoteAllowCommands = normalized.WebRemote.AllowRemoteCommands;
        WebRemoteIncludePipInTally = normalized.WebRemote.IncludePipInTally;
        PushWebRemoteSnapshot();
        NotifyWebRemoteComputedProperties();

        if (normalized.WebRemote.Enabled != IsWebRemoteRunning ||
            (normalized.WebRemote.Enabled && normalized.WebRemote.Port != prevWebRemotePort))
        {
            _ = SetWebRemoteEnabledAsync(normalized.WebRemote.Enabled);
        }
        else if (!normalized.WebRemote.Enabled && prevWebRemoteEnabled && IsWebRemoteRunning)
        {
            _ = SetWebRemoteEnabledAsync(false);
        }

        // Monitor di Palco: aggiorna subito layout/orologio ed eventuale spostamento monitor
        UpdateStageClockText();
        NotifyStageMonitorComputedProperties();
        if (IsStageMonitorLive)
        {
            MonitorInfo? nextStage = ResolveTargetStageMonitor(out string? stageResolveError);
            if (nextStage is null)
            {
                _activeStageMonitor = null;
                SetStageMonitorLiveWithoutEvent(false);
                StageMonitorLiveStateChanged?.Invoke(false, null);
                if (!string.IsNullOrWhiteSpace(stageResolveError))
                {
                    SetStatus(stageResolveError, isWarning: true);
                }
            }
            else if (IsOutputLive && _activeLiveMonitor is not null && AreSamePhysicalMonitor(nextStage, _activeLiveMonitor))
            {
                SetStatus(
                    LocalizationService.Instance.Format("Main_Status_StageConflictKept", nextStage.Index),
                    isWarning: true);
            }
            else if (_activeStageMonitor is null || !AreSamePhysicalMonitor(nextStage, _activeStageMonitor))
            {
                _activeStageMonitor = nextStage;
                StageMonitorLiveStateChanged?.Invoke(true, nextStage);
                _logger.Info("StageMonitor", $"Monitor di Palco spostato su Display {nextStage.Index} ({nextStage.DeviceName} {nextStage.ResolutionText})");
            }
        }

        // Offline Live Captions: applica subito stabilizer/layer GPU e riavvia in background solo se cambiano parametri worker
        CaptionsSettings effectiveCaptions = _captionPipeline.UpdateLiveConfiguration(
            normalized.Captions,
            _projectCaptionsOverrides,
            out bool captionsRestartRequired);
        _switcherEngine.SetCaptionOverlay(_captionPipeline.CurrentState, effectiveCaptions);
        PushActiveVideoCaptionTargets(force: true);
        NotifyCaptionsComputedProperties();
        if (captionsRestartRequired)
        {
            TriggerCaptionPipelineRestartInBackground();
        }

        bool canvasRestartRequired = !string.Equals(
            normalized.Video.CanvasPreset,
            _startupCanvasPreset,
            StringComparison.OrdinalIgnoreCase);

        UpdateTelemetryText();
        string limText = normalized.Audio.LimiterCeilingDb.ToString("0.0", CultureInfo.InvariantCulture);
        SetStatus(
            canvasRestartRequired
                ? LocalizationService.Instance.Format("Main_Status_SettingsSavedRestart", normalized.Video.TargetFps, limText, normalized.Video.CanvasPreset)
                : LocalizationService.Instance.Format("Main_Status_SettingsSaved", normalized.Video.TargetFps, limText));

        return canvasRestartRequired;
    }

    public KhTimerState GetKhTimerState() => _khTimerConnector.CurrentState;
    public KhTimerProgramSnapshot GetKhTimerProgram() => _khTimerConnector.CurrentProgram;

    public async Task<KhTimerConnectResult> ConnectKhTimerAsync(string serverUrlOrPairUrl, string? pin)
    {
        if (IsSafeLocked)
        {
            string lockedMsg = LocalizationService.Instance.Get("SafeLock_KhTimerConnect");
            SetStatus(lockedMsg, isWarning: true);
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, lockedMsg, null);
        }

        IsKhTimerConnecting = true;
        OnPropertyChanged(nameof(CanConnectKhTimer));
        OnPropertyChanged(nameof(CanDisconnectKhTimer));

        try
        {
            KhTimerConnectResult result = await _khTimerConnector.ConnectAsync(serverUrlOrPairUrl, pin);

            // Salva su settings.json SOLO l'URL base normalizzato (MAI il PIN e MAI il token QR ?t=...)
            if (!string.IsNullOrWhiteSpace(result.NormalizedServerUrl))
            {
                KhTimerServerUrl = result.NormalizedServerUrl;
                if (!string.Equals(_appSettings.KhTimer.ServerUrl, result.NormalizedServerUrl, StringComparison.OrdinalIgnoreCase))
                {
                    _appSettings.KhTimer.ServerUrl = result.NormalizedServerUrl;
                    SaveAppSettingsSilently("KhTimer.ServerUrl");
                }
            }

            SetStatus(
                result.Success
                    ? LocalizationService.Instance.Format("Main_Status_KhTimerConnected", result.NormalizedServerUrl ?? string.Empty)
                    : $"KH Timer: {result.Message}",
                isWarning: !result.Success);

            return result;
        }
        finally
        {
            IsKhTimerConnecting = false;
            OnPropertyChanged(nameof(CanConnectKhTimer));
            OnPropertyChanged(nameof(CanDisconnectKhTimer));
        }
    }

    public async Task DisconnectKhTimerAsync()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_KhTimerDisconnect"), isWarning: true);
            return;
        }

        await _khTimerConnector.DisconnectAsync();
        SetStatus(LocalizationService.Instance.Get("Main_Status_KhTimerDisconnected"));
    }

    public void SetShowKhTimerOnProgram(bool enabled)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_KhTimerOverlay"), isWarning: true);
            return;
        }

        if (ShowKhTimerOnProgram != enabled)
        {
            ShowKhTimerOnProgram = enabled;
            PushDskStateToEngine(markDirty: false);
        }

        if (_appSettings.KhTimer.ShowOverlayOnProgram != enabled)
        {
            _appSettings.KhTimer.ShowOverlayOnProgram = enabled;
            SaveAppSettingsSilently("KhTimer.ShowOverlayOnProgram");
        }

        SetStatus(enabled
            ? LocalizationService.Instance.Get("Main_Status_KhTimerOverlayOn")
            : LocalizationService.Instance.Get("Main_Status_KhTimerOverlayOff"));
    }

    [RelayCommand]
    private void RefreshMonitors()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_MonitorRefresh"), isWarning: true);
            return;
        }

        MonitorRefreshRequested?.Invoke();
    }

    [RelayCommand]
    private async Task RefreshAudioDevicesAsync()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_AudioDevices"), isWarning: true);
            return;
        }

        await PopulateAudioDevicesAsync(announceStatus: true);
    }

    public Task RefreshAudioDevicesInBackgroundAsync(CancellationToken ct = default) =>
        PopulateAudioDevicesAsync(announceStatus: false, ct);

    [RelayCommand]
    private void RequestAddImage()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceAdd"), isWarning: true);
            return;
        }

        AddImageFileRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestAddVideo()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceAdd"), isWarning: true);
            return;
        }

        AddVideoFileRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestAddAudio()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_AudioAdd"), isWarning: true);
            return;
        }

        AddAudioFilesRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestAddWindowCapture()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceAdd"), isWarning: true);
            return;
        }

        AddWindowCaptureRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestAddCamera()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceAdd"), isWarning: true);
            return;
        }

        AddCameraRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestNewProject()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_NewProject"), isWarning: true);
            return;
        }

        NewProjectRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestOpenProject()
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_OpenProject"), isWarning: true);
            return;
        }

        OpenProjectRequested?.Invoke();
    }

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
        SetStatus(LocalizationService.Instance.Format("Main_Status_WgcReconnecting", WindowCaptureName));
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
                CueDock.RefreshAllSourceAvailability();
                SetStatus(LocalizationService.Instance.Format("Main_Status_WgcReconnected", result.Source.Name));
            }
            else
            {
                SetStatus(result.ErrorMessage ?? LocalizationService.Instance.Format("Main_Status_WgcNotOpenYet", WindowCaptureName), isWarning: true);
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
        SetStatus(LocalizationService.Instance.Format("Main_Status_CameraReconnecting", CameraBarName));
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
                CueDock.RefreshAllSourceAvailability();
                SetStatus(LocalizationService.Instance.Format("Main_Status_CameraReconnected", CameraBarName, CameraBarResolutionText));
            }
            else
            {
                SetStatus(result.ErrorMessage ?? LocalizationService.Instance.Format("Main_Status_CameraReconnectFailed", CameraBarName), isWarning: true);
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
        bool wasTransitioning = _switcherEngine.IsTransitioning;
        _switcherEngine.Cut();
        SyncSwitcherState();
        UpdateMediaTransportState();
        NotifyManualConsoleOverride();
        StatusMessage = wasTransitioning
            ? LocalizationService.Instance.Format("Main_Status_CutCompletedFade", ProgramSource?.Name ?? string.Empty)
            : LocalizationService.Instance.Format("Main_Status_Cut", ProgramSource?.Name ?? string.Empty);
    }

    private bool CanFade() => !IsTransitioning;

    [RelayCommand(CanExecute = nameof(CanFade))]
    private void Fade()
    {
        if (IsTransitioning || _switcherEngine.IsTransitioning)
        {
            return;
        }

        var preview = _switcherEngine.PreviewSource;
        var program = _switcherEngine.ProgramSource;
        if (preview is null || (program is not null && preview.Id == program.Id))
        {
            return;
        }

        string targetName = preview.Name;
        _switcherEngine.StartFade(FadeDurationMs);
        SyncSwitcherState();
        UpdateMediaTransportState();
        if (IsTransitioning)
        {
            NotifyManualConsoleOverride();
            StatusMessage = LocalizationService.Instance.Format("Main_Status_Fade", FadeDurationMs, targetName);
        }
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

            SetStatus(LocalizationService.Instance.Format("Main_Status_FadeDurationSet", ms));
        }
    }

    [RelayCommand]
    private void ToggleFtb()
    {
        _switcherEngine.ToggleFadeToBlack();
        _ftbBlinkAccumulator = 0.0;
        IsFtbBlinkLit = _switcherEngine.IsFadeToBlack;
        SyncSwitcherState();
        NotifyManualConsoleOverride();
        StatusMessage = IsFadeToBlack
            ? LocalizationService.Instance.Get("Main_Status_FtbOn")
            : LocalizationService.Instance.Get("Main_Status_FtbOff");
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
        if (IsTransitioning || _switcherEngine.IsTransitioning)
        {
            return;
        }

        _switcherEngine.SetPreview(source);
        SyncSwitcherState();
        UpdateMediaTransportState();
        StatusMessage = LocalizationService.Instance.Format("Main_Status_PreviewSet", source.Name);
    }

    private void RemoveUserSource(SourceTileViewModel tile)
    {
        if (IsSafeLocked)
        {
            SetStatus(LocalizationService.Instance.Get("SafeLock_SourceRemove"), isWarning: true);
            return;
        }

        if (!tile.IsRemovable)
        {
            return;
        }

        bool wasOnAir = ProgramSource?.Id == tile.Source.Id;
        if (_switcherEngine.RemoveSource(tile.Source.Id))
        {
            Sources.Remove(tile);
            tile.Dispose();
            RenumberDeckSlots();
            SyncSwitcherState();
            UpdateMediaTransportState();
            NotifyDeckManagementStates();
            RebuildPipSourceOptions();
            MarkDirty();
            SetStatus(
                wasOnAir
                    ? LocalizationService.Instance.Format("Main_Status_SourceRemovedSafe", tile.Name)
                    : LocalizationService.Instance.Format("Main_Status_SourceRemoved", tile.Name),
                isWarning: wasOnAir);
        }
    }

    partial void OnSelectedMonitorChanged(MonitorInfo? value)
    {
        OnPropertyChanged(nameof(TargetOutputResolution));
        OnPropertyChanged(nameof(OutputLiveTooltipText));

        if (!_suppressMonitorDirty && value is not null)
        {
            MarkDirty();
        }

        if (IsOutputLive && !_suppressOutputEvent)
        {
            if (value is not null &&
                IsStageMonitorLive &&
                _activeStageMonitor is not null &&
                AreSamePhysicalMonitor(value, _activeStageMonitor))
            {
                SetStatus(
                    LocalizationService.Instance.Format("Main_Status_OutputConflictStage", value.Index),
                    isWarning: true);
                return;
            }

            _activeLiveMonitor = value;
            OutputLiveStateChanged?.Invoke(true, value);
            if (value is not null)
            {
                _logger.Info("Output", $"Output LIVE spostato su Display {value.Index} ({value.DeviceName} {value.ResolutionText})");
                SetStatus(LocalizationService.Instance.Format("Main_Status_OutputMoved", value.Index, value.ResolutionText));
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

        if (IsSafeLocked)
        {
            SetOutputLiveWithoutEvent(!value);
            SetStatus(LocalizationService.Instance.Get("SafeLock_OutputLive"), isWarning: true);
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
            SetStatus(LocalizationService.Instance.Get("Main_Status_OutputNoMonitor"), isWarning: true);
            return;
        }

        if (value &&
            SelectedMonitor is not null &&
            IsStageMonitorLive &&
            _activeStageMonitor is not null &&
            AreSamePhysicalMonitor(SelectedMonitor, _activeStageMonitor))
        {
            SetOutputLiveWithoutEvent(false);
            SetStatus(
                LocalizationService.Instance.Format("Main_Status_OutputConflictStage", SelectedMonitor.Index),
                isWarning: true);
            return;
        }

        _activeLiveMonitor = value ? SelectedMonitor : null;
        OutputLiveStateChanged?.Invoke(value, SelectedMonitor);

        if (value && SelectedMonitor is not null)
        {
            _logger.Info("Output", $"OUTPUT LIVE ATTIVO su Display {SelectedMonitor.Index} ({SelectedMonitor.DeviceName} {SelectedMonitor.ResolutionText})");
            SetStatus(LocalizationService.Instance.Format("Main_Status_OutputActive", SelectedMonitor.Index, SelectedMonitor.ResolutionText));
        }
        else
        {
            _logger.Info("Output", "Output LIVE disattivato dall'operatore");
            SetStatus(LocalizationService.Instance.Get("Main_Status_OutputStopped"));
        }
    }

    partial void OnIsStageMonitorWaitingReconnectChanged(bool value)
    {
        OnPropertyChanged(nameof(StageMonitorButtonLabel));
    }

    partial void OnIsStageMonitorLiveChanged(bool value)
    {
        OnPropertyChanged(nameof(StageMonitorButtonLabel));

        if (_suppressStageEvent)
        {
            return;
        }

        if (IsSafeLocked)
        {
            SetStageMonitorLiveWithoutEvent(!value);
            SetStatus(LocalizationService.Instance.Get("SafeLock_StageMonitor"), isWarning: true);
            return;
        }

        if (IsStageMonitorWaitingReconnect)
        {
            _disconnectedStageMonitor = null;
            IsStageMonitorWaitingReconnect = false;
        }

        if (!value)
        {
            _activeStageMonitor = null;
            StageMonitorLiveStateChanged?.Invoke(false, null);
            _logger.Info("StageMonitor", "Monitor di Palco disattivato dall'operatore");
            SetStatus(LocalizationService.Instance.Get("Main_Status_StageStopped"));
            return;
        }

        MonitorInfo? targetMonitor = ResolveTargetStageMonitor(out string? errorMessage);
        if (targetMonitor is null)
        {
            SetStageMonitorLiveWithoutEvent(false);
            SetStatus(errorMessage ?? LocalizationService.Instance.Get("Main_Status_StageNoMonitor"), isWarning: true);
            return;
        }

        if (IsOutputLive && _activeLiveMonitor is not null && AreSamePhysicalMonitor(targetMonitor, _activeLiveMonitor))
        {
            SetStageMonitorLiveWithoutEvent(false);
            SetStatus(
                LocalizationService.Instance.Format("Main_Status_StageConflictLive", targetMonitor.Index),
                isWarning: true);
            return;
        }

        _activeStageMonitor = targetMonitor;
        UpdateStageClockText();
        NotifyStageMonitorComputedProperties();
        StageMonitorLiveStateChanged?.Invoke(true, targetMonitor);
        _logger.Info("StageMonitor", $"MONITOR DI PALCO ATTIVO su Display {targetMonitor.Index} ({targetMonitor.DeviceName} {targetMonitor.ResolutionText})");
        SetStatus(LocalizationService.Instance.Format("Main_Status_StageActive", targetMonitor.Index, targetMonitor.ResolutionText));
    }

    private MonitorInfo? ResolveTargetStageMonitor(out string? errorMessage)
    {
        errorMessage = null;
        if (AvailableMonitors.Count == 0)
        {
            errorMessage = LocalizationService.Instance.Get("Main_Status_NoPhysicalMonitors");
            return null;
        }

        string? preferredName = _appSettings.StageMonitor.PreferredMonitorName;
        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            MonitorInfo? matched = AvailableMonitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, preferredName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }

            errorMessage = LocalizationService.Instance.Format("Main_Status_StagePreferredDisconnected", preferredName);
            return null;
        }

        // Modalità Automatico: scegli un monitor libero diverso da OUTPUT LIVE (preferendo un secondario)
        MonitorInfo? liveRef = _activeLiveMonitor ?? SelectedMonitor;
        if (liveRef is not null)
        {
            MonitorInfo? freeSecondary = AvailableMonitors.FirstOrDefault(m =>
                !m.IsPrimary && !AreSamePhysicalMonitor(m, liveRef));
            if (freeSecondary is not null)
            {
                return freeSecondary;
            }

            MonitorInfo? anyFree = AvailableMonitors.FirstOrDefault(m =>
                !AreSamePhysicalMonitor(m, liveRef));
            if (anyFree is not null)
            {
                return anyFree;
            }
        }

        return AvailableMonitors.FirstOrDefault(m => !m.IsPrimary) ?? AvailableMonitors[0];
    }

    private static bool AreSamePhysicalMonitor(MonitorInfo a, MonitorInfo b)
    {
        if (a.X == b.X && a.Y == b.Y && a.Width == b.Width && a.Height == b.Height)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(a.DeviceName) &&
               string.Equals(a.DeviceName, b.DeviceName, StringComparison.OrdinalIgnoreCase) &&
               a.Index == b.Index;
    }

    private void HandleStageMonitorDisconnected(MonitorInfo lostMonitor, string warningMessage)
    {
        _disconnectedStageMonitor = lostMonitor;
        _activeStageMonitor = null;
        IsStageMonitorWaitingReconnect = true;
        SetStageMonitorLiveWithoutEvent(false);
        StageMonitorLiveStateChanged?.Invoke(false, null);
        _logger.Warn("Watchdog", $"Monitor PALCO scollegato ({lostMonitor.DeviceName} {lostMonitor.ResolutionText}) — finestra chiusa in sicurezza");
        SetStatus(warningMessage, isWarning: true);
    }

    private void SetStageMonitorLiveWithoutEvent(bool value)
    {
        _suppressStageEvent = true;
        try
        {
            IsStageMonitorLive = value;
        }
        finally
        {
            _suppressStageEvent = false;
        }
    }

    public void SetStageMonitorWindowVisible(bool isVisible)
    {
        _isStageMonitorWindowVisible = isVisible;

        if (isVisible)
        {
            Volatile.Write(ref _lastStagePreviewTickMs, 0);
            if (StageShowProgramPreview && _lastProgramFrameSeq > 0)
            {
                Volatile.Write(ref _lastStagePreviewTickMs, Environment.TickCount64);
                StageProgramFrameVersion = _lastProgramFrameSeq;
            }
        }
    }

    private void NotifyStageMonitorComputedProperties(bool forceAll = false)
    {
        string buttonLabel = StageMonitorButtonLabel;
        string tooltipText = StageMonitorTooltipText;
        bool showClock = StageMonitorShowClock;
        bool showKhTimer = StageMonitorShowKhTimer;
        bool showProgramPreview = StageMonitorShowProgramPreview;
        bool showPartTitleSetting = StageMonitorShowPartTitle;
        bool showTimerHero = StageShowTimerHero;
        bool showTopClock = StageShowTopClock;
        bool showHeroClock = StageShowHeroClock;
        bool showLeftColumn = StageShowLeftColumn;
        bool showPartTitle = StageShowPartTitle;
        bool hasScheduleBadge = StageHasScheduleBadge;
        bool showTopStrip = StageShowTopStrip;
        string programBadgeText = StageProgramBadgeText;

        bool notifyAll = forceAll || !_stageComputedCacheInitialized;
        _stageComputedCacheInitialized = true;

        if (notifyAll || !string.Equals(_cachedStageButtonLabel, buttonLabel, StringComparison.Ordinal))
        {
            _cachedStageButtonLabel = buttonLabel;
            OnPropertyChanged(nameof(StageMonitorButtonLabel));
        }

        if (notifyAll || !string.Equals(_cachedStageTooltipText, tooltipText, StringComparison.Ordinal))
        {
            _cachedStageTooltipText = tooltipText;
            OnPropertyChanged(nameof(StageMonitorTooltipText));
        }

        if (notifyAll || _cachedStageShowClock != showClock)
        {
            _cachedStageShowClock = showClock;
            OnPropertyChanged(nameof(StageMonitorShowClock));
        }

        if (notifyAll || _cachedStageShowKhTimer != showKhTimer)
        {
            _cachedStageShowKhTimer = showKhTimer;
            OnPropertyChanged(nameof(StageMonitorShowKhTimer));
        }

        bool programPreviewBecameVisible = !_cachedStageShowProgramPreview && showProgramPreview;
        if (notifyAll || _cachedStageShowProgramPreview != showProgramPreview)
        {
            _cachedStageShowProgramPreview = showProgramPreview;
            OnPropertyChanged(nameof(StageMonitorShowProgramPreview));
            OnPropertyChanged(nameof(StageShowProgramPreview));
        }

        if (notifyAll || _cachedStageShowPartTitleSetting != showPartTitleSetting)
        {
            _cachedStageShowPartTitleSetting = showPartTitleSetting;
            OnPropertyChanged(nameof(StageMonitorShowPartTitle));
        }

        if (notifyAll || _cachedStageShowTimerHero != showTimerHero)
        {
            _cachedStageShowTimerHero = showTimerHero;
            OnPropertyChanged(nameof(StageShowTimerHero));
        }

        if (notifyAll || _cachedStageShowTopClock != showTopClock)
        {
            _cachedStageShowTopClock = showTopClock;
            OnPropertyChanged(nameof(StageShowTopClock));
        }

        if (notifyAll || _cachedStageShowHeroClock != showHeroClock)
        {
            _cachedStageShowHeroClock = showHeroClock;
            OnPropertyChanged(nameof(StageShowHeroClock));
        }

        if (notifyAll || _cachedStageShowLeftColumn != showLeftColumn)
        {
            _cachedStageShowLeftColumn = showLeftColumn;
            OnPropertyChanged(nameof(StageShowLeftColumn));
        }

        if (notifyAll || _cachedStageShowPartTitle != showPartTitle)
        {
            _cachedStageShowPartTitle = showPartTitle;
            OnPropertyChanged(nameof(StageShowPartTitle));
        }

        if (notifyAll || _cachedStageHasScheduleBadge != hasScheduleBadge)
        {
            _cachedStageHasScheduleBadge = hasScheduleBadge;
            OnPropertyChanged(nameof(StageHasScheduleBadge));
        }

        if (notifyAll || _cachedStageShowTopStrip != showTopStrip)
        {
            _cachedStageShowTopStrip = showTopStrip;
            OnPropertyChanged(nameof(StageShowTopStrip));
        }

        if (notifyAll || !string.Equals(_cachedStageProgramBadgeText, programBadgeText, StringComparison.Ordinal))
        {
            _cachedStageProgramBadgeText = programBadgeText;
            OnPropertyChanged(nameof(StageProgramBadgeText));
        }

        if (programPreviewBecameVisible && _isStageMonitorWindowVisible && _lastProgramFrameSeq > 0)
        {
            Volatile.Write(ref _lastStagePreviewTickMs, Environment.TickCount64);
            StageProgramFrameVersion = _lastProgramFrameSeq;
        }
    }

    private void UpdateStageClockText(DateTime? nowOverride = null)
    {
        DateTime now = nowOverride ?? DateTime.Now;
        string format = _appSettings.StageMonitor.ClockFormat24h ? "HH:mm:ss" : "hh:mm:ss tt";
        string formatted = now.ToString(format, CultureInfo.InvariantCulture);
        if (!string.Equals(formatted, StageClockText, StringComparison.Ordinal))
        {
            StageClockText = formatted;
        }
    }

    partial void OnSelectedMasterAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        _ = SwitchMasterAudioDeviceAsync(value);
    }

    partial void OnSelectedCueAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        _ = SwitchCueAudioDeviceAsync(value);
    }

    private async Task SwitchMasterAudioDeviceAsync(AudioDeviceInfo target)
    {
        bool ok = await _audioEngine.SetMasterOutputDeviceAsync(target.Id);
        if (_disposed || !ok)
        {
            return;
        }

        if (SelectedMasterAudioDevice?.Id != target.Id)
        {
            return;
        }

        MarkDirty();
        SetStatus(target.IsDisabled
            ? LocalizationService.Instance.Get("Main_Status_PgmAudioDisabled")
            : LocalizationService.Instance.Format("Main_Status_PgmAudioSet", target.Name, target.SampleRate));
    }

    private async Task SwitchCueAudioDeviceAsync(AudioDeviceInfo target)
    {
        bool ok = await _audioEngine.SetCueOutputDeviceAsync(target.Id);
        if (_disposed || !ok)
        {
            return;
        }

        if (SelectedCueAudioDevice?.Id != target.Id)
        {
            return;
        }

        MarkDirty();
        SetStatus(target.IsDisabled
            ? LocalizationService.Instance.Get("Main_Status_CueAudioDisabled")
            : LocalizationService.Instance.Format("Main_Status_CueAudioSet", target.Name));
    }

    partial void OnIsTestToneEnabledChanged(bool value)
    {
        if (IsSafeLocked && value)
        {
            IsTestToneEnabled = false;
            SetStatus(LocalizationService.Instance.Get("SafeLock_TestTone"), isWarning: true);
            return;
        }

        _audioEngine.IsTestToneEnabled = value;
        StatusMessage = value
            ? LocalizationService.Instance.Get("Main_Status_ToneOn")
            : LocalizationService.Instance.Get("Main_Status_ToneOff");
    }

    partial void OnIsSafeLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotSafeLocked));
        OnPropertyChanged(nameof(SafeLockLabel));
        OnPropertyChanged(nameof(CanConnectKhTimer));
        OnPropertyChanged(nameof(CanDisconnectKhTimer));
        NotifyWebRemoteComputedProperties();
        PushWebRemoteSnapshot();

        foreach (var tile in Sources)
        {
            tile.IsSafeLocked = value;
        }

        foreach (var bgm in BgmTracks)
        {
            bgm.IsSafeLocked = value;
        }

        CueDock.IsSafeLocked = value;

        NotifyDskPresetsChanged();
        NotifyDeckManagementStates();
        NotifyCaptionsComputedProperties();

        _logger.Info("SafeLock", value ? "Modalità SAFE LOCK ATTIVATA" : "Modalità SAFE LOCK DISATTIVATA");
        SetStatus(
            value
                ? LocalizationService.Instance.Get("Main_Status_SafeLockOn")
                : LocalizationService.Instance.Get("Main_Status_SafeLockOff"),
            isWarning: value);
    }

    partial void OnActiveDeckTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsSourcesTabSelected));
        OnPropertyChanged(nameof(IsBgmTabSelected));
        OnPropertyChanged(nameof(IsDskTabSelected));
        OnPropertyChanged(nameof(IsPipTabSelected));
        OnPropertyChanged(nameof(IsCaptionsTabSelected));
    }

    partial void OnIsPipOnAirChanged(bool value)
    {
        OnPropertyChanged(nameof(PipOnAirButtonLabel));
        OnPropertyChanged(nameof(PipStatusBadge));
    }

    partial void OnIsPipTransitioningChanged(bool value)
    {
        OnPropertyChanged(nameof(PipStatusBadge));
    }

    partial void OnSelectedPipSourceOptionChanged(PipSourceOption? value)
    {
        if (_suppressPipCallbacks)
        {
            return;
        }

        if (IsSafeLocked)
        {
            RebuildPipSourceOptions();
            SetStatus(LocalizationService.Instance.Get("SafeLock_PipSource"), isWarning: true);
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    partial void OnPipCornerPresetChanged(PipCornerPreset value)
    {
        OnPropertyChanged(nameof(IsPipCornerTopLeftSelected));
        OnPropertyChanged(nameof(IsPipCornerTopRightSelected));
        OnPropertyChanged(nameof(IsPipCornerBottomLeftSelected));
        OnPropertyChanged(nameof(IsPipCornerBottomRightSelected));
        OnPropertyChanged(nameof(PipCornerDisplayLabel));
    }

    partial void OnPipScalePercentChanged(double value)
    {
        OnPropertyChanged(nameof(PipScaleLabel));
        if (_suppressPipCallbacks || IsSafeLocked)
        {
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    partial void OnPipCropLeftPercentChanged(double value)
    {
        OnPropertyChanged(nameof(PipCropLeftLabel));
        NotifyPipCropPresetSelection();
        if (_suppressPipCallbacks || IsSafeLocked)
        {
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    partial void OnPipCropRightPercentChanged(double value)
    {
        OnPropertyChanged(nameof(PipCropRightLabel));
        NotifyPipCropPresetSelection();
        if (_suppressPipCallbacks || IsSafeLocked)
        {
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    partial void OnPipCropTopPercentChanged(double value)
    {
        OnPropertyChanged(nameof(PipCropTopLabel));
        NotifyPipCropPresetSelection();
        if (_suppressPipCallbacks || IsSafeLocked)
        {
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    partial void OnPipCropBottomPercentChanged(double value)
    {
        OnPropertyChanged(nameof(PipCropBottomLabel));
        NotifyPipCropPresetSelection();
        if (_suppressPipCallbacks || IsSafeLocked)
        {
            return;
        }

        PushPipConfigToEngine(markDirty: true);
    }

    private void NotifyPipCropPresetSelection()
    {
        OnPropertyChanged(nameof(IsPipCrop16x9Selected));
        OnPropertyChanged(nameof(IsPipCropLisSelected));
        OnPropertyChanged(nameof(IsPipCrop1x1Selected));
    }

    partial void OnPipBorderThicknessPxChanged(int value)
    {
        OnPropertyChanged(nameof(IsPipBorder0Selected));
        OnPropertyChanged(nameof(IsPipBorder2Selected));
        OnPropertyChanged(nameof(PipBorderDisplayLabel));
    }

    partial void OnPipFadeDurationMsChanged(int value)
    {
        OnPropertyChanged(nameof(IsPipFade200Selected));
        OnPropertyChanged(nameof(IsPipFade300Selected));
        OnPropertyChanged(nameof(IsPipFade500Selected));
        OnPropertyChanged(nameof(PipFadeDisplayLabel));
    }

    partial void OnBgmFollowsFtbChanged(bool value)
    {
        if (_suppressBgmCallbacks)
        {
            return;
        }

        _audioEngine.BgmFollowsFtb = value;
        MarkDirty();
        SetStatus(value
            ? LocalizationService.Instance.Get("Main_Status_BgmFollowFtbOn")
            : LocalizationService.Instance.Get("Main_Status_BgmFollowFtbOff"));
    }

    partial void OnSelectedDskPresetChanged(DskPresetViewModel? value)
    {
        OnPropertyChanged(nameof(CanUpdateOrDeleteDskPreset));
        if (_suppressDskPresetSelection || value is null)
        {
            return;
        }

        LoadDskPresetIntoEditor(value.Item);
    }

    partial void OnContextualSourceGainDbChanged(double value)
    {
        OnPropertyChanged(nameof(ContextualSourceGainText));
        OnPropertyChanged(nameof(IsContextualGainNonZero));

        if (_suppressGainCallbacks || string.IsNullOrEmpty(_activeGainSourceId))
        {
            return;
        }

        double clamped = Math.Round(Math.Clamp(value, -24.0, 12.0), 1);
        _switcherEngine.SetSourceInputGainDb(_activeGainSourceId, clamped);

        var tile = Sources.FirstOrDefault(s => s.Source.Id == _activeGainSourceId);
        if (tile is not null)
        {
            tile.UpdateSource(tile.Source with { InputGainDb = clamped });
        }

        MarkDirty();
    }

    partial void OnHasActiveImageBarChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMediaTransportBar));
        OnPropertyChanged(nameof(HasAnyContextualBar));
    }

    partial void OnHasActiveMediaTransportChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMediaTransportBar));
        OnPropertyChanged(nameof(HasAnyContextualBar));
    }

    partial void OnIsDskOnAirChanged(bool value)
    {
        OnPropertyChanged(nameof(DskOnAirButtonLabel));
        OnPropertyChanged(nameof(DskStatusBadge));
    }

    partial void OnIsDskTransitioningChanged(bool value)
    {
        OnPropertyChanged(nameof(DskStatusBadge));
    }

    partial void OnDskFadeDurationMsChanged(int value)
    {
        OnPropertyChanged(nameof(IsDskFade200Selected));
        OnPropertyChanged(nameof(IsDskFade350Selected));
        OnPropertyChanged(nameof(IsDskFade600Selected));
    }

    partial void OnDskActiveKindChanged(DskOverlayKind value)
    {
        OnPropertyChanged(nameof(IsDskLowerThirdSelected));
        OnPropertyChanged(nameof(IsDskNoticeBannerSelected));
        OnPropertyChanged(nameof(IsDskEventLogoSelected));
        OnPropertyChanged(nameof(IsDskTextModeSelected));
        OnPropertyChanged(nameof(DskTitleFieldLabel));
        OnPropertyChanged(nameof(DskSubtitleFieldLabel));
        OnPropertyChanged(nameof(DskTitleWatermark));
        OnPropertyChanged(nameof(DskSubtitleWatermark));
        OnPropertyChanged(nameof(DskPosLeftLabel));
        OnPropertyChanged(nameof(DskPosCenterLabel));
        OnPropertyChanged(nameof(DskPosRightLabel));
    }

    partial void OnDskTitleChanged(string value)
    {
        if (!_suppressDskCallbacks)
        {
            PushDskStateToEngine(markDirty: true);
        }
    }

    partial void OnDskSubtitleChanged(string value)
    {
        if (!_suppressDskCallbacks)
        {
            PushDskStateToEngine(markDirty: true);
        }
    }

    partial void OnDskPositionChanged(DskLowerThirdPosition value)
    {
        OnPropertyChanged(nameof(IsDskPosLeftSelected));
        OnPropertyChanged(nameof(IsDskPosCenterSelected));
        OnPropertyChanged(nameof(IsDskPosRightSelected));
    }

    partial void OnDskAccentColorHexChanged(string value)
    {
        OnPropertyChanged(nameof(IsDskAccentWhiteSelected));
        OnPropertyChanged(nameof(IsDskAccentBlueSelected));
        OnPropertyChanged(nameof(IsDskAccentGreenSelected));
        OnPropertyChanged(nameof(IsDskAccentAmberSelected));
    }

    partial void OnDskLogoImagePathChanged(string? value)
    {
        OnPropertyChanged(nameof(DskLogoDisplayName));
        RefreshDskLogoPreviewBitmap();
    }

    partial void OnDskLogoUseOfficialBrandChanged(bool value)
    {
        OnPropertyChanged(nameof(DskLogoDisplayName));
        RefreshDskLogoPreviewBitmap();
    }

    partial void OnDskLogoPreviewBitmapChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasDskLogoPreview));
    }

    private void RefreshDskLogoPreviewBitmap()
    {
        if (DskLogoUseOfficialBrand)
        {
            DskLogoPreviewBitmap = BrandAssetCache.LogoWhiteBitmap;
            _customDskLogoPreviewBitmap?.Dispose();
            _customDskLogoPreviewBitmap = null;
            return;
        }

        if (!string.IsNullOrWhiteSpace(DskLogoImagePath) && File.Exists(DskLogoImagePath))
        {
            try
            {
                using FileStream stream = File.OpenRead(DskLogoImagePath);
                var decoded = Bitmap.DecodeToWidth(stream, 128, BitmapInterpolationMode.HighQuality);
                var previous = _customDskLogoPreviewBitmap;
                _customDskLogoPreviewBitmap = decoded;
                DskLogoPreviewBitmap = decoded;
                previous?.Dispose();
                return;
            }
            catch
            {
                // Ignora preview corrotta
            }
        }

        DskLogoPreviewBitmap = null;
        _customDskLogoPreviewBitmap?.Dispose();
        _customDskLogoPreviewBitmap = null;
    }

    partial void OnDskLogoCornerChanged(DskLogoCorner value)
    {
        OnPropertyChanged(nameof(IsDskCornerTopRightSelected));
        OnPropertyChanged(nameof(IsDskCornerTopLeftSelected));
        OnPropertyChanged(nameof(IsDskCornerBottomRightSelected));
        OnPropertyChanged(nameof(IsDskCornerBottomLeftSelected));
    }

    partial void OnDskLogoScalePercentChanged(double value)
    {
        OnPropertyChanged(nameof(DskLogoScaleLabel));
        if (!_suppressDskCallbacks)
        {
            PushDskStateToEngine(markDirty: true);
        }
    }

    partial void OnDskLogoOpacityPercentChanged(double value)
    {
        OnPropertyChanged(nameof(DskLogoOpacityLabel));
        if (!_suppressDskCallbacks)
        {
            PushDskStateToEngine(markDirty: true);
        }
    }

    private void PushDskStateToEngine(bool markDirty)
    {
        var current = _switcherEngine.CurrentDskState;
        var next = new DskState(
            IsOnAir: IsDskOnAir,
            IsTransitioning: current.IsTransitioning,
            FadeProgress: current.FadeProgress,
            FadeDurationMs: DskFadeDurationMs,
            ActiveKind: DskActiveKind,
            LowerThird: new DskLowerThirdConfig(
                Title: DskTitle ?? string.Empty,
                Subtitle: DskSubtitle ?? string.Empty,
                Position: DskPosition,
                AccentColorHex: string.IsNullOrWhiteSpace(DskAccentColorHex) ? "#E6E8EC" : DskAccentColorHex),
            Logo: new DskLogoConfig(
                ImagePath: DskLogoImagePath,
                Corner: DskLogoCorner,
                ScalePercent: Math.Clamp(DskLogoScalePercent, 5.0, 25.0),
                Opacity: Math.Clamp(DskLogoOpacityPercent / 100.0, 0.1, 1.0),
                UseOfficialBrandLogo: DskLogoUseOfficialBrand),
            ShowKhTimerOnProgram: ShowKhTimerOnProgram);

        _switcherEngine.UpdateDskState(next);
        if (markDirty)
        {
            MarkDirty();
            if (IsDskOnAir)
            {
                NotifyManualConsoleOverride();
            }
        }
    }

    private void ResetDskToDefaults()
    {
        _suppressDskCallbacks = true;
        try
        {
            IsDskOnAir = false;
            DskFadeDurationMs = 350;
            DskActiveKind = DskOverlayKind.LowerThird;
            DskTitle = string.Empty;
            DskSubtitle = string.Empty;
            DskPosition = DskLowerThirdPosition.BottomLeft;
            DskAccentColorHex = "#E6E8EC";
            DskLogoImagePath = null;
            DskLogoUseOfficialBrand = false;
            DskLogoCorner = DskLogoCorner.TopRight;
            DskLogoScalePercent = 14.0;
            DskLogoOpacityPercent = 90.0;
            ShowKhTimerOnProgram = false;
        }
        finally
        {
            _suppressDskCallbacks = false;
        }

        _switcherEngine.SetDskLogoImage(null, out _);
        PushDskStateToEngine(markDirty: false);
    }

    private void ApplyDskAndKhTimerPreferencesFromProject(
        string projectFilePath,
        ProjectDskPreferences? dskPrefs,
        ProjectKhTimerPreferences? timerPrefs,
        List<string> warnings)
    {
        _suppressDskCallbacks = true;
        try
        {
            IsDskOnAir = false; // Sicurezza: all'apertura di un progetto il DSK parte sempre OFF AIR

            if (dskPrefs is not null)
            {
                DskActiveKind = dskPrefs.ActiveKind == DskOverlayKind.None ? DskOverlayKind.LowerThird : dskPrefs.ActiveKind;
                DskFadeDurationMs = dskPrefs.FadeDurationMs is 200 or 350 or 600 ? dskPrefs.FadeDurationMs : 350;
                DskTitle = dskPrefs.LowerThirdTitle ?? string.Empty;
                DskSubtitle = dskPrefs.LowerThirdSubtitle ?? string.Empty;
                DskPosition = dskPrefs.LowerThirdPosition;
                DskAccentColorHex = string.IsNullOrWhiteSpace(dskPrefs.AccentColorHex) ? "#E6E8EC" : dskPrefs.AccentColorHex;
                DskLogoUseOfficialBrand = dskPrefs.LogoUseOfficialBrand;
                DskLogoCorner = dskPrefs.LogoCorner;
                DskLogoScalePercent = Math.Clamp(dskPrefs.LogoScalePercent, 5.0, 25.0);
                DskLogoOpacityPercent = Math.Round(Math.Clamp(dskPrefs.LogoOpacity, 0.1, 1.0) * 100.0);

                string? resolvedLogo = null;
                if (!dskPrefs.LogoUseOfficialBrand &&
                    (!string.IsNullOrWhiteSpace(dskPrefs.LogoImageRelativePath) || !string.IsNullOrWhiteSpace(dskPrefs.LogoImageAbsolutePath)))
                {
                    resolvedLogo = _projectService.ResolveMediaPath(
                        projectFilePath,
                        dskPrefs.LogoImageRelativePath,
                        dskPrefs.LogoImageAbsolutePath);

                    if (resolvedLogo is not null)
                    {
                        if (!_switcherEngine.SetDskLogoImage(resolvedLogo, out string? err))
                        {
                            warnings.Add(err ?? LocalizationService.Instance.Format("Main_Warn_DskLogoUnloadable", resolvedLogo));
                            resolvedLogo = null;
                        }
                    }
                    else
                    {
                        warnings.Add(LocalizationService.Instance.Format(
                            "Main_Warn_DskLogoNotFound",
                            dskPrefs.LogoImageAbsolutePath ?? dskPrefs.LogoImageRelativePath ?? string.Empty));
                    }
                }
                else
                {
                    _switcherEngine.SetDskLogoImage(null, out _);
                }

                DskLogoImagePath = resolvedLogo;
                ShowKhTimerOnProgram = dskPrefs.ShowKhTimerOnProgram;
            }
            else
            {
                DskActiveKind = DskOverlayKind.LowerThird;
                DskFadeDurationMs = 350;
                DskTitle = string.Empty;
                DskSubtitle = string.Empty;
                DskPosition = DskLowerThirdPosition.BottomLeft;
                DskAccentColorHex = "#E6E8EC";
                DskLogoImagePath = null;
                DskLogoUseOfficialBrand = false;
                DskLogoCorner = DskLogoCorner.TopRight;
                DskLogoScalePercent = 14.0;
                DskLogoOpacityPercent = 90.0;
                ShowKhTimerOnProgram = false;
                _switcherEngine.SetDskLogoImage(null, out _);
            }

            if (timerPrefs is not null)
            {
                ShowKhTimerOnProgram = timerPrefs.ShowOverlayOnProgram;
                if (!string.IsNullOrWhiteSpace(timerPrefs.ServerUrl) && string.IsNullOrWhiteSpace(KhTimerServerUrl))
                {
                    KhTimerServerUrl = timerPrefs.ServerUrl.Trim();
                }
            }
        }
        finally
        {
            _suppressDskCallbacks = false;
        }

        PushDskStateToEngine(markDirty: false);
    }

    private void OnKhTimerStateChanged(KhTimerState state)
    {
        // Aggiorna subito anche il compositor GPU (thread-safe) per eventuale overlay sul Program
        _switcherEngine.UpdateKhTimerOverlayState(state);

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                ApplyKhTimerStateToUi(state);
            }
        });
    }

    private void OnKhTimerProgramChanged(KhTimerProgramSnapshot program)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                ApplyKhTimerProgramToUi(program);
            }
        });
    }

    private void OnKhTimerAlert(string message)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                SetStatus(message, isWarning: true);
            }
        });
    }

    private void ApplyKhTimerStateToUi(KhTimerState state)
    {
        KhTimerConnectionStatus = state.ConnectionStatus;
        IsKhTimerConnected = state.IsConnected;
        IsKhTimerConnecting = state.ConnectionStatus == KhTimerConnectionStatus.Connecting;
        IsKhTimerOvertime = state.IsConnected && state.IsOvertime;
        IsKhTimerWarning = state.IsWarning;
        IsKhTimerErrorState = state.ConnectionStatus is KhTimerConnectionStatus.AuthExpired
            or KhTimerConnectionStatus.RateLimited
            or KhTimerConnectionStatus.Error;

        KhTimerStatusDetail = string.IsNullOrWhiteSpace(state.StatusMessage)
            ? LocalizationService.Instance.Get("KhTimer_NoServerConnected")
            : (state.ConnectionStatus == KhTimerConnectionStatus.Disconnected &&
               (string.Equals(state.StatusMessage, "Disconnesso", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state.StatusMessage, "Disconnected", StringComparison.OrdinalIgnoreCase)))
                ? LocalizationService.Instance.Get("KhTimer_Status_DisconnectedDetail")
                : (state.ConnectionStatus == KhTimerConnectionStatus.Connected &&
                   (string.Equals(state.StatusMessage, "Connesso", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(state.StatusMessage, "Connected", StringComparison.OrdinalIgnoreCase)))
                    ? LocalizationService.Instance.Get("KhTimer_Status_ConnectedDetail")
                    : state.StatusMessage;
        OnPropertyChanged(nameof(ShowKhTimerStatusDetail));

        if (!state.IsConnected)
        {
            KhTimerTimeText = "--:--";
            KhTimerPartTitle = string.Empty;
            KhTimerScheduleSummary = string.Empty;
            KhTimerWidgetSubText = string.Empty;

            (KhTimerWidgetMainText, KhTimerStatusLabel) = state.ConnectionStatus switch
            {
                KhTimerConnectionStatus.Connecting => ("CONN...", LocalizationService.Instance.Get("KhTimer_Status_Connecting")),
                KhTimerConnectionStatus.AuthExpired => (LocalizationService.Instance.Get("KhTimer_Status_ExpiredShort"), LocalizationService.Instance.Get("KhTimer_Status_SessionExpired")),
                KhTimerConnectionStatus.RateLimited => (LocalizationService.Instance.Get("KhTimer_Status_RateLimitShort"), LocalizationService.Instance.Get("KhTimer_Status_RateLimit")),
                KhTimerConnectionStatus.Error => ("ERR", LocalizationService.Instance.Get("KhTimer_Status_Error")),
                _ => ("OFF", LocalizationService.Instance.Get("KhTimer_Status_Disconnected"))
            };

            KhTimerTooltipText = state.ConnectionStatus == KhTimerConnectionStatus.Disconnected
                ? LocalizationService.Instance.Get("KhTimer_TooltipDisconnected")
                : LocalizationService.Instance.Format("KhTimer_TooltipReconnect", KhTimerStatusDetail);

            NotifyKhTimerUiComputed();
            NotifyStageMonitorComputedProperties();
            return;
        }

        string mode = state.DisplayMode?.ToUpperInvariant() ?? "TIMER";
        string formattedClock = state.FormatInterpolatedClock();

        string mainDisplay = mode switch
        {
            "CLOCK" => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            "FINE" => LocalizationService.Instance.Get("KhTimer_Mode_End"),
            "SONG" => !string.IsNullOrWhiteSpace(state.SongNumber)
                ? LocalizationService.Instance.Format("KhTimer_Mode_SongNumber", state.SongNumber)
                : LocalizationService.Instance.Get("KhTimer_Mode_Song"),
            "MESSAGE" => LocalizationService.Instance.Get("KhTimer_Mode_Message"),
            _ => formattedClock
        };

        string subDisplay = mode switch
        {
            "CLOCK" => LocalizationService.Instance.Get("KhTimer_Mode_Clock"),
            "FINE" => string.Empty,
            "SONG" => state.IsRunning ? formattedClock : (state.PartTitle ?? string.Empty),
            "MESSAGE" => state.CustomMessage ?? string.Empty,
            "INITIAL_COUNTDOWN" => !string.IsNullOrWhiteSpace(state.PartTitle)
                ? state.PartTitle
                : LocalizationService.Instance.Get("KhTimer_Mode_Start"),
            _ => state.PartTitle ?? string.Empty
        };

        KhTimerTimeText = mainDisplay;
        KhTimerWidgetMainText = mainDisplay;
        KhTimerPartTitle = subDisplay;
        KhTimerWidgetSubText = TruncateLabel(subDisplay, 24);

        KhTimerStatusLabel = state.IsOvertime
            ? LocalizationService.Instance.Get("KhTimer_Status_Overtime")
            : (state.IsWarning
                ? LocalizationService.Instance.Get("KhTimer_Status_Warning60s")
                : (state.IsPaused
                    ? LocalizationService.Instance.Get("KhTimer_Status_Paused")
                    : (state.IsRunning
                        ? LocalizationService.Instance.Get("KhTimer_Status_Active")
                        : LocalizationService.Instance.Get("KhTimer_Status_Connected"))));

        // Riepilogo stato scaletta (status.text + plannedEndTime)
        var schedParts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(state.ScheduleStatusText))
        {
            schedParts.Add(state.ScheduleStatusText);
        }
        else if (!string.IsNullOrWhiteSpace(state.ScheduleStatusState) &&
                 !string.Equals(state.ScheduleStatusState, "IDLE", StringComparison.OrdinalIgnoreCase))
        {
            schedParts.Add(state.ScheduleStatusState);
        }

        if (!string.IsNullOrWhiteSpace(state.PlannedEndTime))
        {
            schedParts.Add(LocalizationService.Instance.Format("KhTimer_PlannedEnd", state.PlannedEndTime));
        }

        KhTimerScheduleSummary = string.Join(" · ", schedParts);

        var tooltipLines = new List<string>(4)
        {
            LocalizationService.Instance.Format("KhTimer_TooltipHeader", state.ServerUrl, KhTimerStatusLabel)
        };
        if (!string.IsNullOrWhiteSpace(subDisplay))
        {
            tooltipLines.Add(LocalizationService.Instance.Format("KhTimer_TooltipPart", subDisplay));
        }

        if (!string.IsNullOrWhiteSpace(KhTimerScheduleSummary))
        {
            tooltipLines.Add(KhTimerScheduleSummary);
        }

        KhTimerTooltipText = string.Join(Environment.NewLine, tooltipLines);
        UpdateActiveProgramPartSummary(_khTimerConnector.CurrentProgram, state.CurrentPartIndex, state.PartTitle);
        NotifyKhTimerUiComputed();
        NotifyStageMonitorComputedProperties();
    }

    private void ApplyKhTimerProgramToUi(KhTimerProgramSnapshot program)
    {
        OnPropertyChanged(nameof(CanImportKhTimerPresets));

        if (program.Parts.Count == 0 && program.Version <= 0)
        {
            KhTimerProgramSummary = LocalizationService.Instance.Get("KhTimer_NoProgramSynced");
            KhTimerActivePartSummary = string.Empty;
            return;
        }

        KhTimerProgramSummary = LocalizationService.Instance.Format("KhTimer_ProgramSynced", program.Parts.Count, program.Version);
        KhTimerState st = _khTimerConnector.CurrentState;
        int activeIdx = st.CurrentPartIndex >= 0 ? st.CurrentPartIndex : program.CurrentPartIndex;
        UpdateActiveProgramPartSummary(program, activeIdx, st.PartTitle);
    }

    private void UpdateActiveProgramPartSummary(KhTimerProgramSnapshot program, int activeIndex, string? fallbackTitle)
    {
        if (program.Parts.Count > 0 && activeIndex >= 0)
        {
            KhTimerProgramPart? part = program.Parts.FirstOrDefault(p => p.Index == activeIndex)
                ?? (activeIndex < program.Parts.Count ? program.Parts[activeIndex] : null);
            if (part is not null)
            {
                string title = part.IsSong && !string.IsNullOrWhiteSpace(part.SongNumber)
                    ? (!string.IsNullOrWhiteSpace(part.Name)
                        ? LocalizationService.Instance.Format("KhTimer_Mode_SongWithName", part.SongNumber, part.Name)
                        : LocalizationService.Instance.Format("KhTimer_Mode_SongTitle", part.SongNumber))
                    : part.Name;
                KhTimerActivePartSummary = LocalizationService.Instance.Format("KhTimer_ActivePart", title);
                return;
            }
        }

        KhTimerActivePartSummary = !string.IsNullOrWhiteSpace(fallbackTitle)
            ? LocalizationService.Instance.Format("KhTimer_ActivePart", fallbackTitle)
            : string.Empty;
    }

    private void NotifyKhTimerUiComputed()
    {
        bool canConnect = CanConnectKhTimer;
        bool canDisconnect = CanDisconnectKhTimer;
        bool isWarning = IsKhTimerBadgeWarning;
        bool isError = IsKhTimerBadgeError;

        bool notifyAll = !_khTimerComputedCacheInitialized;
        _khTimerComputedCacheInitialized = true;

        if (notifyAll || _cachedCanConnectKhTimer != canConnect)
        {
            _cachedCanConnectKhTimer = canConnect;
            OnPropertyChanged(nameof(CanConnectKhTimer));
        }

        if (notifyAll || _cachedCanDisconnectKhTimer != canDisconnect)
        {
            _cachedCanDisconnectKhTimer = canDisconnect;
            OnPropertyChanged(nameof(CanDisconnectKhTimer));
        }

        if (notifyAll || _cachedIsKhTimerBadgeWarning != isWarning)
        {
            _cachedIsKhTimerBadgeWarning = isWarning;
            OnPropertyChanged(nameof(IsKhTimerBadgeWarning));
        }

        if (notifyAll || _cachedIsKhTimerBadgeError != isError)
        {
            _cachedIsKhTimerBadgeError = isError;
            OnPropertyChanged(nameof(IsKhTimerBadgeError));
        }
    }

    private static string TruncateLabel(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string trimmed = text.Trim();
        return trimmed.Length <= maxLen ? trimmed : $"{trimmed[..(maxLen - 1)]}…";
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
        OnPropertyChanged(nameof(HasAnyContextualBar));
    }

    partial void OnHasActiveCameraBarChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowMediaTransportBar));
        OnPropertyChanged(nameof(HasAnyContextualBar));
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
            ? LocalizationService.Instance.Format("Main_Status_CameraMirrorOn", CameraBarName)
            : LocalizationService.Instance.Format("Main_Status_CameraMirrorOff", CameraBarName));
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
            ? LocalizationService.Instance.Format("Main_Status_WgcCursorOn", WindowCaptureName)
            : LocalizationService.Instance.Format("Main_Status_WgcCursorOff", WindowCaptureName));
    }

    partial void OnCurrentProjectPathChanged(string? value)
    {
        OnPropertyChanged(nameof(ProjectDisplayName));
        OnPropertyChanged(nameof(ProjectTitleBadge));
        OnPropertyChanged(nameof(WindowTitle));
    }

    partial void OnCustomProjectNameChanged(string? value)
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

    private void OnPreviewFrameReady(PreviewFrameData frameInfo)
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _latestPreviewReadySeq, frameInfo.SequenceNumber);

        // Guardia atomica anti-backlog (Drop-if-Busy): scarta silenziosamente se il thread UI è ancora occupato
        if (Interlocked.CompareExchange(ref _pvwUiDispatchPending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(_applyPreviewFrameAction, DispatcherPriority.Background);
    }

    private void OnProgramFrameReady(PreviewFrameData frameInfo)
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _latestProgramReadySeq, frameInfo.SequenceNumber);

        // Guardia atomica anti-backlog (Drop-if-Busy): scarta silenziosamente se il thread UI è ancora occupato
        if (Interlocked.CompareExchange(ref _pgmUiDispatchPending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(_applyProgramFrameAction, DispatcherPriority.Background);
    }

    private void ApplyPreviewFrameOnUiThread()
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            if (Volatile.Read(ref _latestPreviewReadySeq) == _lastPreviewFrameSeq)
            {
                return;
            }

            if (TryUpdateBitmap(PreviewFrameBitmap, isProgram: false, ref _lastPreviewFrameSeq))
            {
                PreviewFrameVersion = _lastPreviewFrameSeq;
            }
        }
        finally
        {
            Volatile.Write(ref _pvwUiDispatchPending, 0);
        }
    }

    private void ApplyProgramFrameOnUiThread()
    {
        bool updated = false;
        try
        {
            if (_disposed)
            {
                return;
            }

            if (Volatile.Read(ref _latestProgramReadySeq) != _lastProgramFrameSeq &&
                TryUpdateBitmap(ProgramFrameBitmap, isProgram: true, ref _lastProgramFrameSeq))
            {
                ProgramFrameVersion = _lastProgramFrameSeq;
                updated = true;
            }
        }
        finally
        {
            Volatile.Write(ref _pgmUiDispatchPending, 0);
        }

        if (updated)
        {
            TryDispatchStageMonitorPreviewUpdate();
        }
    }

    private void TryDispatchStageMonitorPreviewUpdate()
    {
        if (_disposed || !_isStageMonitorWindowVisible || !StageShowProgramPreview)
        {
            return;
        }

        long nowMs = Environment.TickCount64;
        long lastMs = Volatile.Read(ref _lastStagePreviewTickMs);
        if (nowMs - lastMs < StagePreviewMinIntervalMs)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _stageUiDispatchPending, 1, 0) != 0)
        {
            return;
        }

        Dispatcher.UIThread.Post(_applyStagePreviewFrameAction, DispatcherPriority.Background);
    }

    private void ApplyStagePreviewFrameOnUiThread()
    {
        try
        {
            if (_disposed || !_isStageMonitorWindowVisible || !StageShowProgramPreview)
            {
                return;
            }

            long seq = _lastProgramFrameSeq;
            if (seq <= 0 || seq == StageProgramFrameVersion)
            {
                return;
            }

            Volatile.Write(ref _lastStagePreviewTickMs, Environment.TickCount64);
            StageProgramFrameVersion = seq;
        }
        finally
        {
            Volatile.Write(ref _stageUiDispatchPending, 0);
        }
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

            CueDock.RefreshAllSourceAvailability();
            SyncSwitcherState();
            UpdateMediaTransportState();
            SetStatus(alertMessage, isWarning: true);
        });
    }

    private void OnPipAlert(string alertMessage)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
            {
                return;
            }

            SyncSwitcherState();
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
                    LocalizationService.Instance.Format("Main_Status_HdmiSurfaceLost", reason));
            }
            else
            {
                OutputLiveStateChanged?.Invoke(false, null);
                SetOutputLiveWithoutEvent(false);
                SetStatus(LocalizationService.Instance.Format("Main_Status_GpuOutputError", reason), isWarning: true);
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
            warnings.Add(LocalizationService.Instance.Format("Main_Warn_MonitorNotConnected", prefs.PreferredMonitorName));
        }
    }

    private async Task ApplyAudioPreferencesFromProjectAsync(ProjectAudioPreferences prefs, List<string> warnings)
    {
        await PopulateAudioDevicesAsync(announceStatus: false);

        // 1. Dispositivo PGM Master
        AudioDeviceInfo? targetMaster = MatchAudioDevice(MasterAudioDevices, prefs.MasterDeviceId, prefs.MasterDeviceName);
        if (targetMaster is null)
        {
            if (!string.IsNullOrWhiteSpace(prefs.MasterDeviceName) &&
                prefs.MasterDeviceId != AudioDeviceInfo.DisabledDeviceId)
            {
                warnings.Add(LocalizationService.Instance.Format("Main_Warn_PgmAudioNotFound", prefs.MasterDeviceName));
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
                warnings.Add(LocalizationService.Instance.Format("Main_Warn_CueAudioNotFound", prefs.CueDeviceName));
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

        await Task.WhenAll(
            _audioEngine.SetMasterOutputDeviceAsync(targetMaster.Id),
            _audioEngine.SetCueOutputDeviceAsync(targetCue.Id));

        // 3. Fader, Mute, AFV + BGM Segui FTB
        ProgramAudioStrip.ApplyState(prefs.PgmVolume, prefs.PgmMuted, prefs.PgmAfv);
        PreviewAudioStrip.ApplyState(prefs.PvwVolume, prefs.PvwMuted, prefs.PvwAfv);

        _suppressBgmCallbacks = true;
        try
        {
            BgmFollowsFtb = prefs.BgmFollowsFtb;
            _audioEngine.BgmFollowsFtb = prefs.BgmFollowsFtb;
        }
        finally
        {
            _suppressBgmCallbacks = false;
        }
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

    private MonitorInfo? FindPreferredMonitorFromSettings(IReadOnlyList<MonitorInfo> monitors)
    {
        if (!string.IsNullOrWhiteSpace(_appSettings.Video.PreferredMonitorName))
        {
            var byPref = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, _appSettings.Video.PreferredMonitorName, StringComparison.OrdinalIgnoreCase));
            if (byPref is not null)
            {
                return byPref;
            }
        }

        return monitors.FirstOrDefault(m => !m.IsPrimary);
    }

    private async Task ApplyDefaultAudioDevicesFromSettingsAsync()
    {
        try
        {
            string? defaultMaster = _appSettings.Audio.DefaultMasterDeviceId;
            string? defaultCue = _appSettings.Audio.DefaultCueDeviceId;
            IReadOnlyList<AudioDeviceInfo> devices = _audioEngine.GetOutputDevices();

            if (!string.IsNullOrWhiteSpace(defaultMaster))
            {
                await _audioEngine.SetMasterOutputDeviceAsync(defaultMaster);
            }
            else
            {
                AudioDeviceInfo? winDefault = devices.FirstOrDefault(d => d.IsDefault) ?? devices.FirstOrDefault();
                if (winDefault is not null)
                {
                    await _audioEngine.SetMasterOutputDeviceAsync(winDefault.Id);
                }
            }

            if (!string.IsNullOrWhiteSpace(defaultCue))
            {
                await _audioEngine.SetCueOutputDeviceAsync(defaultCue);
            }
            else
            {
                await _audioEngine.SetCueOutputDeviceAsync(AudioDeviceInfo.Disabled.Id);
            }

            if (!_disposed)
            {
                ApplyAudioDevicesToUi(_audioEngine.GetOutputDevices(), announceStatus: false);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("WASAPI", $"Errore applicazione dispositivi audio predefiniti: {ex.Message}");
        }
    }

    private async Task PopulateAudioDevicesAsync(bool announceStatus, CancellationToken ct = default)
    {
        try
        {
            IReadOnlyList<AudioDeviceInfo> devices = await _audioEngine.RefreshDevicesAsync(ct);
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            ApplyAudioDevicesToUi(devices, announceStatus);
        }
        catch (OperationCanceledException)
        {
            // Aggiornamento annullato
        }
        catch (Exception ex)
        {
            _logger.Warn("WASAPI", $"Errore aggiornamento dispositivi audio: {ex.Message}");
        }
    }

    private void ApplyAudioDevicesToUi(IReadOnlyList<AudioDeviceInfo> devices, bool announceStatus)
    {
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
            StatusMessage = LocalizationService.Instance.Format("Main_Status_AudioDevicesRefreshed", devices.Count);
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

        // 1. Sincronizza stato switcher, barra contestuale e tracce BGM
        //    (I frame PVW/PGM/Palco sono aggiornati via evento + guardia atomica Drop-if-Busy zero-backlog)
        SyncSwitcherState();
        UpdateMediaTransportState();
        UpdateBgmTracksState();

        // 2. Livelli audio reali dBFS e stato Safety Limiter
        PreviewAudioLevels = _audioEngine.PreviewLevels;
        ProgramAudioLevels = _audioEngine.ProgramLevels;
        ProgramAudioStrip.IsLimiting = _audioEngine.Telemetry.IsLimiting;

        // 3. Lampeggio FTB 1Hz & Overtime Stage Monitor 1Hz
        if (IsFadeToBlack)
        {
            _ftbBlinkAccumulator += delta;
            if (_ftbBlinkAccumulator >= 0.5)
            {
                _ftbBlinkAccumulator = 0.0;
                IsFtbBlinkLit = !IsFtbBlinkLit;
            }
        }

        if (IsKhTimerOvertime)
        {
            _stageOvertimeBlinkAccumulator += delta;
            if (_stageOvertimeBlinkAccumulator >= 0.5)
            {
                _stageOvertimeBlinkAccumulator = 0.0;
                IsStageOvertimeBlinkLit = !IsStageOvertimeBlinkLit;
            }
        }
        else if (IsStageOvertimeBlinkLit)
        {
            _stageOvertimeBlinkAccumulator = 0.0;
            IsStageOvertimeBlinkLit = false;
        }

        // 4. Telemetria Status Bar ogni ~500ms, progress Auto-Follow/Cue & sync sottotitoli video 0 ms ogni ~120ms & sync Web-Remote (max 4 Hz)
        _cueProgressAccumulator += delta;
        if (_cueProgressAccumulator >= 0.12)
        {
            _cueProgressAccumulator = 0.0;
            UpdateCueRuntimeTelemetryTick();
            SyncProgramVideoCaptionsTick();
        }

        _telemetryAccumulator += delta;
        if (_telemetryAccumulator >= 0.5)
        {
            _telemetryAccumulator = 0.0;
            UpdateTelemetryText();
        }

        _webRemoteSnapshotAccumulator += delta;
        if (_webRemoteSnapshotAccumulator >= 0.25)
        {
            _webRemoteSnapshotAccumulator = 0.0;
            PushWebRemoteSnapshot();
            UpdateCaptionsTelemetryTick();
        }

        // 5. Orologio di sistema (formatta solo al cambio effettivo del secondo: zero allocazioni inutili)
        DateTime nowLocal = DateTime.Now;
        if (nowLocal.Second != _lastClockSecond)
        {
            _lastClockSecond = nowLocal.Second;
            string clockNow = nowLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            if (!string.Equals(clockNow, ClockText, StringComparison.Ordinal))
            {
                ClockText = clockNow;
            }

            UpdateStageClockText(nowLocal);
            if (IsKhTimerConnected &&
                string.Equals(_khTimerConnector.CurrentState.DisplayMode, "CLOCK", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(KhTimerTimeText, clockNow, StringComparison.Ordinal))
                {
                    KhTimerTimeText = clockNow;
                }

                if (!string.Equals(KhTimerWidgetMainText, clockNow, StringComparison.Ordinal))
                {
                    KhTimerWidgetMainText = clockNow;
                }
            }
        }
    }

    private void UpdateBgmTracksState()
    {
        if (BgmTracks.Count == 0)
        {
            if (IsAnyBgmPlaying)
            {
                IsAnyBgmPlaying = false;
            }

            return;
        }

        bool anyPlaying = false;
        foreach (var vm in BgmTracks)
        {
            var st = _audioEngine.GetBgmTrackState(vm.TrackId);
            if (st.HasValue)
            {
                vm.UpdateFromTransportState(st.Value);
                if (st.Value.IsPlaying)
                {
                    anyPlaying = true;
                }
            }
        }

        if (IsAnyBgmPlaying != anyPlaying)
        {
            IsAnyBgmPlaying = anyPlaying;
        }
    }

    private void SyncContextualSourceGain(InputSource? source)
    {
        if (source is not null && source.HasAudio && !source.IsSystemSource)
        {
            _activeGainSourceId = source.Id;
            HasContextualSourceAudio = true;
            ContextualSourceAudioName = source.Name;
            double gainDb = _audioEngine.GetSourceInputGainDb(source.Id);
            if (Math.Abs(ContextualSourceGainDb - gainDb) > 0.01)
            {
                _suppressGainCallbacks = true;
                try
                {
                    ContextualSourceGainDb = gainDb;
                }
                finally
                {
                    _suppressGainCallbacks = false;
                }
            }
        }
        else
        {
            _activeGainSourceId = null;
            HasContextualSourceAudio = false;
            ContextualSourceAudioName = string.Empty;
            if (Math.Abs(ContextualSourceGainDb) > 0.01)
            {
                _suppressGainCallbacks = true;
                try
                {
                    ContextualSourceGainDb = 0.0;
                }
                finally
                {
                    _suppressGainCallbacks = false;
                }
            }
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
                    CueDock.RefreshAllSourceAvailability();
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
        // controlla prima la sorgente in PGM (se Media, AppCapture, Camera o Image), altrimenti quella in PVW.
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
        else if (PreviewSource?.Kind == SourceKind.Image)
        {
            contextualSource = PreviewSource;
            isProgram = false;
        }
        else if (ProgramSource?.Kind == SourceKind.Image)
        {
            contextualSource = ProgramSource;
            isProgram = true;
        }

        string? prevContextualId = _activeContextualSourceId;
        _activeContextualSourceId = contextualSource is not null && !contextualSource.IsSystemSource
            ? contextualSource.Id
            : null;
        if (!string.Equals(prevContextualId, _activeContextualSourceId, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(CanRenameActiveContextualSource));
        }

        if (contextualSource?.Kind == SourceKind.AppCapture)
        {
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            _activeCameraSourceId = null;
            HasActiveCameraBar = false;
            HasActiveImageBar = false;
            SyncContextualSourceGain(null);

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
            HasActiveImageBar = false;
            SyncContextualSourceGain(contextualSource);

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

        if (contextualSource?.Kind == SourceKind.Image)
        {
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            _activeWindowCaptureSourceId = null;
            HasActiveWindowCaptureBar = false;
            _activeCameraSourceId = null;
            HasActiveCameraBar = false;
            SyncContextualSourceGain(null);

            HasActiveImageBar = true;
            ImageBarName = contextualSource.Name;
            ImageBarBusTag = isProgram ? "PGM" : "PVW";
            IsImageBarProgramBus = isProgram;
            ImageBarResolutionText = $"{contextualSource.SourceWidth}×{contextualSource.SourceHeight}";
            return;
        }

        _activeWindowCaptureSourceId = null;
        HasActiveWindowCaptureBar = false;
        _activeCameraSourceId = null;
        HasActiveCameraBar = false;
        HasActiveImageBar = false;

        InputSource? targetVideo = contextualSource?.Kind == SourceKind.Media ? contextualSource : null;

        if (targetVideo is null)
        {
            SyncContextualSourceGain(null);
            _activeTransportSourceId = null;
            HasActiveMediaTransport = false;
            TransportSourceName = LocalizationService.Instance.Get("Main_Transport_NoActiveVideo");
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

        SyncContextualSourceGain(targetVideo);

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

        // Telemetria essenziale per la Status Bar
        StatusFpsText = $"{fpsText} FPS";
        StatusDropsText = $"Drops: {t.DroppedFrames}";
        HasFrameDrops = t.DroppedFrames > 0;

        double frameBudgetMs = 1000.0 / Math.Max(1, _switcherEngine.TargetFps);
        int gpuPct = Math.Clamp((int)Math.Round((t.FrameTimeMs / frameBudgetMs) * 100.0), 0, 100);
        int cpuPct = SampleProcessCpuPercent();
        StatusLoadText = $"GPU {gpuPct}% · CPU {cpuPct}%";
    }

    private int SampleProcessCpuPercent()
    {
        long nowWallMs = _clockWatch.ElapsedMilliseconds;
        try
        {
            double procMs = Process.GetCurrentProcess().TotalProcessorTime.TotalMilliseconds;
            if (_lastCpuSampleWallMs > 0)
            {
                long wallDelta = nowWallMs - _lastCpuSampleWallMs;
                if (wallDelta >= 250)
                {
                    double cpuDelta = procMs - _lastCpuTotalProcessorMs;
                    double normalized = (cpuDelta / (wallDelta * Math.Max(1, Environment.ProcessorCount))) * 100.0;
                    _lastCpuPercent = Math.Clamp((int)Math.Round(normalized), 0, 100);
                    _lastCpuSampleWallMs = nowWallMs;
                    _lastCpuTotalProcessorMs = procMs;
                }
            }
            else
            {
                _lastCpuSampleWallMs = nowWallMs;
                _lastCpuTotalProcessorMs = procMs;
            }
        }
        catch
        {
            // Ignora errori OS transitori
        }

        return _lastCpuPercent;
    }

    private void SyncSwitcherState()
    {
        var pvw = _switcherEngine.PreviewSource;
        var pgm = _switcherEngine.ProgramSource;

        bool previewChanged = PreviewSource?.Id != pvw?.Id ||
                              !string.Equals(PreviewSource?.Name, pvw?.Name, StringComparison.Ordinal) ||
                              !string.Equals(PreviewSource?.FilePath, pvw?.FilePath, StringComparison.Ordinal) ||
                              PreviewSource?.HasAudio != pvw?.HasAudio;
        bool programChanged = ProgramSource?.Id != pgm?.Id ||
                              !string.Equals(ProgramSource?.Name, pgm?.Name, StringComparison.Ordinal) ||
                              !string.Equals(ProgramSource?.FilePath, pgm?.FilePath, StringComparison.Ordinal) ||
                              ProgramSource?.HasAudio != pgm?.HasAudio;

        bool transitionChanged = IsTransitioning != _switcherEngine.IsTransitioning;
        PreviewSource = pvw;
        ProgramSource = pgm;
        TransitionProgress = _switcherEngine.TransitionProgress;
        IsTransitioning = _switcherEngine.IsTransitioning;
        bool ftbChanged = IsFadeToBlack != _switcherEngine.IsFadeToBlack;
        IsFadeToBlack = _switcherEngine.IsFadeToBlack;
        if (ftbChanged)
        {
            OnPropertyChanged(nameof(StageProgramBadgeText));
        }

        DskState dsk = _switcherEngine.CurrentDskState;
        bool dskChanged = IsDskOnAir != dsk.IsOnAir;
        IsDskOnAir = dsk.IsOnAir;
        IsDskTransitioning = dsk.IsTransitioning;
        DskFadeProgress = dsk.FadeProgress;

        PipRuntimeState pip = _switcherEngine.CurrentPipState;
        bool pipChanged = IsPipOnAir != pip.IsOnAir;
        IsPipOnAir = pip.IsOnAir;
        IsPipTransitioning = pip.IsTransitioning;
        PipFadeProgress = pip.FadeProgress;

        if (previewChanged)
        {
            OnPropertyChanged(nameof(PreviewHeaderName));
            NotifyDeckManagementStates();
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

            PushActiveVideoCaptionTargets();
        }

        if (previewChanged || programChanged || ftbChanged || dskChanged || pipChanged || transitionChanged)
        {
            PushWebRemoteSnapshot();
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

    // =========================================================================
    // BRIDGE CUE-DRIVEN (ICueBridgeHost + ANTI-FALSO MANUAL OVERRIDE)
    // =========================================================================

    private void NotifyManualConsoleOverride(string? reason = null)
    {
        if (!_cueBridge.IsExecutingCue)
        {
            _cueEngine.NotifyManualOverride(
                string.IsNullOrWhiteSpace(reason)
                    ? LocalizationService.Instance.Get("Main_Cue_ManualOverrideReason")
                    : reason);
        }
    }

    private string? ResolveCueSourceName(string sourceId) =>
        Sources.FirstOrDefault(t => string.Equals(t.Source.Id, sourceId, StringComparison.Ordinal))?.Name;

    private ConsoleLiveCaptureSnapshot CaptureLiveConsoleSnapshot()
    {
        InputSource? active = ProgramSource ?? PreviewSource;
        return new ConsoleLiveCaptureSnapshot(
            TargetSourceId: active?.Id,
            TargetSourceName: active?.Name,
            IsDskOnAir: IsDskOnAir,
            SelectedDskPresetId: SelectedDskPreset?.Id,
            IsPipOnAir: IsPipOnAir,
            SelectedPipSourceId: SelectedPipSourceOption?.SourceId,
            IsBgmPlaying: IsAnyBgmPlaying);
    }

    bool ICueBridgeHost.IsSourceAvailableOnUi(string sourceId)
    {
        SourceTileViewModel? tile = Sources.FirstOrDefault(t =>
            string.Equals(t.Source.Id, sourceId, StringComparison.Ordinal));
        if (tile is null)
        {
            return false;
        }

        if (tile.IsSystemSource)
        {
            return true;
        }

        if (tile.IsSignalLost ||
            tile.Source.IsOfflinePlaceholder ||
            _switcherEngine.IsSourceSignalLost(sourceId))
        {
            return false;
        }

        if (tile.Source.Kind is SourceKind.Image or SourceKind.Media &&
            !string.IsNullOrWhiteSpace(tile.Source.FilePath) &&
            !File.Exists(tile.Source.FilePath))
        {
            return false;
        }

        return true;
    }

    InputSource? ICueBridgeHost.FindSourceByIdOnUi(string sourceId) =>
        Sources.FirstOrDefault(t => string.Equals(t.Source.Id, sourceId, StringComparison.Ordinal))?.Source;

    void ICueBridgeHost.ApplyCuePreview(InputSource source)
    {
        if (_switcherEngine.IsTransitioning)
        {
            return;
        }

        _switcherEngine.SetPreview(source);
        SyncSwitcherState();
        UpdateMediaTransportState();
    }

    void ICueBridgeHost.ApplyCueVideoTransition(InputSource targetSource, CueTransitionMode transition, int? durationMs)
    {
        if (_switcherEngine.ProgramSource?.Id == targetSource.Id)
        {
            return;
        }

        if (_switcherEngine.IsTransitioning)
        {
            _switcherEngine.Cut();
        }

        _switcherEngine.SetPreview(targetSource);

        if (transition == CueTransitionMode.Cut)
        {
            _switcherEngine.Cut();
        }
        else if (transition == CueTransitionMode.Fade)
        {
            int fadeMs = durationMs is > 0 ? Math.Clamp(durationMs.Value, 50, 5000) : FadeDurationMs;
            _switcherEngine.StartFade(fadeMs);
        }
    }

    void ICueBridgeHost.ApplyCueMediaStartMode(string sourceId, CueMediaStartMode startMode)
    {
        switch (startMode)
        {
            case CueMediaStartMode.PlayFromStart:
                _switcherEngine.MediaSeek(sourceId, TimeSpan.Zero);
                _switcherEngine.MediaPlay(sourceId);
                break;

            case CueMediaStartMode.Resume:
                _switcherEngine.MediaPlay(sourceId);
                break;

            case CueMediaStartMode.Pause:
                _switcherEngine.MediaPause(sourceId);
                break;

            case CueMediaStartMode.Stop:
                _switcherEngine.MediaStopAndReset(sourceId);
                break;
        }
    }

    void ICueBridgeHost.ApplyCueMediaEndBehavior(string sourceId, CueEndOfMediaBehavior endBehavior)
    {
        if (endBehavior is CueEndOfMediaBehavior.HoldLastFrame or CueEndOfMediaBehavior.AutoFollowNextCue)
        {
            // Garantisce che a fine clip la sorgente trattenga l'ultimo frame senza ripartire in loop né tagliare su SAFE SLATE
            _switcherEngine.MediaSetEndAction(sourceId, MediaEndAction.HoldLastFrame);
        }
    }

    void ICueBridgeHost.ApplyCueDskAction(CueOverlayAction action)
    {
        if (!string.IsNullOrWhiteSpace(action.SlotId))
        {
            DskPresetViewModel? preset = DskPresets.FirstOrDefault(p =>
                string.Equals(p.Id, action.SlotId, StringComparison.Ordinal))
                ?? DskPresets.FirstOrDefault(p =>
                    string.Equals(p.DisplayTitle, action.SlotId, StringComparison.OrdinalIgnoreCase));

            if (preset is not null)
            {
                _suppressDskPresetSelection = true;
                try
                {
                    SelectedDskPreset = preset;
                }
                finally
                {
                    _suppressDskPresetSelection = false;
                }

                LoadDskPresetIntoEditor(preset.Item);
            }
        }

        bool isCurrentlyOnAir = _switcherEngine.CurrentDskState.IsOnAir;
        switch (action.Mode)
        {
            case CueOverlayMode.Show:
                if (!isCurrentlyOnAir)
                {
                    _switcherEngine.ToggleDskOnAir(DskFadeDurationMs);
                }
                break;

            case CueOverlayMode.Hide:
                if (isCurrentlyOnAir)
                {
                    _switcherEngine.ToggleDskOnAir(DskFadeDurationMs);
                }
                break;

            case CueOverlayMode.Toggle:
                _switcherEngine.ToggleDskOnAir(DskFadeDurationMs);
                break;
        }
    }

    void ICueBridgeHost.ApplyCuePipAction(CueOverlayAction action)
    {
        if (!string.IsNullOrWhiteSpace(action.SlotId))
        {
            PipSourceOption? option = PipSourceOptions.FirstOrDefault(o =>
                string.Equals(o.SourceId, action.SlotId, StringComparison.Ordinal));
            if (option is not null)
            {
                _suppressPipCallbacks = true;
                try
                {
                    SelectedPipSourceOption = option;
                }
                finally
                {
                    _suppressPipCallbacks = false;
                }

                PushPipConfigToEngine(markDirty: false);
            }
        }

        switch (action.Mode)
        {
            case CueOverlayMode.Show:
                _switcherEngine.SetPipOnAir(true);
                break;

            case CueOverlayMode.Hide:
                _switcherEngine.SetPipOnAir(false);
                break;

            case CueOverlayMode.Toggle:
                _switcherEngine.TogglePipOnAir();
                break;
        }
    }

    void ICueBridgeHost.ApplyCueCaptionsAction(CueCaptionsAction action)
    {
        _captionPipeline.ApplyCueAction(action);
    }

    IReadOnlyList<string> ICueBridgeHost.GetTargetBgmTrackIds(bool includeFirstTrackWhenNonePlaying)
    {
        var playing = BgmTracks
            .Where(t => t.IsPlaying)
            .Select(t => t.TrackId)
            .ToList();

        if (playing.Count == 0 && includeFirstTrackWhenNonePlaying && BgmTracks.Count > 0)
        {
            playing.Add(BgmTracks[0].TrackId);
        }

        return playing;
    }

    double ICueBridgeHost.GetBgmTrackVolumeDb(string trackId)
    {
        BgmTrackViewModel? track = BgmTracks.FirstOrDefault(t =>
            string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        return track?.VolumeDb ?? 0.0;
    }

    void ICueBridgeHost.SyncBgmTrackVolumeUi(string trackId, double volumeDb)
    {
        BgmTrackViewModel? track = BgmTracks.FirstOrDefault(t =>
            string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        track?.ApplyVolumeDbFromCue(volumeDb);
    }

    void ICueBridgeHost.ApplyCueStageMessage(string stageMessage)
    {
        CurrentCueStageMessage = stageMessage;
    }

    void ICueBridgeHost.ApplyCueStageTimerCommand(CueStageTimerCommand command, int? durationSec)
    {
        switch (command)
        {
            case CueStageTimerCommand.StartCountdown:
                _cueLocalCountdown.Start(durationSec ?? 0);
                _logger.Info("Cue", $"Countdown locale Stage Monitor avviato ({durationSec ?? 0}s)");
                break;

            case CueStageTimerCommand.Pause:
                _cueLocalCountdown.Pause();
                _logger.Info("Cue", "Countdown locale Stage Monitor messo in pausa");
                break;

            case CueStageTimerCommand.Reset:
                _cueLocalCountdown.Reset();
                _logger.Info("Cue", "Countdown locale Stage Monitor azzerato");
                break;

            case CueStageTimerCommand.SyncKhTimer:
                // Restituisce il controllo al connettore esterno HttpKhTimerConnector senza interferire con la sessione
                _cueLocalCountdown.SyncKhTimer();
                _logger.Info("Cue", "Stage Timer sincronizzato su KH Timer");
                break;
        }

        UpdateCueRuntimeTelemetryTick();
    }

    private void OnCueEngineStateChanged(object? sender, CueRuntimeSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplyCueEngineStateToStageAndRemote(snapshot);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplyCueEngineStateToStageAndRemote(snapshot), DispatcherPriority.Normal);
        }
    }

    private void OnCueSheetContentChanged()
    {
        if (_disposed)
        {
            return;
        }

        CueDock.RefreshVideoCaptionStatuses(_captionPipeline.GetVideoCaptionStatus);
        PushActiveVideoCaptionTargets();
        UpdateCueRuntimeTelemetryTick();
        PushWebRemoteSnapshot();
    }

    private void ApplyCueEngineStateToStageAndRemote(CueRuntimeSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        if (snapshot.State == CueEngineState.Idle && snapshot.ActiveCueId is null)
        {
            _cueMediaSeekGuard.Reset();
            _cueLocalCountdown.Reset();
            _lastActiveCueRunToken = Guid.Empty;
            if (!string.IsNullOrEmpty(CurrentCueStageMessage))
            {
                CurrentCueStageMessage = string.Empty;
            }
        }
        else if (snapshot.ActiveRunToken == Guid.Empty)
        {
            _cueMediaSeekGuard.Reset();
            _lastActiveCueRunToken = Guid.Empty;
        }

        PushActiveVideoCaptionTargets();
        UpdateCueRuntimeTelemetryTick();
        PushWebRemoteSnapshot();
    }

    private void UpdateCueRuntimeTelemetryTick()
    {
        if (_disposed || CueDock is null)
        {
            return;
        }

        CueRuntimeSnapshot snap = _cueEngine.CurrentSnapshot;
        if (snap.ActiveRunToken != _lastActiveCueRunToken)
        {
            _lastActiveCueRunToken = snap.ActiveRunToken;
            if (snap.ActiveRunToken == Guid.Empty)
            {
                _cueMediaSeekGuard.Reset();
            }
        }

        CueItem? activeCue = FindActiveCueModel(snap.ActiveCueId);

        double? activeRemainingSec = null;
        double? activeProgressRatio = null;

        // 1. Telemetria FFmpeg della sorgente media del Cue attivo (riusa GetMediaTransportState, zero polling extra su D3D11/FFmpeg)
        if (activeCue is not null && snap.ActiveCueId.HasValue)
        {
            string? mediaSourceId = ResolveActiveCueMediaSourceId(activeCue);
            if (!string.IsNullOrWhiteSpace(mediaSourceId))
            {
                MediaTransportState? mediaOpt = _switcherEngine.GetMediaTransportState(mediaSourceId);
                if (mediaOpt is { } ms && ms.Duration > TimeSpan.Zero)
                {
                    CueMediaStartMode startMode = activeCue.Video?.MediaStartMode ?? CueMediaStartMode.NoChange;
                    bool canReportProgress = _cueMediaSeekGuard.ShouldReportProgress(
                        snap.ActiveRunToken,
                        startMode,
                        ms.IsPlaying,
                        ms.Position.TotalSeconds,
                        ms.Duration.TotalSeconds);

                    if (snap.State == CueEngineState.AutoFollowArmed &&
                        snap.ActiveRunToken != Guid.Empty &&
                        ms.IsPlaying &&
                        canReportProgress)
                    {
                        TriggerReportActiveMediaProgress(snap.ActiveRunToken, ms.Remaining.TotalSeconds);
                    }

                    if (!_cueMediaSeekGuard.IsAwaitingStartReset)
                    {
                        activeRemainingSec = ms.Remaining.TotalSeconds;
                        activeProgressRatio = CueTelemetryHelper.ComputeProgressRatio(
                            ms.Remaining.TotalSeconds,
                            ms.Duration.TotalSeconds);
                    }
                }
            }
        }

        // 2. Fallback / integrazione con countdown locale Cue (Stage.TimerCommand == StartCountdown)
        CueLocalCountdownSnapshot localCountdown = _cueLocalCountdown.GetSnapshot();
        if (!activeRemainingSec.HasValue && localCountdown.IsActive)
        {
            activeRemainingSec = localCountdown.RemainingSeconds;
            activeProgressRatio = localCountdown.ProgressRatio;
        }
        else if (!activeRemainingSec.HasValue &&
                 snap.State == CueEngineState.AutoFollowArmed &&
                 snap.AutoFollowRemainingSec.HasValue)
        {
            activeRemainingSec = snap.AutoFollowRemainingSec.Value;
            activeProgressRatio = 0.0;
        }

        CueDock.UpdateActiveCueProgress(activeRemainingSec, activeProgressRatio);
        UpdateStageCueStripState(activeRemainingSec);
    }

    private CueItem? FindActiveCueModel(Guid? activeCueId)
    {
        if (!activeCueId.HasValue)
        {
            return null;
        }

        ShowCueSheet? sheet = _cueEngine.CurrentSheet;
        if (sheet is not null)
        {
            foreach (CueItem cue in sheet.Cues)
            {
                if (cue.Id == activeCueId.Value)
                {
                    return cue;
                }
            }
        }

        return CueDock.Cues.FirstOrDefault(c => c.Id == activeCueId.Value)?.Model;
    }

    private string? ResolveActiveCueMediaSourceId(CueItem activeCue)
    {
        if (activeCue.Type != CueItemType.Standard)
        {
            return null;
        }

        string? explicitId = string.IsNullOrWhiteSpace(activeCue.Video?.TargetSourceId)
            ? null
            : activeCue.Video.TargetSourceId.Trim();

        if (explicitId is not null)
        {
            SourceTileViewModel? tile = Sources.FirstOrDefault(t =>
                string.Equals(t.Source.Id, explicitId, StringComparison.Ordinal));
            return tile?.IsVideo == true ? explicitId : null;
        }

        return ProgramSource?.Kind == SourceKind.Media ? ProgramSource.Id : null;
    }

    private void TriggerReportActiveMediaProgress(Guid runToken, double remainingSeconds)
    {
        if (_disposed || Interlocked.CompareExchange(ref _cueProgressReportInFlight, 1, 0) != 0)
        {
            return;
        }

        _ = ReportActiveMediaProgressSafeAsync(runToken, remainingSeconds);
    }

    private async Task ReportActiveMediaProgressSafeAsync(Guid runToken, double remainingSeconds)
    {
        try
        {
            if (_disposed)
            {
                return;
            }

            await _cueEngine.ReportActiveMediaProgressAsync(runToken, remainingSeconds).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Chiusura applicazione
        }
        catch (Exception ex)
        {
            _logger.Warn("Cue", $"Errore reporting Auto-Follow media progress: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _cueProgressReportInFlight, 0);
        }
    }

    private void UpdateStageCueStripState(double? remainingSeconds)
    {
        bool hasCues = CueDock.HasAnyCues;
        if (StageShowCueStrip != hasCues)
        {
            StageShowCueStrip = hasCues;
        }

        if (!hasCues)
        {
            if (StageCueHasRemaining) StageCueHasRemaining = false;
            return;
        }

        CueRuntimeSnapshot snap = _cueEngine.CurrentSnapshot;
        CueItemViewModel? activeItem = snap.ActiveCueId.HasValue
            ? CueDock.Cues.FirstOrDefault(c => c.Id == snap.ActiveCueId.Value)
            : null;
        CueItemViewModel? standbyItem = snap.StandbyCueId.HasValue
            ? CueDock.Cues.FirstOrDefault(c => c.Id == snap.StandbyCueId.Value)
            : null;

        bool isOverridden = activeItem is not null && snap.State == CueEngineState.Overridden;
        bool isActive = activeItem is not null && !isOverridden;
        string nowBadge = isOverridden ? "OVR" : (isActive ? "ON AIR" : "IDLE");

        string nowText = activeItem is not null
            ? FormatStageCueLabel(activeItem)
            : LocalizationService.Instance.Get("Stage_WaitingToStart");

        bool isEndOfSheet = standbyItem is null;
        string nextText = standbyItem is not null
            ? LocalizationService.Instance.Format("Stage_NextCue", FormatStageCueLabel(standbyItem))
            : LocalizationService.Instance.Get("Stage_EndOfCueSheet");

        bool hasRem = remainingSeconds.HasValue &&
                      !double.IsNaN(remainingSeconds.Value) &&
                      !double.IsInfinity(remainingSeconds.Value);
        string remText = hasRem ? CueTelemetryHelper.FormatCountdown(remainingSeconds!.Value) : string.Empty;
        CueRemainingSeverity severity = hasRem
            ? CueTelemetryHelper.GetRemainingSeverity(remainingSeconds)
            : CueRemainingSeverity.Neutral;
        bool isWarn = hasRem && severity == CueRemainingSeverity.Warning;
        bool isCrit = hasRem && severity == CueRemainingSeverity.Critical;

        if (StageCueIsActive != isActive) StageCueIsActive = isActive;
        if (StageCueIsOverridden != isOverridden) StageCueIsOverridden = isOverridden;
        if (!string.Equals(StageCueNowBadgeText, nowBadge, StringComparison.Ordinal)) StageCueNowBadgeText = nowBadge;
        if (!string.Equals(StageCueNowText, nowText, StringComparison.Ordinal)) StageCueNowText = nowText;
        if (StageCueIsEndOfSheet != isEndOfSheet) StageCueIsEndOfSheet = isEndOfSheet;
        if (!string.Equals(StageCueNextText, nextText, StringComparison.Ordinal)) StageCueNextText = nextText;
        if (StageCueHasRemaining != hasRem) StageCueHasRemaining = hasRem;
        if (!string.Equals(StageCueRemainingText, remText, StringComparison.Ordinal)) StageCueRemainingText = remText;
        if (StageCueIsRemainingWarning != isWarn) StageCueIsRemainingWarning = isWarn;
        if (StageCueIsRemainingCritical != isCrit) StageCueIsRemainingCritical = isCrit;
    }

    private static string FormatStageCueLabel(CueItemViewModel item)
    {
        string numPart = string.IsNullOrWhiteSpace(item.Number) ? string.Empty : $"[{item.Number.Trim()}] ";
        return $"{numPart}{item.DisplayTitle}";
    }

    void ICueBridgeHost.CompleteCueExecutionUi(CueItem cue)
    {
        SyncSwitcherState();
        UpdateMediaTransportState();
        PushWebRemoteSnapshot();

        string numPart = string.IsNullOrWhiteSpace(cue.Number) ? string.Empty : $"[{cue.Number}] ";
        SetStatus(LocalizationService.Instance.Format("Main_Status_CueExecuted", numPart, cue.Title));
    }

    private void OnUiLanguageChanged(object? sender, string languageCode)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyLocalizedUiProperties();
        }
        else
        {
            Dispatcher.UIThread.Post(NotifyLocalizedUiProperties, DispatcherPriority.Normal);
        }
    }

    private void NotifyLocalizedUiProperties()
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(ProjectDisplayName));
        OnPropertyChanged(nameof(ProjectTitleBadge));
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(UpdateBadgeLabel));
        OnPropertyChanged(nameof(UpdateBadgeTooltip));
        OnPropertyChanged(nameof(ActiveNoticesBadgeLabel));
        OnPropertyChanged(nameof(PipCornerDisplayLabel));
        OnPropertyChanged(nameof(PipBorderDisplayLabel));
        OnPropertyChanged(nameof(StageMonitorButtonLabel));
        OnPropertyChanged(nameof(StageMonitorTooltipText));
        _cachedStageProgramBadgeText = StageProgramBadgeText;
        OnPropertyChanged(nameof(StageProgramBadgeText));
        OnPropertyChanged(nameof(DskTitleFieldLabel));
        OnPropertyChanged(nameof(DskSubtitleFieldLabel));
        OnPropertyChanged(nameof(DskTitleWatermark));
        OnPropertyChanged(nameof(DskSubtitleWatermark));
        OnPropertyChanged(nameof(DskPosLeftLabel));
        OnPropertyChanged(nameof(DskPosCenterLabel));
        OnPropertyChanged(nameof(DskPosRightLabel));
        OnPropertyChanged(nameof(DskLogoDisplayName));
        OnPropertyChanged(nameof(WebRemoteStatusBadgeLabel));
        OnPropertyChanged(nameof(WebRemoteModeLabel));
        OnPropertyChanged(nameof(WebRemoteClientsLabel));
        OnPropertyChanged(nameof(WebRemoteTooltipText));
        OnPropertyChanged(nameof(OutputLiveLabel));
        OnPropertyChanged(nameof(OutputLiveTooltipText));
        OnPropertyChanged(nameof(TargetOutputResolution));
        OnPropertyChanged(nameof(WindowCaptureStatusText));
        OnPropertyChanged(nameof(WindowCaptureCursorLabel));
        OnPropertyChanged(nameof(WindowCaptureReconnectLabel));
        OnPropertyChanged(nameof(CameraBarStatusText));
        OnPropertyChanged(nameof(CameraReconnectLabel));
        OnPropertyChanged(nameof(LimiterTooltipText));

        if (!HasActiveMediaTransport)
        {
            TransportSourceName = LocalizationService.Instance.Get("Main_Transport_NoActiveVideo");
        }

        if (_latestUpdateResult is not null)
        {
            ApplyUpdateCheckResult(_latestUpdateResult, isManual: false);
        }
        else if (!IsCheckingUpdates)
        {
            UpdateLastCheckSummary = LocalizationService.Instance.Get("Update_Summary_NeverChecked");
        }

        RebuildPipSourceOptions();
        ApplyKhTimerStateToUi(_khTimerConnector.CurrentState);
        ApplyKhTimerProgramToUi(_khTimerConnector.CurrentProgram);
        UpdateStageCueStripState(remainingSeconds: null);
        NotifyCaptionsComputedProperties();
        PushWebRemoteSnapshot(force: true);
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

        _cueEngine.StateChanged -= OnCueEngineStateChanged;
        CueDock.SheetContentChanged -= OnCueSheetContentChanged;
        LocalizationService.Instance.LanguageChanged -= OnUiLanguageChanged;
        _webRemoteServer.CueGoHandler = null;
        _webRemoteServer.CueToggleHoldAutoHandler = null;
        CueDock.Dispose();
        _cueEngine.Dispose();
        _cueBridge.Dispose();

        PreviewAudioStrip.UserModified -= MarkDirty;
        ProgramAudioStrip.UserModified -= MarkDirty;

        _switcherEngine.SwitcherStateUpdated -= OnSwitcherStateUpdated;
        _switcherEngine.PreviewFrameReady -= OnPreviewFrameReady;
        _switcherEngine.ProgramFrameReady -= OnProgramFrameReady;
        _switcherEngine.MediaAlert -= OnMediaAlert;
        _switcherEngine.SourceSignalLost -= OnSourceSignalLost;
        _switcherEngine.OutputFaulted -= OnOutputFaulted;
        _switcherEngine.PipAlert -= OnPipAlert;
        _audioEngine.AudioAlert -= OnAudioEngineAlert;
        _khTimerConnector.StateChanged -= OnKhTimerStateChanged;
        _khTimerConnector.ProgramChanged -= OnKhTimerProgramChanged;
        _khTimerConnector.ConnectorAlert -= OnKhTimerAlert;
        _webRemoteServer.StatusChanged -= OnWebRemoteStatusChanged;
        _webRemoteServer.CommandReceived -= OnWebRemoteCommandReceived;

        _webRemoteServer.Dispose();
        WebRemoteQrBitmap?.Dispose();
        WebRemoteQrBitmap = null;

        _customDskLogoPreviewBitmap?.Dispose();
        _customDskLogoPreviewBitmap = null;
        DskLogoPreviewBitmap = null;

        _khTimerConnector.Dispose();
        _updateCheckService.Dispose();

        // Arresto pulito e deterministico della pipeline Captions + terminazione immediata del worker isolato
        _captionPipeline.DisplayStateChanged -= OnCaptionDisplayStateChanged;
        _captionPipeline.VideoCaptionStatusChanged -= OnVideoCaptionStatusChanged;
        try
        {
            Task.Run(async () => await _captionPipeline.DisposeAsync().ConfigureAwait(false))
                .Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Timeout o errore in chiusura pipeline Captions: {ex.Message}");
        }

        _captionModelManager.Dispose();

        _switcherEngine.DetachOutputWindow();
        _switcherEngine.Stop();
        _switcherEngine.Dispose();

        _audioEngine.Stop();
        _audioEngine.Dispose();

        _settingsService.FlushPendingSaves();

        foreach (var bgm in BgmTracks)
        {
            bgm.UserModified -= MarkDirty;
            bgm.Dispose();
        }

        foreach (var preset in DskPresets)
        {
            preset.Dispose();
        }

        foreach (var tile in Sources)
        {
            tile.Dispose();
        }

        PreviewFrameBitmap.Dispose();
        ProgramFrameBitmap.Dispose();
    }
}
