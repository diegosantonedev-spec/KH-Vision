using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KHvision.Core.Captions;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using KHvision.Engine.Audio;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace KHvision.Engine.Video;

/// <summary>
/// Compositor broadcast hardware Direct3D 11 a 60fps:
/// - Canvas interno 1920x1080 BGRA32 (PVW + PGM)
/// - Sorgenti di sistema (SAFE SLATE, TEST BARS) + sorgenti utente dinamiche (Immagini StbImageSharp, Video FFmpeg)
/// - Transizioni CUT / FADE e oscuramento FTB eseguiti in Pixel Shader HLSL con aspect-fit automatico
/// - AutoStartOnLive e gestione EOF (HoldLastFrame / Loop / FadeToSafeSlate)
/// - Presentazione zero-copy su OutputWindow via IDXGISwapChain1 (FlipDiscard + VSync)
/// - Anteprime UI 640x360 non bloccanti tramite texture ping-pong Staging a ~30fps
/// </summary>
public sealed class D3D11VideoCompositor : IVideoSwitcherEngine
{
    public const int DefaultCanvasWidth = 1920;
    public const int DefaultCanvasHeight = 1080;
    private const int PreviewWidth = 640;
    private const int PreviewHeight = 360;
    private const double PreviewReadbackTargetFps = 30.0;
    private const double PreviewReadbackToleranceSeconds = 0.002;
    private const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceHung = unchecked((int)0x887A0006);
    private const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);
    private const int DxgiErrorWasStillDrawing = unchecked((int)0x887A000A);
    private const int DxgiStatusOccluded = 0x087A0001;
    private const int BaseCompositorTextureCount = 13; // 2 system + 2 canvas RT + 2 preview RT + 4 staging + 2 DSK/Timer overlay + 1 Captions overlay

    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private volatile int _targetFps;
    private volatile int _fpsChangeGeneration;

    private readonly IAudioEngine? _audioEngine;
    private readonly IAppLogger _logger;
    private readonly Stopwatch _uptimeWatch = Stopwatch.StartNew();
    private readonly Process _currentProcess = Process.GetCurrentProcess();
    private readonly object _diagLock = new();
    private long _lastDiagnosticsTick;
    private DiagnosticsSnapshot? _cachedDiagnostics;

    private readonly object _stateLock = new();
    private readonly object _outputCmdLock = new();
    private readonly object _pvwFrameLock = new();
    private readonly object _pgmFrameLock = new();
    private readonly object _sourcesLock = new();

    private readonly D3D11DeviceManager _deviceManager;
    private readonly ID3D11VertexShader _vertexShader;
    private readonly ID3D11PixelShader _composeShader;
    private readonly ID3D11PixelShader _presentShader;
    private readonly ID3D11Buffer _constantBuffer;
    private readonly ID3D11SamplerState _linearSampler;
    private readonly ID3D11RasterizerState _rasterizerState;

    // Texture GPU di sistema 1920x1080 + Downstream Keyer (DSK) & Timer Overlay
    private readonly ID3D11Texture2D _safeSlateTexture;
    private readonly ID3D11ShaderResourceView _safeSlateSrv;
    private readonly ID3D11Texture2D _testBarsTexture;
    private readonly ID3D11ShaderResourceView _testBarsSrv;
    private readonly DskOverlayRenderer _dskRenderer;
    private readonly CaptionOverlayRenderer _captionRenderer;
    private CaptionOverlayInput? _captionOverlayInput;

    // Registro thread-safe delle sorgenti utente dinamiche (Immagini + Video FFmpeg + Finestre WGC)
    private readonly Dictionary<string, DynamicSourceEntry> _dynamicSources = new(StringComparer.Ordinal);
    private readonly Queue<DynamicSourceEntry> _pendingDisposals = new();
    private readonly List<WgcWindowCaptureSource> _wgcFrameUpdateScratch = new(8);

    // Render target interni 1920x1080
    private readonly ID3D11Texture2D _pvwRt;
    private readonly ID3D11RenderTargetView _pvwRtv;
    private readonly ID3D11ShaderResourceView _pvwSrv;

    private readonly ID3D11Texture2D _pgmRt;
    private readonly ID3D11RenderTargetView _pgmRtv;
    private readonly ID3D11ShaderResourceView _pgmSrv;

    // Downscale 640x360 + ping-pong staging per anteprime UI non bloccanti
    private readonly ID3D11Texture2D _pvwSmallRt;
    private readonly ID3D11RenderTargetView _pvwSmallRtv;
    private readonly ID3D11Texture2D _pgmSmallRt;
    private readonly ID3D11RenderTargetView _pgmSmallRtv;

    private readonly ID3D11Texture2D[] _pvwStaging = new ID3D11Texture2D[2];
    private readonly ID3D11Texture2D[] _pgmStaging = new ID3D11Texture2D[2];
    private readonly bool[] _pvwStagingPrimed = new bool[2];
    private readonly bool[] _pgmStagingPrimed = new bool[2];
    private int _pvwStagingWriteIndex;
    private int _pgmStagingWriteIndex;

    // Buffer BGRA32 preallocati per trasferimento zero-allocation verso Avalonia WriteableBitmap
    private readonly byte[] _pvwCpuBuffer = new byte[PreviewWidth * PreviewHeight * 4];
    private readonly byte[] _pgmCpuBuffer = new byte[PreviewWidth * PreviewHeight * 4];
    private long _pvwSequence;
    private long _pgmSequence;

    // SwapChain dedicata all'uscita fullscreen OutputWindow (gestita solo sul thread compositor)
    private IDXGISwapChain1? _outputSwapChain;
    private ID3D11RenderTargetView? _outputBackBufferRtv;
    private nint _currentOutputHwnd;
    private int _outputWidth;
    private int _outputHeight;

    // Comandi sincronizzati non bloccanti per Attach/Resize/Detach dell'OutputWindow
    private OutputCommandKind _pendingOutputCmd = OutputCommandKind.None;
    private nint _pendingHwnd;
    private int _pendingWidth;
    private int _pendingHeight;
    private volatile bool _detachRequested;
    private volatile int _outputLifecycleGeneration;
    private int _activeSwapChainGeneration;
    private readonly ManualResetEventSlim _detachCompletedEvent = new(true);
    private readonly ManualResetEventSlim _disposalsDrainedEvent = new(true);

    // Stato switcher protetto da _stateLock
    private InputSource? _safeSlateSource;
    private InputSource? _previewSource;
    private InputSource? _programSource;
    private InputSource? _transitionFromSource;
    private InputSource? _transitionTargetSource;
    private double _transitionElapsedSeconds;
    private double _transitionDurationSeconds = 0.5;
    private double _transitionProgress = 1.0;
    private bool _isTransitioning;
    private long _audioSyncVersion;
    private readonly object _audioSyncPublishLock = new();
    private long _lastPublishedAudioSyncVersion = -1;
    private bool _isFadeToBlack;
    private double _fadeToBlackAmount;
    private double _ftbTarget;
    private double _ftbDurationSeconds = 0.35;
    private double _syncPhaseSeconds;

    // Stato Downstream Keyer (DSK) indipendente & overlay KH Timer protetto da _stateLock
    private DskState _dskState = DskState.Default;
    private double _dskFadeProgress;
    private double _dskFadeTarget;
    private double _dskFadeDurationSeconds = 0.35;
    private KhTimerState _khTimerState = KhTimerState.Disconnected;

    // Stato Picture-in-Picture (PiP / LIS) indipendente protetto da _stateLock
    private PipConfig _pipConfig = PipConfig.Default;
    private bool _pipIsOnAir;
    private double _pipFadeProgress;
    private double _pipFadeTarget;
    private double _pipFadeDurationSeconds = 0.30;

    // Telemetria thread-safe
    private EngineTelemetry _telemetry;

    // Thread loop 50/60fps + High-Resolution Waitable Timer (senza alterare il timer globale di sistema)
    private Thread? _renderThread;
    private nint _pacingTimerHandle;
    private volatile bool _running;
    private bool _disposed;

    public D3D11VideoCompositor(
        IAudioEngine? audioEngine = null,
        IAppLogger? logger = null,
        int canvasWidth = DefaultCanvasWidth,
        int canvasHeight = DefaultCanvasHeight,
        int initialTargetFps = 50)
    {
        _audioEngine = audioEngine;
        _logger = logger ?? NullAppLogger.Instance;
        _canvasWidth = canvasWidth == 1280 && canvasHeight == 720 ? 1280 : DefaultCanvasWidth;
        _canvasHeight = canvasWidth == 1280 && canvasHeight == 720 ? 720 : DefaultCanvasHeight;
        _targetFps = initialTargetFps == 60 ? 60 : 50;
        _deviceManager = new D3D11DeviceManager();
        var device = _deviceManager.Device;

        _logger.Info(
            "Compositor",
            $"Device D3D11 inizializzato: {_deviceManager.GpuAdapterName} (Hardware={_deviceManager.IsHardwareAccelerated}, Canvas={_canvasWidth}x{_canvasHeight} @ {_targetFps}Hz)");

        (_vertexShader, _composeShader, _presentShader) = CompositorShaders.CompileAll(device);

        _constantBuffer = device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)Unsafe.SizeOf<CompositorConstantBuffer>(),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ConstantBuffer,
            CPUAccessFlags = CpuAccessFlags.Write
        });

        _linearSampler = device.CreateSamplerState(new SamplerDescription
        {
            Filter = Filter.MinMagMipLinear,
            AddressU = TextureAddressMode.Clamp,
            AddressV = TextureAddressMode.Clamp,
            AddressW = TextureAddressMode.Clamp,
            ComparisonFunc = ComparisonFunction.Never,
            MinLOD = 0,
            MaxLOD = float.MaxValue
        });

        _rasterizerState = device.CreateRasterizerState(new RasterizerDescription
        {
            FillMode = FillMode.Solid,
            CullMode = CullMode.None,
            DepthClipEnable = false,
            ScissorEnable = false
        });

        (_safeSlateTexture, _safeSlateSrv) = SystemTextureGenerator.CreateSafeSlateTexture(device);
        (_testBarsTexture, _testBarsSrv) = SystemTextureGenerator.CreateTestBarsTexture(device);
        _dskRenderer = new DskOverlayRenderer(device);
        _captionRenderer = new CaptionOverlayRenderer(device, _canvasWidth, _canvasHeight);

        (_pvwRt, _pvwRtv, _pvwSrv) = CreateRenderTargetWithSrv(device, _canvasWidth, _canvasHeight);
        (_pgmRt, _pgmRtv, _pgmSrv) = CreateRenderTargetWithSrv(device, _canvasWidth, _canvasHeight);

        (_pvwSmallRt, _pvwSmallRtv) = CreateRenderTargetOnly(device, PreviewWidth, PreviewHeight);
        (_pgmSmallRt, _pgmSmallRtv) = CreateRenderTargetOnly(device, PreviewWidth, PreviewHeight);

        for (int i = 0; i < 2; i++)
        {
            _pvwStaging[i] = CreateStagingTexture(device, PreviewWidth, PreviewHeight);
            _pgmStaging[i] = CreateStagingTexture(device, PreviewWidth, PreviewHeight);
        }

        _pacingTimerHandle = CreateHighResWaitableTimer();
        if (_pacingTimerHandle == nint.Zero)
        {
            _logger.Warn("Compositor", "High-Resolution Waitable Timer non disponibile: attivo fallback Thread.Sleep(1) + SpinWait");
        }

        _telemetry = new EngineTelemetry(
            Fps: 0.0,
            FrameTimeMs: 0.0,
            DroppedFrames: 0,
            GpuAdapterName: _deviceManager.GpuAdapterName,
            CanvasWidth: _canvasWidth,
            CanvasHeight: _canvasHeight,
            IsOutputActive: false,
            IsHardwareAccelerated: _deviceManager.IsHardwareAccelerated);
    }

    public InputSource? PreviewSource
    {
        get { lock (_stateLock) return _previewSource; }
    }

    public InputSource? ProgramSource
    {
        get { lock (_stateLock) return _programSource; }
    }

    public InputSource? OutgoingProgramSource
    {
        get { lock (_stateLock) return _transitionFromSource; }
    }

    public double TransitionProgress
    {
        get { lock (_stateLock) return _transitionProgress; }
    }

    public bool IsTransitioning
    {
        get { lock (_stateLock) return _isTransitioning; }
    }

    public bool IsFadeToBlack
    {
        get { lock (_stateLock) return _isFadeToBlack; }
    }

    public double FadeToBlackAmount
    {
        get { lock (_stateLock) return _fadeToBlackAmount; }
    }

    public DskState CurrentDskState
    {
        get
        {
            lock (_stateLock)
            {
                bool transitioning = Math.Abs(_dskFadeProgress - _dskFadeTarget) > 0.0005;
                return _dskState with
                {
                    FadeProgress = _dskFadeProgress,
                    IsTransitioning = transitioning
                };
            }
        }
    }

    public void UpdateDskState(DskState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        lock (_stateLock)
        {
            int clampedMs = Math.Clamp(state.FadeDurationMs, 50, 3000);
            _dskFadeDurationSeconds = clampedMs / 1000.0;
            _dskFadeTarget = state.IsOnAir ? 1.0 : 0.0;
            bool transitioning = Math.Abs(_dskFadeProgress - _dskFadeTarget) > 0.0005;

            _dskState = state with
            {
                FadeDurationMs = clampedMs,
                FadeProgress = _dskFadeProgress,
                IsTransitioning = transitioning
            };
        }
    }

    public void ToggleDskOnAir(int? durationMs = null)
    {
        lock (_stateLock)
        {
            if (durationMs.HasValue)
            {
                int clampedMs = Math.Clamp(durationMs.Value, 50, 3000);
                _dskFadeDurationSeconds = clampedMs / 1000.0;
                _dskState = _dskState with { FadeDurationMs = clampedMs };
            }

            bool nextOnAir = !_dskState.IsOnAir;
            _dskFadeTarget = nextOnAir ? 1.0 : 0.0;
            bool transitioning = Math.Abs(_dskFadeProgress - _dskFadeTarget) > 0.0005;

            _dskState = _dskState with
            {
                IsOnAir = nextOnAir,
                IsTransitioning = transitioning,
                FadeProgress = _dskFadeProgress
            };
        }
    }

    public void SetDskFadeDuration(int durationMs)
    {
        int clampedMs = Math.Clamp(durationMs, 50, 3000);
        lock (_stateLock)
        {
            _dskFadeDurationSeconds = clampedMs / 1000.0;
            _dskState = _dskState with { FadeDurationMs = clampedMs };
        }
    }

    public bool SetDskLogoImage(string? imagePath, out string? errorMessage)
    {
        if (!_dskRenderer.TryPreloadCustomLogo(imagePath, out errorMessage))
        {
            _logger.Warn("DSK", errorMessage ?? "Errore caricamento logo evento DSK");
            return false;
        }

        lock (_stateLock)
        {
            var updatedLogo = _dskState.Logo with
            {
                ImagePath = string.IsNullOrWhiteSpace(imagePath) ? null : imagePath,
                UseOfficialBrandLogo = string.IsNullOrWhiteSpace(imagePath) && _dskState.Logo.UseOfficialBrandLogo
            };
            _dskState = _dskState with { Logo = updatedLogo };
        }

        _logger.Info("DSK", string.IsNullOrWhiteSpace(imagePath) ? "Logo DSK rimosso" : $"Logo DSK caricato: '{imagePath}'");
        return true;
    }

    public void UpdateKhTimerOverlayState(KhTimerState timerState)
    {
        ArgumentNullException.ThrowIfNull(timerState);
        lock (_stateLock)
        {
            _khTimerState = timerState;
        }
    }

    public PipRuntimeState CurrentPipState
    {
        get
        {
            lock (_stateLock)
            {
                bool transitioning = Math.Abs(_pipFadeProgress - _pipFadeTarget) > 0.0005;
                return new PipRuntimeState(
                    IsOnAir: _pipIsOnAir,
                    IsTransitioning: transitioning,
                    FadeProgress: _pipFadeProgress,
                    Config: _pipConfig);
            }
        }
    }

    public void UpdatePipConfig(PipConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        PipConfig normalized = config.Normalize();
        string? autoOffAlert = null;

        bool sourceValid = IsPipSourceAvailable(normalized.SourceId, out string? unavailableReason);

        lock (_stateLock)
        {
            _pipConfig = normalized;
            _pipFadeDurationSeconds = Math.Max(0.05, normalized.FadeDurationMs / 1000.0);

            if (_pipIsOnAir && !sourceValid)
            {
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
                autoOffAlert = unavailableReason ?? "PiP disattivato: sorgente non disponibile";
            }
        }

        if (!string.IsNullOrWhiteSpace(autoOffAlert))
        {
            _logger.Warn("PiP", autoOffAlert);
            PipAlert?.Invoke(autoOffAlert);
        }
    }

    public void TogglePipOnAir()
    {
        bool currentOnAir;
        lock (_stateLock)
        {
            currentOnAir = _pipIsOnAir;
        }

        SetPipOnAir(!currentOnAir);
    }

    public void SetPipOnAir(bool onAir)
    {
        if (!onAir)
        {
            lock (_stateLock)
            {
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
            }

            return;
        }

        string? sourceId;
        lock (_stateLock)
        {
            sourceId = _pipConfig.SourceId;
        }

        if (!IsPipSourceAvailable(sourceId, out string? unavailableReason))
        {
            lock (_stateLock)
            {
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
            }

            string msg = unavailableReason ?? "Seleziona una sorgente attiva prima di attivare PiP ON AIR.";
            _logger.Warn("PiP", msg);
            PipAlert?.Invoke(msg);
            return;
        }

        lock (_stateLock)
        {
            _pipIsOnAir = true;
            _pipFadeTarget = 1.0;
            _pipFadeDurationSeconds = Math.Max(0.05, _pipConfig.FadeDurationMs / 1000.0);
        }
    }

    public void SetCaptionOverlay(CaptionDisplayState state, CaptionsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);

        Volatile.Write(
            ref _captionOverlayInput,
            new CaptionOverlayInput(state, settings.Clone().Normalize()));
    }

    private bool IsPipSourceAvailable(string? sourceId, out string? unavailableReason)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            unavailableReason = "Seleziona una sorgente PiP prima di attivare PiP ON AIR.";
            return false;
        }

        if (sourceId == SystemSourceProvider.SafeSlateId || sourceId == SystemSourceProvider.TestBarsId)
        {
            unavailableReason = null;
            return true;
        }

        lock (_sourcesLock)
        {
            if (!_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                unavailableReason = "Sorgente PiP non trovata nel deck.";
                return false;
            }

            if (entry.IsOfflinePlaceholder ||
                (entry.WgcCapture is not null && entry.WgcCapture.IsSignalLost) ||
                (entry.Camera is not null && entry.Camera.IsSignalLost))
            {
                unavailableReason = $"Sorgente PiP '{entry.Source.Name}' offline o senza segnale.";
                return false;
            }
        }

        unavailableReason = null;
        return true;
    }

    public int PreviewFrameWidth => PreviewWidth;
    public int PreviewFrameHeight => PreviewHeight;
    public int TargetFps => _targetFps;

    public void SetTargetFps(int fps)
    {
        int normalized = fps == 60 ? 60 : 50;
        if (_targetFps == normalized)
        {
            return;
        }

        _targetFps = normalized;
        Interlocked.Increment(ref _fpsChangeGeneration);
        _logger.Info("Compositor", $"Frequenza target compositor aggiornata a {normalized} Hz (a caldo, senza ricreare GPU device)");
    }

    public EngineTelemetry Telemetry
    {
        get { lock (_stateLock) return _telemetry; }
    }

    public string EngineStatusText => _deviceManager.IsHardwareAccelerated
        ? "Engine: D3D11 Hardware"
        : "Engine: D3D11 WARP";

    public event Action<AudioSwitcherSyncState>? SwitcherStateUpdated;
    public event Action<string>? MediaAlert;
    public event Action<string, string>? SourceSignalLost;
    public event Action<string>? OutputFaulted;
    public event Action<string>? PipAlert;
    public event Action<PreviewFrameData>? PreviewFrameReady;
    public event Action<PreviewFrameData>? ProgramFrameReady;

    public void Initialize(InputSource initialPreview, InputSource initialProgram)
    {
        lock (_stateLock)
        {
            _safeSlateSource = initialProgram.Kind == SourceKind.SafeSlate
                ? initialProgram
                : (initialPreview.Kind == SourceKind.SafeSlate ? initialPreview : initialProgram);

            _previewSource = initialPreview;
            _programSource = initialProgram;
            _transitionFromSource = null;
            _transitionTargetSource = null;
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 1.0;
            _isTransitioning = false;
            _isFadeToBlack = false;
            _fadeToBlackAmount = 0.0;
            _ftbTarget = 0.0;
        }
    }

    public void Start()
    {
        if (_disposed || _running)
        {
            return;
        }

        _running = true;
        _renderThread = new Thread(RenderLoop)
        {
            Name = "KHvision.D3D11.Compositor",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _renderThread.Start();
    }

    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        if (_renderThread is not null && _renderThread.IsAlive)
        {
            _renderThread.Join(1500);
        }

        _renderThread = null;
    }

    public SourceOperationResult AddImageSource(
        string filePath,
        int slotNumber,
        string? customName = null,
        string? preferredSourceId = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new SourceOperationResult(false, null, "File immagine non trovato.");
        }

        try
        {
            var (tex, srv, width, height, thumbnail) = ImageTextureLoader.LoadFromFile(_deviceManager.Device, filePath);

            string id = ResolveUniqueSourceId("img", preferredSourceId);
            string name = NormalizeSourceName(
                string.IsNullOrWhiteSpace(customName) ? Path.GetFileNameWithoutExtension(filePath) : customName);

            var source = new InputSource
            {
                Id = id,
                SlotNumber = slotNumber,
                Name = name,
                ShortTag = "IMG",
                TechnicalSpec = $"{width}x{height} · IMAGE",
                Kind = SourceKind.Image,
                HasAudio = false,
                IsSystemSource = false,
                FilePath = filePath,
                SourceWidth = width,
                SourceHeight = height
            };

            var entry = new DynamicSourceEntry(source, tex, srv, media: null, wgcCapture: null, camera: null, width, height, thumbnail);
            lock (_sourcesLock)
            {
                _dynamicSources[id] = entry;
            }

            _audioEngine?.RegisterSourceFeed(id, new SilenceSourceFeed(id));
            _logger.Info("Compositor", $"Immagine caricata [{id}]: '{name}' ({width}x{height})");
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
            _logger.Error("Compositor", $"Errore caricamento immagine '{filePath}'", ex);
            return new SourceOperationResult(false, null, $"Errore caricamento immagine: {ex.Message}");
        }
    }

    public IReadOnlyList<WindowCaptureTarget> GetCapturableWindows()
    {
        return Win32WindowEnumerator.EnumerateCapturableWindows();
    }

    public Task<IReadOnlyList<CameraDeviceInfo>> GetCameraDevicesAsync(CancellationToken ct = default)
    {
        return CameraDeviceEnumerator.EnumerateCamerasAsync(ct);
    }

    public async Task<SourceOperationResult> AddCameraSourceAsync(
        CameraDeviceInfo device,
        int slotNumber,
        CameraFormatOption? format = null,
        string? audioCaptureDeviceId = null,
        bool flipHorizontal = false,
        string? customName = null,
        string? preferredSourceId = null)
    {
        if (device is null || string.IsNullOrWhiteSpace(device.DeviceId))
        {
            return new SourceOperationResult(false, null, "Nessuna telecamera valida selezionata.");
        }

        string id = ResolveUniqueSourceId("cam", preferredSourceId);
        bool hasCustomAudio = !string.IsNullOrWhiteSpace(audioCaptureDeviceId) &&
                              audioCaptureDeviceId != AudioCaptureDeviceInfo.NoneDeviceId;

        WasapiCaptureAudioFeed? captureAudioFeed = null;
        MediaFoundationCameraSource? camera = null;

        try
        {
            if (hasCustomAudio)
            {
                captureAudioFeed = new WasapiCaptureAudioFeed(
                    id,
                    audioCaptureDeviceId!,
                    msg =>
                    {
                        _logger.Warn("CameraAudio", msg);
                        MediaAlert?.Invoke(msg);
                    });
            }

            camera = await MediaFoundationCameraSource.CreateAsync(
                id,
                device,
                format ?? device.RecommendedFormat,
                _deviceManager.Device,
                flipHorizontal,
                captureAudioFeed,
                OnLiveSourceSignalLost);

            string name = NormalizeSourceName(string.IsNullOrWhiteSpace(customName) ? device.DisplayName : customName);

            string audioLabel = hasCustomAudio ? "CAM+A" : "CAM";
            var source = new InputSource
            {
                Id = id,
                SlotNumber = slotNumber,
                Name = name,
                ShortTag = "CAM",
                TechnicalSpec = $"{camera.ActualResolutionLabel} · {audioLabel}",
                Kind = SourceKind.Camera,
                HasAudio = hasCustomAudio,
                IsSystemSource = false,
                SourceWidth = camera.TextureWidth,
                SourceHeight = camera.TextureHeight,
                DeviceId = device.DeviceId,
                CameraDisplayName = device.DisplayName,
                PreferredFormatId = (format ?? device.RecommendedFormat)?.FormatId,
                AudioCaptureDeviceId = hasCustomAudio ? audioCaptureDeviceId : null,
                FlipHorizontal = flipHorizontal,
                ActualResolutionLabel = camera.ActualResolutionLabel,
                IsSignalLost = false,
                IsOfflinePlaceholder = false
            };

            var entry = new DynamicSourceEntry(
                source,
                texture: null,
                srv: camera.ShaderResourceView,
                media: null,
                wgcCapture: null,
                camera: camera,
                camera.TextureWidth,
                camera.TextureHeight,
                thumbnailBgra: null);

            lock (_sourcesLock)
            {
                _dynamicSources[id] = entry;
            }

            if (captureAudioFeed is not null)
            {
                _audioEngine?.RegisterSourceFeed(id, captureAudioFeed);
            }
            else
            {
                _audioEngine?.RegisterSourceFeed(id, new SilenceSourceFeed(id));
            }

            _logger.Info("Camera", $"Telecamera attiva [{id}]: '{device.DisplayName}' ({camera.ActualResolutionLabel}, audio={hasCustomAudio})");
            return new SourceOperationResult(true, source, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            camera?.Dispose();
            if (camera is null)
            {
                captureAudioFeed?.Dispose();
            }

            _logger.Warn("Camera", $"Accesso negato alla telecamera '{device.DisplayName}': {ex.Message}");
            return new SourceOperationResult(false, null, ex.Message);
        }
        catch (Exception ex)
        {
            camera?.Dispose();
            if (camera is null)
            {
                captureAudioFeed?.Dispose();
            }

            _logger.Error("Camera", $"Errore apertura telecamera '{device.DisplayName}'", ex);
            return new SourceOperationResult(false, null, $"Errore apertura telecamera '{device.DisplayName}': {ex.Message}");
        }
    }

    public SourceOperationResult AddOfflineCameraPlaceholder(
        string deviceId,
        string displayName,
        int slotNumber,
        string? preferredFormatId = null,
        string? audioCaptureDeviceId = null,
        bool flipHorizontal = false,
        string? customName = null,
        string? preferredSourceId = null)
    {
        string id = ResolveUniqueSourceId("cam", preferredSourceId);
        string safeDisplay = string.IsNullOrWhiteSpace(displayName) ? "TELECAMERA OFFLINE" : displayName.Trim();
        string name = NormalizeSourceName(string.IsNullOrWhiteSpace(customName) ? safeDisplay : customName);

        bool hasCustomAudio = !string.IsNullOrWhiteSpace(audioCaptureDeviceId) &&
                              audioCaptureDeviceId != AudioCaptureDeviceInfo.NoneDeviceId;

        var source = new InputSource
        {
            Id = id,
            SlotNumber = slotNumber,
            Name = name,
            ShortTag = "CAM",
            TechnicalSpec = "OFFLINE · CAM",
            Kind = SourceKind.Camera,
            HasAudio = hasCustomAudio,
            IsSystemSource = false,
            SourceWidth = _canvasWidth,
            SourceHeight = _canvasHeight,
            DeviceId = deviceId,
            CameraDisplayName = safeDisplay,
            PreferredFormatId = preferredFormatId,
            AudioCaptureDeviceId = hasCustomAudio ? audioCaptureDeviceId : null,
            FlipHorizontal = flipHorizontal,
            ActualResolutionLabel = "OFFLINE",
            IsSignalLost = true,
            IsOfflinePlaceholder = true
        };

        var entry = DynamicSourceEntry.CreateOfflinePlaceholder(
            source,
            _safeSlateSrv,
            flipHorizontal: flipHorizontal,
            captureCursor: false);

        lock (_sourcesLock)
        {
            _dynamicSources[id] = entry;
        }

        _audioEngine?.RegisterSourceFeed(id, new SilenceSourceFeed(id));
        _logger.Warn("Camera", $"Placeholder telecamera OFFLINE caricato [{id}]: '{safeDisplay}'");
        return new SourceOperationResult(true, source, null);
    }

    public void SetCameraFlipHorizontal(string sourceId, bool flipHorizontal)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.Camera is not null)
                {
                    entry.Camera.FlipHorizontal = flipHorizontal;
                }
                else if (entry.IsOfflinePlaceholder)
                {
                    entry.PlaceholderFlipHorizontal = flipHorizontal;
                }
            }
        }
    }

    public bool GetCameraFlipHorizontal(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.Camera is not null)
                {
                    return entry.Camera.FlipHorizontal;
                }

                if (entry.IsOfflinePlaceholder)
                {
                    return entry.PlaceholderFlipHorizontal;
                }
            }
        }

        return false;
    }

    public string? GetCameraActualResolutionLabel(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.Camera is not null)
                {
                    return entry.Camera.ActualResolutionLabel;
                }

                if (entry.IsOfflinePlaceholder)
                {
                    return "OFFLINE";
                }
            }
        }

        return null;
    }

    public async Task<SourceOperationResult> ReconnectCameraSourceAsync(string sourceId)
    {
        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry is null || entry.Source.Kind != SourceKind.Camera)
        {
            return new SourceOperationResult(false, null, "Sorgente telecamera non trovata.");
        }

        if (entry.Camera is not null)
        {
            var (success, error) = await entry.Camera.ReconnectAsync();
            if (success)
            {
                _logger.Info("Camera", $"Telecamera riconnessa [{sourceId}]: '{entry.Source.Name}'");
            }
            else
            {
                _logger.Warn("Camera", $"Riconnessione telecamera fallita [{sourceId}]: {error}");
            }

            return success
                ? new SourceOperationResult(true, entry.Source, null)
                : new SourceOperationResult(false, entry.Source, error ?? "Riconnessione telecamera non riuscita.");
        }

        // Riconnessione da placeholder OFFLINE (es. progetto aperto con camera scollegata e poi ricollegata)
        IReadOnlyList<CameraDeviceInfo> cameras = await CameraDeviceEnumerator.EnumerateCamerasAsync();
        CameraDeviceInfo? match = null;

        if (!string.IsNullOrWhiteSpace(entry.Source.DeviceId))
        {
            match = cameras.FirstOrDefault(c => string.Equals(c.DeviceId, entry.Source.DeviceId, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null && !string.IsNullOrWhiteSpace(entry.Source.CameraDisplayName))
        {
            match = cameras.FirstOrDefault(c => string.Equals(c.DisplayName, entry.Source.CameraDisplayName, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            return new SourceOperationResult(
                false,
                entry.Source,
                $"Telecamera '{entry.Source.CameraDisplayName ?? entry.Source.Name}' non ancora collegata.");
        }

        CameraFormatOption? preferredFormat = !string.IsNullOrWhiteSpace(entry.Source.PreferredFormatId)
            ? match.SupportedFormats.FirstOrDefault(f => string.Equals(f.FormatId, entry.Source.PreferredFormatId, StringComparison.OrdinalIgnoreCase))
            : null;

        bool flipH = entry.PlaceholderFlipHorizontal;
        string? audioDevId = entry.Source.AudioCaptureDeviceId;
        bool hasCustomAudio = !string.IsNullOrWhiteSpace(audioDevId) &&
                              audioDevId != AudioCaptureDeviceInfo.NoneDeviceId;

        WasapiCaptureAudioFeed? captureAudioFeed = null;
        MediaFoundationCameraSource? camera = null;
        try
        {
            if (hasCustomAudio)
            {
                captureAudioFeed = new WasapiCaptureAudioFeed(
                    sourceId,
                    audioDevId!,
                    msg =>
                    {
                        _logger.Warn("CameraAudio", msg);
                        MediaAlert?.Invoke(msg);
                    });
            }

            camera = await MediaFoundationCameraSource.CreateAsync(
                sourceId,
                match,
                preferredFormat ?? match.RecommendedFormat,
                _deviceManager.Device,
                flipH,
                captureAudioFeed,
                OnLiveSourceSignalLost);

            string audioLabel = hasCustomAudio ? "CAM+A" : "CAM";
            var updatedSource = entry.Source with
            {
                TechnicalSpec = $"{camera.ActualResolutionLabel} · {audioLabel}",
                SourceWidth = camera.TextureWidth,
                SourceHeight = camera.TextureHeight,
                DeviceId = match.DeviceId,
                CameraDisplayName = match.DisplayName,
                PreferredFormatId = (preferredFormat ?? match.RecommendedFormat)?.FormatId,
                FlipHorizontal = flipH,
                ActualResolutionLabel = camera.ActualResolutionLabel,
                IsSignalLost = false,
                IsOfflinePlaceholder = false
            };

            var newEntry = new DynamicSourceEntry(
                updatedSource,
                texture: null,
                srv: camera.ShaderResourceView,
                media: null,
                wgcCapture: null,
                camera: camera,
                camera.TextureWidth,
                camera.TextureHeight,
                thumbnailBgra: null);

            lock (_sourcesLock)
            {
                if (!_dynamicSources.ContainsKey(sourceId))
                {
                    camera.Dispose();
                    return new SourceOperationResult(false, null, "Sorgente rimossa durante la riconnessione.");
                }

                _dynamicSources[sourceId] = newEntry;
            }

            if (captureAudioFeed is not null)
            {
                _audioEngine?.RegisterSourceFeed(sourceId, captureAudioFeed);
            }
            else
            {
                _audioEngine?.RegisterSourceFeed(sourceId, new SilenceSourceFeed(sourceId));
            }

            _logger.Info("Camera", $"Placeholder telecamera riconnesso [{sourceId}]: '{match.DisplayName}' ({camera.ActualResolutionLabel})");
            return new SourceOperationResult(true, updatedSource, null);
        }
        catch (Exception ex)
        {
            camera?.Dispose();
            if (camera is null)
            {
                captureAudioFeed?.Dispose();
            }

            _logger.Error("Camera", $"Riconnessione placeholder telecamera fallita [{sourceId}]", ex);
            return new SourceOperationResult(false, entry.Source, $"Riconnessione telecamera fallita: {ex.Message}");
        }
    }

    public SourceOperationResult AddWindowCaptureSource(
        WindowCaptureTarget target,
        int slotNumber,
        bool captureCursor = false,
        string? customName = null,
        string? preferredSourceId = null)
    {
        if (target is null || target.Handle == nint.Zero)
        {
            return new SourceOperationResult(false, null, "Nessuna finestra valida selezionata.");
        }

        WgcWindowCaptureSource? wgc = null;
        try
        {
            string id = ResolveUniqueSourceId("app", preferredSourceId);
            wgc = new WgcWindowCaptureSource(
                id,
                target,
                _deviceManager.Device,
                captureCursor,
                OnLiveSourceSignalLost);

            string defaultName = string.IsNullOrWhiteSpace(target.ProcessName)
                ? target.Title
                : $"{target.ProcessName} · {target.Title}";
            string name = NormalizeSourceName(string.IsNullOrWhiteSpace(customName) ? defaultName : customName);

            var source = new InputSource
            {
                Id = id,
                SlotNumber = slotNumber,
                Name = name,
                ShortTag = "APP",
                TechnicalSpec = $"{wgc.TextureWidth}x{wgc.TextureHeight} · WGC",
                Kind = SourceKind.AppCapture,
                HasAudio = false,
                IsSystemSource = false,
                SourceWidth = wgc.TextureWidth,
                SourceHeight = wgc.TextureHeight,
                WindowHandle = target.Handle,
                WindowProcessName = target.ProcessName,
                WindowTitle = target.Title,
                CaptureCursor = captureCursor,
                IsSignalLost = false,
                IsOfflinePlaceholder = false
            };

            var entry = new DynamicSourceEntry(
                source,
                texture: null,
                srv: wgc.ShaderResourceView,
                media: null,
                wgcCapture: wgc,
                camera: null,
                wgc.TextureWidth,
                wgc.TextureHeight,
                thumbnailBgra: null);

            lock (_sourcesLock)
            {
                _dynamicSources[id] = entry;
            }

            // Audio silenzioso dedicato per non sporcare la catena WASAPI
            _audioEngine?.RegisterSourceFeed(id, new SilenceSourceFeed(id));
            _logger.Info("WGC", $"Cattura finestra attiva [{id}]: '{target.ProcessName}' — '{target.Title}' ({wgc.TextureWidth}x{wgc.TextureHeight})");
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
            wgc?.Dispose();
            _logger.Error("WGC", $"Errore cattura finestra '{target.ProcessName} - {target.Title}'", ex);
            return new SourceOperationResult(false, null, $"Errore cattura finestra WGC: {ex.Message}");
        }
    }

    public SourceOperationResult AddOfflineWindowCapturePlaceholder(
        string processName,
        string windowTitle,
        int slotNumber,
        bool captureCursor = false,
        string? customName = null,
        string? preferredSourceId = null)
    {
        string id = ResolveUniqueSourceId("app", preferredSourceId);
        string safeProc = processName?.Trim() ?? string.Empty;
        string safeTitle = windowTitle?.Trim() ?? string.Empty;
        string defaultName = string.IsNullOrWhiteSpace(safeProc)
            ? (string.IsNullOrWhiteSpace(safeTitle) ? "FINESTRA OFFLINE" : safeTitle)
            : (string.IsNullOrWhiteSpace(safeTitle) ? safeProc : $"{safeProc} · {safeTitle}");
        string name = NormalizeSourceName(string.IsNullOrWhiteSpace(customName) ? defaultName : customName);

        var source = new InputSource
        {
            Id = id,
            SlotNumber = slotNumber,
            Name = name,
            ShortTag = "APP",
            TechnicalSpec = "OFFLINE · WGC",
            Kind = SourceKind.AppCapture,
            HasAudio = false,
            IsSystemSource = false,
            SourceWidth = _canvasWidth,
            SourceHeight = _canvasHeight,
            WindowHandle = null,
            WindowProcessName = safeProc,
            WindowTitle = safeTitle,
            CaptureCursor = captureCursor,
            IsSignalLost = true,
            IsOfflinePlaceholder = true
        };

        var entry = DynamicSourceEntry.CreateOfflinePlaceholder(
            source,
            _safeSlateSrv,
            flipHorizontal: false,
            captureCursor: captureCursor);

        lock (_sourcesLock)
        {
            _dynamicSources[id] = entry;
        }

        _audioEngine?.RegisterSourceFeed(id, new SilenceSourceFeed(id));
        _logger.Warn("WGC", $"Placeholder finestra OFFLINE caricato [{id}]: '{safeProc}' — '{safeTitle}'");
        return new SourceOperationResult(true, source, null);
    }

    public Task<SourceOperationResult> ReconnectWindowCaptureSourceAsync(string sourceId)
    {
        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry is null || entry.Source.Kind != SourceKind.AppCapture)
        {
            return Task.FromResult(new SourceOperationResult(false, null, "Sorgente cattura finestra non trovata."));
        }

        var windows = Win32WindowEnumerator.EnumerateCapturableWindows();
        string targetProc = entry.Source.WindowProcessName ?? string.Empty;
        string targetTitle = entry.Source.WindowTitle ?? string.Empty;

        WindowCaptureTarget? match = FindBestMatchingWindow(windows, targetProc, targetTitle);
        if (match is null)
        {
            return Task.FromResult(new SourceOperationResult(
                false,
                entry.Source,
                $"Finestra '{entry.Source.Name}' non trovata tra le finestre aperte."));
        }

        bool captureCursor = entry.WgcCapture?.CaptureCursor ?? entry.PlaceholderCaptureCursor;
        WgcWindowCaptureSource? newWgc = null;
        try
        {
            newWgc = new WgcWindowCaptureSource(
                sourceId,
                match,
                _deviceManager.Device,
                captureCursor,
                OnLiveSourceSignalLost);

            var updatedSource = entry.Source with
            {
                TechnicalSpec = $"{newWgc.TextureWidth}x{newWgc.TextureHeight} · WGC",
                SourceWidth = newWgc.TextureWidth,
                SourceHeight = newWgc.TextureHeight,
                WindowHandle = match.Handle,
                WindowProcessName = match.ProcessName,
                WindowTitle = match.Title,
                CaptureCursor = captureCursor,
                IsSignalLost = false,
                IsOfflinePlaceholder = false
            };

            var newEntry = new DynamicSourceEntry(
                updatedSource,
                texture: null,
                srv: newWgc.ShaderResourceView,
                media: null,
                wgcCapture: newWgc,
                camera: null,
                newWgc.TextureWidth,
                newWgc.TextureHeight,
                thumbnailBgra: null);

            DynamicSourceEntry? oldEntry = null;
            lock (_sourcesLock)
            {
                if (!_dynamicSources.TryGetValue(sourceId, out oldEntry))
                {
                    newWgc.Dispose();
                    return Task.FromResult(new SourceOperationResult(false, null, "Sorgente rimossa durante la riconnessione."));
                }

                _dynamicSources[sourceId] = newEntry;
                if (oldEntry.WgcCapture is not null)
                {
                    if (_running)
                    {
                        _pendingDisposals.Enqueue(oldEntry);
                    }
                    else
                    {
                        oldEntry.Dispose();
                    }
                }
            }

            _logger.Info("WGC", $"Cattura finestra riconnessa [{sourceId}]: '{match.ProcessName}' — '{match.Title}'");
            return Task.FromResult(new SourceOperationResult(true, updatedSource, null));
        }
        catch (Exception ex)
        {
            newWgc?.Dispose();
            _logger.Error("WGC", $"Errore riconnessione finestra [{sourceId}]", ex);
            return Task.FromResult(new SourceOperationResult(false, entry.Source, $"Riconnessione finestra fallita: {ex.Message}"));
        }
    }

    public void SetWindowCaptureCursor(string sourceId, bool captureCursor)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.WgcCapture is not null)
                {
                    entry.WgcCapture.SetCaptureCursor(captureCursor);
                }
                else if (entry.IsOfflinePlaceholder)
                {
                    entry.PlaceholderCaptureCursor = captureCursor;
                }
            }
        }
    }

    public bool GetWindowCaptureCursor(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.WgcCapture is not null)
                {
                    return entry.WgcCapture.CaptureCursor;
                }

                if (entry.IsOfflinePlaceholder)
                {
                    return entry.PlaceholderCaptureCursor;
                }
            }
        }

        return false;
    }

    public bool IsSourceSignalLost(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.IsOfflinePlaceholder)
                {
                    return true;
                }

                if (entry.WgcCapture is not null)
                {
                    return entry.WgcCapture.IsSignalLost;
                }

                if (entry.Camera is not null)
                {
                    return entry.Camera.IsSignalLost;
                }
            }
        }

        return false;
    }

    public bool RenameSource(string sourceId, string newName)
    {
        if (string.IsNullOrWhiteSpace(sourceId) ||
            string.IsNullOrWhiteSpace(newName) ||
            sourceId is SystemSourceProvider.SafeSlateId or SystemSourceProvider.TestBarsId)
        {
            return false;
        }

        string normalized = NormalizeSourceName(newName);
        InputSource? updated = null;

        lock (_sourcesLock)
        {
            if (!_dynamicSources.TryGetValue(sourceId, out var entry) || entry.Source.IsSystemSource)
            {
                return false;
            }

            updated = entry.Source with { Name = normalized };
            entry.Source = updated;
        }

        lock (_stateLock)
        {
            if (_previewSource?.Id == sourceId)
            {
                _previewSource = updated;
            }

            if (_programSource?.Id == sourceId)
            {
                _programSource = updated;
            }

            if (_transitionFromSource?.Id == sourceId)
            {
                _transitionFromSource = updated;
            }

            if (_transitionTargetSource?.Id == sourceId)
            {
                _transitionTargetSource = updated;
            }
        }

        _logger.Info("Compositor", $"Sorgente rinominata [{sourceId}] -> '{normalized}'");
        return true;
    }

    public void UpdateSourceSlotNumber(string sourceId, int slotNumber)
    {
        if (string.IsNullOrWhiteSpace(sourceId) || slotNumber <= 0)
        {
            return;
        }

        InputSource? updated = null;
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                updated = entry.Source with { SlotNumber = slotNumber };
                entry.Source = updated;
            }
        }

        if (updated is null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_previewSource?.Id == sourceId)
            {
                _previewSource = updated;
            }

            if (_programSource?.Id == sourceId)
            {
                _programSource = updated;
            }

            if (_transitionFromSource?.Id == sourceId)
            {
                _transitionFromSource = updated;
            }

            if (_transitionTargetSource?.Id == sourceId)
            {
                _transitionTargetSource = updated;
            }
        }
    }

    public void SetSourceInputGainDb(string sourceId, double gainDb)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        double clamped = Math.Clamp(gainDb, -24.0, 12.0);
        _audioEngine?.SetSourceInputGainDb(sourceId, clamped);

        InputSource? updated = null;
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                updated = entry.Source with { InputGainDb = clamped };
                entry.Source = updated;
            }
        }

        if (updated is null)
        {
            return;
        }

        lock (_stateLock)
        {
            if (_previewSource?.Id == sourceId)
            {
                _previewSource = updated;
            }

            if (_programSource?.Id == sourceId)
            {
                _programSource = updated;
            }

            if (_transitionFromSource?.Id == sourceId)
            {
                _transitionFromSource = updated;
            }

            if (_transitionTargetSource?.Id == sourceId)
            {
                _transitionTargetSource = updated;
            }
        }
    }

    public SourceOperationResult AddVideoSource(
        string filePath,
        int slotNumber,
        bool autoStartOnLive = true,
        MediaEndAction endAction = MediaEndAction.HoldLastFrame,
        string? customName = null,
        string? preferredSourceId = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new SourceOperationResult(false, null, "File video non trovato.");
        }

        if (!FFmpegBootstrap.EnsureInitialized(out string? ffmpegErr))
        {
            _logger.Warn("FFmpeg", ffmpegErr ?? FFmpegBootstrap.MissingDllMessage);
            return new SourceOperationResult(false, null, ffmpegErr ?? FFmpegBootstrap.MissingDllMessage);
        }

        FFmpegMediaSource? media = null;
        try
        {
            string id = ResolveUniqueSourceId("vid", preferredSourceId);
            media = new FFmpegMediaSource(
                id,
                filePath,
                _deviceManager.Device,
                OnMediaEndFadeToSafeSlate,
                OnMediaRuntimeError)
            {
                AutoStartOnLive = autoStartOnLive,
                EndAction = endAction
            };

            string name = NormalizeSourceName(
                string.IsNullOrWhiteSpace(customName) ? Path.GetFileNameWithoutExtension(filePath) : customName);

            string audioLabel = media.HasAudio ? "A/V" : "VIDEO";
            var source = new InputSource
            {
                Id = id,
                SlotNumber = slotNumber,
                Name = name,
                ShortTag = "VID",
                TechnicalSpec = $"{media.OriginalWidth}x{media.OriginalHeight} · {audioLabel}",
                Kind = SourceKind.Media,
                HasAudio = media.HasAudio,
                IsSystemSource = false,
                FilePath = filePath,
                AutoStartOnLive = autoStartOnLive,
                EndAction = endAction,
                SourceWidth = media.OriginalWidth,
                SourceHeight = media.OriginalHeight
            };

            var entry = new DynamicSourceEntry(
                source,
                texture: null,
                srv: media.ShaderResourceView,
                media: media,
                wgcCapture: null,
                camera: null,
                media.OriginalWidth,
                media.OriginalHeight,
                media.ThumbnailBgra);

            lock (_sourcesLock)
            {
                _dynamicSources[id] = entry;
            }

            _audioEngine?.RegisterSourceFeed(id, media.AudioFeed);
            _logger.Info("FFmpeg", $"Video caricato [{id}]: '{name}' ({media.OriginalWidth}x{media.OriginalHeight}, audio={media.HasAudio})");
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
            media?.Dispose();
            _logger.Error("FFmpeg", $"Errore caricamento video '{filePath}'", ex);
            return new SourceOperationResult(false, null, $"Errore caricamento video: {ex.Message}");
        }
    }

    public void ClearUserSources()
    {
        // 1. Riporta immediatamente PVW e PGM su SAFE SLATE annullando eventuali transizioni attive
        AudioSwitcherSyncState syncState;
        long syncVersion;
        lock (_stateLock)
        {
            var safe = _safeSlateSource;
            if (safe is not null)
            {
                _programSource = safe;
                _previewSource = safe;
            }

            _transitionFromSource = null;
            _transitionTargetSource = null;
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 1.0;
            _isTransitioning = false;

            if (!string.IsNullOrEmpty(_pipConfig.SourceId) &&
                _pipConfig.SourceId != SystemSourceProvider.SafeSlateId &&
                _pipConfig.SourceId != SystemSourceProvider.TestBarsId)
            {
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
                _pipFadeProgress = 0.0;
                _pipConfig = _pipConfig with { SourceId = null };
            }

            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);

        List<DynamicSourceEntry> toDispose;
        lock (_sourcesLock)
        {
            if (_dynamicSources.Count == 0 && _pendingDisposals.Count == 0)
            {
                return;
            }

            toDispose = [.. _dynamicSources.Values];
            _dynamicSources.Clear();

            foreach (var entry in toDispose)
            {
                _audioEngine?.UnregisterSourceFeed(entry.Source.Id);
            }

            if (_running)
            {
                _disposalsDrainedEvent.Reset();
                foreach (var entry in toDispose)
                {
                    _pendingDisposals.Enqueue(entry);
                }
            }
        }

        if (_running)
        {
            // Attende il drenaggio deterministico sul thread compositor D3D11 (zero COM/texture leak)
            _disposalsDrainedEvent.Wait(1500);
        }
        else
        {
            foreach (var entry in toDispose)
            {
                entry.Dispose();
            }
        }

        _logger.Info("Compositor", $"Sorgenti utente ripulite ({toDispose.Count} sorgenti rilasciate in modo deterministico)");
    }

    public DiagnosticsSnapshot GetDiagnosticsSnapshot()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_diagLock)
        {
            if (_cachedDiagnostics is not null &&
                (now - _lastDiagnosticsTick) < Stopwatch.Frequency * 2L)
            {
                return _cachedDiagnostics;
            }

            double workingSetMb = 0.0;
            int handleCount = 0;
            try
            {
                _currentProcess.Refresh();
                workingSetMb = _currentProcess.WorkingSet64 / (1024.0 * 1024.0);
                handleCount = _currentProcess.HandleCount;
            }
            catch
            {
                // Ignora eventuali restrizioni OS sul processo
            }

            double managedMb = GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0);

            int dynamicTextures = 0;
            lock (_sourcesLock)
            {
                foreach (var entry in _dynamicSources.Values)
                {
                    if (!entry.IsOfflinePlaceholder)
                    {
                        dynamicTextures++;
                    }
                }
            }

            EngineTelemetry telemetry = Telemetry;
            int swapChainTextures = telemetry.IsOutputActive ? 1 : 0;
            int totalTextures = BaseCompositorTextureCount + swapChainTextures + dynamicTextures;

            _cachedDiagnostics = new DiagnosticsSnapshot(
                Uptime: _uptimeWatch.Elapsed,
                ManagedMemoryMb: managedMb,
                WorkingSetMb: workingSetMb,
                ProcessHandleCount: handleCount,
                ActiveD3DTextures: totalTextures,
                DroppedFrames: telemetry.DroppedFrames,
                LogFilePath: _logger.CurrentLogFilePath);
            _lastDiagnosticsTick = now;

            return _cachedDiagnostics;
        }
    }

    public bool RemoveSource(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId) ||
            sourceId == SystemSourceProvider.SafeSlateId ||
            sourceId == SystemSourceProvider.TestBarsId)
        {
            return false;
        }

        // Regola di sicurezza: se la sorgente è in PGM, PVW, Transizione attiva o PiP, riporta in sicurezza
        bool pipAutoDisabled = false;
        AudioSwitcherSyncState syncState;
        long syncVersion;
        lock (_stateLock)
        {
            var safe = _safeSlateSource;
            if (_isTransitioning)
            {
                if (_transitionTargetSource?.Id == sourceId)
                {
                    _programSource = safe;
                    _transitionFromSource = null;
                    _transitionTargetSource = null;
                    _transitionElapsedSeconds = 0.0;
                    _transitionProgress = 1.0;
                    _isTransitioning = false;
                }
                else if (_transitionFromSource?.Id == sourceId)
                {
                    _programSource = _transitionTargetSource ?? safe;
                    _transitionFromSource = null;
                    _transitionTargetSource = null;
                    _transitionElapsedSeconds = 0.0;
                    _transitionProgress = 1.0;
                    _isTransitioning = false;
                    if (_previewSource?.Id == _programSource?.Id)
                    {
                        _previewSource = safe;
                    }
                }
            }
            else if (_programSource?.Id == sourceId)
            {
                _programSource = safe;
            }

            if (_previewSource?.Id == sourceId)
            {
                _previewSource = safe;
            }

            if (_pipConfig.SourceId == sourceId)
            {
                pipAutoDisabled = _pipIsOnAir || _pipFadeProgress > 0.001;
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
                _pipFadeProgress = 0.0;
                _pipConfig = _pipConfig with { SourceId = null };
            }

            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);

        _audioEngine?.UnregisterSourceFeed(sourceId);

        DynamicSourceEntry? removed;
        lock (_sourcesLock)
        {
            if (!_dynamicSources.Remove(sourceId, out removed))
            {
                return false;
            }

            if (_running)
            {
                // Rilascio differito sul thread compositor D3D11 per garantire zero uso concorrente della SRV
                _pendingDisposals.Enqueue(removed);
            }
            else
            {
                removed.Dispose();
            }
        }

        _logger.Info("Compositor", $"Sorgente rimossa [{sourceId}]: '{removed.Source.Name}'");
        if (pipAutoDisabled)
        {
            string pipMsg = $"PiP disattivato automaticamente: sorgente '{removed.Source.Name}' rimossa dal deck";
            _logger.Warn("PiP", pipMsg);
            PipAlert?.Invoke(pipMsg);
        }

        return true;
    }

    public bool TryGetSourceThumbnail(string sourceId, out byte[] bgraPixels, out int width, out int height)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.WgcCapture is not null)
                {
                    return entry.WgcCapture.TryGetThumbnail(out bgraPixels, out width, out height);
                }

                if (entry.Camera is not null)
                {
                    return entry.Camera.TryGetThumbnail(out bgraPixels, out width, out height);
                }

                if (entry.ThumbnailBgra is not null)
                {
                    bgraPixels = entry.ThumbnailBgra;
                    width = ImageTextureLoader.ThumbnailWidth;
                    height = ImageTextureLoader.ThumbnailHeight;
                    return true;
                }
            }
        }

        bgraPixels = [];
        width = 0;
        height = 0;
        return false;
    }

    public long GetSourceThumbnailVersion(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                if (entry.WgcCapture is not null)
                {
                    return entry.WgcCapture.ThumbnailVersion;
                }

                if (entry.Camera is not null)
                {
                    return entry.Camera.ThumbnailVersion;
                }

                return entry.ThumbnailBgra is not null ? 1 : 0;
            }
        }

        return 0;
    }

    public void MediaPlay(string sourceId)
    {
        GetMediaSource(sourceId)?.Play();
    }

    public void MediaPause(string sourceId)
    {
        GetMediaSource(sourceId)?.Pause();
    }

    public void MediaStopAndReset(string sourceId)
    {
        GetMediaSource(sourceId)?.StopAndReset();
    }

    public void MediaSeek(string sourceId, TimeSpan position)
    {
        GetMediaSource(sourceId)?.Seek(position);
    }

    public void MediaSetAutoStart(string sourceId, bool enabled)
    {
        var media = GetMediaSource(sourceId);
        if (media is not null)
        {
            media.AutoStartOnLive = enabled;
        }
    }

    public void MediaSetEndAction(string sourceId, MediaEndAction action)
    {
        var media = GetMediaSource(sourceId);
        if (media is not null)
        {
            media.EndAction = action;
        }
    }

    public MediaTransportState? GetMediaTransportState(string sourceId)
    {
        return GetMediaSource(sourceId)?.GetTransportState();
    }

    public void SetPreview(InputSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        AudioSwitcherSyncState syncState;
        long syncVersion;

        lock (_stateLock)
        {
            // Protezione durante FADE attivo (300-1000 ms): ignora il cambio PVW per impedire
            // sovrascritture del target o stati PGM == PVW allo swap finale flip-flop.
            if (_isTransitioning)
            {
                return;
            }

            _previewSource = source;
            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);
    }

    public void Cut()
    {
        string? enteredProgramId = null;
        string? leftProgramId = null;
        AudioSwitcherSyncState syncState;
        long syncVersion;

        lock (_stateLock)
        {
            if (_isTransitioning)
            {
                // Completa istantaneamente il FADE attivo in modo atomico:
                // Progress = 1.0, PGM = TransitionTo, PVW = TransitionFrom.
                leftProgramId = _transitionFromSource?.Id;
                CompleteActiveTransitionLocked();
                syncState = BuildAudioSyncStateLocked();
                syncVersion = ++_audioSyncVersion;
            }
            else
            {
                if (_previewSource is null)
                {
                    return;
                }

                var previousProgram = _programSource;
                var targetProgram = _previewSource;
                _programSource = targetProgram;
                if (previousProgram is not null)
                {
                    _previewSource = previousProgram;
                    if (previousProgram.Id != _programSource.Id)
                    {
                        leftProgramId = previousProgram.Id;
                    }
                }

                if (_programSource.Id != previousProgram?.Id)
                {
                    enteredProgramId = _programSource.Id;
                }

                _transitionFromSource = null;
                _transitionTargetSource = null;
                _transitionElapsedSeconds = 0.0;
                _transitionProgress = 1.0;
                _isTransitioning = false;

                syncState = BuildAudioSyncStateLocked();
                syncVersion = ++_audioSyncVersion;
            }
        }

        // Allinea subito il crossfade audio in WasapiAudioEngine senza attendere il prossimo frame video
        PublishAudioSyncState(in syncState, syncVersion);
        HandleAutoTransportOnProgramChange(enteredProgramId, leftProgramId);
    }

    public void StartFade(int durationMs)
    {
        string? enteredProgramId = null;
        AudioSwitcherSyncState syncState;
        long syncVersion;

        lock (_stateLock)
        {
            // Guardia rigorosa: se un FADE è già attivo, qualsiasi nuova chiamata (UI, Spazio, Web-Remote)
            // è un no-op puro che non altera Program, Preview, TransitionFrom/To né il crossfade audio.
            if (_isTransitioning)
            {
                return;
            }

            if (_previewSource is null)
            {
                return;
            }

            if (_programSource is null)
            {
                _programSource = _previewSource;
                _transitionFromSource = null;
                _transitionTargetSource = null;
                _transitionElapsedSeconds = 0.0;
                _transitionProgress = 1.0;
                _isTransitioning = false;
                return;
            }

            if (_previewSource.Id == _programSource.Id)
            {
                return;
            }

            // Congela sorgente uscente (TransitionFrom) ed entrante (TransitionTo);
            // lo swap flip-flop (PGM = target, PVW = previousProgram) avverrà una sola volta
            // in modo atomico al completamento (Progress >= 1.0) oppure su CUT immediato.
            _transitionFromSource = _programSource;
            _transitionTargetSource = _previewSource;
            enteredProgramId = _transitionTargetSource.Id;
            _transitionDurationSeconds = Math.Max(0.05, durationMs / 1000.0);
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 0.0;
            _isTransitioning = true;

            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);

        // Il nuovo video parte subito all'inizio del FADE; il vecchio andrà in Pause a fine FADE
        HandleAutoTransportOnProgramChange(enteredProgramId, leftProgramId: null);
    }

    public void ToggleFadeToBlack(int durationMs = 350)
    {
        lock (_stateLock)
        {
            _isFadeToBlack = !_isFadeToBlack;
            _ftbTarget = _isFadeToBlack ? 1.0 : 0.0;
            _ftbDurationSeconds = Math.Max(0.05, durationMs / 1000.0);
        }
    }

    public void AttachOutputWindow(nint hwnd, int width, int height)
    {
        if (hwnd == nint.Zero)
        {
            return;
        }

        lock (_outputCmdLock)
        {
            _detachRequested = false;
            Interlocked.Increment(ref _outputLifecycleGeneration);
            _pendingHwnd = hwnd;
            _pendingWidth = Math.Max(1, width);
            _pendingHeight = Math.Max(1, height);
            _pendingOutputCmd = OutputCommandKind.Attach;
        }
    }

    public void ResizeOutputWindow(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        lock (_outputCmdLock)
        {
            if (_pendingOutputCmd == OutputCommandKind.Attach)
            {
                _pendingWidth = width;
                _pendingHeight = height;
                return;
            }

            if (_pendingOutputCmd == OutputCommandKind.Detach)
            {
                return;
            }

            _pendingWidth = width;
            _pendingHeight = height;
            _pendingOutputCmd = OutputCommandKind.Resize;
        }
    }

    public void DetachOutputWindow()
    {
        // Accoda il rilascio SwapChain sul thread compositor senza mai bloccare il thread UI (< 1 ms)
        DetachOutputWindowCore(waitForCompletion: false);
    }

    private void DetachOutputWindowCore(bool waitForCompletion)
    {
        _detachRequested = true;
        Interlocked.Increment(ref _outputLifecycleGeneration);

        if (!_running)
        {
            if (waitForCompletion)
            {
                ReleaseOutputSwapChain();
            }

            return;
        }

        lock (_outputCmdLock)
        {
            if (waitForCompletion)
            {
                _detachCompletedEvent.Reset();
            }

            _pendingHwnd = nint.Zero;
            _pendingOutputCmd = OutputCommandKind.Detach;
        }

        if (waitForCompletion)
        {
            _detachCompletedEvent.Wait(500);
        }
    }

    public bool TryCopyPreviewFrame(Span<byte> destinationBgra, ref long lastSequence, out PreviewFrameData frameInfo)
    {
        lock (_pvwFrameLock)
        {
            if (_pvwSequence == 0 || _pvwSequence == lastSequence || destinationBgra.Length < _pvwCpuBuffer.Length)
            {
                frameInfo = default;
                return false;
            }

            _pvwCpuBuffer.AsSpan().CopyTo(destinationBgra);
            lastSequence = _pvwSequence;
            frameInfo = new PreviewFrameData(PreviewWidth, PreviewHeight, PreviewWidth * 4, _pvwSequence);
            return true;
        }
    }

    public bool TryCopyProgramFrame(Span<byte> destinationBgra, ref long lastSequence, out PreviewFrameData frameInfo)
    {
        lock (_pgmFrameLock)
        {
            if (_pgmSequence == 0 || _pgmSequence == lastSequence || destinationBgra.Length < _pgmCpuBuffer.Length)
            {
                frameInfo = default;
                return false;
            }

            _pgmCpuBuffer.AsSpan().CopyTo(destinationBgra);
            lastSequence = _pgmSequence;
            frameInfo = new PreviewFrameData(PreviewWidth, PreviewHeight, PreviewWidth * 4, _pgmSequence);
            return true;
        }
    }

    private void OnMediaRuntimeError(string sourceId, string errorMessage)
    {
        string label = sourceId;
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
                label = entry.Source.Name;
            }
        }

        _logger.Warn("Media", $"Errore runtime media '{label}' [{sourceId}]: {errorMessage}");
        MediaAlert?.Invoke($"Errore media '{label}': {errorMessage}");
    }

    private void OnMediaEndFadeToSafeSlate(string sourceId)
    {
        AudioSwitcherSyncState syncState;
        long syncVersion;

        lock (_stateLock)
        {
            if (_programSource?.Id != sourceId || _safeSlateSource is null || _isTransitioning)
            {
                return;
            }

            _transitionFromSource = _programSource;
            _transitionTargetSource = _safeSlateSource;
            _transitionDurationSeconds = 0.5;
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 0.0;
            _isTransitioning = true;

            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);
    }

    private void HandleAutoTransportOnProgramChange(string? enteredProgramId, string? leftProgramId)
    {
        if (!string.IsNullOrEmpty(leftProgramId) && leftProgramId != enteredProgramId)
        {
            var oldMedia = GetMediaSource(leftProgramId);
            if (oldMedia is not null && oldMedia.AutoStartOnLive)
            {
                oldMedia.Pause();
            }
        }

        if (!string.IsNullOrEmpty(enteredProgramId))
        {
            var newMedia = GetMediaSource(enteredProgramId);
            if (newMedia is not null && newMedia.AutoStartOnLive)
            {
                newMedia.RestartAndPlay();
            }
        }
    }

    private void OnLiveSourceSignalLost(string sourceId, string reason)
    {
        bool fellBackFromProgram = false;
        bool pipAutoDisabled = false;
        AudioSwitcherSyncState syncState;
        long syncVersion;

        lock (_stateLock)
        {
            var safe = _safeSlateSource;
            if (safe is not null)
            {
                if (_isTransitioning)
                {
                    if (_transitionTargetSource?.Id == sourceId)
                    {
                        _programSource = safe;
                        _transitionFromSource = null;
                        _transitionTargetSource = null;
                        _transitionElapsedSeconds = 0.0;
                        _transitionProgress = 1.0;
                        _isTransitioning = false;
                        fellBackFromProgram = true;
                    }
                    else if (_transitionFromSource?.Id == sourceId)
                    {
                        _programSource = _transitionTargetSource ?? safe;
                        _transitionFromSource = null;
                        _transitionTargetSource = null;
                        _transitionElapsedSeconds = 0.0;
                        _transitionProgress = 1.0;
                        _isTransitioning = false;
                        if (_previewSource?.Id == _programSource?.Id)
                        {
                            _previewSource = safe;
                        }
                    }
                }
                else if (_programSource?.Id == sourceId)
                {
                    _programSource = safe;
                    fellBackFromProgram = true;
                }
            }

            if (_pipConfig.SourceId == sourceId && (_pipIsOnAir || _pipFadeTarget > 0.0))
            {
                _pipIsOnAir = false;
                _pipFadeTarget = 0.0;
                pipAutoDisabled = true;
            }

            syncState = BuildAudioSyncStateLocked();
            syncVersion = ++_audioSyncVersion;
        }

        PublishAudioSyncState(in syncState, syncVersion);

        string message = fellBackFromProgram
            ? $"{reason} — Program riportato in sicurezza su SAFE SLATE"
            : reason;

        if (pipAutoDisabled)
        {
            message = $"{message} · PiP disattivato con fade sicuro";
            _logger.Warn("PiP", $"PiP disattivato automaticamente per perdita segnale [{sourceId}]: {reason}");
            PipAlert?.Invoke($"PiP disattivato in sicurezza: segnale sorgente perso ({reason})");
        }

        _logger.Warn("Signal", $"Segnale perso [{sourceId}]: {message}");
        SourceSignalLost?.Invoke(sourceId, message);
    }

    private FFmpegMediaSource? GetMediaSource(string sourceId)
    {
        lock (_sourcesLock)
        {
            return _dynamicSources.TryGetValue(sourceId, out var entry) ? entry.Media : null;
        }
    }

    private void RenderLoop()
    {
        try
        {
            double freq = Stopwatch.Frequency;
            long lastFrameStart = Stopwatch.GetTimestamp();
            long pacingAnchorTick = lastFrameStart;
            long pacedFrameIndex = 0;

            long previewIntervalTicks = (long)Math.Round(freq / PreviewReadbackTargetFps);
            long previewToleranceTicks = (long)Math.Round(freq * PreviewReadbackToleranceSeconds);
            long nextPreviewReadbackTick = lastFrameStart;

            long statsWindowStart = lastFrameStart;
            int framesInWindow = 0;
            double workMsAccumulator = 0.0;
            long droppedFrames = 0;
            long frameCounter = 0;
            int lastFpsGeneration = _fpsChangeGeneration;

            while (_running)
            {
                int currentFpsGen = _fpsChangeGeneration;
                int targetFps = _targetFps;
                double targetFrameSeconds = 1.0 / targetFps;

                long frameStart = Stopwatch.GetTimestamp();
                if (currentFpsGen != lastFpsGeneration)
                {
                    lastFpsGeneration = currentFpsGen;
                    pacingAnchorTick = frameStart;
                    pacedFrameIndex = 0;
                    nextPreviewReadbackTick = frameStart;
                    statsWindowStart = frameStart;
                    framesInWindow = 0;
                    workMsAccumulator = 0.0;
                }

                double deltaSeconds = Math.Clamp((frameStart - lastFrameStart) / freq, 0.001, 0.1);
                lastFrameStart = frameStart;

                if (frameCounter > 15 && deltaSeconds > targetFrameSeconds * 1.55)
                {
                    droppedFrames++;
                }

                ProcessPendingOutputCommands();
                ProcessPendingSourceDisposals();

                RenderSnapshot snapshot = AdvanceAndSnapshotState(
                    deltaSeconds,
                    out string? completedOutgoingId,
                    out AudioSwitcherSyncState audioSyncState,
                    out long audioSyncVersion);
                if (!string.IsNullOrEmpty(completedOutgoingId))
                {
                    HandleAutoTransportOnProgramChange(enteredProgramId: null, leftProgramId: completedOutgoingId);
                }

                PublishAudioSyncState(in audioSyncState, audioSyncVersion);

                // Cadenza di readback PVW/PGM governata dal tempo reale (Stopwatch) per fluidità identica
                // sia con OUTPUT LIVE spento (50/60 Hz) sia con OUTPUT LIVE acceso (qualsiasi refresh monitor)
                bool shouldReadbackPreviews = false;
                if (frameStart >= nextPreviewReadbackTick - previewToleranceTicks)
                {
                    shouldReadbackPreviews = true;
                    nextPreviewReadbackTick += previewIntervalTicks;
                    if (nextPreviewReadbackTick < frameStart)
                    {
                        nextPreviewReadbackTick = frameStart + previewIntervalTicks;
                    }
                }

                long gpuStart = Stopwatch.GetTimestamp();
                try
                {
                    RenderFrameOnGpu(snapshot, readbackPreviews: shouldReadbackPreviews);
                }
                catch (Exception ex)
                {
                    _logger.Error("Compositor", "Errore durante RenderFrameOnGpu — recupero sicuro del frame", ex);
                    if (_outputSwapChain is not null)
                    {
                        ReleaseOutputSwapChain();
                        OutputFaulted?.Invoke($"Errore GPU durante compositing output: {ex.Message}");
                    }
                }
                long gpuEnd = Stopwatch.GetTimestamp();

                bool outputActive = PresentOutputIfAttached();
                long frameWorkEnd = Stopwatch.GetTimestamp();

                double workMs = ((gpuEnd - gpuStart) / freq) * 1000.0;
                workMsAccumulator += workMs;
                framesInWindow++;
                frameCounter++;

                double statsElapsed = (frameWorkEnd - statsWindowStart) / freq;
                if (statsElapsed >= 0.45)
                {
                    double fps = framesInWindow / statsElapsed;
                    double avgWorkMs = workMsAccumulator / framesInWindow;

                    lock (_stateLock)
                    {
                        _telemetry = new EngineTelemetry(
                            Fps: fps,
                            FrameTimeMs: avgWorkMs,
                            DroppedFrames: droppedFrames,
                            GpuAdapterName: _deviceManager.GpuAdapterName,
                            CanvasWidth: _canvasWidth,
                            CanvasHeight: _canvasHeight,
                            IsOutputActive: outputActive,
                            IsHardwareAccelerated: _deviceManager.IsHardwareAccelerated);
                    }

                    statsWindowStart = frameWorkEnd;
                    framesInWindow = 0;
                    workMsAccumulator = 0.0;
                }

                if (!outputActive)
                {
                    long stepTicks = (long)Math.Round(freq / targetFps);
                    pacedFrameIndex++;
                    long nextTargetTick = pacingAnchorTick + (long)Math.Round(pacedFrameIndex * (freq / targetFps));

                    long now = Stopwatch.GetTimestamp();
                    if (nextTargetTick < now - stepTicks)
                    {
                        pacingAnchorTick = now;
                        pacedFrameIndex = 0;
                        nextTargetTick = now;
                    }

                    WaitUntilTick(nextTargetTick, freq);
                }
                else
                {
                    pacingAnchorTick = Stopwatch.GetTimestamp();
                    pacedFrameIndex = 0;
                }
            }
        }
        finally
        {
            ReleaseOutputSwapChain();
            ProcessPendingSourceDisposals();
            _disposalsDrainedEvent.Set();
            _detachCompletedEvent.Set();
        }
    }

    private void ProcessPendingSourceDisposals()
    {
        bool disposedAny = false;
        while (true)
        {
            DynamicSourceEntry? entry;
            lock (_sourcesLock)
            {
                if (_pendingDisposals.Count == 0)
                {
                    break;
                }

                entry = _pendingDisposals.Dequeue();
            }

            try
            {
                entry.Dispose();
            }
            catch (Exception ex)
            {
                _logger.Warn("Compositor", $"Errore rilascio risorsa sorgente '{entry.Source.Id}': {ex.Message}");
            }

            disposedAny = true;
        }

        if (disposedAny)
        {
            _deviceManager.Context.Flush();
        }

        _disposalsDrainedEvent.Set();
    }

    private void WaitUntilTick(long targetTick, double freq)
    {
        const double HighResWaitThresholdMs = 1.2;
        const double HighResSpinMarginMs = 0.75;
        const double FallbackSleepThresholdMs = 2.2;

        nint timerHandle = Volatile.Read(ref _pacingTimerHandle);

        while (_running)
        {
            long now = Stopwatch.GetTimestamp();
            double remainingMs = ((targetTick - now) / freq) * 1000.0;
            if (remainingMs <= 0.0)
            {
                break;
            }

            if (timerHandle != nint.Zero)
            {
                if (remainingMs > HighResWaitThresholdMs)
                {
                    double sleepMs = remainingMs - HighResSpinMarginMs;
                    long dueTime100Ns = -(long)(sleepMs * 10_000.0);
                    if (dueTime100Ns < 0 &&
                        NativeTime.SetWaitableTimer(timerHandle, ref dueTime100Ns, 0, nint.Zero, nint.Zero, false))
                    {
                        uint waitTimeoutMs = (uint)Math.Clamp((int)Math.Ceiling(sleepMs) + 50, 10, 500);
                        _ = NativeTime.WaitForSingleObject(timerHandle, waitTimeoutMs);
                        continue;
                    }

                    if (remainingMs > FallbackSleepThresholdMs)
                    {
                        Thread.Sleep(1);
                        continue;
                    }
                }
            }
            else if (remainingMs > FallbackSleepThresholdMs)
            {
                Thread.Sleep(1);
                continue;
            }

            Thread.SpinWait(40);
        }
    }

    private static nint CreateHighResWaitableTimer()
    {
        try
        {
            nint handle = NativeTime.CreateWaitableTimerEx(
                nint.Zero,
                null,
                NativeTime.CreateWaitableTimerHighResolution,
                NativeTime.TimerAllAccess);
            return handle == new nint(-1) ? nint.Zero : handle;
        }
        catch
        {
            return nint.Zero;
        }
    }

    private RenderSnapshot AdvanceAndSnapshotState(
        double deltaSeconds,
        out string? completedOutgoingId,
        out AudioSwitcherSyncState audioSyncState,
        out long audioSyncVersion)
    {
        completedOutgoingId = null;

        lock (_stateLock)
        {
            _syncPhaseSeconds += deltaSeconds;

            if (_isTransitioning)
            {
                _transitionElapsedSeconds += deltaSeconds;
                double progress = Math.Clamp(_transitionElapsedSeconds / _transitionDurationSeconds, 0.0, 1.0);
                _transitionProgress = progress;

                if (progress >= 1.0)
                {
                    completedOutgoingId = _transitionFromSource?.Id;
                    CompleteActiveTransitionLocked();
                }
            }

            if (Math.Abs(_fadeToBlackAmount - _ftbTarget) > 0.0001)
            {
                double step = deltaSeconds / _ftbDurationSeconds;
                _fadeToBlackAmount = _fadeToBlackAmount < _ftbTarget
                    ? Math.Min(_ftbTarget, _fadeToBlackAmount + step)
                    : Math.Max(_ftbTarget, _fadeToBlackAmount - step);
            }

            if (Math.Abs(_dskFadeProgress - _dskFadeTarget) > 0.0001)
            {
                double dskStep = deltaSeconds / _dskFadeDurationSeconds;
                _dskFadeProgress = _dskFadeProgress < _dskFadeTarget
                    ? Math.Min(_dskFadeTarget, _dskFadeProgress + dskStep)
                    : Math.Max(_dskFadeTarget, _dskFadeProgress - dskStep);
            }

            if (Math.Abs(_pipFadeProgress - _pipFadeTarget) > 0.0001)
            {
                double pipStep = deltaSeconds / _pipFadeDurationSeconds;
                _pipFadeProgress = _pipFadeProgress < _pipFadeTarget
                    ? Math.Min(_pipFadeTarget, _pipFadeProgress + pipStep)
                    : Math.Max(_pipFadeTarget, _pipFadeProgress - pipStep);
            }

            bool dskTransitioning = Math.Abs(_dskFadeProgress - _dskFadeTarget) > 0.0005;
            DskState dskSnap = _dskState with
            {
                FadeProgress = _dskFadeProgress,
                IsTransitioning = dskTransitioning
            };
            _dskState = dskSnap;

            double cycle = (_syncPhaseSeconds / 1.5) % 2.0;
            float syncPos = (float)(cycle <= 1.0 ? cycle : 2.0 - cycle);

            audioSyncState = BuildAudioSyncStateLocked();
            audioSyncVersion = ++_audioSyncVersion;

            return new RenderSnapshot(
                PreviewId: _previewSource?.Id,
                ProgramId: _programSource?.Id,
                OutgoingId: _transitionFromSource?.Id,
                TransitionTargetId: _transitionTargetSource?.Id,
                PreviewKind: _previewSource?.Kind ?? SourceKind.SafeSlate,
                ProgramKind: _programSource?.Kind ?? SourceKind.SafeSlate,
                OutgoingKind: _transitionFromSource?.Kind,
                TransitionTargetKind: _transitionTargetSource?.Kind,
                TransitionProgress: (float)_transitionProgress,
                IsTransitioning: _isTransitioning,
                FadeToBlackAmount: (float)_fadeToBlackAmount,
                SyncCursorPos: syncPos,
                DskState: dskSnap,
                DskFadeProgress: (float)_dskFadeProgress,
                PipConfig: _pipConfig,
                PipFadeProgress: (float)_pipFadeProgress,
                KhTimerState: _khTimerState);
        }
    }

    private void CompleteActiveTransitionLocked()
    {
        var previousProgram = _transitionFromSource;
        var targetProgram = _transitionTargetSource;

        if (targetProgram is not null)
        {
            _programSource = targetProgram;
        }

        if (previousProgram is not null)
        {
            _previewSource = previousProgram;
        }

        _transitionFromSource = null;
        _transitionTargetSource = null;
        _transitionElapsedSeconds = _transitionDurationSeconds;
        _transitionProgress = 1.0;
        _isTransitioning = false;
    }

    private AudioSwitcherSyncState BuildAudioSyncStateLocked()
    {
        if (_isTransitioning && _transitionFromSource is not null && _transitionTargetSource is not null)
        {
            return new AudioSwitcherSyncState(
                PreviewSourceId: _previewSource?.Id,
                ProgramSourceId: _transitionTargetSource.Id,
                OutgoingProgramSourceId: _transitionFromSource.Id,
                TransitionProgress: _transitionProgress,
                IsTransitioning: true,
                FadeToBlackAmount: _fadeToBlackAmount);
        }

        return new AudioSwitcherSyncState(
            PreviewSourceId: _previewSource?.Id,
            ProgramSourceId: _programSource?.Id,
            OutgoingProgramSourceId: null,
            TransitionProgress: 1.0,
            IsTransitioning: false,
            FadeToBlackAmount: _fadeToBlackAmount);
    }

    private void PublishAudioSyncState(in AudioSwitcherSyncState state, long version)
    {
        lock (_audioSyncPublishLock)
        {
            if (version < _lastPublishedAudioSyncVersion)
            {
                return;
            }

            _lastPublishedAudioSyncVersion = version;
            var handler = SwitcherStateUpdated;
            if (handler is not null)
            {
                handler.Invoke(state);
            }
            else
            {
                _audioEngine?.UpdateSwitcherState(in state);
            }
        }
    }

    private void RenderFrameOnGpu(RenderSnapshot s, bool readbackPreviews)
    {
        var ctx = _deviceManager.Context;

        // Drena a 60fps i frame GPU zero-copy di tutte le sorgenti finestra WGC attive
        UpdateActiveWgcSourcesOnGpuThread(ctx);

        // Aggiorna le texture DSK e KH Timer SOLO se dirty (zero lavoro sul loop 60fps a regime)
        _dskRenderer.UpdateDskIfDirty(ctx, s.DskState);
        _dskRenderer.UpdateTimerOverlayIfDirty(ctx, s.DskState.ShowKhTimerOnProgram, s.KhTimerState, s.DskState);

        // Carica eventuali nuovi frame video FFmpeg solo per le sorgenti visibili in questo frame
        var pvwTex = ResolveSourceTexture(ctx, s.PreviewId, s.PreviewKind);

        bool blending = s.IsTransitioning &&
                        s.OutgoingKind.HasValue &&
                        s.TransitionTargetKind.HasValue &&
                        s.TransitionProgress < 0.999f;
        string? idA = blending ? s.OutgoingId : s.ProgramId;
        SourceKind kindA = blending ? s.OutgoingKind!.Value : s.ProgramKind;
        string? idB = blending ? s.TransitionTargetId : s.ProgramId;
        SourceKind kindB = blending ? s.TransitionTargetKind!.Value : s.ProgramKind;

        var pgmTexA = ResolveSourceTexture(ctx, idA, kindA);
        var pgmTexB = ResolveSourceTexture(ctx, idB, kindB);

        // Configurazione pipeline comune (fullscreen triangle)
        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.RSSetState(_rasterizerState);
        ctx.VSSetShader(_vertexShader);
        ctx.PSSetSampler(0, _linearSampler);
        ctx.PSSetConstantBuffer(0, _constantBuffer);

        // 1. Render PREVIEW con aspect-fit
        ComputeAspectFitRect(pvwTex.Width, pvwTex.Height, _canvasWidth, _canvasHeight, out float pL, out float pT, out float pW, out float pH);
        var pvwParams = new CompositorConstantBuffer
        {
            MixFactor = 0.0f,
            FtbAmount = 0.0f,
            SyncCursorPos = s.SyncCursorPos,
            SourceAIsTestBars = s.PreviewKind == SourceKind.TestBars ? 1.0f : 0.0f,
            SourceBIsTestBars = 0.0f,
            DownscaleFilter = 0.0f,
            InvTargetWidth = 1.0f / _canvasWidth,
            InvTargetHeight = 1.0f / _canvasHeight,
            ContentLeft = 0.0f,
            ContentTop = 0.0f,
            ContentWidth = 1.0f,
            ContentHeight = 1.0f,
            SourceALeft = pL,
            SourceATop = pT,
            SourceAWidth = pW,
            SourceAHeight = pH,
            SourceBLeft = pL,
            SourceBTop = pT,
            SourceBWidth = pW,
            SourceBHeight = pH,
            SourceAFlipH = pvwTex.FlipHorizontal ? 1.0f : 0.0f,
            SourceBFlipH = pvwTex.FlipHorizontal ? 1.0f : 0.0f
        };

        DrawComposePass(ctx, _pvwRtv, _canvasWidth, _canvasHeight, pvwTex.Srv, pvwTex.Srv, dskSrv: null, timerSrv: null, pipSrv: null, captionSrv: null, in pvwParams);

        // 2. Render PROGRAM con ordine broadcast rigoroso:
        //    PGM (A/B crossfade) -> Layer PiP / LIS -> Layer DSK -> eventuale KH Timer -> Layer Captions -> FTB sopra tutto
        ComputeAspectFitRect(pgmTexA.Width, pgmTexA.Height, _canvasWidth, _canvasHeight, out float aL, out float aT, out float aW, out float aH);
        ComputeAspectFitRect(pgmTexB.Width, pgmTexB.Height, _canvasWidth, _canvasHeight, out float bL, out float bT, out float bW, out float bH);

        float mix = blending ? s.TransitionProgress : 0.0f;
        float dskOpacity = _dskRenderer.HasVisibleDskContent ? s.DskFadeProgress : 0.0f;
        float timerOpacity = (s.DskState.ShowKhTimerOnProgram && _dskRenderer.HasVisibleTimerContent) ? 1.0f : 0.0f;

        bool isLowerThirdOnAir = s.DskState.ActiveKind == DskOverlayKind.LowerThird &&
                                 _dskRenderer.HasVisibleDskContent &&
                                 (s.DskState.IsOnAir || s.DskFadeProgress > 0.01f);
        CaptionOverlayInput? captionInput = Volatile.Read(ref _captionOverlayInput);
        bool captionVisible = captionInput is not null &&
                              _captionRenderer.UpdateIfDirty(ctx, captionInput.State, captionInput.Settings, isLowerThirdOnAir);
        float captionOpacity = captionVisible ? 1.0f : 0.0f;

        ID3D11ShaderResourceView? pipSrv = null;
        float pipOpacity = 0.0f;
        float pipL = 0.0f, pipT = 0.0f, pipW = 0.0f, pipH = 0.0f;
        float pipBorderR = 0.18f, pipBorderG = 0.20f, pipBorderB = 0.23f;
        float pipBorderNormX = 0.0f, pipBorderNormY = 0.0f;
        float pipFlipH = 0.0f, pipIsTestBars = 0.0f;

        if (s.PipFadeProgress > 0.0005f &&
            TryResolvePipSourceTexture(ctx, s.PipConfig.SourceId, out ResolvedSourceTexture pipTex, out bool isPipBars))
        {
            pipSrv = pipTex.Srv;
            pipOpacity = s.PipFadeProgress;
            ComputePipRect(
                pipTex.Width,
                pipTex.Height,
                _canvasWidth,
                _canvasHeight,
                s.PipConfig,
                out pipL,
                out pipT,
                out pipW,
                out pipH);

            ParseHexColorRgb(s.PipConfig.BorderColorHex, out pipBorderR, out pipBorderG, out pipBorderB);
            float borderPx = Math.Clamp(s.PipConfig.BorderThicknessPx, 0, 4);
            pipBorderNormX = borderPx / _canvasWidth;
            pipBorderNormY = borderPx / _canvasHeight;
            pipFlipH = pipTex.FlipHorizontal ? 1.0f : 0.0f;
            pipIsTestBars = isPipBars ? 1.0f : 0.0f;
        }

        var pgmParams = new CompositorConstantBuffer
        {
            MixFactor = mix,
            FtbAmount = s.FadeToBlackAmount,
            SyncCursorPos = s.SyncCursorPos,
            SourceAIsTestBars = kindA == SourceKind.TestBars ? 1.0f : 0.0f,
            SourceBIsTestBars = kindB == SourceKind.TestBars ? 1.0f : 0.0f,
            DownscaleFilter = 0.0f,
            InvTargetWidth = 1.0f / _canvasWidth,
            InvTargetHeight = 1.0f / _canvasHeight,
            ContentLeft = 0.0f,
            ContentTop = 0.0f,
            ContentWidth = 1.0f,
            ContentHeight = 1.0f,
            SourceALeft = aL,
            SourceATop = aT,
            SourceAWidth = aW,
            SourceAHeight = aH,
            SourceBLeft = bL,
            SourceBTop = bT,
            SourceBWidth = bW,
            SourceBHeight = bH,
            SourceAFlipH = pgmTexA.FlipHorizontal ? 1.0f : 0.0f,
            SourceBFlipH = pgmTexB.FlipHorizontal ? 1.0f : 0.0f,
            DskOpacity = dskOpacity,
            TimerOverlayOpacity = timerOpacity,
            PipLeft = pipL,
            PipTop = pipT,
            PipWidth = pipW,
            PipHeight = pipH,
            PipCropLeft = (float)s.PipConfig.CropLeft,
            PipCropRight = (float)s.PipConfig.CropRight,
            PipCropTop = (float)s.PipConfig.CropTop,
            PipCropBottom = (float)s.PipConfig.CropBottom,
            PipBorderR = pipBorderR,
            PipBorderG = pipBorderG,
            PipBorderB = pipBorderB,
            PipOpacity = pipOpacity,
            PipBorderNormX = pipBorderNormX,
            PipBorderNormY = pipBorderNormY,
            PipFlipH = pipFlipH,
            PipIsTestBars = pipIsTestBars,
            CaptionOpacity = captionOpacity
        };

        DrawComposePass(
            ctx,
            _pgmRtv,
            _canvasWidth,
            _canvasHeight,
            pgmTexA.Srv,
            pgmTexB.Srv,
            _dskRenderer.DskSrv,
            _dskRenderer.TimerSrv,
            pipSrv,
            captionVisible ? _captionRenderer.CaptionSrv : null,
            in pgmParams);

        // 3. Downscale GPU 640x360 + ping-pong staging readback (~25-30fps, zero stall sul compositor)
        if (readbackPreviews)
        {
            UpdateUiPreviewReadback(ctx);
        }

        // 4. Presentazione Zero-Copy sulla OutputWindow SwapChain (se agganciata e non in fase di detach)
        bool hasActiveSwapChainTarget =
            _outputSwapChain is not null &&
            _outputBackBufferRtv is not null &&
            !_detachRequested &&
            _activeSwapChainGeneration == _outputLifecycleGeneration &&
            _outputWidth > 0 &&
            _outputHeight > 0;

        if (hasActiveSwapChainTarget)
        {
            ComputeAspectFitRect(_canvasWidth, _canvasHeight, _outputWidth, _outputHeight, out float left, out float top, out float w, out float h);

            var presentParams = new CompositorConstantBuffer
            {
                DownscaleFilter = 0.0f,
                InvTargetWidth = 1.0f / _outputWidth,
                InvTargetHeight = 1.0f / _outputHeight,
                ContentLeft = left,
                ContentTop = top,
                ContentWidth = w,
                ContentHeight = h
            };

            DrawPresentPass(ctx, _outputBackBufferRtv!, _outputWidth, _outputHeight, _pgmSrv, in presentParams);
        }

        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(2, null!);
        ctx.PSSetShaderResource(3, null!);
        ctx.PSSetShaderResource(4, null!);
        ctx.PSSetShaderResource(5, null!);

        // 5. Quando OUTPUT LIVE è spento (_outputSwapChain == null / nessun Present imminente),
        //    sottometti subito il command buffer alla GPU (inclusi PVW/PGM e CopyResource su staging)
        //    così Map(MapFlags.DoNotWait) sul tick successivo trova la staging pronta senza saltare fotogrammi.
        if (!hasActiveSwapChainTarget)
        {
            ctx.Flush();
        }
    }

    private void UpdateActiveWgcSourcesOnGpuThread(ID3D11DeviceContext ctx)
    {
        _wgcFrameUpdateScratch.Clear();
        lock (_sourcesLock)
        {
            foreach (var entry in _dynamicSources.Values)
            {
                if (entry.WgcCapture is not null && !entry.WgcCapture.IsSignalLost)
                {
                    _wgcFrameUpdateScratch.Add(entry.WgcCapture);
                }
            }
        }

        for (int i = 0; i < _wgcFrameUpdateScratch.Count; i++)
        {
            _wgcFrameUpdateScratch[i].UpdateFrameOnGpuThread(_deviceManager.Device, ctx);
        }

        _wgcFrameUpdateScratch.Clear();
    }

    private ResolvedSourceTexture ResolveSourceTexture(ID3D11DeviceContext ctx, string? sourceId, SourceKind kind)
    {
        if (kind == SourceKind.TestBars)
        {
            return new ResolvedSourceTexture(_testBarsSrv, DefaultCanvasWidth, DefaultCanvasHeight, FlipHorizontal: false);
        }

        if (kind == SourceKind.SafeSlate || string.IsNullOrEmpty(sourceId))
        {
            return new ResolvedSourceTexture(_safeSlateSrv, DefaultCanvasWidth, DefaultCanvasHeight, FlipHorizontal: false);
        }

        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry is null || entry.IsOfflinePlaceholder)
        {
            return new ResolvedSourceTexture(_safeSlateSrv, DefaultCanvasWidth, DefaultCanvasHeight, FlipHorizontal: false);
        }

        if (entry.WgcCapture is not null)
        {
            return new ResolvedSourceTexture(
                entry.WgcCapture.ShaderResourceView,
                entry.WgcCapture.TextureWidth,
                entry.WgcCapture.TextureHeight,
                FlipHorizontal: false);
        }

        if (entry.Camera is not null)
        {
            entry.Camera.UploadPendingFrameIfNeeded(_deviceManager.Device, ctx);
            return new ResolvedSourceTexture(
                entry.Camera.ShaderResourceView,
                entry.Camera.TextureWidth,
                entry.Camera.TextureHeight,
                entry.Camera.FlipHorizontal);
        }

        entry.Media?.UploadPendingFrameIfNeeded(ctx);
        return new ResolvedSourceTexture(entry.Srv, entry.SourceWidth, entry.SourceHeight, FlipHorizontal: false);
    }

    private bool TryResolvePipSourceTexture(
        ID3D11DeviceContext ctx,
        string? sourceId,
        out ResolvedSourceTexture resolved,
        out bool isTestBars)
    {
        isTestBars = false;

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            resolved = default;
            return false;
        }

        if (sourceId == SystemSourceProvider.SafeSlateId)
        {
            resolved = new ResolvedSourceTexture(_safeSlateSrv, DefaultCanvasWidth, DefaultCanvasHeight, FlipHorizontal: false);
            return true;
        }

        if (sourceId == SystemSourceProvider.TestBarsId)
        {
            isTestBars = true;
            resolved = new ResolvedSourceTexture(_testBarsSrv, DefaultCanvasWidth, DefaultCanvasHeight, FlipHorizontal: false);
            return true;
        }

        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry is null || entry.IsOfflinePlaceholder)
        {
            resolved = default;
            return false;
        }

        if (entry.WgcCapture is not null)
        {
            resolved = new ResolvedSourceTexture(
                entry.WgcCapture.ShaderResourceView,
                entry.WgcCapture.TextureWidth,
                entry.WgcCapture.TextureHeight,
                FlipHorizontal: false);
            return true;
        }

        if (entry.Camera is not null)
        {
            entry.Camera.UploadPendingFrameIfNeeded(_deviceManager.Device, ctx);
            resolved = new ResolvedSourceTexture(
                entry.Camera.ShaderResourceView,
                entry.Camera.TextureWidth,
                entry.Camera.TextureHeight,
                entry.Camera.FlipHorizontal);
            return true;
        }

        entry.Media?.UploadPendingFrameIfNeeded(ctx);
        resolved = new ResolvedSourceTexture(entry.Srv, entry.SourceWidth, entry.SourceHeight, FlipHorizontal: false);
        return true;
    }

    private static void ComputePipRect(
        int srcWidth,
        int srcHeight,
        int canvasWidth,
        int canvasHeight,
        PipConfig config,
        out float left,
        out float top,
        out float width,
        out float height)
    {
        double safeSrcW = Math.Max(1, srcWidth);
        double safeSrcH = Math.Max(1, srcHeight);
        double safeCanvasW = Math.Max(1, canvasWidth);
        double safeCanvasH = Math.Max(1, canvasHeight);

        double cropSpanU = Math.Max(0.10, 1.0 - config.CropLeft - config.CropRight);
        double cropSpanV = Math.Max(0.10, 1.0 - config.CropTop - config.CropBottom);

        double croppedPixelW = safeSrcW * cropSpanU;
        double croppedPixelH = safeSrcH * cropSpanV;
        double croppedAspect = croppedPixelW / croppedPixelH;

        double scale = Math.Clamp(config.ScalePercent, 15.0, 50.0) / 100.0;
        double refAreaPx = (safeCanvasW * scale) * (safeCanvasH * scale);

        double pipWpx = Math.Sqrt(refAreaPx * croppedAspect);
        double pipHpx = pipWpx / croppedAspect;

        double marginNorm = Math.Clamp(config.MarginPercent, 0.0, 15.0) / 100.0;
        double maxWpx = safeCanvasW * Math.Max(0.20, 1.0 - 2.0 * marginNorm);
        double maxHpx = safeCanvasH * Math.Max(0.20, 1.0 - 2.0 * marginNorm);

        if (pipWpx > maxWpx)
        {
            double factor = maxWpx / pipWpx;
            pipWpx *= factor;
            pipHpx *= factor;
        }

        if (pipHpx > maxHpx)
        {
            double factor = maxHpx / pipHpx;
            pipWpx *= factor;
            pipHpx *= factor;
        }

        double borderPx = Math.Clamp(config.BorderThicknessPx, 0, 4);
        double totalWpx = Math.Min(safeCanvasW, pipWpx + 2.0 * borderPx);
        double totalHpx = Math.Min(safeCanvasH, pipHpx + 2.0 * borderPx);

        double normW = Math.Clamp(totalWpx / safeCanvasW, 0.02, 1.0);
        double normH = Math.Clamp(totalHpx / safeCanvasH, 0.02, 1.0);

        double normLeft;
        double normTop;
        switch (config.CornerPreset)
        {
            case PipCornerPreset.TopLeft:
                normLeft = marginNorm;
                normTop = marginNorm;
                break;
            case PipCornerPreset.TopRight:
                normLeft = 1.0 - marginNorm - normW;
                normTop = marginNorm;
                break;
            case PipCornerPreset.BottomLeft:
                normLeft = marginNorm;
                normTop = 1.0 - marginNorm - normH;
                break;
            case PipCornerPreset.Custom:
                normLeft = Math.Clamp(config.PosX, 0.0, 1.0) * (1.0 - normW);
                normTop = Math.Clamp(config.PosY, 0.0, 1.0) * (1.0 - normH);
                break;
            case PipCornerPreset.BottomRight:
            default:
                normLeft = 1.0 - marginNorm - normW;
                normTop = 1.0 - marginNorm - normH;
                break;
        }

        left = (float)Math.Clamp(normLeft, 0.0, 1.0 - normW);
        top = (float)Math.Clamp(normTop, 0.0, 1.0 - normH);
        width = (float)normW;
        height = (float)normH;
    }

    private static void ParseHexColorRgb(string? hex, out float r, out float g, out float b)
    {
        // Default #2E323B (Broadcast Dark Matte border)
        r = 0x2E / 255.0f;
        g = 0x32 / 255.0f;
        b = 0x3B / 255.0f;

        if (string.IsNullOrWhiteSpace(hex))
        {
            return;
        }

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
        {
            span = span[1..];
        }

        if (span.Length == 8)
        {
            span = span[2..];
        }

        if (span.Length != 6)
        {
            return;
        }

        if (byte.TryParse(span[0..2], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte rb) &&
            byte.TryParse(span[2..4], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte gb) &&
            byte.TryParse(span[4..6], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte bb))
        {
            r = rb / 255.0f;
            g = gb / 255.0f;
            b = bb / 255.0f;
        }
    }

    private void UpdateUiPreviewReadback(ID3D11DeviceContext ctx)
    {
        var downscaleParams = new CompositorConstantBuffer
        {
            DownscaleFilter = 1.0f,
            InvTargetWidth = 1.0f / PreviewWidth,
            InvTargetHeight = 1.0f / PreviewHeight,
            ContentLeft = 0.0f,
            ContentTop = 0.0f,
            ContentWidth = 1.0f,
            ContentHeight = 1.0f
        };

        DrawPresentPass(ctx, _pvwSmallRtv, PreviewWidth, PreviewHeight, _pvwSrv, in downscaleParams);
        DrawPresentPass(ctx, _pgmSmallRtv, PreviewWidth, PreviewHeight, _pgmSrv, in downscaleParams);

        if (TryPingPongReadbackChannel(
                ctx,
                _pvwSmallRt,
                _pvwStaging,
                _pvwStagingPrimed,
                ref _pvwStagingWriteIndex,
                _pvwCpuBuffer,
                _pvwFrameLock,
                ref _pvwSequence,
                out PreviewFrameData pvwFrame))
        {
            PreviewFrameReady?.Invoke(pvwFrame);
        }

        if (TryPingPongReadbackChannel(
                ctx,
                _pgmSmallRt,
                _pgmStaging,
                _pgmStagingPrimed,
                ref _pgmStagingWriteIndex,
                _pgmCpuBuffer,
                _pgmFrameLock,
                ref _pgmSequence,
                out PreviewFrameData pgmFrame))
        {
            ProgramFrameReady?.Invoke(pgmFrame);
        }
    }

    private static unsafe bool TryPingPongReadbackChannel(
        ID3D11DeviceContext ctx,
        ID3D11Texture2D smallRt,
        ID3D11Texture2D[] stagingPair,
        bool[] primed,
        ref int writeIndex,
        byte[] destination,
        object bufferLock,
        ref long sequence,
        out PreviewFrameData frameInfo)
    {
        frameInfo = default;

        int writeIdx = writeIndex;
        int readIdx = 1 - writeIdx;

        // 1. Copia asincrona GPU -> staging[writeIdx] per il frame corrente
        ctx.CopyResource(stagingPair[writeIdx], smallRt);
        primed[writeIdx] = true;

        if (!primed[readIdx])
        {
            // Primo tick di priming: ruota gli indici senza tentare ancora il readback
            writeIndex = readIdx;
            return false;
        }

        // 2. Readback rigorosamente non bloccante (MapFlags.DoNotWait) dalla staging del tick precedente
        ID3D11Texture2D readStaging = stagingPair[readIdx];
        MappedSubresource mapped;
        try
        {
            SharpGen.Runtime.Result mapResult = ctx.Map(
                readStaging,
                0,
                MapMode.Read,
                Vortice.Direct3D11.MapFlags.DoNotWait,
                out mapped);

            if (mapResult.Code == DxgiErrorWasStillDrawing)
            {
                // GPU ancora occupata su readIdx: salta il readback di questo tick senza forzare flush/stall
                return false;
            }

            if (mapResult.Failure || mapped.DataPointer == IntPtr.Zero)
            {
                return false;
            }
        }
        catch (SharpGen.Runtime.SharpGenException ex) when (ex.ResultCode.Code == DxgiErrorWasStillDrawing)
        {
            return false;
        }

        long newSequence;
        try
        {
            int dstRowBytes = PreviewWidth * 4;
            int srcPitch = (int)mapped.RowPitch;
            byte* srcPtr = (byte*)mapped.DataPointer;

            lock (bufferLock)
            {
                fixed (byte* dstPtr = destination)
                {
                    if (srcPitch == dstRowBytes)
                    {
                        Buffer.MemoryCopy(srcPtr, dstPtr, destination.Length, destination.Length);
                    }
                    else
                    {
                        for (int y = 0; y < PreviewHeight; y++)
                        {
                            Buffer.MemoryCopy(
                                srcPtr + y * srcPitch,
                                dstPtr + y * dstRowBytes,
                                dstRowBytes,
                                dstRowBytes);
                        }
                    }
                }

                sequence++;
                newSequence = sequence;
            }
        }
        finally
        {
            ctx.Unmap(readStaging, 0);
        }

        // Readback completato: ruota la coppia ping-pong per il tick successivo
        writeIndex = readIdx;
        frameInfo = new PreviewFrameData(PreviewWidth, PreviewHeight, PreviewWidth * 4, newSequence);
        return true;
    }

    private void DrawComposePass(
        ID3D11DeviceContext ctx,
        ID3D11RenderTargetView rtv,
        int width,
        int height,
        ID3D11ShaderResourceView srvA,
        ID3D11ShaderResourceView srvB,
        ID3D11ShaderResourceView? dskSrv,
        ID3D11ShaderResourceView? timerSrv,
        ID3D11ShaderResourceView? pipSrv,
        ID3D11ShaderResourceView? captionSrv,
        in CompositorConstantBuffer parameters)
    {
        UpdateConstantBuffer(ctx, in parameters);
        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(new Viewport(0, 0, width, height));
        ctx.PSSetShader(_composeShader);
        ctx.PSSetShaderResource(0, srvA);
        ctx.PSSetShaderResource(1, srvB);
        ctx.PSSetShaderResource(2, dskSrv!);
        ctx.PSSetShaderResource(3, timerSrv!);
        ctx.PSSetShaderResource(4, pipSrv!);
        ctx.PSSetShaderResource(5, captionSrv!);
        ctx.Draw(3, 0);
    }

    private void DrawPresentPass(
        ID3D11DeviceContext ctx,
        ID3D11RenderTargetView rtv,
        int width,
        int height,
        ID3D11ShaderResourceView sourceSrv,
        in CompositorConstantBuffer parameters)
    {
        UpdateConstantBuffer(ctx, in parameters);
        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(new Viewport(0, 0, width, height));
        ctx.PSSetShader(_presentShader);
        ctx.PSSetShaderResource(0, sourceSrv);
        ctx.PSSetShaderResource(1, null!);
        ctx.PSSetShaderResource(2, null!);
        ctx.PSSetShaderResource(3, null!);
        ctx.PSSetShaderResource(4, null!);
        ctx.PSSetShaderResource(5, null!);
        ctx.Draw(3, 0);
    }

    private unsafe void UpdateConstantBuffer(ID3D11DeviceContext ctx, in CompositorConstantBuffer parameters)
    {
        MappedSubresource mapped = ctx.Map(_constantBuffer, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            *(CompositorConstantBuffer*)mapped.DataPointer = parameters;
        }
        finally
        {
            ctx.Unmap(_constantBuffer, 0);
        }
    }

    private bool PresentOutputIfAttached()
    {
        if (_outputSwapChain is null)
        {
            return false;
        }

        if (_detachRequested || _activeSwapChainGeneration != _outputLifecycleGeneration)
        {
            ReleaseOutputSwapChain();
            _detachCompletedEvent.Set();
            return false;
        }

        try
        {
            var hr = _outputSwapChain.Present(1, PresentFlags.None);
            if (_detachRequested || _activeSwapChainGeneration != _outputLifecycleGeneration)
            {
                ReleaseOutputSwapChain();
                _detachCompletedEvent.Set();
                return false;
            }

            if (hr.Code == DxgiStatusOccluded)
            {
                // Finestra momentaneamente occlusa (es. UAC / blocco schermo): non rilasciare SwapChain
                return false;
            }

            if (hr.Failure)
            {
                string reason = FormatDxgiError("Present", hr.Code);
                _logger.Error("DXGI", reason);
                ReleaseOutputSwapChain();
                OutputFaulted?.Invoke(reason);
                return false;
            }

            return true;
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            if (_detachRequested || _activeSwapChainGeneration != _outputLifecycleGeneration)
            {
                ReleaseOutputSwapChain();
                _detachCompletedEvent.Set();
                return false;
            }

            string reason = FormatDxgiError("Present", ex.ResultCode.Code);
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
            return false;
        }
        catch (Exception ex)
        {
            if (_detachRequested || _activeSwapChainGeneration != _outputLifecycleGeneration)
            {
                ReleaseOutputSwapChain();
                _detachCompletedEvent.Set();
                return false;
            }

            string reason = $"Errore Present SwapChain: {ex.Message}";
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
            return false;
        }
    }

    private void ProcessPendingOutputCommands()
    {
        OutputCommandKind cmd;
        nint hwnd;
        int width;
        int height;
        int lifecycleGen;

        lock (_outputCmdLock)
        {
            cmd = _pendingOutputCmd;
            hwnd = _pendingHwnd;
            width = _pendingWidth;
            height = _pendingHeight;
            lifecycleGen = _outputLifecycleGeneration;
            _pendingOutputCmd = OutputCommandKind.None;
        }

        switch (cmd)
        {
            case OutputCommandKind.Attach:
                AttachSwapChainInternal(hwnd, width, height, lifecycleGen);
                break;

            case OutputCommandKind.Resize:
                ResizeSwapChainInternal(width, height);
                break;

            case OutputCommandKind.Detach:
                ReleaseOutputSwapChain();
                _detachCompletedEvent.Set();
                break;
        }
    }

    private void AttachSwapChainInternal(nint hwnd, int width, int height, int lifecycleGen)
    {
        if (hwnd == _currentOutputHwnd && _outputSwapChain is not null)
        {
            _activeSwapChainGeneration = lifecycleGen;
            ResizeSwapChainInternal(width, height);
            return;
        }

        ReleaseOutputSwapChain();

        try
        {
            var desc = new SwapChainDescription1
            {
                Width = (uint)Math.Max(1, width),
                Height = (uint)Math.Max(1, height),
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None
            };

            _outputSwapChain = _deviceManager.DxgiFactory.CreateSwapChainForHwnd(
                _deviceManager.Device,
                hwnd,
                desc);

            _deviceManager.DxgiFactory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);

            using var backBuffer = _outputSwapChain.GetBuffer<ID3D11Texture2D>(0);
            _outputBackBufferRtv = _deviceManager.Device.CreateRenderTargetView(backBuffer);

            _currentOutputHwnd = hwnd;
            _outputWidth = Math.Max(1, width);
            _outputHeight = Math.Max(1, height);
            _activeSwapChainGeneration = lifecycleGen;
            _logger.Info("DXGI", $"Output SwapChain agganciata: {_outputWidth}x{_outputHeight} (HWND=0x{hwnd:X})");
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            string reason = FormatDxgiError("CreateSwapChainForHwnd", ex.ResultCode.Code);
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
        }
        catch (Exception ex)
        {
            string reason = $"Errore creazione SwapChain output: {ex.Message}";
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
        }
    }

    private void ResizeSwapChainInternal(int width, int height)
    {
        if (_outputSwapChain is null)
        {
            return;
        }

        int safeW = Math.Max(1, width);
        int safeH = Math.Max(1, height);
        if (safeW == _outputWidth && safeH == _outputHeight)
        {
            return;
        }

        try
        {
            _deviceManager.Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
            _outputBackBufferRtv?.Dispose();
            _outputBackBufferRtv = null;

            _outputSwapChain.ResizeBuffers(
                2,
                (uint)safeW,
                (uint)safeH,
                Format.B8G8R8A8_UNorm,
                SwapChainFlags.None);

            using var backBuffer = _outputSwapChain.GetBuffer<ID3D11Texture2D>(0);
            _outputBackBufferRtv = _deviceManager.Device.CreateRenderTargetView(backBuffer);

            _outputWidth = safeW;
            _outputHeight = safeH;
            _logger.Info("DXGI", $"Output SwapChain ridimensionata: {safeW}x{safeH}");
        }
        catch (SharpGen.Runtime.SharpGenException ex)
        {
            string reason = FormatDxgiError("ResizeBuffers", ex.ResultCode.Code);
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
        }
        catch (Exception ex)
        {
            string reason = $"Errore ResizeBuffers SwapChain: {ex.Message}";
            _logger.Error("DXGI", reason, ex);
            ReleaseOutputSwapChain();
            OutputFaulted?.Invoke(reason);
        }
    }

    private string FormatDxgiError(string operation, int hresult)
    {
        if (hresult == DxgiErrorDeviceRemoved)
        {
            int removedCode = 0;
            try
            {
                removedCode = _deviceManager.Device.DeviceRemovedReason.Code;
            }
            catch
            {
                // Ignora
            }

            return $"DXGI_ERROR_DEVICE_REMOVED durante {operation} (Reason=0x{removedCode:X8})";
        }

        if (hresult == DxgiErrorDeviceReset)
        {
            return $"DXGI_ERROR_DEVICE_RESET durante {operation} — uscita output parcheggiata in sicurezza";
        }

        if (hresult == DxgiErrorDeviceHung)
        {
            return $"DXGI_ERROR_DEVICE_HUNG durante {operation} — uscita output parcheggiata in sicurezza";
        }

        return $"Errore DXGI durante {operation} (HRESULT=0x{hresult:X8})";
    }

    private string ResolveUniqueSourceId(string prefix, string? preferredSourceId)
    {
        if (!string.IsNullOrWhiteSpace(preferredSourceId) &&
            preferredSourceId != SystemSourceProvider.SafeSlateId &&
            preferredSourceId != SystemSourceProvider.TestBarsId)
        {
            lock (_sourcesLock)
            {
                if (!_dynamicSources.ContainsKey(preferredSourceId))
                {
                    return preferredSourceId;
                }
            }
        }

        return $"{prefix}-{Guid.NewGuid():N}";
    }

    private static string NormalizeSourceName(string rawName)
    {
        string trimmed = string.IsNullOrWhiteSpace(rawName) ? "SORGENTE" : rawName.Trim().ToUpperInvariant();
        return trimmed.Length > 26 ? trimmed[..26] : trimmed;
    }

    private static WindowCaptureTarget? FindBestMatchingWindow(
        IReadOnlyList<WindowCaptureTarget> windows,
        string processName,
        string windowTitle)
    {
        if (windows.Count == 0)
        {
            return null;
        }

        // 1. Match esatto processo + titolo
        if (!string.IsNullOrWhiteSpace(processName) && !string.IsNullOrWhiteSpace(windowTitle))
        {
            var exact = windows.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(w.Title, windowTitle, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            // 2. Match processo + titolo parziale
            var partial = windows.FirstOrDefault(w =>
                string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase) &&
                (w.Title.Contains(windowTitle, StringComparison.OrdinalIgnoreCase) ||
                 windowTitle.Contains(w.Title, StringComparison.OrdinalIgnoreCase)));
            if (partial is not null)
            {
                return partial;
            }
        }

        // 3. Match per solo titolo esatto
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            var byTitle = windows.FirstOrDefault(w =>
                string.Equals(w.Title, windowTitle, StringComparison.OrdinalIgnoreCase));
            if (byTitle is not null)
            {
                return byTitle;
            }
        }

        // 4. Match per solo processo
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

    private void ReleaseOutputSwapChain()
    {
        if (_outputSwapChain is null && _outputBackBufferRtv is null && _currentOutputHwnd == nint.Zero)
        {
            return;
        }

        _deviceManager.Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        _outputBackBufferRtv?.Dispose();
        _outputBackBufferRtv = null;

        _outputSwapChain?.Dispose();
        _outputSwapChain = null;

        _deviceManager.Context.Flush();
        _currentOutputHwnd = nint.Zero;
        _outputWidth = 0;
        _outputHeight = 0;
    }

    private static void ComputeAspectFitRect(
        int srcWidth,
        int srcHeight,
        int dstWidth,
        int dstHeight,
        out float left,
        out float top,
        out float rectW,
        out float rectH)
    {
        if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
        {
            left = 0.0f;
            top = 0.0f;
            rectW = 1.0f;
            rectH = 1.0f;
            return;
        }

        double srcAspect = srcWidth / (double)srcHeight;
        double dstAspect = dstWidth / (double)dstHeight;

        if (Math.Abs(srcAspect - dstAspect) < 0.001)
        {
            left = 0.0f;
            top = 0.0f;
            rectW = 1.0f;
            rectH = 1.0f;
            return;
        }

        if (dstAspect > srcAspect)
        {
            // Pillarbox (bande nere laterali)
            rectW = (float)(srcAspect / dstAspect);
            rectH = 1.0f;
            left = (1.0f - rectW) * 0.5f;
            top = 0.0f;
        }
        else
        {
            // Letterbox (bande nere sopra/sotto)
            rectW = 1.0f;
            rectH = (float)(dstAspect / srcAspect);
            left = 0.0f;
            top = (1.0f - rectH) * 0.5f;
        }
    }

    private static (ID3D11Texture2D Texture, ID3D11RenderTargetView Rtv, ID3D11ShaderResourceView Srv)
        CreateRenderTargetWithSrv(ID3D11Device device, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        var texture = device.CreateTexture2D(desc);
        var rtv = device.CreateRenderTargetView(texture);
        var srv = device.CreateShaderResourceView(texture);
        return (texture, rtv, srv);
    }

    private static (ID3D11Texture2D Texture, ID3D11RenderTargetView Rtv)
        CreateRenderTargetOnly(ID3D11Device device, int width, int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        var texture = device.CreateTexture2D(desc);
        var rtv = device.CreateRenderTargetView(texture);
        return (texture, rtv);
    }

    private static ID3D11Texture2D CreateStagingTexture(ID3D11Device device, int width, int height)
    {
        return device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DetachOutputWindowCore(waitForCompletion: true);
        Stop();
        ReleaseOutputSwapChain();

        lock (_sourcesLock)
        {
            foreach (var entry in _dynamicSources.Values)
            {
                entry.Dispose();
            }

            _dynamicSources.Clear();

            while (_pendingDisposals.Count > 0)
            {
                _pendingDisposals.Dequeue().Dispose();
            }
        }

        for (int i = 0; i < 2; i++)
        {
            _pvwStaging[i].Dispose();
            _pgmStaging[i].Dispose();
        }

        _pvwSmallRtv.Dispose();
        _pvwSmallRt.Dispose();
        _pgmSmallRtv.Dispose();
        _pgmSmallRt.Dispose();

        _pvwSrv.Dispose();
        _pvwRtv.Dispose();
        _pvwRt.Dispose();

        _pgmSrv.Dispose();
        _pgmRtv.Dispose();
        _pgmRt.Dispose();

        _captionRenderer.Dispose();
        _dskRenderer.Dispose();
        _safeSlateSrv.Dispose();
        _safeSlateTexture.Dispose();
        _testBarsSrv.Dispose();
        _testBarsTexture.Dispose();

        _rasterizerState.Dispose();
        _linearSampler.Dispose();
        _constantBuffer.Dispose();
        _presentShader.Dispose();
        _composeShader.Dispose();
        _vertexShader.Dispose();

        _disposalsDrainedEvent.Dispose();
        _detachCompletedEvent.Dispose();

        nint pacingTimer = Interlocked.Exchange(ref _pacingTimerHandle, nint.Zero);
        if (pacingTimer != nint.Zero)
        {
            NativeTime.CloseHandle(pacingTimer);
        }

        _currentProcess.Dispose();
        _deviceManager.Dispose();
        _logger.Info("Compositor", "Compositor D3D11 chiuso e risorse GPU rilasciate");
    }

    private enum OutputCommandKind
    {
        None = 0,
        Attach = 1,
        Resize = 2,
        Detach = 3
    }

    private sealed record CaptionOverlayInput(
        CaptionDisplayState State,
        CaptionsSettings Settings);

    private readonly record struct ResolvedSourceTexture(
        ID3D11ShaderResourceView Srv,
        int Width,
        int Height,
        bool FlipHorizontal);

    private readonly record struct RenderSnapshot(
        string? PreviewId,
        string? ProgramId,
        string? OutgoingId,
        string? TransitionTargetId,
        SourceKind PreviewKind,
        SourceKind ProgramKind,
        SourceKind? OutgoingKind,
        SourceKind? TransitionTargetKind,
        float TransitionProgress,
        bool IsTransitioning,
        float FadeToBlackAmount,
        float SyncCursorPos,
        DskState DskState,
        float DskFadeProgress,
        PipConfig PipConfig,
        float PipFadeProgress,
        KhTimerState KhTimerState);

    private sealed class DynamicSourceEntry(
        InputSource source,
        ID3D11Texture2D? texture,
        ID3D11ShaderResourceView srv,
        FFmpegMediaSource? media,
        WgcWindowCaptureSource? wgcCapture,
        MediaFoundationCameraSource? camera,
        int sourceWidth,
        int sourceHeight,
        byte[]? thumbnailBgra,
        bool isOfflinePlaceholder = false) : IDisposable
    {
        public InputSource Source { get; set; } = source;
        public ID3D11ShaderResourceView Srv { get; } = srv;
        public FFmpegMediaSource? Media { get; } = media;
        public WgcWindowCaptureSource? WgcCapture { get; } = wgcCapture;
        public MediaFoundationCameraSource? Camera { get; } = camera;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
        public byte[]? ThumbnailBgra { get; } = thumbnailBgra;
        public bool IsOfflinePlaceholder { get; } = isOfflinePlaceholder;
        public bool PlaceholderFlipHorizontal { get; set; }
        public bool PlaceholderCaptureCursor { get; set; }

        public static DynamicSourceEntry CreateOfflinePlaceholder(
            InputSource source,
            ID3D11ShaderResourceView sharedFallbackSrv,
            bool flipHorizontal,
            bool captureCursor)
        {
            return new DynamicSourceEntry(
                source,
                texture: null,
                srv: sharedFallbackSrv,
                media: null,
                wgcCapture: null,
                camera: null,
                DefaultCanvasWidth,
                DefaultCanvasHeight,
                thumbnailBgra: null,
                isOfflinePlaceholder: true)
            {
                PlaceholderFlipHorizontal = flipHorizontal,
                PlaceholderCaptureCursor = captureCursor
            };
        }

        public void Dispose()
        {
            if (IsOfflinePlaceholder)
            {
                // Non possiede alcuna risorsa GPU propria (condivide solo _safeSlateSrv)
                return;
            }

            if (Media is not null)
            {
                Media.Dispose();
            }
            else if (WgcCapture is not null)
            {
                WgcCapture.Dispose();
            }
            else if (Camera is not null)
            {
                Camera.Dispose();
            }
            else
            {
                Srv.Dispose();
                texture?.Dispose();
            }
        }
    }

    private static class NativeTime
    {
        public const uint CreateWaitableTimerHighResolution = 0x00000002;
        public const uint TimerAllAccess = 0x001F0003;

        [DllImport("kernel32.dll", EntryPoint = "CreateWaitableTimerExW", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern nint CreateWaitableTimerEx(
            nint lpTimerAttributes,
            string? lpTimerName,
            uint dwFlags,
            uint dwDesiredAccess);

        [DllImport("kernel32.dll", EntryPoint = "SetWaitableTimer", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool SetWaitableTimer(
            nint hTimer,
            ref long pDueTime,
            int lPeriod,
            nint pfnCompletionRoutine,
            nint lpArgToCompletionRoutine,
            [MarshalAs(UnmanagedType.Bool)] bool fResume);

        [DllImport("kernel32.dll", EntryPoint = "WaitForSingleObject", SetLastError = true)]
        public static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(nint hObject);
    }
}
