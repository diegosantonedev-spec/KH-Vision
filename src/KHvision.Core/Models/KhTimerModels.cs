namespace KHvision.Core.Models;

/// <summary>
/// Stato live ricevuto dal connettore nativo KH Timer (o dal simulatore locale di test).
/// </summary>
public sealed record KhTimerState(
    bool IsConnected,
    bool IsRunning,
    bool IsOvertime,
    TimeSpan Remaining,
    TimeSpan Elapsed,
    string? SpeakerOrPartTitle,
    int WarningThresholdSeconds,
    DateTime? LastPacketUtc,
    string ProtocolInfo,
    bool IsSimulating = false)
{
    public static KhTimerState Disconnected { get; } = new(
        IsConnected: false,
        IsRunning: false,
        IsOvertime: false,
        Remaining: TimeSpan.Zero,
        Elapsed: TimeSpan.Zero,
        SpeakerOrPartTitle: null,
        WarningThresholdSeconds: 60,
        LastPacketUtc: null,
        ProtocolInfo: "In attesa UDP",
        IsSimulating: false);

    /// <summary>
    /// True quando il timer è attivo/connesso, non ancora in overtime e sotto la soglia di avviso ambra.
    /// </summary>
    public bool IsWarning =>
        IsConnected &&
        !IsOvertime &&
        Remaining.TotalSeconds > 0 &&
        Remaining.TotalSeconds <= Math.Max(1, WarningThresholdSeconds);
}

/// <summary>
/// Impostazioni del connettore UDP KH Timer.
/// Di default il timer è visibile SOLO in regia (ShowOverlayOnProgram = false).
/// </summary>
public sealed record KhTimerSettings(
    bool Enabled = true,
    int UdpPort = 48700,
    bool ShowOverlayOnProgram = false,
    int WarningThresholdSeconds = 60)
{
    public static KhTimerSettings Default { get; } = new();
}
