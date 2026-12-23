using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Captions;
using KHvision.Core.Localization;

namespace KHvision.App.ViewModels;

/// <summary>
/// Riga osservabile di un modello Whisper GGML nel Model Manager di SettingsWindow.
/// </summary>
public sealed partial class CaptionModelRowViewModel : ObservableObject
{
    public CaptionModelDescriptor Descriptor { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isInstalled;

    [ObservableProperty]
    private long _installedSizeBytes;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _isImporting;

    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private bool _isProgressIndeterminate;

    [ObservableProperty]
    private string _downloadStatusText = string.Empty;

    [ObservableProperty]
    private bool _isActiveRunningModel;

    [ObservableProperty]
    private bool _isAnotherOperationBusy;

    public CaptionModelRowViewModel(CaptionModelDescriptor descriptor)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
    }

    public string ModelId => Descriptor.Id;
    public string DisplayName => Descriptor.DisplayName;

    public string ProfileLabel => Descriptor.Id switch
    {
        CaptionModelCatalog.BaseQ51Id => LocalizationService.Instance.Get("Settings_Captions_ProfileBase"),
        CaptionModelCatalog.SmallQ51Id => LocalizationService.Instance.Get("Settings_Captions_ProfileSmall"),
        _ => Descriptor.RecommendedProfile
    };

    public string SizeLabel => IsInstalled && InstalledSizeBytes > 0
        ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} MB", InstalledSizeBytes / (1024.0 * 1024.0))
        : string.Format(CultureInfo.InvariantCulture, "~{0} MB", Descriptor.ApproximateSizeMb);

    public string StatusBadgeText => IsInstalled
        ? LocalizationService.Instance.Get("Settings_Captions_ModelInstalled")
        : LocalizationService.Instance.Get("Settings_Captions_ModelNotInstalled");

    public string SelectButtonLabel => IsSelected
        ? LocalizationService.Instance.Get("Settings_Captions_ModelActive")
        : LocalizationService.Instance.Get("Settings_Captions_ModelSelect");

    public bool IsBusy => IsDownloading || IsImporting;
    public bool CanDownload => !IsBusy && !IsAnotherOperationBusy;
    public bool CanImport => !IsBusy && !IsAnotherOperationBusy;
    public bool CanDelete => IsInstalled && !IsActiveRunningModel && !IsBusy && !IsAnotherOperationBusy;

    public void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(ProfileLabel));
        OnPropertyChanged(nameof(SizeLabel));
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(SelectButtonLabel));
    }

    partial void OnIsSelectedChanged(bool value)
    {
        OnPropertyChanged(nameof(SelectButtonLabel));
    }

    partial void OnIsInstalledChanged(bool value)
    {
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(SizeLabel));
        OnPropertyChanged(nameof(CanDelete));
    }

    partial void OnInstalledSizeBytesChanged(long value)
    {
        OnPropertyChanged(nameof(SizeLabel));
    }

    partial void OnIsDownloadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanDelete));
    }

    partial void OnIsImportingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanDelete));
    }

    partial void OnIsActiveRunningModelChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDelete));
    }

    partial void OnIsAnotherOperationBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanDownload));
        OnPropertyChanged(nameof(CanImport));
        OnPropertyChanged(nameof(CanDelete));
    }
}
