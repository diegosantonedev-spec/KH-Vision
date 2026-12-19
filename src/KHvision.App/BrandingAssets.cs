using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace KHvision.App;

/// <summary>
/// Accesso centralizzato agli asset di branding ufficiali incorporati in AvaloniaResource.
/// </summary>
internal static class BrandingAssets
{
    public const string AppIconUri = "avares://KHvision.App/Assets/branding/windows_app_icon.png";
    public const string LogoWhiteUri = "avares://KHvision.App/Assets/branding/logo_white_trimmed.png";
    public const string SafeSlateUri = "avares://KHvision.App/Assets/media/safe_slate.jpg";

    private static Bitmap? _logoWhiteBitmap;
    private static Bitmap? _safeSlateBitmap;

    public static Bitmap? LogoWhiteBitmap => _logoWhiteBitmap ??= TryLoadBitmap(LogoWhiteUri);
    public static Bitmap? SafeSlateBitmap => _safeSlateBitmap ??= TryLoadBitmap(SafeSlateUri);

    private static Bitmap? TryLoadBitmap(string uri)
    {
        try
        {
            using Stream stream = AssetLoader.Open(new Uri(uri));
            return new Bitmap(stream);
        }
        catch
        {
            return null;
        }
    }
}
