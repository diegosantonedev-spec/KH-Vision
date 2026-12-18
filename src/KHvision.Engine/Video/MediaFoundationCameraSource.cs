using System.Diagnostics;
using System.Runtime.InteropServices;
using KHvision.Core.Models;
using KHvision.Engine.Audio;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using WinRT;
using D3D11Device = Vortice.Direct3D11.ID3D11Device;
using D3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using D3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace KHvision.Engine.Video;

/// <summary>
/// Sorgente Telecamera USB / Capture Card HDMI basata su Media Foundation (MediaCapture + MediaFrameReader):
/// - ExclusiveControl con fallback automatico a SharedReadOnly, MemoryPreference.Cpu (compatibilità 100% multi-GPU)
/// - MediaEncodingSubtypes.Bgra8 + AcquisitionMode.Realtime (latenza minima, zero code arretrate)
/// - Doppio buffer CPU preallocato -> upload D3D11 Dynamic (WriteDiscard) sul thread compositor 60fps
/// - Watchdog 3.5s + intercettazione MediaCapture.Failed e UnauthorizedAccessException -> fallback sicuro SAFE SLATE
/// - ReconnectAsync() in-place conservando SourceId, slot nel deck e routing audio opzionale WASAPI.
/// </summary>
internal sealed class MediaFoundationCameraSource : IDisposable
{
    private static readonly Guid IidMemoryBufferByteAccess = new("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D");
    private static readonly long InitialFrameGraceTicks = (long)(Stopwatch.Frequency * 5.0);
    private static readonly long ActiveWatchdogTimeoutTicks = (long)(Stopwatch.Frequency * 3.5);
    private static readonly long ThumbnailRefreshIntervalTicks = (long)(Stopwatch.Frequency * 1.5);

    private readonly object _frameSwapLock = new();
    private readonly object _thumbnailLock = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private readonly Action<string, string>? _onSignalLost;
    private readonly WasapiCaptureAudioFeed? _audioFeed;
    private readonly Timer _watchdogTimer;

    // Sessione Media Foundation (gestita sotto _lifecycleLock)
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;

    // Doppio buffer BGRA32 preallocato (zero allocazioni GC a regime per-frame)
    private byte[] _frontFrameBuffer;
    private byte[] _backFrameBuffer;
    private int _bufferWidth;
    private int _bufferHeight;
    private long _frameVersion;
    private long _uploadedVersion;

    // Texture GPU D3D11 Dynamic (posseduta esclusivamente dal thread compositor dopo il costruttore)
    private D3D11Texture2D _gpuTexture;
    private ID3D11ShaderResourceView _gpuSrv;
    private int _gpuTextureWidth;
    private int _gpuTextureHeight;

    // Miniatura 320x180 BGRA32
    private byte[] _thumbnailBgra;
    private long _thumbnailVersion;
    private bool _hasCapturedThumbnail;
    private long _lastThumbnailTick;

    // Watchdog & stato live
    private long _sessionStartedTick;
    private long _lastFrameReceivedTick;
    private volatile bool _hasReceivedAnyFrameInSession;
    private volatile bool _isSignalLost;
    private volatile bool _flipHorizontal;
    private volatile string _actualResolutionLabel;
    private volatile bool _disposed;

    private MediaFoundationCameraSource(
        string sourceId,
        CameraDeviceInfo deviceInfo,
        CameraFormatOption? preferredFormat,
        D3D11Device d3dDevice,
        bool flipHorizontal,
        WasapiCaptureAudioFeed? audioFeed,
        Action<string, string>? onSignalLost)
    {
        SourceId = sourceId;
        DeviceId = deviceInfo.DeviceId;
        DisplayName = deviceInfo.DisplayName;
        PreferredFormat = preferredFormat;
        _flipHorizontal = flipHorizontal;
        _audioFeed = audioFeed;
        _onSignalLost = onSignalLost;

        int initW = preferredFormat?.Width > 0 ? preferredFormat.Width : 1280;
        int initH = preferredFormat?.Height > 0 ? preferredFormat.Height : 720;
        _bufferWidth = initW;
        _bufferHeight = initH;
        _frontFrameBuffer = new byte[initW * initH * 4];
        _backFrameBuffer = new byte[initW * initH * 4];

        (_gpuTexture, _gpuSrv) = CreateDynamicTexture(d3dDevice, initW, initH);
        _gpuTextureWidth = initW;
        _gpuTextureHeight = initH;

        _thumbnailBgra = CreateSolidBlackThumbnail();
        _actualResolutionLabel = preferredFormat?.DisplayLabel ?? $"{initW}x{initH}";

        _watchdogTimer = new Timer(OnWatchdogTick, null, Timeout.Infinite, Timeout.Infinite);
    }

    public static async Task<MediaFoundationCameraSource> CreateAsync(
        string sourceId,
        CameraDeviceInfo deviceInfo,
        CameraFormatOption? preferredFormat,
        D3D11Device d3dDevice,
        bool flipHorizontal,
        WasapiCaptureAudioFeed? audioFeed,
        Action<string, string>? onSignalLost)
    {
        var source = new MediaFoundationCameraSource(
            sourceId,
            deviceInfo,
            preferredFormat,
            d3dDevice,
            flipHorizontal,
            audioFeed,
            onSignalLost);

        try
        {
            await source.StartCaptureSessionAsync();
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public string SourceId { get; }
    public string DeviceId { get; }
    public string DisplayName { get; }
    public CameraFormatOption? PreferredFormat { get; }
    internal WasapiCaptureAudioFeed? AudioFeed => _audioFeed;

    public int TextureWidth => Volatile.Read(ref _gpuTextureWidth);
    public int TextureHeight => Volatile.Read(ref _gpuTextureHeight);
    public bool IsSignalLost => _isSignalLost;
    public long ThumbnailVersion => Volatile.Read(ref _thumbnailVersion);
    public string ActualResolutionLabel => _actualResolutionLabel;

    public bool FlipHorizontal
    {
        get => _flipHorizontal;
        set => _flipHorizontal = value;
    }

    public ID3D11ShaderResourceView ShaderResourceView => _gpuSrv;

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
    /// Riconnette la stessa telecamera in-place mantenendo SourceId, posizione nel deck e routing audio.
    /// </summary>
    public async Task<(bool Success, string? ErrorMessage)> ReconnectAsync()
    {
        if (_disposed)
        {
            return (false, "Sorgente telecamera non più attiva.");
        }

        try
        {
            await StartCaptureSessionAsync();
            _audioFeed?.Reconnect();
            return (true, null);
        }
        catch (UnauthorizedAccessException)
        {
            return (false, "Accesso alla fotocamera negato da Windows (Impostazioni > Privacy > Fotocamera).");
        }
        catch (Exception ex)
        {
            return (false, $"Impossibile riconnettere '{DisplayName}': {ex.Message}");
        }
    }

    /// <summary>
    /// Chiamato esclusivamente dal thread compositor D3D11 a 60Hz: carica il frame BGRA32 solo se aggiornato.
    /// </summary>
    public unsafe void UploadPendingFrameIfNeeded(D3D11Device device, D3D11DeviceContext ctx)
    {
        if (_disposed)
        {
            return;
        }

        long version = Volatile.Read(ref _frameVersion);
        if (version == _uploadedVersion || version == 0)
        {
            return;
        }

        lock (_frameSwapLock)
        {
            int w = _bufferWidth;
            int h = _bufferHeight;
            if (w <= 0 || h <= 0 || _frontFrameBuffer.Length < w * h * 4)
            {
                return;
            }

            if (w != _gpuTextureWidth || h != _gpuTextureHeight)
            {
                var (newTex, newSrv) = CreateDynamicTexture(device, w, h);
                _gpuSrv.Dispose();
                _gpuTexture.Dispose();
                _gpuTexture = newTex;
                _gpuSrv = newSrv;

                Volatile.Write(ref _gpuTextureWidth, w);
                Volatile.Write(ref _gpuTextureHeight, h);
            }

            MappedSubresource mapped = ctx.Map(_gpuTexture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
            try
            {
                int srcRowBytes = w * 4;
                int dstPitch = (int)mapped.RowPitch;
                byte* dstPtr = (byte*)mapped.DataPointer;

                fixed (byte* srcPtr = _frontFrameBuffer)
                {
                    if (dstPitch == srcRowBytes)
                    {
                        Buffer.MemoryCopy(srcPtr, dstPtr, srcRowBytes * h, srcRowBytes * h);
                    }
                    else
                    {
                        for (int y = 0; y < h; y++)
                        {
                            Buffer.MemoryCopy(
                                srcPtr + y * srcRowBytes,
                                dstPtr + y * dstPitch,
                                srcRowBytes,
                                srcRowBytes);
                        }
                    }
                }
            }
            finally
            {
                ctx.Unmap(_gpuTexture, 0);
            }

            _uploadedVersion = _frameVersion;
        }
    }

    private async Task StartCaptureSessionAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(MediaFoundationCameraSource));
            }

            await StopCaptureSessionLockedAsync();

            MediaFrameSourceGroup? group = await MediaFrameSourceGroup.FromIdAsync(DeviceId).AsTask();
            if (group is null)
            {
                var allGroups = await MediaFrameSourceGroup.FindAllAsync().AsTask();
                group = allGroups.FirstOrDefault(g => string.Equals(g.Id, DeviceId, StringComparison.OrdinalIgnoreCase));
            }

            if (group is null)
            {
                throw new InvalidOperationException($"Dispositivo video '{DisplayName}' non trovato o scollegato.");
            }

            MediaFrameSourceInfo? colorInfo = CameraDeviceEnumerator.SelectPreferredColorSourceInfo(group);
            if (colorInfo is null)
            {
                throw new InvalidOperationException($"Il dispositivo '{DisplayName}' non espone uno stream video colore.");
            }

            bool exclusiveMode = true;
            MediaCapture capture = new();
            try
            {
                await capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    SourceGroup = group,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu
                }).AsTask();
            }
            catch (UnauthorizedAccessException)
            {
                capture.Dispose();
                throw new UnauthorizedAccessException(
                    "Accesso alla fotocamera negato da Windows. Verifica Impostazioni > Privacy e sicurezza > Fotocamera.");
            }
            catch (Exception ex) when (IsAccessDeniedHResult(ex))
            {
                capture.Dispose();
                throw new UnauthorizedAccessException(
                    "Accesso alla fotocamera negato da Windows. Verifica Impostazioni > Privacy e sicurezza > Fotocamera.");
            }
            catch
            {
                // Fallback automatico a SharedReadOnly se la camera è già aperta da un'altra applicazione
                capture.Dispose();
                exclusiveMode = false;
                capture = new MediaCapture();

                try
                {
                    await capture.InitializeAsync(new MediaCaptureInitializationSettings
                    {
                        SourceGroup = group,
                        StreamingCaptureMode = StreamingCaptureMode.Video,
                        SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                        MemoryPreference = MediaCaptureMemoryPreference.Cpu
                    }).AsTask();
                }
                catch (Exception sharedEx) when (IsAccessDeniedHResult(sharedEx))
                {
                    capture.Dispose();
                    throw new UnauthorizedAccessException(
                        "Accesso alla fotocamera negato da Windows. Verifica Impostazioni > Privacy e sicurezza > Fotocamera.");
                }
            }

            if (!capture.FrameSources.TryGetValue(colorInfo.Id, out MediaFrameSource? frameSource) || frameSource is null)
            {
                frameSource = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
            }

            if (frameSource is null)
            {
                capture.Dispose();
                throw new InvalidOperationException($"Stream video colore non disponibile su '{DisplayName}'.");
            }

            // Applica il formato richiesto se abbiamo ExclusiveControl
            if (exclusiveMode && PreferredFormat is not null)
            {
                MediaFrameFormat? matched = FindBestMatchingFormat(frameSource.SupportedFormats, PreferredFormat);
                if (matched is not null)
                {
                    try
                    {
                        await frameSource.SetFormatAsync(matched).AsTask();
                    }
                    catch
                    {
                        // Se il driver rifiuta il profilo specifico, prosegue con il formato corrente
                    }
                }
            }

            UpdateActualFormatMetadata(frameSource.CurrentFormat);

            // Chiede BGRA8 nativo a Media Foundation (gestisce MJPG, YUY2, NV12 -> BGRA8 automaticamente)
            MediaFrameReader reader;
            try
            {
                reader = await capture.CreateFrameReaderAsync(frameSource, MediaEncodingSubtypes.Bgra8).AsTask();
            }
            catch
            {
                reader = await capture.CreateFrameReaderAsync(frameSource).AsTask();
            }

            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;

            capture.Failed += OnMediaCaptureFailed;
            reader.FrameArrived += OnFrameArrived;

            MediaFrameReaderStartStatus status = await reader.StartAsync().AsTask();
            if (status != MediaFrameReaderStartStatus.Success)
            {
                reader.FrameArrived -= OnFrameArrived;
                capture.Failed -= OnMediaCaptureFailed;
                reader.Dispose();
                capture.Dispose();
                throw new InvalidOperationException($"Impossibile avviare lo stream video ({status}).");
            }

            _mediaCapture = capture;
            _frameReader = reader;
            _isSignalLost = false;
            _hasReceivedAnyFrameInSession = false;
            _hasCapturedThumbnail = false;

            long nowTick = Stopwatch.GetTimestamp();
            Volatile.Write(ref _sessionStartedTick, nowTick);
            Volatile.Write(ref _lastFrameReceivedTick, nowTick);

            _watchdogTimer.Change(1000, 1000);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_disposed || _isSignalLost)
        {
            return;
        }

        using MediaFrameReference? frameRef = sender.TryAcquireLatestFrame();
        VideoMediaFrame? videoFrame = frameRef?.VideoMediaFrame;
        SoftwareBitmap? rawBitmap = videoFrame?.SoftwareBitmap;
        if (rawBitmap is null)
        {
            return;
        }

        SoftwareBitmap? convertedBitmap = null;
        try
        {
            SoftwareBitmap bgraBitmap = rawBitmap;
            if (rawBitmap.BitmapPixelFormat != BitmapPixelFormat.Bgra8 ||
                rawBitmap.BitmapAlphaMode == BitmapAlphaMode.Straight)
            {
                convertedBitmap = SoftwareBitmap.Convert(
                    rawBitmap,
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied);
                bgraBitmap = convertedBitmap;
            }

            int width = bgraBitmap.PixelWidth;
            int height = bgraBitmap.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            int neededBytes = width * height * 4;
            bool resolutionChanged = false;

            // Copia pixel direttamente dal BitmapBuffer WinRT nel back-buffer (zero allocazioni a regime)
            if (_backFrameBuffer.Length != neededBytes)
            {
                _backFrameBuffer = new byte[neededBytes];
                resolutionChanged = true;
            }

            CopySoftwareBitmapToBgraBuffer(bgraBitmap, _backFrameBuffer, width, height);

            lock (_frameSwapLock)
            {
                if (_frontFrameBuffer.Length != neededBytes)
                {
                    _frontFrameBuffer = new byte[neededBytes];
                    resolutionChanged = true;
                }

                (_frontFrameBuffer, _backFrameBuffer) = (_backFrameBuffer, _frontFrameBuffer);
                _bufferWidth = width;
                _bufferHeight = height;
                Volatile.Write(ref _frameVersion, _frameVersion + 1);
            }

            long nowTick = Stopwatch.GetTimestamp();
            Volatile.Write(ref _lastFrameReceivedTick, nowTick);
            _hasReceivedAnyFrameInSession = true;

            if (!_hasCapturedThumbnail ||
                (resolutionChanged && (nowTick - _lastThumbnailTick) >= ThumbnailRefreshIntervalTicks))
            {
                byte[] thumb = ImageTextureLoader.CreateLetterboxedThumbnailBgra(_frontFrameBuffer, width, height);
                lock (_thumbnailLock)
                {
                    _thumbnailBgra = thumb;
                    Volatile.Write(ref _thumbnailVersion, _thumbnailVersion + 1);
                }

                _hasCapturedThumbnail = true;
                _lastThumbnailTick = nowTick;
            }
        }
        catch
        {
            // Ignora frame isolato corrotto durante riconfigurazione driver
        }
        finally
        {
            convertedBitmap?.Dispose();
            rawBitmap.Dispose();
        }
    }

    private void OnMediaCaptureFailed(MediaCapture sender, MediaCaptureFailedEventArgs errorEventArgs)
    {
        string detail = string.IsNullOrWhiteSpace(errorEventArgs.Message)
            ? $"codice 0x{errorEventArgs.Code:X8}"
            : errorEventArgs.Message;

        TriggerSignalLostAsync($"Segnale telecamera interrotto ({DisplayName}: {detail})");
    }

    private void OnWatchdogTick(object? state)
    {
        if (_disposed || _isSignalLost)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_hasReceivedAnyFrameInSession)
        {
            long last = Volatile.Read(ref _lastFrameReceivedTick);
            if ((now - last) > ActiveWatchdogTimeoutTicks)
            {
                TriggerSignalLostAsync($"Segnale video assente da oltre 3s su '{DisplayName}' (dispositivo scollegato?)");
            }
        }
        else
        {
            long started = Volatile.Read(ref _sessionStartedTick);
            if ((now - started) > InitialFrameGraceTicks)
            {
                TriggerSignalLostAsync($"Nessun fotogramma ricevuto da '{DisplayName}' (segnale HDMI/USB assente)");
            }
        }
    }

    private void TriggerSignalLostAsync(string reason)
    {
        if (_disposed || _isSignalLost)
        {
            return;
        }

        _isSignalLost = true;
        _watchdogTimer.Change(Timeout.Infinite, Timeout.Infinite);

        // Rilascia in sicurezza la sessione MediaCapture su thread pool per evitare deadlock nel callback WinRT
        _ = Task.Run(async () =>
        {
            try
            {
                await _lifecycleLock.WaitAsync();
                try
                {
                    await StopCaptureSessionLockedAsync();
                }
                finally
                {
                    _lifecycleLock.Release();
                }
            }
            catch
            {
                // Ignora errori di teardown su dispositivo già scollegato
            }
        });

        _onSignalLost?.Invoke(SourceId, reason);
    }

    private async Task StopCaptureSessionLockedAsync()
    {
        _watchdogTimer.Change(Timeout.Infinite, Timeout.Infinite);

        if (_frameReader is not null)
        {
            var reader = _frameReader;
            _frameReader = null;
            reader.FrameArrived -= OnFrameArrived;

            try
            {
                await reader.StopAsync().AsTask();
            }
            catch
            {
                // Ignora errori di stop su dispositivo già scollegato
            }

            try
            {
                reader.Dispose();
            }
            catch
            {
                // Ignora errori di dispose reader
            }
        }

        if (_mediaCapture is not null)
        {
            var cap = _mediaCapture;
            _mediaCapture = null;
            cap.Failed -= OnMediaCaptureFailed;

            try
            {
                cap.Dispose();
            }
            catch
            {
                // Ignora errori di dispose capture
            }
        }
    }

    private void UpdateActualFormatMetadata(MediaFrameFormat? format)
    {
        if (format?.VideoFormat is null)
        {
            return;
        }

        int w = (int)format.VideoFormat.Width;
        int h = (int)format.VideoFormat.Height;
        double fps = format.FrameRate is not null && format.FrameRate.Denominator > 0
            ? (double)format.FrameRate.Numerator / format.FrameRate.Denominator
            : 30.0;

        if (w > 0 && h > 0)
        {
            _actualResolutionLabel = $"{w}x{h} @ {Math.Round(fps):0}fps";
        }
    }

    private static MediaFrameFormat? FindBestMatchingFormat(
        IReadOnlyList<MediaFrameFormat> supported,
        CameraFormatOption desired)
    {
        MediaFrameFormat? best = null;
        int bestScore = int.MinValue;

        foreach (MediaFrameFormat fmt in supported)
        {
            if (fmt.VideoFormat is null || fmt.FrameRate is null || fmt.FrameRate.Denominator == 0)
            {
                continue;
            }

            int w = (int)fmt.VideoFormat.Width;
            int h = (int)fmt.VideoFormat.Height;
            double fps = (double)fmt.FrameRate.Numerator / fmt.FrameRate.Denominator;

            if (w != desired.Width || h != desired.Height)
            {
                continue;
            }

            int fpsDiff = Math.Abs((int)Math.Round(fps) - (int)Math.Round(desired.Fps));
            int score = 1000 - fpsDiff * 20 + CameraDeviceEnumerator.GetSubtypePriority(fmt.Subtype ?? string.Empty);

            if (string.Equals(fmt.Subtype, desired.Subtype, StringComparison.OrdinalIgnoreCase))
            {
                score += 100;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = fmt;
            }
        }

        return best;
    }

    private static unsafe void CopySoftwareBitmapToBgraBuffer(SoftwareBitmap bitmap, byte[] destination, int width, int height)
    {
        using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
        BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);
        using IMemoryBufferReference reference = buffer.CreateReference();

        nint refPtr = nint.Zero;
        nint byteAccessPtr = nint.Zero;

        try
        {
            refPtr = MarshalInterface<IMemoryBufferReference>.FromManaged(reference);
            if (refPtr == nint.Zero)
            {
                return;
            }

            Guid iid = IidMemoryBufferByteAccess;
            int qiHr = Marshal.QueryInterface(refPtr, in iid, out byteAccessPtr);
            if (qiHr < 0 || byteAccessPtr == nint.Zero)
            {
                return;
            }

            // IMemoryBufferByteAccess vtable: [0] QI, [1] AddRef, [2] Release, [3] GetBuffer
            nint* vtable = *(nint**)byteAccessPtr;
            var getBuffer = (delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)vtable[3];

            byte* srcBase = null;
            uint capacity = 0;
            int hr = getBuffer(byteAccessPtr, &srcBase, &capacity);
            if (hr < 0 || srcBase is null || capacity == 0)
            {
                return;
            }

            int rowBytes = width * 4;
            int srcStride = plane.Stride;
            byte* srcStart = srcBase + plane.StartIndex;

            fixed (byte* dstPtr = destination)
            {
                if (srcStride == rowBytes)
                {
                    long bytesToCopy = Math.Min((long)rowBytes * height, Math.Max(0L, (long)capacity - plane.StartIndex));
                    if (bytesToCopy > 0)
                    {
                        Buffer.MemoryCopy(srcStart, dstPtr, destination.Length, bytesToCopy);
                    }
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        long srcOffset = plane.StartIndex + (long)y * srcStride;
                        if (srcOffset + rowBytes > capacity)
                        {
                            break;
                        }

                        Buffer.MemoryCopy(
                            srcBase + srcOffset,
                            dstPtr + y * rowBytes,
                            rowBytes,
                            rowBytes);
                    }
                }
            }
        }
        finally
        {
            if (byteAccessPtr != nint.Zero)
            {
                Marshal.Release(byteAccessPtr);
            }

            if (refPtr != nint.Zero)
            {
                Marshal.Release(refPtr);
            }
        }
    }

    private static bool IsAccessDeniedHResult(Exception ex) =>
        ex is UnauthorizedAccessException || ex.HResult == unchecked((int)0x80070005);

    private static (D3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateDynamicTexture(
        D3D11Device device,
        int width,
        int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)Math.Max(16, width),
            Height = (uint)Math.Max(16, height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watchdogTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _watchdogTimer.Dispose();

        _lifecycleLock.Wait();
        try
        {
            StopCaptureSessionLockedAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Ignora eccezioni in chiusura
        }
        finally
        {
            _lifecycleLock.Release();
            _lifecycleLock.Dispose();
        }

        _audioFeed?.Dispose();
        _gpuSrv.Dispose();
        _gpuTexture.Dispose();
    }
}
