namespace KHvision.Core.Cues;

/// <summary>
/// Esito dell'esecuzione di un Cue sul bridge di regia (video/audio/overlay/stage).
/// </summary>
public sealed record CueExecutionOutcome(
    bool Succeeded,
    string? ErrorMessage = null,
    bool FallbackApplied = false);

/// <summary>
/// Motivo per cui un comando GO o Re-Fire non è stato eseguito da ShowCueEngine.
/// </summary>
public enum CueGoBlockReason
{
    None = 0,
    NoSheetLoaded = 1,
    NoStandbyCue = 2,
    Debounced = 3,
    PreFlightSourceMissing = 4,
    ExecutionFailed = 5,
    Busy = 6
}

/// <summary>
/// Esito strutturato restituito da ShowCueEngine.GoAsync e RefireActiveCueAsync.
/// </summary>
public sealed record CueGoResult(
    bool Executed,
    CueItem? ExecutedCue,
    CueGoBlockReason BlockReason,
    string? Message = null);

/// <summary>
/// Snapshot immutabile dello stato runtime della macchina a stati ShowCueEngine.
/// </summary>
public sealed record CueRuntimeSnapshot(
    CueEngineState State,
    Guid? ActiveCueId,
    Guid? StandbyCueId,
    Guid ActiveRunToken,
    double? AutoFollowRemainingSec,
    bool IsAutoFollowHeld,
    string? LastWarning,
    DateTimeOffset UpdatedAtUtc);

/// <summary>
/// Bridge astratto tra ShowCueEngine (KHvision.Core, zero dipendenze UI/hardware)
/// e i motori reali di regia (D3D11/WASAPI/Stage/Timer) o i fake deterministici di test.
/// </summary>
public interface ICueExecutionBridge
{
    bool IsSourceAvailable(string sourceId);
    Task<CueExecutionOutcome> ExecuteCueAsync(CueItem cue, CancellationToken ct = default);
    Task PreloadPreviewAsync(string sourceId, CancellationToken ct = default);
}
