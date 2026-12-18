using System.Globalization;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di una singola tile nel Deck Sorgenti Input (di sistema o utente dinamica).
/// </summary>
public sealed partial class SourceTileViewModel : ObservableObject, IDisposable
{
    private readonly Action<InputSource> _onSelectPreview;
    private readonly Action<SourceTileViewModel>? _onRemove;

    [ObservableProperty]
    private bool _isPreview;

    [ObservableProperty]
    private bool _isProgram;

    [ObservableProperty]
    private bool _isPlaying;

    public SourceTileViewModel(
        InputSource source,
        Action<InputSource> onSelectPreview,
        Action<SourceTileViewModel>? onRemove = null,
        byte[]? thumbnailBgra = null,
        int thumbWidth = 0,
        int thumbHeight = 0)
    {
        Source = source;
        _onSelectPreview = onSelectPreview;
        _onRemove = onRemove;

        if (thumbnailBgra is not null && thumbWidth > 0 && thumbHeight > 0)
        {
            ThumbnailBitmap = CreateBitmapFromBgra(thumbnailBgra, thumbWidth, thumbHeight);
            ThumbnailVersion = 1;
        }
    }

    public InputSource Source { get; }

    public WriteableBitmap? ThumbnailBitmap { get; }
    public long ThumbnailVersion { get; }

    public string SlotIndexLabel => Source.SlotNumber.ToString("D2", CultureInfo.InvariantCulture);
    public string Name => Source.Name;
    public string ShortTag => Source.ShortTag;

    public bool IsSystemSource => Source.IsSystemSource;
    public bool IsRemovable => Source.IsRemovable;
    public bool IsImage => Source.Kind == SourceKind.Image;
    public bool IsVideo => Source.Kind == SourceKind.Media;

    [RelayCommand]
    private void SelectPreview()
    {
        _onSelectPreview(Source);
    }

    [RelayCommand]
    private void Remove()
    {
        if (IsRemovable)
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
        int rowBytes = width * 4;
        fixed (byte* srcPtr = bgra)
        {
            byte* dstPtr = (byte*)fb.Address;
            if (fb.RowBytes == rowBytes)
            {
                Buffer.MemoryCopy(srcPtr, dstPtr, bgra.Length, bgra.Length);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Buffer.MemoryCopy(srcPtr + y * rowBytes, dstPtr + y * fb.RowBytes, rowBytes, rowBytes);
                }
            }
        }

        return bmp;
    }

    public void Dispose()
    {
        ThumbnailBitmap?.Dispose();
    }
}
