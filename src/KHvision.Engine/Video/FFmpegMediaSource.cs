using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using KHvision.Core.Enums;
using KHvision.Core.Models;
using KHvision.Engine.Audio;
using Vortice.Direct3D11;
using Vortice.DXGI;
using D3D11Device = Vortice.Direct3D11.ID3D11Device;
using D3D11DeviceContext = Vortice.Direct3D11.ID3D11DeviceContext;
using D3D11Texture2D = Vortice.Direct3D11.ID3D11Texture2D;

namespace KHvision.Engine.Video;

/// <summary>
/// Sorgente Media Player Video/Audio basata su FFmpeg.AutoGen 8.1.0 (LGPL):
/// - Architettura completamente disaccoppiata su 2 thread dedicati:
///   1) Thread Demux + Audio (AboveNormal): legge pacchetti, decodifica audio via libswresample -> 48kHz float32 stereo
///      e mantiene sempre 200–400ms di anticipo nel doppio ring-buffer WASAPI senza mai bloccarsi sul pacing video.
///   2) Thread Video Decode + Pacing: estrae i pacchetti compressi dalla coda, decodifica/scala BGRA32 (libswscale)
///      e sincronizza i frame sul master clock audio (con fallback Stopwatch monotono) senza mai toccare l'audio.
/// - Pre-fill audio iniziale (~200ms) su Play / Seek / Loop prima di sbloccare il consumo WASAPI (zero underrun).
/// - Riconfigurazione dinamica libswresample (44.1kHz, mono, 5.1, HE-AAC/SBR) e diagnostica Debug underrun/overrun.
/// </summary>
internal sealed unsafe class FFmpegMediaSource : IDisposable
{
    private const int AudioTargetSampleRate = AudioRingBufferFeed.TargetSampleRate; // 48000
    private const int AudioTargetChannels = AudioRingBufferFeed.TargetChannels;     // 2 (stereo)
    private const int MaxVideoWidth = 1920;
    private const int MaxVideoHeight = 1080;

    // Soglie buffering disaccoppiato (audio sempre 200–400ms in anticipo su bus attivo)
    private const double PreFillAudioTargetSeconds = 0.200;
    private const double AudioHighWatermarkSeconds = 0.360;
    private const double AudioSafetyMaxSeconds = 0.900;
    private const int MinVideoPacketsForThrottle = 12;
    private const int TargetVideoPacketsNoAudio = 24;
    private const int MaxVideoPacketQueueSize = 180;

    private readonly object _controlLock = new();
    private readonly object _frameSwapLock = new();
    private readonly object _videoQueueLock = new();
    private readonly object _clockLock = new();

    private readonly AutoResetEvent _demuxWakeSignal = new(false);
    private readonly AutoResetEvent _videoWakeSignal = new(false);
    private readonly ManualResetEventSlim _previewFrameReadyEvent = new(false);
    private readonly ManualResetEventSlim _videoEofConsumedEvent = new(false);

    private readonly DualBusAudioRingFeed _audioFeed;
    private readonly Action<string>? _onEndFadeToSafeSlate;
    private readonly Action<string, string>? _onMediaError;

    // Coda compressa di pacchetti video tra DemuxThread e VideoThread (memoria minima, zero blocchi audio)
    private readonly Queue<QueuedVideoPacket> _videoPacketQueue = new(64);

    // Risorse FFmpeg possedute dal Demux/Audio thread (dopo il costruttore)
    private AVFormatContext* _formatCtx;
    private AVCodecContext* _audioCodecCtx;
    private SwrContext* _swrCtx;
    private AVFrame* _audioFrame;
    private AVPacket* _demuxPacket;

    // Parametri correnti configurati in _swrCtx (per riconfigurazione dinamica HE-AAC / cambi formato)
    private int _swrInSampleRate;
    private AVSampleFormat _swrInSampleFmt = AVSampleFormat.AV_SAMPLE_FMT_NONE;
    private int _swrInChannels;
    private AVChannelOrder _swrInChannelOrder = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC;
    private ulong _swrInChannelMask;

    // Risorse FFmpeg possedute dal Video thread (dopo il costruttore)
    private AVCodecContext* _videoCodecCtx;
    private SwsContext* _swsCtx;
    private AVFrame* _videoFrame;
    private int _videoCodecGeneration;

    // Metadati stream
    private int _videoStreamIndex = -1;
    private int _audioStreamIndex = -1;
    private double _videoTimeBase;
    private double _audioTimeBase;
    private double _streamStartTimeSeconds;
    private double _fallbackFrameDurationSeconds = 1.0 / 30.0;
    private double _durationSeconds;
    private double _lastDecodedVideoPts;

    // Cursore continuo campioni audio scritti nel ring-buffer (solo DemuxThread)
    private double _audioCursorSeconds;
    private bool _audioPtsInitialized;
    private volatile bool _audioEofReached;

    // Triplo buffer CPU -> GPU (scambio O(1) del solo puntatore sotto _frameSwapLock:
    // zero lock durante libswscale sul VideoThread e zero lock durante Map/MemoryCopy/Unmap sul CompositorThread)
    private byte[] _readyFrameBuffer;
    private byte[] _decodeFrameBuffer;
    private byte[] _uploadFrameBuffer;
    private long _frameVersion;
    private long _uploadedVersion;

    // Scratch buffer audio float32 riusabile per swr_convert (solo DemuxThread)
    private float[] _audioResampleScratch = new float[32768];

    // Risorse GPU D3D11
    private readonly D3D11Texture2D _gpuTexture;
    private readonly ID3D11ShaderResourceView _gpuSrv;

    // Master fallback clock monotono (protetto da _clockLock)
    private bool _fallbackClockInitialized;
    private double _fallbackClockBasePts;
    private long _fallbackClockStartTick;
    private double _lastObservedClockSeconds;

    // Stato trasporto protetto da _controlLock
    private bool _isPlaying;
    private bool _autoStartOnLive = true;
    private MediaEndAction _endAction = MediaEndAction.HoldLastFrame;
    private double _currentPositionSeconds;
    private bool _hasPendingSeek;
    private double _pendingSeekSeconds;
    private bool _reachedEndOfFile;
    private bool _needsPrebuffer;
    private string? _errorMessage;

    // Generazione seek e flag preview-frame atomici
    private int _seekGeneration;
    private volatile bool _renderOnePreviewFrame;
    private volatile bool _prebufferingActive;

    private readonly Thread _demuxThread;
    private readonly Thread _videoThread;
    private volatile bool _running = true;
    private bool _disposed;

    public FFmpegMediaSource(
        string sourceId,
        string filePath,
        D3D11Device device,
        Action<string>? onEndFadeToSafeSlate,
        Action<string, string>? onMediaError = null)
    {
        SourceId = sourceId;
        FilePath = filePath;
        _onEndFadeToSafeSlate = onEndFadeToSafeSlate;
        _onMediaError = onMediaError;
        _audioFeed = new DualBusAudioRingFeed(sourceId);

        try
        {
            OpenFFmpegContexts(filePath);

            int frameByteSize = TextureWidth * TextureHeight * 4;
            _readyFrameBuffer = new byte[frameByteSize];
            _decodeFrameBuffer = new byte[frameByteSize];
            _uploadFrameBuffer = new byte[frameByteSize];

            _gpuTexture = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)TextureWidth,
                Height = (uint)TextureHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.None
            });
            _gpuSrv = device.CreateShaderResourceView(_gpuTexture);

            DecodeInitialPreviewFrame();
            ThumbnailBgra = ImageTextureLoader.CreateLetterboxedThumbnailBgra(
                _readyFrameBuffer,
                TextureWidth,
                TextureHeight);

            _demuxThread = new Thread(DemuxAudioLoop)
            {
                Name = $"KHvision.FFmpeg.Demux.{sourceId}",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };

            _videoThread = new Thread(VideoDecodeAndPaceLoop)
            {
                Name = $"KHvision.FFmpeg.Video.{sourceId}",
                IsBackground = true,
                Priority = ThreadPriority.Normal
            };

            _demuxThread.Start();
            _videoThread.Start();
        }
        catch
        {
            ClearVideoPacketQueue();
            DisposeNativeResources();
            _gpuSrv?.Dispose();
            _gpuTexture?.Dispose();
            _demuxWakeSignal.Dispose();
            _videoWakeSignal.Dispose();
            _previewFrameReadyEvent.Dispose();
            _videoEofConsumedEvent.Dispose();
            throw;
        }
    }

    public string SourceId { get; }
    public string FilePath { get; }
    public int TextureWidth { get; private set; }
    public int TextureHeight { get; private set; }
    public int OriginalWidth { get; private set; }
    public int OriginalHeight { get; private set; }
    public bool HasAudio => _audioStreamIndex >= 0;
    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0.0, _durationSeconds));
    public byte[] ThumbnailBgra { get; }

    public ID3D11ShaderResourceView ShaderResourceView => _gpuSrv;
    internal DualBusAudioRingFeed AudioFeed => _audioFeed;

    public bool AutoStartOnLive
    {
        get { lock (_controlLock) return _autoStartOnLive; }
        set { lock (_controlLock) _autoStartOnLive = value; }
    }

    public MediaEndAction EndAction
    {
        get { lock (_controlLock) return _endAction; }
        set { lock (_controlLock) _endAction = value; }
    }

    public void Play()
    {
        bool needPrebuffer;
        lock (_controlLock)
        {
            if (_isPlaying && !_reachedEndOfFile)
            {
                return;
            }

            if (_reachedEndOfFile)
            {
                _pendingSeekSeconds = 0.0;
                _hasPendingSeek = true;
                _reachedEndOfFile = false;
                Interlocked.Increment(ref _seekGeneration);
            }

            _errorMessage = null;
            _isPlaying = true;

            // Se abbiamo audio e il buffer ha meno di 150ms (es. primo avvio o dopo seek/EOF),
            // esegue un rapido pre-fill iniziale prima di sbloccare il consumo WASAPI.
            needPrebuffer = HasAudio && (_hasPendingSeek || _audioFeed.MaxBufferedSeconds < 0.150);
            _needsPrebuffer = needPrebuffer;
        }

        if (needPrebuffer)
        {
            _prebufferingActive = true;
            _audioFeed.SetPrebuffering(true);
        }
        else
        {
            _prebufferingActive = false;
            _audioFeed.SetPrebuffering(false);
            AnchorFallbackClockFromCurrentPosition();
        }

        _audioFeed.SetPlaying(true);
        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
    }

    public void Pause()
    {
        double currentClk = GetCurrentPlaybackClockSeconds();
        lock (_controlLock)
        {
            _isPlaying = false;
            _needsPrebuffer = false;
            if (currentClk > 0.0)
            {
                _currentPositionSeconds = currentClk;
            }
        }

        lock (_clockLock)
        {
            _fallbackClockInitialized = false;
            _lastObservedClockSeconds = currentClk;
        }

        _prebufferingActive = false;
        _audioFeed.SetPlaying(false);
        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
    }

    public void StopAndReset()
    {
        lock (_controlLock)
        {
            _isPlaying = false;
            _reachedEndOfFile = false;
            _pendingSeekSeconds = 0.0;
            _hasPendingSeek = true;
            _currentPositionSeconds = 0.0;
            _needsPrebuffer = false;
            _errorMessage = null;
            Interlocked.Increment(ref _seekGeneration);
        }

        ResetPlaybackClock(0.0);
        _prebufferingActive = false;
        _audioFeed.SetPlaying(false);
        _audioFeed.SetPrebuffering(true);
        _audioFeed.Clear();
        ClearVideoPacketQueue();

        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
    }

    public void RestartAndPlay()
    {
        lock (_controlLock)
        {
            _reachedEndOfFile = false;
            _pendingSeekSeconds = 0.0;
            _hasPendingSeek = true;
            _currentPositionSeconds = 0.0;
            _errorMessage = null;
            _isPlaying = true;
            _needsPrebuffer = HasAudio;
            Interlocked.Increment(ref _seekGeneration);
        }

        ResetPlaybackClock(0.0);
        _prebufferingActive = HasAudio;
        _audioFeed.SetPrebuffering(HasAudio);
        _audioFeed.Clear();
        _audioFeed.ResetDiagnostics();
        _audioFeed.SetPlaying(true);
        ClearVideoPacketQueue();

        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
    }

    public void Seek(TimeSpan position)
    {
        double target = Math.Clamp(position.TotalSeconds, 0.0, Math.Max(0.0, _durationSeconds));
        bool wasPlaying;
        lock (_controlLock)
        {
            wasPlaying = _isPlaying;
            _reachedEndOfFile = false;
            _pendingSeekSeconds = target;
            _hasPendingSeek = true;
            _currentPositionSeconds = target;
            _errorMessage = null;
            _needsPrebuffer = wasPlaying && HasAudio;
            Interlocked.Increment(ref _seekGeneration);
        }

        ResetPlaybackClock(target);
        _prebufferingActive = wasPlaying && HasAudio;
        _audioFeed.SetPrebuffering(true);
        _audioFeed.Clear();
        ClearVideoPacketQueue();

        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
    }

    public MediaTransportState GetTransportState()
    {
        lock (_controlLock)
        {
            double dur = Math.Max(0.0, _durationSeconds);
            double pos = Math.Clamp(_currentPositionSeconds, 0.0, dur > 0 ? dur : _currentPositionSeconds);
            double rem = Math.Max(0.0, dur - pos);

            return new MediaTransportState(
                SourceId: SourceId,
                IsPlaying: _isPlaying,
                Position: TimeSpan.FromSeconds(pos),
                Duration: TimeSpan.FromSeconds(dur),
                Remaining: TimeSpan.FromSeconds(rem),
                AutoStartOnLive: _autoStartOnLive,
                EndAction: _endAction,
                HasAudio: HasAudio,
                IsReady: !_disposed && _errorMessage is null,
                ErrorMessage: _errorMessage);
        }
    }

    /// <summary>
    /// Chiamato esclusivamente dal thread compositor D3D11 (50/60Hz): carica il nuovo frame solo se cambiato.
    /// Il lock copre esclusivamente lo swap O(1) del puntatore del buffer pronto; Map/MemoryCopy/Unmap girano senza lock.
    /// </summary>
    public void UploadPendingFrameIfNeeded(D3D11DeviceContext ctx)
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

        long claimedVersion;
        lock (_frameSwapLock)
        {
            claimedVersion = _frameVersion;
            if (claimedVersion == _uploadedVersion || claimedVersion == 0)
            {
                return;
            }

            (_uploadFrameBuffer, _readyFrameBuffer) = (_readyFrameBuffer, _uploadFrameBuffer);
        }

        byte[] sourceBuffer = _uploadFrameBuffer;
        MappedSubresource mapped = ctx.Map(_gpuTexture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int srcRowBytes = TextureWidth * 4;
            int dstPitch = (int)mapped.RowPitch;
            byte* dstPtr = (byte*)mapped.DataPointer;

            fixed (byte* srcPtr = sourceBuffer)
            {
                if (dstPitch == srcRowBytes)
                {
                    Buffer.MemoryCopy(srcPtr, dstPtr, sourceBuffer.Length, sourceBuffer.Length);
                }
                else
                {
                    for (int y = 0; y < TextureHeight; y++)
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

        _uploadedVersion = claimedVersion;
    }

    private void OpenFFmpegContexts(string filePath)
    {
        AVFormatContext* fmt = null;
        int ret = ffmpeg.avformat_open_input(&fmt, filePath, null, null);
        if (ret < 0 || fmt is null)
        {
            throw new InvalidOperationException($"Impossibile aprire il file video ({FormatFFmpegError(ret)}).");
        }

        _formatCtx = fmt;

        ret = ffmpeg.avformat_find_stream_info(_formatCtx, null);
        if (ret < 0)
        {
            throw new InvalidOperationException($"Impossibile leggere gli stream del file video ({FormatFFmpegError(ret)}).");
        }

        _videoStreamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, null, 0);
        if (_videoStreamIndex < 0)
        {
            throw new InvalidOperationException("Il file selezionato non contiene una traccia video valida.");
        }

        _audioStreamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);

        // Apertura decoder video
        AVStream* vStream = _formatCtx->streams[_videoStreamIndex];
        _videoTimeBase = ffmpeg.av_q2d(vStream->time_base);

        // Origine temporale unificata per audio e video (garantisce stessa scala PTS per lip-sync)
        if (_formatCtx->start_time != ffmpeg.AV_NOPTS_VALUE)
        {
            _streamStartTimeSeconds = _formatCtx->start_time / (double)ffmpeg.AV_TIME_BASE;
        }
        else if (vStream->start_time != ffmpeg.AV_NOPTS_VALUE)
        {
            _streamStartTimeSeconds = vStream->start_time * _videoTimeBase;
        }
        else
        {
            _streamStartTimeSeconds = 0.0;
        }

        AVRational fpsRational = ffmpeg.av_guess_frame_rate(_formatCtx, vStream, null);
        if (fpsRational.num > 0 && fpsRational.den > 0)
        {
            double fps = ffmpeg.av_q2d(fpsRational);
            if (fps is >= 1.0 and <= 240.0)
            {
                _fallbackFrameDurationSeconds = 1.0 / fps;
            }
        }

        AVCodec* vCodec = ffmpeg.avcodec_find_decoder(vStream->codecpar->codec_id);
        if (vCodec is null)
        {
            throw new InvalidOperationException("Codec video non supportato.");
        }

        _videoCodecCtx = ffmpeg.avcodec_alloc_context3(vCodec);
        ffmpeg.avcodec_parameters_to_context(_videoCodecCtx, vStream->codecpar);
        _videoCodecCtx->thread_count = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

        ret = ffmpeg.avcodec_open2(_videoCodecCtx, vCodec, null);
        if (ret < 0)
        {
            throw new InvalidOperationException($"Impossibile inizializzare il decoder video ({FormatFFmpegError(ret)}).");
        }

        OriginalWidth = _videoCodecCtx->width;
        OriginalHeight = _videoCodecCtx->height;
        if (OriginalWidth <= 0 || OriginalHeight <= 0)
        {
            throw new InvalidOperationException("Risoluzione video non valida.");
        }

        ComputeTargetDimensions(OriginalWidth, OriginalHeight, out int dstW, out int dstH);
        TextureWidth = dstW;
        TextureHeight = dstH;

        _swsCtx = ffmpeg.sws_getContext(
            OriginalWidth,
            OriginalHeight,
            _videoCodecCtx->pix_fmt,
            TextureWidth,
            TextureHeight,
            AVPixelFormat.AV_PIX_FMT_BGRA,
            (int)SwsFlags.SWS_BILINEAR,
            null,
            null,
            null);

        if (_swsCtx is null)
        {
            throw new InvalidOperationException("Impossibile inizializzare il convertitore colori libswscale.");
        }

        if (_formatCtx->duration > 0 && _formatCtx->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            _durationSeconds = _formatCtx->duration / (double)ffmpeg.AV_TIME_BASE;
        }
        else if (vStream->duration > 0 && vStream->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            _durationSeconds = vStream->duration * _videoTimeBase;
        }

        // Apertura opzionale decoder audio + libswresample (FFmpeg 8.1 AVChannelLayout nativo)
        if (_audioStreamIndex >= 0)
        {
            AVStream* aStream = _formatCtx->streams[_audioStreamIndex];
            _audioTimeBase = ffmpeg.av_q2d(aStream->time_base);

            AVCodec* aCodec = ffmpeg.avcodec_find_decoder(aStream->codecpar->codec_id);
            if (aCodec is not null)
            {
                _audioCodecCtx = ffmpeg.avcodec_alloc_context3(aCodec);
                ffmpeg.avcodec_parameters_to_context(_audioCodecCtx, aStream->codecpar);

                if (ffmpeg.avcodec_open2(_audioCodecCtx, aCodec, null) >= 0)
                {
                    AVChannelLayout initialInLayout = _audioCodecCtx->ch_layout.nb_channels > 0
                        ? _audioCodecCtx->ch_layout
                        : aStream->codecpar->ch_layout;

                    int inRate = _audioCodecCtx->sample_rate > 0
                        ? _audioCodecCtx->sample_rate
                        : aStream->codecpar->sample_rate;

                    AVSampleFormat inFmt = _audioCodecCtx->sample_fmt != AVSampleFormat.AV_SAMPLE_FMT_NONE
                        ? _audioCodecCtx->sample_fmt
                        : (AVSampleFormat)aStream->codecpar->format;

                    if (inRate <= 0 || inFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE ||
                        !InitializeOrUpdateResampler(initialInLayout, inFmt, inRate))
                    {
                        var tmpCtx = _audioCodecCtx;
                        ffmpeg.avcodec_free_context(&tmpCtx);
                        _audioCodecCtx = null;
                        _audioStreamIndex = -1;
                    }
                }
                else
                {
                    var tmpCtx = _audioCodecCtx;
                    ffmpeg.avcodec_free_context(&tmpCtx);
                    _audioCodecCtx = null;
                    _audioStreamIndex = -1;
                }
            }
            else
            {
                _audioStreamIndex = -1;
            }
        }

        _videoFrame = ffmpeg.av_frame_alloc();
        _audioFrame = ffmpeg.av_frame_alloc();
        _demuxPacket = ffmpeg.av_packet_alloc();
    }

    private bool InitializeOrUpdateResampler(AVChannelLayout sourceLayout, AVSampleFormat inFmt, int inSampleRate)
    {
        if (inSampleRate <= 0 || inFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
        {
            return false;
        }

        AVChannelLayout outLayout = default;
        ffmpeg.av_channel_layout_default(&outLayout, AudioTargetChannels);

        AVChannelLayout inLayout = default;
        if (sourceLayout.nb_channels > 0 && sourceLayout.order != AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC)
        {
            if (ffmpeg.av_channel_layout_copy(&inLayout, &sourceLayout) < 0)
            {
                ffmpeg.av_channel_layout_default(&inLayout, Math.Max(1, sourceLayout.nb_channels));
            }
        }
        else
        {
            int fallbackCh = sourceLayout.nb_channels > 0 ? sourceLayout.nb_channels : AudioTargetChannels;
            ffmpeg.av_channel_layout_default(&inLayout, fallbackCh);
        }

        SwrContext* swr = null;
        int swrRet = ffmpeg.swr_alloc_set_opts2(
            &swr,
            &outLayout,
            AVSampleFormat.AV_SAMPLE_FMT_FLT,
            AudioTargetSampleRate,
            &inLayout,
            inFmt,
            inSampleRate,
            0,
            null);

        int configuredChannels = inLayout.nb_channels;
        AVChannelOrder configuredOrder = inLayout.order;
        ulong configuredMask = inLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? inLayout.u.mask : 0UL;

        ffmpeg.av_channel_layout_uninit(&outLayout);
        ffmpeg.av_channel_layout_uninit(&inLayout);

        if (swrRet < 0 || swr is null)
        {
            return false;
        }

        int initRet = ffmpeg.swr_init(swr);
        if (initRet < 0)
        {
            ffmpeg.swr_free(&swr);
            return false;
        }

        if (_swrCtx is not null)
        {
            var oldSwr = _swrCtx;
            ffmpeg.swr_free(&oldSwr);
        }

        _swrCtx = swr;
        _swrInSampleRate = inSampleRate;
        _swrInSampleFmt = inFmt;
        _swrInChannels = configuredChannels;
        _swrInChannelOrder = configuredOrder;
        _swrInChannelMask = configuredMask;
        return true;
    }

    private void ResetResamplerForSeek()
    {
        if (_swrCtx is null || _swrInSampleRate <= 0 || _swrInSampleFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
        {
            return;
        }

        // Ri-inizializza il resampler per svuotare completamente il FIFO interno senza residui pre-seek
        AVChannelLayout layout = default;
        if (_swrInChannelOrder == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE && _swrInChannelMask != 0)
        {
            ffmpeg.av_channel_layout_from_mask(&layout, _swrInChannelMask);
        }
        else
        {
            ffmpeg.av_channel_layout_default(&layout, Math.Max(1, _swrInChannels));
        }

        InitializeOrUpdateResampler(layout, _swrInSampleFmt, _swrInSampleRate);
        ffmpeg.av_channel_layout_uninit(&layout);
    }

    private void DecodeInitialPreviewFrame()
    {
        bool gotFrame = DecodeSingleVideoFrameSyncAtInit();
        if (gotFrame && _durationSeconds > 2.0 && IsFrameMostlyBlack(_readyFrameBuffer))
        {
            if (PerformDemuxSeekInternal(0.5))
            {
                ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
                DecodeSingleVideoFrameSyncAtInit();
            }
        }

        // Riporta pulitamente all'inizio (00:00), svuotando codec, resampler e ring-buffer
        PerformDemuxSeekInternal(0.0);
        ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
        _audioFeed.Clear();
        _lastDecodedVideoPts = 0.0;

        lock (_controlLock)
        {
            _currentPositionSeconds = 0.0;
            _reachedEndOfFile = false;
        }
    }

    private bool DecodeSingleVideoFrameSyncAtInit()
    {
        int safetyPackets = 0;
        while (safetyPackets++ < 250)
        {
            int readRet = ffmpeg.av_read_frame(_formatCtx, _demuxPacket);
            if (readRet < 0)
            {
                break;
            }

            try
            {
                if (_demuxPacket->stream_index != _videoStreamIndex)
                {
                    continue;
                }

                int sendRet = ffmpeg.avcodec_send_packet(_videoCodecCtx, _demuxPacket);
                if (sendRet < 0 && sendRet != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    continue;
                }

                while (ffmpeg.avcodec_receive_frame(_videoCodecCtx, _videoFrame) == 0)
                {
                    try
                    {
                        ConvertVideoFrameToBackBuffer(_videoFrame);
                        PublishBackBufferToFront();
                        return true;
                    }
                    finally
                    {
                        ffmpeg.av_frame_unref(_videoFrame);
                    }
                }
            }
            finally
            {
                ffmpeg.av_packet_unref(_demuxPacket);
            }
        }

        return false;
    }

    // =========================================================================
    // THREAD 1: DEMUX + AUDIO DECODE (AboveNormal, MAI bloccato dal pacing video)
    // =========================================================================
    private void DemuxAudioLoop()
    {
        int consecutiveReadErrors = 0;

#if DEBUG
        long diagIntervalTicks = Stopwatch.Frequency * 2;
        long lastDiagTick = Stopwatch.GetTimestamp();
#endif

        try
        {
            while (_running)
            {
                bool shouldPlay;
                bool doSeek;
                double seekTarget;
                bool doPrebuffer;

                lock (_controlLock)
                {
                    shouldPlay = _isPlaying;
                    doSeek = _hasPendingSeek;
                    seekTarget = _pendingSeekSeconds;
                    _hasPendingSeek = false;
                    doPrebuffer = _needsPrebuffer;
                }

                if (doSeek)
                {
                    int gen = Volatile.Read(ref _seekGeneration);
                    ClearVideoPacketQueue();
                    _audioFeed.SetPrebuffering(true);
                    _audioFeed.Clear();

                    PerformDemuxSeekInternal(seekTarget);
                    consecutiveReadErrors = 0;

                    if (!shouldPlay)
                    {
                        // Da fermo: decodifica 1 frame di anteprima sul punto di seek senza avviare la riproduzione
                        FeedPausedSeekPreviewFrame(gen);
                        continue;
                    }

                    // In riproduzione: imposta pre-buffer immediato prima di sbloccare audio/video
                    lock (_controlLock)
                    {
                        _needsPrebuffer = HasAudio;
                        doPrebuffer = _needsPrebuffer;
                    }
                }

                if (!shouldPlay)
                {
                    _demuxWakeSignal.WaitOne(20);
                    continue;
                }

                if (doPrebuffer)
                {
                    int gen = Volatile.Read(ref _seekGeneration);
                    PerformInitialAudioPreFill(gen);
                    continue;
                }

#if DEBUG
                long nowDiag = Stopwatch.GetTimestamp();
                if (nowDiag - lastDiagTick >= diagIntervalTicks)
                {
                    lastDiagTick = nowDiag;
                    double clk = GetCurrentPlaybackClockSeconds();
                    Debug.WriteLine(
                        $"[KHvision.MediaSync:{SourceId}] {_audioFeed.FormatDiagnosticSummary()} | vidQ={GetVideoQueueCount()} | clk={clk:0.000}s");
                }
#endif

                // Regolazione del lead: mantiene l'audio attivo sempre a ~280–380ms di anticipo
                // e la coda video compressa pronta senza mai attendere il pacing video.
                if (ShouldThrottleDemux())
                {
                    _demuxWakeSignal.WaitOne(3);
                    continue;
                }

                int currentGen = Volatile.Read(ref _seekGeneration);
                int readRet = ffmpeg.av_read_frame(_formatCtx, _demuxPacket);

                if (readRet == ffmpeg.AVERROR_EOF)
                {
                    HandleDemuxEndOfFile(currentGen);
                    consecutiveReadErrors = 0;
                    continue;
                }

                if (readRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    Thread.Sleep(2);
                    continue;
                }

                if (readRet < 0)
                {
                    consecutiveReadErrors++;
                    if (consecutiveReadErrors >= 10)
                    {
                        ReportFatalMediaError($"Errore lettura stream video ({FormatFFmpegError(readRet)})");
                        continue;
                    }

                    Thread.Sleep(5);
                    continue;
                }

                consecutiveReadErrors = 0;

                if (_demuxPacket->stream_index == _audioStreamIndex && _audioCodecCtx is not null)
                {
                    try
                    {
                        DecodeAudioPacket();
                    }
                    finally
                    {
                        ffmpeg.av_packet_unref(_demuxPacket);
                    }
                }
                else if (_demuxPacket->stream_index == _videoStreamIndex)
                {
                    // Trasferisce il riferimento al pacchetto video compresso in O(1) senza copie
                    EnqueueVideoPacketFromDemux(currentGen);
                }
                else
                {
                    ffmpeg.av_packet_unref(_demuxPacket);
                }
            }
        }
        catch (Exception ex)
        {
            ReportFatalMediaError($"Eccezione demux/audio FFmpeg: {ex.Message}");
        }
    }

    private void FeedPausedSeekPreviewFrame(int generation)
    {
        _previewFrameReadyEvent.Reset();
        _renderOnePreviewFrame = true;
        _videoWakeSignal.Set();

        int packetsRead = 0;
        while (_running && _renderOnePreviewFrame && packetsRead++ < 250)
        {
            if (Volatile.Read(ref _seekGeneration) != generation)
            {
                _renderOnePreviewFrame = false;
                return;
            }

            lock (_controlLock)
            {
                if (_isPlaying || _hasPendingSeek)
                {
                    _renderOnePreviewFrame = false;
                    return;
                }
            }

            int readRet = ffmpeg.av_read_frame(_formatCtx, _demuxPacket);
            if (readRet < 0)
            {
                break;
            }

            if (_demuxPacket->stream_index == _videoStreamIndex)
            {
                EnqueueVideoPacketFromDemux(generation);
                if (_previewFrameReadyEvent.Wait(4))
                {
                    break;
                }
            }
            else if (_demuxPacket->stream_index == _audioStreamIndex && _audioCodecCtx is not null)
            {
                try
                {
                    DecodeAudioPacket();
                }
                finally
                {
                    ffmpeg.av_packet_unref(_demuxPacket);
                }
            }
            else
            {
                ffmpeg.av_packet_unref(_demuxPacket);
            }
        }

        if (_renderOnePreviewFrame)
        {
            _previewFrameReadyEvent.Wait(40);
            _renderOnePreviewFrame = false;
        }
    }

    /// <summary>
    /// Riempie rapidamente ~200ms di audio decodificato (e relativi pacchetti video iniziali)
    /// PRIMA di sbloccare il consumo WASAPI, eliminando qualsiasi underrun all'avvio o dopo Seek/Loop.
    /// </summary>
    private void PerformInitialAudioPreFill(int generation)
    {
        _prebufferingActive = true;
        _audioFeed.SetPrebuffering(true);

        bool reachedEofDuringPrefill = false;
        int safetyPackets = 0;

        while (_running && safetyPackets++ < 600)
        {
            if (Volatile.Read(ref _seekGeneration) != generation)
            {
                return;
            }

            lock (_controlLock)
            {
                if (!_isPlaying || _hasPendingSeek)
                {
                    return;
                }
            }

            int videoQueued = GetVideoQueueCount();
            bool audioReady = !HasAudio || _audioEofReached || _audioFeed.MaxBufferedSeconds >= PreFillAudioTargetSeconds;
            bool videoReady = videoQueued >= 2;
            if ((audioReady && videoReady) || videoQueued >= MaxVideoPacketQueueSize)
            {
                break;
            }

            int readRet = ffmpeg.av_read_frame(_formatCtx, _demuxPacket);
            if (readRet == ffmpeg.AVERROR_EOF)
            {
                DrainAudioDecoderAndResampler();
                _audioEofReached = true;
                reachedEofDuringPrefill = true;
                break;
            }

            if (readRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
            {
                Thread.Sleep(1);
                continue;
            }

            if (readRet < 0)
            {
                break;
            }

            if (_demuxPacket->stream_index == _audioStreamIndex && _audioCodecCtx is not null)
            {
                try
                {
                    DecodeAudioPacket();
                }
                finally
                {
                    ffmpeg.av_packet_unref(_demuxPacket);
                }
            }
            else if (_demuxPacket->stream_index == _videoStreamIndex)
            {
                EnqueueVideoPacketFromDemux(generation);
            }
            else
            {
                ffmpeg.av_packet_unref(_demuxPacket);
            }
        }

        // Ancora il master clock al punto iniziale reale (audio se disponibile, altrimenti posizione seek)
        double startPts;
        if (_audioPtsInitialized)
        {
            startPts = Math.Max(0.0, _audioCursorSeconds - _audioFeed.MaxBufferedSeconds);
        }
        else
        {
            lock (_controlLock)
            {
                startPts = _currentPositionSeconds;
            }
        }

        InitializeFallbackClock(startPts);

        lock (_controlLock)
        {
            _needsPrebuffer = false;
        }

        // Sblocca simultaneamente il consumo WASAPI (con ~200ms già pronti) e il pacing video
        _prebufferingActive = false;
        _audioFeed.SetPrebuffering(false);
        _videoWakeSignal.Set();

        if (reachedEofDuringPrefill)
        {
            HandleDemuxEndOfFile(generation);
        }
    }

    private bool ShouldThrottleDemux()
    {
        int videoCount = GetVideoQueueCount();

        if (HasAudio && !_audioEofReached && _audioFeed.HasAnyActiveBus)
        {
            double minActive = _audioFeed.MinActiveBufferedSeconds;
            double maxActive = _audioFeed.MaxActiveBufferedSeconds;

            // Tetto di sicurezza anti-overrun se un bus è molto più indietro dell'altro
            if (maxActive >= AudioSafetyMaxSeconds)
            {
                return true;
            }

            // Steady-state ottimale: mantieni sempre almeno ~360ms di audio e una dozzina di pacchetti video
            if (minActive >= AudioHighWatermarkSeconds && videoCount >= MinVideoPacketsForThrottle)
            {
                return true;
            }

            // Limite duro sulla coda video compressa per file mal-interleaved
            if (videoCount >= MaxVideoPacketQueueSize && minActive >= 0.120)
            {
                return true;
            }

            return false;
        }

        // Nessuna traccia audio, oppure sorgente in riproduzione fuori-onda (né su PVW né su PGM):
        // regola il demux sulla coda video compressa (drenata a 1x dal VideoThread).
        return videoCount >= TargetVideoPacketsNoAudio;
    }

    private void DecodeAudioPacket()
    {
        int sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, _demuxPacket);
        if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            ReceiveAvailableAudioFrames();
            sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, _demuxPacket);
        }

        if (sendRet < 0 && sendRet != ffmpeg.AVERROR_EOF)
        {
            Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] avcodec_send_packet(audio) = {FormatFFmpegError(sendRet)}");
            return;
        }

        ReceiveAvailableAudioFrames();
    }

    private void ReceiveAvailableAudioFrames()
    {
        while (_running)
        {
            int recvRet = ffmpeg.avcodec_receive_frame(_audioCodecCtx, _audioFrame);
            if (recvRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvRet == ffmpeg.AVERROR_EOF)
            {
                break;
            }

            if (recvRet < 0)
            {
                Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] avcodec_receive_frame(audio) = {FormatFFmpegError(recvRet)}");
                break;
            }

            try
            {
                if (_audioFrame->nb_samples <= 0)
                {
                    continue;
                }

                // Verifica dinamica del formato reale del frame decodificato (fondamentale per HE-AAC/SBR, mono/5.1, 44.1kHz)
                int frameRate = _audioFrame->sample_rate > 0 ? _audioFrame->sample_rate : _audioCodecCtx->sample_rate;
                var frameFmt = (AVSampleFormat)_audioFrame->format;
                AVChannelLayout frameLayout = _audioFrame->ch_layout.nb_channels > 0
                    ? _audioFrame->ch_layout
                    : _audioCodecCtx->ch_layout;

                int frameChannels = frameLayout.nb_channels;
                AVChannelOrder frameOrder = frameLayout.order;
                ulong frameMask = frameOrder == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? frameLayout.u.mask : 0UL;

                bool formatChanged =
                    _swrCtx is null ||
                    frameRate != _swrInSampleRate ||
                    frameFmt != _swrInSampleFmt ||
                    frameChannels != _swrInChannels ||
                    (frameOrder == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE && frameMask != _swrInChannelMask);

                if (formatChanged)
                {
                    if (!InitializeOrUpdateResampler(frameLayout, frameFmt, frameRate))
                    {
                        continue;
                    }
                }

                // Calcolo PTS continuo per il cursore audio
                double framePts = ExtractNormalizedAudioPtsSeconds(_audioFrame);
                if (!_audioPtsInitialized)
                {
                    _audioCursorSeconds = framePts;
                    _audioPtsInitialized = true;
                }
                else if (Math.Abs(framePts - _audioCursorSeconds) > 0.080)
                {
                    // Ri-ancora solo in caso di vera discontinuità (> 80ms), evitando jitter di arrotondamento del container
                    _audioCursorSeconds = framePts;
                }

                // Calcolo conservativo dei campioni PER CANALE in uscita da libswresample
                int swrEstSamples = ffmpeg.swr_get_out_samples(_swrCtx, _audioFrame->nb_samples);
                long delaySamples = ffmpeg.swr_get_delay(_swrCtx, _swrInSampleRate);
                int rescaledSamples = (int)ffmpeg.av_rescale_rnd(
                    delaySamples + _audioFrame->nb_samples,
                    AudioTargetSampleRate,
                    _swrInSampleRate,
                    AVRounding.AV_ROUND_UP);

                int maxOutSamplesPerChannel = Math.Max(swrEstSamples, rescaledSamples) + 64;
                if (maxOutSamplesPerChannel <= 0)
                {
                    continue;
                }

                // Stereo interleaved AV_SAMPLE_FMT_FLT => 2 float per campione per canale
                int neededFloats = maxOutSamplesPerChannel * AudioTargetChannels;
                if (_audioResampleScratch.Length < neededFloats)
                {
                    _audioResampleScratch = new float[Math.Max(neededFloats, _audioResampleScratch.Length * 2)];
                }

                fixed (float* outPtr = _audioResampleScratch)
                {
                    byte* outBytePtr = (byte*)outPtr;
                    byte** outArray = &outBytePtr;

                    int convertedSamplesPerChannel = ffmpeg.swr_convert(
                        _swrCtx,
                        outArray,
                        maxOutSamplesPerChannel,
                        _audioFrame->extended_data,
                        _audioFrame->nb_samples);

                    if (convertedSamplesPerChannel > 0)
                    {
                        _audioCursorSeconds += convertedSamplesPerChannel / (double)AudioTargetSampleRate;
                        int totalFloats = convertedSamplesPerChannel * AudioTargetChannels;
                        _audioFeed.WriteSamples(_audioResampleScratch.AsSpan(0, totalFloats), _audioCursorSeconds);
                    }
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_audioFrame);
            }
        }
    }

    private void DrainAudioDecoderAndResampler()
    {
        if (_audioCodecCtx is null)
        {
            return;
        }

        int sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, null);
        if (sendRet >= 0 || sendRet == ffmpeg.AVERROR_EOF)
        {
            ReceiveAvailableAudioFrames();
        }

        if (_swrCtx is null)
        {
            return;
        }

        // Svuota gli ultimi campioni residui nel filtro di ricampionamento libswresample
        while (_running)
        {
            int maxOutSamplesPerChannel = Math.Max(256, ffmpeg.swr_get_out_samples(_swrCtx, 0) + 64);
            int neededFloats = maxOutSamplesPerChannel * AudioTargetChannels;
            if (_audioResampleScratch.Length < neededFloats)
            {
                _audioResampleScratch = new float[Math.Max(neededFloats, _audioResampleScratch.Length * 2)];
            }

            int convertedSamplesPerChannel;
            fixed (float* outPtr = _audioResampleScratch)
            {
                byte* outBytePtr = (byte*)outPtr;
                byte** outArray = &outBytePtr;

                convertedSamplesPerChannel = ffmpeg.swr_convert(
                    _swrCtx,
                    outArray,
                    maxOutSamplesPerChannel,
                    null,
                    0);
            }

            if (convertedSamplesPerChannel <= 0)
            {
                break;
            }

            _audioCursorSeconds += convertedSamplesPerChannel / (double)AudioTargetSampleRate;
            int totalFloats = convertedSamplesPerChannel * AudioTargetChannels;
            _audioFeed.WriteSamples(_audioResampleScratch.AsSpan(0, totalFloats), _audioCursorSeconds);
        }
    }

    private void HandleDemuxEndOfFile(int generation)
    {
        DrainAudioDecoderAndResampler();
        _audioEofReached = true;

        // Invia sentinella EOF al thread video e attende che tutti i frame in coda siano stati presentati
        _videoEofConsumedEvent.Reset();
        EnqueueVideoEofSentinel(generation);

        while (_running && !_videoEofConsumedEvent.IsSet)
        {
            if (Volatile.Read(ref _seekGeneration) != generation)
            {
                return;
            }

            lock (_controlLock)
            {
                if (!_isPlaying || _hasPendingSeek)
                {
                    return;
                }
            }

            _videoEofConsumedEvent.Wait(10);
        }

        // Attende il drenaggio pulito della coda audio attiva (max 650ms) per non tagliare la coda del brano
        if (HasAudio && _audioFeed.HasAnyActiveBus)
        {
            long drainStart = Stopwatch.GetTimestamp();
            long maxWaitTicks = (long)(Stopwatch.Frequency * 0.650);

            while (_running && _audioFeed.MinActiveBufferedSeconds > 0.025)
            {
                if (Volatile.Read(ref _seekGeneration) != generation)
                {
                    return;
                }

                lock (_controlLock)
                {
                    if (!_isPlaying || _hasPendingSeek)
                    {
                        return;
                    }
                }

                if (Stopwatch.GetTimestamp() - drainStart >= maxWaitTicks)
                {
                    break;
                }

                Thread.Sleep(10);
            }
        }

        if (Volatile.Read(ref _seekGeneration) != generation)
        {
            return;
        }

        MediaEndAction action;
        lock (_controlLock)
        {
            if (!_isPlaying || _hasPendingSeek)
            {
                return;
            }

            action = _endAction;
        }

        switch (action)
        {
            case MediaEndAction.Loop:
                Interlocked.Increment(ref _seekGeneration);
                ClearVideoPacketQueue();
                _prebufferingActive = HasAudio;
                _audioFeed.SetPrebuffering(HasAudio);
                _audioFeed.Clear();
                PerformDemuxSeekInternal(0.0);
                ResetPlaybackClock(0.0);

                lock (_controlLock)
                {
                    _currentPositionSeconds = 0.0;
                    _reachedEndOfFile = false;
                    _isPlaying = true;
                    _needsPrebuffer = HasAudio;
                }

                _videoWakeSignal.Set();
                break;

            case MediaEndAction.FadeToSafeSlate:
                lock (_controlLock)
                {
                    _isPlaying = false;
                    _reachedEndOfFile = true;
                    _needsPrebuffer = false;
                    if (_durationSeconds > 0)
                    {
                        _currentPositionSeconds = _durationSeconds;
                    }
                }

                _prebufferingActive = false;
                _audioFeed.SetPlaying(false);
                _audioFeed.Clear();
                _onEndFadeToSafeSlate?.Invoke(SourceId);
                break;

            case MediaEndAction.HoldLastFrame:
            default:
                lock (_controlLock)
                {
                    _isPlaying = false;
                    _reachedEndOfFile = true;
                    _needsPrebuffer = false;
                    if (_durationSeconds > 0)
                    {
                        _currentPositionSeconds = _durationSeconds;
                    }
                }

                _prebufferingActive = false;
                _audioFeed.SetPlaying(false);
                _audioFeed.Clear();
                break;
        }
    }

    // =========================================================================
    // THREAD 2: VIDEO DECODE + PACING SUL MASTER CLOCK (ZERO IMPATTO SULL'AUDIO)
    // =========================================================================
    private void VideoDecodeAndPaceLoop()
    {
        try
        {
            while (_running)
            {
                bool shouldPlay;
                lock (_controlLock)
                {
                    shouldPlay = _isPlaying;
                }

                bool previewRequested = _renderOnePreviewFrame;

                if (!shouldPlay && !previewRequested)
                {
                    _videoWakeSignal.WaitOne(20);
                    continue;
                }

                // Attende il completamento del pre-fill audio iniziale prima di lanciare il pacing video
                if (shouldPlay && _prebufferingActive && !previewRequested)
                {
                    _videoWakeSignal.WaitOne(4);
                    continue;
                }

                if (!TryDequeueVideoPacket(out QueuedVideoPacket item))
                {
                    _videoWakeSignal.WaitOne(4);
                    continue;
                }

                AVPacket* pkt = (AVPacket*)item.PacketPtr;
                try
                {
                    int activeGen = Volatile.Read(ref _seekGeneration);
                    if (item.Generation != activeGen)
                    {
                        continue;
                    }

                    if (item.Generation != _videoCodecGeneration)
                    {
                        ffmpeg.avcodec_flush_buffers(_videoCodecCtx);
                        _videoCodecGeneration = item.Generation;
                    }

                    if (item.IsEof)
                    {
                        int flushRet = ffmpeg.avcodec_send_packet(_videoCodecCtx, null);
                        if (flushRet >= 0 || flushRet == ffmpeg.AVERROR_EOF)
                        {
                            ReceiveAndPresentVideoFrames(activeGen, isPreviewOnly: false);
                        }

                        _videoEofConsumedEvent.Set();
                        continue;
                    }

                    int sendRet = ffmpeg.avcodec_send_packet(_videoCodecCtx, pkt);
                    if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        ReceiveAndPresentVideoFrames(activeGen, isPreviewOnly: previewRequested && !shouldPlay);
                        sendRet = ffmpeg.avcodec_send_packet(_videoCodecCtx, pkt);
                    }

                    if (sendRet < 0 && sendRet != ffmpeg.AVERROR_EOF)
                    {
                        Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] avcodec_send_packet(video) = {FormatFFmpegError(sendRet)}");
                        continue;
                    }

                    ReceiveAndPresentVideoFrames(activeGen, isPreviewOnly: previewRequested && !shouldPlay);
                }
                finally
                {
                    if (pkt is not null)
                    {
                        ffmpeg.av_packet_free(&pkt);
                    }

                    // Sveglia subito il demuxer appena si libera spazio nella coda video
                    _demuxWakeSignal.Set();
                }
            }
        }
        catch (Exception ex)
        {
            ReportFatalMediaError($"Eccezione decoder video FFmpeg: {ex.Message}");
        }
    }

    private void ReceiveAndPresentVideoFrames(int generation, bool isPreviewOnly)
    {
        while (_running)
        {
            if (Volatile.Read(ref _seekGeneration) != generation)
            {
                break;
            }

            int recvRet = ffmpeg.avcodec_receive_frame(_videoCodecCtx, _videoFrame);
            if (recvRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvRet == ffmpeg.AVERROR_EOF)
            {
                break;
            }

            if (recvRet < 0)
            {
                Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] avcodec_receive_frame(video) = {FormatFFmpegError(recvRet)}");
                break;
            }

            try
            {
                double pts = ExtractNormalizedVideoPtsSeconds(_videoFrame);
                _lastDecodedVideoPts = pts;

                if (isPreviewOnly)
                {
                    ConvertVideoFrameToBackBuffer(_videoFrame);
                    PublishBackBufferToFront();

                    lock (_controlLock)
                    {
                        _currentPositionSeconds = pts;
                    }

                    ResetPlaybackClock(pts);
                    _renderOnePreviewFrame = false;
                    _previewFrameReadyEvent.Set();
                    return;
                }

                double mediaClock = GetCurrentPlaybackClockSeconds();
                double delta = pts - mediaClock;

                // Se non siamo agganciati al clock audio attivo e c'è una discontinuità anomala, ri-ancora il fallback clock
                if (Math.Abs(delta) > 0.75 && !_audioFeed.TryGetActivePlayheadSeconds(out _))
                {
                    InitializeFallbackClock(pts);
                    delta = 0.0;
                }

                // Frame in ritardo > 75ms: salta sws_scale per recuperare subito il lip-sync senza gravare su CPU/GPU
                if (delta < -0.075)
                {
                    lock (_controlLock)
                    {
                        _currentPositionSeconds = pts;
                    }

                    continue;
                }

                ConvertVideoFrameToBackBuffer(_videoFrame);

                // Pacing del frame video sul Master Clock (questo sleep è sul SOLO VideoThread: audio 100% indipendente)
                while (_running)
                {
                    if (Volatile.Read(ref _seekGeneration) != generation)
                    {
                        return;
                    }

                    lock (_controlLock)
                    {
                        if (!_isPlaying || _hasPendingSeek)
                        {
                            return;
                        }
                    }

                    double nowClock = GetCurrentPlaybackClockSeconds();
                    double waitMs = (pts - nowClock) * 1000.0;

                    // Limite di sicurezza contro file con salto PTS anomalo rispetto all'audio
                    if (waitMs <= 1.0 || waitMs > 2000.0)
                    {
                        break;
                    }

                    Thread.Sleep(waitMs > 4.0 ? 2 : 1);
                }

                PublishBackBufferToFront();

                lock (_controlLock)
                {
                    _currentPositionSeconds = pts;
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_videoFrame);
            }
        }
    }

    // =========================================================================
    // MASTER CLOCK A/V (Audio-Anchored con fallback Stopwatch monotono)
    // =========================================================================
    private double GetCurrentPlaybackClockSeconds()
    {
        // Se la traccia audio è attiva su PGM o PVW e non ha ancora raggiunto l'EOF,
        // usa la posizione reale del campione in uscita su WASAPI (zero drift, zero micro-resync sull'audio).
        if (HasAudio && !_audioEofReached && _audioFeed.TryGetActivePlayheadSeconds(out double audioPlayhead))
        {
            lock (_clockLock)
            {
                _lastObservedClockSeconds = audioPlayhead;
                _fallbackClockBasePts = audioPlayhead;
                _fallbackClockStartTick = Stopwatch.GetTimestamp();
                _fallbackClockInitialized = true;
            }

            return audioPlayhead;
        }

        // Fallback continuo su Stopwatch (file senza audio, riproduzione fuori-onda o coda post-EOF audio)
        lock (_clockLock)
        {
            long now = Stopwatch.GetTimestamp();
            if (!_fallbackClockInitialized)
            {
                _fallbackClockBasePts = _lastObservedClockSeconds;
                _fallbackClockStartTick = now;
                _fallbackClockInitialized = true;
                return _fallbackClockBasePts;
            }

            double clk = _fallbackClockBasePts + (now - _fallbackClockStartTick) / (double)Stopwatch.Frequency;
            _lastObservedClockSeconds = clk;
            return clk;
        }
    }

    private void InitializeFallbackClock(double basePtsSeconds)
    {
        lock (_clockLock)
        {
            _fallbackClockBasePts = Math.Max(0.0, basePtsSeconds);
            _fallbackClockStartTick = Stopwatch.GetTimestamp();
            _fallbackClockInitialized = true;
            _lastObservedClockSeconds = _fallbackClockBasePts;
        }
    }

    private void ResetPlaybackClock(double positionSeconds)
    {
        lock (_clockLock)
        {
            _fallbackClockInitialized = false;
            _fallbackClockBasePts = Math.Max(0.0, positionSeconds);
            _lastObservedClockSeconds = _fallbackClockBasePts;
        }
    }

    private void AnchorFallbackClockFromCurrentPosition()
    {
        double pos;
        lock (_controlLock)
        {
            pos = _currentPositionSeconds;
        }

        InitializeFallbackClock(pos);
    }

    // =========================================================================
    // CODA PACCHETTI VIDEO THREAD-SAFE
    // =========================================================================
    private void EnqueueVideoPacketFromDemux(int generation)
    {
        AVPacket* pkt = ffmpeg.av_packet_alloc();
        ffmpeg.av_packet_move_ref(pkt, _demuxPacket);

        lock (_videoQueueLock)
        {
            _videoPacketQueue.Enqueue(new QueuedVideoPacket((nint)pkt, generation, IsEof: false));
        }

        _videoWakeSignal.Set();
    }

    private void EnqueueVideoEofSentinel(int generation)
    {
        lock (_videoQueueLock)
        {
            _videoPacketQueue.Enqueue(new QueuedVideoPacket(nint.Zero, generation, IsEof: true));
        }

        _videoWakeSignal.Set();
    }

    private bool TryDequeueVideoPacket(out QueuedVideoPacket item)
    {
        lock (_videoQueueLock)
        {
            if (_videoPacketQueue.Count > 0)
            {
                item = _videoPacketQueue.Dequeue();
                return true;
            }
        }

        item = default;
        return false;
    }

    private int GetVideoQueueCount()
    {
        lock (_videoQueueLock)
        {
            return _videoPacketQueue.Count;
        }
    }

    private void ClearVideoPacketQueue()
    {
        lock (_videoQueueLock)
        {
            while (_videoPacketQueue.Count > 0)
            {
                QueuedVideoPacket item = _videoPacketQueue.Dequeue();
                if (item.PacketPtr != nint.Zero)
                {
                    AVPacket* pkt = (AVPacket*)item.PacketPtr;
                    ffmpeg.av_packet_free(&pkt);
                }
            }
        }
    }

    // =========================================================================
    // SEEK, CONVERSIONE VIDEO, PTS & UTILITY
    // =========================================================================
    private bool PerformDemuxSeekInternal(double normalizedTargetSeconds)
    {
        double absoluteTarget = Math.Max(0.0, normalizedTargetSeconds) + _streamStartTimeSeconds;
        long seekTimestamp = (long)(absoluteTarget * ffmpeg.AV_TIME_BASE);
        int ret = ffmpeg.av_seek_frame(_formatCtx, -1, seekTimestamp, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (ret < 0)
        {
            Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] av_seek_frame({normalizedTargetSeconds:0.00}s) = {FormatFFmpegError(ret)}");
            return false;
        }

        if (_audioCodecCtx is not null)
        {
            ffmpeg.avcodec_flush_buffers(_audioCodecCtx);
        }

        ResetResamplerForSeek();
        _audioPtsInitialized = false;
        _audioCursorSeconds = Math.Max(0.0, normalizedTargetSeconds);
        _audioEofReached = false;
        return true;
    }

    private void ConvertVideoFrameToBackBuffer(AVFrame* frame)
    {
        fixed (byte* dstPtr = _decodeFrameBuffer)
        {
            byte_ptrArray4 dstData = default;
            int_array4 dstLinesize = default;
            dstData[0] = dstPtr;
            dstLinesize[0] = TextureWidth * 4;

            ffmpeg.sws_scale(
                _swsCtx,
                frame->data,
                frame->linesize,
                0,
                frame->height,
                dstData,
                dstLinesize);
        }
    }

    private void PublishBackBufferToFront()
    {
        lock (_frameSwapLock)
        {
            (_readyFrameBuffer, _decodeFrameBuffer) = (_decodeFrameBuffer, _readyFrameBuffer);
            Volatile.Write(ref _frameVersion, _frameVersion + 1);
        }
    }

    private double ExtractNormalizedVideoPtsSeconds(AVFrame* frame)
    {
        long ts = frame->best_effort_timestamp;
        if (ts == ffmpeg.AV_NOPTS_VALUE)
        {
            ts = frame->pts;
        }

        if (ts == ffmpeg.AV_NOPTS_VALUE)
        {
            return _lastDecodedVideoPts + _fallbackFrameDurationSeconds;
        }

        double rawSeconds = ts * _videoTimeBase;
        return Math.Max(0.0, rawSeconds - _streamStartTimeSeconds);
    }

    private double ExtractNormalizedAudioPtsSeconds(AVFrame* frame)
    {
        long ts = frame->best_effort_timestamp;
        if (ts == ffmpeg.AV_NOPTS_VALUE)
        {
            ts = frame->pts;
        }

        if (ts == ffmpeg.AV_NOPTS_VALUE)
        {
            return _audioCursorSeconds;
        }

        double rawSeconds = ts * _audioTimeBase;
        return Math.Max(0.0, rawSeconds - _streamStartTimeSeconds);
    }

    private void ReportFatalMediaError(string message)
    {
        Debug.WriteLine($"[KHvision.FFmpeg:{SourceId}] ERROR: {message}");

        lock (_controlLock)
        {
            _errorMessage = message;
            _isPlaying = false;
            _needsPrebuffer = false;
        }

        _prebufferingActive = false;
        _audioFeed.SetPlaying(false);
        _audioFeed.Clear();
        _onMediaError?.Invoke(SourceId, message);
    }

    private static string FormatFFmpegError(int errorCode)
    {
        byte* buf = stackalloc byte[256];
        int res = ffmpeg.av_strerror(errorCode, buf, 256);
        if (res == 0)
        {
            string? msg = Marshal.PtrToStringUTF8((nint)buf);
            if (!string.IsNullOrWhiteSpace(msg))
            {
                return $"{msg} ({errorCode})";
            }
        }

        return $"FFmpeg code {errorCode}";
    }

    private static bool IsFrameMostlyBlack(byte[] bgra)
    {
        if (bgra.Length < 400)
        {
            return false;
        }

        long sum = 0;
        int samples = 0;
        int step = Math.Max(4, (bgra.Length / 4096) & ~3);
        for (int i = 0; i + 2 < bgra.Length; i += step)
        {
            sum += (bgra[i] + bgra[i + 1] + bgra[i + 2]) / 3;
            samples++;
        }

        return samples > 0 && (sum / (double)samples) < 8.0;
    }

    private static void ComputeTargetDimensions(int srcW, int srcH, out int dstW, out int dstH)
    {
        if (srcW <= MaxVideoWidth && srcH <= MaxVideoHeight)
        {
            dstW = srcW;
            dstH = srcH;
            return;
        }

        double scale = Math.Min(MaxVideoWidth / (double)srcW, MaxVideoHeight / (double)srcH);
        dstW = Math.Max(2, ((int)Math.Round(srcW * scale)) & ~1);
        dstH = Math.Max(2, ((int)Math.Round(srcH * scale)) & ~1);
    }

    private void DisposeNativeResources()
    {
        if (_swrCtx is not null)
        {
            var swr = _swrCtx;
            ffmpeg.swr_free(&swr);
            _swrCtx = null;
        }

        if (_swsCtx is not null)
        {
            ffmpeg.sws_freeContext(_swsCtx);
            _swsCtx = null;
        }

        if (_demuxPacket is not null)
        {
            var pkt = _demuxPacket;
            ffmpeg.av_packet_free(&pkt);
            _demuxPacket = null;
        }

        if (_videoFrame is not null)
        {
            var vf = _videoFrame;
            ffmpeg.av_frame_free(&vf);
            _videoFrame = null;
        }

        if (_audioFrame is not null)
        {
            var af = _audioFrame;
            ffmpeg.av_frame_free(&af);
            _audioFrame = null;
        }

        if (_videoCodecCtx is not null)
        {
            var vc = _videoCodecCtx;
            ffmpeg.avcodec_free_context(&vc);
            _videoCodecCtx = null;
        }

        if (_audioCodecCtx is not null)
        {
            var ac = _audioCodecCtx;
            ffmpeg.avcodec_free_context(&ac);
            _audioCodecCtx = null;
        }

        if (_formatCtx is not null)
        {
            var fmt = _formatCtx;
            ffmpeg.avformat_close_input(&fmt);
            _formatCtx = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _running = false;
        _prebufferingActive = false;
        _renderOnePreviewFrame = false;

        _audioFeed.SetPlaying(false);
        _audioFeed.Clear();

        _demuxWakeSignal.Set();
        _videoWakeSignal.Set();
        _previewFrameReadyEvent.Set();
        _videoEofConsumedEvent.Set();

        if (_demuxThread.IsAlive)
        {
            _demuxThread.Join(1500);
        }

        if (_videoThread.IsAlive)
        {
            _videoThread.Join(1500);
        }

        ClearVideoPacketQueue();
        DisposeNativeResources();
        _gpuSrv.Dispose();
        _gpuTexture.Dispose();
        _demuxWakeSignal.Dispose();
        _videoWakeSignal.Dispose();
        _previewFrameReadyEvent.Dispose();
        _videoEofConsumedEvent.Dispose();
    }

    private readonly record struct QueuedVideoPacket(nint PacketPtr, int Generation, bool IsEof);
}
