using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Stato operativo di uno strip del mixer audio (PVW Cue / PGM Master).
/// Volume normalizzato [0.0..1.0] con 0.75 = 0.0 dB nominale sulla curva logaritmica broadcast.
/// </summary>
public sealed record AudioChannelState
{
    public required AudioBusType Bus { get; init; }
    public double Volume { get; init; } = 0.75;
    public bool IsMuted { get; init; }
    public bool AudioFollowsVideo { get; init; } = true;
}
