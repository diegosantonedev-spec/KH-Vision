using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Configurazione del layer Picture-in-Picture (PiP / Riquadro LIS) compositato in GPU D3D11
/// sopra il Program (PGM) e sotto DSK/FTB.
/// </summary>
public sealed record PipConfig(
    string? SourceId = null,
    PipCornerPreset CornerPreset = PipCornerPreset.BottomRight,
    double PosX = 0.97,
    double PosY = 0.97,
    double ScalePercent = 28.0,
    double CropLeft = 0.0,
    double CropRight = 0.0,
    double CropTop = 0.0,
    double CropBottom = 0.0,
    int BorderThicknessPx = 2,
    string BorderColorHex = "#2E323B",
    double MarginPercent = 3.0,
    int FadeDurationMs = 300)
{
    public const string DefaultBorderColorHex = "#2E323B";

    public static PipConfig Default { get; } = new();

    /// <summary>
    /// Preset rapido per interprete Lingua dei Segni (LIS): ritaglio laterale simmetrico 25%/25%
    /// che trasforma una telecamera 16:9 in riquadro verticale pulito in basso a destra.
    /// </summary>
    public static PipConfig CreateLisVerticalPreset(string? sourceId = null) => new(
        SourceId: sourceId,
        CornerPreset: PipCornerPreset.BottomRight,
        PosX: 0.97,
        PosY: 0.97,
        ScalePercent: 26.0,
        CropLeft: 0.25,
        CropRight: 0.25,
        CropTop: 0.0,
        CropBottom: 0.0,
        BorderThicknessPx: 2,
        BorderColorHex: DefaultBorderColorHex,
        MarginPercent: 3.0,
        FadeDurationMs: 300);

    public PipConfig Normalize()
    {
        double cropL = Math.Clamp(CropLeft, 0.0, 0.45);
        double cropR = Math.Clamp(CropRight, 0.0, 0.45);
        double cropT = Math.Clamp(CropTop, 0.0, 0.45);
        double cropB = Math.Clamp(CropBottom, 0.0, 0.45);

        string borderHex = string.IsNullOrWhiteSpace(BorderColorHex)
            ? DefaultBorderColorHex
            : BorderColorHex.Trim();

        return new PipConfig(
            SourceId: string.IsNullOrWhiteSpace(SourceId) ? null : SourceId.Trim(),
            CornerPreset: Enum.IsDefined(CornerPreset) ? CornerPreset : PipCornerPreset.BottomRight,
            PosX: Math.Clamp(PosX, 0.0, 1.0),
            PosY: Math.Clamp(PosY, 0.0, 1.0),
            ScalePercent: Math.Clamp(ScalePercent, 15.0, 50.0),
            CropLeft: cropL,
            CropRight: cropR,
            CropTop: cropT,
            CropBottom: cropB,
            BorderThicknessPx: Math.Clamp(BorderThicknessPx, 0, 4),
            BorderColorHex: borderHex,
            MarginPercent: Math.Clamp(MarginPercent, 0.0, 15.0),
            FadeDurationMs: Math.Clamp(FadeDurationMs, 50, 2000));
    }
}

/// <summary>
/// Stato runtime del layer Picture-in-Picture (PiP / LIS) restituito dal compositor GPU.
/// </summary>
public sealed record PipRuntimeState(
    bool IsOnAir,
    bool IsTransitioning,
    double FadeProgress,
    PipConfig Config)
{
    public static PipRuntimeState Default { get; } = new(
        IsOnAir: false,
        IsTransitioning: false,
        FadeProgress: 0.0,
        Config: PipConfig.Default);
}
