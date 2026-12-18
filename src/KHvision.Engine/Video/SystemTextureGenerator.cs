using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Genera le texture GPU native 1920x1080 (BGRA32 Immutable) per le due sorgenti di sistema:
/// SAFE SLATE (statica, pulita per uso in sala) e TEST BARS (SMPTE HD con pista di calibrazione 60fps).
/// Nessuna dipendenza GDI+/WinForms per garantire zero leak di handle.
/// </summary>
public static class SystemTextureGenerator
{
    public const int Width = 1920;
    public const int Height = 1080;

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

        // Sfondo matte elegante #0C0E12
        FillRect(buffer, 0, 0, Width, Height, 0x0C, 0x0E, 0x12);

        // Cornice title-safe broadcast discreta (#1F242D)
        int mx = (int)(Width * 0.08);
        int my = (int)(Height * 0.10);
        int fw = Width - mx * 2;
        int fh = Height - my * 2;
        DrawRectOutline(buffer, mx, my, fw, fh, 2, 0x1F, 0x24, 0x2D);

        // Piccoli marker angolari discreti (#2F3644)
        int corner = 34;
        FillRect(buffer, mx, my, corner, 3, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx, my, 3, corner, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx + fw - corner, my, corner, 3, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx + fw - 3, my, 3, corner, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx, my + fh - 3, corner, 3, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx, my + fh - corner, 3, corner, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx + fw - corner, my + fh - 3, corner, 3, 0x2F, 0x36, 0x44);
        FillRect(buffer, mx + fw - 3, my + fh - corner, 3, corner, 0x2F, 0x36, 0x44);

        // Logo testuale pulito KHVISION al centro
        DrawCenteredText(buffer, "KHVISION", Width / 2, 468, pixelScale: 10, letterSpacing: 22, 0xE6, 0xE8, 0xEC);

        // Linea orizzontale sottile #363D4A
        int ruleW = 360;
        FillRect(buffer, (Width - ruleW) / 2, 566, ruleW, 3, 0x36, 0x3D, 0x4A);

        // Sottotitolo discreto standby
        DrawCenteredText(buffer, "SAFE SLATE  -  STANDBY EVENTO", Width / 2, 606, pixelScale: 4, letterSpacing: 7, 0x8E, 0x95, 0xA2);

        return buffer;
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
