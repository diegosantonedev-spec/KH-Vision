using System.Reflection;
using System.Runtime.InteropServices;
using StbImageSharp;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Genera le texture GPU native 1920x1080 (BGRA32 Immutable) per le due sorgenti di sistema:
/// SAFE SLATE (sfondo antracite #0B0C0E con vignettatura discreta e logo ufficiale KH Vision centrato, zero scritte di debug)
/// e TEST BARS (SMPTE HD con pista di calibrazione 60fps).
/// </summary>
public static class SystemTextureGenerator
{
    public const int Width = 1920;
    public const int Height = 1080;
    private const string OfficialLogoResourceName = "KHvision.Engine.Assets.logo_white_trimmed.png";

    public static (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateSafeSlateTexture(ID3D11Device device)
    {
        byte[] pixels = GenerateSafeSlatePixels();
        return UploadImmutableBgraTexture(device, pixels, Width, Height);
    }

    public static (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) CreateTestBarsTexture(ID3D11Device device)
    {
        byte[] pixels = GenerateTestBarsPixels();
        return UploadImmutableBgraTexture(device, pixels, Width, Height);
    }

    /// <summary>
    /// Decodifica il logo ufficiale bianco ritagliato (RGBA32) dalla risorsa embedded in KHvision.Engine.
    /// Riutilizzato sia per SAFE SLATE sia come opzione Logo Evento nel DSK.
    /// </summary>
    public static bool TryLoadOfficialWhiteLogoRgba(out byte[] rgbaPixels, out int width, out int height)
    {
        rgbaPixels = [];
        width = 0;
        height = 0;

        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(OfficialLogoResourceName);
            if (stream is null)
            {
                return false;
            }

            ImageResult decoded = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);
            if (decoded.Width <= 0 || decoded.Height <= 0 || decoded.Data is null || decoded.Data.Length < decoded.Width * decoded.Height * 4)
            {
                return false;
            }

            rgbaPixels = decoded.Data;
            width = decoded.Width;
            height = decoded.Height;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv) UploadImmutableBgraTexture(
        ID3D11Device device,
        byte[] bgraPixels,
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
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        fixed (byte* ptr = bgraPixels)
        {
            var initData = new SubresourceData(ptr, (uint)(width * 4));
            var texture = device.CreateTexture2D(desc, [initData]);
            var srv = device.CreateShaderResourceView(texture);
            return (texture, srv);
        }
    }

    private static byte[] GenerateSafeSlatePixels()
    {
        byte[] buffer = new byte[Width * Height * 4];

        // Sfondo antracite profondo #0B0C0E con vignettatura radiale appena percettibile (pronto per proiettori e LED wall)
        double halfW = Width * 0.5;
        double halfH = Height * 0.5;
        for (int y = 0; y < Height; y++)
        {
            double ny = (y - halfH) / halfH;
            double ny2 = ny * ny;
            int rowOff = y * Width * 4;

            for (int x = 0; x < Width; x++)
            {
                double nx = (x - halfW) / halfW;
                double distSq = Math.Min(1.6, nx * nx + ny2);
                // Centro leggermente sollevato (#111317) -> bordo #090A0C, centro medio #0B0C0E
                double lift = Math.Max(0.0, 1.0 - distSq * 0.62);
                byte r = (byte)Math.Clamp((int)Math.Round(9.0 + lift * 7.5), 0, 255);
                byte g = (byte)Math.Clamp((int)Math.Round(10.0 + lift * 8.0), 0, 255);
                byte b = (byte)Math.Clamp((int)Math.Round(12.0 + lift * 9.5), 0, 255);

                int idx = rowOff + x * 4;
                buffer[idx] = b;
                buffer[idx + 1] = g;
                buffer[idx + 2] = r;
                buffer[idx + 3] = 255;
            }
        }

        // Logo ufficiale KH Vision centrato (~28% della larghezza 1080p, opaco ed elegante, zero scritte di debug)
        if (TryLoadOfficialWhiteLogoRgba(out byte[] logoRgba, out int logoW, out int logoH))
        {
            int targetW = (int)Math.Round(Width * 0.28); // ~538px
            int targetH = Math.Max(1, (int)Math.Round(targetW * (logoH / (double)logoW)));
            int dstX = (Width - targetW) / 2;
            int dstY = (Height - targetH) / 2;

            BlitRgbaAreaDownsampledToBgra(
                logoRgba,
                logoW,
                logoH,
                buffer,
                Width,
                Height,
                dstX,
                dstY,
                targetW,
                targetH,
                opacity: 0.90);
        }
        else
        {
            // Fallback sobrio se la risorsa embedded non fosse disponibile
            DrawCenteredText(buffer, "KH VISION", Width / 2, 504, pixelScale: 10, letterSpacing: 20, 0xE6, 0xE8, 0xEC);
        }

        return buffer;
    }

    /// <summary>
    /// Campionamento area-averaging di alta qualità (zero aliasing/scaling grezzo) da RGBA32 straight
    /// verso buffer BGRA32 opaco, preservando i bordi anti-aliased del logo bianco.
    /// </summary>
    private static void BlitRgbaAreaDownsampledToBgra(
        byte[] srcRgba,
        int srcW,
        int srcH,
        byte[] dstBgra,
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

                double alpha = Math.Clamp((sumA / totalW) * opacity, 0.0, 1.0);
                double srcR = Math.Clamp(sumR / sumA, 0.0, 255.0);
                double srcG = Math.Clamp(sumG / sumA, 0.0, 255.0);
                double srcB = Math.Clamp(sumB / sumA, 0.0, 255.0);

                int di = (py * dstW + px) * 4;
                double invA = 1.0 - alpha;
                dstBgra[di] = (byte)Math.Clamp((int)Math.Round(srcB * alpha + dstBgra[di] * invA), 0, 255);
                dstBgra[di + 1] = (byte)Math.Clamp((int)Math.Round(srcG * alpha + dstBgra[di + 1] * invA), 0, 255);
                dstBgra[di + 2] = (byte)Math.Clamp((int)Math.Round(srcR * alpha + dstBgra[di + 2] * invA), 0, 255);
                dstBgra[di + 3] = 255;
            }
        }
    }

    private static byte[] GenerateTestBarsPixels()
    {
        byte[] buffer = new byte[Width * Height * 4];

        (byte R, byte G, byte B)[] topColors =
        [
            (0xC0, 0xC0, 0xC0), // Silver 75%
            (0xC0, 0xC0, 0x00), // Yellow
            (0x00, 0xC0, 0xC0), // Cyan
            (0x00, 0xC0, 0x00), // Green
            (0xC0, 0x00, 0xC0), // Magenta
            (0xC0, 0x00, 0x00), // Red
            (0x00, 0x00, 0xC0)  // Blue
        ];

        (byte R, byte G, byte B)[] midColors =
        [
            (0x00, 0x00, 0xC0),
            (0x13, 0x13, 0x13),
            (0xC0, 0x00, 0xC0),
            (0x13, 0x13, 0x13),
            (0x00, 0xC0, 0xC0),
            (0x13, 0x13, 0x13),
            (0xC0, 0xC0, 0xC0)
        ];

        int topH = 724; // ~67%
        int midH = 86;  // ~8%
        int botY = topH + midH;
        int botH = Height - botY;

        for (int i = 0; i < 7; i++)
        {
            int x0 = (int)Math.Round(i * Width / 7.0);
            int x1 = (int)Math.Round((i + 1) * Width / 7.0);
            var tc = topColors[i];
            var mc = midColors[i];
            FillRect(buffer, x0, 0, x1 - x0, topH, tc.R, tc.G, tc.B);
            FillRect(buffer, x0, topH, x1 - x0, midH, mc.R, mc.G, mc.B);
        }

        // Fascia inferiore PLUGE
        int segW = Width / 6; // 320px esatti
        FillRect(buffer, 0, botY, segW, botH, 0x00, 0x21, 0x4C);
        FillRect(buffer, segW, botY, segW, botH, 0xFF, 0xFF, 0xFF);
        FillRect(buffer, segW * 2, botY, segW, botH, 0x32, 0x00, 0x6A);
        FillRect(buffer, segW * 3, botY, segW, botH, 0x13, 0x13, 0x13);

        // PLUGE -4 / 0 / +4 IRE
        int plugeX = segW * 4;
        int p1 = segW / 3;
        int p2 = segW / 3;
        int p3 = segW - p1 - p2;
        FillRect(buffer, plugeX, botY, p1, botH, 0x09, 0x09, 0x09);
        FillRect(buffer, plugeX + p1, botY, p2, botH, 0x13, 0x13, 0x13);
        FillRect(buffer, plugeX + p1 + p2, botY, p3, botH, 0x1F, 0x1F, 0x1F);
        FillRect(buffer, segW * 5, botY, Width - segW * 5, botH, 0x13, 0x13, 0x13);

        // Pista discreta in basso per il cursore di sincronizzazione 60fps (renderizzato nello shader HLSL)
        // Coordinate coerenti con PSCompose: x in [240..1680] (0.125..0.875), y in [978..1014] (0.905..0.939)
        int trackX = 240;
        int trackY = 978;
        int trackW = 1440;
        int trackH = 36;
        FillRect(buffer, trackX - 4, trackY - 4, trackW + 8, trackH + 8, 0x11, 0x12, 0x14);
        DrawRectOutline(buffer, trackX - 4, trackY - 4, trackW + 8, trackH + 8, 2, 0x2E, 0x32, 0x3B);

        // Tacche di riferimento sulla pista sync (ogni 1/8)
        for (int t = 1; t < 8; t++)
        {
            int tx = trackX + (trackW * t) / 8;
            FillRect(buffer, tx - 1, trackY + 4, 2, trackH - 8, 0x2A, 0x2F, 0x3A);
        }

        // Badge centrale pulito
        int badgeW = 560;
        int badgeH = 148;
        int badgeX = (Width - badgeW) / 2;
        int badgeY = 420;
        FillRect(buffer, badgeX, badgeY, badgeW, badgeH, 0x11, 0x12, 0x14);
        DrawRectOutline(buffer, badgeX, badgeY, badgeW, badgeH, 2, 0x2E, 0x32, 0x3B);

        DrawCenteredText(buffer, "TEST BARS", Width / 2, badgeY + 34, pixelScale: 7, letterSpacing: 12, 0xE6, 0xE8, 0xEC);
        DrawCenteredText(buffer, "SMPTE 1080P - 60FPS SYNC", Width / 2, badgeY + 102, pixelScale: 3, letterSpacing: 5, 0x8E, 0x95, 0xA2);

        return buffer;
    }

    private static void FillRect(byte[] buffer, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        int x0 = Math.Clamp(x, 0, Width);
        int y0 = Math.Clamp(y, 0, Height);
        int x1 = Math.Clamp(x + w, 0, Width);
        int y1 = Math.Clamp(y + h, 0, Height);

        if (x1 <= x0 || y1 <= y0)
        {
            return;
        }

        uint pixel = (uint)(b | (g << 8) | (r << 16) | (0xFF << 24));
        Span<uint> pixels32 = MemoryMarshal.Cast<byte, uint>(buffer.AsSpan());

        for (int row = y0; row < y1; row++)
        {
            pixels32.Slice(row * Width + x0, x1 - x0).Fill(pixel);
        }
    }

    private static void DrawRectOutline(byte[] buffer, int x, int y, int w, int h, int thickness, byte r, byte g, byte b)
    {
        FillRect(buffer, x, y, w, thickness, r, g, b);
        FillRect(buffer, x, y + h - thickness, w, thickness, r, g, b);
        FillRect(buffer, x, y, thickness, h, r, g, b);
        FillRect(buffer, x + w - thickness, y, thickness, h, r, g, b);
    }

    private static void DrawCenteredText(
        byte[] buffer,
        string text,
        int centerX,
        int topY,
        int pixelScale,
        int letterSpacing,
        byte r,
        byte g,
        byte b)
    {
        int glyphW = 5 * pixelScale;
        int totalW = text.Length * glyphW + Math.Max(0, text.Length - 1) * letterSpacing;
        int startX = centerX - totalW / 2;

        for (int i = 0; i < text.Length; i++)
        {
            char c = char.ToUpperInvariant(text[i]);
            int gx = startX + i * (glyphW + letterSpacing);
            if (Glyphs.TryGetValue(c, out byte[]? rows))
            {
                for (int row = 0; row < rows.Length; row++)
                {
                    byte bits = rows[row];
                    for (int col = 0; col < 5; col++)
                    {
                        if ((bits & (1 << (4 - col))) != 0)
                        {
                            FillRect(
                                buffer,
                                gx + col * pixelScale,
                                topY + row * pixelScale,
                                pixelScale,
                                pixelScale,
                                r,
                                g,
                                b);
                        }
                    }
                }
            }
        }
    }

    // Font tecnico geometrico 5x7 per rasterizzazione deterministica 1080p
    private static readonly Dictionary<char, byte[]> Glyphs = new()
    {
        ['A'] = [0b01110, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        ['B'] = [0b11110, 0b10001, 0b10001, 0b11110, 0b10001, 0b10001, 0b11110],
        ['C'] = [0b01110, 0b10001, 0b10000, 0b10000, 0b10000, 0b10001, 0b01110],
        ['D'] = [0b11110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b11110],
        ['E'] = [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b11111],
        ['F'] = [0b11111, 0b10000, 0b10000, 0b11110, 0b10000, 0b10000, 0b10000],
        ['H'] = [0b10001, 0b10001, 0b10001, 0b11111, 0b10001, 0b10001, 0b10001],
        ['I'] = [0b01110, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        ['K'] = [0b10001, 0b10010, 0b10100, 0b11000, 0b10100, 0b10010, 0b10001],
        ['L'] = [0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b10000, 0b11111],
        ['M'] = [0b10001, 0b11011, 0b10101, 0b10101, 0b10001, 0b10001, 0b10001],
        ['N'] = [0b10001, 0b11001, 0b10101, 0b10011, 0b10001, 0b10001, 0b10001],
        ['O'] = [0b01110, 0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01110],
        ['P'] = [0b11110, 0b10001, 0b10001, 0b11110, 0b10000, 0b10000, 0b10000],
        ['R'] = [0b11110, 0b10001, 0b10001, 0b11110, 0b10100, 0b10010, 0b10001],
        ['S'] = [0b01111, 0b10000, 0b10000, 0b01110, 0b00001, 0b00001, 0b11110],
        ['T'] = [0b11111, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100, 0b00100],
        ['V'] = [0b10001, 0b10001, 0b10001, 0b10001, 0b10001, 0b01010, 0b00100],
        ['Y'] = [0b10001, 0b10001, 0b01010, 0b00100, 0b00100, 0b00100, 0b00100],
        ['0'] = [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110],
        ['1'] = [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110],
        ['6'] = [0b01110, 0b10000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110],
        ['8'] = [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110],
        ['-'] = [0b00000, 0b00000, 0b00000, 0b11111, 0b00000, 0b00000, 0b00000],
        [' '] = [0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000, 0b00000]
    };
}
