using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using KHvision.Core.Models;

namespace KHvision.App.Controls;

/// <summary>
/// VU Meter verticale stereo (L/R) a segmenti LED con scala dBFS e indicatore Peak Hold.
/// Colorazione semantica broadcast: Verde (-60..-12 dB), Ambra (-12..-3 dB), Rosso (-3..0 dB).
/// </summary>
public sealed class StereoVuMeter : Control
{
    public static readonly StyledProperty<AudioMeterLevels> LevelsProperty =
        AvaloniaProperty.Register<StereoVuMeter, AudioMeterLevels>(
            nameof(Levels),
            AudioMeterLevels.Silent);

    private const int SegmentCount = 24;

    private static readonly IBrush HousingBgBrush = new SolidColorBrush(Color.Parse("#111214"));
    private static readonly Pen HousingBorderPen = new(new SolidColorBrush(Color.Parse("#2E323B")), 1.0);

    private static readonly IBrush GreenLitBrush = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush GreenDimBrush = new SolidColorBrush(Color.Parse("#16231B"));
    private static readonly IBrush AmberLitBrush = new SolidColorBrush(Color.Parse("#F59E0B"));
    private static readonly IBrush AmberDimBrush = new SolidColorBrush(Color.Parse("#272013"));
    private static readonly IBrush RedLitBrush = new SolidColorBrush(Color.Parse("#EF4444"));
    private static readonly IBrush RedDimBrush = new SolidColorBrush(Color.Parse("#2B1718"));

    private static readonly IBrush ScaleTextBrush = new SolidColorBrush(Color.Parse("#7B8290"));
    private static readonly IBrush ChannelTextBrush = new SolidColorBrush(Color.Parse("#AEB5C2"));
    private static readonly Typeface MonoTypeface = new("Cascadia Mono, Consolas, Courier New", FontStyle.Normal, FontWeight.SemiBold);

    private static readonly int[] ScaleMarksDb = [0, -6, -12, -24, -48];

    static StereoVuMeter()
    {
        AffectsRender<StereoVuMeter>(LevelsProperty);
    }

    public AudioMeterLevels Levels
    {
        get => GetValue(LevelsProperty);
        set => SetValue(LevelsProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var rect = new Rect(Bounds.Size);
        if (rect.Width < 24 || rect.Height < 40)
        {
            return;
        }

        // Alloggiamento dark matte con bordo 1px
        context.DrawRectangle(HousingBgBrush, HousingBorderPen, rect.Deflate(0.5), 2, 2);

        const double topPad = 6;
        const double bottomFooter = 16;
        const double leftScaleWidth = 22;
        const double rightPad = 5;
        const double barGap = 3;

        double meterTop = topPad;
        double meterHeight = Math.Max(20, rect.Height - topPad - bottomFooter);
        double barsStartX = leftScaleWidth;
        double barsTotalW = Math.Max(12, rect.Width - leftScaleWidth - rightPad);
        double barW = Math.Max(4, (barsTotalW - barGap) * 0.5);

        double leftBarX = barsStartX;
        double rightBarX = barsStartX + barW + barGap;

        var levels = Levels;
        DrawChannelBar(context, leftBarX, meterTop, barW, meterHeight, levels.LeftDb, levels.LeftPeakDb);
        DrawChannelBar(context, rightBarX, meterTop, barW, meterHeight, levels.RightDb, levels.RightPeakDb);

        // Scala dB minimale a sinistra
        foreach (int db in ScaleMarksDb)
        {
            double norm = DbToNormalized(db);
            double y = meterTop + meterHeight * (1.0 - norm);
            string label = db == 0 ? "0" : db.ToString(CultureInfo.InvariantCulture);

            var ft = new FormattedText(
                label,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                MonoTypeface,
                8.5,
                ScaleTextBrush);

            double textY = Math.Clamp(y - ft.Height * 0.5, meterTop - 2, meterTop + meterHeight - ft.Height + 1);
            context.DrawText(ft, new Point(leftScaleWidth - ft.Width - 3, textY));
        }

        // Etichette L / R in basso
        DrawChannelLabel(context, "L", leftBarX + barW * 0.5, rect.Height - bottomFooter + 2);
        DrawChannelLabel(context, "R", rightBarX + barW * 0.5, rect.Height - bottomFooter + 2);
    }

    private static void DrawChannelBar(
        DrawingContext context,
        double x,
        double top,
        double width,
        double height,
        double levelDb,
        double peakDb)
    {
        double segGap = 1.5;
        double segHeight = Math.Max(1.5, (height - segGap * (SegmentCount - 1)) / SegmentCount);
        double levelNorm = DbToNormalized(levelDb);
        int litSegments = levelDb <= AudioMeterLevels.MinDb + 0.5
            ? 0
            : (int)Math.Round(levelNorm * SegmentCount);

        int peakSegment = peakDb <= AudioMeterLevels.MinDb + 0.5
            ? -1
            : Math.Clamp((int)Math.Ceiling(DbToNormalized(peakDb) * SegmentCount) - 1, 0, SegmentCount - 1);

        for (int i = 0; i < SegmentCount; i++)
        {
            // i = 0 in basso (-60dB), i = SegmentCount - 1 in alto (0dB)
            double segTop = top + height - (i + 1) * segHeight - i * segGap;
            double segDb = AudioMeterLevels.MinDb + ((i + 1) / (double)SegmentCount) * (AudioMeterLevels.MaxDb - AudioMeterLevels.MinDb);

            bool isLit = i < litSegments || i == peakSegment;
            IBrush brush = GetSegmentBrush(segDb, isLit);

            context.FillRectangle(brush, new Rect(x, segTop, width, segHeight));
        }
    }

    private static IBrush GetSegmentBrush(double segmentDb, bool isLit)
    {
        if (segmentDb > -3.0)
        {
            return isLit ? RedLitBrush : RedDimBrush;
        }

        if (segmentDb > -12.0)
        {
            return isLit ? AmberLitBrush : AmberDimBrush;
        }

        return isLit ? GreenLitBrush : GreenDimBrush;
    }

    private static double DbToNormalized(double db)
    {
        double clamped = Math.Clamp(db, AudioMeterLevels.MinDb, AudioMeterLevels.MaxDb);
        return (clamped - AudioMeterLevels.MinDb) / (AudioMeterLevels.MaxDb - AudioMeterLevels.MinDb);
    }

    private static void DrawChannelLabel(DrawingContext context, string label, double centerX, double y)
    {
        var ft = new FormattedText(
            label,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            MonoTypeface,
            9.5,
            ChannelTextBrush);

        context.DrawText(ft, new Point(centerX - ft.Width * 0.5, y));
    }
}
