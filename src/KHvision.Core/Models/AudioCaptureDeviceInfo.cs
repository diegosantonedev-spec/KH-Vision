using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Descrive un ingresso audio WASAPI (microfono, interfaccia USB o audio HDMI di una capture card).
/// </summary>
public sealed record AudioCaptureDeviceInfo(
    string Id,
    string Name,
    bool IsNone = false)
{
    public const string NoneDeviceId = "__none__";

    public static AudioCaptureDeviceInfo None { get; } =
        new(NoneDeviceId, "None — Video Only", IsNone: true);

    public string DisplayLabel => IsNone
        ? LocalizationService.Instance.Get("Camera_AudioNone")
        : Name;
}
