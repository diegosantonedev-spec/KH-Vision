namespace KHvision.Engine.Audio;

/// <summary>
/// Curva fader logaritmica broadcast (32-bit float):
/// - 0.00 -> -∞ dB (silenzio)
/// - 0.75 ->  0.0 dB (guadagno nominale 1.0x)
/// - 1.00 -> +6.0 dB (boost controllato, protetto dal Safety Limiter sul bus Master)
/// </summary>
public static class AudioGainCurve
{
    public const double NominalFaderPosition = 0.75;
    public const double MinAudibleDb = -60.0;
    public const double MaxBoostDb = 6.0;

    public static double NormalizedToGainDb(double normalized)
    {
        double clamped = Math.Clamp(normalized, 0.0, 1.0);
        if (clamped <= 0.002)
        {
            return double.NegativeInfinity;
        }

        if (clamped <= NominalFaderPosition)
        {
            double t = clamped / NominalFaderPosition;
            return MinAudibleDb * Math.Pow(1.0 - t, 1.65);
        }

        double boostT = (clamped - NominalFaderPosition) / (1.0 - NominalFaderPosition);
        return boostT * MaxBoostDb;
    }

    public static float NormalizedToLinearGain(double normalized)
    {
        double db = NormalizedToGainDb(normalized);
        if (double.IsNegativeInfinity(db))
        {
            return 0.0f;
        }

        return (float)DbToLinear(db);
    }

    public static double DbToLinear(double db) =>
        Math.Pow(10.0, db / 20.0);

    public static double LinearToDb(double amplitude, double floorDb = -60.0)
    {
        if (amplitude <= 1e-6)
        {
            return floorDb;
        }

        double db = 20.0 * Math.Log10(amplitude);
        return Math.Clamp(db, floorDb, 0.0);
    }
}
