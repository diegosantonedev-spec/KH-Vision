using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using FFmpeg.AutoGen;
using KHvision.Core.Interfaces;
using KHvision.Engine.Video;

namespace KHvision.Engine.Captions;

/// <summary>
/// Singola finestra audio PCM 16 kHz mono float32 estratta in streaming da un file video
/// per il pre-render look-ahead dei sottotitoli (~700 KB per finestra da 11 s, mai l'intero file in RAM).
/// </summary>
public sealed record AudioWindowChunk(
    TimeSpan Offset,
    TimeSpan TotalDuration,
    float[] Samples16kMono);

/// <summary>
/// Contratto iniettabile per l'estrazione streaming a finestre della sola traccia audio di un file video.
/// </summary>
public interface IVideoAudioWindowExtractor
{
    IAsyncEnumerable<AudioWindowChunk> ExtractWindowsAsync(
        string mediaFilePath,
        CancellationToken ct = default);
}

/// <summary>
/// Estrattore audio streaming basato sulle stesse librerie native FFmpeg.AutoGen 8.1 già caricate dal progetto
/// (zero dipendenza da ffmpeg.exe esterno):
/// - Seleziona esclusivamente il miglior stream audio e scarta immediatamente tutti i pacchetti video/sottotitoli
///   senza allocare decoder video né libswscale.
/// - Converte i frame decodificati in 16.000 Hz mono float32 tramite libswresample e li condiziona con
///   <see cref="AudioSpeechConditioner16k"/> (HPF 85 Hz continuo + AGC dolce verso -12 dBFS + soft limiter).
/// - Produce finestre scorrevoli da 10–12 s (default 11 s) con overlap ~500 ms su un canale bounded (capacità 1)
///   per mantenere la RAM rigorosamente costante (~700 KB per finestra), controllando CancellationToken ad ogni pacchetto
///   e rilasciando deterministicamente tutte le risorse native FFmpeg in finally.
/// </summary>
public sealed unsafe class FfmpegAudioWindowExtractor : IVideoAudioWindowExtractor
{
    public const int TargetSampleRate = PcmResampler16k.TargetSampleRate; // 16000 Hz
    public const double DefaultWindowDurationSeconds = 11.0; // ~704 KB float32 per finestra
    public const double DefaultOverlapDurationSeconds = 0.5; // ~500 ms overlap anti-troncamento parole

    private readonly IAppLogger _logger;
    private readonly int _windowSamples;
    private readonly int _overlapSamples;
    private readonly int _strideSamples;

    public FfmpegAudioWindowExtractor(
        IAppLogger? logger = null,
        double windowDurationSeconds = DefaultWindowDurationSeconds,
        double overlapDurationSeconds = DefaultOverlapDurationSeconds)
    {
        _logger = logger ?? NullAppLogger.Instance;

        double clampedWindowSec = Math.Clamp(windowDurationSeconds, 2.0, 30.0);
        double clampedOverlapSec = Math.Clamp(overlapDurationSeconds, 0.0, clampedWindowSec * 0.25);

        _windowSamples = Math.Max(TargetSampleRate, (int)Math.Round(clampedWindowSec * TargetSampleRate));
        _overlapSamples = Math.Clamp((int)Math.Round(clampedOverlapSec * TargetSampleRate), 0, _windowSamples / 4);
        _strideSamples = Math.Max(1, _windowSamples - _overlapSamples);
    }

    public async IAsyncEnumerable<AudioWindowChunk> ExtractWindowsAsync(
        string mediaFilePath,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath) || !File.Exists(mediaFilePath))
        {
            _logger.Warn("CaptionsPreRender", $"Audio extractor skipped missing file: '{mediaFilePath}'.");
            yield break;
        }

        ct.ThrowIfCancellationRequested();

        if (!FFmpegBootstrap.EnsureInitialized(out string? initError))
        {
            _logger.Warn("CaptionsPreRender", $"FFmpeg audio window extractor unavailable: {initError}");
            yield break;
        }

        // Capacità 1: backpressure naturale — decodifica al massimo 1 finestra (~700 KB) alla volta
        var channel = Channel.CreateBounded<AudioWindowChunk>(new BoundedChannelOptions(1)
        {
            SingleWriter = true,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken producerCt = linkedCts.Token;

        Task producerTask = Task.Run(
            () => ProduceWindowsToChannel(mediaFilePath, channel.Writer, producerCt),
            CancellationToken.None);

        try
        {
            await foreach (AudioWindowChunk chunk in channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }
        finally
        {
            // Se il consumer interrompe l'enumerazione (break / cancellation), cancella subito il producer
            // e attende il rilascio deterministico di tutte le risorse native FFmpeg nel suo blocco finally.
            try
            {
                linkedCts.Cancel();
            }
            catch
            {
                // Ignora
            }

            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch
            {
                // Eventuali cancellazioni già gestite dal consumer
            }
        }
    }

    private void ProduceWindowsToChannel(
        string mediaFilePath,
        ChannelWriter<AudioWindowChunk> writer,
        CancellationToken ct)
    {
        AVFormatContext* formatCtx = null;
        AVCodecContext* audioCodecCtx = null;
        SwrContext* swrCtx = null;
        AVFrame* audioFrame = null;
        AVPacket* packet = null;

        int swrInSampleRate = 0;
        AVSampleFormat swrInSampleFmt = AVSampleFormat.AV_SAMPLE_FMT_NONE;
        int swrInChannels = 0;
        AVChannelOrder swrInChannelOrder = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC;
        ulong swrInChannelMask = 0;

        try
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            int openRet = ffmpeg.avformat_open_input(&formatCtx, mediaFilePath, null, null);
            if (openRet < 0 || formatCtx is null)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor could not open '{mediaFilePath}': {FormatFFmpegError(openRet)}");
                return;
            }

            int infoRet = ffmpeg.avformat_find_stream_info(formatCtx, null);
            if (infoRet < 0)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor could not read stream info for '{mediaFilePath}': {FormatFFmpegError(infoRet)}");
                return;
            }

            // Nota FFmpeg 8.1 (avformat-62): non ispezionare formatCtx->pb->seekable (l'offset struct AVIOContext
            // può restituire 0 su file locali validi in FFmpeg.AutoGen 8.1). La protezione contro stream live
            // è garantita dal check File.Exists(mediaFilePath) a monte e da avformat_open_input su percorso locale.

            int audioStreamIndex = ffmpeg.av_find_best_stream(
                formatCtx,
                AVMediaType.AVMEDIA_TYPE_AUDIO,
                -1,
                -1,
                null,
                0);

            if (audioStreamIndex < 0)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor found no audio stream in '{mediaFilePath}': {FormatFFmpegError(audioStreamIndex)}");
                return;
            }

            // Scarta a livello demuxer tutti gli stream video/sottotitoli (zero decoder video allocato)
            for (int i = 0; i < (int)formatCtx->nb_streams; i++)
            {
                if (i != audioStreamIndex && formatCtx->streams[i] is not null)
                {
                    formatCtx->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
                }
            }

            AVStream* aStream = formatCtx->streams[audioStreamIndex];
            double audioTimeBase = ffmpeg.av_q2d(aStream->time_base);
            if (!double.IsFinite(audioTimeBase) || audioTimeBase <= 0.0)
            {
                audioTimeBase = 0.0;
            }

            double streamStartSeconds = 0.0;
            if (formatCtx->start_time != ffmpeg.AV_NOPTS_VALUE)
            {
                streamStartSeconds = formatCtx->start_time / (double)ffmpeg.AV_TIME_BASE;
            }
            else if (aStream->start_time != ffmpeg.AV_NOPTS_VALUE && audioTimeBase > 0.0)
            {
                streamStartSeconds = aStream->start_time * audioTimeBase;
            }

            if (!double.IsFinite(streamStartSeconds))
            {
                streamStartSeconds = 0.0;
            }

            double totalDurationSeconds = 0.0;
            if (formatCtx->duration > 0 && formatCtx->duration != ffmpeg.AV_NOPTS_VALUE)
            {
                totalDurationSeconds = formatCtx->duration / (double)ffmpeg.AV_TIME_BASE;
            }
            else if (aStream->duration > 0 && aStream->duration != ffmpeg.AV_NOPTS_VALUE && audioTimeBase > 0.0)
            {
                totalDurationSeconds = aStream->duration * audioTimeBase;
            }

            if (!double.IsFinite(totalDurationSeconds) || totalDurationSeconds < 0.0)
            {
                totalDurationSeconds = 0.0;
            }

            AVCodec* aCodec = ffmpeg.avcodec_find_decoder(aStream->codecpar->codec_id);
            if (aCodec is null)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor: unsupported audio codec in '{mediaFilePath}'.");
                return;
            }

            audioCodecCtx = ffmpeg.avcodec_alloc_context3(aCodec);
            if (audioCodecCtx is null)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor: failed to allocate audio codec context for '{mediaFilePath}'.");
                return;
            }

            int paramRet = ffmpeg.avcodec_parameters_to_context(audioCodecCtx, aStream->codecpar);
            if (paramRet < 0)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor avcodec_parameters_to_context failed for '{mediaFilePath}': {FormatFFmpegError(paramRet)}");
                return;
            }

            // Decodifica audio leggera su singolo thread (impatto CPU minimo)
            audioCodecCtx->thread_count = 1;

            int codecOpenRet = ffmpeg.avcodec_open2(audioCodecCtx, aCodec, null);
            if (codecOpenRet < 0)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor could not open audio decoder for '{mediaFilePath}': {FormatFFmpegError(codecOpenRet)}");
                return;
            }

            audioFrame = ffmpeg.av_frame_alloc();
            packet = ffmpeg.av_packet_alloc();
            if (audioFrame is null || packet is null)
            {
                _logger.Warn("CaptionsPreRender", $"Audio extractor failed to allocate AVFrame/AVPacket for '{mediaFilePath}'.");
                return;
            }

            var conditioner = new AudioSpeechConditioner16k(TargetSampleRate);
            float[] windowBuffer = new float[_windowSamples];
            float[] resampleScratch = new float[8192];

            int bufferedCount = 0;
            long windowStartSampleIndex = 0;
            bool startOffsetAnchored = false;
            bool anyWindowEmitted = false;

            // Helper locale: scrive campioni 16 kHz mono già condizionati (HPF) nella finestra scorrevole
            bool PushConditionedSamples(ReadOnlySpan<float> samples)
            {
                int srcOffset = 0;
                while (srcOffset < samples.Length)
                {
                    if (ct.IsCancellationRequested)
                    {
                        return false;
                    }

                    int space = _windowSamples - bufferedCount;
                    int toCopy = Math.Min(space, samples.Length - srcOffset);
                    samples.Slice(srcOffset, toCopy).CopyTo(windowBuffer.AsSpan(bufferedCount, toCopy));
                    bufferedCount += toCopy;
                    srcOffset += toCopy;

                    if (bufferedCount >= _windowSamples)
                    {
                        float[] emitSamples = new float[_windowSamples];
                        Array.Copy(windowBuffer, 0, emitSamples, 0, _windowSamples);
                        conditioner.NormalizeSpeechChunkInPlace(emitSamples);

                        TimeSpan offset = TimeSpan.FromSeconds(windowStartSampleIndex / (double)TargetSampleRate);
                        double endSec = (windowStartSampleIndex + _windowSamples) / (double)TargetSampleRate;
                        TimeSpan totalDur = TimeSpan.FromSeconds(Math.Max(totalDurationSeconds, endSec));

                        var chunk = new AudioWindowChunk(offset, totalDur, emitSamples);
                        if (!TryWriteChunkBlocking(writer, chunk, ct))
                        {
                            return false;
                        }

                        anyWindowEmitted = true;

                        if (_overlapSamples > 0)
                        {
                            Array.Copy(
                                windowBuffer,
                                _windowSamples - _overlapSamples,
                                windowBuffer,
                                0,
                                _overlapSamples);
                            bufferedCount = _overlapSamples;
                        }
                        else
                        {
                            bufferedCount = 0;
                        }

                        windowStartSampleIndex += _strideSamples;
                    }
                }

                return true;
            }

            bool DrainAvailableFrames()
            {
                while (!ct.IsCancellationRequested)
                {
                    int recvRet = ffmpeg.avcodec_receive_frame(audioCodecCtx, audioFrame);
                    if (recvRet == ffmpeg.AVERROR(ffmpeg.EAGAIN) || recvRet == ffmpeg.AVERROR_EOF)
                    {
                        return true;
                    }

                    if (recvRet < 0)
                    {
                        _logger.Warn("CaptionsPreRender", $"Audio extractor avcodec_receive_frame error on '{mediaFilePath}': {FormatFFmpegError(recvRet)}");
                        return true;
                    }

                    try
                    {
                        if (audioFrame->nb_samples <= 0)
                        {
                            continue;
                        }

                        if (!startOffsetAnchored)
                        {
                            long ts = audioFrame->best_effort_timestamp;
                            if (ts == ffmpeg.AV_NOPTS_VALUE)
                            {
                                ts = audioFrame->pts;
                            }

                            if (ts != ffmpeg.AV_NOPTS_VALUE)
                            {
                                double firstPtsSec = Math.Max(0.0, (ts * audioTimeBase) - streamStartSeconds);
                                windowStartSampleIndex = (long)Math.Round(firstPtsSec * TargetSampleRate);
                            }

                            startOffsetAnchored = true;
                        }

                        int frameRate = audioFrame->sample_rate > 0
                            ? audioFrame->sample_rate
                            : (audioCodecCtx->sample_rate > 0 ? audioCodecCtx->sample_rate : aStream->codecpar->sample_rate);
                        var frameFmt = (AVSampleFormat)audioFrame->format;
                        if (frameFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
                        {
                            frameFmt = audioCodecCtx->sample_fmt != AVSampleFormat.AV_SAMPLE_FMT_NONE
                                ? audioCodecCtx->sample_fmt
                                : (AVSampleFormat)aStream->codecpar->format;
                        }

                        AVChannelLayout frameLayout = audioFrame->ch_layout.nb_channels > 0
                            ? audioFrame->ch_layout
                            : (audioCodecCtx->ch_layout.nb_channels > 0
                                ? audioCodecCtx->ch_layout
                                : aStream->codecpar->ch_layout);

                        int frameChannels = frameLayout.nb_channels;
                        AVChannelOrder frameOrder = frameLayout.order;
                        ulong frameMask = frameOrder == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? frameLayout.u.mask : 0UL;

                        bool formatChanged =
                            swrCtx is null ||
                            frameRate != swrInSampleRate ||
                            frameFmt != swrInSampleFmt ||
                            frameChannels != swrInChannels ||
                            (frameOrder == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE && frameMask != swrInChannelMask);

                        if (formatChanged)
                        {
                            if (!ReconfigureResampler(
                                ref swrCtx,
                                frameLayout,
                                frameFmt,
                                frameRate,
                                out swrInSampleRate,
                                out swrInSampleFmt,
                                out swrInChannels,
                                out swrInChannelOrder,
                                out swrInChannelMask,
                                out string? swrError))
                            {
                                _logger.Warn("CaptionsPreRender", $"Audio extractor ReconfigureResampler failed on '{mediaFilePath}' (rate={frameRate}, fmt={frameFmt}, ch={frameChannels}, order={frameOrder}): {swrError}");
                                continue;
                            }
                        }

                        int swrEst = ffmpeg.swr_get_out_samples(swrCtx, audioFrame->nb_samples);
                        long delay = ffmpeg.swr_get_delay(swrCtx, swrInSampleRate);
                        int rescaled = (int)ffmpeg.av_rescale_rnd(
                            delay + audioFrame->nb_samples,
                            TargetSampleRate,
                            swrInSampleRate,
                            AVRounding.AV_ROUND_UP);

                        int maxOutSamples = Math.Max(swrEst, rescaled) + 64;
                        if (maxOutSamples <= 0)
                        {
                            continue;
                        }

                        if (resampleScratch.Length < maxOutSamples)
                        {
                            resampleScratch = new float[Math.Max(maxOutSamples, resampleScratch.Length * 2)];
                        }

                        byte** inData = audioFrame->extended_data is not null
                            ? audioFrame->extended_data
                            : (byte**)&audioFrame->data;

                        int converted;
                        fixed (float* outPtr = resampleScratch)
                        {
                            byte* outBytePtr = (byte*)outPtr;
                            byte** outArray = &outBytePtr;

                            converted = ffmpeg.swr_convert(
                                swrCtx,
                                outArray,
                                maxOutSamples,
                                inData,
                                audioFrame->nb_samples);
                        }

                        if (converted < 0)
                        {
                            _logger.Warn("CaptionsPreRender", $"Audio extractor swr_convert failed on '{mediaFilePath}': {FormatFFmpegError(converted)}");
                        }
                        else if (converted > 0)
                        {
                            Span<float> span = resampleScratch.AsSpan(0, converted);
                            conditioner.ProcessHighPassInPlace(span);
                            if (!PushConditionedSamples(span))
                            {
                                return false;
                            }
                        }
                    }
                    finally
                    {
                        ffmpeg.av_frame_unref(audioFrame);
                    }
                }

                return false;
            }

            // Loop demux streaming: controlla ct ad ogni pacchetto e scarta subito tutto ciò che non è audio
            while (!ct.IsCancellationRequested)
            {
                int readRet = ffmpeg.av_read_frame(formatCtx, packet);
                if (readRet == ffmpeg.AVERROR_EOF)
                {
                    break;
                }

                if (readRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    continue;
                }

                if (readRet < 0)
                {
                    break;
                }

                try
                {
                    if (packet->stream_index != audioStreamIndex)
                    {
                        continue;
                    }

                    int sendRet = ffmpeg.avcodec_send_packet(audioCodecCtx, packet);
                    if (sendRet == ffmpeg.AVERROR(ffmpeg.EAGAIN))
                    {
                        if (!DrainAvailableFrames())
                        {
                            return;
                        }

                        sendRet = ffmpeg.avcodec_send_packet(audioCodecCtx, packet);
                    }

                    if (sendRet < 0 && sendRet != ffmpeg.AVERROR_EOF)
                    {
                        continue;
                    }

                    if (!DrainAvailableFrames())
                    {
                        return;
                    }
                }
                finally
                {
                    ffmpeg.av_packet_unref(packet);
                }
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Drain finale decoder audio + filtro libswresample
            int flushRet = ffmpeg.avcodec_send_packet(audioCodecCtx, null);
            if (flushRet >= 0 || flushRet == ffmpeg.AVERROR_EOF)
            {
                if (!DrainAvailableFrames())
                {
                    return;
                }
            }

            if (swrCtx is not null)
            {
                while (!ct.IsCancellationRequested)
                {
                    int maxOutSamples = Math.Max(256, ffmpeg.swr_get_out_samples(swrCtx, 0) + 64);
                    if (resampleScratch.Length < maxOutSamples)
                    {
                        resampleScratch = new float[Math.Max(maxOutSamples, resampleScratch.Length * 2)];
                    }

                    int converted;
                    fixed (float* outPtr = resampleScratch)
                    {
                        byte* outBytePtr = (byte*)outPtr;
                        byte** outArray = &outBytePtr;

                        converted = ffmpeg.swr_convert(
                            swrCtx,
                            outArray,
                            maxOutSamples,
                            null,
                            0);
                    }

                    if (converted <= 0)
                    {
                        break;
                    }

                    Span<float> span = resampleScratch.AsSpan(0, converted);
                    conditioner.ProcessHighPassInPlace(span);
                    if (!PushConditionedSamples(span))
                    {
                        return;
                    }
                }
            }

            // Emette eventuale finestra finale residua (> overlap, oppure unica finestra di un video corto < 11s)
            if (!ct.IsCancellationRequested &&
                bufferedCount > 0 &&
                (!anyWindowEmitted || bufferedCount > _overlapSamples))
            {
                float[] tailSamples = new float[bufferedCount];
                Array.Copy(windowBuffer, 0, tailSamples, 0, bufferedCount);
                conditioner.NormalizeSpeechChunkInPlace(tailSamples);

                TimeSpan offset = TimeSpan.FromSeconds(windowStartSampleIndex / (double)TargetSampleRate);
                double endSec = (windowStartSampleIndex + bufferedCount) / (double)TargetSampleRate;
                TimeSpan totalDur = TimeSpan.FromSeconds(Math.Max(totalDurationSeconds, endSec));

                TryWriteChunkBlocking(writer, new AudioWindowChunk(offset, totalDur, tailSamples), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Cancellazione attesa
        }
        catch (Exception ex)
        {
            _logger.Warn("CaptionsPreRender", $"FFmpeg audio window extractor error on '{mediaFilePath}': {ex.Message}");
        }
        finally
        {
            if (swrCtx is not null)
            {
                SwrContext* swrToFree = swrCtx;
                ffmpeg.swr_free(&swrToFree);
                swrCtx = null;
            }

            if (packet is not null)
            {
                AVPacket* pktToFree = packet;
                ffmpeg.av_packet_free(&pktToFree);
                packet = null;
            }

            if (audioFrame is not null)
            {
                AVFrame* frameToFree = audioFrame;
                ffmpeg.av_frame_free(&frameToFree);
                audioFrame = null;
            }

            if (audioCodecCtx is not null)
            {
                AVCodecContext* codecToFree = audioCodecCtx;
                ffmpeg.avcodec_free_context(&codecToFree);
                audioCodecCtx = null;
            }

            if (formatCtx is not null)
            {
                AVFormatContext* fmtToFree = formatCtx;
                ffmpeg.avformat_close_input(&fmtToFree);
                formatCtx = null;
            }

            writer.TryComplete();
        }
    }

    private static bool TryWriteChunkBlocking(
        ChannelWriter<AudioWindowChunk> writer,
        AudioWindowChunk chunk,
        CancellationToken ct)
    {
        if (writer.TryWrite(chunk))
        {
            return true;
        }

        try
        {
            while (writer.WaitToWriteAsync(ct).AsTask().GetAwaiter().GetResult())
            {
                if (writer.TryWrite(chunk))
                {
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static bool ReconfigureResampler(
        ref SwrContext* currentSwr,
        AVChannelLayout sourceLayout,
        AVSampleFormat inFmt,
        int inSampleRate,
        out int configuredRate,
        out AVSampleFormat configuredFmt,
        out int configuredChannels,
        out AVChannelOrder configuredOrder,
        out ulong configuredMask,
        out string? errorDetail)
    {
        configuredRate = 0;
        configuredFmt = AVSampleFormat.AV_SAMPLE_FMT_NONE;
        configuredChannels = 0;
        configuredOrder = AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC;
        configuredMask = 0;
        errorDetail = null;

        if (inSampleRate <= 0 || inFmt == AVSampleFormat.AV_SAMPLE_FMT_NONE)
        {
            errorDetail = $"Invalid input sampleRate={inSampleRate} or format={inFmt}";
            return false;
        }

        AVChannelLayout outLayout = default;
        ffmpeg.av_channel_layout_default(&outLayout, 1); // Mono 16 kHz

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
            int fallbackCh = sourceLayout.nb_channels > 0 ? sourceLayout.nb_channels : 2;
            ffmpeg.av_channel_layout_default(&inLayout, fallbackCh);
        }

        SwrContext* swr = null;
        int allocRet = ffmpeg.swr_alloc_set_opts2(
            &swr,
            &outLayout,
            AVSampleFormat.AV_SAMPLE_FMT_FLT,
            TargetSampleRate,
            &inLayout,
            inFmt,
            inSampleRate,
            0,
            null);

        int resolvedCh = inLayout.nb_channels;
        AVChannelOrder resolvedOrder = inLayout.order;
        ulong resolvedMask = inLayout.order == AVChannelOrder.AV_CHANNEL_ORDER_NATIVE ? inLayout.u.mask : 0UL;

        ffmpeg.av_channel_layout_uninit(&outLayout);
        ffmpeg.av_channel_layout_uninit(&inLayout);

        if (allocRet < 0 || swr is null)
        {
            errorDetail = $"swr_alloc_set_opts2 failed: {FormatFFmpegError(allocRet)}";
            return false;
        }

        int initRet = ffmpeg.swr_init(swr);
        if (initRet < 0)
        {
            errorDetail = $"swr_init failed: {FormatFFmpegError(initRet)}";
            ffmpeg.swr_free(&swr);
            return false;
        }

        if (currentSwr is not null)
        {
            SwrContext* oldSwr = currentSwr;
            ffmpeg.swr_free(&oldSwr);
        }

        currentSwr = swr;
        configuredRate = inSampleRate;
        configuredFmt = inFmt;
        configuredChannels = resolvedCh;
        configuredOrder = resolvedOrder;
        configuredMask = resolvedMask;
        return true;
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
}
