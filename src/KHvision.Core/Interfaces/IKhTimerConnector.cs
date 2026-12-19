using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del client HTTP nativo per il server locale KH Timer
/// (POST /login + GET /pair?t=... + cookie kht_sid solo in RAM + polling ETag /api/state + sync /api/program).
/// Zero dipendenze UI o OS-specifiche.
/// </summary>
public interface IKhTimerConnector : IDisposable
{
    KhTimerState CurrentState { get; }
    KhTimerProgramSnapshot CurrentProgram { get; }

    /// <summary>
    /// Emesso quando cambia lo stato del timer (snapshot server, tick di interpolazione o cambio connessione).
    /// </summary>
    event Action<KhTimerState>? StateChanged;

    /// <summary>
    /// Emesso quando viene caricato o aggiornato il programma corrente da GET /api/program.
    /// </summary>
    event Action<KhTimerProgramSnapshot>? ProgramChanged;

    /// <summary>
    /// Emesso in caso di avvisi critici (es. sessione scaduta 401, rate limit 429, errore rete).
    /// </summary>
    event Action<string>? ConnectorAlert;

    /// <summary>
    /// Autentica sul server KH Timer tramite PIN (POST /login) oppure link QR (/pair?t=...)
    /// e avvia il polling adattivo ETag + sync iniziale /api/program.
    /// </summary>
    Task<KhTimerConnectResult> ConnectAsync(string serverUrlOrPairUrl, string? pin, CancellationToken ct = default);

    /// <summary>
    /// Disconnette in modo pulito (best-effort POST /logout), ferma il polling e azzera cookie e stato in RAM.
    /// </summary>
    Task DisconnectAsync();

    /// <summary>
    /// Forza il refresh di GET /api/program se la sessione è attiva.
    /// </summary>
    Task<KhTimerProgramSnapshot?> RefreshProgramAsync(CancellationToken ct = default);
}
