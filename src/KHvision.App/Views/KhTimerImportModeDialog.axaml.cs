using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KHvision.App.Views;

public enum KhTimerPresetImportMode
{
    Cancel = 0,
    AddNewOnly = 1,
    ReplaceExisting = 2
}

/// <summary>
/// Dialogo compatto Dark Matte mostrato solo se la scaletta KH Timer contiene preset già presenti in DSK.
/// </summary>
public partial class KhTimerImportModeDialog : Window
{
    public KhTimerImportModeDialog()
        : this(0, 0)
    {
    }

    public KhTimerImportModeDialog(int newCount, int duplicateCount)
    {
        InitializeComponent();

        SummaryTextBlock.Text = newCount > 0
            ? $"Nel programma KH Timer sono state rilevate {newCount} nuove parti e {duplicateCount} parti già presenti nei Preset DSK."
            : $"Tutte le {duplicateCount} parti del programma KH Timer sono già presenti nei Preset DSK.";

        AddOnlyNewButton.IsEnabled = newCount > 0;
        AddOnlyNewButton.Content = newCount > 0 ? $"Aggiungi solo nuovi ({newCount})" : "Nessuna nuova parte";
    }

    private void OnAddNewOnlyClick(object? sender, RoutedEventArgs e)
    {
        Close(KhTimerPresetImportMode.AddNewOnly);
    }

    private void OnReplaceClick(object? sender, RoutedEventArgs e)
    {
        Close(KhTimerPresetImportMode.ReplaceExisting);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(KhTimerPresetImportMode.Cancel);
    }
}
