using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Descrive un formato video supportato da una telecamera USB o capture card HDMI/SDI.
/// </summary>
public sealed record CameraFormatOption(
    string FormatId,
    int Width,
    int Height,
    double Fps,
    string Subtype)
{
    public string DisplayLabel => Width > 0 && Height > 0
        ? $"{Width}x{Height} @ {Math.Round(Fps):0} fps"
        : LocalizationService.Instance.Get("Camera_FormatAuto");
}
