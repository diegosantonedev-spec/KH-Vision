using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di un singolo preset nella scaletta Downstream Keyer (DSK).
/// </summary>
public sealed partial class DskPresetViewModel : ObservableObject
{
    public DskPresetViewModel(DskPresetItem item)
    {
        Item = item;
    }

    public DskPresetItem Item { get; private set; }

    public string Id => Item.Id;

    public string KindTag => Item.Kind switch
    {
        DskOverlayKind.NoticeBanner => "AVV",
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
                    ? "Logo KHvision"
                    : (!string.IsNullOrWhiteSpace(Item.LogoPath) ? Path.GetFileName(Item.LogoPath) : "Logo Evento"),
                DskOverlayKind.NoticeBanner => "Avviso Sala",
                _ => "Lower Third"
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
                    ? "Logo ufficiale"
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
        OnPropertyChanged(nameof(KindTag));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DisplaySubtitle));
        OnPropertyChanged(nameof(HasSubtitle));
        OnPropertyChanged(nameof(IsImportedFromKhTimer));
    }
}
