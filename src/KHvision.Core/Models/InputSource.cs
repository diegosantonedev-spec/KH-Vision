using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Rappresenta una sorgente di ingresso configurata nello switcher (di sistema o utente dinamica).
/// </summary>
public sealed record InputSource
{
    public required string Id { get; init; }
    public required int SlotNumber { get; init; }
    public required string Name { get; init; }
    public required string ShortTag { get; init; }
    public required string TechnicalSpec { get; init; }
    public required SourceKind Kind { get; init; }
    public required bool HasAudio { get; init; }
    public bool IsSystemSource { get; init; }
    public bool IsRemovable => !IsSystemSource;
    public string? FilePath { get; init; }
    public bool AutoStartOnLive { get; init; } = true;
    public MediaEndAction EndAction { get; init; } = MediaEndAction.HoldLastFrame;
    public int SourceWidth { get; init; } = 1920;
    public int SourceHeight { get; init; } = 1080;
    public nint? WindowHandle { get; init; }
    public string? WindowProcessName { get; init; }
    public string? WindowTitle { get; init; }
    public bool CaptureCursor { get; init; }
    public bool IsSignalLost { get; init; }
    public bool IsOfflinePlaceholder { get; init; }
    public string? DeviceId { get; init; }
    public string? CameraDisplayName { get; init; }
    public string? PreferredFormatId { get; init; }
    public string? AudioCaptureDeviceId { get; init; }
    public bool FlipHorizontal { get; init; }
    public string? ActualResolutionLabel { get; init; }
    public double InputGainDb { get; init; }
    public double AudioSeed { get; init; }
}
