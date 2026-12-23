using System.Diagnostics;
using Avalonia.Threading;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.Services;

/// <summary>
/// Contratto interno verso il coordinatore di regia (<c>MainWindowViewModel</c>)
/// utilizzato da <see cref="CueExecutionBridge"/> senza introdurre dipendenze UI in Core/Engine.
/// </summary>
internal interface ICueBridgeHost
{
    InputSource? ProgramSource { get; }
    int FadeDurationMs { get; }
    int DskFadeDurationMs { get; }

    bool IsSourceAvailableOnUi(string sourceId);
    InputSource? FindSourceByIdOnUi(string sourceId);
    void ApplyCuePreview(InputSource source);
    void ApplyCueVideoTransition(InputSource targetSource, CueTransitionMode transition, int? durationMs);
    void ApplyCueMediaStartMode(string sourceId, CueMediaStartMode startMode);
    void ApplyCueMediaEndBehavior(string sourceId, CueEndOfMediaBehavior endBehavior);
    void ApplyCueDskAction(CueOverlayAction action);
    void ApplyCuePipAction(CueOverlayAction action);
    void ApplyCueCaptionsAction(CueCaptionsAction action);
    IReadOnlyList<string> GetTargetBgmTrackIds(bool includeFirstTrackWhenNonePlaying);
    double GetBgmTrackVolumeDb(string trackId);
    void SyncBgmTrackVolumeUi(string trackId, double volumeDb);
    void ApplyCueStageMessage(string stageMessage);
    void ApplyCueStageTimerCommand(CueStageTimerCommand command, int? durationSec);
    void CompleteCueExecutionUi(CueItem cue);
}

/// <summary>
/// Ponte operativo tra <see cref="ShowCueEngine"/> e la regia KHvision.
/// Mantiene una guardia rientrante (<see cref="IsExecutingCue"/>) che impedisce falsi
/// <c>ManualOverride</c> quando le azioni sono eseguite dalla scaletta stessa.
/// </summary>
internal sealed class CueExecutionBridge : ICueExecutionBridge, IDisposable
{
    private const double DefaultDuckDb = -14.0;
    private const int DefaultDuckFadeMs = 600;
    private const int DefaultBgmFadeMs = 1500;

    private readonly ICueBridgeHost _host;
    private readonly IAudioEngine _audioEngine;
    private readonly IAppLogger _logger;
    private readonly object _rampLock = new();
    private readonly Dictionary<string, double> _preDuckVolumesDb = new(StringComparer.Ordinal);

    private int _cueExecutionDepth;
    private CancellationTokenSource? _bgmRampCts;
    private bool _disposed;

    public CueExecutionBridge(
        ICueBridgeHost host,
        IAudioEngine audioEngine,
        IAppLogger logger)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _audioEngine = audioEngine ?? throw new ArgumentNullException(nameof(audioEngine));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// True mentre il bridge sta eseguendo un Cue o precaricando l'anteprima PVW.
    /// Quando &gt; 0, i comandi della console NON devono emettere <c>NotifyManualOverride</c>.
    /// </summary>
    public bool IsExecutingCue => Volatile.Read(ref _cueExecutionDepth) > 0;

    /// <summary>
    /// Apre uno scope rientrante che incrementa il contatore interno di esecuzione Cue.
    /// </summary>
    public IDisposable BeginInternalScope() => new ExecutionScope(this);

    public bool IsSourceAvailable(string sourceId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceId))
        {
            return false;
        }

        string normalized = sourceId.Trim();
        if (Dispatcher.UIThread.CheckAccess())
        {
            return _host.IsSourceAvailableOnUi(normalized);
        }

        return Dispatcher.UIThread.Invoke(() => _host.IsSourceAvailableOnUi(normalized));
    }

    public async Task PreloadPreviewAsync(string sourceId, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        ct.ThrowIfCancellationRequested();
        string normalized = sourceId.Trim();

        await RunOnUiThreadAsync(() =>
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            using (BeginInternalScope())
            {
                InputSource? source = _host.FindSourceByIdOnUi(normalized);
                if (source is not null)
                {
                    _host.ApplyCuePreview(source);
                }
            }
        }).ConfigureAwait(false);
    }

    public async Task<CueExecutionOutcome> ExecuteCueAsync(CueItem cue, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cue);
        ct.ThrowIfCancellationRequested();

        if (_disposed)
        {
            return new CueExecutionOutcome(Succeeded: false, ErrorMessage: LocalizationService.Instance.Get("Cue_Bridge_Closed"));
        }

        return await RunOnUiThreadAsync(() => ExecuteCueOnUiThread(cue, ct)).ConfigureAwait(false);
    }

    public void ResetBgmDuckState()
    {
        CancelActiveBgmRamp();
        lock (_rampLock)
        {
            _preDuckVolumesDb.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelActiveBgmRamp();
    }

    private CueExecutionOutcome ExecuteCueOnUiThread(CueItem cue, CancellationToken ct)
    {
        if (_disposed || ct.IsCancellationRequested)
        {
            return new CueExecutionOutcome(Succeeded: false, ErrorMessage: LocalizationService.Instance.Get("Cue_Bridge_Canceled"));
        }

        using (BeginInternalScope())
        {
            try
            {
                // 1. Cue NoteOnly: non tocca video/audio/DSK/PiP, aggiorna solo messaggio palco opzionale
                if (cue.Type == CueItemType.NoteOnly)
                {
                    if (cue.Stage is not null)
                    {
                        if (cue.Stage.StageMessage is not null)
                        {
                            _host.ApplyCueStageMessage(cue.Stage.StageMessage);
                        }

                        if (cue.Stage.TimerCommand != CueStageTimerCommand.NoChange)
                        {
                            _host.ApplyCueStageTimerCommand(cue.Stage.TimerCommand, cue.Stage.TimerDurationSec);
                        }
                    }

                    _host.CompleteCueExecutionUi(cue);
                    return new CueExecutionOutcome(Succeeded: true);
                }

                // 2. Audio / BGM (rampe fluide e non bloccanti con cancellazione rampe precedenti)
                if (cue.Audio is { BgmMode: not CueBgmMode.NoChange } audioAction)
                {
                    ExecuteBgmActionOnUiThread(audioAction);
                }

                // 3. Video (PVW -> CUT/FADE + MediaStartMode sincronizzato)
                if (cue.Video is not null)
                {
                    ExecuteVideoActionOnUiThread(cue.Video);
                }

                // 4. DSK Overlay
                if (cue.Dsk is { Mode: not CueOverlayMode.NoChange } dskAction)
                {
                    _host.ApplyCueDskAction(dskAction);
                }

                // 5. PiP / LIS Overlay
                if (cue.Pip is { Mode: not CueOverlayMode.NoChange } pipAction)
                {
                    _host.ApplyCuePipAction(pipAction);
                }

                // 5b. Offline Live Captions (OnAir / OffAir / PanicClear + eventuali override lingua)
                if (cue.Captions is not null &&
                    (cue.Captions.Mode != CueCaptionsMode.NoChange ||
                     cue.Captions.SourceLanguageOverride is not null ||
                     cue.Captions.TranslateToEnglishOverride.HasValue))
                {
                    _host.ApplyCueCaptionsAction(cue.Captions);
                }

                // 6. Stage Monitor (messaggio relatore e aggancio timer pronto per Step 7C)
                if (cue.Stage is not null)
                {
                    if (cue.Stage.StageMessage is not null)
                    {
                        _host.ApplyCueStageMessage(cue.Stage.StageMessage);
                    }

                    if (cue.Stage.TimerCommand != CueStageTimerCommand.NoChange)
                    {
                        _host.ApplyCueStageTimerCommand(cue.Stage.TimerCommand, cue.Stage.TimerDurationSec);
                    }
                }

                _host.CompleteCueExecutionUi(cue);
                _logger.Info("Cue", $"Cue #{cue.Number} '{cue.Title}' eseguito correttamente");
                return new CueExecutionOutcome(Succeeded: true);
            }
            catch (Exception ex)
            {
                _logger.Error("Cue", $"Errore esecuzione Cue #{cue.Number} '{cue.Title}'", ex);
                return new CueExecutionOutcome(Succeeded: false, ErrorMessage: ex.Message);
            }
        }
    }

    private void ExecuteVideoActionOnUiThread(CueVideoAction video)
    {
        InputSource? targetSource = !string.IsNullOrWhiteSpace(video.TargetSourceId)
            ? _host.FindSourceByIdOnUi(video.TargetSourceId.Trim())
            : null;

        if (targetSource is not null && video.Transition != CueTransitionMode.NoChange)
        {
            _host.ApplyCueVideoTransition(targetSource, video.Transition, video.TransitionDurationMs);
        }

        InputSource? mediaTarget = targetSource ?? _host.ProgramSource;
        if (mediaTarget is { Kind: SourceKind.Media })
        {
            if (video.EndOfMedia is { Behavior: not CueEndOfMediaBehavior.None } endOfMedia)
            {
                _host.ApplyCueMediaEndBehavior(mediaTarget.Id, endOfMedia.Behavior);
            }

            if (video.MediaStartMode != CueMediaStartMode.NoChange)
            {
                _host.ApplyCueMediaStartMode(mediaTarget.Id, video.MediaStartMode);
            }
        }
    }

    private void ExecuteBgmActionOnUiThread(CueAudioAction audio)
    {
        switch (audio.BgmMode)
        {
            case CueBgmMode.Play:
            {
                CancelActiveBgmRamp();
                IReadOnlyList<string> tracks = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: true);
                foreach (string trackId in tracks)
                {
                    _audioEngine.BgmPlay(trackId);
                }

                break;
            }

            case CueBgmMode.FadeIn:
            {
                CancelActiveBgmRamp();
                int fadeMs = Math.Clamp(audio.BgmFadeMs ?? DefaultBgmFadeMs, 50, 10_000);
                IReadOnlyList<string> tracks = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: true);
                foreach (string trackId in tracks)
                {
                    _audioEngine.BgmFadeIn(trackId, fadeMs);
                }

                break;
            }

            case CueBgmMode.FadeOut:
            {
                CancelActiveBgmRamp();
                int fadeMs = Math.Clamp(audio.BgmFadeMs ?? DefaultBgmFadeMs, 50, 10_000);
                IReadOnlyList<string> tracks = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: false);
                foreach (string trackId in tracks)
                {
                    _audioEngine.BgmFadeOut(trackId, fadeMs);
                }

                break;
            }

            case CueBgmMode.Stop:
            {
                CancelActiveBgmRamp();
                IReadOnlyList<string> tracks = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: false);
                foreach (string trackId in tracks)
                {
                    _audioEngine.BgmStop(trackId);
                }

                break;
            }

            case CueBgmMode.Duck:
            {
                double targetDb = Math.Clamp(audio.TargetDuckDb ?? DefaultDuckDb, -60.0, 6.0);
                int fadeMs = Math.Clamp(audio.BgmFadeMs ?? DefaultDuckFadeMs, 0, 10_000);
                IReadOnlyList<string> tracks = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: true);
                if (tracks.Count == 0)
                {
                    return;
                }

                var rampItems = new List<(string TrackId, double FromDb, double ToDb)>(tracks.Count);
                lock (_rampLock)
                {
                    foreach (string trackId in tracks)
                    {
                        double currentDb = _host.GetBgmTrackVolumeDb(trackId);
                        if (!_preDuckVolumesDb.ContainsKey(trackId))
                        {
                            _preDuckVolumesDb[trackId] = currentDb;
                        }

                        rampItems.Add((trackId, currentDb, targetDb));
                    }
                }

                StartBgmVolumeRamp(rampItems, fadeMs);
                break;
            }

            case CueBgmMode.RestoreVolume:
            {
                int fadeMs = Math.Clamp(audio.BgmFadeMs ?? DefaultDuckFadeMs, 0, 10_000);
                var rampItems = new List<(string TrackId, double FromDb, double ToDb)>();

                lock (_rampLock)
                {
                    if (_preDuckVolumesDb.Count > 0)
                    {
                        foreach (KeyValuePair<string, double> kvp in _preDuckVolumesDb)
                        {
                            double currentDb = _host.GetBgmTrackVolumeDb(kvp.Key);
                            rampItems.Add((kvp.Key, currentDb, kvp.Value));
                        }

                        _preDuckVolumesDb.Clear();
                    }
                    else
                    {
                        IReadOnlyList<string> playing = _host.GetTargetBgmTrackIds(includeFirstTrackWhenNonePlaying: false);
                        foreach (string trackId in playing)
                        {
                            double currentDb = _host.GetBgmTrackVolumeDb(trackId);
                            rampItems.Add((trackId, currentDb, 0.0));
                        }
                    }
                }

                if (rampItems.Count > 0)
                {
                    StartBgmVolumeRamp(rampItems, fadeMs);
                }

                break;
            }
        }
    }

    private void StartBgmVolumeRamp(
        IReadOnlyList<(string TrackId, double FromDb, double ToDb)> items,
        int durationMs)
    {
        CancellationTokenSource nextCts = new();
        CancellationTokenSource? previousCts;

        lock (_rampLock)
        {
            previousCts = _bgmRampCts;
            _bgmRampCts = nextCts;
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch
            {
                // Ignora cancellazione già completata
            }

            previousCts.Dispose();
        }

        if (durationMs <= 20)
        {
            foreach (var (trackId, _, toDb) in items)
            {
                _audioEngine.BgmSetVolumeDb(trackId, toDb);
                _host.SyncBgmTrackVolumeUi(trackId, toDb);
            }

            return;
        }

        CancellationToken token = nextCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                Stopwatch sw = Stopwatch.StartNew();
                while (!token.IsCancellationRequested && !_disposed)
                {
                    double t = Math.Clamp(sw.Elapsed.TotalMilliseconds / durationMs, 0.0, 1.0);
                    foreach (var (trackId, fromDb, toDb) in items)
                    {
                        double db = fromDb + ((toDb - fromDb) * t);
                        _audioEngine.BgmSetVolumeDb(trackId, db);
                    }

                    if (t >= 1.0)
                    {
                        break;
                    }

                    await Task.Delay(20, token).ConfigureAwait(false);
                }

                if (!token.IsCancellationRequested && !_disposed)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed || token.IsCancellationRequested)
                        {
                            return;
                        }

                        foreach (var (trackId, _, toDb) in items)
                        {
                            _host.SyncBgmTrackVolumeUi(trackId, toDb);
                        }
                    }, DispatcherPriority.Background);
                }
            }
            catch (OperationCanceledException)
            {
                // Rampa sostituita da un nuovo Cue
            }
            catch (Exception ex)
            {
                _logger.Warn("Cue", $"Errore rampa audio BGM: {ex.Message}");
            }
        }, token);
    }

    private void CancelActiveBgmRamp()
    {
        CancellationTokenSource? oldCts;
        lock (_rampLock)
        {
            oldCts = _bgmRampCts;
            _bgmRampCts = null;
        }

        if (oldCts is not null)
        {
            try
            {
                oldCts.Cancel();
            }
            catch
            {
                // Ignora
            }

            oldCts.Dispose();
        }
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal).GetTask();
    }

    private static Task<T> RunOnUiThreadAsync<T>(Func<T> func)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return Task.FromResult(func());
        }

        return Dispatcher.UIThread.InvokeAsync(func, DispatcherPriority.Normal).GetTask();
    }

    private sealed class ExecutionScope : IDisposable
    {
        private readonly CueExecutionBridge _owner;
        private int _disposedFlag;

        public ExecutionScope(CueExecutionBridge owner)
        {
            _owner = owner;
            Interlocked.Increment(ref _owner._cueExecutionDepth);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposedFlag, 1) == 0)
            {
                Interlocked.Decrement(ref _owner._cueExecutionDepth);
            }
        }
    }
}
