using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Stato del trasporto media di una sorgente video (posizione, durata, tempo rimanente, EOF).
/// </summary>
public readonly record struct MediaTransportState(
    string SourceId,
    bool IsPlaying,
    TimeSpan Position,
    TimeSpan Duration,
    TimeSpan Remaining,
    bool AutoStartOnLive,
    MediaEndAction EndAction,
    bool HasAudio,
    bool IsReady,
    string? ErrorMessage)
{
    public static MediaTransportState Empty { get; } = new(
        SourceId: string.Empty,
        IsPlaying: false,
        Position: TimeSpan.Zero,
        Duration: TimeSpan.Zero,
        Remaining: TimeSpan.Zero,
        AutoStartOnLive: true,
        EndAction: MediaEndAction.HoldLastFrame,
        HasAudio: false,
        IsReady: false,
        ErrorMessage: null);
}
