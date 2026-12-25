using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using KHvision.Captions.Protocol;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace KHvision.CaptionsWorker;

/// <summary>
/// Processo worker isolato per trascrizione vocale offline tramite Whisper.net 1.9.6
/// con accelerazione GPU Vulkan opzionale e fallback automatico sicuro su CPU.
/// Profilo Live Sub-Second + Priority Pipe (Step 8C.3):
/// - Contesto encoder live ridotto (WithAudioContextSize(512), ~10.2s per chunk &lt;= 4.5s) e WithMaxTokensPerSegment(64)
/// - Greedy Decoding (BestOf=1) di default sia su Vulkan (iGPU a banda RAM condivisa) sia su CPU,
///   con Temperature=0, TemperatureInc=0, WithPrintTimestamps(false) (in Whisper.net 1.9.6 non esiste WithNoTimestamps())
/// - UseFlashAttention=true su GPU Vulkan con fallback automatico a UseFlashAttention=false prima di scendere su CPU
/// - Secondo WhisperProcessor lazy creato dalla stessa WhisperFactory in RAM (zero doppio modello) con timestamp attivi
///   per il comando TimedWindowRequest (finestre 10–12s pre-render video)
/// - Coda a priorità rigorosa (Live Finals &gt; Live Interim &gt; TimedWindow PreRender)
/// - Shutdown pulito asincrono tramite await processor.DisposeAsync() + watchdog parent-PID anti-zombie.
/// </summary>
internal static class Program
{
    private const float BroadcastNoSpeechThreshold = 0.60f;
    private const float BroadcastLogProbThreshold = -1.0f;
    private const float HardRejectNoSpeechProbability = 0.65f;
    private const float MinAcceptedTokenProbability = 0.22f;
    private const int MaxPendingFinalChunks = 2;
    private const int LiveAudioContextSize = 512;
    private const int LiveMaxTokensPerSegment = 64;
    private const long FallbackMinTimedSegmentDurationMs = 500;

    private static readonly TimeSpan ShutdownInferenceDrainTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProcessorDisposeTimeout = TimeSpan.FromSeconds(3);

    public static async Task<int> Main(string[] args)
    {
        if (!TryParseArgs(args, out string pipeName, out int parentPid))
        {
            Console.Error.WriteLine("Usage: KHvision.CaptionsWorker --pipe <name> --parent-pid <pid>");
            return 2;
        }

        TrySetBelowNormalPriority();

        using var shutdownCts = new CancellationTokenSource();
        CancellationToken ct = shutdownCts.Token;

        // Watchdog anti-zombie: se il processo padre termina, chiude il worker entro ~1 secondo
        Task watchdogTask = RunParentWatchdogAsync(parentPid, shutdownCts);

        try
        {
            using var pipe = new NamedPipeClientStream(
                serverName: ".",
                pipeName: pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous);

            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectCts.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);
            }

            using var writeGate = new SemaphoreSlim(1, 1);

            CaptionPipeFrame? initFrame = await CaptionPipeProtocol.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
            if (initFrame is null || initFrame.Type != CaptionPipeMessageType.Init)
            {
                Console.Error.WriteLine("Expected Init frame as first message on caption pipe.");
                return 3;
            }

            CaptionPipeInitRequest initReq = CaptionPipeProtocol.DecodeInit(initFrame.Payload);

            WhisperFactory? factory = null;
            WhisperProcessor? liveProcessor = null;
            WhisperProcessor? timedProcessor = null;
            int resolvedThreads = ResolveCpuThreads(initReq.CpuThreads);

            try
            {
                if (string.IsNullOrWhiteSpace(initReq.ModelPath) || !File.Exists(initReq.ModelPath))
                {
                    await SendInitAckAsync(
                        pipe,
                        writeGate,
                        new CaptionPipeInitAck(false, $"Model file not found: '{initReq.ModelPath}'.", null, null),
                        ct).ConfigureAwait(false);
                    return 4;
                }

                bool preferVulkanGpu = ShouldPreferVulkanGpu(initReq.InferenceMode);
                WorkerInitOutcome outcome = await CreateFactoryAndLiveProcessorWithFallbackAsync(
                    initReq,
                    resolvedThreads,
                    preferVulkanGpu).ConfigureAwait(false);

                factory = outcome.Factory;
                liveProcessor = outcome.LiveProcessor;

                string lang = ResolveLanguage(initReq.SourceLanguage);
                string fallbackSuffix = string.IsNullOrWhiteSpace(outcome.FallbackReason)
                    ? string.Empty
                    : $", fallback={outcome.FallbackReason}";
                string requestedMode = preferVulkanGpu ? "AutoGpuFallbackCpu" : "CpuOnly";
                string flashAttnLabel = outcome.FlashAttentionEnabled ? "true" : "false";
                string runtimeInfo =
                    $"Whisper.net {outcome.ActiveBackend} (LoadedLibrary={outcome.LoadedLibraryName}, mode={requestedMode}, flashAttn={flashAttnLabel}, audioCtx={LiveAudioContextSize}, maxTokens={LiveMaxTokensPerSegment}, decoder=greedy, threads={resolvedThreads}, lang={lang}, translate={initReq.TranslateToEnglish}, temp=0{fallbackSuffix})";

                await SendInitAckAsync(
                    pipe,
                    writeGate,
                    new CaptionPipeInitAck(true, null, runtimeInfo, outcome.ActiveBackend),
                    ct).ConfigureAwait(false);

                timedProcessor = await RunWorkerSessionAsync(
                    pipe,
                    writeGate,
                    factory,
                    liveProcessor,
                    initReq,
                    resolvedThreads,
                    shutdownCts).ConfigureAwait(false);

                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Worker initialization/runtime failure: {ex}");
                try
                {
                    await SendInitAckAsync(
                        pipe,
                        writeGate,
                        new CaptionPipeInitAck(false, ex.Message, null, null),
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignora errori durante chiusura
                }

                return 5;
            }
            finally
            {
                // Shutdown pulito: usa sempre DisposeAsync (mai Dispose sincrono) per evitare
                // "Cannot dispose while processing, please use DisposeAsync instead."
                bool liveDisposed = await DisposeProcessorSafelyAsync(liveProcessor).ConfigureAwait(false);
                bool timedDisposed = await DisposeProcessorSafelyAsync(timedProcessor).ConfigureAwait(false);
                if (liveDisposed && timedDisposed && factory is not null)
                {
                    try
                    {
                        factory.Dispose();
                    }
                    catch
                    {
                        // Ignora errori secondari durante chiusura
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"CaptionsWorker fatal error: {ex.Message}");
            return 1;
        }
        finally
        {
            try
            {
                shutdownCts.Cancel();
            }
            catch
            {
                // Ignora
            }

            try
            {
                await watchdogTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
                // Ignora
            }
        }
    }

    private sealed record WorkerInitOutcome(
        WhisperFactory Factory,
        WhisperProcessor LiveProcessor,
        bool UsingVulkanGpu,
        bool FlashAttentionEnabled,
        string ActiveBackend,
        string LoadedLibraryName,
        string? FallbackReason);

    private static bool ShouldPreferVulkanGpu(string? inferenceMode)
    {
        if (string.IsNullOrWhiteSpace(inferenceMode))
        {
            return true;
        }

        return string.Equals(inferenceMode.Trim(), "AutoGpuFallbackCpu", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveLanguage(string? configuredLanguage)
    {
        return string.IsNullOrWhiteSpace(configuredLanguage)
            ? "auto"
            : configuredLanguage.Trim().ToLowerInvariant();
    }

    private static async Task<WorkerInitOutcome> CreateFactoryAndLiveProcessorWithFallbackAsync(
        CaptionPipeInitRequest initReq,
        int resolvedThreads,
        bool preferVulkanGpu)
    {
        if (!preferVulkanGpu)
        {
            return CreateCpuFactoryAndLiveProcessor(initReq, resolvedThreads, fallbackReason: null);
        }

        // Modalità AutoGpuFallbackCpu: privilegia Vulkan con FlashAttention=true;
        // se creazione factory o processor fallisce sul driver Vulkan, ritenta con FlashAttention=false
        // prima di fare fallback pulito su CPU.
        RuntimeOptions.RuntimeLibraryOrder =
        [
            RuntimeLibrary.Vulkan,
            RuntimeLibrary.Cpu,
            RuntimeLibrary.CpuNoAvx
        ];

        // Tentativo 1: Vulkan GPU + UseFlashAttention = true
        WhisperFactory? gpuFlashFactory = null;
        WhisperProcessor? gpuFlashProcessor = null;
        try
        {
            var flashOptions = new WhisperFactoryOptions
            {
                UseGpu = true,
                UseFlashAttention = true,
                UseDtwTimeStamps = false
            };

            gpuFlashFactory = WhisperFactory.FromPath(initReq.ModelPath, flashOptions);
            RuntimeLibrary? loaded = RuntimeOptions.LoadedLibrary;
            string loadedName = loaded?.ToString() ?? "Unknown";

            if (loaded != RuntimeLibrary.Vulkan)
            {
                // Il loader di Whisper.net ha già fatto fallback pulito su CPU (es. driver Vulkan assente):
                // riapre pulitamente su CPU con UseFlashAttention=false.
                gpuFlashFactory.Dispose();
                gpuFlashFactory = null;
                return CreateCpuFactoryAndLiveProcessor(initReq, resolvedThreads, fallbackReason: "loader-cpu");
            }

            gpuFlashProcessor = BuildLiveProcessor(gpuFlashFactory, initReq, resolvedThreads);
            return new WorkerInitOutcome(
                Factory: gpuFlashFactory,
                LiveProcessor: gpuFlashProcessor,
                UsingVulkanGpu: true,
                FlashAttentionEnabled: true,
                ActiveBackend: "Vulkan",
                LoadedLibraryName: loadedName,
                FallbackReason: null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(
                $"Vulkan FlashAttention initialization failed ({ex.Message}); retrying Vulkan with UseFlashAttention=false.");
            await DisposeFactoryAndProcessorQuietlyAsync(gpuFlashProcessor, gpuFlashFactory).ConfigureAwait(false);
        }

        // Tentativo 2: Vulkan GPU + UseFlashAttention = false
        WhisperFactory? gpuFactory = null;
        WhisperProcessor? gpuProcessor = null;
        try
        {
            var noFlashOptions = new WhisperFactoryOptions
            {
                UseGpu = true,
                UseFlashAttention = false,
                UseDtwTimeStamps = false
            };

            gpuFactory = WhisperFactory.FromPath(initReq.ModelPath, noFlashOptions);
            RuntimeLibrary? loaded = RuntimeOptions.LoadedLibrary;
            string loadedName = loaded?.ToString() ?? "Unknown";

            if (loaded != RuntimeLibrary.Vulkan)
            {
                gpuFactory.Dispose();
                gpuFactory = null;
                return CreateCpuFactoryAndLiveProcessor(initReq, resolvedThreads, fallbackReason: "loader-cpu");
            }

            gpuProcessor = BuildLiveProcessor(gpuFactory, initReq, resolvedThreads);
            return new WorkerInitOutcome(
                Factory: gpuFactory,
                LiveProcessor: gpuProcessor,
                UsingVulkanGpu: true,
                FlashAttentionEnabled: false,
                ActiveBackend: "Vulkan",
                LoadedLibraryName: loadedName,
                FallbackReason: "vulkan-no-flash-attn");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Vulkan GPU initialization failed, falling back to CPU: {ex.Message}");
            await DisposeFactoryAndProcessorQuietlyAsync(gpuProcessor, gpuFactory).ConfigureAwait(false);
        }

        // Tentativo 3: Fallback pulito CPU
        return CreateCpuFactoryAndLiveProcessor(initReq, resolvedThreads, fallbackReason: "vulkan-init-error");
    }

    private static WorkerInitOutcome CreateCpuFactoryAndLiveProcessor(
        CaptionPipeInitRequest initReq,
        int resolvedThreads,
        string? fallbackReason)
    {
        RuntimeOptions.RuntimeLibraryOrder =
        [
            RuntimeLibrary.Cpu,
            RuntimeLibrary.CpuNoAvx
        ];

        var cpuOptions = new WhisperFactoryOptions
        {
            UseGpu = false,
            UseFlashAttention = false,
            UseDtwTimeStamps = false
        };

        WhisperFactory cpuFactory = WhisperFactory.FromPath(initReq.ModelPath, cpuOptions);
        try
        {
            WhisperProcessor cpuProcessor = BuildLiveProcessor(cpuFactory, initReq, resolvedThreads);
            string cpuLoaded = RuntimeOptions.LoadedLibrary?.ToString() ?? RuntimeLibrary.Cpu.ToString();
            return new WorkerInitOutcome(
                Factory: cpuFactory,
                LiveProcessor: cpuProcessor,
                UsingVulkanGpu: false,
                FlashAttentionEnabled: false,
                ActiveBackend: "CPU",
                LoadedLibraryName: cpuLoaded,
                FallbackReason: fallbackReason);
        }
        catch
        {
            cpuFactory.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Costruisce il processor Live Sub-Second:
    /// - AudioContextSize = 512 (~10.2s per chunk live &lt;= 4.5s, 2–3x più veloce)
    /// - MaxTokensPerSegment = 64
    /// - Greedy Decoding (BestOf = 1) di default anche su Vulkan (iGPU banda RAM condivisa)
    /// - Temperature = 0, TemperatureInc = 0, PrintTimestamps = false (Whisper.net 1.9.6 non espone WithNoTimestamps()).
    /// </summary>
    private static WhisperProcessor BuildLiveProcessor(
        WhisperFactory factory,
        CaptionPipeInitRequest initReq,
        int resolvedThreads)
    {
        WhisperProcessorBuilder builder = CreateSharedBuilder(factory, initReq, resolvedThreads)
            .WithAudioContextSize(LiveAudioContextSize)
            .WithMaxTokensPerSegment(LiveMaxTokensPerSegment)
            .WithPrintTimestamps(false);

        return builder.Build();
    }

    /// <summary>
    /// Costruisce il processor secondario sulla stessa WhisperFactory già caricata in RAM
    /// per le finestre TimedWindow (10–12s, pre-render video): mantiene contesto completo e timestamp attivi.
    /// </summary>
    private static WhisperProcessor BuildTimedWindowProcessor(
        WhisperFactory factory,
        CaptionPipeInitRequest initReq,
        int resolvedThreads)
    {
        WhisperProcessorBuilder builder = CreateSharedBuilder(factory, initReq, resolvedThreads);
        return builder.Build();
    }

    private static WhisperProcessorBuilder CreateSharedBuilder(
        WhisperFactory factory,
        CaptionPipeInitRequest initReq,
        int resolvedThreads)
    {
        WhisperProcessorBuilder builder = factory.CreateBuilder()
            .WithThreads(resolvedThreads)
            .WithGreedySamplingStrategy(g => g.WithBestOf(1))
            .WithTemperature(0.0f)
            .WithTemperatureInc(0.0f)
            .WithNoContext()
            .WithNoSpeechThreshold(BroadcastNoSpeechThreshold)
            .WithLogProbThreshold(BroadcastLogProbThreshold)
            .WithProbabilities();

        string lang = ResolveLanguage(initReq.SourceLanguage);
        if (string.Equals(lang, "auto", StringComparison.Ordinal))
        {
            builder.WithLanguageDetection();
        }
        else
        {
            // Lingua esplicita: salta il language detection per-chunk
            builder.WithLanguage(lang);
        }

        if (initReq.TranslateToEnglish)
        {
            builder.WithTranslate();
        }

        // Prompt glossario fisso con CarryInitialPrompt: in Whisper.net 1.9.6 WhisperProcessor
        // non espone aggiornamento prompt in-place senza ricostruire il processor (che rialloca whisper_state).
        if (initReq.GlossaryHints is { Count: > 0 })
        {
            string prompt = BuildGlossaryPrompt(initReq.GlossaryHints);
            if (!string.IsNullOrEmpty(prompt))
            {
                builder.WithPrompt(prompt)
                    .WithCarryInitialPrompt(true);
            }
        }

        return builder;
    }

    private static async Task DisposeFactoryAndProcessorQuietlyAsync(
        WhisperProcessor? processor,
        WhisperFactory? factory)
    {
        bool disposed = await DisposeProcessorSafelyAsync(processor).ConfigureAwait(false);
        if (disposed && factory is not null)
        {
            try
            {
                factory.Dispose();
            }
            catch
            {
                // Ignora errori secondari durante rollback init
            }
        }
    }

    private static async Task<bool> DisposeProcessorSafelyAsync(WhisperProcessor? processor)
    {
        if (processor is null)
        {
            return true;
        }

        try
        {
            await processor.DisposeAsync().AsTask().WaitAsync(ProcessorDisposeTimeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            // Se il thread nativo non si è ancora sbloccato entro il timeout, il processo sta comunque uscendo
            // e il SO rilascerà tutte le risorse in modo sicuro senza loggare errori fatali.
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<WhisperProcessor?> RunWorkerSessionAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperFactory factory,
        WhisperProcessor liveProcessor,
        CaptionPipeInitRequest initReq,
        int resolvedThreads,
        CancellationTokenSource shutdownCts)
    {
        CancellationToken ct = shutdownCts.Token;
        var workQueue = new PriorityWorkQueue(MaxPendingFinalChunks);
        using var workSignal = new SemaphoreSlim(0);
        WhisperProcessor? timedProcessor = null;

        Task inferenceTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await workSignal.WaitAsync(ct).ConfigureAwait(false);

                    while (!ct.IsCancellationRequested && workQueue.TryDequeue(out WorkItem item))
                    {
                        if (item.LiveChunk is not null)
                        {
                            if (item.LiveChunk.Samples.Length == 0)
                            {
                                continue;
                            }

                            await ProcessAudioChunkAsync(
                                pipe,
                                writeGate,
                                liveProcessor,
                                item.LiveChunk,
                                workQueue.DroppedFinalChunks,
                                ct).ConfigureAwait(false);
                        }
                        else if (item.TimedWindow is not null)
                        {
                            await ProcessTimedWindowAsync(
                                pipe,
                                writeGate,
                                factory,
                                initReq,
                                resolvedThreads,
                                () => timedProcessor ??= BuildTimedWindowProcessor(factory, initReq, resolvedThreads),
                                item.TimedWindow,
                                ct).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown pulito
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Console.Error.WriteLine($"Whisper inference error: {ex.Message}");
                    await SendErrorBestEffortAsync(pipe, writeGate, "INFERENCE_ERROR", ex.Message, isFatal: true)
                        .ConfigureAwait(false);
                    shutdownCts.Cancel();
                }
            }
        }, CancellationToken.None);

        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                CaptionPipeFrame? frame = await CaptionPipeProtocol.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                switch (frame.Type)
                {
                    case CaptionPipeMessageType.Ping:
                    {
                        long nonce = CaptionPipeProtocol.DecodeHeartbeat(frame.Payload);
                        byte[] pongPayload = CaptionPipeProtocol.EncodeHeartbeat(nonce);
                        await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.Pong, pongPayload, ct)
                            .ConfigureAwait(false);
                        break;
                    }

                    case CaptionPipeMessageType.AudioChunk:
                    {
                        CaptionPipeAudioChunk chunk = CaptionPipeProtocol.DecodeAudioChunk(frame.Payload);
                        if (workQueue.EnqueueLiveChunk(chunk))
                        {
                            workSignal.Release();
                        }

                        break;
                    }

                    case CaptionPipeMessageType.TimedWindowRequest:
                    {
                        CaptionPipeTimedWindowRequest timedReq = CaptionPipeProtocol.DecodeTimedWindowRequest(frame.Payload);
                        if (workQueue.EnqueueTimedWindow(timedReq))
                        {
                            workSignal.Release();
                        }

                        break;
                    }

                    case CaptionPipeMessageType.Shutdown:
                    {
                        shutdownCts.Cancel();
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown pulito
        }
        catch (IOException)
        {
            // Pipe disconnessa dal processo padre
        }
        finally
        {
            try
            {
                shutdownCts.Cancel();
            }
            catch
            {
                // Ignora
            }

            // Attendi in modo pulito che il loop ProcessAsync esca prima di rilasciare i WhisperProcessor
            try
            {
                await inferenceTask.WaitAsync(ShutdownInferenceDrainTimeout).ConfigureAwait(false);
            }
            catch
            {
                // Eventuale sincronizzazione residua è gestita da await processor.DisposeAsync()
            }
        }

        return timedProcessor;
    }

    private static async Task ProcessAudioChunkAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperProcessor processor,
        CaptionPipeAudioChunk chunk,
        long droppedChunksSnapshot,
        CancellationToken ct)
    {
        var textBuilder = new StringBuilder();
        string? detectedLanguage = null;
        float confidenceSum = 0.0f;
        int confidenceCount = 0;

        long startTicks = Stopwatch.GetTimestamp();

        await foreach (SegmentData seg in processor.ProcessAsync(chunk.Samples, ct).ConfigureAwait(false))
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            string trimmed = (seg.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            // Scarta rumore / silenzio / segmenti a bassissima probabilità prima ancora di inviarli sulla pipe
            if (ShouldDiscardLowQualitySegment(seg))
            {
                continue;
            }

            if (textBuilder.Length > 0)
            {
                textBuilder.Append(' ');
            }

            textBuilder.Append(trimmed);

            if (!string.IsNullOrWhiteSpace(seg.Language))
            {
                detectedLanguage = seg.Language.Trim().ToLowerInvariant();
            }

            float noSpeechConf = Math.Clamp(1.0f - seg.NoSpeechProbability, 0.0f, 1.0f);
            float segConfidence = seg.Probability > 0.0f
                ? Math.Clamp((noSpeechConf + seg.Probability) * 0.5f, 0.0f, 1.0f)
                : noSpeechConf;
            confidenceSum += segConfidence;
            confidenceCount++;
        }

        if (ct.IsCancellationRequested)
        {
            return;
        }

        int inferenceMs = (int)Math.Round(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);

        if (textBuilder.Length == 0)
        {
            return;
        }

        float avgConfidence = confidenceCount > 0 ? confidenceSum / confidenceCount : 0.0f;
        var message = new CaptionPipeSegmentMessage(
            Text: textBuilder.ToString(),
            DetectedLanguage: detectedLanguage,
            IsFinal: chunk.IsFinal,
            Confidence: avgConfidence,
            TimestampUtc: DateTimeOffset.UtcNow,
            SequenceId: chunk.SequenceId,
            InferenceMs: inferenceMs,
            DroppedChunks: droppedChunksSnapshot);

        byte[] payload = CaptionPipeProtocol.EncodeSegment(message);
        await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.Segment, payload, ct).ConfigureAwait(false);
    }

    private static async Task ProcessTimedWindowAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperFactory factory,
        CaptionPipeInitRequest initReq,
        int resolvedThreads,
        Func<WhisperProcessor> getOrCreateTimedProcessor,
        CaptionPipeTimedWindowRequest request,
        CancellationToken ct)
    {
        _ = factory;
        _ = initReq;
        _ = resolvedThreads;

        long startTicks = Stopwatch.GetTimestamp();

        try
        {
            if (request.Samples.Length == 0)
            {
                byte[] emptyPayload = CaptionPipeProtocol.EncodeTimedWindowResult(
                    new CaptionPipeTimedWindowResult(request.RequestId, [], InferenceMs: 0, Error: null));
                await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.TimedWindowResult, emptyPayload, ct)
                    .ConfigureAwait(false);
                return;
            }

            WhisperProcessor timedProcessor = getOrCreateTimedProcessor();
            var entries = new List<CaptionPipeTimedEntry>();
            long baseOffsetMs = Math.Max(0L, request.WindowOffsetMs);

            await foreach (SegmentData seg in timedProcessor.ProcessAsync(request.Samples, ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                string trimmed = (seg.Text ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed) || ShouldDiscardLowQualitySegment(seg))
                {
                    continue;
                }

                long relStartMs = Math.Max(0L, (long)Math.Round(seg.Start.TotalMilliseconds));
                long relEndMs = Math.Max(relStartMs, (long)Math.Round(seg.End.TotalMilliseconds));
                long shiftedStartMs = baseOffsetMs + relStartMs;
                long shiftedEndMs = baseOffsetMs + (relEndMs > relStartMs
                    ? relEndMs
                    : relStartMs + FallbackMinTimedSegmentDurationMs);

                entries.Add(new CaptionPipeTimedEntry(shiftedStartMs, shiftedEndMs, trimmed));
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            int inferenceMs = (int)Math.Round(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);
            var result = new CaptionPipeTimedWindowResult(
                RequestId: request.RequestId,
                Entries: entries,
                InferenceMs: inferenceMs,
                Error: null);

            byte[] payload = CaptionPipeProtocol.EncodeTimedWindowResult(result);
            await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.TimedWindowResult, payload, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            int inferenceMs = (int)Math.Round(Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds);
            Console.Error.WriteLine($"TimedWindow request {request.RequestId} failed: {ex.Message}");
            var errResult = new CaptionPipeTimedWindowResult(
                RequestId: request.RequestId,
                Entries: [],
                InferenceMs: inferenceMs,
                Error: ex.Message);

            byte[] payload = CaptionPipeProtocol.EncodeTimedWindowResult(errResult);
            await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.TimedWindowResult, payload, ct)
                .ConfigureAwait(false);
        }
    }

    private static bool ShouldDiscardLowQualitySegment(SegmentData seg)
    {
        if (seg.NoSpeechProbability >= HardRejectNoSpeechProbability)
        {
            return true;
        }

        if (seg.Probability > 0.0f && seg.Probability < MinAcceptedTokenProbability)
        {
            return true;
        }

        if (seg.NoSpeechProbability >= 0.55f && seg.Probability > 0.0f && seg.Probability < 0.35f)
        {
            return true;
        }

        return false;
    }

    private static Task SendInitAckAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        CaptionPipeInitAck ack,
        CancellationToken ct)
    {
        byte[] payload = CaptionPipeProtocol.EncodeInitAck(ack);
        return SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.InitAck, payload, ct);
    }

    private static async Task SendErrorBestEffortAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        string code,
        string message,
        bool isFatal)
    {
        try
        {
            byte[] payload = CaptionPipeProtocol.EncodeError(new CaptionPipeErrorMessage(code, message, isFatal));
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.Error, payload, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Ignora errori secondari
        }
    }

    private static async Task SendFrameSafeAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        CaptionPipeMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        await writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (pipe.IsConnected)
            {
                await CaptionPipeProtocol.WriteFrameAsync(pipe, type, payload, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            writeGate.Release();
        }
    }

    private static async Task RunParentWatchdogAsync(int parentPid, CancellationTokenSource shutdownCts)
    {
        if (parentPid <= 0)
        {
            return;
        }

        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            while (!shutdownCts.IsCancellationRequested)
            {
                if (parent.HasExited)
                {
                    shutdownCts.Cancel();
                    return;
                }

                await Task.Delay(500, shutdownCts.Token).ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            // Processo padre già terminato prima dell'aggancio watchdog
            shutdownCts.Cancel();
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale
        }
        catch
        {
            // Evita crash del watchdog
        }
    }

    private static int ResolveCpuThreads(int configuredThreads)
    {
        if (configuredThreads <= 0)
        {
            return Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        }

        return Math.Clamp(configuredThreads, 1, 64);
    }

    private static string BuildGlossaryPrompt(IReadOnlyList<string> hints)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < hints.Count; i++)
        {
            string trimmed = (hints[i] ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(", ");
            }

            sb.Append(trimmed);
            if (sb.Length >= 400)
            {
                break;
            }
        }

        return sb.ToString();
    }

    private static void TrySetBelowNormalPriority()
    {
        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // Alcuni ambienti ristretti possono negare il cambio priorità
        }
    }

    private static bool TryParseArgs(string[] args, out string pipeName, out int parentPid)
    {
        pipeName = string.Empty;
        parentPid = 0;

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--pipe", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                pipeName = args[++i].Trim();
            }
            else if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                _ = int.TryParse(args[++i], out parentPid);
            }
        }

        return !string.IsNullOrWhiteSpace(pipeName) && parentPid > 0;
    }

    private readonly record struct WorkItem(
        CaptionPipeAudioChunk? LiveChunk,
        CaptionPipeTimedWindowRequest? TimedWindow);

    /// <summary>
    /// Coda a priorità rigorosa (Live &gt; PreRender) con coalescing live anti-ritardo crescente:
    /// 1) Live AudioChunk finali (FIFO max 2, drop del più vecchio con DroppedFinalChunks)
    /// 2) Live AudioChunk intermedio (al massimo 1 slot sempre sostituito dal più recente)
    /// 3) TimedWindowRequest (FIFO pre-render in background, servito SOLO quando non ci sono chunk live in coda).
    /// </summary>
    private sealed class PriorityWorkQueue
    {
        private readonly object _sync = new();
        private readonly Queue<CaptionPipeAudioChunk> _finals = new();
        private readonly Queue<CaptionPipeTimedWindowRequest> _timedWindows = new();
        private readonly int _maxPendingFinals;

        private CaptionPipeAudioChunk? _pendingInterim;
        private int _newestFinalSeqId;
        private long _droppedFinalChunks;

        public PriorityWorkQueue(int maxPendingFinals)
        {
            _maxPendingFinals = Math.Max(1, maxPendingFinals);
        }

        public long DroppedFinalChunks => Volatile.Read(ref _droppedFinalChunks);

        /// <summary>
        /// Accoda un chunk live. Restituisce true se il consumer deve essere svegliato.
        /// </summary>
        public bool EnqueueLiveChunk(CaptionPipeAudioChunk chunk)
        {
            lock (_sync)
            {
                bool wasEmpty = _finals.Count == 0 && _pendingInterim is null && _timedWindows.Count == 0;

                if (chunk.IsFinal)
                {
                    if (chunk.SequenceId > _newestFinalSeqId)
                    {
                        _newestFinalSeqId = chunk.SequenceId;
                    }

                    // Il finale sostituisce qualsiasi intermedio obsoleto dello stesso o precedente segmento
                    if (_pendingInterim is not null && _pendingInterim.SequenceId <= chunk.SequenceId)
                    {
                        _pendingInterim = null;
                    }

                    while (_finals.Count >= _maxPendingFinals)
                    {
                        _finals.Dequeue();
                        Interlocked.Increment(ref _droppedFinalChunks);
                    }

                    _finals.Enqueue(chunk);
                    return wasEmpty;
                }

                // Scarta intermedi obsoleti relativi a segmenti già chiusi da un finale
                if (chunk.SequenceId <= _newestFinalSeqId && _newestFinalSeqId > 0)
                {
                    return false;
                }

                // Sostituisce sempre il pending intermedio con il più recente (zero backlog di parziali)
                _pendingInterim = chunk;
                return wasEmpty;
            }
        }

        /// <summary>
        /// Accoda una finestra temporizzata per il pre-render video (priorità inferiore ai chunk live).
        /// </summary>
        public bool EnqueueTimedWindow(CaptionPipeTimedWindowRequest request)
        {
            lock (_sync)
            {
                bool wasEmpty = _finals.Count == 0 && _pendingInterim is null && _timedWindows.Count == 0;
                _timedWindows.Enqueue(request);
                return wasEmpty;
            }
        }

        public bool TryDequeue(out WorkItem item)
        {
            lock (_sync)
            {
                // Priorità 1: Live Finali
                if (_finals.Count > 0)
                {
                    item = new WorkItem(_finals.Dequeue(), null);
                    return true;
                }

                // Priorità 2: Live Intermedio
                if (_pendingInterim is not null)
                {
                    item = new WorkItem(_pendingInterim, null);
                    _pendingInterim = null;
                    return true;
                }

                // Priorità 3: TimedWindow Pre-Render (solo quando la coda live è vuota)
                if (_timedWindows.Count > 0)
                {
                    item = new WorkItem(null, _timedWindows.Dequeue());
                    return true;
                }

                item = default;
                return false;
            }
        }
    }
}
