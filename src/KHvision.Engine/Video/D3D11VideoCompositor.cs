using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
    public const int CanvasWidth = 1920;
    public const int CanvasHeight = 1080;
    private const int PreviewWidth = 640;
    private const int PreviewHeight = 360;
    private const double TargetFps = 60.0;
    private const double TargetFrameSeconds = 1.0 / TargetFps;

    private readonly IAudioEngine? _audioEngine;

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

    // Texture GPU di sistema 1920x1080
    private readonly ID3D11Texture2D _safeSlateTexture;
    private readonly ID3D11ShaderResourceView _safeSlateSrv;
    private readonly ID3D11Texture2D _testBarsTexture;
    private readonly ID3D11ShaderResourceView _testBarsSrv;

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
    private readonly bool[] _stagingPrimed = new bool[2];
    private int _stagingWriteIndex;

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

    // Comandi sincronizzati per Attach/Resize/Detach dell'OutputWindow
    private OutputCommandKind _pendingOutputCmd = OutputCommandKind.None;
    private nint _pendingHwnd;
    private int _pendingWidth;
    private int _pendingHeight;
    private readonly ManualResetEventSlim _detachCompletedEvent = new(true);

    // Stato switcher protetto da _stateLock
    private InputSource? _safeSlateSource;
    private InputSource? _previewSource;
    private InputSource? _programSource;
    private InputSource? _outgoingProgramSource;
    private double _transitionElapsedSeconds;
    private double _transitionDurationSeconds = 0.5;
    private double _transitionProgress = 1.0;
    private bool _isTransitioning;
    private bool _isFadeToBlack;
    private double _fadeToBlackAmount;
    private double _ftbTarget;
    private double _ftbDurationSeconds = 0.35;
    private double _syncPhaseSeconds;

    // Telemetria thread-safe
    private EngineTelemetry _telemetry;

    // Thread loop 60fps
    private Thread? _renderThread;
    private volatile bool _running;
    private bool _disposed;

    public D3D11VideoCompositor(IAudioEngine? audioEngine = null)
    {
        _audioEngine = audioEngine;
        _deviceManager = new D3D11DeviceManager();
        var device = _deviceManager.Device;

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

        (_pvwRt, _pvwRtv, _pvwSrv) = CreateRenderTargetWithSrv(device, CanvasWidth, CanvasHeight);
        (_pgmRt, _pgmRtv, _pgmSrv) = CreateRenderTargetWithSrv(device, CanvasWidth, CanvasHeight);

        (_pvwSmallRt, _pvwSmallRtv) = CreateRenderTargetOnly(device, PreviewWidth, PreviewHeight);
        (_pgmSmallRt, _pgmSmallRtv) = CreateRenderTargetOnly(device, PreviewWidth, PreviewHeight);

        for (int i = 0; i < 2; i++)
        {
            _pvwStaging[i] = CreateStagingTexture(device, PreviewWidth, PreviewHeight);
            _pgmStaging[i] = CreateStagingTexture(device, PreviewWidth, PreviewHeight);
        }

        _telemetry = new EngineTelemetry(
            Fps: 0.0,
            FrameTimeMs: 0.0,
            DroppedFrames: 0,
            GpuAdapterName: _deviceManager.GpuAdapterName,
            CanvasWidth: CanvasWidth,
            CanvasHeight: CanvasHeight,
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
        get { lock (_stateLock) return _outgoingProgramSource; }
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

    public int PreviewFrameWidth => PreviewWidth;
    public int PreviewFrameHeight => PreviewHeight;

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

    public void Initialize(InputSource initialPreview, InputSource initialProgram)
    {
        lock (_stateLock)
        {
            _safeSlateSource = initialProgram.Kind == SourceKind.SafeSlate
                ? initialProgram
                : (initialPreview.Kind == SourceKind.SafeSlate ? initialPreview : initialProgram);

            _previewSource = initialPreview;
            _programSource = initialProgram;
            _outgoingProgramSource = null;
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

    public SourceOperationResult AddImageSource(string filePath, int slotNumber)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new SourceOperationResult(false, null, "File immagine non trovato.");
        }

        try
        {
            var (tex, srv, width, height, thumbnail) = ImageTextureLoader.LoadFromFile(_deviceManager.Device, filePath);

            string id = $"img-{Guid.NewGuid():N}";
            string name = Path.GetFileNameWithoutExtension(filePath).ToUpperInvariant();
            if (name.Length > 26)
            {
                name = name[..26];
            }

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
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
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
        bool flipHorizontal = false)
    {
        if (device is null || string.IsNullOrWhiteSpace(device.DeviceId))
        {
            return new SourceOperationResult(false, null, "Nessuna telecamera valida selezionata.");
        }

        string id = $"cam-{Guid.NewGuid():N}";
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
                    msg => MediaAlert?.Invoke(msg));
            }

            camera = await MediaFoundationCameraSource.CreateAsync(
                id,
                device,
                format ?? device.RecommendedFormat,
                _deviceManager.Device,
                flipHorizontal,
                captureAudioFeed,
                OnLiveSourceSignalLost);

            string name = device.DisplayName.Trim().ToUpperInvariant();
            if (name.Length > 26)
            {
                name = name[..26];
            }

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
                PreferredFormatId = (format ?? device.RecommendedFormat)?.FormatId,
                AudioCaptureDeviceId = hasCustomAudio ? audioCaptureDeviceId : null,
                FlipHorizontal = flipHorizontal,
                ActualResolutionLabel = camera.ActualResolutionLabel,
                IsSignalLost = false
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

            return new SourceOperationResult(true, source, null);
        }
        catch (UnauthorizedAccessException ex)
        {
            camera?.Dispose();
            if (camera is null)
            {
                captureAudioFeed?.Dispose();
            }

            return new SourceOperationResult(false, null, ex.Message);
        }
        catch (Exception ex)
        {
            camera?.Dispose();
            if (camera is null)
            {
                captureAudioFeed?.Dispose();
            }

            return new SourceOperationResult(false, null, $"Errore apertura telecamera '{device.DisplayName}': {ex.Message}");
        }
    }

    public void SetCameraFlipHorizontal(string sourceId, bool flipHorizontal)
    {
        MediaFoundationCameraSource? cam = GetCameraSource(sourceId);
        if (cam is not null)
        {
            cam.FlipHorizontal = flipHorizontal;
        }
    }

    public bool GetCameraFlipHorizontal(string sourceId)
    {
        return GetCameraSource(sourceId)?.FlipHorizontal ?? false;
    }

    public string? GetCameraActualResolutionLabel(string sourceId)
    {
        return GetCameraSource(sourceId)?.ActualResolutionLabel;
    }

    public async Task<SourceOperationResult> ReconnectCameraSourceAsync(string sourceId)
    {
        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry?.Camera is null)
        {
            return new SourceOperationResult(false, null, "Sorgente telecamera non trovata.");
        }

        var (success, error) = await entry.Camera.ReconnectAsync();
        return success
            ? new SourceOperationResult(true, entry.Source, null)
            : new SourceOperationResult(false, entry.Source, error ?? "Riconnessione telecamera non riuscita.");
    }

    public SourceOperationResult AddWindowCaptureSource(
        WindowCaptureTarget target,
        int slotNumber,
        bool captureCursor = false)
    {
        if (target is null || target.Handle == nint.Zero)
        {
            return new SourceOperationResult(false, null, "Nessuna finestra valida selezionata.");
        }

        WgcWindowCaptureSource? wgc = null;
        try
        {
            string id = $"app-{Guid.NewGuid():N}";
            wgc = new WgcWindowCaptureSource(
                id,
                target,
                _deviceManager.Device,
                captureCursor,
                OnLiveSourceSignalLost);

            string baseName = string.IsNullOrWhiteSpace(target.ProcessName)
                ? target.Title
                : $"{target.ProcessName} · {target.Title}";
            string name = baseName.Trim().ToUpperInvariant();
            if (name.Length > 26)
            {
                name = name[..26];
            }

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
                CaptureCursor = captureCursor,
                IsSignalLost = false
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
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
            wgc?.Dispose();
            return new SourceOperationResult(false, null, $"Errore cattura finestra WGC: {ex.Message}");
        }
    }

    public void SetWindowCaptureCursor(string sourceId, bool captureCursor)
    {
        WgcWindowCaptureSource? wgc = GetWgcSource(sourceId);
        wgc?.SetCaptureCursor(captureCursor);
    }

    public bool GetWindowCaptureCursor(string sourceId)
    {
        return GetWgcSource(sourceId)?.CaptureCursor ?? false;
    }

    public bool IsSourceSignalLost(string sourceId)
    {
        lock (_sourcesLock)
        {
            if (_dynamicSources.TryGetValue(sourceId, out var entry))
            {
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

    public SourceOperationResult AddVideoSource(string filePath, int slotNumber)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new SourceOperationResult(false, null, "File video non trovato.");
        }

        if (!FFmpegBootstrap.EnsureInitialized(out string? ffmpegErr))
        {
            return new SourceOperationResult(false, null, ffmpegErr ?? FFmpegBootstrap.MissingDllMessage);
        }

        FFmpegMediaSource? media = null;
        try
        {
            string id = $"vid-{Guid.NewGuid():N}";
            media = new FFmpegMediaSource(
                id,
                filePath,
                _deviceManager.Device,
                OnMediaEndFadeToSafeSlate,
                OnMediaRuntimeError);

            string name = Path.GetFileNameWithoutExtension(filePath).ToUpperInvariant();
            if (name.Length > 26)
            {
                name = name[..26];
            }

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
                AutoStartOnLive = true,
                EndAction = MediaEndAction.HoldLastFrame,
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
            return new SourceOperationResult(true, source, null);
        }
        catch (Exception ex)
        {
            media?.Dispose();
            return new SourceOperationResult(false, null, $"Errore caricamento video: {ex.Message}");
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

        // Regola di sicurezza: se la sorgente è in PGM, PVW o Outgoing, riporta prima quel bus su SAFE SLATE
        lock (_stateLock)
        {
            var safe = _safeSlateSource;
            if (_programSource?.Id == sourceId)
            {
                _programSource = safe;
                _outgoingProgramSource = null;
                _transitionProgress = 1.0;
                _isTransitioning = false;
            }

            if (_outgoingProgramSource?.Id == sourceId)
            {
                _outgoingProgramSource = null;
                _transitionProgress = 1.0;
                _isTransitioning = false;
            }

            if (_previewSource?.Id == sourceId)
            {
                _previewSource = safe;
            }
        }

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
        lock (_stateLock)
        {
            _previewSource = source;
        }
    }

    public void Cut()
    {
        string? enteredProgramId = null;
        string? leftProgramId = null;

        lock (_stateLock)
        {
            if (_previewSource is null)
            {
                return;
            }

            if (_isTransitioning)
            {
                leftProgramId = _outgoingProgramSource?.Id;
                FinishTransitionLocked(swapPreviewWithOutgoing: false);
            }

            var previousProgram = _programSource;
            _programSource = _previewSource;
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

            _outgoingProgramSource = null;
            _transitionProgress = 1.0;
            _isTransitioning = false;
        }

        HandleAutoTransportOnProgramChange(enteredProgramId, leftProgramId);
    }

    public void StartFade(int durationMs)
    {
        string? enteredProgramId = null;
        string? forceLeftProgramId = null;

        lock (_stateLock)
        {
            if (_previewSource is null)
            {
                return;
            }

            if (_programSource is null || _previewSource.Id == _programSource.Id)
            {
                _programSource = _previewSource;
                _outgoingProgramSource = null;
                _transitionProgress = 1.0;
                _isTransitioning = false;
                return;
            }

            if (_isTransitioning)
            {
                forceLeftProgramId = _outgoingProgramSource?.Id;
                FinishTransitionLocked(swapPreviewWithOutgoing: false);
            }

            _outgoingProgramSource = _programSource;
            _programSource = _previewSource;
            enteredProgramId = _programSource.Id;
            _transitionDurationSeconds = Math.Max(0.05, durationMs / 1000.0);
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 0.0;
            _isTransitioning = true;
        }

        // Il nuovo video parte subito all'inizio del FADE; il vecchio andrà in Pause a fine FADE
        HandleAutoTransportOnProgramChange(enteredProgramId, forceLeftProgramId);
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
        if (!_running)
        {
            ReleaseOutputSwapChain();
            return;
        }

        lock (_outputCmdLock)
        {
            _detachCompletedEvent.Reset();
            _pendingHwnd = nint.Zero;
            _pendingOutputCmd = OutputCommandKind.Detach;
        }

        _detachCompletedEvent.Wait(500);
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

        MediaAlert?.Invoke($"Errore media '{label}': {errorMessage}");
    }

    private void OnMediaEndFadeToSafeSlate(string sourceId)
    {
        lock (_stateLock)
        {
            if (_programSource?.Id != sourceId || _safeSlateSource is null || _isTransitioning)
            {
                return;
            }

            _outgoingProgramSource = _programSource;
            _programSource = _safeSlateSource;
            _transitionDurationSeconds = 0.5;
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 0.0;
            _isTransitioning = true;
        }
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

        lock (_stateLock)
        {
            var safe = _safeSlateSource;
            if (safe is not null)
            {
                if (_programSource?.Id == sourceId)
                {
                    _programSource = safe;
                    _outgoingProgramSource = null;
                    _transitionProgress = 1.0;
                    _isTransitioning = false;
                    fellBackFromProgram = true;
                }
                else if (_outgoingProgramSource?.Id == sourceId)
                {
                    _outgoingProgramSource = null;
                    _transitionProgress = 1.0;
                    _isTransitioning = false;
                }
            }
        }

        string message = fellBackFromProgram
            ? $"{reason} — Program riportato in sicurezza su SAFE SLATE"
            : reason;

        SourceSignalLost?.Invoke(sourceId, message);
    }

    private MediaFoundationCameraSource? GetCameraSource(string sourceId)
    {
        lock (_sourcesLock)
        {
            return _dynamicSources.TryGetValue(sourceId, out var entry) ? entry.Camera : null;
        }
    }

    private WgcWindowCaptureSource? GetWgcSource(string sourceId)
    {
        lock (_sourcesLock)
        {
            return _dynamicSources.TryGetValue(sourceId, out var entry) ? entry.WgcCapture : null;
        }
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
        NativeTime.TimeBeginPeriod(1);
        try
        {
            double freq = Stopwatch.Frequency;
            long lastFrameStart = Stopwatch.GetTimestamp();
            long nextTargetTick = lastFrameStart;

            long statsWindowStart = lastFrameStart;
            int framesInWindow = 0;
            double workMsAccumulator = 0.0;
            long droppedFrames = 0;
            long frameCounter = 0;

            while (_running)
            {
                long frameStart = Stopwatch.GetTimestamp();
                double deltaSeconds = Math.Clamp((frameStart - lastFrameStart) / freq, 0.001, 0.1);
                lastFrameStart = frameStart;

                if (frameCounter > 15 && deltaSeconds > TargetFrameSeconds * 1.55)
                {
                    droppedFrames++;
                }

                ProcessPendingOutputCommands();
                ProcessPendingSourceDisposals();

                RenderSnapshot snapshot = AdvanceAndSnapshotState(deltaSeconds, out string? completedOutgoingId);
                if (!string.IsNullOrEmpty(completedOutgoingId))
                {
                    HandleAutoTransportOnProgramChange(enteredProgramId: null, leftProgramId: completedOutgoingId);
                }

                SwitcherStateUpdated?.Invoke(new AudioSwitcherSyncState(
                    PreviewSourceId: snapshot.PreviewId,
                    ProgramSourceId: snapshot.ProgramId,
                    OutgoingProgramSourceId: snapshot.OutgoingId,
                    TransitionProgress: snapshot.TransitionProgress,
                    IsTransitioning: snapshot.IsTransitioning,
                    FadeToBlackAmount: snapshot.FadeToBlackAmount));

                long gpuStart = Stopwatch.GetTimestamp();
                RenderFrameOnGpu(snapshot, readbackPreviews: (frameCounter & 1) == 0);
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
                            CanvasWidth: CanvasWidth,
                            CanvasHeight: CanvasHeight,
                            IsOutputActive: outputActive,
                            IsHardwareAccelerated: _deviceManager.IsHardwareAccelerated);
                    }

                    statsWindowStart = frameWorkEnd;
                    framesInWindow = 0;
                    workMsAccumulator = 0.0;
                }

                if (!outputActive)
                {
                    long stepTicks = (long)(TargetFrameSeconds * freq);
                    nextTargetTick += stepTicks;

                    long now = Stopwatch.GetTimestamp();
                    if (nextTargetTick < now - stepTicks)
                    {
                        nextTargetTick = now;
                    }

                    WaitUntilTick(nextTargetTick, freq);
                }
                else
                {
                    nextTargetTick = Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            ReleaseOutputSwapChain();
            ProcessPendingSourceDisposals();
            _detachCompletedEvent.Set();
            NativeTime.TimeEndPeriod(1);
        }
    }

    private void ProcessPendingSourceDisposals()
    {
        while (true)
        {
            DynamicSourceEntry? entry;
            lock (_sourcesLock)
            {
                if (_pendingDisposals.Count == 0)
                {
                    return;
                }

                entry = _pendingDisposals.Dequeue();
            }

            entry.Dispose();
        }
    }

    private static void WaitUntilTick(long targetTick, double freq)
    {
        while (true)
        {
            long now = Stopwatch.GetTimestamp();
            double remainingMs = ((targetTick - now) / freq) * 1000.0;
            if (remainingMs <= 0.0)
            {
                break;
            }

            if (remainingMs > 2.2)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(40);
            }
        }
    }

    private RenderSnapshot AdvanceAndSnapshotState(double deltaSeconds, out string? completedOutgoingId)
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
                    completedOutgoingId = _outgoingProgramSource?.Id;
                    FinishTransitionLocked(swapPreviewWithOutgoing: true);
                }
            }

            if (Math.Abs(_fadeToBlackAmount - _ftbTarget) > 0.0001)
            {
                double step = deltaSeconds / _ftbDurationSeconds;
                _fadeToBlackAmount = _fadeToBlackAmount < _ftbTarget
                    ? Math.Min(_ftbTarget, _fadeToBlackAmount + step)
                    : Math.Max(_ftbTarget, _fadeToBlackAmount - step);
            }

            double cycle = (_syncPhaseSeconds / 1.5) % 2.0;
            float syncPos = (float)(cycle <= 1.0 ? cycle : 2.0 - cycle);

            return new RenderSnapshot(
                PreviewId: _previewSource?.Id,
                ProgramId: _programSource?.Id,
                OutgoingId: _outgoingProgramSource?.Id,
                PreviewKind: _previewSource?.Kind ?? SourceKind.SafeSlate,
                ProgramKind: _programSource?.Kind ?? SourceKind.SafeSlate,
                OutgoingKind: _outgoingProgramSource?.Kind,
                TransitionProgress: (float)_transitionProgress,
                IsTransitioning: _isTransitioning,
                FadeToBlackAmount: (float)_fadeToBlackAmount,
                SyncCursorPos: syncPos);
        }
    }

    private void FinishTransitionLocked(bool swapPreviewWithOutgoing)
    {
        if (swapPreviewWithOutgoing && _outgoingProgramSource is not null)
        {
            _previewSource = _outgoingProgramSource;
        }

        _outgoingProgramSource = null;
        _transitionProgress = 1.0;
        _isTransitioning = false;
    }

    private void RenderFrameOnGpu(RenderSnapshot s, bool readbackPreviews)
    {
        var ctx = _deviceManager.Context;

        // Drena a 60fps i frame GPU zero-copy di tutte le sorgenti finestra WGC attive
        UpdateActiveWgcSourcesOnGpuThread(ctx);

        // Carica eventuali nuovi frame video FFmpeg solo per le sorgenti visibili in questo frame
        var pvwTex = ResolveSourceTexture(ctx, s.PreviewId, s.PreviewKind);

        bool blending = s.OutgoingKind.HasValue && s.TransitionProgress < 0.999f;
        string? idA = blending ? s.OutgoingId : s.ProgramId;
        SourceKind kindA = blending ? s.OutgoingKind!.Value : s.ProgramKind;
        string? idB = s.ProgramId;
        SourceKind kindB = s.ProgramKind;

        var pgmTexA = ResolveSourceTexture(ctx, idA, kindA);
        var pgmTexB = ResolveSourceTexture(ctx, idB, kindB);

        // Configurazione pipeline comune (fullscreen triangle)
        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.RSSetState(_rasterizerState);
        ctx.VSSetShader(_vertexShader);
        ctx.PSSetSampler(0, _linearSampler);
        ctx.PSSetConstantBuffer(0, _constantBuffer);

        // 1. Render PREVIEW (1920x1080) con aspect-fit
        ComputeAspectFitRect(pvwTex.Width, pvwTex.Height, CanvasWidth, CanvasHeight, out float pL, out float pT, out float pW, out float pH);
        var pvwParams = new CompositorConstantBuffer
        {
            MixFactor = 0.0f,
            FtbAmount = 0.0f,
            SyncCursorPos = s.SyncCursorPos,
            SourceAIsTestBars = s.PreviewKind == SourceKind.TestBars ? 1.0f : 0.0f,
            SourceBIsTestBars = 0.0f,
            DownscaleFilter = 0.0f,
            InvTargetWidth = 1.0f / CanvasWidth,
            InvTargetHeight = 1.0f / CanvasHeight,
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

        DrawComposePass(ctx, _pvwRtv, CanvasWidth, CanvasHeight, pvwTex.Srv, pvwTex.Srv, in pvwParams);

        // 2. Render PROGRAM (1920x1080) con cross-dissolve (FADE) + FTB + aspect-fit e FlipH indipendenti per A e B
        ComputeAspectFitRect(pgmTexA.Width, pgmTexA.Height, CanvasWidth, CanvasHeight, out float aL, out float aT, out float aW, out float aH);
        ComputeAspectFitRect(pgmTexB.Width, pgmTexB.Height, CanvasWidth, CanvasHeight, out float bL, out float bT, out float bW, out float bH);

        float mix = blending ? s.TransitionProgress : 0.0f;
        var pgmParams = new CompositorConstantBuffer
        {
            MixFactor = mix,
            FtbAmount = s.FadeToBlackAmount,
            SyncCursorPos = s.SyncCursorPos,
            SourceAIsTestBars = kindA == SourceKind.TestBars ? 1.0f : 0.0f,
            SourceBIsTestBars = kindB == SourceKind.TestBars ? 1.0f : 0.0f,
            DownscaleFilter = 0.0f,
            InvTargetWidth = 1.0f / CanvasWidth,
            InvTargetHeight = 1.0f / CanvasHeight,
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
            SourceBFlipH = pgmTexB.FlipHorizontal ? 1.0f : 0.0f
        };

        DrawComposePass(ctx, _pgmRtv, CanvasWidth, CanvasHeight, pgmTexA.Srv, pgmTexB.Srv, in pgmParams);

        // 3. Downscale GPU 640x360 + ping-pong staging readback (~30fps, zero stall sul 60fps)
        if (readbackPreviews)
        {
            UpdateUiPreviewReadback(ctx);
        }

        // 4. Presentazione Zero-Copy sulla OutputWindow SwapChain (se agganciata)
        if (_outputBackBufferRtv is not null && _outputWidth > 0 && _outputHeight > 0)
        {
            ComputeAspectFitRect(CanvasWidth, CanvasHeight, _outputWidth, _outputHeight, out float left, out float top, out float w, out float h);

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

            DrawPresentPass(ctx, _outputBackBufferRtv, _outputWidth, _outputHeight, _pgmSrv, in presentParams);
        }

        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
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
            return new ResolvedSourceTexture(_testBarsSrv, CanvasWidth, CanvasHeight, FlipHorizontal: false);
        }

        if (kind == SourceKind.SafeSlate || string.IsNullOrEmpty(sourceId))
        {
            return new ResolvedSourceTexture(_safeSlateSrv, CanvasWidth, CanvasHeight, FlipHorizontal: false);
        }

        DynamicSourceEntry? entry;
        lock (_sourcesLock)
        {
            _dynamicSources.TryGetValue(sourceId, out entry);
        }

        if (entry is null)
        {
            return new ResolvedSourceTexture(_safeSlateSrv, CanvasWidth, CanvasHeight, FlipHorizontal: false);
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

        int writeIdx = _stagingWriteIndex;
        int readIdx = 1 - writeIdx;

        ctx.CopyResource(_pvwStaging[writeIdx], _pvwSmallRt);
        ctx.CopyResource(_pgmStaging[writeIdx], _pgmSmallRt);
        _stagingPrimed[writeIdx] = true;

        if (_stagingPrimed[readIdx])
        {
            CopyStagingToBuffer(ctx, _pvwStaging[readIdx], _pvwCpuBuffer, _pvwFrameLock, ref _pvwSequence);
            CopyStagingToBuffer(ctx, _pgmStaging[readIdx], _pgmCpuBuffer, _pgmFrameLock, ref _pgmSequence);
        }

        _stagingWriteIndex = readIdx;
    }

    private static unsafe void CopyStagingToBuffer(
        ID3D11DeviceContext ctx,
        ID3D11Texture2D staging,
        byte[] destination,
        object bufferLock,
        ref long sequence)
    {
        MappedSubresource mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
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
            }
        }
        finally
        {
            ctx.Unmap(staging, 0);
        }
    }

    private void DrawComposePass(
        ID3D11DeviceContext ctx,
        ID3D11RenderTargetView rtv,
        int width,
        int height,
        ID3D11ShaderResourceView srvA,
        ID3D11ShaderResourceView srvB,
        in CompositorConstantBuffer parameters)
    {
        UpdateConstantBuffer(ctx, in parameters);
        ctx.OMSetRenderTargets(rtv);
        ctx.RSSetViewport(new Viewport(0, 0, width, height));
        ctx.PSSetShader(_composeShader);
        ctx.PSSetShaderResource(0, srvA);
        ctx.PSSetShaderResource(1, srvB);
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

        try
        {
            var hr = _outputSwapChain.Present(1, PresentFlags.None);
            if (hr.Failure)
            {
                ReleaseOutputSwapChain();
                return false;
            }

            return true;
        }
        catch
        {
            ReleaseOutputSwapChain();
            return false;
        }
    }

    private void ProcessPendingOutputCommands()
    {
        OutputCommandKind cmd;
        nint hwnd;
        int width;
        int height;

        lock (_outputCmdLock)
        {
            cmd = _pendingOutputCmd;
            hwnd = _pendingHwnd;
            width = _pendingWidth;
            height = _pendingHeight;
            _pendingOutputCmd = OutputCommandKind.None;
        }

        switch (cmd)
        {
            case OutputCommandKind.Attach:
                AttachSwapChainInternal(hwnd, width, height);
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

    private void AttachSwapChainInternal(nint hwnd, int width, int height)
    {
        if (hwnd == _currentOutputHwnd && _outputSwapChain is not null)
        {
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
        }
        catch
        {
            ReleaseOutputSwapChain();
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
        }
        catch
        {
            ReleaseOutputSwapChain();
        }
    }

    private void ReleaseOutputSwapChain()
    {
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

        _detachCompletedEvent.Dispose();
        _deviceManager.Dispose();
    }

    private enum OutputCommandKind
    {
        None = 0,
        Attach = 1,
        Resize = 2,
        Detach = 3
    }

    private readonly record struct ResolvedSourceTexture(
        ID3D11ShaderResourceView Srv,
        int Width,
        int Height,
        bool FlipHorizontal);

    private readonly record struct RenderSnapshot(
        string? PreviewId,
        string? ProgramId,
        string? OutgoingId,
        SourceKind PreviewKind,
        SourceKind ProgramKind,
        SourceKind? OutgoingKind,
        float TransitionProgress,
        bool IsTransitioning,
        float FadeToBlackAmount,
        float SyncCursorPos);

    private sealed class DynamicSourceEntry(
        InputSource source,
        ID3D11Texture2D? texture,
        ID3D11ShaderResourceView srv,
        FFmpegMediaSource? media,
        WgcWindowCaptureSource? wgcCapture,
        MediaFoundationCameraSource? camera,
        int sourceWidth,
        int sourceHeight,
        byte[]? thumbnailBgra) : IDisposable
    {
        public InputSource Source { get; } = source;
        public ID3D11ShaderResourceView Srv { get; } = srv;
        public FFmpegMediaSource? Media { get; } = media;
        public WgcWindowCaptureSource? WgcCapture { get; } = wgcCapture;
        public MediaFoundationCameraSource? Camera { get; } = camera;
        public int SourceWidth { get; } = sourceWidth;
        public int SourceHeight { get; } = sourceHeight;
        public byte[]? ThumbnailBgra { get; } = thumbnailBgra;

        public void Dispose()
        {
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
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        public static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        public static extern uint TimeEndPeriod(uint uPeriod);
    }
}
