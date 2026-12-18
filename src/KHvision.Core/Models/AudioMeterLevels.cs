namespace KHvision.Core.Models;

/// <summary>
/// Livelli audio stereo istantanei e di picco espressi in dBFS (-60.0 .. 0.0).
/// Già strutturato per ricevere misure RMS / True Peak reali in Fase 3 (WASAPI).
/// </summary>
public readonly record struct AudioMeterLevels(
    double LeftDb,
    double RightDb,
    double LeftPeakDb,
    double RightPeakDb)
{
    public const double MinDb = -60.0;
    public const double MaxDb = 0.0;

    public static AudioMeterLevels Silent { get; } = new(MinDb, MinDb, MinDb, MinDb);
}
