using System.Collections.Concurrent;
using System.Diagnostics;
using KHvision.Core.Captions;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Captions;

/// <summary>
/// Coordinatore look-ahead resource-safe per sottotitoli video (Step 8C.4):
/// - Si attiva ESCLUSIVAMENTE sui 3 slot attivi (PGM &gt; PVW &gt; STANDBY), mai sul resto del Deck.
/// - Mantiene una cache LRU in RAM strettamente limitata a max 3 tracce (i soli slot attivi).
/// - Risoluzione a priorità zero-CPU:
///   1) Sidecar .srt affiancato (0% CPU/GPU, funziona anche a worker spento)
///   2) Cache disco .srt valida per (file, modello, lingua, translate) (0% CPU/GPU, funziona anche a worker spento)
///   3) Look-Ahead incrementale a finestre 10–12 s (solo se il worker è Running e il video ha traccia audio)
///      con concorrenza fissa = 1 e cancellazione immediata via CancellationToken al cambio target.
/// - Nessun salvataggio parziale su disco in caso di cancellazione o errore; scrittura atomica al 100%.
/// </summary>
public sealed class VideoCaptionPreRenderCoordinator : IAsyncDisposable, IDisposable
{
    public const int MaxInMemoryTracks = 3;

    private readonly CaptionTrackDiskCache _diskCache;
    private readonly IVideoAudioWindowExtractor _audioExtractor;
    private readonly Func<ITimedWindowSpeechTranscriber?> _getActiveTranscriber;
    private readonly Func<CaptionsSettings> _getEffectiveSettings;
    private readonly IAppLogger _logger;

    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _jobExecutionLock = new(1, 1);

    private readonly ConcurrentDictionary<string, TrackSlot> _ramTracks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VideoCaptionStatusSnapshot> _statuses = new(StringComparer.Ordinal);
    private readonly HashSet<string> _failedKeys = new(StringComparer.Ordinal);

    private List<VideoCaptionTarget> _activeTargets = [];
    private bool _isWorkerRunning;
    private bool _disposed;

    private CancellationTokenSource? _activeJobCts;
    private string? _activeJobSourceId;
    private string? _activeJobConfigKey;
    private VideoCaptionTargetRole? _activeJobRole;
    private Task? _schedulerTask;
    private bool _schedulerRunning;
    private bool _schedulerRescanRequested;

    private volatile VideoCaptionStatusSnapshot? _activeJobSnapshot;

    public VideoCaptionPreRenderCoordinator(
        CaptionTrackDiskCache diskCache,
        IVideoAudioWindowExtractor audioExtractor,
        Func<ITimedWindowSpeechTranscriber?> getActiveTranscriber,
        Func<CaptionsSettings> getEffectiveSettings,
        IAppLogger? logger = null)
    {
        _diskCache = diskCache ?? throw new ArgumentNullException(nameof(diskCache));
        _audioExtractor = audioExtractor ?? throw new ArgumentNullException(nameof(audioExtractor));
        _getActiveTranscriber = getActiveTranscriber ?? throw new ArgumentNullException(nameof(getActiveTranscriber));
        _getEffectiveSettings = getEffectiveSettings ?? throw new ArgumentNullException(nameof(getEffectiveSettings));
        _logger = logger ?? NullAppLogger.Instance;
    }

    public int InMemoryTrackCount => _ramTracks.Count;

    public VideoCaptionStatusSnapshot? ActiveJobSnapshot => _activeJobSnapshot;

    public event EventHandler<VideoCaptionStatusSnapshot>? SourceStatusChanged;
    public event EventHandler? PendingWorkDetected;
    public event EventHandler? AllWorkCompleted;

    /// <summary>
    /// Restituisce true se almeno uno dei target attivi (PGM/PVW/STANDBY) richiede un pre-render look-ahead
    /// (privo di sidecar .srt e di cache disco valida, con traccia audio e non fallito).
    /// </summary>
    public bool HasPendingTargetsWithoutTrack()
    {
        CaptionsSettings settings = GetNormalizedSettings();
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            return SelectHighestPriorityPendingTargetLocked(settings) is not null;
        }
    }

    /// <summary>
    /// Restituisce true se c'è un job di pre-render attualmente in esecuzione o almeno un target attivo in attesa.
    /// </summary>
    public bool HasPendingPreRenderWork()
    {
        CaptionsSettings settings = GetNormalizedSettings();
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            return _schedulerRunning ||
                   _activeJobCts is not null ||
                   SelectHighestPriorityPendingTargetLocked(settings) is not null;
        }
    }

    /// <summary>
    /// Lettura O(1) lock-free della traccia temporizzata in RAM per la sorgente video indicata.
    /// </summary>
    public TimedCaptionTrack? TryGetTrack(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return null;
        }

        return _ramTracks.TryGetValue(sourceId, out TrackSlot slot) ? slot.Track : null;
    }

    /// <summary>
    /// Restituisce lo snapshot di stato corrente per una sorgente video.
    /// </summary>
    public VideoCaptionStatusSnapshot GetSourceStatus(string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return VideoCaptionStatusSnapshot.CreateEmpty(string.Empty);
        }

        return _statuses.TryGetValue(sourceId, out VideoCaptionStatusSnapshot? snap)
            ? snap
            : VideoCaptionStatusSnapshot.CreateEmpty(sourceId);
    }

    /// <summary>
    /// Controllo puramente filesystem (File.Exists / cache lookup, zero FFmpeg e zero worker)
    /// per verificare se una sorgente dispone già di sidecar .srt o di una traccia in cache disco.
    /// Non carica la traccia in RAM (rispettando il cap LRU di 3 tracce attive).
    /// </summary>
    public VideoCaptionStatusSnapshot TryResolveInstantStatus(
        string sourceId,
        string? mediaFilePath,
        string? displayName = null)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return VideoCaptionStatusSnapshot.CreateEmpty(string.Empty);
        }

        if (_statuses.TryGetValue(sourceId, out VideoCaptionStatusSnapshot? existing) &&
            existing.State is VideoCaptionPreRenderState.PreRendering or VideoCaptionPreRenderState.SidecarSrt or VideoCaptionPreRenderState.Ready)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(mediaFilePath))
        {
            return VideoCaptionStatusSnapshot.CreateEmpty(sourceId);
        }

        CaptionsSettings settings = GetNormalizedSettings();

        string? sidecarPath = CaptionTrackDiskCache.TryFindSidecarSrtPath(mediaFilePath, settings.SourceLanguage);
        if (sidecarPath is not null)
        {
            var snap = new VideoCaptionStatusSnapshot(
                SourceId: sourceId,
                State: VideoCaptionPreRenderState.SidecarSrt,
                SourceKind: TimedCaptionSourceKind.SidecarSrt,
                Progress01: 1.0,
                CoveredDuration: TimeSpan.Zero,
                TotalDuration: TimeSpan.Zero,
                EntryCount: 0,
                Language: ResolveEffectiveLanguage(settings, isSidecar: true),
                CacheOrSrtPath: sidecarPath,
                ErrorMessage: null,
                DisplayName: displayName);
            _statuses[sourceId] = snap;
            return snap;
        }

        string? cachePath = _diskCache.GetCacheFilePath(mediaFilePath, settings);
        if (cachePath is not null && File.Exists(cachePath))
        {
            var snap = new VideoCaptionStatusSnapshot(
                SourceId: sourceId,
                State: VideoCaptionPreRenderState.Ready,
                SourceKind: TimedCaptionSourceKind.PreRenderedCache,
                Progress01: 1.0,
                CoveredDuration: TimeSpan.Zero,
                TotalDuration: TimeSpan.Zero,
                EntryCount: 0,
                Language: ResolveEffectiveLanguage(settings, isSidecar: false),
                CacheOrSrtPath: cachePath,
                ErrorMessage: null,
                DisplayName: displayName);
            _statuses[sourceId] = snap;
            return snap;
        }

        return VideoCaptionStatusSnapshot.CreateEmpty(sourceId);
    }

    /// <summary>
    /// Unico punto di attivazione del coordinatore: aggiorna i 3 slot attivi (PGM &gt; PVW &gt; STANDBY),
    /// applica l'eviction LRU in RAM (max 3 tracce), risolve istantaneamente Sidecar .srt / Cache disco
    /// e schedula al massimo 1 job look-ahead cancellando immediatamente eventuali job non più prioritari.
    /// </summary>
    public void UpdateActiveTargets(
        VideoCaptionTarget? pgm,
        VideoCaptionTarget? pvw,
        VideoCaptionTarget? standby)
    {
        if (_disposed)
        {
            return;
        }

        CaptionsSettings settings = GetNormalizedSettings();
        List<VideoCaptionTarget> normalizedTargets = BuildOrderedUniqueTargets(pgm, pvw, standby);
        bool workerRunningSnapshot;
        lock (_stateLock)
        {
            workerRunningSnapshot = _isWorkerRunning;
        }

        if (normalizedTargets.Count > 0)
        {
            _logger.Info(
                "CaptionsPreRender",
                $"Active targets updated: PGM={FormatTargetForLog(pgm)}, PVW={FormatTargetForLog(pvw)}, STANDBY={FormatTargetForLog(standby)} (workerRunning={workerRunningSnapshot}).");
        }

        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < normalizedTargets.Count; i++)
        {
            activeIds.Add(normalizedTargets[i].SourceId);
        }

        var statusEventsToEmit = new List<VideoCaptionStatusSnapshot>();
        CancellationTokenSource? ctsToCancel = null;

        // 1. Eviction immediata dalla RAM per le sorgenti uscite da tutti e 3 gli slot (cap LRU <= 3)
        foreach (string cachedSourceId in _ramTracks.Keys)
        {
            if (!activeIds.Contains(cachedSourceId))
            {
                if (_ramTracks.TryRemove(cachedSourceId, out TrackSlot evicted) &&
                    !evicted.Track.IsComplete)
                {
                    // Se era un pre-render parziale interrotto all'uscita dallo slot, azzera il badge
                    var cleared = VideoCaptionStatusSnapshot.CreateEmpty(cachedSourceId);
                    _statuses[cachedSourceId] = cleared;
                    statusEventsToEmit.Add(cleared);
                }
            }
        }

        // 2. Risoluzione zero-CPU (Sidecar .srt -> Disk Cache) per i soli target attivi (max 3)
        for (int i = 0; i < normalizedTargets.Count; i++)
        {
            VideoCaptionTarget target = normalizedTargets[i];
            ResolveTargetWithoutCpu(target, settings, statusEventsToEmit);
        }

        // 3. Aggiorna target attivi, gestisce preemption/cancellazione immediata e risveglia lo scheduler (concorrenza = 1)
        bool notifyPendingWork = false;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _activeTargets = normalizedTargets;
            ctsToCancel = EvaluateJobPreemptionAndScheduleLocked(settings, out notifyPendingWork);
        }

        CancelQuietly(ctsToCancel);
        EmitStatusEvents(statusEventsToEmit);
        if (notifyPendingWork)
        {
            EmitPendingWorkDetected();
        }
    }

    /// <summary>
    /// Notifica al coordinatore l'avvio o l'arresto del worker Whisper.
    /// A worker spento: cancella eventuali pre-render in corso ma preserva le tracce Sidecar .srt e Ready già in RAM.
    /// A worker avviato: schedula automaticamente l'eventuale pre-render look-ahead per i target attivi.
    /// </summary>
    public void NotifyWorkerStateChanged(bool isWorkerRunning)
    {
        if (_disposed)
        {
            return;
        }

        CaptionsSettings settings = GetNormalizedSettings();
        CancellationTokenSource? ctsToCancel = null;
        bool notifyAllWorkCompleted = false;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _isWorkerRunning = isWorkerRunning;
            _logger.Info("CaptionsPreRender", $"Worker state changed: isRunning={isWorkerRunning}, activeTargets={_activeTargets.Count}.");
            if (!isWorkerRunning)
            {
                ctsToCancel = _activeJobCts;
            }
            else
            {
                ctsToCancel = EvaluateJobPreemptionAndScheduleLocked(settings, out _);
                if (!_schedulerRunning && SelectHighestPriorityPendingTargetLocked(settings) is null)
                {
                    notifyAllWorkCompleted = true;
                }
            }
        }

        CancelQuietly(ctsToCancel);
        if (notifyAllWorkCompleted)
        {
            EmitAllWorkCompleted();
        }
    }

    /// <summary>
    /// Notifica al coordinatore un cambio di configurazione (modello, lingua, translate, filtro allucinazioni):
    /// invalida le tracce non-sidecar incompatibili, ri-risolve la cache disco per gli slot attivi e ri-schedula.
    /// </summary>
    public void NotifyConfigurationChanged()
    {
        if (_disposed)
        {
            return;
        }

        CaptionsSettings settings = GetNormalizedSettings();
        List<VideoCaptionTarget> targetsCopy;
        CancellationTokenSource? ctsToCancel = null;
        var statusEventsToEmit = new List<VideoCaptionStatusSnapshot>();

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _failedKeys.Clear();
            targetsCopy = new List<VideoCaptionTarget>(_activeTargets);
            ctsToCancel = _activeJobCts;
        }

        CancelQuietly(ctsToCancel);

        // Invalida tutte le tracce in RAM non coerenti con la nuova configurazione
        foreach (KeyValuePair<string, TrackSlot> kvp in _ramTracks)
        {
            string sourceId = kvp.Key;
            TrackSlot slot = kvp.Value;
            string expectedKey = BuildConfigKey(slot.MediaFilePath, settings, slot.Track.SourceKind == TimedCaptionSourceKind.SidecarSrt);
            if (!string.Equals(slot.ConfigKey, expectedKey, StringComparison.Ordinal))
            {
                _ramTracks.TryRemove(sourceId, out _);
                var cleared = VideoCaptionStatusSnapshot.CreateEmpty(sourceId);
                _statuses[sourceId] = cleared;
                statusEventsToEmit.Add(cleared);
            }
        }

        // Invalida anche eventuali status Ready di sorgenti uscite dagli slot (potrebbero riferirsi a modello/lingua precedenti)
        var activeIds = new HashSet<string>(targetsCopy.Select(t => t.SourceId), StringComparer.Ordinal);
        foreach (KeyValuePair<string, VideoCaptionStatusSnapshot> kvp in _statuses)
        {
            if (!activeIds.Contains(kvp.Key) &&
                kvp.Value.State is VideoCaptionPreRenderState.Ready or VideoCaptionPreRenderState.PreRendering or VideoCaptionPreRenderState.Failed)
            {
                var cleared = VideoCaptionStatusSnapshot.CreateEmpty(kvp.Key);
                _statuses[kvp.Key] = cleared;
                statusEventsToEmit.Add(cleared);
            }
        }

        for (int i = 0; i < targetsCopy.Count; i++)
        {
            ResolveTargetWithoutCpu(targetsCopy[i], settings, statusEventsToEmit);
        }

        bool notifyPendingWork = false;
        lock (_stateLock)
        {
            if (!_disposed)
            {
                ctsToCancel = EvaluateJobPreemptionAndScheduleLocked(settings, out notifyPendingWork);
            }
        }

        CancelQuietly(ctsToCancel);
        EmitStatusEvents(statusEventsToEmit);
        if (notifyPendingWork)
        {
            EmitPendingWorkDetected();
        }
    }

    private void ResolveTargetWithoutCpu(
        VideoCaptionTarget target,
        CaptionsSettings settings,
        List<VideoCaptionStatusSnapshot> statusEventsToEmit)
    {
        string sidecarKey = BuildConfigKey(target.MediaFilePath, settings, isSidecar: true);
        string cacheKey = BuildConfigKey(target.MediaFilePath, settings, isSidecar: false);

        // Già presente e valido in RAM?
        if (_ramTracks.TryGetValue(target.SourceId, out TrackSlot existingSlot))
        {
            if (existingSlot.Track.SourceKind == TimedCaptionSourceKind.SidecarSrt &&
                string.Equals(existingSlot.ConfigKey, sidecarKey, StringComparison.Ordinal))
            {
                if (_statuses.TryGetValue(target.SourceId, out VideoCaptionStatusSnapshot? existingSnap) &&
                    existingSnap.ActiveRole != target.Role)
                {
                    UpdateStatusAndQueueEvent(existingSnap with { ActiveRole = target.Role, DisplayName = target.DisplayName }, statusEventsToEmit);
                }

                return;
            }

            if (existingSlot.Track.SourceKind != TimedCaptionSourceKind.SidecarSrt &&
                string.Equals(existingSlot.ConfigKey, cacheKey, StringComparison.Ordinal))
            {
                // Se è già completo (Ready) o è il pre-render attualmente in corso, lascialo intatto aggiornando eventuale ruolo
                if (existingSlot.Track.IsComplete ||
                    existingSlot.Track.SourceKind == TimedCaptionSourceKind.PreRenderingInProgress)
                {
                    if (_statuses.TryGetValue(target.SourceId, out VideoCaptionStatusSnapshot? existingSnap) &&
                        existingSnap.ActiveRole != target.Role)
                    {
                        UpdateStatusAndQueueEvent(existingSnap with { ActiveRole = target.Role, DisplayName = target.DisplayName }, statusEventsToEmit);
                    }

                    return;
                }
            }
            else
            {
                // Configurazione/file cambiato: rimuovi vecchia entry RAM prima di ri-risolvere
                _ramTracks.TryRemove(target.SourceId, out _);
            }
        }

        // Verifica esistenza file locale prima di sidecar/cache/extractor (evita errori silenziosi)
        if (!File.Exists(target.MediaFilePath))
        {
            _logger.Warn("CaptionsPreRender", $"Media file missing for '{target.DisplayName}' ({target.Role}): '{target.MediaFilePath}'.");
            var missingSnap = new VideoCaptionStatusSnapshot(
                SourceId: target.SourceId,
                State: VideoCaptionPreRenderState.Failed,
                SourceKind: TimedCaptionSourceKind.None,
                Progress01: 0.0,
                CoveredDuration: TimeSpan.Zero,
                TotalDuration: TimeSpan.Zero,
                EntryCount: 0,
                Language: ResolveEffectiveLanguage(settings, isSidecar: false),
                CacheOrSrtPath: null,
                ErrorMessage: "Media file not found",
                DisplayName: target.DisplayName,
                ActiveRole: target.Role);
            UpdateStatusAndQueueEvent(missingSnap, statusEventsToEmit);
            return;
        }

        // Step 1 — Sidecar .srt affiancato (priorità assoluta, 0% CPU/GPU, funziona anche a worker spento)
        TimedCaptionTrack? sidecarTrack = CaptionTrackDiskCache.TryLoadSidecarTrack(
            target.MediaFilePath,
            settings.SourceLanguage,
            out string? sidecarPath);

        if (sidecarTrack is not null)
        {
            _ramTracks[target.SourceId] = new TrackSlot(sidecarTrack, sidecarKey, target.MediaFilePath);
            _logger.Info(
                "CaptionsPreRender",
                $"SidecarSrt hit for '{target.DisplayName}' ({target.Role}): '{sidecarPath}' (entries={sidecarTrack.Count}).");
            var snap = new VideoCaptionStatusSnapshot(
                SourceId: target.SourceId,
                State: VideoCaptionPreRenderState.SidecarSrt,
                SourceKind: TimedCaptionSourceKind.SidecarSrt,
                Progress01: 1.0,
                CoveredDuration: sidecarTrack.CoveredUntil,
                TotalDuration: sidecarTrack.CoveredUntil,
                EntryCount: sidecarTrack.Count,
                Language: sidecarTrack.Language,
                CacheOrSrtPath: sidecarPath,
                ErrorMessage: null,
                DisplayName: target.DisplayName,
                ActiveRole: target.Role);
            UpdateStatusAndQueueEvent(snap, statusEventsToEmit);
            return;
        }

        // Step 2 — Cache disco .srt valida per (file, modello, lingua, translate) (0% CPU/GPU)
        TimedCaptionTrack? cachedTrack = _diskCache.TryLoadCachedTrack(
            target.MediaFilePath,
            settings,
            out string? cachePath);

        if (cachedTrack is not null)
        {
            _ramTracks[target.SourceId] = new TrackSlot(cachedTrack, cacheKey, target.MediaFilePath);
            _logger.Info(
                "CaptionsPreRender",
                $"DiskCacheHit for '{target.DisplayName}' ({target.Role}): '{cachePath}' (entries={cachedTrack.Count}).");
            var snap = new VideoCaptionStatusSnapshot(
                SourceId: target.SourceId,
                State: VideoCaptionPreRenderState.Ready,
                SourceKind: TimedCaptionSourceKind.PreRenderedCache,
                Progress01: 1.0,
                CoveredDuration: cachedTrack.CoveredUntil,
                TotalDuration: cachedTrack.CoveredUntil,
                EntryCount: cachedTrack.Count,
                Language: cachedTrack.Language,
                CacheOrSrtPath: cachePath,
                ErrorMessage: null,
                DisplayName: target.DisplayName,
                ActiveRole: target.Role);
            UpdateStatusAndQueueEvent(snap, statusEventsToEmit);
            return;
        }

        // Nessuna traccia pronta: assicura stato coerente (se in precedenza era Ready/Sidecar per un file diverso)
        if (_statuses.TryGetValue(target.SourceId, out VideoCaptionStatusSnapshot? prev) &&
            prev.State is not VideoCaptionPreRenderState.None and not VideoCaptionPreRenderState.PreRendering and not VideoCaptionPreRenderState.Failed)
        {
            var empty = VideoCaptionStatusSnapshot.CreateEmpty(target.SourceId);
            UpdateStatusAndQueueEvent(empty, statusEventsToEmit);
        }
    }

    private CancellationTokenSource? EvaluateJobPreemptionAndScheduleLocked(
        CaptionsSettings settings,
        out bool pendingWorkWhileWorkerStopped)
    {
        pendingWorkWhileWorkerStopped = false;
        if (_disposed)
        {
            return _activeJobCts;
        }

        VideoCaptionTarget? desired = SelectHighestPriorityPendingTargetLocked(settings);

        if (!_isWorkerRunning)
        {
            if (desired is not null)
            {
                pendingWorkWhileWorkerStopped = true;
                _logger.Info(
                    "CaptionsPreRender",
                    $"SkippedWorkerNotRunning for '{desired.DisplayName}' ({desired.Role}) — waiting for engine.");
            }

            return _activeJobCts;
        }

        // Nessun target richiede pre-render: cancella eventuale job attivo
        if (desired is null)
        {
            return _activeJobCts;
        }

        string desiredKey = BuildConfigKey(desired.MediaFilePath, settings, isSidecar: false);

        // Il job attualmente in esecuzione coincide già con il target a priorità massima
        if (_activeJobCts is not null &&
            !_activeJobCts.IsCancellationRequested &&
            string.Equals(_activeJobSourceId, desired.SourceId, StringComparison.Ordinal) &&
            string.Equals(_activeJobConfigKey, desiredKey, StringComparison.Ordinal))
        {
            // Se il video è passato ad es. da PVW a PGM, aggiorna il ruolo senza interrompere il pre-render
            if (_activeJobRole != desired.Role)
            {
                _activeJobRole = desired.Role;
                VideoCaptionStatusSnapshot? currentJobSnap = _activeJobSnapshot;
                if (currentJobSnap is not null &&
                    string.Equals(currentJobSnap.SourceId, desired.SourceId, StringComparison.Ordinal))
                {
                    _activeJobSnapshot = currentJobSnap with
                    {
                        ActiveRole = desired.Role,
                        DisplayName = desired.DisplayName
                    };
                }
            }

            return null;
        }

        // Preemption: cancella subito eventuale job precedente e risveglia il singolo scheduler loop
        CancellationTokenSource? toCancel = _activeJobCts;
        _schedulerRescanRequested = true;

        if (!_schedulerRunning)
        {
            _schedulerRunning = true;
            _schedulerTask = Task.Run(RunSchedulerLoopAsync, CancellationToken.None);
        }

        return toCancel;
    }

    private VideoCaptionTarget? SelectHighestPriorityPendingTargetLocked(CaptionsSettings settings)
    {
        // _activeTargets è già ordinato rigorosamente PGM > PVW > STANDBY
        for (int i = 0; i < _activeTargets.Count; i++)
        {
            VideoCaptionTarget candidate = _activeTargets[i];
            if (!candidate.HasAudio || string.IsNullOrWhiteSpace(candidate.MediaFilePath))
            {
                continue;
            }

            if (_ramTracks.TryGetValue(candidate.SourceId, out TrackSlot slot) && slot.Track.IsComplete)
            {
                continue;
            }

            string configKey = BuildConfigKey(candidate.MediaFilePath, settings, isSidecar: false);
            if (_failedKeys.Contains(configKey))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private async Task RunSchedulerLoopAsync()
    {
        bool emitAllWorkCompletedOnExit = false;
        await _jobExecutionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            while (true)
            {
                VideoCaptionTarget? targetToRun;
                CaptionsSettings settings;
                string configKey;
                CancellationTokenSource jobCts;

                lock (_stateLock)
                {
                    _schedulerRescanRequested = false;

                    if (_disposed || !_isWorkerRunning)
                    {
                        _activeJobCts = null;
                        _activeJobSourceId = null;
                        _activeJobConfigKey = null;
                        _activeJobRole = null;
                        _activeJobSnapshot = null;
                        _schedulerRunning = false;
                        return;
                    }

                    settings = GetNormalizedSettings();
                    targetToRun = SelectHighestPriorityPendingTargetLocked(settings);
                    if (targetToRun is null)
                    {
                        _activeJobCts = null;
                        _activeJobSourceId = null;
                        _activeJobConfigKey = null;
                        _activeJobRole = null;
                        _activeJobSnapshot = null;
                        _schedulerRunning = false;
                        emitAllWorkCompletedOnExit = true;
                        return;
                    }

                    configKey = BuildConfigKey(targetToRun.MediaFilePath, settings, isSidecar: false);
                    jobCts = new CancellationTokenSource();
                    _activeJobCts = jobCts;
                    _activeJobSourceId = targetToRun.SourceId;
                    _activeJobConfigKey = configKey;
                    _activeJobRole = targetToRun.Role;
                }

                try
                {
                    await ExecuteSinglePreRenderJobAsync(targetToRun, settings, configKey, jobCts.Token)
                        .ConfigureAwait(false);
                }
                finally
                {
                    lock (_stateLock)
                    {
                        if (ReferenceEquals(_activeJobCts, jobCts))
                        {
                            _activeJobCts = null;
                            _activeJobSourceId = null;
                            _activeJobConfigKey = null;
                            _activeJobRole = null;
                        }
                    }

                    _activeJobSnapshot = null;
                    jobCts.Dispose();
                }

                // Controlla se c'è un altro target attivo in coda (es. dopo PGM -> PVW -> STANDBY)
                lock (_stateLock)
                {
                    if (_disposed || !_isWorkerRunning)
                    {
                        _schedulerRunning = false;
                        return;
                    }

                    CaptionsSettings nextSettings = GetNormalizedSettings();
                    if (!_schedulerRescanRequested &&
                        SelectHighestPriorityPendingTargetLocked(nextSettings) is null)
                    {
                        _schedulerRunning = false;
                        emitAllWorkCompletedOnExit = true;
                        return;
                    }
                }
            }
        }
        finally
        {
            lock (_stateLock)
            {
                _schedulerRunning = false;
            }

            _jobExecutionLock.Release();

            if (emitAllWorkCompletedOnExit && !_disposed)
            {
                EmitAllWorkCompleted();
            }
        }
    }

    private async Task ExecuteSinglePreRenderJobAsync(
        VideoCaptionTarget target,
        CaptionsSettings settings,
        string configKey,
        CancellationToken ct)
    {
        // Ricontrolla cache/sidecar appena prima di toccare FFmpeg (es. se lo stesso file è appena stato salvato)
        var instantEvents = new List<VideoCaptionStatusSnapshot>();
        ResolveTargetWithoutCpu(target, settings, instantEvents);
        EmitStatusEvents(instantEvents);

        if (_ramTracks.TryGetValue(target.SourceId, out TrackSlot alreadyReady) && alreadyReady.Track.IsComplete)
        {
            return;
        }

        if (!File.Exists(target.MediaFilePath))
        {
            lock (_stateLock)
            {
                _failedKeys.Add(configKey);
            }

            return;
        }

        long jobStartTicks = Stopwatch.GetTimestamp();
        string? resolvedLang = ResolveEffectiveLanguage(settings, isSidecar: false);
        var track = new TimedCaptionTrack(
            sourceKind: TimedCaptionSourceKind.PreRenderingInProgress,
            language: resolvedLang,
            isComplete: false);

        _ramTracks[target.SourceId] = new TrackSlot(track, configKey, target.MediaFilePath);

        VideoCaptionTargetRole currentRole = GetCurrentRoleForSource(target.SourceId, target.Role);
        _logger.Info(
            "CaptionsPreRender",
            $"StartingLookAhead for '{target.DisplayName}' (role={currentRole}, model={settings.SelectedModelId}, lang={settings.SourceLanguage}, translate={settings.TranslateToEnglish}, path='{target.MediaFilePath}').");

        var initialSnap = new VideoCaptionStatusSnapshot(
            SourceId: target.SourceId,
            State: VideoCaptionPreRenderState.PreRendering,
            SourceKind: TimedCaptionSourceKind.PreRenderingInProgress,
            Progress01: 0.0,
            CoveredDuration: TimeSpan.Zero,
            TotalDuration: TimeSpan.Zero,
            EntryCount: 0,
            Language: resolvedLang,
            CacheOrSrtPath: null,
            ErrorMessage: null,
            DisplayName: target.DisplayName,
            ActiveRole: currentRole);

        PublishJobStatus(initialSnap, isActiveJob: true);

        var hallucinationFilter = new CaptionHallucinationFilter(settings.CustomHallucinationPhrases);
        TimeSpan observedTotalDuration = TimeSpan.Zero;
        bool receivedAnyWindow = false;
        int windowIndex = 0;

        try
        {
            await foreach (AudioWindowChunk chunk in _audioExtractor
                .ExtractWindowsAsync(target.MediaFilePath, ct)
                .ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                ITimedWindowSpeechTranscriber? transcriber = _getActiveTranscriber();
                if (transcriber is null)
                {
                    throw new OperationCanceledException("Speech transcriber stopped during pre-render.");
                }

                receivedAnyWindow = true;
                windowIndex++;

                long windowStartTicks = Stopwatch.GetTimestamp();
                IReadOnlyList<TimedCaptionEntry> rawEntries = await transcriber
                    .TranscribeTimedWindowAsync(chunk.Samples16kMono, chunk.Offset, ct)
                    .ConfigureAwait(false);
                int windowElapsedMs = (int)Math.Round(Stopwatch.GetElapsedTime(windowStartTicks).TotalMilliseconds);

                ct.ThrowIfCancellationRequested();

                List<TimedCaptionEntry>? filtered = null;
                if (rawEntries.Count > 0)
                {
                    filtered = new List<TimedCaptionEntry>(rawEntries.Count);
                    for (int i = 0; i < rawEntries.Count; i++)
                    {
                        TimedCaptionEntry raw = rawEntries[i];
                        CaptionFilterResult eval = hallucinationFilter.Evaluate(raw.Text);
                        if (eval.IsAccepted)
                        {
                            filtered.Add(raw with { Text = eval.CleanedText });
                        }
                    }
                }

                TimeSpan chunkDuration = TimeSpan.FromSeconds(
                    chunk.Samples16kMono.Length / (double)FfmpegAudioWindowExtractor.TargetSampleRate);
                TimeSpan coveredUntil = chunk.Offset + chunkDuration;
                if (chunk.TotalDuration > observedTotalDuration)
                {
                    observedTotalDuration = chunk.TotalDuration;
                }

                if (coveredUntil > observedTotalDuration)
                {
                    observedTotalDuration = coveredUntil;
                }

                track.AppendWindow(filtered, coveredUntil, markComplete: false);

                double progress = observedTotalDuration > TimeSpan.Zero
                    ? Math.Clamp(coveredUntil.TotalSeconds / observedTotalDuration.TotalSeconds, 0.0, 0.99)
                    : 0.0;

                _logger.Info(
                    "CaptionsPreRender",
                    $"Window #{windowIndex} done for '{target.DisplayName}' (offset={chunk.Offset:mm\\:ss}, progress={(int)Math.Round(progress * 100.0)}%, raw={rawEntries.Count}, accepted={filtered?.Count ?? 0}, totalEntries={track.Count}, elapsedMs={windowElapsedMs}).");

                currentRole = GetCurrentRoleForSource(target.SourceId, target.Role);
                var progressSnap = new VideoCaptionStatusSnapshot(
                    SourceId: target.SourceId,
                    State: VideoCaptionPreRenderState.PreRendering,
                    SourceKind: TimedCaptionSourceKind.PreRenderingInProgress,
                    Progress01: progress,
                    CoveredDuration: track.CoveredUntil,
                    TotalDuration: observedTotalDuration,
                    EntryCount: track.Count,
                    Language: resolvedLang,
                    CacheOrSrtPath: null,
                    ErrorMessage: null,
                    DisplayName: target.DisplayName,
                    ActiveRole: currentRole);

                PublishJobStatus(progressSnap, isActiveJob: true);
            }

            ct.ThrowIfCancellationRequested();

            if (!receivedAnyWindow)
            {
                // Il file non ha prodotto finestre audio decodificabili: segnala stato Failed esplicito
                // e marca la chiave per evitare loop ripetuti.
                RemoveTrackIfSame(target.SourceId, track);
                lock (_stateLock)
                {
                    _failedKeys.Add(configKey);
                }

                const string noAudioReason = "No decodable audio track";
                _logger.Warn(
                    "CaptionsPreRender",
                    $"Pre-render failed for '{target.DisplayName}': {noAudioReason} ('{target.MediaFilePath}').");

                currentRole = GetCurrentRoleForSource(target.SourceId, target.Role);
                var noAudioSnap = new VideoCaptionStatusSnapshot(
                    SourceId: target.SourceId,
                    State: VideoCaptionPreRenderState.Failed,
                    SourceKind: TimedCaptionSourceKind.None,
                    Progress01: 0.0,
                    CoveredDuration: TimeSpan.Zero,
                    TotalDuration: TimeSpan.Zero,
                    EntryCount: 0,
                    Language: resolvedLang,
                    CacheOrSrtPath: null,
                    ErrorMessage: noAudioReason,
                    DisplayName: target.DisplayName,
                    ActiveRole: IsSourceCurrentlyActive(target.SourceId) ? currentRole : null);

                PublishJobStatus(noAudioSnap, isActiveJob: false);
                return;
            }

            track.MarkComplete(observedTotalDuration, TimedCaptionSourceKind.PreRenderedCache);

            string? savedCachePath = null;
            try
            {
                savedCachePath = _diskCache.SaveTrackAtomic(target.MediaFilePath, settings, track.Entries);
            }
            catch (Exception ex)
            {
                _logger.Warn("CaptionsPreRender", $"Failed saving pre-rendered captions to disk cache for '{target.DisplayName}': {ex.Message}");
            }

            // Se durante il salvataggio il target è già uscito dai 3 slot attivi, rispetta l'LRU in RAM
            if (!IsSourceCurrentlyActive(target.SourceId))
            {
                RemoveTrackIfSame(target.SourceId, track);
            }

            int totalElapsedMs = (int)Math.Round(Stopwatch.GetElapsedTime(jobStartTicks).TotalMilliseconds);
            currentRole = GetCurrentRoleForSource(target.SourceId, target.Role);
            var readySnap = new VideoCaptionStatusSnapshot(
                SourceId: target.SourceId,
                State: VideoCaptionPreRenderState.Ready,
                SourceKind: TimedCaptionSourceKind.PreRenderedCache,
                Progress01: 1.0,
                CoveredDuration: track.CoveredUntil,
                TotalDuration: observedTotalDuration > TimeSpan.Zero ? observedTotalDuration : track.CoveredUntil,
                EntryCount: track.Count,
                Language: resolvedLang,
                CacheOrSrtPath: savedCachePath,
                ErrorMessage: null,
                DisplayName: target.DisplayName,
                ActiveRole: IsSourceCurrentlyActive(target.SourceId) ? currentRole : null);

            PublishJobStatus(readySnap, isActiveJob: false);
            _logger.Info(
                "CaptionsPreRender",
                $"Completed 100% for '{target.DisplayName}' (entries={track.Count}, duration={readySnap.TotalDuration:mm\\:ss}, elapsedMs={totalElapsedMs}).");
        }
        catch (OperationCanceledException)
        {
            // Cancellazione immediata: MAI salvare tracce parziali su disco; pulisci traccia incompleta in RAM
            RemoveTrackIfSame(target.SourceId, track);
            _logger.Info("CaptionsPreRender", $"Pre-render canceled for '{target.DisplayName}' (target changed or worker stopped).");

            if (_statuses.TryGetValue(target.SourceId, out VideoCaptionStatusSnapshot? curr) &&
                curr.State == VideoCaptionPreRenderState.PreRendering)
            {
                PublishJobStatus(VideoCaptionStatusSnapshot.CreateEmpty(target.SourceId), isActiveJob: false);
            }
            else
            {
                _activeJobSnapshot = null;
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested || !IsWorkerRunningSnapshot())
        {
            // Interruzione dovuta ad arresto/riavvio del worker durante chiamata pipe (es. IOException):
            // NON marcare Failed e NON aggiungere a _failedKeys, così alla ripartenza del worker riprende pulitamente.
            RemoveTrackIfSame(target.SourceId, track);
            _logger.Info("CaptionsPreRender", $"Pre-render interrupted by worker stop/restart for '{target.DisplayName}' ({ex.GetType().Name}).");

            if (_statuses.TryGetValue(target.SourceId, out VideoCaptionStatusSnapshot? curr) &&
                curr.State == VideoCaptionPreRenderState.PreRendering)
            {
                PublishJobStatus(VideoCaptionStatusSnapshot.CreateEmpty(target.SourceId), isActiveJob: false);
            }
            else
            {
                _activeJobSnapshot = null;
            }
        }
        catch (Exception ex)
        {
            // Errore non fatale: MAI salvare tracce parziali su disco, registra Failed per evitare retry loop
            RemoveTrackIfSame(target.SourceId, track);
            lock (_stateLock)
            {
                _failedKeys.Add(configKey);
            }

            _logger.Warn("CaptionsPreRender", $"Pre-render failed for '{target.DisplayName}': {ex.GetType().Name}: {ex.Message}");
            currentRole = GetCurrentRoleForSource(target.SourceId, target.Role);
            var failedSnap = new VideoCaptionStatusSnapshot(
                SourceId: target.SourceId,
                State: VideoCaptionPreRenderState.Failed,
                SourceKind: TimedCaptionSourceKind.None,
                Progress01: 0.0,
                CoveredDuration: TimeSpan.Zero,
                TotalDuration: observedTotalDuration,
                EntryCount: 0,
                Language: resolvedLang,
                CacheOrSrtPath: null,
                ErrorMessage: ex.Message,
                DisplayName: target.DisplayName,
                ActiveRole: IsSourceCurrentlyActive(target.SourceId) ? currentRole : null);

            PublishJobStatus(failedSnap, isActiveJob: false);
        }
    }

    private void PublishJobStatus(VideoCaptionStatusSnapshot snapshot, bool isActiveJob)
    {
        _statuses[snapshot.SourceId] = snapshot;
        _activeJobSnapshot = isActiveJob ? snapshot : null;
        EmitStatusEvent(snapshot);
    }

    private void UpdateStatusAndQueueEvent(
        VideoCaptionStatusSnapshot snapshot,
        List<VideoCaptionStatusSnapshot> queue)
    {
        if (!_statuses.TryGetValue(snapshot.SourceId, out VideoCaptionStatusSnapshot? existing) ||
            existing != snapshot)
        {
            _statuses[snapshot.SourceId] = snapshot;
            queue.Add(snapshot);
        }
    }

    private void EmitStatusEvents(List<VideoCaptionStatusSnapshot> snapshots)
    {
        for (int i = 0; i < snapshots.Count; i++)
        {
            EmitStatusEvent(snapshots[i]);
        }
    }

    private void EmitStatusEvent(VideoCaptionStatusSnapshot snapshot)
    {
        try
        {
            SourceStatusChanged?.Invoke(this, snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in SourceStatusChanged listener: {ex.Message}");
        }
    }

    private void EmitPendingWorkDetected()
    {
        try
        {
            PendingWorkDetected?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in PendingWorkDetected listener: {ex.Message}");
        }
    }

    private void EmitAllWorkCompleted()
    {
        try
        {
            AllWorkCompleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in AllWorkCompleted listener: {ex.Message}");
        }
    }

    private bool IsWorkerRunningSnapshot()
    {
        lock (_stateLock)
        {
            return _isWorkerRunning;
        }
    }

    private bool IsSourceCurrentlyActive(string sourceId)
    {
        lock (_stateLock)
        {
            for (int i = 0; i < _activeTargets.Count; i++)
            {
                if (string.Equals(_activeTargets[i].SourceId, sourceId, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private VideoCaptionTargetRole GetCurrentRoleForSource(string sourceId, VideoCaptionTargetRole fallback)
    {
        lock (_stateLock)
        {
            for (int i = 0; i < _activeTargets.Count; i++)
            {
                if (string.Equals(_activeTargets[i].SourceId, sourceId, StringComparison.Ordinal))
                {
                    return _activeTargets[i].Role;
                }
            }

            return fallback;
        }
    }

    private void RemoveTrackIfSame(string sourceId, TimedCaptionTrack expectedTrack)
    {
        if (_ramTracks.TryGetValue(sourceId, out TrackSlot current) &&
            ReferenceEquals(current.Track, expectedTrack))
        {
            _ramTracks.TryRemove(sourceId, out _);
        }
    }

    private CaptionsSettings GetNormalizedSettings()
    {
        return (_getEffectiveSettings()?.Clone() ?? new CaptionsSettings()).Normalize();
    }

    private static string FormatTargetForLog(VideoCaptionTarget? target)
    {
        if (target is null)
        {
            return "-";
        }

        string name = string.IsNullOrWhiteSpace(target.DisplayName) ? target.SourceId : target.DisplayName;
        return $"{name}[{target.SourceId},audio={target.HasAudio}]";
    }

    private static List<VideoCaptionTarget> BuildOrderedUniqueTargets(
        VideoCaptionTarget? pgm,
        VideoCaptionTarget? pvw,
        VideoCaptionTarget? standby)
    {
        var list = new List<VideoCaptionTarget>(MaxInMemoryTracks);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void TryAdd(VideoCaptionTarget? target, VideoCaptionTargetRole enforcedRole)
        {
            if (target is null ||
                string.IsNullOrWhiteSpace(target.SourceId) ||
                string.IsNullOrWhiteSpace(target.MediaFilePath))
            {
                return;
            }

            string id = target.SourceId.Trim();
            if (!seen.Add(id))
            {
                return;
            }

            list.Add(target with
            {
                SourceId = id,
                MediaFilePath = target.MediaFilePath.Trim(),
                DisplayName = string.IsNullOrWhiteSpace(target.DisplayName) ? id : target.DisplayName.Trim(),
                Role = enforcedRole
            });
        }

        // Ordine di priorità ferreo: PGM > PVW > STANDBY
        TryAdd(pgm, VideoCaptionTargetRole.Pgm);
        TryAdd(pvw, VideoCaptionTargetRole.Pvw);
        TryAdd(standby, VideoCaptionTargetRole.Standby);
        return list;
    }

    private static string BuildConfigKey(string mediaFilePath, CaptionsSettings settings, bool isSidecar)
    {
        if (isSidecar)
        {
            string? sidecar = CaptionTrackDiskCache.TryFindSidecarSrtPath(mediaFilePath, settings.SourceLanguage);
            if (sidecar is not null)
            {
                try
                {
                    var fi = new FileInfo(sidecar);
                    if (fi.Exists)
                    {
                        return $"srt|{sidecar.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                    }
                }
                catch
                {
                    // Fallback
                }

                return $"srt|{sidecar.ToLowerInvariant()}";
            }

            return $"srt|{mediaFilePath.ToLowerInvariant()}|{settings.SourceLanguage.ToLowerInvariant()}";
        }

        if (CaptionTrackDiskCache.TryComputeFingerprint(mediaFilePath, settings, out string fp))
        {
            return $"cache|{fp}";
        }

        return $"cache|{mediaFilePath.ToLowerInvariant()}|{settings.SelectedModelId.ToLowerInvariant()}|{settings.SourceLanguage.ToLowerInvariant()}|{(settings.TranslateToEnglish ? "1" : "0")}";
    }

    private static string? ResolveEffectiveLanguage(CaptionsSettings settings, bool isSidecar)
    {
        if (!isSidecar && settings.TranslateToEnglish)
        {
            return "en";
        }

        return string.Equals(settings.SourceLanguage, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal)
            ? null
            : settings.SourceLanguage;
    }

    private static void CancelQuietly(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            if (!cts.IsCancellationRequested)
            {
                cts.Cancel();
            }
        }
        catch (ObjectDisposedException)
        {
            // Già rilasciato
        }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource? ctsToCancel;
        Task? pendingScheduler;

        lock (_stateLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isWorkerRunning = false;
            _activeTargets.Clear();
            ctsToCancel = _activeJobCts;
            pendingScheduler = _schedulerTask;
        }

        CancelQuietly(ctsToCancel);

        if (pendingScheduler is not null)
        {
            try
            {
                await pendingScheduler.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // Chiusura sicura
            }
        }

        _ramTracks.Clear();
        _statuses.Clear();
        _activeJobSnapshot = null;
        _jobExecutionLock.Dispose();
    }

    public void Dispose()
    {
        try
        {
            DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignora
        }
    }

    private readonly record struct TrackSlot(
        TimedCaptionTrack Track,
        string ConfigKey,
        string MediaFilePath);
}
