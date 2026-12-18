using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Configurazione del sottopancia broadcast (Lower Third) o della fascia avviso sala (Notice Banner).
/// </summary>
public sealed record DskLowerThirdConfig(
    string Title = "",
    string Subtitle = "",
    DskLowerThirdPosition Position = DskLowerThirdPosition.BottomLeft,
    string AccentColorHex = "#E6E8EC")
{
    public static DskLowerThirdConfig Default { get; } = new(
        Title: string.Empty,
        Subtitle: string.Empty,
        Position: DskLowerThirdPosition.BottomLeft,
        AccentColorHex: "#E6E8EC");
}

/// <summary>
/// Configurazione del Logo Evento (Bug) posizionato negli angoli della safe-area 5%.
/// </summary>
public sealed record DskLogoConfig(
    string? ImagePath = null,
    DskLogoCorner Corner = DskLogoCorner.TopRight,
    double ScalePercent = 14.0,
    double Opacity = 0.90,
    bool UseOfficialBrandLogo = false)
{
    public static DskLogoConfig Default { get; } = new(
        ImagePath: null,
        Corner: DskLogoCorner.TopRight,
        ScalePercent: 14.0,
        Opacity: 0.90,
        UseOfficialBrandLogo: false);
}

/// <summary>
/// Stato completo del Downstream Keyer (DSK) indipendente dai cambi CUT/FADE di PVW/PGM.
/// </summary>
public sealed record DskState(
    bool IsOnAir,
    bool IsTransitioning,
    double FadeProgress,
    int FadeDurationMs,
    DskOverlayKind ActiveKind,
    DskLowerThirdConfig LowerThird,
    DskLogoConfig Logo,
    bool ShowKhTimerOnProgram = false)
{
    public static DskState Default { get; } = new(
        IsOnAir: false,
        IsTransitioning: false,
        FadeProgress: 0.0,
        FadeDurationMs: 350,
        ActiveKind: DskOverlayKind.LowerThird,
        LowerThird: DskLowerThirdConfig.Default,
        Logo: DskLogoConfig.Default,
        ShowKhTimerOnProgram: false);
}
