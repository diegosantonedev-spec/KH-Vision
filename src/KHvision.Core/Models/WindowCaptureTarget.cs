namespace KHvision.Core.Models;

/// <summary>
/// Descrive una finestra applicativa catturabile via Windows.Graphics.Capture (WGC).
/// Modello puro privo di dipendenze OS/WinRT.
/// </summary>
public sealed record WindowCaptureTarget(
    nint Handle,
    string Title,
    string ProcessName,
    int Width,
    int Height)
{
    public string ResolutionText => $"{Width}x{Height}";
    public string DisplayLabel => $"{ProcessName} — {Title}";
}
