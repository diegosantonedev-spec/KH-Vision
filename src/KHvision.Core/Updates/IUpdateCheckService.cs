namespace KHvision.Core.Updates;

/// <summary>
/// Contratto per il controllo asincrono di aggiornamenti e avvisi operativi programmati.
/// Non deve mai lanciare eccezioni in caso di rete offline, timeout o manifest non valido.
/// </summary>
public interface IUpdateCheckService : IDisposable
{
    Task<UpdateCheckResult> CheckAsync(
        string currentVersion,
        bool includeBeta,
        IReadOnlyCollection<string> dismissedNoticeIds,
        CancellationToken ct = default);
}
