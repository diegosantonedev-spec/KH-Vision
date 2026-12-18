namespace KHvision.Core.Models;

/// <summary>
/// Metadati immutabili di un frame di anteprima PVW/PGM esportato dal compositor GPU.
/// </summary>
public readonly record struct PreviewFrameData(
    int Width,
    int Height,
    int Stride,
    long SequenceNumber);
