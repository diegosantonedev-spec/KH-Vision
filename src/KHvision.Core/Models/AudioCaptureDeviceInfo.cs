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
        new(NoneDeviceId, "Nessuno — Solo Video", IsNone: true);

    public string DisplayLabel => Name;
}
