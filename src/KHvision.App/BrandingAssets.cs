using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace KHvision.App;

/// <summary>
/// Alias retrocompatibile verso <see cref="BrandAssetCache"/> per gli asset di branding ufficiali.
/// </summary>
internal static class BrandingAssets
{
    public const string AppIconUri = BrandAssetCache.AppIconUri;
    public const string LogoWhiteUri = BrandAssetCache.LogoWhiteUri;
    public const string SafeSlateUri = BrandAssetCache.SafeSlateUri;

    public static WindowIcon? AppWindowIcon => BrandAssetCache.AppWindowIcon;
    public static Bitmap? LogoWhiteBitmap => BrandAssetCache.LogoWhiteBitmap;
    public static Bitmap? SafeSlateBitmap => BrandAssetCache.SafeSlateBitmap;
}
