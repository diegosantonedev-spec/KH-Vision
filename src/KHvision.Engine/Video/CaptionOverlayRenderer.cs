using System.Runtime.InteropServices;
using KHvision.Core.Captions;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Renderer premultiplied BGRA32 dedicato al layer GPU Offline Live Captions.
/// Usa GDI+ nativo (gdiplus.dll) con pillola broadcast a bordi morbidi, testo bianco nitido
/// con doppia ombra ad alto contrasto (leggibile anche con BackgroundOpacity = 0) e cache
/// rigorosa su chiave visiva: zero lavoro CPU/GPU quando !IsOnAir || IsPanicMuted || !HasVisibleText.
/// </summary>
internal sealed class CaptionOverlayRenderer : IDisposable
{
    private readonly int _canvasWidth;
    private readonly int _canvasHeight;
    private readonly ID3D11Texture2D _captionTexture;
    private readonly ID3D11ShaderResourceView _captionSrv;
    private readonly byte[] _pixels;

    private CaptionRenderKey? _lastRenderedKey;
    private bool _hasVisibleContent;
    private bool _disposed;

    public CaptionOverlayRenderer(ID3D11Device device, int canvasWidth, int canvasHeight)
    {
        GdiPlusNative.EnsureInitialized();

        _canvasWidth = Math.Max(320, canvasWidth);
        _canvasHeight = Math.Max(180, canvasHeight);
        _pixels = new byte[_canvasWidth * _canvasHeight * 4];
        (_captionTexture, _captionSrv) = CreateDynamicBgraTexture(device, _canvasWidth, _canvasHeight);
    }

    public ID3D11ShaderResourceView CaptionSrv => _captionSrv;
    public bool HasVisibleContent => _hasVisibleContent;

    /// <summary>
    /// Chiamato sul thread compositor D3D11: restituisce true se il layer va compositato in questo frame.
    /// Quando !IsOnAir || IsPanicMuted || !HasVisibleText esegue un solo check booleano (zero rasterizzazione e zero upload GPU).
    /// </summary>
    public bool UpdateIfDirty(
        ID3D11DeviceContext ctx,
        CaptionDisplayState state,
        CaptionsSettings settings,
        bool isLowerThirdOnAir)
    {
        if (_disposed || !state.IsOnAir || state.IsPanicMuted || !state.HasVisibleText)
        {
            _hasVisibleContent = false;
            return false;
        }

        double roundedFontScale = Math.Round(
            Math.Clamp(settings.FontScale, CaptionsSettings.MinFontScale, CaptionsSettings.MaxFontScale),
            3);
        double roundedBgOpacity = Math.Round(
            Math.Clamp(settings.BackgroundOpacity, CaptionsSettings.MinBackgroundOpacity, CaptionsSettings.MaxBackgroundOpacity),
            3);

        var key = new CaptionRenderKey(
            SequenceNumber: state.SequenceNumber,
            IsOnAir: state.IsOnAir,
            IsPanicMuted: state.IsPanicMuted,
            Line1: state.Line1 ?? string.Empty,
            Line2: state.Line2 ?? string.Empty,
            Line3: state.Line3 ?? string.Empty,
            PositionPreset: settings.PositionPreset,
            FontScale: roundedFontScale,
            BackgroundOpacity: roundedBgOpacity,
            IsLowerThirdOnAir: isLowerThirdOnAir,
            CanvasWidth: _canvasWidth,
            CanvasHeight: _canvasHeight);

        if (_lastRenderedKey.HasValue && _lastRenderedKey.Value.Equals(key))
        {
            _hasVisibleContent = true;
            return true;
        }

        _lastRenderedKey = key;
        Array.Clear(_pixels, 0, _pixels.Length);

        bool drew = RenderCaptionPixels(key);
        _hasVisibleContent = drew;
        if (drew)
        {
            UploadBufferToTexture(ctx, _captionTexture, _pixels, _canvasWidth, _canvasHeight);
        }

        return drew;
    }

    private bool RenderCaptionPixels(CaptionRenderKey key)
    {
        var lines = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(key.Line1)) lines.Add(key.Line1.Trim());
        if (!string.IsNullOrWhiteSpace(key.Line2)) lines.Add(key.Line2.Trim());
        if (!string.IsNullOrWhiteSpace(key.Line3)) lines.Add(key.Line3.Trim());

        if (lines.Count == 0)
        {
            return false;
        }

        CaptionOverlayLayout layout = CaptionOverlayLayoutCalculator.Calculate(
            canvasWidth: key.CanvasWidth,
            canvasHeight: key.CanvasHeight,
            preset: key.PositionPreset,
            isLowerThirdActive: key.IsLowerThirdOnAir,
            fontScale: key.FontScale,
            lineCount: lines.Count);

        WithGdiGraphics(_pixels, _canvasWidth, _canvasHeight, g =>
        {
            float fontSize = (float)layout.FontSizePx;
            float lineHeight = (float)layout.LineHeightPx;
            float padX = (float)layout.PaddingXPx;
            float padY = (float)layout.PaddingYPx;
            float maxBoxWidth = (float)layout.PixelWidth;
            float maxTextWidth = Math.Max(64f, maxBoxWidth - (2f * padX));

            using var font = GdiFontScope.Create("Segoe UI", fontSize, bold: true);
            using var format = GdiStringFormatScope.Create(align: 1, lineAlign: 1, noWrap: true);

            float maxMeasuredW = 0f;
            for (int i = 0; i < lines.Count; i++)
            {
                float w = MeasureTextWidth(g, lines[i], font.Handle, format.Handle, maxTextWidth);
                if (w > maxMeasuredW)
                {
                    maxMeasuredW = w;
                }
            }

            float minBoxWidth = Math.Min(maxBoxWidth, Math.Max(220f, fontSize * 6.0f));
            float boxW = Math.Clamp(maxMeasuredW + (2f * padX) + 12f, minBoxWidth, maxBoxWidth);
            float boxH = (float)layout.PixelHeight;
            float boxX = (_canvasWidth - boxW) * 0.5f;
            float boxY = (float)layout.PixelY;
            float radius = (float)Math.Min(layout.CornerRadiusPx, Math.Min(boxW, boxH) * 0.45f);

            // 1. Pillola / box broadcast centrata con angoli morbidi e BackgroundOpacity configurabile
            byte bgAlpha = (byte)Math.Clamp((int)Math.Round(key.BackgroundOpacity * 255.0), 0, 255);
            if (bgAlpha > 0)
            {
                FillRoundedRect(g, boxX, boxY, boxW, boxH, radius, MakeArgb(bgAlpha, 0x0A, 0x0C, 0x10));

                if (bgAlpha >= 38)
                {
                    byte borderAlpha = (byte)Math.Clamp((int)Math.Round(bgAlpha * 0.48), 24, 150);
                    DrawRoundedRectOutline(
                        g,
                        boxX + 0.5f,
                        boxY + 0.5f,
                        boxW - 1f,
                        boxH - 1f,
                        radius,
                        1.25f,
                        MakeArgb(borderAlpha, 0x3A, 0x41, 0x4E));
                }
            }

            // 2. Testo bianco nitido centrato con ombra broadcast ad alto contrasto (leggibile anche con opacità 0)
            float textX = boxX + padX;
            float textW = Math.Max(32f, boxW - (2f * padX));
            float totalTextH = lines.Count * lineHeight;
            float startY = boxY + Math.Max(padY * 0.5f, (boxH - totalTextH) * 0.5f);

            float shadowOffset = Math.Clamp(fontSize * 0.055f, 1.5f, 3.5f);
            byte softHaloAlpha = bgAlpha < 96 ? (byte)215 : (byte)165;
            int softShadowArgb = MakeArgb(softHaloAlpha, 0x00, 0x00, 0x00);
            int deepShadowArgb = MakeArgb(240, 0x00, 0x00, 0x00);
            int textArgb = MakeArgb(255, 0xFA, 0xFB, 0xFC);

            for (int i = 0; i < lines.Count; i++)
            {
                float lineY = startY + (i * lineHeight);
                string line = lines[i];

                // Ombra morbida di contrasto + drop shadow direzionale per leggibilità su sfondi chiari
                DrawText(g, line, font.Handle, format.Handle, textX - 1f, lineY + 1f, textW, lineHeight, softShadowArgb);
                DrawText(g, line, font.Handle, format.Handle, textX + shadowOffset, lineY + shadowOffset, textW, lineHeight, deepShadowArgb);
                DrawText(g, line, font.Handle, format.Handle, textX, lineY, textW, lineHeight, textArgb);
            }
        });

        return true;
    }

    private static unsafe void WithGdiGraphics(byte[] pbgraBuffer, int width, int height, Action<nint> drawAction)
    {
        fixed (byte* ptr = pbgraBuffer)
        {
            nint bitmap = nint.Zero;
            nint graphics = nint.Zero;
            try
            {
                int status = GdiPlusNative.GdipCreateBitmapFromScan0(
                    width,
                    height,
                    width * 4,
                    GdiPlusNative.PixelFormat32bppPARGB,
                    (nint)ptr,
                    out bitmap);
                if (status != 0 || bitmap == nint.Zero)
                {
                    return;
                }

                status = GdiPlusNative.GdipGetImageGraphicsContext(bitmap, out graphics);
                if (status != 0 || graphics == nint.Zero)
                {
                    return;
                }

                GdiPlusNative.GdipSetSmoothingMode(graphics, GdiPlusNative.SmoothingModeAntiAlias);
                GdiPlusNative.GdipSetTextRenderingHint(graphics, GdiPlusNative.TextRenderingHintAntiAlias);

                drawAction(graphics);
            }
            finally
            {
                if (graphics != nint.Zero)
                {
                    GdiPlusNative.GdipDeleteGraphics(graphics);
                }

                if (bitmap != nint.Zero)
                {
                    GdiPlusNative.GdipDisposeImage(bitmap);
                }
            }
        }
    }

    private static void FillRoundedRect(nint graphics, float x, float y, float w, float h, float radius, int argb)
    {
        if (GdiPlusNative.GdipCreateSolidFill(argb, out nint brush) != 0 || brush == nint.Zero)
        {
            return;
        }

        try
        {
            if (radius <= 0.5f)
            {
                GdiPlusNative.GdipFillRectangle(graphics, brush, x, y, w, h);
                return;
            }

            nint path = CreateRoundedRectPath(x, y, w, h, radius);
            if (path == nint.Zero)
            {
                GdiPlusNative.GdipFillRectangle(graphics, brush, x, y, w, h);
                return;
            }

            try
            {
                GdiPlusNative.GdipFillPath(graphics, brush, path);
            }
            finally
            {
                GdiPlusNative.GdipDeletePath(path);
            }
        }
        finally
        {
            GdiPlusNative.GdipDeleteBrush(brush);
        }
    }

    private static void DrawRoundedRectOutline(
        nint graphics,
        float x,
        float y,
        float w,
        float h,
        float radius,
        float strokeWidth,
        int argb)
    {
        if (GdiPlusNative.GdipCreatePen1(argb, strokeWidth, GdiPlusNative.UnitPixel, out nint pen) != 0 || pen == nint.Zero)
        {
            return;
        }

        try
        {
            if (radius <= 0.5f)
            {
                GdiPlusNative.GdipDrawRectangle(graphics, pen, x, y, w, h);
                return;
            }

            nint path = CreateRoundedRectPath(x, y, w, h, radius);
            if (path == nint.Zero)
            {
                GdiPlusNative.GdipDrawRectangle(graphics, pen, x, y, w, h);
                return;
            }

            try
            {
                GdiPlusNative.GdipDrawPath(graphics, pen, path);
            }
            finally
            {
                GdiPlusNative.GdipDeletePath(path);
            }
        }
        finally
        {
            GdiPlusNative.GdipDeletePen(pen);
        }
    }

    private static nint CreateRoundedRectPath(float x, float y, float w, float h, float radius)
    {
        if (GdiPlusNative.GdipCreatePath(0, out nint path) != 0 || path == nint.Zero)
        {
            return nint.Zero;
        }

        float d = Math.Min(radius * 2f, Math.Min(w, h));
        GdiPlusNative.GdipAddPathArc(path, x, y, d, d, 180f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x + w - d, y, d, d, 270f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x + w - d, y + h - d, d, d, 0f, 90f);
        GdiPlusNative.GdipAddPathArc(path, x, y + h - d, d, d, 90f, 90f);
        GdiPlusNative.GdipClosePathFigure(path);
        return path;
    }

    private static float MeasureTextWidth(nint graphics, string text, nint font, nint format, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font == nint.Zero)
        {
            return 0f;
        }

        var layout = new GdiPlusNative.RectF(0f, 0f, maxWidth, 240f);
        int status = GdiPlusNative.GdipMeasureString(
            graphics,
            text,
            text.Length,
            font,
            ref layout,
            format,
            out GdiPlusNative.RectF bounds,
            out _,
            out _);

        return status == 0 ? bounds.Width : text.Length * 18f;
    }

    private static void DrawText(
        nint graphics,
        string text,
        nint font,
        nint format,
        float x,
        float y,
        float w,
        float h,
        int argb)
    {
        if (string.IsNullOrEmpty(text) || font == nint.Zero)
        {
            return;
        }

        if (GdiPlusNative.GdipCreateSolidFill(argb, out nint brush) != 0 || brush == nint.Zero)
        {
            return;
        }

        try
        {
            var layout = new GdiPlusNative.RectF(x, y, w, h);
            GdiPlusNative.GdipDrawString(graphics, text, text.Length, font, ref layout, format, brush);
        }
        finally
        {
            GdiPlusNative.GdipDeleteBrush(brush);
        }
    }

    private static int MakeArgb(byte a, byte r, byte g, byte b) =>
        unchecked((a << 24) | (r << 16) | (g << 8) | b);

    private static unsafe void UploadBufferToTexture(
        ID3D11DeviceContext ctx,
        ID3D11Texture2D texture,
        byte[] pixels,
        int width,
        int height)
    {
        MappedSubresource mapped = ctx.Map(texture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int srcPitch = width * 4;
            int dstPitch = (int)mapped.RowPitch;
            fixed (byte* srcPtr = pixels)
            {
                byte* dstPtr = (byte*)mapped.DataPointer;
                if (dstPitch == srcPitch)
                {
                    Buffer.MemoryCopy(srcPtr, dstPtr, pixels.Length, pixels.Length);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.MemoryCopy(srcPtr + y * srcPitch, dstPtr + y * dstPitch, srcPitch, srcPitch);
                    }
                }
            }
        }
        finally
        {
            ctx.Unmap(texture, 0);
        }
    }

    private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateDynamicBgraTexture(
        ID3D11Device device,
        int width,
        int height)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Dynamic,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.Write,
            MiscFlags = ResourceOptionFlags.None
        };

        var tex = device.CreateTexture2D(desc);
        var srv = device.CreateShaderResourceView(tex);
        return (tex, srv);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _captionSrv.Dispose();
        _captionTexture.Dispose();
    }

    private readonly record struct CaptionRenderKey(
        long SequenceNumber,
        bool IsOnAir,
        bool IsPanicMuted,
        string Line1,
        string Line2,
        string Line3,
        CaptionPositionPreset PositionPreset,
        double FontScale,
        double BackgroundOpacity,
        bool IsLowerThirdOnAir,
        int CanvasWidth,
        int CanvasHeight);

    private readonly struct GdiFontScope : IDisposable
    {
        private readonly nint _family;
        public nint Handle { get; }

        private GdiFontScope(nint family, nint font)
        {
            _family = family;
            Handle = font;
        }

        public static GdiFontScope Create(string familyName, float pixelSize, bool bold)
        {
            nint family = nint.Zero;
            if (GdiPlusNative.GdipCreateFontFamilyFromName(familyName, nint.Zero, out family) != 0 || family == nint.Zero)
            {
                GdiPlusNative.GdipGetGenericFontFamilySansSerif(out family);
            }

            nint font = nint.Zero;
            if (family != nint.Zero)
            {
                GdiPlusNative.GdipCreateFont(family, pixelSize, bold ? 1 : 0, GdiPlusNative.UnitPixel, out font);
            }

            return new GdiFontScope(family, font);
        }

        public void Dispose()
        {
            if (Handle != nint.Zero)
            {
                GdiPlusNative.GdipDeleteFont(Handle);
            }

            if (_family != nint.Zero)
            {
                GdiPlusNative.GdipDeleteFontFamily(_family);
            }
        }
    }

    private readonly struct GdiStringFormatScope : IDisposable
    {
        public nint Handle { get; }

        private GdiStringFormatScope(nint handle) => Handle = handle;

        public static GdiStringFormatScope Create(int align, int lineAlign, bool noWrap)
        {
            nint handle = nint.Zero;
            if (GdiPlusNative.GdipCreateStringFormat(noWrap ? 0x00001000 : 0, 0, out handle) == 0 && handle != nint.Zero)
            {
                GdiPlusNative.GdipSetStringFormatAlign(handle, align);
                GdiPlusNative.GdipSetStringFormatLineAlign(handle, lineAlign);
                GdiPlusNative.GdipSetStringFormatTrimming(handle, 3); // EllipsisCharacter
            }

            return new GdiStringFormatScope(handle);
        }

        public void Dispose()
        {
            if (Handle != nint.Zero)
            {
                GdiPlusNative.GdipDeleteStringFormat(Handle);
            }
        }
    }

    private static class GdiPlusNative
    {
        public const int PixelFormat32bppPARGB = 0x000E200B;
        public const int SmoothingModeAntiAlias = 4;
        public const int TextRenderingHintAntiAlias = 4;
        public const int UnitPixel = 2;

        private static readonly object InitLock = new();
        private static nint _token;
        private static bool _initialized;

        public static void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }

            lock (InitLock)
            {
                if (_initialized)
                {
                    return;
                }

                var input = new GdiplusStartupInput { GdiplusVersion = 1 };
                GdiplusStartup(out _token, ref input, nint.Zero);
                _initialized = true;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct GdiplusStartupInput
        {
            public uint GdiplusVersion;
            public nint DebugEventCallback;
            public int SuppressBackgroundThread;
            public int SuppressExternalCodecs;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RectF(float x, float y, float width, float height)
        {
            public float X = x;
            public float Y = y;
            public float Width = width;
            public float Height = height;
        }

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdiplusStartup(out nint token, ref GdiplusStartupInput input, nint output);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int format, nint scan0, out nint bitmap);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDisposeImage(nint image);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipGetImageGraphicsContext(nint image, out nint graphics);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeleteGraphics(nint graphics);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSetSmoothingMode(nint graphics, int smoothingMode);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSetTextRenderingHint(nint graphics, int textRenderingHint);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreateSolidFill(int color, out nint brush);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeleteBrush(nint brush);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreatePen1(int color, float width, int unit, out nint pen);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeletePen(nint pen);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipFillRectangle(nint graphics, nint brush, float x, float y, float width, float height);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDrawRectangle(nint graphics, nint pen, float x, float y, float width, float height);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreatePath(int brushMode, out nint path);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeletePath(nint path);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipAddPathArc(nint path, float x, float y, float width, float height, float startAngle, float sweepAngle);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipClosePathFigure(nint path);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipFillPath(nint graphics, nint brush, nint path);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDrawPath(nint graphics, nint pen, nint path);

        [DllImport("gdiplus.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GdipCreateFontFamilyFromName(string name, nint fontCollection, out nint fontFamily);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipGetGenericFontFamilySansSerif(out nint nativeFamily);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeleteFontFamily(nint fontFamily);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreateFont(nint fontFamily, float emSize, int style, int unit, out nint font);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeleteFont(nint font);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipCreateStringFormat(int formatAttributes, ushort language, out nint format);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipDeleteStringFormat(nint format);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSetStringFormatAlign(nint format, int align);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSetStringFormatLineAlign(nint format, int align);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipSetStringFormatTrimming(nint format, int trimming);

        [DllImport("gdiplus.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GdipMeasureString(
            nint graphics,
            string str,
            int length,
            nint font,
            ref RectF layoutRect,
            nint stringFormat,
            out RectF boundingBox,
            out int codepointsFitted,
            out int linesFilled);

        [DllImport("gdiplus.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GdipDrawString(
            nint graphics,
            string str,
            int length,
            nint font,
            ref RectF layoutRect,
            nint stringFormat,
            nint brush);
    }
}
