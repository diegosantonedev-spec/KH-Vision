using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace KHvision.App;

/// <summary>
/// Cache unica in memoria per WindowIcon e bitmap dei loghi ufficiali KH Vision.
/// Decodifica ogni risorsa una sola volta per tutta la durata del processo, eliminando
/// i micro-freeze UI causati dalla rilettura/decodifica PNG ad ogni apertura finestra/dialogo.
/// </summary>
public static class BrandAssetCache
{
    public const string AppIconUri = "avares://KHvision.App/Assets/branding/windows_app_icon.png";
    public const string LogoWhiteUri = "avares://KHvision.App/Assets/branding/logo_white_trimmed.png";
    public const string SafeSlateUri = "avares://KHvision.App/Assets/media/safe_slate.jpg";

    private static Bitmap? _appIconBitmap;

    private static readonly Lazy<WindowIcon?> LazyAppWindowIcon =
        new(LoadAppWindowIcon, LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<Bitmap?> LazyLogoWhiteBitmap =
        new(() => TryLoadBitmap(LogoWhiteUri), LazyThreadSafetyMode.ExecutionAndPublication);

    private static readonly Lazy<Bitmap?> LazySafeSlateBitmap =
        new(() => TryLoadBitmap(SafeSlateUri), LazyThreadSafetyMode.ExecutionAndPublication);

    public static WindowIcon? AppWindowIcon => LazyAppWindowIcon.Value;
    public static Bitmap? LogoWhiteBitmap => LazyLogoWhiteBitmap.Value;
    public static Bitmap? SafeSlateBitmap => LazySafeSlateBitmap.Value;

    /// <summary>
    /// Pre-carica una sola volta in memoria icona finestra e loghi all'avvio dell'applicazione.
    /// </summary>
    public static void Preload()
    {
        _ = AppWindowIcon;
        _ = LogoWhiteBitmap;
        _ = SafeSlateBitmap;
    }

    private static WindowIcon? LoadAppWindowIcon()
    {
        try
        {
            using Stream stream = AssetLoader.Open(new Uri(AppIconUri));
            // Decodifica unica a 128px (evita decodifiche ripetute del PNG full-res da ~3.3 MB)
            _appIconBitmap = Bitmap.DecodeToWidth(stream, 128, BitmapInterpolationMode.HighQuality);
            return new WindowIcon(_appIconBitmap);
        }
        catch
        {
            return null;
        }
    }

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
