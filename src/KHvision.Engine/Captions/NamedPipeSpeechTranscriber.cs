using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using KHvision.Captions.Protocol;
using KHvision.Core.Captions;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Captions;

/// <summary>
/// Contratto opzionale per il trascrittore in grado di elaborare finestre audio temporizzate
/// (look-ahead pre-render sullo stesso worker isolato con priorità inferiore ai chunk live).
/// </summary>
public interface ITimedWindowSpeechTranscriber
{
    Task<IReadOnlyList<TimedCaptionEntry>> TranscribeTimedWindowAsync(
        ReadOnlyMemory<float> samples16kMono,
        TimeSpan windowOffset,
        CancellationToken ct = default);
}

/// <summary>
/// Estensione opzionale di ISpeechTranscriber che trasporta i metadati VAD (IsFinal + SequenceId)
/// sul protocollo binario del worker isolato.
/// </summary>
public interface ISegmentedSpeechTranscriber : ISpeechTranscriber
{
    int LastInferenceMs => 0;
    long DroppedWorkerChunks => 0;
    string ActiveBackend => string.Empty;

    ValueTask PushAudioChunkAsync(
        ReadOnlyMemory<float> samples16kMono,
        bool isFinal,
        int sequenceId,
        CancellationToken ct = default);
}

/// <summary>
/// Client Named Pipe locale per KHvision.CaptionsWorker.exe.
/// Implementa ISpeechTranscriber isolando completamente Whisper.net in un processo separato:
/// - Lancio silente senza finestra console + draining asincrono di stdout/stderr nei log
/// - Heartbeat Ping/Pong ogni ~5s con timeout ~15s (attività aggiornata su Pong, Segment o inferenza attiva)
/// - Chiusura deterministica senza processi zombie.
/// </summary>
public sealed class NamedPipeSpeechTranscriber : ISegmentedSpeechTranscriber, ITimedWindowSpeechTranscriber
{
    public const string WorkerExecutableName = "KHvision.CaptionsWorker.exe";
    public const string WorkerSubdirectoryName = "captions-worker";

    private static readonly TimeSpan DefaultHeartbeatInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultHeartbeatTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultInitTimeout = TimeSpan.FromSeconds(30);

    private readonly CaptionModelManager _modelManager;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly string? _workerExecutableOverride;
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _heartbeatTimeout;

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<CaptionPipeTimedWindowResult>> _pendingTimedRequests = new();

    private NamedPipeServerStream? _pipe;
    private Process? _workerProcess;
    private CancellationTokenSource? _sessionCts;
    private Task? _readerTask;
    private Task? _heartbeatTask;
    private Task? _stderrDrainTask;
    private Task? _stdoutDrainTask;

    private long _lastActivityTicks;
    private int _inFlightChunks;
    private long _heartbeatNonce;
    private int _fallbackSequenceId;
    private int _nextTimedRequestId;
    private int _lastInferenceMs;
    private long _droppedWorkerChunks;
    private volatile string _activeBackend = string.Empty;
    private volatile CaptionPipelineStatus _status = CaptionPipelineStatus.Disabled;
    private volatile string? _lastError;
    private volatile bool _disposed;

    public NamedPipeSpeechTranscriber(
        CaptionModelManager modelManager,
        IAppLogger? logger = null,
        TimeProvider? timeProvider = null,
        string? workerExecutableOverride = null,
        TimeSpan? heartbeatInterval = null,
        TimeSpan? heartbeatTimeout = null)
    {
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        _logger = logger ?? NullAppLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _workerExecutableOverride = string.IsNullOrWhiteSpace(workerExecutableOverride)
            ? null
            : workerExecutableOverride.Trim();
        _heartbeatInterval = heartbeatInterval ?? DefaultHeartbeatInterval;
        _heartbeatTimeout = heartbeatTimeout ?? DefaultHeartbeatTimeout;
    }

    public CaptionPipelineStatus Status => _status;
    public string? LastError => _lastError;
    public string? WorkerRuntimeInfo { get; private set; }
    public string ActiveBackend => _activeBackend;
    public int LastInferenceMs => Volatile.Read(ref _lastInferenceMs);
    public long DroppedWorkerChunks => Volatile.Read(ref _droppedWorkerChunks);

    public event EventHandler<CaptionSegment>? SegmentReceived;
    public event EventHandler<CaptionPipelineStatus>? StatusChanged;

    public static string? ResolveWorkerExecutablePath(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return Path.GetFullPath(overridePath);
        }

        string subDirCandidate = Path.Combine(AppContext.BaseDirectory, WorkerSubdirectoryName, WorkerExecutableName);
        if (File.Exists(subDirCandidate))
        {
            return subDirCandidate;
        }

        string rootCandidate = Path.Combine(AppContext.BaseDirectory, WorkerExecutableName);
        if (File.Exists(rootCandidate))
        {
            return rootCandidate;
        }

        return null;
    }

    public async Task StartAsync(
        CaptionsSettings settings,
        IReadOnlyList<string>? glossaryHints,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            await StopInternalAsync().ConfigureAwait(false);

            CaptionsSettings normalized = settings.Clone().Normalize();
            string modelPath = _modelManager.GetModelPath(normalized.SelectedModelId);
            if (!_modelManager.IsModelInstalled(normalized.SelectedModelId))
            {
                _lastError = $"Caption model '{normalized.SelectedModelId}' is missing or invalid at '{modelPath}'.";
                SetStatus(CaptionPipelineStatus.ModelMissing);
                throw new FileNotFoundException(_lastError, modelPath);
            }

            string? workerPath = ResolveWorkerExecutablePath(_workerExecutableOverride);
            if (workerPath is null)
            {
                _lastError = $"Worker executable '{WorkerExecutableName}' not found in '{AppContext.BaseDirectory}'.";
                SetStatus(CaptionPipelineStatus.Faulted);
                throw new FileNotFoundException(_lastError, WorkerExecutableName);
            }

            _lastError = null;
            WorkerRuntimeInfo = null;
            _activeBackend = string.Empty;
        FailAllPendingTimedRequests(new IOException("CaptionsWorker session stopped."));
            SetStatus(CaptionPipelineStatus.Starting);

            string pipeName = CaptionPipeProtocol.CreatePipeName(Environment.ProcessId);
            var pipe = new NamedPipeServerStream(
                pipeName: pipeName,
                direction: PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                transmissionMode: PipeTransmissionMode.Byte,
                options: PipeOptions.Asynchronous);

            var startInfo = new ProcessStartInfo
            {
                FileName = workerPath,
                Arguments = $"--pipe \"{pipeName}\" --parent-pid {Environment.ProcessId}",
                WorkingDirectory = Path.GetDirectoryName(workerPath) ?? AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            Process? process = null;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException($"Failed to launch '{workerPath}'.");

                _pipe = pipe;
                _workerProcess = process;
                _sessionCts = new CancellationTokenSource();

                _stderrDrainTask = DrainProcessStreamAsync(process.StandardError, isError: true);
                _stdoutDrainTask = DrainProcessStreamAsync(process.StandardOutput, isError: false);

                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token))
                {
                    connectCts.CancelAfter(DefaultConnectTimeout);
                    await pipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
                }

                var initRequest = new CaptionPipeInitRequest(
                    ModelPath: modelPath,
                    SourceLanguage: normalized.SourceLanguage,
                    TranslateToEnglish: normalized.TranslateToEnglish,
                    CpuThreads: normalized.CpuThreads,
                    InferenceMode: normalized.InferenceMode.ToString(),
                    GlossaryHints: glossaryHints);

                byte[] initPayload = CaptionPipeProtocol.EncodeInit(initRequest);
                await SendFrameLockedAsync(pipe, CaptionPipeMessageType.Init, initPayload, ct).ConfigureAwait(false);

                CaptionPipeFrame? ackFrame;
                using (var initCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _sessionCts.Token))
                {
                    initCts.CancelAfter(DefaultInitTimeout);
                    ackFrame = await CaptionPipeProtocol.ReadFrameAsync(pipe, initCts.Token).ConfigureAwait(false);
                }

                if (ackFrame is null || ackFrame.Type != CaptionPipeMessageType.InitAck)
                {
                    throw new InvalidOperationException("CaptionsWorker closed connection before InitAck.");
                }

                CaptionPipeInitAck ack = CaptionPipeProtocol.DecodeInitAck(ackFrame.Payload);
                if (!ack.Ok)
                {
                    throw new InvalidOperationException(ack.Error ?? "CaptionsWorker initialization rejected.");
                }

                WorkerRuntimeInfo = ack.RuntimeInfo;
                _activeBackend = ResolveActiveBackendLabel(ack);
                TouchActivity();
                Interlocked.Exchange(ref _inFlightChunks, 0);
                Volatile.Write(ref _lastInferenceMs, 0);
                Volatile.Write(ref _droppedWorkerChunks, 0);

                CancellationToken sessionCt = _sessionCts.Token;
                _readerTask = Task.Run(() => ReadLoopAsync(pipe, sessionCt), CancellationToken.None);
                _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(pipe, process, sessionCt), CancellationToken.None);

                _logger.Info("Captions", $"CaptionsWorker started (PID={process.Id}): {WorkerRuntimeInfo ?? "OK"}");
                SetStatus(CaptionPipelineStatus.Running);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                _logger.Error("Captions", "Failed to start CaptionsWorker", ex);
                await StopInternalAsync().ConfigureAwait(false);
                SetStatus(CaptionPipelineStatus.Faulted);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            if (_status != CaptionPipelineStatus.Disabled)
            {
                SetStatus(CaptionPipelineStatus.Disabled);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default)
    {
        int seq = Interlocked.Increment(ref _fallbackSequenceId);
        return PushAudioChunkAsync(samples, isFinal: true, sequenceId: seq, ct);
    }

    public async ValueTask PushAudioChunkAsync(
        ReadOnlyMemory<float> samples16kMono,
        bool isFinal,
        int sequenceId,
        CancellationToken ct = default)
    {
        if (samples16kMono.IsEmpty || _disposed || _status != CaptionPipelineStatus.Running)
        {
            return;
        }

        NamedPipeServerStream? pipe = _pipe;
        if (pipe is null || !pipe.IsConnected)
        {
            return;
        }

        byte[] payload = CaptionPipeProtocol.EncodeAudioChunk(isFinal, sequenceId, samples16kMono.Span);

        try
        {
            Interlocked.Increment(ref _inFlightChunks);
            TouchActivity();
            await SendFrameLockedAsync(pipe, CaptionPipeMessageType.AudioChunk, payload, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            DecrementInFlight();
            throw;
        }
        catch (Exception ex)
        {
            DecrementInFlight();
            ReportSessionFault($"Failed sending audio chunk to CaptionsWorker: {ex.Message}");
        }
    }

    /// <summary>
    /// Invia una finestra audio (es. 10–12s) sullo stesso worker isolato tramite il comando TimedWindowRequest
    /// (priorità inferiore ai chunk live) e restituisce i segmenti temporizzati già traslati di <paramref name="windowOffset"/>.
    /// Protetto contro cancellazione del chiamante e disconnessione/arresto del worker.
    /// </summary>
    public async Task<IReadOnlyList<TimedCaptionEntry>> TranscribeTimedWindowAsync(
        ReadOnlyMemory<float> samples16kMono,
        TimeSpan windowOffset,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (samples16kMono.IsEmpty)
        {
            return [];
        }

        NamedPipeServerStream? pipe = _pipe;
        CancellationTokenSource? sessionCts = _sessionCts;
        if (_status != CaptionPipelineStatus.Running ||
            pipe is null ||
            !pipe.IsConnected ||
            sessionCts is null ||
            sessionCts.IsCancellationRequested)
        {
            throw new InvalidOperationException("CaptionsWorker is not running or pipe is disconnected.");
        }

        int requestId = Interlocked.Increment(ref _nextTimedRequestId);
        long windowOffsetMs = Math.Max(0L, (long)Math.Round(windowOffset.TotalMilliseconds));
        byte[] payload = CaptionPipeProtocol.EncodeTimedWindowRequest(requestId, windowOffsetMs, samples16kMono.Span);

        var tcs = new TaskCompletionSource<CaptionPipeTimedWindowResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        if (!_pendingTimedRequests.TryAdd(requestId, tcs))
        {
            throw new InvalidOperationException($"Duplicate TimedWindow request id {requestId}.");
        }

        using CancellationTokenRegistration callerCancelReg = ct.Register(
            static state =>
            {
                var (owner, reqId, token) = ((NamedPipeSpeechTranscriber, int, CancellationToken))state!;
                if (owner._pendingTimedRequests.TryRemove(reqId, out var pending))
                {
                    pending.TrySetCanceled(token);
                }
            },
            (this, requestId, ct));

        using CancellationTokenRegistration sessionCancelReg = sessionCts.Token.Register(
            static state =>
            {
                var (owner, reqId) = ((NamedPipeSpeechTranscriber, int))state!;
                if (owner._pendingTimedRequests.TryRemove(reqId, out var pending))
                {
                    pending.TrySetException(
                        new IOException("CaptionsWorker disconnected before completing timed window request."));
                }
            },
            (this, requestId));

        bool sent = false;
        try
        {
            using var linkedSendCts = CancellationTokenSource.CreateLinkedTokenSource(ct, sessionCts.Token);
            Interlocked.Increment(ref _inFlightChunks);
            TouchActivity();
            await SendFrameLockedAsync(pipe, CaptionPipeMessageType.TimedWindowRequest, payload, linkedSendCts.Token)
                .ConfigureAwait(false);
            sent = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (!sent)
            {
                DecrementInFlight();
            }

            _pendingTimedRequests.TryRemove(requestId, out _);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (!sent)
            {
                DecrementInFlight();
            }

            _pendingTimedRequests.TryRemove(requestId, out _);
            throw new IOException("CaptionsWorker stopped before timed window request could be sent.");
        }
        catch (Exception ex)
        {
            if (!sent)
            {
                DecrementInFlight();
            }

            _pendingTimedRequests.TryRemove(requestId, out _);
            ReportSessionFault($"Failed sending timed window request to CaptionsWorker: {ex.Message}");
            throw new IOException($"Failed sending timed window request to CaptionsWorker: {ex.Message}", ex);
        }

        CaptionPipeTimedWindowResult result = await tcs.Task.ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.Error))
        {
            throw new InvalidOperationException($"CaptionsWorker timed window transcription failed: {result.Error}");
        }

        if (result.Entries.Count == 0)
        {
            return [];
        }

        var entries = new List<TimedCaptionEntry>(result.Entries.Count);
        for (int i = 0; i < result.Entries.Count; i++)
        {
            CaptionPipeTimedEntry raw = result.Entries[i];
            string text = (raw.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            long startMs = Math.Max(0L, raw.StartMs);
            long endMs = raw.EndMs > startMs ? raw.EndMs : startMs + 500L;
            entries.Add(new TimedCaptionEntry(
                TimeSpan.FromMilliseconds(startMs),
                TimeSpan.FromMilliseconds(endMs),
                text));
        }

        return entries;
    }

    private async Task ReadLoopAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && pipe.IsConnected)
            {
                CaptionPipeFrame? frame = await CaptionPipeProtocol.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                if (frame is null)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        ReportSessionFault("CaptionsWorker pipe closed unexpectedly.");
                    }

                    return;
                }

                TouchActivity();

                switch (frame.Type)
                {
                    case CaptionPipeMessageType.Pong:
                        break;

                    case CaptionPipeMessageType.Segment:
                    {
                        DecrementInFlight();
                        CaptionPipeSegmentMessage msg = CaptionPipeProtocol.DecodeSegment(frame.Payload);
                        if (msg.InferenceMs >= 0)
                        {
                            Volatile.Write(ref _lastInferenceMs, msg.InferenceMs);
                        }

                        if (msg.DroppedChunks > 0)
                        {
                            Volatile.Write(ref _droppedWorkerChunks, msg.DroppedChunks);
                        }

                        Guid segmentId = CreateDeterministicSegmentGuid(msg.SequenceId);
                        var segment = new CaptionSegment(
                            Id: segmentId,
                            Text: msg.Text,
                            TranslatedText: null,
                            DetectedLanguage: msg.DetectedLanguage,
                            IsFinal: msg.IsFinal,
                            Confidence: msg.Confidence,
                            TimestampUtc: msg.TimestampUtc);

                        try
                        {
                            SegmentReceived?.Invoke(this, segment);
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn("Captions", $"Error in SegmentReceived listener: {ex.Message}");
                        }

                        break;
                    }

                    case CaptionPipeMessageType.TimedWindowResult:
                    {
                        DecrementInFlight();
                        CaptionPipeTimedWindowResult timedResult = CaptionPipeProtocol.DecodeTimedWindowResult(frame.Payload);
                        if (_pendingTimedRequests.TryRemove(timedResult.RequestId, out var pendingTcs))
                        {
                            pendingTcs.TrySetResult(timedResult);
                        }

                        break;
                    }

                    case CaptionPipeMessageType.Error:
                    {
                        DecrementInFlight();
                        CaptionPipeErrorMessage err = CaptionPipeProtocol.DecodeError(frame.Payload);
                        _logger.Warn("Captions", $"CaptionsWorker reported error [{err.Code}]: {err.Message}");
                        if (err.IsFatal)
                        {
                            ReportSessionFault($"CaptionsWorker fatal error [{err.Code}]: {err.Message}");
                            return;
                        }

                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stop richiesto
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                ReportSessionFault($"CaptionsWorker pipe read error: {ex.Message}");
            }
        }
    }

    private async Task HeartbeatLoopAsync(NamedPipeServerStream pipe, Process process, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_heartbeatInterval, _timeProvider, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (process.HasExited)
                {
                    ReportSessionFault($"CaptionsWorker process exited unexpectedly (code {process.ExitCode}).");
                    return;
                }

                long nonce = Interlocked.Increment(ref _heartbeatNonce);
                byte[] payload = CaptionPipeProtocol.EncodeHeartbeat(nonce);
                await SendFrameLockedAsync(pipe, CaptionPipeMessageType.Ping, payload, ct).ConfigureAwait(false);

                // Durante inferenza CPU lunga il worker risponde comunque ai Ping sul reader loop,
                // ma aggiorniamo anche un margine di tolleranza extra se ci sono chunk in elaborazione.
                TimeSpan effectiveTimeout = Volatile.Read(ref _inFlightChunks) > 0
                    ? _heartbeatTimeout + _heartbeatInterval
                    : _heartbeatTimeout;

                long lastTicks = Volatile.Read(ref _lastActivityTicks);
                TimeSpan elapsed = _timeProvider.GetElapsedTime(lastTicks);
                if (elapsed > effectiveTimeout)
                {
                    ReportSessionFault($"CaptionsWorker heartbeat timeout ({elapsed.TotalSeconds:0.0}s without response).");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stop richiesto
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
            {
                ReportSessionFault($"CaptionsWorker heartbeat error: {ex.Message}");
            }
        }
    }

    private void ReportSessionFault(string reason)
    {
        _lastError = reason;
        _logger.Warn("Captions", reason);

        FailAllPendingTimedRequests(new IOException(reason));

        try
        {
            _sessionCts?.Cancel();
        }
        catch
        {
            // Ignora
        }

        SetStatus(CaptionPipelineStatus.Faulted);
    }

    private void FailAllPendingTimedRequests(Exception exception)
    {
        foreach (int requestId in _pendingTimedRequests.Keys)
        {
            if (_pendingTimedRequests.TryRemove(requestId, out var pending))
            {
                pending.TrySetException(exception);
            }
        }
    }

    private async Task StopInternalAsync()
    {
        CancellationTokenSource? cts = _sessionCts;
        NamedPipeServerStream? pipe = _pipe;
        Process? process = _workerProcess;
        Task? readerTask = _readerTask;
        Task? heartbeatTask = _heartbeatTask;
        Task? stderrTask = _stderrDrainTask;
        Task? stdoutTask = _stdoutDrainTask;

        _sessionCts = null;
        _pipe = null;
        _workerProcess = null;
        _readerTask = null;
        _heartbeatTask = null;
        _stderrDrainTask = null;
        _stdoutDrainTask = null;

        _activeBackend = string.Empty;
        FailAllPendingTimedRequests(new IOException("CaptionsWorker session stopped."));

        if (pipe is not null && pipe.IsConnected)
        {
            try
            {
                using var shutdownTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await SendFrameLockedAsync(pipe, CaptionPipeMessageType.Shutdown, ReadOnlyMemory<byte>.Empty, shutdownTimeout.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // Best-effort shutdown frame
            }
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
                // Ignora
            }
        }

        if (pipe is not null)
        {
            try
            {
                pipe.Dispose();
            }
            catch
            {
                // Ignora
            }
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    bool exited = process.WaitForExit(2500);
                    if (!exited && !process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        process.WaitForExit(500);
                    }
                }
            }
            catch
            {
                // Ignora errori cleanup processo già terminato
            }
            finally
            {
                process.Dispose();
            }
        }

        await AwaitQuietlyAsync(readerTask, 1000).ConfigureAwait(false);
        await AwaitQuietlyAsync(heartbeatTask, 1000).ConfigureAwait(false);
        await AwaitQuietlyAsync(stderrTask, 500).ConfigureAwait(false);
        await AwaitQuietlyAsync(stdoutTask, 500).ConfigureAwait(false);

        cts?.Dispose();
    }

    private async Task SendFrameLockedAsync(
        NamedPipeServerStream pipe,
        CaptionPipeMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await CaptionPipeProtocol.WriteFrameAsync(pipe, type, payload, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task DrainProcessStreamAsync(StreamReader reader, bool isError)
    {
        try
        {
            while (true)
            {
                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (isError)
                {
                    _logger.Warn("CaptionsWorker", line);
                }
                else
                {
                    _logger.Info("CaptionsWorker", line);
                }
            }
        }
        catch
        {
            // Chiusura normale dello stream alla fine del processo
        }
    }

    private void TouchActivity()
    {
        Volatile.Write(ref _lastActivityTicks, _timeProvider.GetTimestamp());
    }

    private void DecrementInFlight()
    {
        while (true)
        {
            int current = Volatile.Read(ref _inFlightChunks);
            if (current <= 0)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _inFlightChunks, current - 1, current) == current)
            {
                return;
            }
        }
    }

    private void SetStatus(CaptionPipelineStatus next)
    {
        if (_status == next)
        {
            return;
        }

        _status = next;
        try
        {
            StatusChanged?.Invoke(this, next);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in StatusChanged listener: {ex.Message}");
        }
    }

    private static string ResolveActiveBackendLabel(CaptionPipeInitAck ack)
    {
        if (!string.IsNullOrWhiteSpace(ack.ActiveBackend))
        {
            return ack.ActiveBackend.Trim();
        }

        if (!string.IsNullOrWhiteSpace(ack.RuntimeInfo) &&
            ack.RuntimeInfo.Contains("Vulkan", StringComparison.OrdinalIgnoreCase))
        {
            return "Vulkan";
        }

        return "CPU";
    }

    private static Guid CreateDeterministicSegmentGuid(int sequenceId)
    {
        if (sequenceId <= 0)
        {
            return Guid.NewGuid();
        }

        Span<byte> bytes = stackalloc byte[16];
        bytes.Clear();
        bytes[0] = 0x4B; // 'K'
        bytes[1] = 0x48; // 'H'
        bytes[2] = 0x56; // 'V'
        bytes[3] = 0x43; // 'C'
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.Slice(4, 4), sequenceId);
        return new Guid(bytes);
    }

    private static async Task AwaitQuietlyAsync(Task? task, int timeoutMs)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(false);
        }
        catch
        {
            // Ignora errori o timeout durante cleanup
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            _status = CaptionPipelineStatus.Disabled;
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
            _writeGate.Dispose();
        }
    }
}
