using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del connettore di rete locale per KH Timer (UDP JSON/testo + simulatore integrato di test).
/// Zero dipendenze UI o OS-specifiche.
/// </summary>
public interface IKhTimerConnector : IDisposable
{
    KhTimerState CurrentState { get; }
    KhTimerSettings Settings { get; }
    bool IsSimulating { get; }

    /// <summary>
    /// Emesso quando cambia lo stato del timer (pacchetto ricevuto, tick simulatore o timeout watchdog).
    /// </summary>
    event Action<KhTimerState>? StateChanged;

    /// <summary>
    /// Emesso in caso di avvisi operativi (es. porta UDP già occupata).
    /// </summary>
    event Action<string>? ConnectorAlert;

    void Start();
    void Stop();
    void UpdateSettings(KhTimerSettings settings);

    /// <summary>
    /// Avvia il simulatore locale (default da 01:15 verso overtime negativo) per verificare UI e overlay senza un secondo PC.
    /// </summary>
    void StartSimulation(int initialSeconds = 75, string? partTitle = "Discorso Principale (Test)");
    void StopSimulation();
}
