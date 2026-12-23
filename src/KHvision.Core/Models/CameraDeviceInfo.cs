using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Descrive una telecamera USB o scheda di acquisizione HDMI/SDI rilevata tramite Media Foundation.
/// </summary>
public sealed record CameraDeviceInfo(
    string DeviceId,
    string DisplayName,
    IReadOnlyList<CameraFormatOption> SupportedFormats,
    CameraFormatOption? RecommendedFormat = null)
{
    public string SummaryText => RecommendedFormat is not null
        ? LocalizationService.Instance.Format("Camera_RecommendedFormat", RecommendedFormat.DisplayLabel)
        : (SupportedFormats.Count > 0 ? SupportedFormats[0].DisplayLabel : LocalizationService.Instance.Get("Camera_FormatAuto"));
}
