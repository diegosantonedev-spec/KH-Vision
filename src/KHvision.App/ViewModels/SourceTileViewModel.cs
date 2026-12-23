using System.Globalization;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Enums;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di una singola tile nel Deck Sorgenti Input (di sistema o utente dinamica).
/// </summary>
public sealed partial class SourceTileViewModel : ObservableObject, IDisposable
{
    private readonly Action<InputSource> _onSelectPreview;
    private readonly Action<SourceTileViewModel>? _onRemove;
    private bool _disposed;

    [ObservableProperty]
    private bool _isPreview;

    [ObservableProperty]
    private bool _isProgram;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isSignalLost;

    [ObservableProperty]
    private bool _isSafeLocked;

    [ObservableProperty]
    private WriteableBitmap? _thumbnailBitmap;

    [ObservableProperty]
    private long _thumbnailVersion;

    public SourceTileViewModel(
        InputSource source,
        Action<InputSource> onSelectPreview,
        Action<SourceTileViewModel>? onRemove = null,
        byte[]? thumbnailBgra = null,
        int thumbWidth = 0,
        int thumbHeight = 0,
        long initialThumbnailVersion = 1)
    {
        Source = source;
        _onSelectPreview = onSelectPreview;
        _onRemove = onRemove;
        _isSignalLost = source.IsSignalLost;

        if (thumbnailBgra is not null && thumbWidth > 0 && thumbHeight > 0)
        {
            ThumbnailBitmap = CreateBitmapFromBgra(thumbnailBgra, thumbWidth, thumbHeight);
            ThumbnailVersion = initialThumbnailVersion;
        }

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public InputSource Source { get; private set; }

    public void UpdateSource(InputSource updated)
    {
        Source = updated;
        IsSignalLost = updated.IsSignalLost;
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(SlotIndexLabel));
        OnPropertyChanged(nameof(HasNonZeroInputGain));
        OnPropertyChanged(nameof(InputGainBadgeText));
    }

    public string SlotIndexLabel => Source.SlotNumber.ToString("D2", CultureInfo.InvariantCulture);
    public string Name => Source.Name;
    public string ShortTag => Source.ShortTag;
    public bool HasNonZeroInputGain => Math.Abs(Source.InputGainDb) >= 0.05;
    public string InputGainBadgeText
    {
        get
        {
            double db = Math.Round(Source.InputGainDb, 1);
            if (Math.Abs(db) < 0.05)
            {
                return string.Empty;
            }

            string sign = db > 0 ? "+" : string.Empty;
            bool isWhole = Math.Abs(db - Math.Round(db)) < 0.05;
            return isWhole
                ? string.Format(CultureInfo.InvariantCulture, "{0}{1:0}dB", sign, db)
                : string.Format(CultureInfo.InvariantCulture, "{0}{1:0.0}dB", sign, db);
        }
    }

    public bool IsSystemSource => Source.IsSystemSource;
    public bool IsRemovable => Source.IsRemovable;
    public bool CanRemoveNow => Source.IsRemovable && !IsSafeLocked;
    public bool IsImage => Source.Kind == SourceKind.Image;
    public bool IsVideo => Source.Kind == SourceKind.Media;
    public bool IsWindowCapture => Source.Kind == SourceKind.AppCapture;
    public bool IsCamera => Source.Kind == SourceKind.Camera;

    /// <summary>
    /// Aggiorna in-place la miniatura della tile (usato dalle sorgenti live WGC al primo frame/resize).
    /// </summary>
    public unsafe void UpdateThumbnail(byte[] bgra, int width, int height, long newVersion)
    {
        if (bgra.Length < width * height * 4 || width <= 0 || height <= 0)
        {
            return;
        }

        if (ThumbnailBitmap is null ||
            ThumbnailBitmap.PixelSize.Width != width ||
            ThumbnailBitmap.PixelSize.Height != height)
        {
            ThumbnailBitmap?.Dispose();
            ThumbnailBitmap = CreateBitmapFromBgra(bgra, width, height);
            ThumbnailVersion = newVersion;
            return;
        }

        using (var fb = ThumbnailBitmap.Lock())
        {
            CopyBgraToFramebuffer(bgra, width, height, fb.Address, fb.RowBytes);
        }

        ThumbnailVersion = newVersion;
    }

    [RelayCommand]
    private void SelectPreview()
    {
        _onSelectPreview(Source);
    }

    partial void OnIsSafeLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRemoveNow));
    }

    [RelayCommand]
    private void Remove()
    {
        if (CanRemoveNow)
        {
            _onRemove?.Invoke(this);
        }
    }

    private static unsafe WriteableBitmap CreateBitmapFromBgra(byte[] bgra, int width, int height)
    {
        var bmp = new WriteableBitmap(
            new PixelSize(width, height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);

        using var fb = bmp.Lock();
        CopyBgraToFramebuffer(bgra, width, height, fb.Address, fb.RowBytes);
        return bmp;
    }

    private static unsafe void CopyBgraToFramebuffer(byte[] bgra, int width, int height, nint dstAddress, int dstRowBytes)
    {
        int srcRowBytes = width * 4;
        fixed (byte* srcPtr = bgra)
        {
            byte* dstPtr = (byte*)dstAddress;
            if (dstRowBytes == srcRowBytes)
            {
                Buffer.MemoryCopy(srcPtr, dstPtr, bgra.Length, bgra.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(srcPtr + y * srcRowBytes, dstPtr + y * dstRowBytes, srcRowBytes, srcRowBytes);
                }
            }
        }
    }

    private void OnLanguageChanged(object? sender, string languageCode)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshLocalizedProperties();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshLocalizedProperties, DispatcherPriority.Normal);
        }
    }

    private void RefreshLocalizedProperties()
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ShortTag));
        OnPropertyChanged(nameof(InputGainBadgeText));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
        ThumbnailBitmap?.Dispose();
        ThumbnailBitmap = null;
    }
}
