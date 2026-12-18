using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di una singola tile nel Deck Sorgenti Input.
/// </summary>
public sealed partial class SourceTileViewModel : ObservableObject
{
    private readonly Action<InputSource> _onSelectPreview;

    [ObservableProperty]
    private bool _isPreview;

    [ObservableProperty]
    private bool _isProgram;

    public SourceTileViewModel(InputSource source, Action<InputSource> onSelectPreview)
    {
        Source = source;
        _onSelectPreview = onSelectPreview;
    }

    public InputSource Source { get; }

    public string SlotIndexLabel => Source.SlotNumber.ToString("D2", CultureInfo.InvariantCulture);

    public string Name => Source.Name;

    public string ShortTag => Source.ShortTag;

    public bool IsSystemSource => Source.IsSystemSource;

    [RelayCommand]
    private void SelectPreview()
    {
        _onSelectPreview(Source);
    }
}
