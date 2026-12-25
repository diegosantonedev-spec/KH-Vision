using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Captions;

/// <summary>
/// Orchestratore crash-proof della pipeline Offline Live Captions:
/// - Verifica presenza modello GGML via CaptionModelManager (stato ModelMissing se assente)
/// - Collega tap audio lock-free (ProgramPreBgm o DedicatedInputDevice) -> PcmResampler16k -> VoiceActivityChunker -> ISpeechTranscriber
/// - Instrada i segmenti (con opzionale IOfflineTranslator) verso CaptionStabilizer -> DisplayStateChanged + fan-out isolato su ICaptionBroadcastSink
/// - Ticker periodico (250 ms) su TimeProvider per auto-clear dopo silenzio
/// - Auto-restart silenzioso con backoff progressivo (1s, 3s, 6s, max 3 tentativi; reset dopo 60s stabili)
///   con pulizia immediata del testo visibile durante Restarting, senza mai degradare D3D11 o WASAPI.
/// </summary>
public sealed class CaptionPipelineService : ICaptionPipeline
{
    public const int SlowInferencePartialSuppressionThresholdMs = 1200;
    public const int PartialSuppressionSuspendThresholdMs = 1300;
    public const int PartialSuppressionResumeThresholdMs = 1050;
    public const int InferenceMovingAverageWindowSize = 4;

    public static readonly TimeSpan DefaultVideosOnlyWorkerIdleTimeout = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan[] DefaultRestartBackoffDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(6)
    ];

    private static readonly TimeSpan DefaultStableRunResetWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan AudioPumpInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan ExpirationTickInterval = TimeSpan.FromMilliseconds(250);

    private readonly CaptionModelManager _modelManager;
    private readonly Func<ISpeechTranscriber> _transcriberFactory;
    private readonly ICaptionAudioTapSource? _programAudioTapSource;
    private readonly Func<string?, SpscAudioRingBuffer, ICaptionAudioCapture> _dedicatedCaptureFactory;
    private readonly IOfflineTranslator? _offlineTranslator;
    private readonly IAppLogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly VoiceActivityChunkerOptions _vadOptions;
    private readonly TimeSpan[] _restartBackoffDelays;
    private readonly TimeSpan _stableRunResetWindow;
    private readonly TimeSpan _videosOnlyWorkerIdleTimeout;
    private readonly string _debugWavOutputPath;

    private readonly CaptionStabilizer _stabilizer;
    private readonly VideoCaptionPreRenderCoordinator _preRenderCoordinator;
    private readonly ConcurrentDictionary<string, string> _targetDisplayNames = new(StringComparer.Ordinal);
    private readonly PartialThrottlingHysteresis _partialThrottling = new(
        PartialSuppressionSuspendThresholdMs,
        PartialSuppressionResumeThresholdMs,
        InferenceMovingAverageWindowSize);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly object _configLock = new();
    private readonly object _idleTimerLock = new();
    private readonly ConcurrentDictionary<long, ICaptionBroadcastSink> _broadcastSinks = new();
    private long _nextSinkId;

    private CaptionsSettings _baseSettings = new();
    private ProjectCaptionsOverrides? _projectOverrides;
    private CaptionsSettings _effectiveSettings = new();
    private CaptionsSettings _lastTrackConfigSettings = new();
    private IReadOnlyList<string>? _effectiveGlossaryHints;

    private CaptionsSettings? _startedWorkerSettings;
    private IReadOnlyList<string>? _startedWorkerGlossary;
    private CaptionOperatingMode? _startedOperatingMode;
    private CaptionAudioSourceMode? _startedLiveAudioMode;
    private string? _startedDedicatedDeviceId;

    private ISpeechTranscriber? _activeTranscriber;
    private SpscAudioRingBuffer? _ringBuffer;
    private ICaptionAudioCapture? _dedicatedCapture;
    private DebugWavCaptureSink? _activeDebugWavSink;
    private bool _programTapAttached;

    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _audioPumpCts;
    private CancellationTokenSource? _workerIdleShutdownCts;
    private Task? _audioPumpTask;
    private Task? _expirationTickerTask;
    private Task? _translationWorkerTask;
    private Channel<CaptionSegment>? _translationChannel;
    private Task? _restartSupervisorTask;

    private long _currentInputLevelDbBits = BitConverter.DoubleToInt64Bits(CaptionRuntimeTelemetry.SilenceFloorDb);
    private int _isSpeechActive;
    private int _hasSegmentDrivenInferenceSamples;
    private int _restartInProgress;
    private int _consecutiveRestartAttempts;
    private DateTimeOffset? _lastHealthyStartUtc;
    private int _suppressDisplayEventForwarding;
    private bool _suppressLiveAudioCapture;
    private int _playbackMode = (int)CaptionPlaybackMode.Live;
    private int _inTimedSyncMode;
    private int _videosOnlyExplicitlyStopped;
    private int _onDemandWorkerStartQueued;
    private volatile string? _activeSyncSourceName;
    private volatile bool _isRunning;
    private volatile bool _disposed;

    public CaptionPipelineService(
        CaptionModelManager modelManager,
        Func<ISpeechTranscriber>? transcriberFactory = null,
        ICaptionAudioTapSource? programAudioTapSource = null,
        Func<string?, SpscAudioRingBuffer, ICaptionAudioCapture>? dedicatedCaptureFactory = null,
        IOfflineTranslator? offlineTranslator = null,
        IAppLogger? logger = null,
        TimeProvider? timeProvider = null,
        VoiceActivityChunkerOptions? vadOptions = null,
        TimeSpan[]? restartBackoffDelays = null,
        TimeSpan? stableRunResetWindow = null,
        string? debugWavOutputPath = null,
        CaptionTrackDiskCache? diskCache = null,
        IVideoAudioWindowExtractor? audioWindowExtractor = null,
        TimeSpan? videosOnlyWorkerIdleTimeout = null)
    {
        _modelManager = modelManager ?? throw new ArgumentNullException(nameof(modelManager));
        _logger = logger ?? NullAppLogger.Instance;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _programAudioTapSource = programAudioTapSource;
        _offlineTranslator = offlineTranslator;
        _vadOptions = vadOptions ?? new VoiceActivityChunkerOptions();
        _restartBackoffDelays = restartBackoffDelays is { Length: > 0 }
            ? (TimeSpan[])restartBackoffDelays.Clone()
            : DefaultRestartBackoffDelays;
        _stableRunResetWindow = stableRunResetWindow ?? DefaultStableRunResetWindow;
        _videosOnlyWorkerIdleTimeout = videosOnlyWorkerIdleTimeout is { Ticks: > 0 }
            ? videosOnlyWorkerIdleTimeout.Value
            : DefaultVideosOnlyWorkerIdleTimeout;
        _debugWavOutputPath = string.IsNullOrWhiteSpace(debugWavOutputPath)
            ? DebugWavCaptureSink.GetDefaultDebugWavPath()
            : debugWavOutputPath.Trim();

        _transcriberFactory = transcriberFactory
            ?? (() => new NamedPipeSpeechTranscriber(_modelManager, _logger, _timeProvider));
        _dedicatedCaptureFactory = dedicatedCaptureFactory
            ?? ((deviceId, rb) => new WasapiDedicatedCaptionCapture(deviceId, rb, _logger));

        _stabilizer = new CaptionStabilizer(_effectiveSettings, _timeProvider);
        _stabilizer.DisplayStateChanged += OnStabilizerDisplayStateChanged;
        _stabilizer.BroadcastEventEmitted += OnStabilizerBroadcastEventEmitted;

        _preRenderCoordinator = new VideoCaptionPreRenderCoordinator(
            diskCache: diskCache ?? new CaptionTrackDiskCache(logger: _logger),
            audioExtractor: audioWindowExtractor ?? new FfmpegAudioWindowExtractor(_logger),
            getActiveTranscriber: GetActiveTimedTranscriber,
            getEffectiveSettings: () => EffectiveSettings,
            logger: _logger);
        _preRenderCoordinator.SourceStatusChanged += OnPreRenderSourceStatusChanged;
        _preRenderCoordinator.PendingWorkDetected += OnPreRenderPendingWorkDetected;
        _preRenderCoordinator.AllWorkCompleted += OnPreRenderAllWorkCompleted;
    }

    public CaptionDisplayState CurrentState => _stabilizer.CurrentState;

    public VideoCaptionStatusSnapshot? ActivePreRenderJob => _preRenderCoordinator.ActiveJobSnapshot;

    public CaptionRuntimeTelemetry CurrentTelemetry
    {
        get
        {
            if (_disposed)
            {
                return CaptionRuntimeTelemetry.Empty;
            }

            CaptionOperatingMode operatingMode = EffectiveSettings.OperatingMode;
            CaptionPlaybackMode mode = (CaptionPlaybackMode)Volatile.Read(ref _playbackMode);
            string? syncSourceName = _activeSyncSourceName;
            VideoCaptionStatusSnapshot? activeJob = _preRenderCoordinator.ActiveJobSnapshot;
            string? preRenderSummary = FormatActivePreRenderSummary(activeJob);
            double? preRenderProgress = activeJob is { State: VideoCaptionPreRenderState.PreRendering }
                ? activeJob.Progress01
                : null;

            ISpeechTranscriber? activeTranscriber = Volatile.Read(ref _activeTranscriber);
            bool isWorkerRunning = activeTranscriber is { Status: CaptionPipelineStatus.Running };
            ISegmentedSpeechTranscriber? segmented = activeTranscriber as ISegmentedSpeechTranscriber;
            string backend = isWorkerRunning ? (segmented?.ActiveBackend ?? string.Empty) : string.Empty;

            if (operatingMode == CaptionOperatingMode.VideosOnly)
            {
                return new CaptionRuntimeTelemetry(
                    InputLevelDb: CaptionRuntimeTelemetry.SilenceFloorDb,
                    IsSpeechActive: false,
                    LastInferenceMs: 0,
                    DroppedAudioSamples: 0,
                    DroppedWorkerChunks: 0,
                    ActiveBackend: backend,
                    PlaybackMode: mode,
                    ActiveSyncSourceName: syncSourceName,
                    ActivePreRenderSummary: preRenderSummary,
                    ActivePreRenderProgress01: preRenderProgress,
                    OperatingMode: CaptionOperatingMode.VideosOnly,
                    IsWorkerRunning: isWorkerRunning);
            }

            if (!_isRunning)
            {
                if (mode == CaptionPlaybackMode.Live && preRenderSummary is null)
                {
                    return CaptionRuntimeTelemetry.Empty;
                }

                return new CaptionRuntimeTelemetry(
                    InputLevelDb: CaptionRuntimeTelemetry.SilenceFloorDb,
                    IsSpeechActive: false,
                    LastInferenceMs: 0,
                    DroppedAudioSamples: 0,
                    DroppedWorkerChunks: 0,
                    ActiveBackend: string.Empty,
                    PlaybackMode: mode,
                    ActiveSyncSourceName: syncSourceName,
                    ActivePreRenderSummary: preRenderSummary,
                    ActivePreRenderProgress01: preRenderProgress,
                    OperatingMode: CaptionOperatingMode.LiveAndVideos,
                    IsWorkerRunning: false);
            }

            double inputDb = BitConverter.Int64BitsToDouble(Volatile.Read(ref _currentInputLevelDbBits));
            bool isSpeech = Volatile.Read(ref _isSpeechActive) != 0;

            return new CaptionRuntimeTelemetry(
                InputLevelDb: inputDb,
                IsSpeechActive: isSpeech,
                LastInferenceMs: segmented?.LastInferenceMs ?? 0,
                DroppedAudioSamples: DroppedAudioSamples,
                DroppedWorkerChunks: segmented?.DroppedWorkerChunks ?? 0,
                ActiveBackend: backend,
                PlaybackMode: mode,
                ActiveSyncSourceName: syncSourceName,
                ActivePreRenderSummary: preRenderSummary,
                ActivePreRenderProgress01: preRenderProgress,
                OperatingMode: CaptionOperatingMode.LiveAndVideos,
                IsWorkerRunning: isWorkerRunning);
        }
    }

    public CaptionsSettings EffectiveSettings
    {
        get
        {
            lock (_configLock)
            {
                return _effectiveSettings.Clone();
            }
        }
    }

    public bool IsRunning => _isRunning;
    public bool IsWorkerRunning => Volatile.Read(ref _activeTranscriber) is { Status: CaptionPipelineStatus.Running };
    public bool IsPartialThrottlingActive => _partialThrottling.IsSuppressed;
    public double AverageInferenceMs => _partialThrottling.MovingAverageMs;
    public int ConsecutiveRestartAttempts => Volatile.Read(ref _consecutiveRestartAttempts);
    public long DroppedAudioSamples => Volatile.Read(ref _ringBuffer)?.DroppedSamples ?? 0;

    /// <summary>
    /// Aggiorna live le impostazioni visive e di stabilizzazione (CaptionStabilizer) e gli override di progetto.
    /// Distingue rigorosamente tra:
    /// - Cambi che invalidano le tracce video pre-renderizzate: SOLO (SelectedModelId, SourceLanguage, TranslateToEnglish)
    /// - Cambi puramente runtime/sorgente (AudioSourceMode, DedicatedInputDeviceId, InferenceMode, CpuThreads, OperatingMode):
    ///   preservano SEMPRE tracce in RAM, badge CC · READY / CC · SRT, stato IsOnAir e testo visibile.
    /// </summary>
    public CaptionsSettings UpdateLiveConfiguration(
        CaptionsSettings settings,
        ProjectCaptionsOverrides? projectOverrides,
        out bool workerRestartRequired)
    {
        ArgumentNullException.ThrowIfNull(settings);

        CaptionsSettings effective;
        bool trackInvalidationChanged;
        bool shouldTriggerVideosOnlyOnDemand = false;

        lock (_configLock)
        {
            CaptionsSettings prevEffective = _effectiveSettings;
            IReadOnlyList<string>? prevGlossary = _effectiveGlossaryHints;

            _baseSettings = settings.Clone().Normalize();
            _projectOverrides = CloneOverrides(projectOverrides);
            (effective, IReadOnlyList<string>? nextGlossary) = ComputeEffectiveConfigurationLocked();
            _effectiveSettings = effective;
            _effectiveGlossaryHints = nextGlossary;

            trackInvalidationChanged = HasTrackInvalidatingChange(_lastTrackConfigSettings, effective);
            if (trackInvalidationChanged)
            {
                _lastTrackConfigSettings = effective.Clone();
            }

            if (!_isRunning)
            {
                workerRestartRequired = false;
            }
            else
            {
                CaptionOperatingMode activeOpMode = _startedOperatingMode ?? prevEffective.OperatingMode;
                if (activeOpMode != effective.OperatingMode)
                {
                    // Transizione LiveAndVideos <-> VideosOnly mentre armato/attivo
                    workerRestartRequired = true;
                }
                else if (effective.OperatingMode == CaptionOperatingMode.VideosOnly)
                {
                    // In VideosOnly: cambiare AudioSourceMode o DedicatedInputDeviceId NON riavvia mai il worker!
                    // Se il worker on-demand è spento, non avviarlo inutilmente: al prossimo pre-render userà i nuovi parametri.
                    bool workerActive = Volatile.Read(ref _activeTranscriber) is not null;
                    CaptionsSettings workerRef = _startedWorkerSettings ?? prevEffective;
                    IReadOnlyList<string>? glossaryRef = _startedWorkerSettings is not null ? _startedWorkerGlossary : prevGlossary;
                    workerRestartRequired = workerActive &&
                        HasWorkerProcessConfigChange(workerRef, glossaryRef, effective, nextGlossary);

                    if (!workerActive && trackInvalidationChanged)
                    {
                        shouldTriggerVideosOnlyOnDemand = true;
                    }
                }
                else
                {
                    // LiveAndVideos attivo: riavvia/ricollega in background se cambiano parametri worker o sorgente audio live
                    CaptionsSettings workerRef = _startedWorkerSettings ?? prevEffective;
                    IReadOnlyList<string>? glossaryRef = _startedWorkerSettings is not null ? _startedWorkerGlossary : prevGlossary;
                    bool workerCfgChanged = HasWorkerProcessConfigChange(workerRef, glossaryRef, effective, nextGlossary);
                    bool liveAudioChanged = HasLiveAudioConfigChange(_startedLiveAudioMode, _startedDedicatedDeviceId, effective);
                    workerRestartRequired = workerCfgChanged || liveAudioChanged;
                }
            }
        }

        _stabilizer.UpdateSettings(effective);
        if (trackInvalidationChanged)
        {
            _preRenderCoordinator.NotifyConfigurationChanged();
        }

        if (shouldTriggerVideosOnlyOnDemand)
        {
            TryTriggerVideosOnlyOnDemandWorker();
        }

        return effective.Clone();
    }

    private static bool HasTrackInvalidatingChange(CaptionsSettings a, CaptionsSettings b) =>
        !string.Equals(a.SelectedModelId, b.SelectedModelId, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.SourceLanguage, b.SourceLanguage, StringComparison.OrdinalIgnoreCase) ||
        a.TranslateToEnglish != b.TranslateToEnglish;

    private static bool HasWorkerProcessConfigChange(
        CaptionsSettings a,
        IReadOnlyList<string>? glossaryA,
        CaptionsSettings b,
        IReadOnlyList<string>? glossaryB) =>
        !string.Equals(a.SelectedModelId, b.SelectedModelId, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(a.SourceLanguage, b.SourceLanguage, StringComparison.OrdinalIgnoreCase) ||
        a.TranslateToEnglish != b.TranslateToEnglish ||
        a.InferenceMode != b.InferenceMode ||
        a.CpuThreads != b.CpuThreads ||
        !AreStringListsEqual(glossaryA, glossaryB);

    private static bool HasLiveAudioConfigChange(
        CaptionAudioSourceMode? currentMode,
        string? currentDeviceId,
        CaptionsSettings next) =>
        !currentMode.HasValue ||
        currentMode.Value != next.AudioSourceMode ||
        !string.Equals(currentDeviceId, next.DedicatedInputDeviceId, StringComparison.OrdinalIgnoreCase);

    private static bool AreStringListsEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB)
        {
            return false;
        }

        for (int i = 0; i < countA; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public event EventHandler<CaptionDisplayState>? DisplayStateChanged;
    public event EventHandler<VideoCaptionStatusSnapshot>? VideoCaptionStatusChanged;

    public bool IsLiveAudioBypassActive => Volatile.Read(ref _suppressLiveAudioCapture);

    public void UpdateVideoCaptionTargets(
        VideoCaptionTarget? pgm,
        VideoCaptionTarget? pvw,
        VideoCaptionTarget? standby)
    {
        if (_disposed)
        {
            return;
        }

        RegisterTargetDisplayName(pgm);
        RegisterTargetDisplayName(pvw);
        RegisterTargetDisplayName(standby);

        _preRenderCoordinator.UpdateActiveTargets(pgm, pvw, standby);

        if (EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly)
        {
            if (_preRenderCoordinator.HasPendingPreRenderWork())
            {
                CancelVideosOnlyIdleShutdownTimer();
                if (!IsWorkerRunning)
                {
                    TryTriggerVideosOnlyOnDemandWorker();
                }
            }
        }
    }

    public VideoCaptionStatusSnapshot GetVideoCaptionStatus(string sourceId)
        => _preRenderCoordinator.GetSourceStatus(sourceId);

    public VideoCaptionStatusSnapshot TryResolveInstantVideoCaptionStatus(
        string sourceId,
        string? mediaFilePath,
        string? displayName = null)
        => _preRenderCoordinator.TryResolveInstantStatus(sourceId, mediaFilePath, displayName);

    /// <summary>
    /// Switch ibrido a latenza 0 ms:
    /// - Se PGM riproduce un video la cui traccia temporizzata (.srt affiancato, cache o pre-render incrementale)
    ///   copre <paramref name="position"/>, attiva il bypass atomico del tap audio live e applica subito la battuta attiva.
    /// - Se PGM cambia sorgente (camera/mic/immagine), va in pausa o supera la copertura, disattiva subito il bypass,
    ///   pulisce l'eventuale sottotitolo temporizzato residuo e rientra in modalità Live senza scatti.
    /// - Funziona anche a worker spento per file .srt affiancati o già presenti in cache disco (0% CPU/GPU).
    /// </summary>
    public void SyncProgramVideoPosition(string? sourceId, TimeSpan position, bool isPlaying)
    {
        if (_disposed)
        {
            return;
        }

        if (isPlaying && !string.IsNullOrWhiteSpace(sourceId))
        {
            TimedCaptionTrack? track = _preRenderCoordinator.TryGetTrack(sourceId);
            bool isCovered = track is not null &&
                (track.IsComplete || (track.CoveredUntil > TimeSpan.Zero && position <= track.CoveredUntil));

            if (isCovered && track is not null)
            {
                CaptionPlaybackMode mode = track.SourceKind == TimedCaptionSourceKind.SidecarSrt
                    ? CaptionPlaybackMode.SyncSidecarSrt
                    : CaptionPlaybackMode.SyncPreRendered;

                Volatile.Write(ref _suppressLiveAudioCapture, true);
                Volatile.Write(ref _inTimedSyncMode, 1);
                Volatile.Write(ref _playbackMode, (int)mode);
                _activeSyncSourceName = _targetDisplayNames.TryGetValue(sourceId, out string? displayName)
                    ? displayName
                    : sourceId;

                TimedCaptionEntry? entry = track.GetActiveEntryAt(position);
                bool isTranslated = track.SourceKind != TimedCaptionSourceKind.SidecarSrt &&
                                    EffectiveSettings.TranslateToEnglish;
                _stabilizer.ApplyTimedCaption(entry?.Text, track.Language, isTranslated);
                return;
            }
        }

        Volatile.Write(ref _suppressLiveAudioCapture, false);
        Volatile.Write(ref _playbackMode, (int)CaptionPlaybackMode.Live);
        _activeSyncSourceName = null;

        if (Interlocked.Exchange(ref _inTimedSyncMode, 0) != 0)
        {
            _stabilizer.ApplyTimedCaption(null, null, false);
        }
    }

    public async Task StartAsync(
        CaptionsSettings settings,
        ProjectCaptionsOverrides? projectOverrides = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancelVideosOnlyIdleShutdownTimer();
            Volatile.Write(ref _videosOnlyExplicitlyStopped, 0);

            CaptionsSettings effective;
            IReadOnlyList<string>? glossary;
            bool trackInvalidationChanged;
            lock (_configLock)
            {
                _baseSettings = settings.Clone().Normalize();
                _projectOverrides = CloneOverrides(projectOverrides);
                (effective, glossary) = ComputeEffectiveConfigurationLocked();
                _effectiveSettings = effective;
                _effectiveGlossaryHints = glossary;

                trackInvalidationChanged = HasTrackInvalidatingChange(_lastTrackConfigSettings, effective);
                if (trackInvalidationChanged)
                {
                    _lastTrackConfigSettings = effective.Clone();
                }
            }

            _stabilizer.UpdateSettings(effective);
            if (trackInvalidationChanged)
            {
                _preRenderCoordinator.NotifyConfigurationChanged();
            }

            // =====================================================================
            // MODALITÀ VIDEOS-ONLY: zero cattura audio live, worker solo on-demand
            // =====================================================================
            if (effective.OperatingMode == CaptionOperatingMode.VideosOnly)
            {
                await StartVideosOnlyLockedAsync(effective, glossary, ct).ConfigureAwait(false);
                return;
            }

            // =====================================================================
            // MODALITÀ LIVE + VIDEOS:
            // Se cambia SOLO la sorgente audio live (AudioSourceMode / DedicatedInputDeviceId)
            // mentre il worker è già Running con gli stessi parametri, ricollega la sola sorgente audio
            // senza riavviare il worker Whisper né toccare le tracce video o IsOnAir.
            // =====================================================================
            bool canHotRebindLiveAudioOnly =
                _isRunning &&
                _startedOperatingMode == CaptionOperatingMode.LiveAndVideos &&
                _activeTranscriber is { Status: CaptionPipelineStatus.Running } &&
                _startedWorkerSettings is not null &&
                !HasWorkerProcessConfigChange(_startedWorkerSettings, _startedWorkerGlossary, effective, glossary) &&
                HasLiveAudioConfigChange(_startedLiveAudioMode, _startedDedicatedDeviceId, effective);

            if (canHotRebindLiveAudioOnly)
            {
                await HotRebindLiveAudioSourceLockedAsync(effective).ConfigureAwait(false);
                return;
            }

            // Riavvio pulito del worker preservando tracce Ready/SidecarSrt, IsOnAir e testo visibile
            await StopInternalAsync(setDisabledStatus: false).ConfigureAwait(false);

            // Verifica modello GGML locale prima di avviare tap audio o worker
            if (!_modelManager.IsModelInstalled(effective.SelectedModelId))
            {
                string missingMsg = $"Caption model '{effective.SelectedModelId}' is not installed.";
                _logger.Warn("Captions", missingMsg);
                _stabilizer.SetPipelineStatus(CaptionPipelineStatus.ModelMissing, missingMsg);
                return;
            }

            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Starting, lastError: null);
            _partialThrottling.Reset();
            Volatile.Write(ref _hasSegmentDrivenInferenceSamples, 0);
            Volatile.Write(ref _consecutiveRestartAttempts, 0);
            Interlocked.Exchange(ref _restartInProgress, 0);

            var runCts = new CancellationTokenSource();
            _runCts = runCts;

            // 1. Configura sorgente audio (ProgramPreBgm oppure DedicatedInputDevice)
            (SpscAudioRingBuffer ringBuffer, int srcRate, int srcChannels) = StartAudioSourceLocked(effective);
            Volatile.Write(ref _ringBuffer, ringBuffer);
            lock (_configLock)
            {
                _startedLiveAudioMode = effective.AudioSourceMode;
                _startedDedicatedDeviceId = effective.DedicatedInputDeviceId;
            }

            // 2. Avvia trascrittore isolato
            ISpeechTranscriber transcriber = _transcriberFactory();
            try
            {
                AttachTranscriberEvents(transcriber);
                _activeTranscriber = transcriber;
                await transcriber.StartAsync(effective, glossary, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                DetachTranscriberEvents(transcriber);
                _activeTranscriber = null;
                await DisposeTranscriberQuietlyAsync(transcriber).ConfigureAwait(false);
                StopAudioSourceLocked();
                lock (_configLock)
                {
                    _startedLiveAudioMode = null;
                    _startedDedicatedDeviceId = null;
                }

                runCts.Cancel();
                runCts.Dispose();
                _runCts = null;

                string err = $"Failed to start speech transcriber: {ex.Message}";
                _logger.Error("Captions", err, ex);
                _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Faulted, err);
                return;
            }

            // 3. Avvia loop asincroni (traduzione opzionale, pump audio -> resampler -> VAD, ticker auto-clear)
            CancellationToken runCt = runCts.Token;
            var audioPumpCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
            _audioPumpCts = audioPumpCts;
            _translationChannel = Channel.CreateUnbounded<CaptionSegment>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            _translationWorkerTask = Task.Run(() => TranslationWorkerLoopAsync(_translationChannel.Reader, runCt), CancellationToken.None);
            _audioPumpTask = Task.Run(() => AudioPumpLoopAsync(ringBuffer, srcRate, srcChannels, audioPumpCts.Token), CancellationToken.None);
            _expirationTickerTask = Task.Run(() => ExpirationTickerLoopAsync(runCt), CancellationToken.None);

            lock (_configLock)
            {
                _startedWorkerSettings = effective.Clone();
                _startedWorkerGlossary = glossary;
                _startedOperatingMode = CaptionOperatingMode.LiveAndVideos;
            }

            _lastHealthyStartUtc = _timeProvider.GetUtcNow();
            _isRunning = true;
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
            _preRenderCoordinator.NotifyWorkerStateChanged(true);
            _logger.Info(
                "Captions",
                $"Caption pipeline started (model={effective.SelectedModelId}, lang={effective.SourceLanguage}, translate={effective.TranslateToEnglish}, audio={effective.AudioSourceMode}).");
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StartVideosOnlyLockedAsync(
        CaptionsSettings effective,
        IReadOnlyList<string>? glossary,
        CancellationToken ct)
    {
        // Arresta sempre qualsiasi cattura audio live / loop di drenaggio (mai usati in VideosOnly)
        await StopLiveAudioPipelineOnlyLockedAsync().ConfigureAwait(false);

        bool hasPendingWork = _preRenderCoordinator.HasPendingPreRenderWork();
        bool workerRunning = _activeTranscriber is { Status: CaptionPipelineStatus.Running };
        bool workerConfigCompatible =
            workerRunning &&
            _startedWorkerSettings is not null &&
            !HasWorkerProcessConfigChange(_startedWorkerSettings, _startedWorkerGlossary, effective, glossary);

        if (hasPendingWork && workerConfigCompatible)
        {
            // Worker già acceso e compatibile con pre-render in corso: mantienilo attivo senza interruzioni
            lock (_configLock)
            {
                _startedOperatingMode = CaptionOperatingMode.VideosOnly;
            }

            _isRunning = true;
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
            _preRenderCoordinator.NotifyWorkerStateChanged(true);
            return;
        }

        // Ferma eventuale worker precedente (preservando tracce Ready/SidecarSrt, IsOnAir e testo visibile)
        await StopWorkerOnlyLockedAsync().ConfigureAwait(false);

        lock (_configLock)
        {
            _startedOperatingMode = CaptionOperatingMode.VideosOnly;
        }

        _isRunning = true;
        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
        _logger.Info(
            "Captions",
            $"Caption pipeline armed in VideosOnly mode (worker OFF by default; pendingPreRender={hasPendingWork}).");

        if (_preRenderCoordinator.HasPendingTargetsWithoutTrack())
        {
            await StartOnDemandWorkerForVideosOnlyLockedAsync(effective, glossary, ct).ConfigureAwait(false);
        }
    }

    private async Task HotRebindLiveAudioSourceLockedAsync(CaptionsSettings effective)
    {
        await StopAudioPumpOnlyLockedAsync().ConfigureAwait(false);
        StopAudioSourceLocked();

        (SpscAudioRingBuffer ringBuffer, int srcRate, int srcChannels) = StartAudioSourceLocked(effective);
        Volatile.Write(ref _ringBuffer, ringBuffer);
        lock (_configLock)
        {
            _startedLiveAudioMode = effective.AudioSourceMode;
            _startedDedicatedDeviceId = effective.DedicatedInputDeviceId;
        }

        CancellationToken runCt = _runCts?.Token ?? CancellationToken.None;
        var audioPumpCts = CancellationTokenSource.CreateLinkedTokenSource(runCt);
        _audioPumpCts = audioPumpCts;
        _audioPumpTask = Task.Run(() => AudioPumpLoopAsync(ringBuffer, srcRate, srcChannels, audioPumpCts.Token), CancellationToken.None);

        _logger.Info(
            "Captions",
            $"Live caption audio source rebound without restarting worker (audio={effective.AudioSourceMode}, device='{effective.DedicatedInputDeviceId ?? "default"}').");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly)
            {
                Volatile.Write(ref _videosOnlyExplicitlyStopped, 1);
            }

            CancelVideosOnlyIdleShutdownTimer();
            await StopInternalAsync(setDisabledStatus: true).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void SetOnAir(bool onAir)
    {
        _stabilizer.SetOnAir(onAir);

        if (onAir && !_disposed && EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly)
        {
            Volatile.Write(ref _videosOnlyExplicitlyStopped, 0);
            if (!_isRunning)
            {
                lock (_configLock)
                {
                    _startedOperatingMode = CaptionOperatingMode.VideosOnly;
                }

                _isRunning = true;
                if (_stabilizer.CurrentState.Status is CaptionPipelineStatus.Disabled or CaptionPipelineStatus.Faulted)
                {
                    _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
                }
            }

            TryTriggerVideosOnlyOnDemandWorker();
        }
    }

    public void TriggerPanicClear()
    {
        _stabilizer.TriggerPanicClear();
    }

    public void ResumeFromPanic()
    {
        _stabilizer.ResumeFromPanic();
    }

    public void ApplyCueAction(CueCaptionsAction action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var normalized = new CueCaptionsAction
        {
            Mode = action.Mode,
            SourceLanguageOverride = action.SourceLanguageOverride,
            TranslateToEnglishOverride = action.TranslateToEnglishOverride
        }.Normalize();

        switch (normalized.Mode)
        {
            case CueCaptionsMode.OnAir:
                if (_stabilizer.CurrentState.IsPanicMuted)
                {
                    _stabilizer.ResumeFromPanic();
                }

                SetOnAir(true);
                break;

            case CueCaptionsMode.OffAir:
                SetOnAir(false);
                break;

            case CueCaptionsMode.PanicClear:
                _stabilizer.TriggerPanicClear();
                break;
        }

        // Gestione non bloccante di eventuali override lingua / traduzione
        bool needsTranscriberReload = false;
        bool trackInvalidationChanged = false;
        bool videosOnlyMode;
        CaptionsSettings updatedEffective;
        IReadOnlyList<string>? glossary;

        lock (_configLock)
        {
            string prevLang = _effectiveSettings.SourceLanguage;
            bool prevTranslate = _effectiveSettings.TranslateToEnglish;

            if (normalized.SourceLanguageOverride is not null || normalized.TranslateToEnglishOverride.HasValue)
            {
                _projectOverrides ??= new ProjectCaptionsOverrides();
                if (normalized.SourceLanguageOverride is not null)
                {
                    _projectOverrides.SourceLanguage = normalized.SourceLanguageOverride;
                }

                if (normalized.TranslateToEnglishOverride.HasValue)
                {
                    _projectOverrides.TranslateToEnglish = normalized.TranslateToEnglishOverride.Value;
                }
            }

            (updatedEffective, glossary) = ComputeEffectiveConfigurationLocked();
            _effectiveSettings = updatedEffective;
            _effectiveGlossaryHints = glossary;

            trackInvalidationChanged = HasTrackInvalidatingChange(_lastTrackConfigSettings, updatedEffective);
            if (trackInvalidationChanged)
            {
                _lastTrackConfigSettings = updatedEffective.Clone();
            }

            videosOnlyMode = updatedEffective.OperatingMode == CaptionOperatingMode.VideosOnly;
            bool langOrTransChanged =
                !string.Equals(prevLang, updatedEffective.SourceLanguage, StringComparison.Ordinal) ||
                prevTranslate != updatedEffective.TranslateToEnglish;

            needsTranscriberReload = _isRunning && langOrTransChanged &&
                (!videosOnlyMode || Volatile.Read(ref _activeTranscriber) is not null);
        }

        _stabilizer.UpdateSettings(updatedEffective);

        if (trackInvalidationChanged && !_disposed)
        {
            _preRenderCoordinator.NotifyConfigurationChanged();
        }

        if (needsTranscriberReload && !_disposed)
        {
            _ = Task.Run(() => ReloadTranscriberAsync(updatedEffective, glossary));
        }
        else if (!_disposed && videosOnlyMode && trackInvalidationChanged)
        {
            TryTriggerVideosOnlyOnDemandWorker();
        }
    }

    public IDisposable RegisterBroadcastSink(ICaptionBroadcastSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);

        long id = Interlocked.Increment(ref _nextSinkId);
        _broadcastSinks[id] = sink;
        return new SinkRegistration(this, id);
    }

    /// <summary>
    /// Registra on-demand su disco (%LocalAppData%\KHvision\logs\captions-debug-16k.wav)
    /// un campione WAV PCM 16-bit 16 kHz mono dello stream post-resampler/post-conditioner.
    /// Zero impatto sul callback WASAPI o sul thread UI.
    /// </summary>
    public async Task<string> CaptureDebugAudioSampleAsync(TimeSpan duration, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly)
        {
            throw new InvalidOperationException("Live audio capture is disabled in Videos Only mode.");
        }

        if (!_isRunning)
        {
            throw new InvalidOperationException("Cannot capture debug audio sample while captions pipeline is not running.");
        }

        TimeSpan effectiveDuration = duration <= TimeSpan.Zero ? TimeSpan.FromSeconds(10) : duration;
        if (effectiveDuration > TimeSpan.FromSeconds(60))
        {
            effectiveDuration = TimeSpan.FromSeconds(60);
        }

        var sink = new DebugWavCaptureSink(effectiveDuration);
        if (Interlocked.CompareExchange(ref _activeDebugWavSink, sink, null) is not null)
        {
            throw new InvalidOperationException("A diagnostic WAV capture is already in progress.");
        }

        try
        {
            using CancellationTokenRegistration cancelReg = ct.Register(static s => ((DebugWavCaptureSink)s!).Cancel(), sink);
            TimeSpan wallTimeout = effectiveDuration + TimeSpan.FromSeconds(2);
            using var timeoutCts = new CancellationTokenSource();
            Task timeoutTask = Task.Delay(wallTimeout, _timeProvider, timeoutCts.Token);

            Task completed = await Task.WhenAny(sink.CompletionTask, timeoutTask).ConfigureAwait(false);
            float[] capturedSamples;
            if (ReferenceEquals(completed, sink.CompletionTask))
            {
                timeoutCts.Cancel();
                capturedSamples = await sink.CompletionTask.ConfigureAwait(false);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
                capturedSamples = sink.CompleteEarly();
            }

            string targetPath = _debugWavOutputPath;
            string writtenPath = await Task.Run(
                () => DebugWavCaptureSink.WriteWavFileAtomic(targetPath, capturedSamples),
                CancellationToken.None).ConfigureAwait(false);

            double capturedSec = (double)capturedSamples.Length / DebugWavCaptureSink.TargetSampleRate;
            _logger.Info(
                "Captions",
                $"Diagnostic 16 kHz mono WAV captured ({capturedSec:0.00}s, {capturedSamples.Length} samples): '{writtenPath}'");
            return writtenPath;
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeDebugWavSink, null, sink);
        }
    }

    private (SpscAudioRingBuffer RingBuffer, int SampleRate, int Channels) StartAudioSourceLocked(CaptionsSettings effective)
    {
        if (effective.AudioSourceMode == CaptionAudioSourceMode.ProgramPreBgm)
        {
            int rate = _programAudioTapSource?.ProgramSampleRate ?? 48000;
            int channels = _programAudioTapSource?.ProgramChannels ?? 2;
            var ringBuffer = new SpscAudioRingBuffer(SpscAudioRingBuffer.DefaultCapacitySamples, rate, channels);

            if (_programAudioTapSource is not null)
            {
                _programAudioTapSource.AttachCaptionAudioTap(ringBuffer);
                _programTapAttached = true;
            }
            else
            {
                _logger.Warn("Captions", "ProgramPreBgm audio mode selected without an attached ICaptionAudioTapSource.");
            }

            return (ringBuffer, rate, channels);
        }

        var dedicatedBuffer = new SpscAudioRingBuffer(SpscAudioRingBuffer.DefaultCapacitySamples, 48000, 1);
        ICaptionAudioCapture capture = _dedicatedCaptureFactory(effective.DedicatedInputDeviceId, dedicatedBuffer);
        capture.DeviceFaulted += OnDedicatedCaptureFaulted;
        _dedicatedCapture = capture;

        bool started = capture.Start();
        if (!started)
        {
            _logger.Warn("Captions", "Dedicated capture did not start immediately; pipeline remains alive waiting for audio.");
        }

        int resolvedRate = Math.Max(8000, capture.SourceSampleRate);
        int resolvedChannels = Math.Max(1, capture.SourceChannels);
        dedicatedBuffer.UpdateFormatMetadata(resolvedRate, resolvedChannels);
        return (dedicatedBuffer, resolvedRate, resolvedChannels);
    }

    private void StopAudioSourceLocked()
    {
        if (_programTapAttached && _programAudioTapSource is not null)
        {
            _programAudioTapSource.AttachCaptionAudioTap(null);
            _programTapAttached = false;
        }

        if (_dedicatedCapture is not null)
        {
            ICaptionAudioCapture cap = _dedicatedCapture;
            _dedicatedCapture = null;
            cap.DeviceFaulted -= OnDedicatedCaptureFaulted;
            try
            {
                cap.Stop();
            }
            catch
            {
                // Ignora
            }

            try
            {
                cap.Dispose();
            }
            catch
            {
                // Ignora
            }
        }

        Volatile.Write(ref _ringBuffer, null);
    }

    private void OnDedicatedCaptureFaulted(string message)
    {
        _logger.Warn("Captions", message);
    }

    private async Task AudioPumpLoopAsync(
        SpscAudioRingBuffer ringBuffer,
        int sourceSampleRate,
        int sourceChannels,
        CancellationToken ct)
    {
        var resampler = new PcmResampler16k(sourceSampleRate, sourceChannels);
        var conditioner = new AudioSpeechConditioner16k(PcmResampler16k.TargetSampleRate);
        var vad = new VoiceActivityChunker(_vadOptions);

        // Mantieni sempre letture allineate a frame completi (es. anche per sorgenti 3ch/6ch)
        int alignedRawBatch = Math.Max(sourceChannels, (8192 / sourceChannels) * sourceChannels);
        float[] rawScratch = new float[alignedRawBatch];
        float[] resampledScratch = new float[resampler.GetMaxOutputSamples(rawScratch.Length)];
        var emittedChunks = new List<VadAudioChunk>(4);
        bool wasBypassed = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int read = ringBuffer.Read(rawScratch);
                if (Volatile.Read(ref _suppressLiveAudioCapture))
                {
                    // Bypass atomico del tap audio live durante sync video 0 ms:
                    // drena il ring buffer per evitare overflow ma non invia chunk live al worker.
                    if (!wasBypassed)
                    {
                        wasBypassed = true;
                        vad.Reset();
                        resampler.Reset();
                        Volatile.Write(ref _isSpeechActive, 0);
                    }

                    if (read > 0 && ringBuffer.AvailableToRead >= rawScratch.Length / 2)
                    {
                        continue;
                    }

                    await Task.Delay(AudioPumpInterval, _timeProvider, ct).ConfigureAwait(false);
                    continue;
                }

                wasBypassed = false;

                if (read > 0)
                {
                    int outCount = resampler.Resample(rawScratch.AsSpan(0, read), resampledScratch);
                    if (outCount > 0)
                    {
                        Span<float> conditionedSpan = resampledScratch.AsSpan(0, outCount);

                        // 1. Filtro passa-alto 85 Hz + misura livello live in dBFS (pre-AGC)
                        double inputDb = conditioner.ProcessHighPassInPlace(conditionedSpan);
                        Volatile.Write(ref _currentInputLevelDbBits, BitConverter.DoubleToInt64Bits(inputDb));

                        // 2. Eventuale registrazione diagnostica 10s WAV 16 kHz mono (post-resampler / post-HPF)
                        DebugWavCaptureSink? debugSink = Volatile.Read(ref _activeDebugWavSink);
                        if (debugSink is not null)
                        {
                            if (debugSink.AppendSamples(conditionedSpan))
                            {
                                Interlocked.CompareExchange(ref _activeDebugWavSink, null, debugSink);
                            }
                        }

                        // 3. Throttling adattivo parziali con isteresi (media mobile: sospende > 1300 ms, riattiva < 1050 ms)
                        int lastInfMs = (Volatile.Read(ref _activeTranscriber) as ISegmentedSpeechTranscriber)?.LastInferenceMs ?? 0;
                        bool suppressInterims = Volatile.Read(ref _hasSegmentDrivenInferenceSamples) != 0
                            ? _partialThrottling.IsSuppressed
                            : _partialThrottling.EvaluateFallbackWithoutSegments(lastInfMs);
                        vad.SuppressInterims = suppressInterims;

                        emittedChunks.Clear();
                        vad.Process(conditionedSpan, emittedChunks);
                        Volatile.Write(ref _isSpeechActive, vad.IsSpeechActive ? 1 : 0);

                        // 4. AGC per chunk parlato (-12 dBFS, max +20 dB) + soft limiter (-1 dBFS) -> worker Whisper
                        for (int i = 0; i < emittedChunks.Count; i++)
                        {
                            VadAudioChunk chunk = emittedChunks[i];
                            if (!chunk.IsFinal && suppressInterims)
                            {
                                continue;
                            }

                            conditioner.NormalizeSpeechChunkInPlace(chunk.Samples16kMono);
                            await ForwardChunkToTranscriberAsync(chunk, ct).ConfigureAwait(false);
                        }
                    }

                    // Se il buffer ha ancora campioni accumulati, continua a drenare subito senza sleep
                    if (ringBuffer.AvailableToRead >= rawScratch.Length / 2)
                    {
                        continue;
                    }
                }

                await Task.Delay(AudioPumpInterval, _timeProvider, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Audio pump loop error: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _isSpeechActive, 0);
            Volatile.Write(
                ref _currentInputLevelDbBits,
                BitConverter.DoubleToInt64Bits(CaptionRuntimeTelemetry.SilenceFloorDb));
        }
    }

    private async ValueTask ForwardChunkToTranscriberAsync(VadAudioChunk chunk, CancellationToken ct)
    {
        ISpeechTranscriber? transcriber = Volatile.Read(ref _activeTranscriber);
        if (transcriber is null || transcriber.Status != CaptionPipelineStatus.Running)
        {
            return;
        }

        try
        {
            if (transcriber is ISegmentedSpeechTranscriber segmented)
            {
                await segmented.PushAudioChunkAsync(chunk.Samples16kMono, chunk.IsFinal, chunk.SequenceId, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                await transcriber.PushAudio16kMonoAsync(chunk.Samples16kMono, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error pushing audio chunk to transcriber: {ex.Message}");
            TriggerSilentAutoRestart($"Transcriber push failure: {ex.Message}");
        }
    }

    private async Task ExpirationTickerLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(ExpirationTickInterval, _timeProvider, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                _stabilizer.CheckExpiration();
            }
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Expiration ticker error: {ex.Message}");
        }
    }

    private void OnTranscriberSegmentReceived(object? sender, CaptionSegment segment)
    {
        if (_disposed || !_isRunning || !ReferenceEquals(sender, Volatile.Read(ref _activeTranscriber)))
        {
            return;
        }

        // Scarta eventuali segmenti live residui arrivati in volo mentre il video in PGM è in sync 0 ms
        if (Volatile.Read(ref _suppressLiveAudioCapture))
        {
            return;
        }

        if (sender is ISegmentedSpeechTranscriber segmented && segmented.LastInferenceMs > 0)
        {
            Volatile.Write(ref _hasSegmentDrivenInferenceSamples, 1);
            _partialThrottling.RecordInferenceMs(segmented.LastInferenceMs);
        }

        bool useExternalTranslator = _offlineTranslator is { IsAvailable: true } &&
                                     string.IsNullOrWhiteSpace(segment.TranslatedText) &&
                                     EffectiveSettings.TranslateToEnglish;

        if (!useExternalTranslator)
        {
            _stabilizer.ProcessSegment(segment);
            return;
        }

        Channel<CaptionSegment>? channel = Volatile.Read(ref _translationChannel);
        if (channel is null || !channel.Writer.TryWrite(segment))
        {
            _stabilizer.ProcessSegment(segment);
        }
    }

    private async Task TranslationWorkerLoopAsync(ChannelReader<CaptionSegment> reader, CancellationToken ct)
    {
        try
        {
            while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (reader.TryRead(out CaptionSegment? segment))
                {
                    CaptionSegment processed = segment;
                    if (_offlineTranslator is { IsAvailable: true } &&
                        string.IsNullOrWhiteSpace(segment.TranslatedText))
                    {
                        try
                        {
                            string srcLang = segment.DetectedLanguage ?? EffectiveSettings.SourceLanguage;
                            string? translated = await _offlineTranslator
                                .TranslateAsync(segment.Text, srcLang, "en", ct)
                                .ConfigureAwait(false);

                            if (!string.IsNullOrWhiteSpace(translated))
                            {
                                processed = segment with { TranslatedText = translated };
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.Warn("Captions", $"Offline translator error ({_offlineTranslator.ProviderName}): {ex.Message}");
                        }
                    }

                    _stabilizer.ProcessSegment(processed);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale
        }
    }

    private void OnTranscriberStatusChanged(object? sender, CaptionPipelineStatus status)
    {
        if (_disposed || !_isRunning || !ReferenceEquals(sender, Volatile.Read(ref _activeTranscriber)))
        {
            return;
        }

        if (status == CaptionPipelineStatus.Faulted)
        {
            string reason = (sender as NamedPipeSpeechTranscriber)?.LastError ?? "Caption transcriber faulted unexpectedly.";
            if (EffectiveSettings.OperatingMode == CaptionOperatingMode.VideosOnly)
            {
                _logger.Warn("Captions", $"On-demand VideosOnly worker faulted: {reason}");
                _ = Task.Run(() => HandleVideosOnlyWorkerFaultAsync(sender as ISpeechTranscriber, reason));
                return;
            }

            TriggerSilentAutoRestart(reason);
        }
    }

    private async Task HandleVideosOnlyWorkerFaultAsync(ISpeechTranscriber? faultedTranscriber, string reason)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || !ReferenceEquals(_activeTranscriber, faultedTranscriber))
            {
                return;
            }

            CancelVideosOnlyIdleShutdownTimer();
            await StopWorkerOnlyLockedAsync().ConfigureAwait(false);
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Faulted, reason);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void TriggerSilentAutoRestart(string reason)
    {
        if (_disposed || !_isRunning)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _restartInProgress, 1, 0) != 0)
        {
            return;
        }

        CancellationTokenSource? runCts = _runCts;
        if (runCts is null || runCts.IsCancellationRequested)
        {
            Interlocked.Exchange(ref _restartInProgress, 0);
            return;
        }

        // Pulisce subito il testo visibile sullo schermo (emettendo IsCleared ai sink) e passa in Restarting
        ClearVisibleTextAndSetRestarting(reason);

        _restartSupervisorTask = Task.Run(() => RunRestartSupervisorAsync(reason, runCts.Token), CancellationToken.None);
    }

    private void ClearVisibleTextAndSetRestarting(string reason)
    {
        CaptionDisplayState snapshot = _stabilizer.CurrentState;
        if (!snapshot.IsPanicMuted && snapshot.HasVisibleText)
        {
            Interlocked.Increment(ref _suppressDisplayEventForwarding);
            try
            {
                _stabilizer.TriggerPanicClear();
                _stabilizer.ResumeFromPanic();
            }
            finally
            {
                Interlocked.Decrement(ref _suppressDisplayEventForwarding);
            }
        }

        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Restarting, reason);
    }

    private async Task RunRestartSupervisorAsync(string initialReason, CancellationToken runCt)
    {
        string lastError = initialReason;

        try
        {
            // Reset contatore tentativi se il worker era rimasto stabile per >= 60s
            DateTimeOffset? lastStart = _lastHealthyStartUtc;
            if (lastStart.HasValue && (_timeProvider.GetUtcNow() - lastStart.Value) >= _stableRunResetWindow)
            {
                Volatile.Write(ref _consecutiveRestartAttempts, 0);
            }

            while (!runCt.IsCancellationRequested && !_disposed && _isRunning)
            {
                int attempt = Interlocked.Increment(ref _consecutiveRestartAttempts);
                if (attempt > _restartBackoffDelays.Length)
                {
                    string finalError =
                        $"Caption worker exceeded maximum restart attempts ({_restartBackoffDelays.Length}): {lastError}";
                    _logger.Error("Captions", finalError);

                    await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                    try
                    {
                        await StopInternalAsync(setDisabledStatus: false).ConfigureAwait(false);
                        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Faulted, finalError);
                    }
                    finally
                    {
                        _lifecycleGate.Release();
                    }

                    return;
                }

                TimeSpan backoff = _restartBackoffDelays[attempt - 1];
                _logger.Warn(
                    "Captions",
                    $"Restarting caption worker (attempt {attempt}/{_restartBackoffDelays.Length}) in {backoff.TotalSeconds:0.0}s: {lastError}");

                await Task.Delay(backoff, _timeProvider, runCt).ConfigureAwait(false);

                await _lifecycleGate.WaitAsync(runCt).ConfigureAwait(false);
                try
                {
                    if (!_isRunning || runCt.IsCancellationRequested || _disposed)
                    {
                        return;
                    }

                    ISpeechTranscriber? oldTranscriber = _activeTranscriber;
                    _activeTranscriber = null;
                    _preRenderCoordinator.NotifyWorkerStateChanged(false);
                    if (oldTranscriber is not null)
                    {
                        DetachTranscriberEvents(oldTranscriber);
                        await DisposeTranscriberQuietlyAsync(oldTranscriber).ConfigureAwait(false);
                    }

                    CaptionsSettings effective;
                    IReadOnlyList<string>? glossary;
                    lock (_configLock)
                    {
                        effective = _effectiveSettings.Clone();
                        glossary = _effectiveGlossaryHints;
                    }

                    if (!_modelManager.IsModelInstalled(effective.SelectedModelId))
                    {
                        await StopInternalAsync(setDisabledStatus: false).ConfigureAwait(false);
                        _stabilizer.SetPipelineStatus(
                            CaptionPipelineStatus.ModelMissing,
                            $"Caption model '{effective.SelectedModelId}' is no longer available.");
                        return;
                    }

                    ISpeechTranscriber nextTranscriber = _transcriberFactory();
                    try
                    {
                        AttachTranscriberEvents(nextTranscriber);
                        _activeTranscriber = nextTranscriber;
                        await nextTranscriber.StartAsync(effective, glossary, runCt).ConfigureAwait(false);

                        lock (_configLock)
                        {
                            _startedWorkerSettings = effective.Clone();
                            _startedWorkerGlossary = glossary;
                        }

                        _partialThrottling.Reset();
                        Volatile.Write(ref _hasSegmentDrivenInferenceSamples, 0);
                        _lastHealthyStartUtc = _timeProvider.GetUtcNow();
                        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
                        _preRenderCoordinator.NotifyWorkerStateChanged(true);
                        _logger.Info("Captions", $"Caption worker recovered successfully on attempt {attempt}.");
                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        DetachTranscriberEvents(nextTranscriber);
                        _activeTranscriber = null;
                        await DisposeTranscriberQuietlyAsync(nextTranscriber).ConfigureAwait(false);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        DetachTranscriberEvents(nextTranscriber);
                        _activeTranscriber = null;
                        await DisposeTranscriberQuietlyAsync(nextTranscriber).ConfigureAwait(false);
                        lastError = ex.Message;
                        _logger.Warn("Captions", $"Caption worker restart attempt {attempt} failed: {lastError}");
                        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Restarting, lastError);
                    }
                }
                finally
                {
                    _lifecycleGate.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stop manuale durante backoff
        }
        finally
        {
            Interlocked.Exchange(ref _restartInProgress, 0);
        }
    }

    private async Task ReloadTranscriberAsync(CaptionsSettings effective, IReadOnlyList<string>? glossary)
    {
        if (_disposed)
        {
            return;
        }

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isRunning || _disposed)
            {
                return;
            }

            ISpeechTranscriber? oldTranscriber = _activeTranscriber;
            _activeTranscriber = null;
            _preRenderCoordinator.NotifyWorkerStateChanged(false);
            if (oldTranscriber is not null)
            {
                DetachTranscriberEvents(oldTranscriber);
                await DisposeTranscriberQuietlyAsync(oldTranscriber).ConfigureAwait(false);
            }

            CancellationToken runCt = _runCts?.Token ?? CancellationToken.None;
            ISpeechTranscriber nextTranscriber = _transcriberFactory();
            try
            {
                AttachTranscriberEvents(nextTranscriber);
                _activeTranscriber = nextTranscriber;
                await nextTranscriber.StartAsync(effective, glossary, runCt).ConfigureAwait(false);
                lock (_configLock)
                {
                    _startedWorkerSettings = effective.Clone();
                    _startedWorkerGlossary = glossary;
                }

                _partialThrottling.Reset();
                Volatile.Write(ref _hasSegmentDrivenInferenceSamples, 0);
                _lastHealthyStartUtc = _timeProvider.GetUtcNow();
                _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
                _preRenderCoordinator.NotifyWorkerStateChanged(true);
            }
            catch (Exception ex)
            {
                DetachTranscriberEvents(nextTranscriber);
                _activeTranscriber = null;
                lock (_configLock)
                {
                    _startedWorkerSettings = null;
                    _startedWorkerGlossary = null;
                }

                await DisposeTranscriberQuietlyAsync(nextTranscriber).ConfigureAwait(false);
                _logger.Warn("Captions", $"Failed reloading transcriber for cue override: {ex.Message}");
                if (effective.OperatingMode == CaptionOperatingMode.VideosOnly)
                {
                    _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Faulted, $"Reload failure: {ex.Message}");
                }
                else
                {
                    TriggerSilentAutoRestart($"Reload failure: {ex.Message}");
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopInternalAsync(bool setDisabledStatus)
    {
        _isRunning = false;
        CancelVideosOnlyIdleShutdownTimer();

        await StopLiveAudioPipelineOnlyLockedAsync().ConfigureAwait(false);
        await StopWorkerOnlyLockedAsync().ConfigureAwait(false);

        lock (_configLock)
        {
            _startedOperatingMode = null;
        }

        if (setDisabledStatus)
        {
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Disabled, lastError: null);
        }
    }

    private async Task StopAudioPumpOnlyLockedAsync()
    {
        CancellationTokenSource? audioPumpCts = _audioPumpCts;
        _audioPumpCts = null;
        if (audioPumpCts is not null)
        {
            try
            {
                audioPumpCts.Cancel();
            }
            catch
            {
                // Ignora
            }
        }

        await AwaitQuietlyAsync(_audioPumpTask, 1000).ConfigureAwait(false);
        _audioPumpTask = null;
        audioPumpCts?.Dispose();
    }

    private async Task StopLiveAudioPipelineOnlyLockedAsync()
    {
        _partialThrottling.Reset();
        Volatile.Write(ref _hasSegmentDrivenInferenceSamples, 0);
        Volatile.Write(ref _isSpeechActive, 0);
        Volatile.Write(
            ref _currentInputLevelDbBits,
            BitConverter.DoubleToInt64Bits(CaptionRuntimeTelemetry.SilenceFloorDb));

        DebugWavCaptureSink? pendingDebugSink = Interlocked.Exchange(ref _activeDebugWavSink, null);
        pendingDebugSink?.Cancel();

        CancellationTokenSource? runCts = _runCts;
        _runCts = null;

        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch
            {
                // Ignora
            }
        }

        Channel<CaptionSegment>? transChannel = Interlocked.Exchange(ref _translationChannel, null);
        transChannel?.Writer.TryComplete();

        await StopAudioPumpOnlyLockedAsync().ConfigureAwait(false);
        StopAudioSourceLocked();

        lock (_configLock)
        {
            _startedLiveAudioMode = null;
            _startedDedicatedDeviceId = null;
        }

        await AwaitQuietlyAsync(_expirationTickerTask, 1000).ConfigureAwait(false);
        await AwaitQuietlyAsync(_translationWorkerTask, 1000).ConfigureAwait(false);

        _expirationTickerTask = null;
        _translationWorkerTask = null;

        runCts?.Dispose();
    }

    private async Task StopWorkerOnlyLockedAsync()
    {
        _preRenderCoordinator.NotifyWorkerStateChanged(false);

        ISpeechTranscriber? transcriber = _activeTranscriber;
        _activeTranscriber = null;
        lock (_configLock)
        {
            _startedWorkerSettings = null;
            _startedWorkerGlossary = null;
        }

        if (transcriber is not null)
        {
            DetachTranscriberEvents(transcriber);
            await DisposeTranscriberQuietlyAsync(transcriber).ConfigureAwait(false);
        }
    }

    private void OnPreRenderPendingWorkDetected(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        TryTriggerVideosOnlyOnDemandWorker();
    }

    private void OnPreRenderAllWorkCompleted(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (EffectiveSettings.OperatingMode != CaptionOperatingMode.VideosOnly)
        {
            return;
        }

        if (Volatile.Read(ref _activeTranscriber) is not null)
        {
            ScheduleVideosOnlyWorkerIdleShutdown();
        }
    }

    private bool CanAutoStartVideosOnlyWorker()
    {
        if (_disposed || EffectiveSettings.OperatingMode != CaptionOperatingMode.VideosOnly)
        {
            return false;
        }

        if (Volatile.Read(ref _videosOnlyExplicitlyStopped) != 0)
        {
            return false;
        }

        return _isRunning || _stabilizer.CurrentState.IsOnAir;
    }

    private void TryTriggerVideosOnlyOnDemandWorker()
    {
        if (!CanAutoStartVideosOnlyWorker())
        {
            return;
        }

        if (!_preRenderCoordinator.HasPendingTargetsWithoutTrack())
        {
            return;
        }

        CancelVideosOnlyIdleShutdownTimer();

        if (IsWorkerRunning)
        {
            _preRenderCoordinator.NotifyWorkerStateChanged(true);
            return;
        }

        if (Interlocked.CompareExchange(ref _onDemandWorkerStartQueued, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(EnsureVideosOnlyOnDemandWorkerStartedAsync);
    }

    private async Task EnsureVideosOnlyOnDemandWorkerStartedAsync()
    {
        try
        {
            await _lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!CanAutoStartVideosOnlyWorker() || !_preRenderCoordinator.HasPendingTargetsWithoutTrack())
                {
                    return;
                }

                CancelVideosOnlyIdleShutdownTimer();

                if (_activeTranscriber is { Status: CaptionPipelineStatus.Running })
                {
                    _preRenderCoordinator.NotifyWorkerStateChanged(true);
                    return;
                }

                CaptionsSettings effective;
                IReadOnlyList<string>? glossary;
                lock (_configLock)
                {
                    effective = _effectiveSettings.Clone();
                    glossary = _effectiveGlossaryHints;
                    _startedOperatingMode = CaptionOperatingMode.VideosOnly;
                }

                _isRunning = true;
                await StartOnDemandWorkerForVideosOnlyLockedAsync(effective, glossary, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"VideosOnly on-demand worker trigger error: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _onDemandWorkerStartQueued, 0);
        }
    }

    private async Task StartOnDemandWorkerForVideosOnlyLockedAsync(
        CaptionsSettings effective,
        IReadOnlyList<string>? glossary,
        CancellationToken ct)
    {
        if (!_modelManager.IsModelInstalled(effective.SelectedModelId))
        {
            string missingMsg = $"Caption model '{effective.SelectedModelId}' is not installed.";
            _logger.Warn("Captions", missingMsg);
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.ModelMissing, missingMsg);
            return;
        }

        _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Starting, lastError: null);

        ISpeechTranscriber transcriber = _transcriberFactory();
        try
        {
            AttachTranscriberEvents(transcriber);
            _activeTranscriber = transcriber;
            await transcriber.StartAsync(effective, glossary, ct).ConfigureAwait(false);

            lock (_configLock)
            {
                _startedWorkerSettings = effective.Clone();
                _startedWorkerGlossary = glossary;
            }

            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running, lastError: null);
            _preRenderCoordinator.NotifyWorkerStateChanged(true);
            _logger.Info(
                "Captions",
                $"VideosOnly on-demand worker started (model={effective.SelectedModelId}, lang={effective.SourceLanguage}, translate={effective.TranslateToEnglish}, mode={effective.InferenceMode}).");
        }
        catch (Exception ex)
        {
            DetachTranscriberEvents(transcriber);
            _activeTranscriber = null;
            lock (_configLock)
            {
                _startedWorkerSettings = null;
                _startedWorkerGlossary = null;
            }

            await DisposeTranscriberQuietlyAsync(transcriber).ConfigureAwait(false);
            string err = $"Failed to start on-demand captions worker: {ex.Message}";
            _logger.Error("Captions", err, ex);
            _stabilizer.SetPipelineStatus(CaptionPipelineStatus.Faulted, err);
        }
    }

    private void ScheduleVideosOnlyWorkerIdleShutdown()
    {
        CancellationTokenSource idleCts;
        CancellationToken ct;
        lock (_idleTimerLock)
        {
            if (_disposed)
            {
                return;
            }

            CancelIdleTimerLocked();
            idleCts = new CancellationTokenSource();
            ct = idleCts.Token;
            _workerIdleShutdownCts = idleCts;
        }

        _ = Task.Run(() => RunVideosOnlyWorkerIdleShutdownAsync(idleCts, ct));
    }

    private void CancelVideosOnlyIdleShutdownTimer()
    {
        lock (_idleTimerLock)
        {
            CancelIdleTimerLocked();
        }
    }

    private void CancelIdleTimerLocked()
    {
        CancellationTokenSource? existing = _workerIdleShutdownCts;
        _workerIdleShutdownCts = null;
        if (existing is null)
        {
            return;
        }

        try
        {
            existing.Cancel();
        }
        catch
        {
            // Ignora
        }
    }

    private async Task RunVideosOnlyWorkerIdleShutdownAsync(CancellationTokenSource idleCts, CancellationToken ct)
    {
        try
        {
            await Task.Delay(_videosOnlyWorkerIdleTimeout, _timeProvider, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed)
            {
                return;
            }

            await _lifecycleGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (ct.IsCancellationRequested || _disposed)
                {
                    return;
                }

                if (EffectiveSettings.OperatingMode != CaptionOperatingMode.VideosOnly ||
                    _preRenderCoordinator.HasPendingPreRenderWork())
                {
                    return;
                }

                if (_activeTranscriber is null)
                {
                    return;
                }

                _logger.Info(
                    "Captions",
                    $"VideosOnly idle grace period ({_videosOnlyWorkerIdleTimeout.TotalSeconds:0}s) elapsed — shutting down on-demand worker to free RAM/VRAM.");
                await StopWorkerOnlyLockedAsync().ConfigureAwait(false);
            }
            finally
            {
                _lifecycleGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Nuovo job arrivato o pipeline fermata
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"VideosOnly idle worker shutdown error: {ex.Message}");
        }
        finally
        {
            lock (_idleTimerLock)
            {
                if (ReferenceEquals(_workerIdleShutdownCts, idleCts))
                {
                    _workerIdleShutdownCts = null;
                }
            }

            try
            {
                idleCts.Dispose();
            }
            catch
            {
                // Ignora
            }
        }
    }

    private void OnStabilizerDisplayStateChanged(object? sender, CaptionDisplayState state)
    {
        if (Volatile.Read(ref _suppressDisplayEventForwarding) > 0)
        {
            return;
        }

        try
        {
            DisplayStateChanged?.Invoke(this, state);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in DisplayStateChanged listener: {ex.Message}");
        }
    }

    private void OnStabilizerBroadcastEventEmitted(object? sender, CaptionBroadcastEvent evt)
    {
        if (_broadcastSinks.IsEmpty)
        {
            return;
        }

        foreach (KeyValuePair<long, ICaptionBroadcastSink> entry in _broadcastSinks)
        {
            ICaptionBroadcastSink sink = entry.Value;
            DispatchToSinkIsolated(sink, evt);
        }
    }

    private void DispatchToSinkIsolated(ICaptionBroadcastSink sink, CaptionBroadcastEvent evt)
    {
        try
        {
            ValueTask task = sink.PublishAsync(evt, CancellationToken.None);
            if (!task.IsCompletedSuccessfully)
            {
                _ = ObserveSinkTaskAsync(task, sink.SinkName);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Broadcast sink '{sink.SinkName}' failed synchronously: {ex.Message}");
        }
    }

    private async Task ObserveSinkTaskAsync(ValueTask task, string sinkName)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Broadcast sink '{sinkName}' failed asynchronously: {ex.Message}");
        }
    }

    private (CaptionsSettings Effective, IReadOnlyList<string>? GlossaryHints) ComputeEffectiveConfigurationLocked()
    {
        CaptionsSettings effective = _baseSettings.Clone().Normalize();
        IReadOnlyList<string>? glossary = null;

        if (_projectOverrides is not null)
        {
            if (!string.IsNullOrWhiteSpace(_projectOverrides.SourceLanguage))
            {
                effective.SourceLanguage = _projectOverrides.SourceLanguage;
            }

            if (_projectOverrides.TranslateToEnglish.HasValue)
            {
                effective.TranslateToEnglish = _projectOverrides.TranslateToEnglish.Value;
            }

            if (_projectOverrides.PositionPreset.HasValue)
            {
                effective.PositionPreset = _projectOverrides.PositionPreset.Value;
            }

            if (_projectOverrides.CustomGlossary is { Count: > 0 })
            {
                glossary = _projectOverrides.CustomGlossary.ToArray();
            }
        }

        effective.Normalize();
        return (effective, glossary);
    }

    private static ProjectCaptionsOverrides? CloneOverrides(ProjectCaptionsOverrides? source)
    {
        if (source is null)
        {
            return null;
        }

        return new ProjectCaptionsOverrides
        {
            SourceLanguage = source.SourceLanguage,
            TranslateToEnglish = source.TranslateToEnglish,
            PositionPreset = source.PositionPreset,
            CustomGlossary = source.CustomGlossary is null ? null : new List<string>(source.CustomGlossary)
        }.Normalize();
    }

    private void AttachTranscriberEvents(ISpeechTranscriber transcriber)
    {
        transcriber.SegmentReceived += OnTranscriberSegmentReceived;
        transcriber.StatusChanged += OnTranscriberStatusChanged;
    }

    private void DetachTranscriberEvents(ISpeechTranscriber transcriber)
    {
        transcriber.SegmentReceived -= OnTranscriberSegmentReceived;
        transcriber.StatusChanged -= OnTranscriberStatusChanged;
    }

    private async Task DisposeTranscriberQuietlyAsync(ISpeechTranscriber transcriber)
    {
        try
        {
            await transcriber.StopAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignora
        }

        try
        {
            await transcriber.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignora
        }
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
            // Ignora
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stabilizer.DisplayStateChanged -= OnStabilizerDisplayStateChanged;
        _stabilizer.BroadcastEventEmitted -= OnStabilizerBroadcastEventEmitted;
        _preRenderCoordinator.SourceStatusChanged -= OnPreRenderSourceStatusChanged;
        _preRenderCoordinator.PendingWorkDetected -= OnPreRenderPendingWorkDetected;
        _preRenderCoordinator.AllWorkCompleted -= OnPreRenderAllWorkCompleted;
        CancelVideosOnlyIdleShutdownTimer();

        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync(setDisabledStatus: false).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }

        await _preRenderCoordinator.DisposeAsync().ConfigureAwait(false);
        await AwaitQuietlyAsync(_restartSupervisorTask, 1000).ConfigureAwait(false);
        _broadcastSinks.Clear();
        _lifecycleGate.Dispose();
    }

    private ITimedWindowSpeechTranscriber? GetActiveTimedTranscriber()
    {
        if (!_isRunning || _disposed)
        {
            return null;
        }

        ISpeechTranscriber? active = Volatile.Read(ref _activeTranscriber);
        return active is ITimedWindowSpeechTranscriber timed && active.Status == CaptionPipelineStatus.Running
            ? timed
            : null;
    }

    private void RegisterTargetDisplayName(VideoCaptionTarget? target)
    {
        if (target is null || string.IsNullOrWhiteSpace(target.SourceId))
        {
            return;
        }

        string id = target.SourceId.Trim();
        string name = string.IsNullOrWhiteSpace(target.DisplayName) ? id : target.DisplayName.Trim();
        _targetDisplayNames[id] = name;
    }

    private void OnPreRenderSourceStatusChanged(object? sender, VideoCaptionStatusSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            VideoCaptionStatusChanged?.Invoke(this, snapshot);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Error in VideoCaptionStatusChanged listener: {ex.Message}");
        }
    }

    private static string? FormatActivePreRenderSummary(VideoCaptionStatusSnapshot? job)
    {
        if (job is null || job.State != VideoCaptionPreRenderState.PreRendering)
        {
            return null;
        }

        string role = job.ActiveRole switch
        {
            VideoCaptionTargetRole.Pgm => "PGM",
            VideoCaptionTargetRole.Pvw => "PVW",
            VideoCaptionTargetRole.Standby => "STANDBY",
            _ => "VIDEO"
        };

        string name = string.IsNullOrWhiteSpace(job.DisplayName) ? job.SourceId : job.DisplayName;
        int pct = Math.Clamp((int)Math.Round(job.Progress01 * 100.0), 0, 100);
        if (job.TotalDuration > TimeSpan.Zero)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{role}: {name} · {pct}% ({FormatMmSs(job.CoveredDuration)} / {FormatMmSs(job.TotalDuration)})");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{role}: {name} · {pct}%");
    }

    private static string FormatMmSs(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private sealed class SinkRegistration : IDisposable
    {
        private CaptionPipelineService? _owner;
        private readonly long _id;

        public SinkRegistration(CaptionPipelineService owner, long id)
        {
            _owner = owner;
            _id = id;
        }

        public void Dispose()
        {
            CaptionPipelineService? owner = Interlocked.Exchange(ref _owner, null);
            owner?._broadcastSinks.TryRemove(_id, out _);
        }
    }

    /// <summary>
    /// Controllore con media mobile e isteresi sulla sospensione dei sottotitoli parziali live:
    /// sospende quando la media mobile supera <c>suspendAboveMs</c> (1300 ms) e riattiva
    /// solo quando scende sotto <c>resumeBelowMs</c> (1050 ms), eliminando oscillazioni attorno a 1200 ms.
    /// </summary>
    private sealed class PartialThrottlingHysteresis
    {
        private readonly object _sync = new();
        private readonly int _suspendAboveMs;
        private readonly int _resumeBelowMs;
        private readonly int[] _window;

        private int _writeIndex;
        private int _count;
        private long _sum;
        private double _movingAverageMs;
        private bool _isSuppressed;

        public PartialThrottlingHysteresis(int suspendAboveMs, int resumeBelowMs, int windowSize)
        {
            _suspendAboveMs = suspendAboveMs;
            _resumeBelowMs = resumeBelowMs;
            _window = new int[Math.Max(1, windowSize)];
        }

        public bool IsSuppressed
        {
            get
            {
                lock (_sync)
                {
                    return _isSuppressed;
                }
            }
        }

        public double MovingAverageMs
        {
            get
            {
                lock (_sync)
                {
                    return _movingAverageMs;
                }
            }
        }

        public bool RecordInferenceMs(int inferenceMs)
        {
            if (inferenceMs <= 0)
            {
                return IsSuppressed;
            }

            lock (_sync)
            {
                if (_count < _window.Length)
                {
                    _window[_writeIndex] = inferenceMs;
                    _sum += inferenceMs;
                    _count++;
                }
                else
                {
                    _sum -= _window[_writeIndex];
                    _window[_writeIndex] = inferenceMs;
                    _sum += inferenceMs;
                }

                _writeIndex = (_writeIndex + 1) % _window.Length;
                _movingAverageMs = (double)_sum / _count;
                ApplyHysteresisLocked(_movingAverageMs);
                return _isSuppressed;
            }
        }

        /// <summary>
        /// Valutazione di fallback usata solo prima che arrivi il primo evento SegmentReceived
        /// (es. test double che espone LastInferenceMs senza emettere eventi).
        /// </summary>
        public bool EvaluateFallbackWithoutSegments(int inferenceMs)
        {
            if (inferenceMs <= 0)
            {
                return IsSuppressed;
            }

            lock (_sync)
            {
                _movingAverageMs = inferenceMs;
                ApplyHysteresisLocked(inferenceMs);
                return _isSuppressed;
            }
        }

        public void Reset()
        {
            lock (_sync)
            {
                Array.Clear(_window);
                _writeIndex = 0;
                _count = 0;
                _sum = 0;
                _movingAverageMs = 0.0;
                _isSuppressed = false;
            }
        }

        private void ApplyHysteresisLocked(double avgMs)
        {
            if (!_isSuppressed && avgMs > _suspendAboveMs)
            {
                _isSuppressed = true;
            }
            else if (_isSuppressed && avgMs < _resumeBelowMs)
            {
                _isSuppressed = false;
            }
        }
    }
}
