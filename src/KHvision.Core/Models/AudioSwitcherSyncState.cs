namespace KHvision.Core.Models;

/// <summary>
/// Snapshot leggero immutabile dello stato dello switcher video per sincronizzare AFV, FADE e FTB nel motore audio.
/// </summary>
public readonly record struct AudioSwitcherSyncState(
    string? PreviewSourceId,
    string? ProgramSourceId,
    string? OutgoingProgramSourceId,
    double TransitionProgress,
    bool IsTransitioning,
    double FadeToBlackAmount);
