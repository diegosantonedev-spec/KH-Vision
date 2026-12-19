namespace KHvision.Core.Models;

/// <summary>
/// Metadati di una traccia audio di sottofondo / cantico caricata nel bus BGM.
/// </summary>
public sealed record BgmTrackInfo(
    string Id,
    string Name,
    string FilePath,
    TimeSpan Duration,
    double VolumeDb = 0.0,
    bool Loop = false,
    bool IsCueEnabled = false);

/// <summary>
/// Stato trasporto live di una traccia solo-audio nel bus BGM (thread-safe snapshot).
/// </summary>
public readonly record struct BgmTrackTransportState(
    string TrackId,
    bool IsPlaying,
    bool IsFadingIn,
    bool IsFadingOut,
    TimeSpan Position,
    TimeSpan Duration,
    double VolumeDb,
    bool Loop,
    bool IsCueEnabled,
    string? ErrorMessage)
{
    public TimeSpan Remaining => Duration > Position ? Duration - Position : TimeSpan.Zero;
}
