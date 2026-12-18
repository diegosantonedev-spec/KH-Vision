using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace KHvision.Engine.Video;

/// <summary>
/// Compositor broadcast hardware Direct3D 11 a 60fps:
/// - Canvas interno 1920x1080 BGRA32 (PVW + PGM)
/// - Transizioni CUT / FADE e oscuramento FTB eseguiti in Pixel Shader HLSL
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

    private readonly object _stateLock = new();
    private readonly object _outputCmdLock = new();
    private readonly object _pvwFrameLock = new();
    private readonly object _pgmFrameLock = new();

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

    public D3D11VideoCompositor()
    {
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

    public void Initialize(InputSource initialPreview, InputSource initialProgram)
    {
        lock (_stateLock)
        {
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

    public void SetPreview(InputSource source)
    {
        lock (_stateLock)
        {
            _previewSource = source;
        }
    }

    public void Cut()
    {
        lock (_stateLock)
        {
            if (_previewSource is null)
            {
                return;
            }

            if (_isTransitioning)
            {
                FinishTransitionLocked(swapPreviewWithOutgoing: false);
            }

            var previousProgram = _programSource;
            _programSource = _previewSource;
            if (previousProgram is not null)
            {
                _previewSource = previousProgram;
            }

            _outgoingProgramSource = null;
            _transitionProgress = 1.0;
            _isTransitioning = false;
        }
    }

    public void StartFade(int durationMs)
    {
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
                FinishTransitionLocked(swapPreviewWithOutgoing: false);
            }

            _outgoingProgramSource = _programSource;
            _programSource = _previewSource;
            _transitionDurationSeconds = Math.Max(0.05, durationMs / 1000.0);
            _transitionElapsedSeconds = 0.0;
            _transitionProgress = 0.0;
            _isTransitioning = true;
        }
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

        // Attende il rilascio effettivo della SwapChain sul thread D3D11 prima della distruzione dell'HWND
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

                // Conta frame drop se l'intervallo supera 1.5x il budget 60fps dopo il warm-up
                if (frameCounter > 15 && deltaSeconds > TargetFrameSeconds * 1.55)
                {
                    droppedFrames++;
                }

                ProcessPendingOutputCommands();

                RenderSnapshot snapshot = AdvanceAndSnapshotState(deltaSeconds);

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

                // Tempo di esecuzione GPU/CPU effettivo (esclusa l'attesa VSync/pacing)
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

                // Frame pacing preciso a 60fps quando la SwapChain non gestisce già il VSync
                if (!outputActive)
                {
                    long stepTicks = (long)(TargetFrameSeconds * freq);
                    nextTargetTick += stepTicks;

                    long now = Stopwatch.GetTimestamp();
                    if (nextTargetTick < now - stepTicks)
                    {
                        // Recupera drift dopo eventuali pause del sistema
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
            _detachCompletedEvent.Set();
            NativeTime.TimeEndPeriod(1);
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

    private RenderSnapshot AdvanceAndSnapshotState(double deltaSeconds)
    {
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

            // Onda triangolare fluida [0..1] a velocità costante (1 corsa ogni 1.5s a 60fps)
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

        // Configurazione pipeline comune (fullscreen triangle)
        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.RSSetState(_rasterizerState);
        ctx.VSSetShader(_vertexShader);
        ctx.PSSetSampler(0, _linearSampler);
        ctx.PSSetConstantBuffer(0, _constantBuffer);

        // 1. Render PREVIEW (1920x1080)
        var pvwSrv = ResolveSourceSrv(s.PreviewKind);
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
            ContentHeight = 1.0f
        };

        DrawComposePass(ctx, _pvwRtv, CanvasWidth, CanvasHeight, pvwSrv, pvwSrv, in pvwParams);

        // 2. Render PROGRAM (1920x1080) con eventuale cross-dissolve (FADE) + FTB
        bool blending = s.OutgoingKind.HasValue && s.TransitionProgress < 0.999f;
        SourceKind kindA = blending ? s.OutgoingKind!.Value : s.ProgramKind;
        SourceKind kindB = s.ProgramKind;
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
            ContentHeight = 1.0f
        };

        DrawComposePass(
            ctx,
            _pgmRtv,
            CanvasWidth,
            CanvasHeight,
            ResolveSourceSrv(kindA),
            ResolveSourceSrv(kindB),
            in pgmParams);

        // 3. Downscale GPU 640x360 + ping-pong staging readback (~30fps, zero stall sul 60fps)
        if (readbackPreviews)
        {
            UpdateUiPreviewReadback(ctx);
        }

        // 4. Presentazione Zero-Copy sulla OutputWindow SwapChain (se agganciata)
        if (_outputBackBufferRtv is not null && _outputWidth > 0 && _outputHeight > 0)
        {
            ComputeAspect16x9Rect(_outputWidth, _outputHeight, out float left, out float top, out float w, out float h);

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

        // Sgancia SRV prima del frame successivo per evitare hazard D3D11
        ctx.PSSetShaderResource(0, null!);
        ctx.PSSetShaderResource(1, null!);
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

        // GPU copy asincrona sul buffer writeIdx
        ctx.CopyResource(_pvwStaging[writeIdx], _pvwSmallRt);
        ctx.CopyResource(_pgmStaging[writeIdx], _pgmSmallRt);
        _stagingPrimed[writeIdx] = true;

        // CPU readback dal buffer completato 2 frame fa (readIdx) -> zero pipeline stall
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
                // Se il dispositivo o l'HWND è stato invalidato, sgancia in modo sicuro senza crash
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

            // Impedisce a DXGI di gestire Alt+Enter interferendo con OutputWindow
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

    private ID3D11ShaderResourceView ResolveSourceSrv(SourceKind kind) =>
        kind == SourceKind.TestBars ? _testBarsSrv : _safeSlateSrv;

    private static void ComputeAspect16x9Rect(int width, int height, out float left, out float top, out float rectW, out float rectH)
    {
        const double targetAspect = 16.0 / 9.0;
        double currentAspect = width / (double)height;

        if (Math.Abs(currentAspect - targetAspect) < 0.001)
        {
            left = 0.0f;
            top = 0.0f;
            rectW = 1.0f;
            rectH = 1.0f;
            return;
        }

        if (currentAspect > targetAspect)
        {
            rectW = (float)(targetAspect / currentAspect);
            rectH = 1.0f;
            left = (1.0f - rectW) * 0.5f;
            top = 0.0f;
        }
        else
        {
            rectW = 1.0f;
            rectH = (float)(currentAspect / targetAspect);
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

    private static class NativeTime
    {
        [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
        public static extern uint TimeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
        public static extern uint TimeEndPeriod(uint uPeriod);
    }
}
