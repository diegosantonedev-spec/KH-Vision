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

    private static Bitmap? _logoWhiteBitmap;

    public static Bitmap? LogoWhiteBitmap
    {
        get
        {
            if (_logoWhiteBitmap is not null)
            {
                return _logoWhiteBitmap;
            }

            try
            {
                using Stream stream = AssetLoader.Open(new Uri(LogoWhiteUri));
                _logoWhiteBitmap = new Bitmap(stream);
            }
            catch
            {
                _logoWhiteBitmap = null;
            }

            return _logoWhiteBitmap;
        }
    }
}
