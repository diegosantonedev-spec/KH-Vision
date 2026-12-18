using StbImageSharp;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace KHvision.Engine.Video;

/// <summary>
/// Carica immagini statiche (PNG, JPG, BMP) tramite StbImageSharp (pure C#, MIT) in texture GPU D3D11 BGRA32
/// e genera miniature 16:9 (320x180) pulite per il Deck Sorgenti.
/// </summary>
internal static class ImageTextureLoader
{
    public const int ThumbnailWidth = 320;
    public const int ThumbnailHeight = 180;

    public static unsafe (ID3D11Texture2D Texture, ID3D11ShaderResourceView Srv, int Width, int Height, byte[] ThumbnailBgra)
        LoadFromFile(ID3D11Device device, string filePath)
    {
        using var stream = File.OpenRead(filePath);
        ImageResult image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);

        if (image.Width <= 0 || image.Height <= 0 || image.Data is null || image.Data.Length < image.Width * image.Height * 4)
        {
            throw new InvalidDataException("Immagine non valida o corrotta.");
        }

        // Conversione RGBA -> BGRA32 in-place
        byte[] bgra = image.Data;
        for (int i = 0; i < bgra.Length; i += 4)
        {
            byte r = bgra[i];
            bgra[i] = bgra[i + 2];
            bgra[i + 2] = r;
        }

        byte[] thumbnail = CreateLetterboxedThumbnailBgra(bgra, image.Width, image.Height, ThumbnailWidth, ThumbnailHeight);

        var desc = new Texture2DDescription
        {
            Width = (uint)image.Width,
            Height = (uint)image.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Immutable,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        fixed (byte* ptr = bgra)
        {
            var initData = new SubresourceData(ptr, (uint)(image.Width * 4));
            var texture = device.CreateTexture2D(desc, [initData]);
            var srv = device.CreateShaderResourceView(texture);
            return (texture, srv, image.Width, image.Height, thumbnail);
        }
    }

    /// <summary>
    /// Crea una miniatura BGRA32 16:9 (letterbox/pillarbox su nero puro) da qualsiasi buffer BGRA32 sorgente.
    /// </summary>
    public static byte[] CreateLetterboxedThumbnailBgra(
        byte[] srcBgra,
        int srcWidth,
        int srcHeight,
        int dstWidth = ThumbnailWidth,
        int dstHeight = ThumbnailHeight)
    {
        byte[] dst = new byte[dstWidth * dstHeight * 4];

        // Sfondo nero opaco (#000000FF)
        for (int i = 3; i < dst.Length; i += 4)
        {
            dst[i] = 255;
        }

        if (srcWidth <= 0 || srcHeight <= 0)
        {
            return dst;
        }

        double srcAspect = srcWidth / (double)srcHeight;
        double dstAspect = dstWidth / (double)dstHeight;

        int drawW;
        int drawH;
        int offsetX;
        int offsetY;

        if (srcAspect > dstAspect)
        {
            drawW = dstWidth;
            drawH = Math.Max(1, (int)Math.Round(dstWidth / srcAspect));
            offsetX = 0;
            offsetY = (dstHeight - drawH) / 2;
        }
        else
        {
            drawH = dstHeight;
            drawW = Math.Max(1, (int)Math.Round(dstHeight * srcAspect));
            offsetX = (dstWidth - drawW) / 2;
            offsetY = 0;
        }

        for (int y = 0; y < drawH; y++)
        {
            int sy = Math.Clamp((int)((y + 0.5) * srcHeight / drawH), 0, srcHeight - 1);
            int dstRow = (offsetY + y) * dstWidth;
            int srcRow = sy * srcWidth;

            for (int x = 0; x < drawW; x++)
            {
                int sx = Math.Clamp((int)((x + 0.5) * srcWidth / drawW), 0, srcWidth - 1);
                int sIdx = (srcRow + sx) * 4;
                int dIdx = (dstRow + offsetX + x) * 4;

                dst[dIdx] = srcBgra[sIdx];
                dst[dIdx + 1] = srcBgra[sIdx + 1];
                dst[dIdx + 2] = srcBgra[sIdx + 2];
                dst[dIdx + 3] = 255;
            }
        }

        return dst;
    }
}
