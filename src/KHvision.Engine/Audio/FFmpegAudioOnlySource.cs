using System.Diagnostics;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using KHvision.Engine.Video;

namespace KHvision.Engine.Audio;

/// <summary>
/// Sorgente Solo-Audio (MP3 / WAV / AAC / FLAC / OGG / M4A) basata su FFmpeg.AutoGen 8.1.0 + libswresample:
/// - Decodifica asincrona su thread dedicato -> 48.000 Hz, 32-bit IEEE Float, Stereo (zero dipendenze extra)
/// - Doppio ring-buffer WASAPI (PGM Master + PVW Cue) per preascolto PFL/CUE click-free
/// - Controlli Play, Pause, Stop, Seek, Loop, VolumeDb, FadeIn(ms) / FadeOut(ms) e IDisposable rigoroso
/// </summary>
internal sealed unsafe class FFmpegAudioOnlySource : IDisposable
{
    private const int TargetSampleRate = AudioRingBufferFeed.TargetSampleRate; // 48000
    private const int TargetChannels = AudioRingBufferFeed.TargetChannels;     // 2
    private const double PreFillTargetSeconds = 0.180;
    private const double HighWatermarkSeconds = 0.360;
    private const double SafetyMaxSeconds = 0.900;
    private const float RampDurationSeconds = 0.010f; // 10ms click-free volume/routing ramp

    private readonly object _controlLock = new();
    private readonly object _fadeLock = new();
    private readonly AutoResetEvent _wakeSignal = new(false);
    private readonly DualBusAudioRingFeed _audioFeed;
    private readonly Action<string, string>? _onError;

    // Risorse native FFmpeg (possedute dal decode thread dopo il costruttore)
    private AVFormatContext* _formatCtx;
    private AVCodecContext* _audioCodecCtx;
    private SwrContext* _swrCtx;
    private AVFrame* _audioFrame;
    private AVPacket* _packet;

    // Stato resampler per riconfigurazione dinamica
    private int _swrInSampleRate;
    private AVSampleFormat _swrInSampleFmt = AVSampleFormat.AV_SAMPLE_FMT_NONE;
    private int _swrInChannels;
    private AVChannelOrder _swrInChannelOrder = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC;
    private ulong _swrInChannelMask;

    private int _audioStreamIndex = -1;
    private double _audioTimeBase;
    private double _streamStartTimeSeconds;
    private double _durationSeconds;
    private double _audioCursorSeconds;
    private bool _audioPtsInitialized;
    private bool _audioEofReached;

    // Scratch buffer riusabile sul decode thread
    private float[] _resampleScratch = new float[32768];

    // Stato trasporto protetto da _controlLock
    private bool _isPlaying;
    private bool _loop;
    private bool _isCueEnabled;
    private double _volumeDb;
    private float _targetVolumeLinear = 1.0f;
    private double _currentPositionSeconds;
    private bool _hasPendingSeek;
    private double _pendingSeekSeconds;
    private bool _needsPrebuffer;
    private bool _reachedEndOfFile;
    private string? _errorMessage;

    // Stato FadeIn / FadeOut click-free protetto da _fadeLock
    private bool _fadeActive;
    private bool _fadeIsOut;
    private long _fadeStartTicks;
    private long _fadeDurationTicks;
    private float _fadeStartGain = 1.0f;
    private float _fadeTargetGain = 1.0f;
    private float _fadeStaticGain = 1.0f;

    // Smoother indipendenti per bus PGM e bus CUE (usati solo dal rispettivo thread audio)
    private float _pgmVolSmooth = 1.0f;
    private float _pgmRouteSmooth = 1.0f;
    private float _cueVolSmooth = 1.0f;
    private float _cueRouteSmooth;

    private readonly Thread _decodeThread;
    private volatile bool _running = true;
    private bool _disposed;

    public FFmpegAudioOnlySource(
        string trackId,
        string name,
        string filePath,
        double initialVolumeDb = 0.0,
        bool initialLoop = false,
        Action<string, string>? onError = null)
    {
        TrackId = trackId;
        Name = name;
        FilePath = filePath;
        _onError = onError;
        _audioFeed = new DualBusAudioRingFeed(trackId);

        _loop = initialLoop;
        SetVolumeDbInternal(initialVolumeDb);
        _pgmVolSmooth = _targetVolumeLinear;
        _cueVolSmooth = _targetVolumeLinear;
        _pgmRouteSmooth = 1.0f;
        _cueRouteSmooth = 0.0f;

        try
        {
            if (!FFmpegBootstrap.EnsureInitialized(out string? initError))
            {
                throw new InvalidOperationException(initError ?? FFmpegBootstrap.MissingDllMessage);
            }

            OpenFFmpegAudioContext(filePath);

            _decodeThread = new Thread(DecodeLoop)
            {
                Name = $"KHvision.FFmpeg.AudioOnly.{trackId}",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _decodeThread.Start();
        }
        catch
        {
            DisposeNativeResources();
            _wakeSignal.Dispose();
            throw;
        }
    }

    public string TrackId { get; }
    public string Name { get; }
    public string FilePath { get; }
    public TimeSpan Duration => TimeSpan.FromSeconds(Math.Max(0.0, _durationSeconds));

    public bool Loop
    {
        get { lock (_controlLock) return _loop; }
        set { lock (_controlLock) _loop = value; }
    }

    public bool IsCueEnabled
    {
        get { lock (_controlLock) return _isCueEnabled; }
        set { lock (_controlLock) _isCueEnabled = value; }
    }

    public double VolumeDb
    {
        get { lock (_controlLock) return _volumeDb; }
        set
        {
            lock (_controlLock)
            {
                SetVolumeDbInternal(value);
            }
        }
    }

    public BgmTrackInfo ToTrackInfo()
    {
        lock (_controlLock)
        {
            return new BgmTrackInfo(
                Id: TrackId,
                Name: Name,
                FilePath: FilePath,
                Duration: Duration,
                VolumeDb: _volumeDb,
                Loop: _loop,
                IsCueEnabled: _isCueEnabled);
        }
    }

    public void Play()
    {
        if (_disposed)
        {
            return;
        }

        lock (_fadeLock)
        {
            _fadeActive = false;
            _fadeIsOut = false;
            _fadeStaticGain = 1.0f;
            _fadeStartGain = 1.0f;
            _fadeTargetGain = 1.0f;
        }

        StartPlaybackInternal();
    }

    public void Pause()
    {
        if (_disposed)
        {
            return;
        }

        double currentPos = GetCurrentPositionSeconds();
        lock (_controlLock)
        {
            _isPlaying = false;
            _needsPrebuffer = false;
            _currentPositionSeconds = currentPos;
        }

        lock (_fadeLock)
        {
            _fadeActive = false;
            _fadeIsOut = false;
            _fadeStaticGain = 1.0f;
        }

        _audioFeed.SetPlaying(false);
        _audioFeed.SetPrebuffering(false);
        _wakeSignal.Set();
    }

    public void Stop()
    {
        if (_disposed)
        {
            return;
        }

        lock (_controlLock)
        {
            _isPlaying = false;
            _needsPrebuffer = false;
            _reachedEndOfFile = false;
            _currentPositionSeconds = 0.0;
            _pendingSeekSeconds = 0.0;
            _hasPendingSeek = true;
            _errorMessage = null;
        }

        lock (_fadeLock)
        {
            _fadeActive = false;
            _fadeIsOut = false;
            _fadeStaticGain = 1.0f;
        }

        _audioFeed.SetPlaying(false);
        _audioFeed.SetPrebuffering(false);
        _audioFeed.Clear();
        _wakeSignal.Set();
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed)
        {
            return;
        }

        double targetSec = Math.Max(0.0, position.TotalSeconds);
        if (_durationSeconds > 0.0)
        {
            targetSec = Math.Min(targetSec, Math.Max(0.0, _durationSeconds - 0.05));
        }

        bool wasPlaying;
        lock (_controlLock)
        {
            wasPlaying = _isPlaying;
            _pendingSeekSeconds = targetSec;
            _hasPendingSeek = true;
            _currentPositionSeconds = targetSec;
            _reachedEndOfFile = false;
            _needsPrebuffer = wasPlaying;
        }

        if (wasPlaying)
        {
            _audioFeed.SetPrebuffering(true);
        }

        _audioFeed.Clear();
        _wakeSignal.Set();
    }

    public void FadeIn(int durationMs = 1500)
    {
        if (_disposed)
        {
            return;
        }

        int clampedMs = Math.Clamp(durationMs, 50, 15000);
        long now = Stopwatch.GetTimestamp();

        bool alreadyPlaying;
        lock (_controlLock)
        {
            alreadyPlaying = _isPlaying && !_reachedEndOfFile;
        }

        lock (_fadeLock)
        {
            float currentGain = alreadyPlaying ? EvaluateFadeGainLocked(now, out _) : 0.0f;
            _fadeStartGain = currentGain;
            _fadeTargetGain = 1.0f;
            _fadeStaticGain = currentGain;
            _fadeStartTicks = now;
            _fadeDurationTicks = Math.Max(1L, (long)(Stopwatch.Frequency * (clampedMs / 1000.0)));
            _fadeIsOut = false;
            _fadeActive = true;
        }

        if (!alreadyPlaying)
        {
            StartPlaybackInternal();
        }
    }

    public void FadeOut(int durationMs = 1500)
    {
        if (_disposed)
        {
            return;
        }

        bool currentlyPlaying;
        lock (_controlLock)
        {
            currentlyPlaying = _isPlaying;
        }

        if (!currentlyPlaying)
        {
            return;
        }

        int clampedMs = Math.Clamp(durationMs, 50, 15000);
        long now = Stopwatch.GetTimestamp();

        lock (_fadeLock)
        {
            float currentGain = EvaluateFadeGainLocked(now, out _);
            _fadeStartGain = currentGain;
            _fadeTargetGain = 0.0f;
            _fadeStaticGain = currentGain;
            _fadeStartTicks = now;
            _fadeDurationTicks = Math.Max(1L, (long)(Stopwatch.Frequency * (clampedMs / 1000.0)));
            _fadeIsOut = true;
            _fadeActive = true;
        }
    }

    public BgmTrackTransportState GetTransportState()
    {
        double pos = GetCurrentPositionSeconds();
        bool isPlaying;
        bool loop;
        bool cue;
        double volDb;
        string? err;

        lock (_controlLock)
        {
            isPlaying = _isPlaying;
            loop = _loop;
            cue = _isCueEnabled;
            volDb = _volumeDb;
            err = _errorMessage;
        }

        bool fadingIn;
        bool fadingOut;
        lock (_fadeLock)
        {
            fadingIn = isPlaying && _fadeActive && !_fadeIsOut;
            fadingOut = isPlaying && _fadeActive && _fadeIsOut;
        }

        double dur = Math.Max(0.0, _durationSeconds);
        double clampedPos = dur > 0.0 ? Math.Clamp(pos, 0.0, dur) : Math.Max(0.0, pos);

        return new BgmTrackTransportState(
            TrackId: TrackId,
            IsPlaying: isPlaying,
            IsFadingIn: fadingIn,
            IsFadingOut: fadingOut,
            Position: TimeSpan.FromSeconds(clampedPos),
            Duration: TimeSpan.FromSeconds(dur),
            VolumeDb: volDb,
            Loop: loop,
            IsCueEnabled: cue,
            ErrorMessage: err);
    }

    /// <summary>
    /// Legge e processa (volume + fade + routing PGM/CUE click-free) un blocco stereo per il bus indicato.
    /// Chiamato dal thread audio WASAPI (o meter pump) a zero allocazioni.
    /// Restituisce true se il blocco contiene audio non nullo da sommare.
    /// </summary>
    public bool ReadProcessedSamples(bool isProgramBus, float[] buffer, int offset, int sampleCount, int sampleRate)
    {
        if (_disposed || sampleCount <= 0)
        {
            return false;
        }

        IAudioSourceFeed feed = isProgramBus ? _audioFeed.ProgramFeed : _audioFeed.PreviewFeed;
        feed.ReadSamples(buffer, offset, sampleCount, sampleRate, isTestToneEnabled: false);

        bool isPlaying;
        bool isCue;
        float targetVol;
        lock (_controlLock)
        {
            isPlaying = _isPlaying;
            isCue = _isCueEnabled;
            targetVol = _targetVolumeLinear;
        }

        float targetRoute = isProgramBus
            ? (isCue ? 0.0f : 1.0f)
            : (isCue ? 1.0f : 0.0f);

        ref float volSmooth = ref (isProgramBus ? ref _pgmVolSmooth : ref _cueVolSmooth);
        ref float routeSmooth = ref (isProgramBus ? ref _pgmRouteSmooth : ref _cueRouteSmooth);

        if (!isPlaying)
        {
            volSmooth = targetVol;
            routeSmooth = targetRoute;
            return false;
        }

        int frames = sampleCount / 2;
        long nowTicks = Stopwatch.GetTimestamp();
        long blockTicks = (long)(Stopwatch.Frequency * (frames / (double)Math.Max(1, sampleRate)));

        float fadeStart;
        float fadeEnd;
        bool completedFadeOut = false;
        bool isRoutedBus = targetRoute > 0.5f;

        lock (_fadeLock)
        {
            fadeStart = EvaluateFadeGainLocked(nowTicks, out bool doneStart);
            fadeEnd = EvaluateFadeGainLocked(nowTicks + blockTicks, out bool doneEnd);
            if (isRoutedBus && (doneStart || doneEnd))
            {
                if (_fadeIsOut)
                {
                    completedFadeOut = true;
                }

                _fadeActive = false;
                _fadeIsOut = false;
                _fadeStaticGain = _fadeTargetGain;
            }
        }

        if (!isPlaying && fadeStart <= 0.0001f && fadeEnd <= 0.0001f)
        {
            return false;
        }

        float rampStep = 1.0f / Math.Max(1.0f, sampleRate * RampDurationSeconds);
        float invFrames = frames > 1 ? 1.0f / (frames - 1) : 1.0f;
        bool hasSignal = false;

        for (int i = 0; i < frames; i++)
        {
            volSmooth = StepToward(volSmooth, targetVol, rampStep * MathF.Max(1.0f, targetVol));
            routeSmooth = StepToward(routeSmooth, targetRoute, rampStep);

            float t = i * invFrames;
            float fadeGain = fadeStart + (fadeEnd - fadeStart) * t;
            float gain = volSmooth * routeSmooth * fadeGain;

            int idx = offset + i * 2;
            float l = buffer[idx] * gain;
            float r = buffer[idx + 1] * gain;
            buffer[idx] = l;
            buffer[idx + 1] = r;

            if (MathF.Abs(l) > 1e-7f || MathF.Abs(r) > 1e-7f)
            {
                hasSignal = true;
            }
        }

        if (completedFadeOut)
        {
            CompleteFadeOutToPause();
        }

        return hasSignal;
    }

    private void CompleteFadeOutToPause()
    {
        double currentPos = GetCurrentPositionSeconds();
        lock (_controlLock)
        {
            _isPlaying = false;
            _needsPrebuffer = false;
            _currentPositionSeconds = currentPos;
        }

        lock (_fadeLock)
        {
            _fadeActive = false;
            _fadeIsOut = false;
            _fadeStaticGain = 1.0f;
            _fadeStartGain = 1.0f;
            _fadeTargetGain = 1.0f;
        }

        _audioFeed.SetPlaying(false);
        _audioFeed.SetPrebuffering(false);
        _wakeSignal.Set();
    }

    private float EvaluateFadeGainLocked(long timestampTicks, out bool finished)
    {
        if (!_fadeActive)
        {
            finished = false;
            return _fadeStaticGain;
        }

        long elapsed = timestampTicks - _fadeStartTicks;
        if (elapsed <= 0)
        {
            finished = false;
            return _fadeStartGain;
        }

        if (elapsed >= _fadeDurationTicks)
        {
            finished = true;
            return _fadeTargetGain;
        }

        double progress = elapsed / (double)_fadeDurationTicks;
        // Curva S-curve dolce (smoothstep) per dissolvenze musicali naturali senza salti
        double smooth = progress * progress * (3.0 - 2.0 * progress);
        finished = false;
        return (float)(_fadeStartGain + (_fadeTargetGain - _fadeStartGain) * smooth);
    }

    private void StartPlaybackInternal()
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
                _currentPositionSeconds = 0.0;
            }

            _errorMessage = null;
            _isPlaying = true;
            needPrebuffer = _hasPendingSeek || _audioFeed.MaxBufferedSeconds < (PreFillTargetSeconds * 0.75);
            _needsPrebuffer = needPrebuffer;
        }

        if (needPrebuffer)
        {
            _audioFeed.SetPrebuffering(true);
        }

        _audioFeed.SetPlaying(true);
        _wakeSignal.Set();
    }

    private void SetVolumeDbInternal(double volumeDb)
    {
        double clamped = Math.Clamp(volumeDb, -60.0, 6.0);
        _volumeDb = clamped;
        _targetVolumeLinear = clamped <= -59.5
            ? 0.0f
            : (float)AudioGainCurve.DbToLinear(clamped);
    }

    private double GetCurrentPositionSeconds()
    {
        if (_audioFeed.TryGetActivePlayheadSeconds(out double playhead))
        {
            return playhead;
        }

        lock (_controlLock)
        {
            return _currentPositionSeconds;
        }
    }

    // =========================================================================
    // FFMPEG AUDIO OPEN / RESAMPLE / DECODE LOOP
    // =========================================================================

    private void OpenFFmpegAudioContext(string filePath)
    {
        AVFormatContext* fmt = null;
        int ret = ffmpeg.avformat_open_input(&fmt, filePath, null, null);
        if (ret < 0 || fmt is null)
        {
            throw new InvalidOperationException($"Impossibile aprire il file audio ({FormatFFmpegError(ret)}).");
        }

        _formatCtx = fmt;

        ret = ffmpeg.avformat_find_stream_info(_formatCtx, null);
        if (ret < 0)
        {
            throw new InvalidOperationException($"Impossibile leggere gli stream audio ({FormatFFmpegError(ret)}).");
        }

        _audioStreamIndex = ffmpeg.av_find_best_stream(_formatCtx, AVMediaType.AVMEDIA_TYPE_AUDIO, -1, -1, null, 0);
        if (_audioStreamIndex < 0)
        {
            throw new InvalidOperationException("Il file selezionato non contiene una traccia audio valida.");
        }

        AVStream* aStream = _formatCtx->streams[_audioStreamIndex];
        _audioTimeBase = ffmpeg.av_q2d(aStream->time_base);

        if (_formatCtx->start_time != ffmpeg.AV_NOPTS_VALUE)
        {
            _streamStartTimeSeconds = _formatCtx->start_time / (double)ffmpeg.AV_TIME_BASE;
        }
        else if (aStream->start_time != ffmpeg.AV_NOPTS_VALUE)
        {
            _streamStartTimeSeconds = aStream->start_time * _audioTimeBase;
        }
        else
        {
            _streamStartTimeSeconds = 0.0;
        }

        if (_formatCtx->duration > 0 && _formatCtx->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            _durationSeconds = _formatCtx->duration / (double)ffmpeg.AV_TIME_BASE;
        }
        else if (aStream->duration > 0 && aStream->duration != ffmpeg.AV_NOPTS_VALUE)
        {
            _durationSeconds = aStream->duration * _audioTimeBase;
        }

        AVCodec* aCodec = ffmpeg.avcodec_find_decoder(aStream->codecpar->codec_id);
        if (aCodec is null)
        {
            throw new InvalidOperationException("Codec audio non supportato.");
        }

        _audioCodecCtx = ffmpeg.avcodec_alloc_context3(aCodec);
        if (_audioCodecCtx is null)
        {
            throw new InvalidOperationException("Impossibile allocare il contesto decoder audio.");
        }

        ffmpeg.avcodec_parameters_to_context(_audioCodecCtx, aStream->codecpar);

        ret = ffmpeg.avcodec_open2(_audioCodecCtx, aCodec, null);
        if (ret < 0)
        {
            throw new InvalidOperationException($"Impossibile aprire il decoder audio ({FormatFFmpegError(ret)}).");
        }

        AVChannelLayout initialInLayout = _audioCodecCtx->ch_layout.nb_channels > 0
            ? _audioCodecCtx->ch_layout
            : aStream->codecpar->ch_layout;

        int inRate = _audioCodecCtx->sample_rate > 0
            ? _audioCodecCtx->sample_rate
            : aStream->codecpar->sample_rate;

        AVSampleFormat inFmt = _audioCodecCtx->sample_fmt != AVSampleFormat.AV_SAMPLE_FMT_NONE
            ? _audioCodecCtx->sample_fmt
            : (AVSampleFormat)aStream->codecpar->format;

        if (inRate > 0 && inFmt != AVSampleFormat.AV_SAMPLE_FMT_NONE)
        {
            InitializeOrUpdateResampler(initialInLayout, inFmt, inRate);
        }

        _audioFrame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
    }

    private bool InitializeOrUpdateResampler(AVChannelLayout sourceLayout, AVSampleFormat inFmt, int inSampleRate)
    {
        if (inSampleRate <= 0 || inFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
        {
            return false;
        }

        AVChannelLayout outLayout = default;
        ffmpeg.av_channel_layout_default(&outLayout, TargetChannels);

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
            int fallbackCh = sourceLayout.nb_channels > 0 ? sourceLayout.nb_channels : TargetChannels;
            ffmpeg.av_channel_layout_default(&inLayout, fallbackCh);
        }

        SwrContext* swr = null;
        int swrRet = ffmpeg.swr_alloc_set_opts2(
            &swr,
            &outLayout,
            AVSampleFormat.AV_SAMPLE_FMT_FLT,
            TargetSampleRate,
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

        if (ffmpeg.swr_init(swr) < 0)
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

    private void DecodeLoop()
    {
        try
        {
            while (_running)
            {
                bool hasSeek;
                double seekSec;
                bool isPlaying;
                bool needsPrebuffer;

                lock (_controlLock)
                {
                    hasSeek = _hasPendingSeek;
                    seekSec = _pendingSeekSeconds;
                    if (hasSeek)
                    {
                        _hasPendingSeek = false;
                    }

                    isPlaying = _isPlaying;
                    needsPrebuffer = _needsPrebuffer;
                }

                if (hasSeek)
                {
                    PerformSeekInternal(seekSec);
                }

                if (!isPlaying)
                {
                    _wakeSignal.WaitOne(80);
                    continue;
                }

                if (needsPrebuffer)
                {
                    RunPrebuffer();
                    continue;
                }

                if (_audioEofReached)
                {
                    HandleEndOfFile();
                    continue;
                }

                if (ShouldThrottleDecode())
                {
                    _wakeSignal.WaitOne(10);
                    continue;
                }

                int readRet = ffmpeg.av_read_frame(_formatCtx, _packet);
                if (readRet == ffmpeg.AVERROR_EOF)
                {
                    DrainDecoderAndResampler();
                    _audioEofReached = true;
                    continue;
                }

                if (readRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    Thread.Sleep(1);
                    continue;
                }

                if (readRet < 0)
                {
                    string err = $"Errore lettura audio '{Name}': {FormatFFmpegError(readRet)}";
                    lock (_controlLock)
                    {
                        _errorMessage = err;
                        _isPlaying = false;
                    }

                    _audioFeed.SetPlaying(false);
                    _onError?.Invoke(TrackId, err);
                    continue;
                }

                try
                {
                    if (_packet->stream_index == _audioStreamIndex)
                    {
                        DecodePacket();
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(_packet);
                }
            }
        }
        catch (Exception ex)
        {
            if (_running)
            {
                string err = $"Errore decoder audio '{Name}': {ex.Message}";
                lock (_controlLock)
                {
                    _errorMessage = err;
                    _isPlaying = false;
                }

                _audioFeed.SetPlaying(false);
                _onError?.Invoke(TrackId, err);
            }
        }
    }

    private void RunPrebuffer()
    {
        bool eofDuringPrefill = false;

        while (_running)
        {
            lock (_controlLock)
            {
                if (!_isPlaying || _hasPendingSeek)
                {
                    return;
                }
            }

            if (_audioEofReached || _audioFeed.MaxBufferedSeconds >= PreFillTargetSeconds)
            {
                break;
            }

            int readRet = ffmpeg.av_read_frame(_formatCtx, _packet);
            if (readRet == ffmpeg.AVERROR_EOF)
            {
                DrainDecoderAndResampler();
                _audioEofReached = true;
                eofDuringPrefill = true;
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

            try
            {
                if (_packet->stream_index == _audioStreamIndex)
                {
                    DecodePacket();
                }
            }
            finally
            {
                ffmpeg.av_packet_unref(_packet);
            }
        }

        lock (_controlLock)
        {
            _needsPrebuffer = false;
        }

        _audioFeed.SetPrebuffering(false);

        if (eofDuringPrefill)
        {
            HandleEndOfFile();
        }
    }

    private bool ShouldThrottleDecode()
    {
        if (_audioFeed.HasAnyActiveBus)
        {
            if (_audioFeed.MaxActiveBufferedSeconds >= SafetyMaxSeconds)
            {
                return true;
            }

            return _audioFeed.MinActiveBufferedSeconds >= HighWatermarkSeconds;
        }

        return _audioFeed.MaxBufferedSeconds >= HighWatermarkSeconds;
    }

    private void DecodePacket()
    {
        int sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, _packet);
        if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
        {
            ReceiveAvailableFrames();
            sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, _packet);
        }

        if (sendRet < 0 && sendRet != ffmpeg.AVERROR_EOF)
        {
            return;
        }

        ReceiveAvailableFrames();
    }

    private void ReceiveAvailableFrames()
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
                break;
            }

            try
            {
                if (_audioFrame->nb_samples <= 0)
                {
                    continue;
                }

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

                if (formatChanged && !InitializeOrUpdateResampler(frameLayout, frameFmt, frameRate))
                {
                    continue;
                }

                double framePts = ExtractNormalizedAudioPtsSeconds(_audioFrame);
                if (!_audioPtsInitialized)
                {
                    _audioCursorSeconds = framePts;
                    _audioPtsInitialized = true;
                }
                else if (Math.Abs(framePts - _audioCursorSeconds) > 0.080)
                {
                    _audioCursorSeconds = framePts;
                }

                int swrEstSamples = ffmpeg.swr_get_out_samples(_swrCtx, _audioFrame->nb_samples);
                long delaySamples = ffmpeg.swr_get_delay(_swrCtx, _swrInSampleRate);
                int rescaledSamples = (int)ffmpeg.av_rescale_rnd(
                    delaySamples + _audioFrame->nb_samples,
                    TargetSampleRate,
                    _swrInSampleRate,
                    AVRounding.AV_ROUND_UP);

                int maxOutPerChannel = Math.Max(swrEstSamples, rescaledSamples) + 64;
                if (maxOutPerChannel <= 0)
                {
                    continue;
                }

                int neededFloats = maxOutPerChannel * TargetChannels;
                if (_resampleScratch.Length < neededFloats)
                {
                    _resampleScratch = new float[Math.Max(neededFloats, _resampleScratch.Length * 2)];
                }

                fixed (float* outPtr = _resampleScratch)
                {
                    byte* outBytePtr = (byte*)outPtr;
                    byte** outArray = &outBytePtr;

                    int converted = ffmpeg.swr_convert(
                        _swrCtx,
                        outArray,
                        maxOutPerChannel,
                        _audioFrame->extended_data,
                        _audioFrame->nb_samples);

                    if (converted > 0)
                    {
                        _audioCursorSeconds += converted / (double)TargetSampleRate;
                        int totalFloats = converted * TargetChannels;
                        _audioFeed.WriteSamples(_resampleScratch.AsSpan(0, totalFloats), _audioCursorSeconds);
                    }
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_audioFrame);
            }
        }
    }

    private void DrainDecoderAndResampler()
    {
        if (_audioCodecCtx is null)
        {
            return;
        }

        int sendRet = ffmpeg.avcodec_send_packet(_audioCodecCtx, null);
        if (sendRet >= 0 || sendRet == ffmpeg.AVERROR_EOF)
        {
            ReceiveAvailableFrames();
        }

        if (_swrCtx is null)
        {
            return;
        }

        while (_running)
        {
            int maxOutPerChannel = Math.Max(256, ffmpeg.swr_get_out_samples(_swrCtx, 0) + 64);
            int neededFloats = maxOutPerChannel * TargetChannels;
            if (_resampleScratch.Length < neededFloats)
            {
                _resampleScratch = new float[Math.Max(neededFloats, _resampleScratch.Length * 2)];
            }

            int converted;
            fixed (float* outPtr = _resampleScratch)
            {
                byte* outBytePtr = (byte*)outPtr;
                byte** outArray = &outBytePtr;
                converted = ffmpeg.swr_convert(_swrCtx, outArray, maxOutPerChannel, null, 0);
            }

            if (converted <= 0)
            {
                break;
            }

            _audioCursorSeconds += converted / (double)TargetSampleRate;
            int totalFloats = converted * TargetChannels;
            _audioFeed.WriteSamples(_resampleScratch.AsSpan(0, totalFloats), _audioCursorSeconds);
        }
    }

    private void HandleEndOfFile()
    {
        // Attende il drenaggio pulito del ring-buffer attivo per non tagliare il finale del brano
        if (_audioFeed.HasAnyActiveBus)
        {
            long drainStart = Stopwatch.GetTimestamp();
            long maxWaitTicks = (long)(Stopwatch.Frequency * 0.650);

            while (_running && _audioFeed.MinActiveBufferedSeconds > 0.020)
            {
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

        bool shouldLoop;
        lock (_controlLock)
        {
            if (!_isPlaying || _hasPendingSeek)
            {
                return;
            }

            shouldLoop = _loop;
        }

        if (shouldLoop)
        {
            _audioFeed.SetPrebuffering(true);
            _audioFeed.Clear();
            PerformSeekInternal(0.0);

            lock (_controlLock)
            {
                _currentPositionSeconds = 0.0;
                _reachedEndOfFile = false;
                _isPlaying = true;
                _needsPrebuffer = true;
            }
        }
        else
        {
            lock (_controlLock)
            {
                _isPlaying = false;
                _reachedEndOfFile = true;
                _needsPrebuffer = false;
                if (_durationSeconds > 0.0)
                {
                    _currentPositionSeconds = _durationSeconds;
                }
            }

            _audioFeed.SetPlaying(false);
            _audioFeed.SetPrebuffering(false);
            _audioFeed.Clear();
        }
    }

    private void PerformSeekInternal(double targetSeconds)
    {
        double rawSec = Math.Max(0.0, targetSeconds) + _streamStartTimeSeconds;
        long targetTs = (long)(rawSec * ffmpeg.AV_TIME_BASE);

        int ret = ffmpeg.av_seek_frame(_formatCtx, -1, targetTs, ffmpeg.AVSEEK_FLAG_BACKWARD);
        if (ret < 0 && _audioStreamIndex >= 0 && _audioTimeBase > 0)
        {
            long streamTs = (long)(rawSec / _audioTimeBase);
            ffmpeg.av_seek_frame(_formatCtx, _audioStreamIndex, streamTs, ffmpeg.AVSEEK_FLAG_BACKWARD);
        }

        if (_audioCodecCtx is not null)
        {
            ffmpeg.avcodec_flush_buffers(_audioCodecCtx);
        }

        ResetResamplerForSeek();
        _audioCursorSeconds = Math.Max(0.0, targetSeconds);
        _audioPtsInitialized = false;
        _audioEofReached = false;
    }

    private double ExtractNormalizedAudioPtsSeconds(AVFrame* frame)
    {
        long pts = frame->best_effort_timestamp;
        if (pts == ffmpeg.AV_NOPTS_VALUE)
        {
            pts = frame->pts;
        }

        if (pts == ffmpeg.AV_NOPTS_VALUE || _audioTimeBase <= 0)
        {
            return _audioCursorSeconds;
        }

        double seconds = (pts * _audioTimeBase) - _streamStartTimeSeconds;
        return Math.Max(0.0, seconds);
    }

    private static float StepToward(float current, float target, float maxDelta)
    {
        float diff = target - current;
        if (MathF.Abs(diff) <= maxDelta)
        {
            return target;
        }

        return current + MathF.Sign(diff) * maxDelta;
    }

    private static string FormatFFmpegError(int errorCode)
    {
        const int bufSize = 256;
        byte* buf = stackalloc byte[bufSize];
        ffmpeg.av_strerror(errorCode, buf, (ulong)bufSize);
        return Marshal.PtrToStringUTF8((nint)buf) ?? $"FFmpeg error {errorCode}";
    }

    private void DisposeNativeResources()
    {
        if (_swrCtx is not null)
        {
            var swr = _swrCtx;
            ffmpeg.swr_free(&swr);
            _swrCtx = null;
        }

        if (_audioCodecCtx is not null)
        {
            var ctx = _audioCodecCtx;
            ffmpeg.avcodec_free_context(&ctx);
            _audioCodecCtx = null;
        }

        if (_formatCtx is not null)
        {
            var fmt = _formatCtx;
            ffmpeg.avformat_close_input(&fmt);
            _formatCtx = null;
        }

        if (_audioFrame is not null)
        {
            var frm = _audioFrame;
            ffmpeg.av_frame_free(&frm);
            _audioFrame = null;
        }

        if (_packet is not null)
        {
            var pkt = _packet;
            ffmpeg.av_packet_free(&pkt);
            _packet = null;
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
        _audioFeed.SetPlaying(false);
        _audioFeed.SetPrebuffering(false);
        _wakeSignal.Set();

        if (_decodeThread.IsAlive)
        {
            _decodeThread.Join(1200);
        }

        DisposeNativeResources();
        _wakeSignal.Dispose();
    }
}
