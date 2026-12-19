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

/// <summary>
/// Preset riutilizzabile del Downstream Keyer (scaletta oratori, cantici, avvisi sala o loghi) salvato nel progetto .khv.json.
/// </summary>
public sealed class DskPresetItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Label { get; set; } = string.Empty;
    public DskOverlayKind Kind { get; set; } = DskOverlayKind.LowerThird;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public DskLowerThirdPosition Position { get; set; } = DskLowerThirdPosition.BottomLeft;
    public string AccentColorHex { get; set; } = "#E6E8EC";
    public string? LogoPath { get; set; }
    public string? LogoRelativePath { get; set; }
    public bool LogoUseOfficialBrand { get; set; }
    public DskLogoCorner LogoCorner { get; set; } = DskLogoCorner.TopRight;
    public double LogoScalePercent { get; set; } = 14.0;
    public double LogoOpacity { get; set; } = 0.90;
    public bool IsImportedFromKhTimer { get; set; }

    public DskPresetItem Clone() => new()
    {
        Id = Id,
        Label = Label,
        Kind = Kind,
        Title = Title,
        Subtitle = Subtitle,
        Position = Position,
        AccentColorHex = AccentColorHex,
        LogoPath = LogoPath,
        LogoRelativePath = LogoRelativePath,
        LogoUseOfficialBrand = LogoUseOfficialBrand,
        LogoCorner = LogoCorner,
        LogoScalePercent = LogoScalePercent,
        LogoOpacity = LogoOpacity,
        IsImportedFromKhTimer = IsImportedFromKhTimer
    };
}
