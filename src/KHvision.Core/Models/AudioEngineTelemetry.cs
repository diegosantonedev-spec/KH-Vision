namespace KHvision.Core.Models;

/// <summary>
/// Telemetria in tempo reale del motore audio WASAPI (dispositivi, sample rate, stato Safety Limiter).
/// </summary>
public readonly record struct AudioEngineTelemetry(
    string MasterDeviceName,
    string CueDeviceName,
    int SampleRate,
    bool IsMasterActive,
    bool IsCueActive,
    bool IsLimiting)
{
    public static AudioEngineTelemetry Initial { get; } = new(
        MasterDeviceName: "Off",
        CueDeviceName: "Off",
        SampleRate: 48000,
        IsMasterActive: false,
        IsCueActive: false,
        IsLimiting: false);
}
