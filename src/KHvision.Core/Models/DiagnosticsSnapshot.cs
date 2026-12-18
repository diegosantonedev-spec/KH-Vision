namespace KHvision.Core.Models;

/// <summary>
/// Istantanea diagnostica leggera per monitorare stabilità operativa (RAM, handle OS, texture D3D11, drop frame).
/// </summary>
public sealed record DiagnosticsSnapshot(
    TimeSpan Uptime,
    double ManagedMemoryMb,
    double WorkingSetMb,
    int ProcessHandleCount,
    int ActiveD3DTextures,
    long DroppedFrames,
    string LogFilePath);
