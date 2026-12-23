using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using KHvision.Captions.Protocol;
using Whisper.net;

namespace KHvision.CaptionsWorker;

/// <summary>
/// Processo worker isolato per trascrizione vocale offline CPU-first tramite Whisper.net.
/// Comunica con KHvision.Engine su Named Pipe locale, gira a priorità BelowNormal con thread limitati
/// per proteggere D3D11 e WASAPI, e include watchdog sul processo padre anti-zombie.
/// </summary>
internal static class Program
{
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
                        new CaptionPipeInitAck(false, $"Model file not found: '{initReq.ModelPath}'.", null),
                        ct).ConfigureAwait(false);
                    return 4;
                }

                var factoryOptions = new WhisperFactoryOptions
                {
                    // CPU-first rigoroso per non contendere VRAM/GPU a D3D11VideoCompositor
                    UseGpu = false
                };

                factory = WhisperFactory.FromPath(initReq.ModelPath, factoryOptions);
                WhisperProcessorBuilder builder = factory.CreateBuilder()
                    .WithThreads(resolvedThreads);

                string lang = string.IsNullOrWhiteSpace(initReq.SourceLanguage)
                    ? "auto"
                    : initReq.SourceLanguage.Trim().ToLowerInvariant();

                if (string.Equals(lang, "auto", StringComparison.Ordinal))
                {
                    builder.WithLanguageDetection();
                }
                else
                {
                    builder.WithLanguage(lang);
                }

                if (initReq.TranslateToEnglish)
                {
                    builder.WithTranslate();
                }

                if (initReq.GlossaryHints is { Count: > 0 })
                {
                    string prompt = BuildGlossaryPrompt(initReq.GlossaryHints);
                    if (!string.IsNullOrEmpty(prompt))
                    {
                        builder.WithPrompt(prompt);
                    }
                }

                processor = builder.Build();

                string runtimeInfo = $"Whisper.net CPU (threads={resolvedThreads}, lang={lang}, translate={initReq.TranslateToEnglish})";
                await SendInitAckAsync(
                    pipe,
                    writeGate,
                    new CaptionPipeInitAck(true, null, runtimeInfo),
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
                        new CaptionPipeInitAck(false, ex.Message, null),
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
                processor?.Dispose();
                factory?.Dispose();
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

    private static async Task RunWorkerSessionAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperProcessor processor,
        CancellationTokenSource shutdownCts)
    {
        CancellationToken ct = shutdownCts.Token;
        var audioQueue = new ConcurrentQueue<CaptionPipeAudioChunk>();
        using var audioSignal = new SemaphoreSlim(0);

        Task inferenceTask = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await audioSignal.WaitAsync(ct).ConfigureAwait(false);

                    // Coalesce chunk intermedi obsoleti se la CPU è indietro, preservando sempre i chunk IsFinal
                    CaptionPipeAudioChunk? nextChunk = DequeueNextRelevantChunk(audioQueue);
                    if (nextChunk is null || nextChunk.Samples.Length == 0)
                    {
                        continue;
                    }

                    await ProcessAudioChunkAsync(pipe, writeGate, processor, nextChunk, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Shutdown pulito
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Whisper inference error: {ex.Message}");
                await SendErrorBestEffortAsync(pipe, writeGate, "INFERENCE_ERROR", ex.Message, isFatal: true)
                    .ConfigureAwait(false);
                shutdownCts.Cancel();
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
                        audioQueue.Enqueue(chunk);
                        audioSignal.Release();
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
            shutdownCts.Cancel();
            try
            {
                await inferenceTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Ignora timeout inferenza in uscita
            }
        }
    }

    private static CaptionPipeAudioChunk? DequeueNextRelevantChunk(ConcurrentQueue<CaptionPipeAudioChunk> queue)
    {
        if (!queue.TryDequeue(out CaptionPipeAudioChunk? current))
        {
            return null;
        }

        // Se ci sono più chunk non-finali in coda, salta direttamente al più recente per mantenere latenza bassa
        while (!current.IsFinal && queue.TryPeek(out CaptionPipeAudioChunk? peek) && !peek.IsFinal)
        {
            if (queue.TryDequeue(out CaptionPipeAudioChunk? newer))
            {
                current = newer;
            }
            else
            {
                break;
            }
        }

        return current;
    }

    private static async Task ProcessAudioChunkAsync(
        NamedPipeClientStream pipe,
        SemaphoreSlim writeGate,
        WhisperProcessor processor,
        CaptionPipeAudioChunk chunk,
        CancellationToken ct)
    {
        var textBuilder = new StringBuilder();
        string? detectedLanguage = null;
        float confidenceSum = 0.0f;
        int confidenceCount = 0;

        await foreach (SegmentData seg in processor.ProcessAsync(chunk.Samples, ct).ConfigureAwait(false))
        {
            string trimmed = (seg.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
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

            float segConfidence = Math.Clamp(1.0f - seg.NoSpeechProbability, 0.0f, 1.0f);
            confidenceSum += segConfidence;
            confidenceCount++;
        }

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
            SequenceId: chunk.SequenceId);

        byte[] payload = CaptionPipeProtocol.EncodeSegment(message);
        await SendFrameSafeAsync(pipe, writeGate, CaptionPipeMessageType.Segment, payload, ct).ConfigureAwait(false);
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
                    Console.Error.WriteLine($"Parent process {parentPid} exited. Stopping CaptionsWorker.");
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
}
