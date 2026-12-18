using System.Diagnostics;
using System.Runtime.InteropServices;
using KHvision.Core.Models;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using D3D11Device = Vortice.Direct3D11.ID3D11Device;
using D3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using D3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace KHvision.Engine.Video;

/// <summary>
/// Sorgente di cattura finestre/applicazioni a 60fps zero-copy su GPU basata su Windows.Graphics.Capture (WGC):
/// - Condivide l'ID3D11Device del compositor tramite IDirect3DDevice WinRT (CreateDirect3D11DeviceFromDXGIDevice)
/// - Usa Direct3D11CaptureFramePool.CreateFreeThreaded drenato direttamente sul thread compositor D3D11
/// - Copia frame in GPU (CopyResource / CopySubresourceRegion) senza passaggi in CPU a regime
/// - Gestisce resize a caldo della finestra, minimizzazione (hold ultimo frame valido), cursore ON/OFF live,
///   disabilitazione bordo giallo Win11 (protetto per compatibilità Win10) e chiusura finestra (Closed -> fallback sicuro).
/// </summary>
internal sealed unsafe class WgcWindowCaptureSource : IDisposable
{
    private static readonly Guid IidGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IidGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid IidDirect3DDxgiInterfaceAccess = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid IidD3D11Texture2D = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private static readonly long ThumbnailRefreshIntervalTicks = (long)(Stopwatch.Frequency * 1.5);

    private readonly object _captureLock = new();
    private readonly object _thumbnailLock = new();
    private readonly Action<string, string>? _onSignalLost;

    // Risorse WinRT WGC protette da _captureLock
    private IDirect3DDevice? _winRtDevice;
    private GraphicsCaptureItem? _captureItem;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _captureSession;
    private SizeInt32 _poolSize;

    // Risorse GPU D3D11 possedute dal thread compositor (aggiornate solo su UpdateFrameOnGpuThread / Dispose)
    private D3D11Texture2D _gpuTexture;
    private ID3D11ShaderResourceView _gpuSrv;

    // Miniatura 320x180 BGRA32 (iniziale nera, poi aggiornata al primo frame catturato e su resize)
    private byte[] _thumbnailBgra;
    private long _thumbnailVersion;
    private bool _hasCapturedThumbnail;
    private long _lastThumbnailTick;

    private volatile bool _captureCursor;
    private volatile bool _isSignalLost;
    private volatile bool _disposed;
    private int _textureWidth;
    private int _textureHeight;

    public WgcWindowCaptureSource(
        string sourceId,
        WindowCaptureTarget target,
        D3D11Device device,
        bool captureCursor,
        Action<string, string>? onSignalLost)
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new NotSupportedException(
                "Windows.Graphics.Capture non è supportato su questa versione di Windows (richiede Windows 10 1903+).");
        }

        if (!Win32WindowEnumerator.IsWindowAlive(target.Handle))
        {
            throw new InvalidOperationException($"La finestra '{target.Title}' non è più aperta.");
        }

        SourceId = sourceId;
        WindowHandle = target.Handle;
        WindowTitle = target.Title;
        ProcessName = target.ProcessName;
        _captureCursor = captureCursor;
        _onSignalLost = onSignalLost;

        try
        {
            _winRtDevice = CreateWinRtDirect3DDevice(device);
            _captureItem = CreateCaptureItemForWindow(target.Handle);

            SizeInt32 itemSize = _captureItem.Size;
            int initW = Math.Max(16, itemSize.Width > 0 ? itemSize.Width : target.Width);
            int initH = Math.Max(16, itemSize.Height > 0 ? itemSize.Height : target.Height);

            _poolSize = new SizeInt32(initW, initH);
            _textureWidth = initW;
            _textureHeight = initH;

            (_gpuTexture, _gpuSrv) = CreateCaptureTexture(device, initW, initH);
            _thumbnailBgra = CreateSolidBlackThumbnail();
            _thumbnailVersion = 0;

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _winRtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                numberOfBuffers: 2,
                size: _poolSize);

            _captureItem.Closed += OnCaptureItemClosed;

            _captureSession = _framePool.CreateCaptureSession(_captureItem);
            _captureSession.IsCursorCaptureEnabled = captureCursor;

            // Rimuove il bordo giallo di cattura su Windows 11 mantenendo compatibilità piena con Windows 10
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348) &&
                ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                try
                {
                    _captureSession.IsBorderRequired = false;
                }
                catch
                {
                    // Alcune policy di sistema o versioni intermedie possono ignorare IsBorderRequired
                }
            }

            _captureSession.StartCapture();
        }
        catch
        {
            ReleaseCaptureResourcesLocked();
            _gpuSrv?.Dispose();
            _gpuTexture?.Dispose();
            throw;
        }
    }

    public string SourceId { get; }
    public nint WindowHandle { get; }
    public string WindowTitle { get; }
    public string ProcessName { get; }

    public int TextureWidth => Volatile.Read(ref _textureWidth);
    public int TextureHeight => Volatile.Read(ref _textureHeight);
    public bool IsSignalLost => _isSignalLost;
    public bool CaptureCursor => _captureCursor;
    public long ThumbnailVersion => Volatile.Read(ref _thumbnailVersion);

    public ID3D11ShaderResourceView ShaderResourceView => _gpuSrv;

    public void SetCaptureCursor(bool enabled)
    {
        _captureCursor = enabled;

        lock (_captureLock)
        {
            if (_disposed || _isSignalLost || _captureSession is null)
            {
                return;
            }

            try
            {
                _captureSession.IsCursorCaptureEnabled = enabled;
            }
            catch
            {
                // Ignora se la sessione WGC si sta chiudendo contestualmente
            }
        }
    }

    public bool TryGetThumbnail(out byte[] bgraPixels, out int width, out int height)
    {
        lock (_thumbnailLock)
        {
            bgraPixels = _thumbnailBgra;
            width = ImageTextureLoader.ThumbnailWidth;
            height = ImageTextureLoader.ThumbnailHeight;
            return true;
        }
    }

    /// <summary>
    /// Chiamato esclusivamente sul thread compositor D3D11 a 60fps:
    /// drena i frame WGC fino all'ultimo disponibile e copia in GPU senza passaggi in CPU.
    /// Se la finestra è minimizzata o non ci sono nuovi frame, trattiene l'ultimo frame valido.
    /// </summary>
    public void UpdateFrameOnGpuThread(D3D11Device device, D3D11DeviceContext ctx)
    {
        if (_disposed || _isSignalLost)
        {
            return;
        }

        Direct3D11CaptureFrame? latestFrame = null;
        bool needPoolRecreate = false;
        SizeInt32 newPoolSize = default;

        lock (_captureLock)
        {
            if (_disposed || _isSignalLost || _framePool is null)
            {
                return;
            }

            try
            {
                // Drena tutta la coda tenendo solo il fotogramma più recente (latenza minima)
                while (true)
                {
                    Direct3D11CaptureFrame? next = _framePool.TryGetNextFrame();
                    if (next is null)
                    {
                        break;
                    }

                    latestFrame?.Dispose();
                    latestFrame = next;
                }
            }
            catch
            {
                latestFrame?.Dispose();
                return;
            }

            if (latestFrame is null)
            {
                return;
            }

            SizeInt32 contentSize = latestFrame.ContentSize;
            if (contentSize.Width > 0 && contentSize.Height > 0 &&
                (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height))
            {
                needPoolRecreate = true;
                newPoolSize = contentSize;
            }
        }

        bool sizeChanged = false;
        try
        {
            SizeInt32 contentSize = latestFrame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
            {
                return;
            }

            using D3D11Texture2D? srcTexture = ExtractD3D11TextureFromSurface(latestFrame.Surface);
            if (srcTexture is null)
            {
                return;
            }

            Texture2DDescription srcDesc = srcTexture.Description;
            int copyW = Math.Min(contentSize.Width, (int)srcDesc.Width);
            int copyH = Math.Min(contentSize.Height, (int)srcDesc.Height);
            if (copyW <= 0 || copyH <= 0)
            {
                return;
            }

            if (copyW != _textureWidth || copyH != _textureHeight)
            {
                var (newTex, newSrv) = CreateCaptureTexture(device, copyW, copyH);
                _gpuSrv.Dispose();
                _gpuTexture.Dispose();
                _gpuTexture = newTex;
                _gpuSrv = newSrv;

                Volatile.Write(ref _textureWidth, copyW);
                Volatile.Write(ref _textureHeight, copyH);
                sizeChanged = true;
            }

            if (copyW == (int)srcDesc.Width && copyH == (int)srcDesc.Height)
            {
                // Percorso rapido 100% zero-copy GPU-to-GPU
                ctx.CopyResource(_gpuTexture, srcTexture);
            }
            else
            {
                // Durante un resize live della finestra, copia esattamente ContentSize evitando bordi residui
                var srcBox = new Box(0, 0, 0, copyW, copyH, 1);
                ctx.CopySubresourceRegion(_gpuTexture, 0, 0, 0, 0, srcTexture, 0, srcBox);
            }

            // Cattura miniatura reale al primo frame valido (e in caso di resize con rate-limit)
            long nowTick = Stopwatch.GetTimestamp();
            if (!_hasCapturedThumbnail ||
                (sizeChanged && (nowTick - _lastThumbnailTick) >= ThumbnailRefreshIntervalTicks))
            {
                CaptureThumbnailFromGpuTexture(device, ctx, _gpuTexture, copyW, copyH);
                _hasCapturedThumbnail = true;
                _lastThumbnailTick = nowTick;
            }
        }
        finally
        {
            latestFrame.Dispose();
        }

        if (needPoolRecreate)
        {
            lock (_captureLock)
            {
                if (!_disposed && !_isSignalLost && _framePool is not null && _winRtDevice is not null)
                {
                    try
                    {
                        _framePool.Recreate(
                            _winRtDevice,
                            DirectXPixelFormat.B8G8R8A8UIntNormalized,
                            numberOfBuffers: 2,
                            size: newPoolSize);
                        _poolSize = newPoolSize;
                    }
                    catch
                    {
                        // La finestra può chiudersi durante il Recreate: l'evento Closed gestirà lo stato offline
                    }
                }
            }
        }
    }

    private void CaptureThumbnailFromGpuTexture(
        D3D11Device device,
        D3D11DeviceContext ctx,
        D3D11Texture2D sourceTexture,
        int width,
        int height)
    {
        try
        {
            using var staging = device.CreateTexture2D(new Texture2DDescription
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

            ctx.CopyResource(staging, sourceTexture);

            MappedSubresource mapped = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                byte[] fullBgra = new byte[width * height * 4];
                int dstRowBytes = width * 4;
                int srcPitch = (int)mapped.RowPitch;
                byte* srcPtr = (byte*)mapped.DataPointer;

                fixed (byte* dstPtr = fullBgra)
                {
                    if (srcPitch == dstRowBytes)
                    {
                        Buffer.MemoryCopy(srcPtr, dstPtr, fullBgra.Length, fullBgra.Length);
                    }
                    else
                    {
                        for (int y = 0; y < height; y++)
                        {
                            Buffer.MemoryCopy(
                                srcPtr + y * srcPitch,
                                dstPtr + y * dstRowBytes,
                                dstRowBytes,
                                dstRowBytes);
                        }
                    }
                }

                byte[] thumb = ImageTextureLoader.CreateLetterboxedThumbnailBgra(fullBgra, width, height);
                lock (_thumbnailLock)
                {
                    _thumbnailBgra = thumb;
                    Volatile.Write(ref _thumbnailVersion, _thumbnailVersion + 1);
                }
            }
            finally
            {
                ctx.Unmap(staging, 0);
            }
        }
        catch
        {
            // La generazione miniatura è best-effort e non deve mai interrompere il compositor
        }
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args)
    {
        bool shouldNotify = false;

        lock (_captureLock)
        {
            if (!_disposed && !_isSignalLost)
            {
                _isSignalLost = true;
                shouldNotify = true;
                ReleaseCaptureResourcesLocked();
            }
        }

        if (shouldNotify)
        {
            _onSignalLost?.Invoke(SourceId, $"Finestra catturata chiusa: {ProcessName} — {WindowTitle}");
        }
    }

    private void ReleaseCaptureResourcesLocked()
    {
        if (_captureItem is not null)
        {
            try
            {
                _captureItem.Closed -= OnCaptureItemClosed;
            }
            catch
            {
                // Ignora errori di detach evento durante teardown
            }

            _captureItem = null;
        }

        if (_captureSession is not null)
        {
            try
            {
                _captureSession.Dispose();
            }
            catch
            {
                // Ignora errori di dispose sessione già chiusa
            }

            _captureSession = null;
        }

        if (_framePool is not null)
        {
            try
            {
                _framePool.Dispose();
            }
            catch
            {
                // Ignora errori di dispose pool
            }

            _framePool = null;
        }

        if (_winRtDevice is not null)
        {
            try
            {
                _winRtDevice.Dispose();
            }
            catch
            {
                // Ignora errori di dispose device WinRT
            }

            _winRtDevice = null;
        }
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseCaptureResourcesLocked();
        }

        _gpuSrv.Dispose();
        _gpuTexture.Dispose();
    }

    private static (D3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateCaptureTexture(
        D3D11Device device,
        int width,
        int height)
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
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        var texture = device.CreateTexture2D(desc);
        var srv = device.CreateShaderResourceView(texture);
        return (texture, srv);
    }

    private static byte[] CreateSolidBlackThumbnail()
    {
        byte[] bgra = new byte[ImageTextureLoader.ThumbnailWidth * ImageTextureLoader.ThumbnailHeight * 4];
        for (int i = 3; i < bgra.Length; i += 4)
        {
            bgra[i] = 255;
        }

        return bgra;
    }

    private static IDirect3DDevice CreateWinRtDirect3DDevice(D3D11Device d3dDevice)
    {
        using var dxgiDevice = d3dDevice.QueryInterface<IDXGIDevice>();
        int hr = CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out nint graphicsDevicePtr);
        if (hr < 0 || graphicsDevicePtr == nint.Zero)
        {
            Marshal.ThrowExceptionForHR(hr);
            throw new InvalidOperationException("Impossibile creare IDirect3DDevice WinRT dal device D3D11.");
        }

        try
        {
            return MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
        }
        finally
        {
            Marshal.Release(graphicsDevicePtr);
        }
    }

    private static GraphicsCaptureItem CreateCaptureItemForWindow(nint hwnd)
    {
        nint interopPtr = nint.Zero;
        nint itemPtr = nint.Zero;

        try
        {
            var factoryRef = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
            Guid interopIid = IidGraphicsCaptureItemInterop;
            int qiHr = Marshal.QueryInterface(factoryRef.ThisPtr, in interopIid, out interopPtr);
            if (qiHr < 0 || interopPtr == nint.Zero)
            {
                Marshal.ThrowExceptionForHR(qiHr);
            }

            // IGraphicsCaptureItemInterop vtable: [0] QI, [1] AddRef, [2] Release, [3] CreateForWindow
            nint* vtable = *(nint**)interopPtr;
            var createForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];

            Guid itemIid = IidGraphicsCaptureItem;
            int hr = createForWindow(interopPtr, hwnd, &itemIid, &itemPtr);
            if (hr < 0 || itemPtr == nint.Zero)
            {
                Marshal.ThrowExceptionForHR(hr);
                throw new InvalidOperationException("Impossibile creare GraphicsCaptureItem per la finestra selezionata.");
            }

            return GraphicsCaptureItem.FromAbi(itemPtr);
        }
        finally
        {
            if (itemPtr != nint.Zero)
            {
                Marshal.Release(itemPtr);
            }

            if (interopPtr != nint.Zero)
            {
                Marshal.Release(interopPtr);
            }
        }
    }

    private static D3D11Texture2D? ExtractD3D11TextureFromSurface(IDirect3DSurface surface)
    {
        nint surfacePtr = nint.Zero;
        nint accessPtr = nint.Zero;

        try
        {
            surfacePtr = MarshalInterface<IDirect3DSurface>.FromManaged(surface);
            if (surfacePtr == nint.Zero)
            {
                return null;
            }

            Guid accessIid = IidDirect3DDxgiInterfaceAccess;
            int qiHr = Marshal.QueryInterface(surfacePtr, in accessIid, out accessPtr);
            if (qiHr < 0 || accessPtr == nint.Zero)
            {
                return null;
            }

            // IDirect3DDxgiInterfaceAccess vtable: [0] QI, [1] AddRef, [2] Release, [3] GetInterface
            nint* vtable = *(nint**)accessPtr;
            var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)vtable[3];

            Guid texIid = IidD3D11Texture2D;
            nint texPtr = nint.Zero;
            int hr = getInterface(accessPtr, &texIid, &texPtr);
            if (hr < 0 || texPtr == nint.Zero)
            {
                return null;
            }

            // Vortice ID3D11Texture2D assume la proprietà del puntatore COM AddRef'd da GetInterface
            return new D3D11Texture2D(texPtr);
        }
        finally
        {
            if (accessPtr != nint.Zero)
            {
                Marshal.Release(accessPtr);
            }

            if (surfacePtr != nint.Zero)
            {
                Marshal.Release(surfacePtr);
            }
        }
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = false, PreserveSig = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);
}
