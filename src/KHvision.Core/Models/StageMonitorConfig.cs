namespace KHvision.Core.Models;

/// <summary>
/// Configurazione persistente del Monitor di Palco (Confidence Monitor) salvata in settings.json.
/// </summary>
public sealed class StageMonitorConfig
{
    public string? PreferredMonitorName { get; set; }
    public bool ShowClock { get; set; } = true;
    public bool ShowKhTimer { get; set; } = true;
    public bool ShowProgramPreview { get; set; } = true;
    public bool ShowPartTitle { get; set; } = true;
    public bool ClockFormat24h { get; set; } = true;

    public StageMonitorConfig Normalize()
    {
        PreferredMonitorName = string.IsNullOrWhiteSpace(PreferredMonitorName)
            ? null
            : PreferredMonitorName.Trim();
        return this;
    }

    public StageMonitorConfig Clone() => new()
    {
        PreferredMonitorName = PreferredMonitorName,
        ShowClock = ShowClock,
        ShowKhTimer = ShowKhTimer,
        ShowProgramPreview = ShowProgramPreview,
        ShowPartTitle = ShowPartTitle,
        ClockFormat24h = ClockFormat24h
    };
}
