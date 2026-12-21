using Avalonia.Media.Imaging;
using QRCoder;

namespace KHvision.App.Services;

/// <summary>
/// Generatore nativo di QR Code in memoria tramite QRCoder (MIT, zero dipendenze System.Drawing).
/// </summary>
public static class QrCodeBitmapGenerator
{
    public static Bitmap? CreateQrBitmap(string? payload, int pixelsPerModule = 10)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        using var generator = new QRCodeGenerator();
        using QRCodeData data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        using var pngQr = new PngByteQRCode(data);
        byte[] pngBytes = pngQr.GetGraphic(
            pixelsPerModule: Math.Clamp(pixelsPerModule, 4, 20),
            darkColorRgba: [0x11, 0x12, 0x14, 0xFF],
            lightColorRgba: [0xFF, 0xFF, 0xFF, 0xFF],
            drawQuietZones: true);

        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }
}
