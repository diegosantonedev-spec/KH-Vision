using Avalonia.Controls;
using Avalonia.Input;
using KHvision.App.ViewModels;

namespace KHvision.App.Views.Controls;

/// <summary>
/// Controllo Cue Dock collassabile in estetica Broadcast Dark Matte per la regia Cue-Driven.
/// </summary>
public partial class CueDockView : UserControl
{
    public CueDockView()
    {
        InitializeComponent();
    }

    private void OnCueRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not CueDockViewModel dockVm)
        {
            return;
        }

        if (sender is Control { DataContext: CueItemViewModel item } && item.IsExecutable)
        {
            e.Handled = true;
            _ = dockVm.ActivateCueAsStandbyAsync(item);
        }
    }
}
