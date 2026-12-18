using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Stato operativo di uno strip del mixer audio (PVW Cue / PGM Master).
/// </summary>
public sealed record AudioChannelState
{
    public required AudioBusType Bus { get; init; }
    public double Volume { get; init; } = 0.85;
    public bool IsMuted { get; init; }
    public bool AudioFollowsVideo { get; init; } = true;
}
