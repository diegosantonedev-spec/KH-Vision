namespace KHvision.Core.Captions;

/// <summary>
/// Regione di disegno normalizzata [0..1] e in pixel per il layer GPU Offline Live Captions.
/// Immutabile e priva di dipendenze UI/D3D11.
/// </summary>
public sealed record CaptionOverlayLayout(
    int CanvasWidth,
    int CanvasHeight,
    int LineCount,
    double FontScale,
    CaptionPositionPreset Preset,
    bool IsElevatedForLowerThird,
    double NormalizedX,
    double NormalizedY,
    double NormalizedWidth,
    double NormalizedHeight,
    double PixelX,
    double PixelY,
    double PixelWidth,
    double PixelHeight,
    double FontSizePx,
    double LineHeightPx,
    double PaddingXPx,
    double PaddingYPx,
    double CornerRadiusPx)
{
    public double NormalizedRight => NormalizedX + NormalizedWidth;
    public double NormalizedBottom => NormalizedY + NormalizedHeight;
    public double PixelRight => PixelX + PixelWidth;
    public double PixelBottom => PixelY + PixelHeight;
}

/// <summary>
/// Helper puro per il calcolo della regione broadcast dei sottotitoli live su qualsiasi risoluzione canvas
/// (1920x1080, 1280x720, ecc.), coerente con la safe area broadcast e la banda reale del DSK LowerThird.
/// </summary>
public static class CaptionOverlayLayoutCalculator
{
    /// <summary>
    /// Margine orizzontale broadcast title-safe (5% per lato: 96px a 1080p, 64px a 720p).
    /// </summary>
    public const double SafeMarginXNormalized = 0.05;

    /// <summary>
    /// Margine superiore broadcast title-safe (5%: 54px a 1080p, 36px a 720p).
    /// </summary>
    public const double SafeMarginTopNormalized = 0.05;

    /// <summary>
    /// Margine inferiore broadcast safe area (5.5%: ~59px a 1080p, ~40px a 720p).
    /// </summary>
    public const double SafeMarginBottomNormalized = 0.055;

    /// <summary>
    /// Limite superiore normalizzato della banda DSK LowerThird a 2 righe nel compositor D3D11
    /// (DskOverlayRenderer: 1080 - 78 - 112 = 890px su 1080px).
    /// </summary>
    public const double LowerThirdTopNormalized = 890.0 / 1080.0;

    /// <summary>
    /// Limite inferiore normalizzato della banda DSK LowerThird nel compositor D3D11
    /// (DskOverlayRenderer: 1080 - 78 = 1002px su 1080px).
    /// </summary>
    public const double LowerThirdBottomNormalized = 1002.0 / 1080.0;

    /// <summary>
    /// Spazio di separazione pulito tra il bordo inferiore dei sottotitoli e il bordo superiore del LowerThird
    /// (18px a 1080p, 12px a 720p).
    /// </summary>
    public const double LowerThirdClearanceNormalized = 18.0 / 1080.0;

    private const double BaseFontHeightRatio = 36.0 / 1080.0;
    private const double LineHeightFactor = 1.28;
    private const double PaddingYFactor = 0.42;
    private const double PaddingXFactor = 0.85;
    private const double CornerRadiusFactor = 0.28;

    public static CaptionOverlayLayout Calculate(
        int canvasWidth,
        int canvasHeight,
        CaptionPositionPreset preset,
        bool isLowerThirdActive,
        double fontScale,
        int lineCount)
    {
        int safeWidth = Math.Max(320, canvasWidth);
        int safeHeight = Math.Max(180, canvasHeight);
        CaptionPositionPreset safePreset = Enum.IsDefined(preset)
            ? preset
            : CaptionPositionPreset.AutoAvoidLowerThird;

        double safeFontScale = double.IsNaN(fontScale) || double.IsInfinity(fontScale)
            ? CaptionsSettings.DefaultFontScale
            : Math.Clamp(fontScale, CaptionsSettings.MinFontScale, CaptionsSettings.MaxFontScale);

        int safeLineCount = Math.Clamp(lineCount, CaptionsSettings.MinMaxLines, CaptionsSettings.MaxMaxLines);

        double fontSizePx = safeHeight * BaseFontHeightRatio * safeFontScale;
        double lineHeightPx = fontSizePx * LineHeightFactor;
        double paddingYPx = fontSizePx * PaddingYFactor;
        double paddingXPx = fontSizePx * PaddingXFactor;
        double cornerRadiusPx = Math.Clamp(fontSizePx * CornerRadiusFactor, 4.0, 24.0);

        double rawBoxHeightPx = (safeLineCount * lineHeightPx) + (2.0 * paddingYPx);
        double normWidth = 1.0 - (2.0 * SafeMarginXNormalized);
        double normX = SafeMarginXNormalized;
        double normHeight = rawBoxHeightPx / safeHeight;

        bool isElevatedForLowerThird = false;
        double normY;

        switch (safePreset)
        {
            case CaptionPositionPreset.TopSafeArea:
            {
                double maxAllowedHeight = 1.0 - SafeMarginTopNormalized - SafeMarginBottomNormalized;
                normHeight = Math.Min(normHeight, maxAllowedHeight);
                normY = SafeMarginTopNormalized;
                break;
            }

            case CaptionPositionPreset.AutoAvoidLowerThird when isLowerThirdActive:
            {
                isElevatedForLowerThird = true;
                double maxBottomNorm = LowerThirdTopNormalized - LowerThirdClearanceNormalized;
                double maxAllowedHeight = Math.Max(0.05, maxBottomNorm - SafeMarginTopNormalized);
                normHeight = Math.Min(normHeight, maxAllowedHeight);
                normY = Math.Max(SafeMarginTopNormalized, maxBottomNorm - normHeight);
                break;
            }

            case CaptionPositionPreset.BottomSafeArea:
            case CaptionPositionPreset.AutoAvoidLowerThird:
            default:
            {
                double maxBottomNorm = 1.0 - SafeMarginBottomNormalized;
                double maxAllowedHeight = Math.Max(0.05, maxBottomNorm - SafeMarginTopNormalized);
                normHeight = Math.Min(normHeight, maxAllowedHeight);
                normY = Math.Max(SafeMarginTopNormalized, maxBottomNorm - normHeight);
                break;
            }
        }

        double pixelX = normX * safeWidth;
        double pixelY = normY * safeHeight;
        double pixelWidth = normWidth * safeWidth;
        double pixelHeight = normHeight * safeHeight;

        return new CaptionOverlayLayout(
            CanvasWidth: safeWidth,
            CanvasHeight: safeHeight,
            LineCount: safeLineCount,
            FontScale: safeFontScale,
            Preset: safePreset,
            IsElevatedForLowerThird: isElevatedForLowerThird,
            NormalizedX: normX,
            NormalizedY: normY,
            NormalizedWidth: normWidth,
            NormalizedHeight: normHeight,
            PixelX: pixelX,
            PixelY: pixelY,
            PixelWidth: pixelWidth,
            PixelHeight: pixelHeight,
            FontSizePx: fontSizePx,
            LineHeightPx: lineHeightPx,
            PaddingXPx: paddingXPx,
            PaddingYPx: paddingYPx,
            CornerRadiusPx: cornerRadiusPx);
    }
}
