namespace KHvision.Core.Updates;

/// <summary>
/// Informazioni su un canale di rilascio (stable o beta) esposte dal manifest remoto.
/// </summary>
public sealed class RemoteReleaseChannel
{
    public string Version { get; init; } = string.Empty;
    public string DownloadUrl { get; init; } = string.Empty;
    public IReadOnlyList<string> Changelog { get; init; } = [];
}

/// <summary>
/// Avviso operativo programmato esposto dal manifest remoto.
/// </summary>
public sealed class RemoteNotice
{
    public string Id { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public string Title { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Gravità dell'avviso: "info", "warning" oppure "critical".
    /// </summary>
    public string Severity { get; init; } = "info";

    public DateTimeOffset? StartDate { get; init; }
    public DateTimeOffset? EndDate { get; init; }
    public string? MinAppVersion { get; init; }
    public string? MaxAppVersion { get; init; }
    public bool ShowOnce { get; init; }
    public string? ActionLabel { get; init; }
    public string? ActionUrl { get; init; }
}

/// <summary>
/// Manifest JSON remoto per aggiornamenti e avvisi operativi (npoint.io).
/// </summary>
public sealed class RemoteUpdateManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string? MinVersion { get; init; }
    public string? MinVersionReason { get; init; }
    public RemoteReleaseChannel? Stable { get; init; }
    public RemoteReleaseChannel? Beta { get; init; }
    public IReadOnlyList<RemoteNotice> Notices { get; init; } = [];
}

/// <summary>
/// Esito normalizzato del controllo aggiornamenti e avvisi operativi.
/// </summary>
public sealed class UpdateCheckResult
{
    public bool Succeeded { get; init; }
    public string? ErrorMessage { get; init; }
    public string CurrentVersion { get; init; } = string.Empty;
    public bool IsMandatoryUpdate { get; init; }
    public bool IsUpdateAvailable { get; init; }
    public string? TargetVersion { get; init; }

    /// <summary>
    /// Canale di destinazione: "stable", "beta" oppure "mandatory".
    /// </summary>
    public string? TargetChannel { get; init; }

    public string? DownloadUrl { get; init; }
    public IReadOnlyList<string> Changelog { get; init; } = [];
    public string? MandatoryReason { get; init; }
    public IReadOnlyList<RemoteNotice> ActiveNotices { get; init; } = [];
    public DateTimeOffset CheckedAtUtc { get; init; }
}
