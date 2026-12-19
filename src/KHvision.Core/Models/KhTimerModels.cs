using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Stato live sincronizzato via HTTP da KH Timer (GET /api/state) con interpolazione locale a 250ms.
/// </summary>
public sealed record KhTimerState(
    KhTimerConnectionStatus ConnectionStatus,
    string StatusMessage,
    string ServerUrl,
    int StateVersion,
    int ProgramVersion,
    string DisplayMode,
    string TimerState,
    int TimeLeftSeconds,
    TimeSpan InterpolatedTimeLeft,
    bool IsPaused,
    bool IsWarning60s,
    bool IsOvertime,
    bool OvertimeBlink,
    bool IsManualTimer,
    bool IsInitialCountdown,
    int CurrentPartIndex,
    string? PartTitle,
    string? SongNumber,
    string? CustomMessage,
    int EffectiveTimeSeconds,
    string ScheduleStatusState,
    string? ScheduleStatusText,
    int ScheduleDeltaSec,
    bool SessionActive,
    string? PlannedEndTime,
    DateTime? LastSyncUtc)
{
    public static KhTimerState Disconnected { get; } = new(
        ConnectionStatus: KhTimerConnectionStatus.Disconnected,
        StatusMessage: "Disconnesso",
        ServerUrl: string.Empty,
        StateVersion: 0,
        ProgramVersion: 0,
        DisplayMode: "CLOCK",
        TimerState: "IDLE",
        TimeLeftSeconds: 0,
        InterpolatedTimeLeft: TimeSpan.Zero,
        IsPaused: false,
        IsWarning60s: false,
        IsOvertime: false,
        OvertimeBlink: false,
        IsManualTimer: false,
        IsInitialCountdown: false,
        CurrentPartIndex: -1,
        PartTitle: null,
        SongNumber: null,
        CustomMessage: null,
        EffectiveTimeSeconds: 0,
        ScheduleStatusState: "IDLE",
        ScheduleStatusText: null,
        ScheduleDeltaSec: 0,
        SessionActive: false,
        PlannedEndTime: null,
        LastSyncUtc: null);

    public bool IsConnected => ConnectionStatus == KhTimerConnectionStatus.Connected;

    public bool IsRunning => string.Equals(TimerState, "RUNNING", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True quando il timer è connesso, in stato RUNNING, non in overtime e sotto la soglia ambra 60s.
    /// </summary>
    public bool IsWarning => IsConnected && !IsOvertime && IsWarning60s && IsRunning;

    /// <summary>
    /// Formatta il tempo interpolato come MM:SS o -MM:SS (HH:MM:SS se >= 1h).
    /// </summary>
    public string FormatInterpolatedClock()
    {
        int wholeSeconds = (int)Math.Ceiling(InterpolatedTimeLeft.TotalSeconds);
        bool negative = IsOvertime || wholeSeconds < 0;
        int absSeconds = Math.Abs(wholeSeconds);
        int hours = absSeconds / 3600;
        int minutes = (absSeconds % 3600) / 60;
        int seconds = absSeconds % 60;
        string sign = negative && (absSeconds > 0 || IsOvertime) ? "-" : string.Empty;

        return hours > 0
            ? $"{sign}{hours:D2}:{minutes:D2}:{seconds:D2}"
            : $"{sign}{minutes:D2}:{seconds:D2}";
    }
}

/// <summary>
/// Singola parte del programma restituita da GET /api/program di KH Timer.
/// </summary>
public sealed record KhTimerProgramPart(
    int Index,
    string Name,
    int DurationSec,
    int OriginalDurationSec,
    bool IsIntro,
    bool IsSectionHeader,
    bool IsSong,
    string? SongNumber,
    bool IsInizio,
    bool IsFine,
    int? ActualTimeSec,
    string? ScheduledStart,
    string? ScheduledEnd);

/// <summary>
/// Snapshot completo del programma corrente sincronizzato da GET /api/program.
/// </summary>
public sealed record KhTimerProgramSnapshot(
    int Version,
    int CurrentPartIndex,
    IReadOnlyList<KhTimerProgramPart> Parts,
    DateTime? LastSyncUtc)
{
    public static KhTimerProgramSnapshot Empty { get; } = new(
        Version: 0,
        CurrentPartIndex: -1,
        Parts: Array.Empty<KhTimerProgramPart>(),
        LastSyncUtc: null);
}

/// <summary>
/// Esito di un tentativo di connessione/autenticazione a KH Timer.
/// </summary>
public sealed record KhTimerConnectResult(
    bool Success,
    KhTimerConnectionStatus Status,
    string Message,
    string? NormalizedServerUrl);
