using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del micro-server HTTP LAN per Tally Light e telecomando regia protetto da PIN + QR Code.
/// Non acquisisce mai lock del compositor GPU né del motore audio WASAPI.
/// </summary>
public interface IWebRemoteServer : IDisposable
{
    WebRemoteStatus Status { get; }

    event Action<WebRemoteStatus>? StatusChanged;

    /// <summary>
    /// Emesso su comando remoto autenticato e autorizzato (es. "cut", "fade", "ftb", "preview", "dsk_toggle",
    /// "pip_toggle", "media_playpause", "media_stop", "pgm_mute").
    /// </summary>
    event Action<string, string?>? CommandReceived;

    /// <summary>
    /// Handler asincrono opzionale per eseguire Cue GO (POST /api/cues/go) restituendo l'esito reale senza bloccare il listener.
    /// </summary>
    Func<CancellationToken, Task<WebRemoteCueActionResult>>? CueGoHandler { get; set; }

    /// <summary>
    /// Handler asincrono opzionale per invertire Auto-Follow Hold (POST /api/cues/hold-auto).
    /// </summary>
    Func<CancellationToken, Task<WebRemoteCueActionResult>>? CueToggleHoldAutoHandler { get; set; }

    Task StartAsync(WebRemoteSettings settings);

    Task StopAsync();

    void UpdateSnapshot(WebRemoteStateSnapshot snapshot);

    void RegeneratePin();
}
