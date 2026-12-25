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
/// Profilo Broadcast Tuning (Step 8C.2):
/// - Selezione backend via RuntimeOptions.RuntimeLibraryOrder (Vulkan -> Cpu -> CpuNoAvx oppure Cpu -> CpuNoAvx)
/// - Beam Search (BeamSize=2) su GPU Vulkan veloce per migliore accuratezza/punteggiatura italiana; Greedy (BestOf=1) su CPU
/// - Temperature=0, TemperatureInc=0 (zero multi-pass allucinatorio), NoSingleSegment per punteggiatura naturale su chunk > 2s
/// - SuppressBlank attivo di default, NoSpeechThreshold=0.60, LogProbThreshold=-1.0 + filtro probabilità pre-pipe
/// - NoContext + CarryInitialPrompt sul glossario (in Whisper.net 1.9.6 WhisperProcessor non espone update prompt in-place senza ricostruire whisper_state)
/// - Coalescing rigoroso (1 solo intermedio pending; max 2 finali arretrati con DroppedChunks)
/// - Shutdown pulito asincrono tramite await processor.DisposeAsync() dopo attesa task inferenza (zero "Cannot dispose while processing")
/// - Watchdog parent-PID anti-zombie + priorità BelowNormal per proteggere D3D11 e WASAPI.
/// </summary>
internal static class Program
{
    private const float BroadcastNoSpeechThreshold = 0.60f;
    private const float BroadcastLogProbThreshold = -1.0f;
    private const float HardRejectNoSpeechProbability = 0.65f;
    private const float MinAcceptedTokenProbability = 0.22f;
    private const int MaxPendingFinalChunks = 2;
    private const int VulkanBeamSize = 2;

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
            WhisperProcessor? processor = null;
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
                (factory, bool usingVulkanGpu, string activeBackend, string loadedLibraryName, string? fallbackReason) =
                    CreateFactoryWithFallback(initReq.ModelPath, preferVulkanGpu);

                WhisperProcessorBuilder builder = factory.CreateBuilder()
                    .WithThreads(resolvedThreads)
                    .WithTemperature(0.0f)
                    .WithTemperatureInc(0.0f)
                    .WithPrintTimestamps(false)
                    .WithNoContext()
                    .WithNoSpeechThreshold(BroadcastNoSpeechThreshold)
                    .WithLogProbThreshold(BroadcastLogProbThreshold)
                    .WithProbabilities();

                // Su GPU Vulkan veloce abilita BeamSize=2 per migliore punteggiatura e morfologia italiana;
                // su CPU usa Greedy BestOf=1 per contenere la latenza. Evitiamo WithSingleSegment() per non
                // compromettere la punteggiatura naturale su segmenti > 2.0s.
                string samplingLabel;
                if (usingVulkanGpu)
                {
                    builder.WithBeamSearchSamplingStrategy(b => b.WithBeamSize(VulkanBeamSize));
                    samplingLabel = $"beam={VulkanBeamSize}";
                }
                else
                {
                    builder.WithGreedySamplingStrategy(g => g.WithBestOf(1));
                    samplingLabel = "greedy=1";
                }

                string lang = string.IsNullOrWhiteSpace(initReq.SourceLanguage)
                    ? "auto"
                    : initReq.SourceLanguage.Trim().ToLowerInvariant();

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

                processor = builder.Build();

                string fallbackSuffix = string.IsNullOrWhiteSpace(fallbackReason)
                    ? string.Empty
                    : $", fallback={fallbackReason}";
                string requestedMode = preferVulkanGpu ? "AutoGpuFallbackCpu" : "CpuOnly";
                string runtimeInfo =
                    $"Whisper.net {activeBackend} (loaded={loadedLibraryName}, mode={requestedMode}, threads={resolvedThreads}, lang={lang}, translate={initReq.TranslateToEnglish}, {samplingLabel}, temp=0, singleSeg=false{fallbackSuffix})";

                await SendInitAckAsync(
                    pipe,
                    writeGate,
                    new CaptionPipeInitAck(true, null, runtimeInfo, activeBackend),
                    ct).ConfigureAwait(false);

                await RunWorkerSessionAsync(pipe, writeGate, processor, shutdownCts).ConfigureAwait(false);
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
                bool processorDisposedCleanly = await DisposeProcessorSafelyAsync(processor).ConfigureAwait(false);
                if (processorDisposedCleanly && factory is not null)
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

    private static bool ShouldPreferVulkanGpu(string? inferenceMode)
    {
        if (string.IsNullOrWhiteSpace(inferenceMode))
        {
            return true;
        }

        return string.Equals(inferenceMode.Trim(), "AutoGpuFallbackCpu", StringComparison.OrdinalIgnoreCase);
    }

    private static (WhisperFactory Factory, bool UsingVulkanGpu, string ActiveBackend, string LoadedLibraryName, string? FallbackReason)
        CreateFactoryWithFallback(string modelPath, bool preferVulkanGpu)
    {
        if (!preferVulkanGpu)
        {
            RuntimeOptions.RuntimeLibraryOrder =
            [
                RuntimeLibrary.Cpu,
                RuntimeLibrary.CpuNoAvx
            ];

            var cpuOptions = new WhisperFactoryOptions
            {
                UseGpu = false,
                UseDtwTimeStamps = false
            };

            WhisperFactory cpuFactory = WhisperFactory.FromPath(modelPath, cpuOptions);
            string cpuLoaded = RuntimeOptions.LoadedLibrary?.ToString() ?? RuntimeLibrary.Cpu.ToString();
            return (cpuFactory, false, "CPU", cpuLoaded, null);
        }

        // Modalità AutoGpuFallbackCpu: privilegia Vulkan e ricade su CPU in modo trasparente
        RuntimeOptions.RuntimeLibraryOrder =
        [
            RuntimeLibrary.Vulkan,
            RuntimeLibrary.Cpu,
            RuntimeLibrary.CpuNoAvx
        ];

        try
        {
            var gpuOptions = new WhisperFactoryOptions
            {
                UseGpu = true,
                UseDtwTimeStamps = false
            };

            WhisperFactory gpuFactory = WhisperFactory.FromPath(modelPath, gpuOptions);
            RuntimeLibrary? loaded = RuntimeOptions.LoadedLibrary;
            bool isVulkan = loaded == RuntimeLibrary.Vulkan;
            string loadedName = loaded?.ToString() ?? "Unknown";

            if (isVulkan)
            {
                return (gpuFactory, true, "Vulkan", loadedName, null);
            }

            // Il loader di Whisper.net ha già fatto fallback pulito su CPU (es. driver Vulkan assente)
            return (gpuFactory, false, "CPU", loadedName, "loader-cpu");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Vulkan GPU initialization failed, falling back to CPU: {ex.Message}");

            RuntimeOptions.RuntimeLibraryOrder =
            [
                RuntimeLibrary.Cpu,
                RuntimeLibrary.CpuNoAvx
            ];

            var fallbackOptions = new WhisperFactoryOptions
            {
                UseGpu = false,
                UseDtwTimeStamps = false
            };

            WhisperFactory fallbackFactory = WhisperFactory.FromPath(modelPath, fallbackOptions);
            string loadedName = RuntimeOptions.LoadedLibrary?.ToString() ?? RuntimeLibrary.Cpu.ToString();
            return (fallbackFactory, false, "CPU", loadedName, "vulkan-init-error");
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

    private static async Task RunWorkerSessionAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperProcessor processor,
        CancellationTokenSource shutdownCts)
    {
        CancellationToken ct = shutdownCts.Token;
        var chunkQueue = new CoalescingChunkQueue(MaxPendingFinalChunks);
        using var audioSignal = new SemaphoreSlim(0);

        Task inferenceTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await audioSignal.WaitAsync(ct).ConfigureAwait(false);

                    while (!ct.IsCancellationRequested && chunkQueue.TryDequeue(out CaptionPipeAudioChunk? nextChunk))
                    {
                        if (nextChunk is null || nextChunk.Samples.Length == 0)
                        {
                            continue;
                        }

                        await ProcessAudioChunkAsync(
                            pipe,
                            writeGate,
                            processor,
                            nextChunk,
                            chunkQueue.DroppedFinalChunks,
                            ct).ConfigureAwait(false);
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
                        if (chunkQueue.Enqueue(chunk))
                        {
                            audioSignal.Release();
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

            // Attendi in modo pulito che il loop ProcessAsync esca prima di rilasciare WhisperProcessor
            try
            {
                await inferenceTask.WaitAsync(ShutdownInferenceDrainTimeout).ConfigureAwait(false);
            }
            catch
            {
                // Eventuale sincronizzazione residua è gestita da await processor.DisposeAsync()
            }
        }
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

    /// <summary>
    /// Coda di coalescing rigorosa anti-ritardo crescente:
    /// - Al massimo 1 chunk intermedio pending (ogni nuovo intermedio sostituisce sempre il precedente).
    /// - I chunk IsFinal=true hanno priorità FIFO fino a maxPendingFinals (default 2); se la CPU è
    ///   satura e arrivano altri finali, droppa il più vecchio e incrementa DroppedFinalChunks.
    /// </summary>
    private sealed class CoalescingChunkQueue
    {
        private readonly object _sync = new();
        private readonly Queue<CaptionPipeAudioChunk> _finals = new();
        private readonly int _maxPendingFinals;

        private CaptionPipeAudioChunk? _pendingInterim;
        private int _newestFinalSeqId;
        private long _droppedFinalChunks;

        public CoalescingChunkQueue(int maxPendingFinals)
        {
            _maxPendingFinals = Math.Max(1, maxPendingFinals);
        }

        public long DroppedFinalChunks => Volatile.Read(ref _droppedFinalChunks);

        /// <summary>
        /// Inserisce un chunk nella coda. Restituisce true se il consumer deve essere svegliato.
        /// </summary>
        public bool Enqueue(CaptionPipeAudioChunk chunk)
        {
            lock (_sync)
            {
                bool wasEmpty = _finals.Count == 0 && _pendingInterim is null;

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

        public bool TryDequeue(out CaptionPipeAudioChunk? chunk)
        {
            lock (_sync)
            {
                if (_finals.Count > 0)
                {
                    chunk = _finals.Dequeue();
                    return true;
                }

                if (_pendingInterim is not null)
                {
                    chunk = _pendingInterim;
                    _pendingInterim = null;
                    return true;
                }

                chunk = null;
                return false;
            }
        }
    }
}
