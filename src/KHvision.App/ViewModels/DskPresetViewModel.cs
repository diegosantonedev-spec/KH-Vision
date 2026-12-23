using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Enums;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di un singolo preset nella scaletta Downstream Keyer (DSK).
/// </summary>
public sealed partial class DskPresetViewModel : ObservableObject, IDisposable
{
    private bool _disposed;

    public DskPresetViewModel(DskPresetItem item)
    {
        Item = item;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public DskPresetItem Item { get; private set; }

    public string Id => Item.Id;

    public string KindTag => Item.Kind switch
    {
        DskOverlayKind.NoticeBanner => LocalizationService.Instance.Get("Main_Dsk_TagNotice"),
        DskOverlayKind.EventLogo => "LOG",
        _ => "L3"
    };

    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Item.Label))
            {
                return Item.Label;
            }

            if (!string.IsNullOrWhiteSpace(Item.Title))
            {
                return Item.Title;
            }

            return Item.Kind switch
            {
                DskOverlayKind.EventLogo => Item.LogoUseOfficialBrand
                    ? LocalizationService.Instance.Get("Main_Dsk_OfficialBrandShort")
                    : (!string.IsNullOrWhiteSpace(Item.LogoPath)
                        ? Path.GetFileName(Item.LogoPath)
                        : LocalizationService.Instance.Get("Main_Dsk_EventLogo")),
                DskOverlayKind.NoticeBanner => LocalizationService.Instance.Get("Main_Dsk_NoticeBanner"),
                _ => LocalizationService.Instance.Get("Main_Dsk_LowerThird")
            };
        }
    }

    public string DisplaySubtitle
    {
        get
        {
            if (Item.Kind == DskOverlayKind.EventLogo)
            {
                return Item.LogoUseOfficialBrand
                    ? LocalizationService.Instance.Get("Main_Dsk_OfficialBrandSubtitle")
                    : (!string.IsNullOrWhiteSpace(Item.LogoPath) ? Path.GetFileName(Item.LogoPath) : string.Empty);
            }

            return Item.Subtitle ?? string.Empty;
        }
    }

    public bool HasSubtitle => !string.IsNullOrWhiteSpace(DisplaySubtitle);
    public bool IsImportedFromKhTimer => Item.IsImportedFromKhTimer;

    public void UpdateFrom(DskPresetItem updated)
    {
        Item = updated;
        OnPropertyChanged(nameof(Item));
        RefreshLocalizedProperties();
        OnPropertyChanged(nameof(IsImportedFromKhTimer));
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

        OnPropertyChanged(nameof(KindTag));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DisplaySubtitle));
        OnPropertyChanged(nameof(HasSubtitle));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }
}
