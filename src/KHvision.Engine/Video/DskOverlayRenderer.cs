using System.Globalization;
using System.Runtime.InteropServices;
using KHvision.Core.Enums;
using KHvision.Core.Models;
using StbImageSharp;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Renderer 1920x1080 premultiplied BGRA32 per il Downstream Keyer (DSK) e l'eventuale overlay KH Timer.
/// Le texture GPU vengono rigenerate e caricate SOLO quando cambia testo, logo, stato o secondo visualizzato
/// (zero overhead nel loop 60fps: il compositor esegue un singolo campionamento nel pixel shader).
/// Usa GDI+ nativo di Windows (gdiplus.dll) per tipografia anti-aliased nitida e StbImageSharp per loghi PNG.
/// </summary>
internal sealed class DskOverlayRenderer : IDisposable
{
    public const int Width = 1920;
    public const int Height = 1080;

    // Margine broadcast title-safe 5%
    private const int SafeMarginX = 96;
    private const int SafeMarginY = 54;

    private readonly ID3D11Texture2D _dskTexture;
    private readonly ID3D11ShaderResourceView _dskSrv;
    private readonly ID3D11Texture2D _timerTexture;
    private readonly ID3D11ShaderResourceView _timerSrv;

    private readonly byte[] _dskPixels = new byte[Width * Height * 4];
    private readonly byte[] _timerPixels = new byte[Width * Height * 4];

    // Cache logo decodificato per evitare riletture disco durante variazioni di scala/opacità/angolo
    private string? _cachedLogoPath;
    private byte[]? _cachedLogoRgba;
    private int _cachedLogoWidth;
    private int _cachedLogoHeight;

    private byte[]? _officialLogoRgba;
    private int _officialLogoWidth;
    private int _officialLogoHeight;
    private bool _officialLogoLoaded;

    private DskRenderKey? _lastDskKey;
    private TimerRenderKey? _lastTimerKey;
    private bool _hasVisibleDskContent;
    private bool _hasVisibleTimerContent;
    private bool _disposed;

    public DskOverlayRenderer(ID3D11Device device)
    {
        GdiPlusNative.EnsureInitialized();

        (_dskTexture, _dskSrv) = CreateDynamicBgraTexture(device);
        (_timerTexture, _timerSrv) = CreateDynamicBgraTexture(device);
    }

    public ID3D11ShaderResourceView DskSrv => _dskSrv;
    public ID3D11ShaderResourceView TimerSrv => _timerSrv;
    public bool HasVisibleDskContent => _hasVisibleDskContent;
    public bool HasVisibleTimerContent => _hasVisibleTimerContent;

    /// <summary>
    /// Carica e valida un file immagine PNG/JPG/BMP per il Logo Evento (Bug) del DSK.
    /// </summary>
    public bool TryPreloadCustomLogo(string? imagePath, out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            _cachedLogoPath = null;
            _cachedLogoRgba = null;
            _cachedLogoWidth = 0;
            _cachedLogoHeight = 0;
            return true;
        }

        if (!File.Exists(imagePath))
        {
            errorMessage = $"File logo DSK non trovato: '{imagePath}'";
            return false;
        }

        try
        {
            using FileStream stream = File.OpenRead(imagePath);
            ImageResult decoded = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            if (decoded.Width <= 0 || decoded.Height <= 0 || decoded.Data is null || decoded.Data.Length < decoded.Width * decoded.Height * 4)
            {
                errorMessage = "Immagine logo DSK non valida o vuota.";
                return false;
            }

            _cachedLogoPath = imagePath;
            _cachedLogoRgba = decoded.Data;
            _cachedLogoWidth = decoded.Width;
            _cachedLogoHeight = decoded.Height;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Errore caricamento logo DSK: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Chiamato sul thread compositor D3D11: aggiorna la texture DSK solo se lo stato visuale è cambiato.
    /// </summary>
    public void UpdateDskIfDirty(ID3D11DeviceContext ctx, DskState state)
    {
        if (_disposed)
        {
            return;
        }

        var key = new DskRenderKey(
            state.ActiveKind,
            state.LowerThird.Title ?? string.Empty,
            state.LowerThird.Subtitle ?? string.Empty,
            state.LowerThird.Position,
            state.LowerThird.AccentColorHex ?? "#E6E8EC",
            state.Logo.ImagePath ?? string.Empty,
            state.Logo.Corner,
            Math.Round(Math.Clamp(state.Logo.ScalePercent, 5.0, 25.0), 1),
            Math.Round(Math.Clamp(state.Logo.Opacity, 0.1, 1.0), 2),
            state.Logo.UseOfficialBrandLogo);

        if (_lastDskKey.HasValue && _lastDskKey.Value.Equals(key))
        {
            return;
        }

        _lastDskKey = key;
        Array.Clear(_dskPixels, 0, _dskPixels.Length);

        bool drew = key.Kind switch
        {
            DskOverlayKind.LowerThird => RenderLowerThird(key),
            DskOverlayKind.NoticeBanner => RenderNoticeBanner(key),
            DskOverlayKind.EventLogo => RenderEventLogo(key),
            _ => false
        };

        _hasVisibleDskContent = drew;
        UploadBufferToTexture(ctx, _dskTexture, _dskPixels);
    }

    /// <summary>
    /// Chiamato sul thread compositor D3D11: aggiorna la texture overlay KH Timer solo quando cambia il secondo o lo stato.
    /// </summary>
    public void UpdateTimerOverlayIfDirty(ID3D11DeviceContext ctx, bool showOnProgram, KhTimerState timer, DskState dskState)
    {
        if (_disposed)
        {
            return;
        }

        bool visible = showOnProgram && timer.IsConnected;
        bool avoidTopRight = dskState.IsOnAir &&
                             dskState.ActiveKind == DskOverlayKind.EventLogo &&
                             dskState.Logo.Corner == DskLogoCorner.TopRight;

        string timeText = visible ? FormatTimerText(timer) : string.Empty;
        string partTitle = visible ? ResolveTimerSubtitle(timer) : string.Empty;
        int severity = !visible ? 0 : (timer.IsOvertime ? 3 : (timer.IsWarning ? 2 : 1));

        var key = new TimerRenderKey(visible, timeText, partTitle, severity, avoidTopRight);
        if (_lastTimerKey.HasValue && _lastTimerKey.Value.Equals(key))
        {
            return;
        }

        _lastTimerKey = key;
        Array.Clear(_timerPixels, 0, _timerPixels.Length);

        if (visible)
        {
            RenderKhTimerBadge(timeText, partTitle, severity, avoidTopRight);
            _hasVisibleTimerContent = true;
        }
        else
        {
            _hasVisibleTimerContent = false;
        }

        UploadBufferToTexture(ctx, _timerTexture, _timerPixels);
    }

    private bool RenderLowerThird(DskRenderKey key)
    {
        string title = key.Title.Trim();
        string subtitle = key.Subtitle.Trim();
        if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(subtitle))
        {
            return false;
        }

        int accentArgb = ParseHexArgb(key.AccentHex, alpha: 255, fallbackRgb: 0xE6E8EC);

        WithGdiGraphics(_dskPixels, g =>
        {
            using var titleFont = GdiFontScope.Create("Segoe UI", 36f, bold: true);
            using var subFont = GdiFontScope.Create("Segoe UI", 23f, bold: false);
            using var format = GdiStringFormatScope.Create(align: 0, lineAlign: 1, noWrap: true);

            float maxTextW = 1120f;
            float titleW = string.IsNullOrEmpty(title) ? 0f : MeasureTextWidth(g, title, titleFont.Handle, format.Handle, maxTextW);
            float subW = string.IsNullOrEmpty(subtitle) ? 0f : MeasureTextWidth(g, subtitle, subFont.Handle, format.Handle, maxTextW);

            float contentW = Math.Clamp(Math.Max(titleW, subW) + 64f, 420f, 1220f);
            bool hasBoth = !string.IsNullOrEmpty(title) && !string.IsNullOrEmpty(subtitle);
            float boxH = hasBoth ? 112f : 76f;

            float boxX = key.Position switch
            {
                DskLowerThirdPosition.BottomCenter => (Width - contentW) * 0.5f,
                DskLowerThirdPosition.BottomRight => Width - SafeMarginX - contentW,
                _ => SafeMarginX
            };
            float boxY = Height - 78f - boxH;

            // Sfondo dark matte broadcast semi-opaco (#111317 @ 89% alpha)
            FillRect(g, boxX, boxY, contentW, boxH, MakeArgb(228, 0x11, 0x13, 0x17));
            // Bordo netto 1px (#2E323B @ 92% alpha)
            DrawRectOutline(g, boxX + 0.5f, boxY + 0.5f, contentW - 1f, boxH - 1f, 1.5f, MakeArgb(235, 0x2E, 0x32, 0x3B));
            // Filetto verticale d'accento a sinistra (5px)
            FillRect(g, boxX, boxY, 6f, boxH, accentArgb);

            float textX = boxX + 28f;
            float textW = contentW - 44f;

            if (hasBoth)
            {
                DrawText(g, title, titleFont.Handle, format.Handle, textX, boxY + 14f, textW, 48f, MakeArgb(255, 0xF3, 0xF4, 0xF6));
                DrawText(g, subtitle, subFont.Handle, format.Handle, textX, boxY + 62f, textW, 36f, MakeArgb(235, 0xB4, 0xBA, 0xC5));
            }
            else
            {
                string single = !string.IsNullOrEmpty(title) ? title : subtitle;
                nint fontH = !string.IsNullOrEmpty(title) ? titleFont.Handle : subFont.Handle;
                DrawText(g, single, fontH, format.Handle, textX, boxY + 12f, textW, boxH - 24f, MakeArgb(255, 0xF3, 0xF4, 0xF6));
            }
        });

        return true;
    }

    private bool RenderNoticeBanner(DskRenderKey key)
    {
        string label = key.Title.Trim();
        string message = key.Subtitle.Trim();
        if (string.IsNullOrEmpty(label) && string.IsNullOrEmpty(message))
        {
            return false;
        }

        int accentArgb = ParseHexArgb(key.AccentHex, alpha: 255, fallbackRgb: 0xF59E0B);

        WithGdiGraphics(_dskPixels, g =>
        {
            float barX = SafeMarginX;
            float barW = Width - SafeMarginX * 2f;
            float barH = 74f;
            // BottomRight consente di spostare la fascia avviso nella safe-area superiore, altrimenti basso safe-area
            float barY = key.Position == DskLowerThirdPosition.BottomRight
                ? SafeMarginY
                : Height - 56f - barH;

            FillRect(g, barX, barY, barW, barH, MakeArgb(232, 0x11, 0x13, 0x17));
            DrawRectOutline(g, barX + 0.5f, barY + 0.5f, barW - 1f, barH - 1f, 1.5f, MakeArgb(235, 0x2E, 0x32, 0x3B));
            FillRect(g, barX, barY, 6f, barH, accentArgb);

            using var labelFont = GdiFontScope.Create("Segoe UI", 22f, bold: true);
            using var msgFont = GdiFontScope.Create("Segoe UI", 26f, bold: false);
            int textAlign = key.Position == DskLowerThirdPosition.BottomCenter ? 1 : 0;
            using var msgFmt = GdiStringFormatScope.Create(align: textAlign, lineAlign: 1, noWrap: true);
            using var badgeFmt = GdiStringFormatScope.Create(align: 1, lineAlign: 1, noWrap: true);

            if (!string.IsNullOrEmpty(label) && !string.IsNullOrEmpty(message))
            {
                string upperLabel = label.ToUpperInvariant();
                float badgeW = Math.Clamp(MeasureTextWidth(g, upperLabel, labelFont.Handle, badgeFmt.Handle, 360f) + 28f, 110f, 380f);
                float badgeX = barX + 22f;
                float badgeY = barY + 17f;
                float badgeH = 40f;

                FillRect(g, badgeX, badgeY, badgeW, badgeH, MakeArgb(255, 0x22, 0x25, 0x2B));
                DrawRectOutline(g, badgeX + 0.5f, badgeY + 0.5f, badgeW - 1f, badgeH - 1f, 1f, accentArgb);
                DrawText(g, upperLabel, labelFont.Handle, badgeFmt.Handle, badgeX + 4f, badgeY, badgeW - 8f, badgeH, accentArgb);

                float msgX = badgeX + badgeW + 22f;
                float msgW = (barX + barW - 24f) - msgX;
                DrawText(g, message, msgFont.Handle, msgFmt.Handle, msgX, barY + 8f, msgW, barH - 16f, MakeArgb(255, 0xF3, 0xF4, 0xF6));
            }
            else
            {
                string fullText = !string.IsNullOrEmpty(message) ? message : label;
                DrawText(g, fullText, msgFont.Handle, msgFmt.Handle, barX + 26f, barY + 8f, barW - 52f, barH - 16f, MakeArgb(255, 0xF3, 0xF4, 0xF6));
            }
        });

        return true;
    }

    private bool RenderEventLogo(DskRenderKey key)
    {
        byte[]? srcRgba;
        int srcW;
        int srcH;

        if (key.UseOfficialLogo || string.IsNullOrWhiteSpace(key.LogoPath))
        {
            if (!_officialLogoLoaded)
            {
                _officialLogoLoaded = true;
                if (SystemTextureGenerator.TryLoadOfficialWhiteLogoRgba(out byte[] data, out int w, out int h))
                {
                    _officialLogoRgba = data;
                    _officialLogoWidth = w;
                    _officialLogoHeight = h;
                }
            }

            if (!key.UseOfficialLogo && string.IsNullOrWhiteSpace(key.LogoPath))
            {
                return false;
            }

            srcRgba = _officialLogoRgba;
            srcW = _officialLogoWidth;
            srcH = _officialLogoHeight;
        }
        else
        {
            if (!string.Equals(_cachedLogoPath, key.LogoPath, StringComparison.OrdinalIgnoreCase) || _cachedLogoRgba is null)
            {
                if (!TryPreloadCustomLogo(key.LogoPath, out _))
                {
                    return false;
                }
            }

            srcRgba = _cachedLogoRgba;
            srcW = _cachedLogoWidth;
            srcH = _cachedLogoHeight;
        }

        if (srcRgba is null || srcW <= 0 || srcH <= 0)
        {
            return false;
        }

        double targetWDouble = Width * (key.LogoScalePercent / 100.0);
        double aspect = srcH / (double)srcW;
        int targetW = Math.Clamp((int)Math.Round(targetWDouble), 48, 560);
        int targetH = Math.Max(16, (int)Math.Round(targetW * aspect));

        // Limita l'altezza massima al 24% dell'altezza 1080p preservando le proporzioni
        int maxH = (int)(Height * 0.24);
        if (targetH > maxH)
        {
            targetH = maxH;
            targetW = Math.Max(16, (int)Math.Round(targetH / aspect));
        }

        int dstX = key.LogoCorner is DskLogoCorner.TopLeft or DskLogoCorner.BottomLeft
            ? SafeMarginX
            : Width - SafeMarginX - targetW;

        int dstY = key.LogoCorner is DskLogoCorner.TopLeft or DskLogoCorner.TopRight
            ? SafeMarginY
            : Height - SafeMarginY - targetH;

        BlitRgbaToPremultipliedBgra(
            srcRgba,
            srcW,
            srcH,
            _dskPixels,
            Width,
            Height,
            dstX,
            dstY,
            targetW,
            targetH,
            key.LogoOpacity);

        return true;
    }

    private void RenderKhTimerBadge(string timeText, string partTitle, int severity, bool placeTopLeft)
    {
        int borderArgb = severity switch
        {
            3 => MakeArgb(255, 0xEF, 0x44, 0x44), // Red overtime
            2 => MakeArgb(255, 0xF5, 0x9E, 0x0B), // Amber warning
            _ => MakeArgb(230, 0x2E, 0x32, 0x3B)  // Neutral
        };

        int textArgb = severity switch
        {
            3 => MakeArgb(255, 0xF8, 0x71, 0x71),
            2 => MakeArgb(255, 0xFB, 0xBF, 0x24),
            _ => MakeArgb(255, 0xF3, 0xF4, 0xF6)
        };

        int dotArgb = severity switch
        {
            3 => MakeArgb(255, 0xEF, 0x44, 0x44),
            2 => MakeArgb(255, 0xF5, 0x9E, 0x0B),
            _ => MakeArgb(255, 0x22, 0xC5, 0x5E)
        };

        WithGdiGraphics(_timerPixels, g =>
        {
            using var timeFont = GdiFontScope.Create("Cascadia Mono", 34f, bold: true, monospaceFallback: true);
            using var titleFont = GdiFontScope.Create("Segoe UI", 16f, bold: false);
            using var leftFmt = GdiStringFormatScope.Create(align: 0, lineAlign: 1, noWrap: true);

            bool hasTitle = !string.IsNullOrWhiteSpace(partTitle);
            float timeW = MeasureTextWidth(g, timeText, timeFont.Handle, leftFmt.Handle, 280f);
            float titleW = hasTitle ? MeasureTextWidth(g, partTitle, titleFont.Handle, leftFmt.Handle, 320f) : 0f;

            float boxW = Math.Clamp(Math.Max(timeW + 58f, titleW + 44f), 205f, 380f);
            float boxH = hasTitle ? 86f : 62f;
            float boxX = placeTopLeft ? SafeMarginX : (Width - SafeMarginX - boxW);
            float boxY = SafeMarginY;

            FillRect(g, boxX, boxY, boxW, boxH, MakeArgb(224, 0x11, 0x12, 0x14));
            DrawRectOutline(g, boxX + 0.5f, boxY + 0.5f, boxW - 1f, boxH - 1f, 2f, borderArgb);

            // Indicatore semantico quadrato discreto
            FillRect(g, boxX + 18f, boxY + (hasTitle ? 22f : 24f), 11f, 11f, dotArgb);

            if (hasTitle)
            {
                DrawText(g, timeText, timeFont.Handle, leftFmt.Handle, boxX + 40f, boxY + 6f, boxW - 52f, 44f, textArgb);
                DrawText(g, partTitle, titleFont.Handle, leftFmt.Handle, boxX + 18f, boxY + 52f, boxW - 34f, 26f, MakeArgb(215, 0x9E, 0xA5, 0xB3));
            }
            else
            {
                DrawText(g, timeText, timeFont.Handle, leftFmt.Handle, boxX + 40f, boxY + 8f, boxW - 52f, 46f, textArgb);
            }
        });
    }

    private static string FormatTimerText(KhTimerState timer)
    {
        string mode = timer.DisplayMode?.ToUpperInvariant() ?? "TIMER";
        return mode switch
        {
            "CLOCK" => DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            "FINE" => "FINE",
            "SONG" => !string.IsNullOrWhiteSpace(timer.SongNumber) ? $"CANTICO {timer.SongNumber}" : "CANTICO",
            "MESSAGE" => "AVVISO",
            _ => timer.FormatInterpolatedClock()
        };
    }

    private static string ResolveTimerSubtitle(KhTimerState timer)
    {
        string mode = timer.DisplayMode?.ToUpperInvariant() ?? "TIMER";
        if (mode == "MESSAGE" && !string.IsNullOrWhiteSpace(timer.CustomMessage))
        {
            return timer.CustomMessage.Trim();
        }

        if (mode == "CLOCK")
        {
            return "OROLOGIO";
        }

        if (!string.IsNullOrWhiteSpace(timer.PartTitle))
        {
            return timer.PartTitle.Trim();
        }

        return mode == "INITIAL_COUNTDOWN" ? "CONTO ALLA ROVESCIA" : string.Empty;
    }

    private static unsafe void BlitRgbaToPremultipliedBgra(
        byte[] srcRgba,
        int srcW,
        int srcH,
        byte[] dstPbgra,
        int dstW,
        int dstH,
        int dstX,
        int dstY,
        int targetW,
        int targetH,
        double opacity)
    {
        double scaleX = srcW / (double)targetW;
        double scaleY = srcH / (double)targetH;
        double clampedOpacity = Math.Clamp(opacity, 0.0, 1.0);

        for (int dy = 0; dy < targetH; dy++)
        {
            int py = dstY + dy;
            if ((uint)py >= (uint)dstH)
            {
                continue;
            }

            double sy0 = dy * scaleY;
            double sy1 = (dy + 1) * scaleY;
            int iy0 = Math.Clamp((int)Math.Floor(sy0), 0, srcH - 1);
            int iy1 = Math.Clamp((int)Math.Ceiling(sy1) - 1, iy0, srcH - 1);

            for (int dx = 0; dx < targetW; dx++)
            {
                int px = dstX + dx;
                if ((uint)px >= (uint)dstW)
                {
                    continue;
                }

                double sx0 = dx * scaleX;
                double sx1 = (dx + 1) * scaleX;
                int ix0 = Math.Clamp((int)Math.Floor(sx0), 0, srcW - 1);
                int ix1 = Math.Clamp((int)Math.Ceiling(sx1) - 1, ix0, srcW - 1);

                double sumR = 0.0;
                double sumG = 0.0;
                double sumB = 0.0;
                double sumA = 0.0;
                double totalW = 0.0;

                for (int sy = iy0; sy <= iy1; sy++)
                {
                    double wy = Math.Min(sy1, sy + 1.0) - Math.Max(sy0, sy);
                    if (wy <= 0.0)
                    {
                        continue;
                    }

                    int sRow = sy * srcW * 4;
                    for (int sx = ix0; sx <= ix1; sx++)
                    {
                        double wx = Math.Min(sx1, sx + 1.0) - Math.Max(sx0, sx);
                        if (wx <= 0.0)
                        {
                            continue;
                        }

                        double w = wx * wy;
                        int si = sRow + sx * 4;
                        double a = srcRgba[si + 3] / 255.0;
                        sumR += srcRgba[si] * a * w;
                        sumG += srcRgba[si + 1] * a * w;
                        sumB += srcRgba[si + 2] * a * w;
                        sumA += a * w;
                        totalW += w;
                    }
                }

                if (totalW <= 0.0 || sumA <= 0.0001)
                {
                    continue;
                }

                // Output premultiplied BGRA32 (coerente con Format32bppPARGB e shader DSK)
                double normA = Math.Clamp((sumA / totalW) * clampedOpacity, 0.0, 1.0);
                double premulR = (sumR / totalW) * clampedOpacity;
                double premulG = (sumG / totalW) * clampedOpacity;
                double premulB = (sumB / totalW) * clampedOpacity;

                int di = (py * dstW + px) * 4;
                dstPbgra[di] = (byte)Math.Clamp((int)Math.Round(premulB), 0, 255);
                dstPbgra[di + 1] = (byte)Math.Clamp((int)Math.Round(premulG), 0, 255);
                dstPbgra[di + 2] = (byte)Math.Clamp((int)Math.Round(premulR), 0, 255);
                dstPbgra[di + 3] = (byte)Math.Clamp((int)Math.Round(normA * 255.0), 0, 255);
            }
        }
    }

    private static unsafe void WithGdiGraphics(byte[] pbgraBuffer, Action<nint> drawAction)
    {
        fixed (byte* ptr = pbgraBuffer)
        {
            nint bitmap = nint.Zero;
            nint graphics = nint.Zero;
            try
            {
                int status = GdiPlusNative.GdipCreateBitmapFromScan0(
                    Width,
                    Height,
                    Width * 4,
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

    private static void FillRect(nint graphics, float x, float y, float w, float h, int argb)
    {
        if (GdiPlusNative.GdipCreateSolidFill(argb, out nint brush) != 0 || brush == nint.Zero)
        {
            return;
        }

        try
        {
            GdiPlusNative.GdipFillRectangle(graphics, brush, x, y, w, h);
        }
        finally
        {
            GdiPlusNative.GdipDeleteBrush(brush);
        }
    }

    private static void DrawRectOutline(nint graphics, float x, float y, float w, float h, float strokeWidth, int argb)
    {
        if (GdiPlusNative.GdipCreatePen1(argb, strokeWidth, GdiPlusNative.UnitPixel, out nint pen) != 0 || pen == nint.Zero)
        {
            return;
        }

        try
        {
            GdiPlusNative.GdipDrawRectangle(graphics, pen, x, y, w, h);
        }
        finally
        {
            GdiPlusNative.GdipDeletePen(pen);
        }
    }

    private static float MeasureTextWidth(nint graphics, string text, nint font, nint format, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font == nint.Zero)
        {
            return 0f;
        }

        var layout = new GdiPlusNative.RectF(0f, 0f, maxWidth, 120f);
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

        return status == 0 ? bounds.Width : text.Length * 16f;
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

    private static int ParseHexArgb(string? hex, byte alpha, int fallbackRgb)
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            string clean = hex.Trim().TrimStart('#');
            if (clean.Length == 6 &&
                int.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int rgb))
            {
                return unchecked((alpha << 24) | (rgb & 0x00FFFFFF));
            }
        }

        return unchecked((alpha << 24) | (fallbackRgb & 0x00FFFFFF));
    }

    private static unsafe void UploadBufferToTexture(ID3D11DeviceContext ctx, ID3D11Texture2D texture, byte[] pixels)
    {
        MappedSubresource mapped = ctx.Map(texture, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        try
        {
            int srcPitch = Width * 4;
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
                    for (int y = 0; y < Height; y++)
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

    private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateDynamicBgraTexture(ID3D11Device device)
    {
        var desc = new Texture2DDescription
        {
            Width = Width,
            Height = Height,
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
        _dskSrv.Dispose();
        _dskTexture.Dispose();
        _timerSrv.Dispose();
        _timerTexture.Dispose();
    }

    private readonly record struct DskRenderKey(
        DskOverlayKind Kind,
        string Title,
        string Subtitle,
        DskLowerThirdPosition Position,
        string AccentHex,
        string LogoPath,
        DskLogoCorner LogoCorner,
        double LogoScalePercent,
        double LogoOpacity,
        bool UseOfficialLogo);

    private readonly record struct TimerRenderKey(
        bool Visible,
        string TimeText,
        string PartTitle,
        int Severity,
        bool PlaceTopLeft);

    private readonly struct GdiFontScope : IDisposable
    {
        private readonly nint _family;
        public nint Handle { get; }

        private GdiFontScope(nint family, nint font)
        {
            _family = family;
            Handle = font;
        }

        public static GdiFontScope Create(string familyName, float pixelSize, bool bold, bool monospaceFallback = false)
        {
            nint family = nint.Zero;
            if (GdiPlusNative.GdipCreateFontFamilyFromName(familyName, nint.Zero, out family) != 0 || family == nint.Zero)
            {
                if (monospaceFallback)
                {
                    if (GdiPlusNative.GdipCreateFontFamilyFromName("Consolas", nint.Zero, out family) != 0 || family == nint.Zero)
                    {
                        GdiPlusNative.GdipGetGenericFontFamilyMonospace(out family);
                    }
                }
                else
                {
                    GdiPlusNative.GdipGetGenericFontFamilySansSerif(out family);
                }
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

        [DllImport("gdiplus.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        public static extern int GdipCreateFontFamilyFromName(string name, nint fontCollection, out nint fontFamily);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipGetGenericFontFamilySansSerif(out nint nativeFamily);

        [DllImport("gdiplus.dll", ExactSpelling = true)]
        public static extern int GdipGetGenericFontFamilyMonospace(out nint nativeFamily);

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
