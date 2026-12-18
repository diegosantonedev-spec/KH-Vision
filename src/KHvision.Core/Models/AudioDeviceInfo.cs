namespace KHvision.Core.Models;

/// <summary>
/// Descrive un dispositivo di uscita audio WASAPI (o l'opzione disabilitata per il bus Cue).
/// </summary>
public sealed record AudioDeviceInfo
{
    public const string DisabledDeviceId = "__DISABLED__";

    public required string Id { get; init; }
    public required string Name { get; init; }
    public bool IsDefault { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }

    public bool IsDisabled => Id == DisabledDeviceId;

    public string DisplayLabel => IsDisabled
        ? Name
        : IsDefault ? $"{Name} (Predefinito)" : Name;

    public static AudioDeviceInfo Disabled { get; } = new()
    {
        Id = DisabledDeviceId,
        Name = "Off (Disabilitato)",
        IsDefault = false,
        SampleRate = 48000,
        Channels = 2
    };
}
