using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class CaptionOverlayLayoutCalculatorTests
{
    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void BottomSafeArea_PlacesCaptionsInBottomBroadcastSafeArea(int width, int height)
    {
        CaptionOverlayLayout layout = CaptionOverlayLayoutCalculator.Calculate(
            canvasWidth: width,
            canvasHeight: height,
            preset: CaptionPositionPreset.BottomSafeArea,
            isLowerThirdActive: false,
            fontScale: 1.0,
            lineCount: 2);

        Assert.False(layout.IsElevatedForLowerThird);
        Assert.Equal(width, layout.CanvasWidth);
        Assert.Equal(height, layout.CanvasHeight);
        Assert.Equal(CaptionOverlayLayoutCalculator.SafeMarginXNormalized, layout.NormalizedX, 5);
        Assert.Equal(1.0 - (2.0 * CaptionOverlayLayoutCalculator.SafeMarginXNormalized), layout.NormalizedWidth, 5);

        // Margine inferiore ~5-6% broadcast safe area
        double bottomMargin = 1.0 - layout.NormalizedBottom;
        Assert.InRange(bottomMargin, 0.05, 0.06);
        Assert.True(layout.NormalizedY >= CaptionOverlayLayoutCalculator.SafeMarginTopNormalized);

        // Coerenza pixel <-> normalizzato
        Assert.Equal(layout.NormalizedX * width, layout.PixelX, 4);
        Assert.Equal(layout.NormalizedY * height, layout.PixelY, 4);
        Assert.Equal(layout.NormalizedWidth * width, layout.PixelWidth, 4);
        Assert.Equal(layout.NormalizedHeight * height, layout.PixelHeight, 4);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void TopSafeArea_PlacesCaptionsInTopBroadcastSafeArea(int width, int height)
    {
        CaptionOverlayLayout layout = CaptionOverlayLayoutCalculator.Calculate(
            canvasWidth: width,
            canvasHeight: height,
            preset: CaptionPositionPreset.TopSafeArea,
            isLowerThirdActive: true,
            fontScale: 1.0,
            lineCount: 2);

        Assert.False(layout.IsElevatedForLowerThird);
        Assert.Equal(CaptionOverlayLayoutCalculator.SafeMarginTopNormalized, layout.NormalizedY, 5);
        Assert.True(layout.NormalizedBottom <= 1.0 - CaptionOverlayLayoutCalculator.SafeMarginBottomNormalized);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void AutoAvoidLowerThird_MatchesBottomSafeAreaWhenLowerThirdIsOff(int width, int height)
    {
        CaptionOverlayLayout autoOff = CaptionOverlayLayoutCalculator.Calculate(
            width,
            height,
            CaptionPositionPreset.AutoAvoidLowerThird,
            isLowerThirdActive: false,
            fontScale: 1.0,
            lineCount: 2);

        CaptionOverlayLayout bottom = CaptionOverlayLayoutCalculator.Calculate(
            width,
            height,
            CaptionPositionPreset.BottomSafeArea,
            isLowerThirdActive: false,
            fontScale: 1.0,
            lineCount: 2);

        Assert.False(autoOff.IsElevatedForLowerThird);
        Assert.Equal(bottom.NormalizedY, autoOff.NormalizedY, 6);
        Assert.Equal(bottom.NormalizedHeight, autoOff.NormalizedHeight, 6);
        Assert.Equal(bottom.PixelY, autoOff.PixelY, 4);
    }

    [Theory]
    [InlineData(1920, 1080, 1, 1.0)]
    [InlineData(1920, 1080, 2, 1.0)]
    [InlineData(1920, 1080, 3, 1.0)]
    [InlineData(1920, 1080, 3, 1.8)]
    [InlineData(1280, 720, 1, 0.7)]
    [InlineData(1280, 720, 2, 1.2)]
    [InlineData(1280, 720, 3, 1.8)]
    public void AutoAvoidLowerThird_WhenLowerThirdActive_RaisesCleanlyAboveLowerThirdWithinSafeArea(
        int width,
        int height,
        int lineCount,
        double fontScale)
    {
        CaptionOverlayLayout layoutOff = CaptionOverlayLayoutCalculator.Calculate(
            width,
            height,
            CaptionPositionPreset.AutoAvoidLowerThird,
            isLowerThirdActive: false,
            fontScale: fontScale,
            lineCount: lineCount);

        CaptionOverlayLayout layoutOn = CaptionOverlayLayoutCalculator.Calculate(
            width,
            height,
            CaptionPositionPreset.AutoAvoidLowerThird,
            isLowerThirdActive: true,
            fontScale: fontScale,
            lineCount: lineCount);

        Assert.True(layoutOn.IsElevatedForLowerThird);
        // Sollevato rispetto alla posizione con LowerThird OFF
        Assert.True(layoutOn.NormalizedY < layoutOff.NormalizedY);
        Assert.True(layoutOn.PixelBottom < layoutOff.PixelBottom);

        // Nessuna sovrapposizione con la banda LowerThird (con clearance positiva)
        double lowerThirdTopPx = CaptionOverlayLayoutCalculator.LowerThirdTopNormalized * height;
        Assert.True(
            layoutOn.NormalizedBottom < CaptionOverlayLayoutCalculator.LowerThirdTopNormalized,
            $"Expected NormalizedBottom ({layoutOn.NormalizedBottom:F4}) < LowerThirdTop ({CaptionOverlayLayoutCalculator.LowerThirdTopNormalized:F4})");
        Assert.True(layoutOn.PixelBottom < lowerThirdTopPx);

        // Resta strettamente dentro la safe area broadcast verticale e orizzontale
        Assert.True(layoutOn.NormalizedY >= CaptionOverlayLayoutCalculator.SafeMarginTopNormalized - 1e-6);
        Assert.True(layoutOn.NormalizedX >= CaptionOverlayLayoutCalculator.SafeMarginXNormalized - 1e-6);
        Assert.True(layoutOn.NormalizedRight <= 1.0 - CaptionOverlayLayoutCalculator.SafeMarginXNormalized + 1e-6);
    }

    [Theory]
    [InlineData(1920, 1080)]
    [InlineData(1280, 720)]
    public void LineCountOneToThree_IncreasesBoxHeightMonotonically(int width, int height)
    {
        CaptionOverlayLayout oneLine = CaptionOverlayLayoutCalculator.Calculate(
            width, height, CaptionPositionPreset.BottomSafeArea, isLowerThirdActive: false, fontScale: 1.0, lineCount: 1);
        CaptionOverlayLayout twoLines = CaptionOverlayLayoutCalculator.Calculate(
            width, height, CaptionPositionPreset.BottomSafeArea, isLowerThirdActive: false, fontScale: 1.0, lineCount: 2);
        CaptionOverlayLayout threeLines = CaptionOverlayLayoutCalculator.Calculate(
            width, height, CaptionPositionPreset.BottomSafeArea, isLowerThirdActive: false, fontScale: 1.0, lineCount: 3);

        Assert.Equal(1, oneLine.LineCount);
        Assert.Equal(2, twoLines.LineCount);
        Assert.Equal(3, threeLines.LineCount);

        Assert.True(oneLine.PixelHeight < twoLines.PixelHeight);
        Assert.True(twoLines.PixelHeight < threeLines.PixelHeight);

        // Il bordo inferiore rimane ancorato alla stessa linea in BottomSafeArea
        Assert.Equal(oneLine.PixelBottom, twoLines.PixelBottom, 4);
        Assert.Equal(twoLines.PixelBottom, threeLines.PixelBottom, 4);
    }

    [Fact]
    public void InvalidInputs_AreSafelyClamped()
    {
        CaptionOverlayLayout layout = CaptionOverlayLayoutCalculator.Calculate(
            canvasWidth: 0,
            canvasHeight: -10,
            preset: (CaptionPositionPreset)999,
            isLowerThirdActive: true,
            fontScale: double.NaN,
            lineCount: 99);

        Assert.Equal(320, layout.CanvasWidth);
        Assert.Equal(180, layout.CanvasHeight);
        Assert.Equal(CaptionsSettings.DefaultFontScale, layout.FontScale);
        Assert.Equal(CaptionsSettings.MaxMaxLines, layout.LineCount);
        Assert.Equal(CaptionPositionPreset.AutoAvoidLowerThird, layout.Preset);
        Assert.True(layout.IsElevatedForLowerThird);
        Assert.True(layout.NormalizedY >= CaptionOverlayLayoutCalculator.SafeMarginTopNormalized);
        Assert.True(layout.NormalizedBottom < CaptionOverlayLayoutCalculator.LowerThirdTopNormalized);
    }
}
