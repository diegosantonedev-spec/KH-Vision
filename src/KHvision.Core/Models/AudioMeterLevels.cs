namespace KHvision.Core.Models;

/// <summary>
/// Livelli audio stereo reali espressi in dBFS (-60.0 .. 0.0) con RMS, Peak, Peak Hold e stato Clip.
/// </summary>
public readonly record struct AudioMeterLevels(
    double RmsLeftDb,
    double RmsRightDb,
    double PeakLeftDb,
    double PeakRightDb,
    double PeakHoldLeftDb,
    double PeakHoldRightDb,
    bool IsClippingLeft,
    bool IsClippingRight)
{
    public const double MinDb = -60.0;
    public const double MaxDb = 0.0;
    public const double ClipThresholdDb = -0.5;

    public bool IsClipping => IsClippingLeft || IsClippingRight;

    public static AudioMeterLevels Silent { get; } = new(
        MinDb, MinDb, MinDb, MinDb, MinDb, MinDb, false, false);
}
