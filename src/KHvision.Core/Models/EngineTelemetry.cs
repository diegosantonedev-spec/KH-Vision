namespace KHvision.Core.Models;

/// <summary>
/// Telemetria in tempo reale del compositor GPU Direct3D 11.
/// </summary>
public readonly record struct EngineTelemetry(
    double Fps,
    double FrameTimeMs,
    long DroppedFrames,
    string GpuAdapterName,
    int CanvasWidth,
    int CanvasHeight,
    bool IsOutputActive,
    bool IsHardwareAccelerated)
{
    public static EngineTelemetry Initial { get; } = new(
        Fps: 0.0,
        FrameTimeMs: 0.0,
        DroppedFrames: 0,
        GpuAdapterName: "Initializing...",
        CanvasWidth: 1920,
        CanvasHeight: 1080,
        IsOutputActive: false,
        IsHardwareAccelerated: true);
}
