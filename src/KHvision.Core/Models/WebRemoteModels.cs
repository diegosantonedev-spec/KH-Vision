using System.Text.Json.Serialization;
using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Impostazioni persistenti del server Web-Remote &amp; Tally Light locale (salvate in settings.json).
/// SICUREZZA: NON contiene mai PIN, cookie di sessione né token QR (restano solo in RAM).
/// </summary>
public sealed class WebRemoteSettings
{
    public const int DefaultPort = 8090;
    public const int MinPort = 1024;
    public const int MaxPort = 65535;

    public bool Enabled { get; set; }
    public int Port { get; set; } = DefaultPort;
    public bool AllowRemoteCommands { get; set; }
    public bool IncludePipInTally { get; set; } = true;

    public WebRemoteSettings Normalize()
    {
        if (Port is < MinPort or > MaxPort)
        {
            Port = DefaultPort;
        }

        return this;
    }

    public WebRemoteSettings Clone() => new()
    {
        Enabled = Enabled,
        Port = Port,
        AllowRemoteCommands = AllowRemoteCommands,
        IncludePipInTally = IncludePipInTally
    };
}

/// <summary>
/// Stato runtime del micro-server HTTP Web-Remote &amp; Tally Light.
/// PIN e PairUrl esistono esclusivamente in RAM e vengono rigenerati ad ogni avvio.
/// </summary>
public sealed record WebRemoteStatus(
    bool IsRunning,
    string ListenUrl,
    string PairUrl,
    string Pin,
    int ActiveClientsCount,
    bool AllowRemoteCommands,
    string? ErrorMessage)
{
    public static WebRemoteStatus Stopped { get; } = new(
        IsRunning: false,
        ListenUrl: string.Empty,
        PairUrl: string.Empty,
        Pin: string.Empty,
        ActiveClientsCount: 0,
        AllowRemoteCommands: false,
        ErrorMessage: null);
}

/// <summary>
/// Snapshot immutabile dello stato live di regia esposto da GET /api/state (JSON compatto + ETag).
/// </summary>
public sealed record WebRemoteStateSnapshot(
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("serverTimeUtcMs")] long ServerTimeUtcMs,
    [property: JsonPropertyName("previewSourceId")] string? PreviewSourceId,
    [property: JsonPropertyName("programSourceId")] string? ProgramSourceId,
    [property: JsonPropertyName("pipSourceId")] string? PipSourceId,
    [property: JsonPropertyName("isPipOnAir")] bool IsPipOnAir,
    [property: JsonPropertyName("includePipInTally")] bool IncludePipInTally,
    [property: JsonPropertyName("isDskOnAir")] bool IsDskOnAir,
    [property: JsonPropertyName("isFtbActive")] bool IsFtbActive,
    [property: JsonPropertyName("isSafeLockActive")] bool IsSafeLockActive,
    [property: JsonPropertyName("allowRemoteCommands")] bool AllowRemoteCommands,
    [property: JsonPropertyName("pgmMuted")] bool PgmMuted,
    [property: JsonPropertyName("isTransitioning")] bool IsTransitioning,
    [property: JsonPropertyName("transitionDurationMs")] int TransitionDurationMs,
    [property: JsonPropertyName("sources")] IReadOnlyList<WebRemoteSourceItem> Sources,
    [property: JsonPropertyName("activeMedia")] WebRemoteActiveMediaInfo? ActiveMedia,
    [property: JsonPropertyName("khTimer")] WebRemoteKhTimerInfo? KhTimer,
    [property: JsonPropertyName("hasCueSheet")] bool HasCueSheet = false,
    [property: JsonPropertyName("cueEngineState")] string? CueEngineState = null,
    [property: JsonPropertyName("cuesVersion")] long CuesVersion = 0,
    [property: JsonIgnore] WebRemoteCuesSnapshot? Cues = null,
    [property: JsonPropertyName("uiLanguage")] string UiLanguage = SupportedLanguages.English)
{
    public static WebRemoteStateSnapshot Empty { get; } = new(
        Version: 0,
        ServerTimeUtcMs: 0,
        PreviewSourceId: null,
        ProgramSourceId: null,
        PipSourceId: null,
        IsPipOnAir: false,
        IncludePipInTally: true,
        IsDskOnAir: false,
        IsFtbActive: false,
        IsSafeLockActive: false,
        AllowRemoteCommands: false,
        PgmMuted: false,
        IsTransitioning: false,
        TransitionDurationMs: 500,
        Sources: [],
        ActiveMedia: null,
        KhTimer: null,
        HasCueSheet: false,
        CueEngineState: "Idle",
        CuesVersion: 0,
        Cues: WebRemoteCuesSnapshot.Empty,
        UiLanguage: SupportedLanguages.English);
}

public sealed record WebRemoteSourceItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("isSystemSource")] bool IsSystemSource,
    [property: JsonPropertyName("isSignalLost")] bool IsSignalLost,
    [property: JsonPropertyName("isPlaying")] bool IsPlaying);

public sealed record WebRemoteActiveMediaInfo(
    [property: JsonPropertyName("sourceName")] string SourceName,
    [property: JsonPropertyName("isPlaying")] bool IsPlaying,
    [property: JsonPropertyName("elapsedText")] string ElapsedText,
    [property: JsonPropertyName("remainingText")] string RemainingText);

public sealed record WebRemoteKhTimerInfo(
    [property: JsonPropertyName("timeText")] string TimeText,
    [property: JsonPropertyName("partTitle")] string PartTitle,
    [property: JsonPropertyName("isWarning")] bool IsWarning,
    [property: JsonPropertyName("isOvertime")] bool IsOvertime);

/// <summary>
/// Elemento sintetico della scaletta Cue esposto dal Web-Remote su GET /api/cues/state.
/// </summary>
public sealed record WebRemoteCueItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("number")] string Number,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("operatorNote")] string? OperatorNote,
    [property: JsonPropertyName("colorHex")] string? ColorHex,
    [property: JsonPropertyName("isSourceMissing")] bool IsSourceMissing);

/// <summary>
/// Snapshot immutabile della scaletta Cue esposto su GET /api/cues/state con supporto ETag/304.
/// </summary>
public sealed record WebRemoteCuesSnapshot(
    [property: JsonPropertyName("hasSheet")] bool HasSheet,
    [property: JsonPropertyName("sheetName")] string SheetName,
    [property: JsonPropertyName("engineState")] string EngineState,
    [property: JsonPropertyName("activeCueId")] string? ActiveCueId,
    [property: JsonPropertyName("standbyCueId")] string? StandbyCueId,
    [property: JsonPropertyName("autoFollowRemainingSec")] double? AutoFollowRemainingSec,
    [property: JsonPropertyName("isAutoFollowHeld")] bool IsAutoFollowHeld,
    [property: JsonPropertyName("stageMessage")] string? StageMessage,
    [property: JsonPropertyName("lastWarning")] string? LastWarning,
    [property: JsonPropertyName("allowRemoteCommands")] bool AllowRemoteCommands,
    [property: JsonPropertyName("cues")] IReadOnlyList<WebRemoteCueItem> Cues)
{
    public static WebRemoteCuesSnapshot Empty { get; } = new(
        HasSheet: false,
        SheetName: string.Empty,
        EngineState: "Idle",
        ActiveCueId: null,
        StandbyCueId: null,
        AutoFollowRemainingSec: null,
        IsAutoFollowHeld: false,
        StageMessage: null,
        LastWarning: null,
        AllowRemoteCommands: false,
        Cues: []);
}

/// <summary>
/// Esito JSON strutturato per i comandi remoti della scaletta (POST /api/cues/go e /api/cues/hold-auto).
/// </summary>
public sealed record WebRemoteCueActionResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("executed")] bool Executed,
    [property: JsonPropertyName("blockReason")] string? BlockReason = null,
    [property: JsonPropertyName("executedCueId")] string? ExecutedCueId = null,
    [property: JsonPropertyName("executedCueNumber")] string? ExecutedCueNumber = null,
    [property: JsonPropertyName("executedCueTitle")] string? ExecutedCueTitle = null,
    [property: JsonPropertyName("isAutoFollowHeld")] bool? IsAutoFollowHeld = null,
    [property: JsonPropertyName("message")] string? Message = null);
