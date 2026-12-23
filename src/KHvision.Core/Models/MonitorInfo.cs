using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Descrive un monitor fisico rilevato sul sistema per l'uscita Output Live.
/// </summary>
public sealed record MonitorInfo
{
    public required int Index { get; init; }
    public required string DeviceName { get; init; }
    public required int X { get; init; }
    public required int Y { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required double Scaling { get; init; }
    public required bool IsPrimary { get; init; }

    public string ResolutionText => $"{Width}x{Height}";

    public string DisplayLabel => IsPrimary
        ? LocalizationService.Instance.Format("Monitor_DisplayPrimary", Index, Width, Height)
        : LocalizationService.Instance.Format("Monitor_Display", Index, Width, Height);
}
