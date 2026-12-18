using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.App.Controls;

/// <summary>
/// Superficie video broadcast 16:9 per i monitor PVW/PGM e le miniature del Deck Sorgenti.
/// Quando <see cref="FrameBitmap"/> è collegato (PVW/PGM), renderizza i veri frame GPU Direct3D 11
/// provenienti dal readback asincrono ping-pong; altrimenti disegna la miniatura statica pulita delle sorgenti di sistema.
/// </summary>
public sealed class BroadcastVideoSurface : Control
{
    public static readonly StyledProperty<WriteableBitmap?> FrameBitmapProperty =
        AvaloniaProperty.Register<BroadcastVideoSurface, WriteableBitmap?>(nameof(FrameBitmap));

    public static readonly StyledProperty<long> FrameVersionProperty =
        AvaloniaProperty.Register<BroadcastVideoSurface, long>(nameof(FrameVersion));

    public static readonly StyledProperty<InputSource?> PrimarySourceProperty =
        AvaloniaProperty.Register<BroadcastVideoSurface, InputSource?>(nameof(PrimarySource));

    public static readonly StyledProperty<bool> IsThumbnailProperty =
        AvaloniaProperty.Register<BroadcastVideoSurface, bool>(nameof(IsThumbnail), false);

    private static readonly IBrush PureBlackBrush = Brushes.Black;
    private static readonly IBrush SlateBgBrush = new SolidColorBrush(Color.Parse("#0B0C0E"));
    private static readonly IBrush TextPrimaryBrush = new SolidColorBrush(Color.Parse("#E6E8EC"));
    private static readonly IBrush TextMutedBrush = new SolidColorBrush(Color.Parse("#8E95A2"));
    private static readonly IBrush SlateAccentBrush = new SolidColorBrush(Color.Parse("#363D4A"));

    private static readonly IBrush[] SmpteTopBars =
    [
        new SolidColorBrush(Color.Parse("#C0C0C0")),
        new SolidColorBrush(Color.Parse("#C0C000")),
        new SolidColorBrush(Color.Parse("#00C0C0")),
        new SolidColorBrush(Color.Parse("#00C000")),
        new SolidColorBrush(Color.Parse("#C000C0")),
        new SolidColorBrush(Color.Parse("#C00000")),
        new SolidColorBrush(Color.Parse("#0000C0"))
    ];

    private static readonly IBrush[] SmpteMidBars =
    [
        new SolidColorBrush(Color.Parse("#0000C0")),
        new SolidColorBrush(Color.Parse("#131313")),
        new SolidColorBrush(Color.Parse("#C000C0")),
        new SolidColorBrush(Color.Parse("#131313")),
        new SolidColorBrush(Color.Parse("#00C0C0")),
        new SolidColorBrush(Color.Parse("#131313")),
        new SolidColorBrush(Color.Parse("#C0C0C0"))
    ];

    private static readonly Typeface UiBoldTypeface = new("Inter, Segoe UI, Arial", FontStyle.Normal, FontWeight.Bold);
    private static readonly Typeface MonoTypeface = new("Cascadia Mono, Consolas, Courier New", FontStyle.Normal, FontWeight.SemiBold);

    static BroadcastVideoSurface()
    {
        AffectsRender<BroadcastVideoSurface>(
            FrameBitmapProperty,
            FrameVersionProperty,
            PrimarySourceProperty,
            IsThumbnailProperty);
    }

    public BroadcastVideoSurface()
    {
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
    }

    public WriteableBitmap? FrameBitmap
    {
        get => GetValue(FrameBitmapProperty);
        set => SetValue(FrameBitmapProperty, value);
    }

    public long FrameVersion
    {
        get => GetValue(FrameVersionProperty);
        set => SetValue(FrameVersionProperty, value);
    }

    public InputSource? PrimarySource
    {
        get => GetValue(PrimarySourceProperty);
        set => SetValue(PrimarySourceProperty, value);
    }

    public bool IsThumbnail
    {
        get => GetValue(IsThumbnailProperty);
        set => SetValue(IsThumbnailProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var outer = new Rect(Bounds.Size);
        if (outer.Width <= 1 || outer.Height <= 1)
        {
            return;
        }

        // Letterbox / pillarbox nero assoluto attorno al frame 16:9
        context.FillRectangle(PureBlackBrush, outer);
        Rect frame = ComputeAspect16x9Rect(outer);

        // Modalità GPU Live (PVW / PGM nella MainWindow)
        if (FrameBitmap is not null && FrameVersion > 0)
        {
            var srcRect = new Rect(0, 0, FrameBitmap.PixelSize.Width, FrameBitmap.PixelSize.Height);
            context.DrawImage(FrameBitmap, srcRect, frame);
            return;
        }

        // Modalità miniatura statica pulita per le sorgenti di sistema nel Deck
        using (context.PushClip(frame))
        {
            if (PrimarySource?.Kind == SourceKind.TestBars)
            {
                DrawSmpteThumbnail(context, frame);
            }
            else if (PrimarySource is not null)
            {
                DrawSafeSlateThumbnail(context, frame, PrimarySource);
            }
        }
    }

    private void DrawSafeSlateThumbnail(DrawingContext context, Rect frame, InputSource source)
    {
        context.FillRectangle(SlateBgBrush, frame);

        Bitmap? logo = BrandingAssets.LogoWhiteBitmap;
        if (logo is not null && logo.PixelSize.Width > 0 && logo.PixelSize.Height > 0)
        {
            double targetW = frame.Width * 0.44;
            double targetH = targetW * (logo.PixelSize.Height / (double)logo.PixelSize.Width);
            if (targetH > frame.Height * 0.42)
            {
                targetH = frame.Height * 0.42;
                targetW = targetH * (logo.PixelSize.Width / (double)logo.PixelSize.Height);
            }

            var dst = new Rect(
                frame.Center.X - targetW * 0.5,
                frame.Center.Y - targetH * 0.5,
                targetW,
                targetH);
            var src = new Rect(0, 0, logo.PixelSize.Width, logo.PixelSize.Height);

            using (context.PushOpacity(0.90))
            {
                context.DrawImage(logo, src, dst);
            }

            return;
        }

        double lineW = frame.Width * 0.22;
        double centerX = frame.Center.X;
        double centerY = frame.Center.Y;
        var rulePen = new Pen(SlateAccentBrush, 1.0);

        DrawCenteredText(
            context,
            "KH VISION",
            centerX,
            centerY - frame.Height * 0.09,
            Math.Clamp(frame.Height * 0.14, 9, 18),
            UiBoldTypeface,
            TextPrimaryBrush);

        context.DrawLine(
            rulePen,
            new Point(centerX - lineW * 0.5, centerY + frame.Height * 0.04),
            new Point(centerX + lineW * 0.5, centerY + frame.Height * 0.04));

        DrawCenteredText(
            context,
            source.ShortTag,
            centerX,
            centerY + frame.Height * 0.16,
            Math.Clamp(frame.Height * 0.10, 8, 12),
            MonoTypeface,
            TextMutedBrush);
    }

    private static void DrawSmpteThumbnail(DrawingContext context, Rect frame)
    {
        double topH = frame.Height * 0.67;
        double midH = frame.Height * 0.08;
        double botH = frame.Height - topH - midH;
        double barW = frame.Width / 7.0;

        for (int i = 0; i < 7; i++)
        {
            double x = frame.X + i * barW;
            double w = i == 6 ? (frame.Right - x) : (barW + 0.5);
            context.FillRectangle(SmpteTopBars[i], new Rect(x, frame.Y, w, topH + 0.5));
            context.FillRectangle(SmpteMidBars[i], new Rect(x, frame.Y + topH, w, midH + 0.5));
        }

        double botY = frame.Y + topH + midH;
        double segW = frame.Width / 6.0;
        context.FillRectangle(new SolidColorBrush(Color.Parse("#00214C")), new Rect(frame.X, botY, segW + 0.5, botH));
        context.FillRectangle(new SolidColorBrush(Color.Parse("#FFFFFF")), new Rect(frame.X + segW, botY, segW + 0.5, botH));
        context.FillRectangle(new SolidColorBrush(Color.Parse("#32006A")), new Rect(frame.X + segW * 2, botY, segW + 0.5, botH));
        context.FillRectangle(new SolidColorBrush(Color.Parse("#131313")), new Rect(frame.X + segW * 3, botY, frame.Right - (frame.X + segW * 3), botH));

        // Pista sync discreta in basso (coerente con texture GPU 1080p)
        var trackRect = new Rect(
            frame.X + frame.Width * 0.125,
            frame.Y + frame.Height * 0.90,
            frame.Width * 0.75,
            Math.Max(2.5, frame.Height * 0.045));
        context.FillRectangle(new SolidColorBrush(Color.Parse("#111214")), trackRect);
        context.FillRectangle(
            new SolidColorBrush(Color.Parse("#E6E8EC")),
            new Rect(trackRect.Center.X - trackRect.Width * 0.03, trackRect.Y, trackRect.Width * 0.06, trackRect.Height));
    }

    private static void DrawCenteredText(
        DrawingContext context,
        string text,
        double centerX,
        double centerY,
        double fontSize,
        Typeface typeface,
        IBrush brush)
    {
        var ft = new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            brush);

        context.DrawText(ft, new Point(centerX - ft.Width * 0.5, centerY - ft.Height * 0.5));
    }

    private static Rect ComputeAspect16x9Rect(Rect outer)
    {
        const double targetRatio = 16.0 / 9.0;
        double currentRatio = outer.Width / outer.Height;

        if (currentRatio > targetRatio)
        {
            double width = outer.Height * targetRatio;
            double x = outer.X + (outer.Width - width) * 0.5;
            return new Rect(x, outer.Y, width, outer.Height);
        }
        else
        {
            double height = outer.Width / targetRatio;
            double y = outer.Y + (outer.Height - height) * 0.5;
            return new Rect(outer.X, y, outer.Width, height);
        }
    }
}
