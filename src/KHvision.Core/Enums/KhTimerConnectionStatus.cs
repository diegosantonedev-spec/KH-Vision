namespace KHvision.Core.Enums;

/// <summary>
/// Stato della connessione HTTP verso il server locale KH Timer.
/// </summary>
public enum KhTimerConnectionStatus
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    AuthExpired = 3,
    RateLimited = 4,
    Error = 5
}
