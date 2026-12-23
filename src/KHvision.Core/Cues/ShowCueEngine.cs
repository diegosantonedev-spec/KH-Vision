using KHvision.Core.Localization;

namespace KHvision.Core.Cues;

/// <summary>
/// Macchina a stati deterministica cue-driven per la regia live KHvision.
/// Zero dipendenze da UI, GPU o audio; thread-safe con serializzazione delle operazioni asincrone
/// e temporizzazione iniettabile via <see cref="TimeProvider"/>.
/// </summary>
public sealed class ShowCueEngine : IDisposable
{
    private readonly ICueExecutionBridge _bridge;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ShowCueSheet? _sheet;
    private CueRuntimeSnapshot _snapshot;
    private DateTimeOffset? _lastGoAtUtc;
    private Guid _autoFollowTriggeredToken = Guid.Empty;
    private bool _disposed;

    public ShowCueEngine(ICueExecutionBridge bridge, TimeProvider? timeProvider = null)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _snapshot = CreateIdleSnapshot(standbyCueId: null, _timeProvider.GetUtcNow());
    }

    public CueRuntimeSnapshot CurrentSnapshot => Volatile.Read(ref _snapshot);

    public ShowCueSheet? CurrentSheet => Volatile.Read(ref _sheet);

    public event EventHandler<CueRuntimeSnapshot>? StateChanged;

    /// <summary>
    /// Carica una scaletta (o <c>null</c> per svuotare), porta il motore in stato <see cref="CueEngineState.Idle"/>
    /// e posiziona <c>StandbyCueId</c> sul primo Cue eseguibile saltando eventuali <see cref="CueItemType.SectionHeader"/>.
    /// </summary>
    public void LoadSheet(ShowCueSheet? sheet)
    {
        CueRuntimeSnapshot nextSnapshot;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? normalized = sheet?.Normalize();
            Volatile.Write(ref _sheet, normalized);
            _lastGoAtUtc = null;
            _autoFollowTriggeredToken = Guid.Empty;

            CueItem? firstExecutable = FindFirstExecutableCue(normalized);
            nextSnapshot = CreateIdleSnapshot(firstExecutable?.Id, _timeProvider.GetUtcNow());
            Volatile.Write(ref _snapshot, nextSnapshot);
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged(nextSnapshot);
    }

    /// <summary>
    /// Esegue il Cue attualmente in Standby applicando debounce anti-doppio-clic, pre-flight check,
    /// avanzamento automatico allo standby successivo (saltando SectionHeader), armamento Auto-Follow e auto-preview PVW.
    /// </summary>
    public async Task<CueGoResult> GoAsync(CancellationToken ct = default)
    {
        if (!_gate.Wait(0))
        {
            return new CueGoResult(
                Executed: false,
                ExecutedCue: null,
                BlockReason: CueGoBlockReason.Busy,
                Message: LocalizationService.Instance.Get("Cue_Engine_Busy"));
        }

        CueRuntimeSnapshot? snapshotToPublish = null;
        try
        {
            ThrowIfDisposed();

            (CueGoResult result, CueRuntimeSnapshot? published) =
                await ExecuteGoUnderLockAsync(bypassDebounce: false, ct).ConfigureAwait(false);
            snapshotToPublish = published;
            return result;
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Rilancia il Cue attualmente attivo rispettando il Pre-Flight Check e rinnovando <c>ActiveRunToken</c>,
    /// senza spostare <c>StandbyCueId</c>.
    /// </summary>
    public async Task<CueGoResult> RefireActiveCueAsync(CancellationToken ct = default)
    {
        if (!_gate.Wait(0))
        {
            return new CueGoResult(
                Executed: false,
                ExecutedCue: null,
                BlockReason: CueGoBlockReason.Busy,
                Message: LocalizationService.Instance.Get("Cue_Engine_Busy"));
        }

        CueRuntimeSnapshot? snapshotToPublish = null;
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            if (sheet is null)
            {
                return new CueGoResult(
                    Executed: false,
                    ExecutedCue: null,
                    BlockReason: CueGoBlockReason.NoSheetLoaded,
                    Message: LocalizationService.Instance.Get("Cue_Engine_NoSheetLoaded"));
            }

            CueRuntimeSnapshot current = _snapshot;
            if (current.ActiveCueId is null)
            {
                return new CueGoResult(
                    Executed: false,
                    ExecutedCue: null,
                    BlockReason: CueGoBlockReason.ExecutionFailed,
                    Message: LocalizationService.Instance.Get("Cue_Engine_NoActiveCue"));
            }

            CueItem? activeCue = FindCueById(sheet, current.ActiveCueId.Value, out _);
            if (activeCue is null || !activeCue.IsExecutable)
            {
                return new CueGoResult(
                    Executed: false,
                    ExecutedCue: null,
                    BlockReason: CueGoBlockReason.ExecutionFailed,
                    Message: LocalizationService.Instance.Get("Cue_Engine_ActiveCueMissing"));
            }

            // Pre-Flight Check (solo per Cue Standard con sorgente video specificata)
            if (TryGetMissingPreFlightSource(activeCue, out string? missingSourceId))
            {
                string warning = LocalizationService.Instance.Format(
                    "Cue_Engine_PreFlightRefireFailed",
                    FormatCueLabel(activeCue),
                    missingSourceId ?? string.Empty);
                snapshotToPublish = current with
                {
                    LastWarning = warning,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                Volatile.Write(ref _snapshot, snapshotToPublish);

                return new CueGoResult(
                    Executed: false,
                    ExecutedCue: null,
                    BlockReason: CueGoBlockReason.PreFlightSourceMissing,
                    Message: warning);
            }

            CueExecutionOutcome outcome;
            try
            {
                outcome = await _bridge.ExecuteCueAsync(activeCue, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                outcome = new CueExecutionOutcome(Succeeded: false, ErrorMessage: ex.Message);
            }

            if (!outcome.Succeeded)
            {
                string warning = string.IsNullOrWhiteSpace(outcome.ErrorMessage)
                    ? LocalizationService.Instance.Format("Cue_Engine_RefireFailed", FormatCueLabel(activeCue))
                    : outcome.ErrorMessage;

                snapshotToPublish = current with
                {
                    LastWarning = warning,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                Volatile.Write(ref _snapshot, snapshotToPublish);

                return new CueGoResult(
                    Executed: false,
                    ExecutedCue: null,
                    BlockReason: CueGoBlockReason.ExecutionFailed,
                    Message: warning);
            }

            Guid newRunToken = Guid.NewGuid();
            _autoFollowTriggeredToken = Guid.Empty;

            bool shouldArmAutoFollow = ShouldArmAutoFollow(activeCue, current.StandbyCueId is not null);
            string? warningText = outcome.FallbackApplied && !string.IsNullOrWhiteSpace(outcome.ErrorMessage)
                ? outcome.ErrorMessage
                : null;

            snapshotToPublish = new CueRuntimeSnapshot(
                State: shouldArmAutoFollow ? CueEngineState.AutoFollowArmed : CueEngineState.Running,
                ActiveCueId: activeCue.Id,
                StandbyCueId: current.StandbyCueId,
                ActiveRunToken: newRunToken,
                AutoFollowRemainingSec: null,
                IsAutoFollowHeld: false,
                LastWarning: warningText,
                UpdatedAtUtc: _timeProvider.GetUtcNow());

            Volatile.Write(ref _snapshot, snapshotToPublish);

            return new CueGoResult(
                Executed: true,
                ExecutedCue: activeCue,
                BlockReason: CueGoBlockReason.None,
                Message: null);
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Sposta lo Standby sul Cue eseguibile successivo saltando i <see cref="CueItemType.SectionHeader"/>.
    /// </summary>
    public bool MoveStandbyNext()
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            if (sheet is null || sheet.Cues.Count == 0)
            {
                return false;
            }

            CueRuntimeSnapshot current = _snapshot;
            if (current.StandbyCueId is null)
            {
                return false;
            }

            if (FindCueById(sheet, current.StandbyCueId.Value, out int currentIndex) is null)
            {
                return false;
            }

            CueItem? nextCue = FindNextExecutableCue(sheet, currentIndex + 1);
            if (nextCue is null)
            {
                return false;
            }

            snapshotToPublish = current with
            {
                StandbyCueId = nextCue.Id,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
            return true;
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Sposta lo Standby sul Cue eseguibile precedente saltando i <see cref="CueItemType.SectionHeader"/>.
    /// </summary>
    public bool MoveStandbyPrevious()
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            if (sheet is null || sheet.Cues.Count == 0)
            {
                return false;
            }

            CueRuntimeSnapshot current = _snapshot;
            CueItem? previousCue;

            if (current.StandbyCueId is null)
            {
                // Se siamo arrivati a fine scaletta (ActiveCueId valorizzato, Standby null), consente di tornare sull'ultimo Cue eseguibile
                if (current.ActiveCueId is null)
                {
                    return false;
                }

                previousCue = FindPreviousExecutableCue(sheet, sheet.Cues.Count - 1);
            }
            else
            {
                if (FindCueById(sheet, current.StandbyCueId.Value, out int currentIndex) is null)
                {
                    return false;
                }

                previousCue = FindPreviousExecutableCue(sheet, currentIndex - 1);
            }

            if (previousCue is null)
            {
                return false;
            }

            snapshotToPublish = current with
            {
                StandbyCueId = previousCue.Id,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
            return true;
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Imposta esplicitamente <c>StandbyCueId</c> su uno specifico Cue eseguibile (rifiuta i <see cref="CueItemType.SectionHeader"/> o ID inesistenti).
    /// </summary>
    public bool SetStandbyCue(Guid cueId)
    {
        if (cueId == Guid.Empty)
        {
            return false;
        }

        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            if (sheet is null)
            {
                return false;
            }

            CueItem? target = FindCueById(sheet, cueId, out _);
            if (target is null || !target.IsExecutable)
            {
                return false;
            }

            CueRuntimeSnapshot current = _snapshot;
            snapshotToPublish = current with
            {
                StandbyCueId = target.Id,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
            return true;
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Precarica in anteprima (PVW) la sorgente video del Cue attualmente in Standby, se presente e disponibile.
    /// Eventuali errori del bridge registrano solo <c>LastWarning</c> senza lanciare eccezioni.
    /// </summary>
    public async Task PreloadStandbyPreviewAsync(CancellationToken ct = default)
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            CueRuntimeSnapshot current = _snapshot;
            if (sheet is null || current.StandbyCueId is null)
            {
                return;
            }

            CueItem? standbyCue = FindCueById(sheet, current.StandbyCueId.Value, out _);
            if (standbyCue is null || standbyCue.Type != CueItemType.Standard)
            {
                return;
            }

            string? sourceId = NormalizeOptionalId(standbyCue.Video?.TargetSourceId);
            if (sourceId is null || !_bridge.IsSourceAvailable(sourceId))
            {
                return;
            }

            string? preloadWarning = await TryPreloadPreviewSafeAsync(sourceId, ct).ConfigureAwait(false);
            if (preloadWarning is not null)
            {
                snapshotToPublish = current with
                {
                    LastWarning = preloadWarning,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                Volatile.Write(ref _snapshot, snapshotToPublish);
            }
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Segnala un intervento manuale dell'operatore (es. CUT/FADE/FTB fuori scaletta):
    /// porta lo stato a <see cref="CueEngineState.Overridden"/>, invalida <c>ActiveRunToken</c> annullando eventuali Auto-Follow pendenti,
    /// pulisce il countdown ma mantiene intatto <c>StandbyCueId</c> per la ripresa sul prossimo GO.
    /// </summary>
    public void NotifyManualOverride(string? reason = null)
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            CueRuntimeSnapshot current = _snapshot;
            if (current.State is not (CueEngineState.Running or CueEngineState.AutoFollowArmed))
            {
                return;
            }

            _autoFollowTriggeredToken = Guid.Empty;

            snapshotToPublish = current with
            {
                State = CueEngineState.Overridden,
                ActiveRunToken = Guid.Empty,
                AutoFollowRemainingSec = null,
                IsAutoFollowHeld = false,
                LastWarning = string.IsNullOrWhiteSpace(reason) ? current.LastWarning : reason.Trim(),
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Congela o riattiva l'avanzamento automatico (Auto-Follow Hold) senza alterare ciò che è in onda.
    /// </summary>
    public void SetAutoFollowHold(bool held)
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            CueRuntimeSnapshot current = _snapshot;
            if (current.IsAutoFollowHeld == held)
            {
                return;
            }

            snapshotToPublish = current with
            {
                IsAutoFollowHeld = held,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Inverte lo stato di Auto-Follow Hold senza alterare ciò che è in onda.
    /// </summary>
    public void ToggleAutoFollowHold()
    {
        CueRuntimeSnapshot? snapshotToPublish = null;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            CueRuntimeSnapshot current = _snapshot;
            snapshotToPublish = current with
            {
                IsAutoFollowHeld = !current.IsAutoFollowHeld,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Riceve l'avanzamento temporale del media attivo e innesca l'Auto-Follow al raggiungimento del Pre-Roll
    /// con garanzia deterministica single-fire per singolo <paramref name="runToken"/>.
    /// </summary>
    public async Task<bool> ReportActiveMediaProgressAsync(
        Guid runToken,
        double remainingSeconds,
        CancellationToken ct = default)
    {
        if (runToken == Guid.Empty || double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds))
        {
            return false;
        }

        CueRuntimeSnapshot? snapshotToPublish = null;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();

            ShowCueSheet? sheet = _sheet;
            CueRuntimeSnapshot current = _snapshot;

            if (sheet is null ||
                current.State != CueEngineState.AutoFollowArmed ||
                current.IsAutoFollowHeld ||
                current.StandbyCueId is null ||
                current.ActiveCueId is null ||
                current.ActiveRunToken != runToken ||
                _autoFollowTriggeredToken == runToken)
            {
                return false;
            }

            CueItem? activeCue = FindCueById(sheet, current.ActiveCueId.Value, out _);
            if (activeCue?.Video?.EndOfMedia is not { Behavior: CueEndOfMediaBehavior.AutoFollowNextCue } endOfMedia)
            {
                return false;
            }

            double clampedRemainingSec = Math.Max(0.0, remainingSeconds);
            int preRollOffsetMs = Math.Max(0, endOfMedia.PreRollOffsetMs);

            if (clampedRemainingSec * 1000.0 <= preRollOffsetMs)
            {
                // Garanzia single-fire: invalida immediatamente il trigger per questo runToken prima di eseguire GO
                _autoFollowTriggeredToken = runToken;

                CueRuntimeSnapshot preTriggerSnapshot = current with
                {
                    AutoFollowRemainingSec = clampedRemainingSec,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                Volatile.Write(ref _snapshot, preTriggerSnapshot);

                (CueGoResult goResult, CueRuntimeSnapshot? goSnapshot) =
                    await ExecuteGoUnderLockAsync(bypassDebounce: true, ct).ConfigureAwait(false);

                snapshotToPublish = goSnapshot ?? preTriggerSnapshot;
                return goResult.Executed;
            }

            snapshotToPublish = current with
            {
                AutoFollowRemainingSec = clampedRemainingSec,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, snapshotToPublish);
            return false;
        }
        finally
        {
            _gate.Release();
            if (snapshotToPublish is not null)
            {
                RaiseStateChanged(snapshotToPublish);
            }
        }
    }

    /// <summary>
    /// Riporta la macchina a stati in <see cref="CueEngineState.Idle"/>, azzera il Cue attivo e il runToken
    /// e riposiziona <c>StandbyCueId</c> sul primo Cue eseguibile della scaletta caricata.
    /// </summary>
    public void StopAndReset()
    {
        CueRuntimeSnapshot nextSnapshot;

        _gate.Wait();
        try
        {
            ThrowIfDisposed();

            _lastGoAtUtc = null;
            _autoFollowTriggeredToken = Guid.Empty;

            CueItem? firstExecutable = FindFirstExecutableCue(_sheet);
            nextSnapshot = CreateIdleSnapshot(firstExecutable?.Id, _timeProvider.GetUtcNow());
            Volatile.Write(ref _snapshot, nextSnapshot);
        }
        finally
        {
            _gate.Release();
        }

        RaiseStateChanged(nextSnapshot);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }

    private async Task<(CueGoResult Result, CueRuntimeSnapshot? PublishedSnapshot)> ExecuteGoUnderLockAsync(
        bool bypassDebounce,
        CancellationToken ct)
    {
        ShowCueSheet? sheet = _sheet;
        if (sheet is null)
        {
            return (
                new CueGoResult(false, null, CueGoBlockReason.NoSheetLoaded, LocalizationService.Instance.Get("Cue_Engine_NoSheetLoaded")),
                null);
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();

        // 1. Debounce anti-doppio-clic tramite TimeProvider
        if (!bypassDebounce)
        {
            int debounceMs = Math.Clamp(sheet.GoDebounceMs, ShowCueSheet.MinGoDebounceMs, ShowCueSheet.MaxGoDebounceMs);
            if (debounceMs > 0 && _lastGoAtUtc.HasValue)
            {
                TimeSpan elapsed = now - _lastGoAtUtc.Value;
                if (elapsed >= TimeSpan.Zero && elapsed.TotalMilliseconds < debounceMs)
                {
                    return (
                        new CueGoResult(
                            Executed: false,
                            ExecutedCue: null,
                            BlockReason: CueGoBlockReason.Debounced,
                            Message: LocalizationService.Instance.Format("Cue_Engine_Debounced", debounceMs)),
                        null);
                }
            }
        }

        // 2. Recupero Cue puntato da StandbyCueId
        CueRuntimeSnapshot current = _snapshot;
        if (current.StandbyCueId is null)
        {
            return (
                new CueGoResult(false, null, CueGoBlockReason.NoStandbyCue, LocalizationService.Instance.Get("Cue_Engine_NoStandbyCue")),
                null);
        }

        CueItem? standbyCue = FindCueById(sheet, current.StandbyCueId.Value, out int standbyIndex);
        if (standbyCue is null || !standbyCue.IsExecutable)
        {
            return (
                new CueGoResult(false, null, CueGoBlockReason.NoStandbyCue, LocalizationService.Instance.Get("Cue_Engine_InvalidStandbyCue")),
                null);
        }

        // 3. Pre-Flight Check (eseguito per Cue Standard con TargetSourceId; saltato per NoteOnly)
        if (TryGetMissingPreFlightSource(standbyCue, out string? missingSourceId))
        {
            string warning = LocalizationService.Instance.Format(
                "Cue_Engine_PreFlightFailed",
                FormatCueLabel(standbyCue),
                missingSourceId ?? string.Empty);
            CueRuntimeSnapshot warningSnapshot = current with
            {
                LastWarning = warning,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, warningSnapshot);

            return (
                new CueGoResult(false, null, CueGoBlockReason.PreFlightSourceMissing, warning),
                warningSnapshot);
        }

        // 4. Esecuzione sul bridge (anche per NoteOnly, es. aggiornamento StageMessage)
        CueExecutionOutcome outcome;
        try
        {
            outcome = await _bridge.ExecuteCueAsync(standbyCue, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            outcome = new CueExecutionOutcome(Succeeded: false, ErrorMessage: ex.Message);
        }

        if (!outcome.Succeeded)
        {
            string warning = string.IsNullOrWhiteSpace(outcome.ErrorMessage)
                ? LocalizationService.Instance.Format("Cue_Engine_ExecutionFailed", FormatCueLabel(standbyCue))
                : outcome.ErrorMessage;

            CueRuntimeSnapshot failSnapshot = current with
            {
                LastWarning = warning,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            Volatile.Write(ref _snapshot, failSnapshot);

            return (
                new CueGoResult(false, null, CueGoBlockReason.ExecutionFailed, warning),
                failSnapshot);
        }

        // 5. Avanzamento stato e calcolo Standby successivo (saltando eventuali SectionHeader)
        _lastGoAtUtc = _timeProvider.GetUtcNow();
        Guid newRunToken = Guid.NewGuid();
        _autoFollowTriggeredToken = Guid.Empty;

        CueItem? nextStandby = FindNextExecutableCue(sheet, standbyIndex + 1);

        // 6. Determinazione stato Running vs AutoFollowArmed
        bool shouldArmAutoFollow = ShouldArmAutoFollow(standbyCue, nextStandby is not null);
        CueEngineState nextState = shouldArmAutoFollow ? CueEngineState.AutoFollowArmed : CueEngineState.Running;

        string? warningText = outcome.FallbackApplied && !string.IsNullOrWhiteSpace(outcome.ErrorMessage)
            ? outcome.ErrorMessage
            : null;

        // 7. Auto-Preview PVW sicuro sul prossimo Cue in Standby
        if (sheet.AutoPreviewNextCue &&
            nextStandby is not null &&
            nextStandby.Type == CueItemType.Standard)
        {
            string? nextSourceId = NormalizeOptionalId(nextStandby.Video?.TargetSourceId);
            if (nextSourceId is not null && _bridge.IsSourceAvailable(nextSourceId))
            {
                string? preloadWarning = await TryPreloadPreviewSafeAsync(nextSourceId, ct).ConfigureAwait(false);
                if (preloadWarning is not null)
                {
                    warningText = preloadWarning;
                }
            }
        }

        CueRuntimeSnapshot nextSnapshot = new(
            State: nextState,
            ActiveCueId: standbyCue.Id,
            StandbyCueId: nextStandby?.Id,
            ActiveRunToken: newRunToken,
            AutoFollowRemainingSec: null,
            IsAutoFollowHeld: false,
            LastWarning: warningText,
            UpdatedAtUtc: _timeProvider.GetUtcNow());

        Volatile.Write(ref _snapshot, nextSnapshot);

        return (
            new CueGoResult(true, standbyCue, CueGoBlockReason.None, null),
            nextSnapshot);
    }

    private async Task<string?> TryPreloadPreviewSafeAsync(string sourceId, CancellationToken ct)
    {
        try
        {
            await _bridge.PreloadPreviewAsync(sourceId, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return LocalizationService.Instance.Format("Cue_Engine_PreloadFailed", sourceId, ex.Message);
        }
    }

    private bool TryGetMissingPreFlightSource(CueItem cue, out string? missingSourceId)
    {
        missingSourceId = null;
        if (cue.Type != CueItemType.Standard)
        {
            return false;
        }

        string? targetSourceId = NormalizeOptionalId(cue.Video?.TargetSourceId);
        if (targetSourceId is null)
        {
            return false;
        }

        if (_bridge.IsSourceAvailable(targetSourceId))
        {
            return false;
        }

        missingSourceId = targetSourceId;
        return true;
    }

    private static bool ShouldArmAutoFollow(CueItem cue, bool hasStandbyNext) =>
        hasStandbyNext &&
        cue.Video?.EndOfMedia?.Behavior == CueEndOfMediaBehavior.AutoFollowNextCue;

    private static CueItem? FindFirstExecutableCue(ShowCueSheet? sheet)
    {
        if (sheet is null)
        {
            return null;
        }

        return FindNextExecutableCue(sheet, 0);
    }

    private static CueItem? FindNextExecutableCue(ShowCueSheet sheet, int startIndex)
    {
        for (int i = Math.Max(0, startIndex); i < sheet.Cues.Count; i++)
        {
            CueItem cue = sheet.Cues[i];
            if (cue is not null && cue.IsExecutable)
            {
                return cue;
            }
        }

        return null;
    }

    private static CueItem? FindPreviousExecutableCue(ShowCueSheet sheet, int startIndex)
    {
        for (int i = Math.Min(startIndex, sheet.Cues.Count - 1); i >= 0; i--)
        {
            CueItem cue = sheet.Cues[i];
            if (cue is not null && cue.IsExecutable)
            {
                return cue;
            }
        }

        return null;
    }

    private static CueItem? FindCueById(ShowCueSheet sheet, Guid id, out int index)
    {
        for (int i = 0; i < sheet.Cues.Count; i++)
        {
            CueItem cue = sheet.Cues[i];
            if (cue is not null && cue.Id == id)
            {
                index = i;
                return cue;
            }
        }

        index = -1;
        return null;
    }

    private static CueRuntimeSnapshot CreateIdleSnapshot(Guid? standbyCueId, DateTimeOffset nowUtc) => new(
        State: CueEngineState.Idle,
        ActiveCueId: null,
        StandbyCueId: standbyCueId,
        ActiveRunToken: Guid.Empty,
        AutoFollowRemainingSec: null,
        IsAutoFollowHeld: false,
        LastWarning: null,
        UpdatedAtUtc: nowUtc);

    private static string? NormalizeOptionalId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id.Trim();

    private static string FormatCueLabel(CueItem cue)
    {
        string num = string.IsNullOrWhiteSpace(cue.Number) ? cue.Id.ToString("N")[..6] : cue.Number.Trim();
        return string.IsNullOrWhiteSpace(cue.Title) ? $"#{num}" : $"#{num} ({cue.Title.Trim()})";
    }

    private void RaiseStateChanged(CueRuntimeSnapshot snapshot) =>
        StateChanged?.Invoke(this, snapshot);

    private void ThrowIfDisposed() =>
        ObjectDisposedException.ThrowIf(_disposed, this);
}
