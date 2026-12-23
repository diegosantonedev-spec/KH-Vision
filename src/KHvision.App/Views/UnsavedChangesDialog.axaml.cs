using Avalonia.Controls;
using Avalonia.Interactivity;
using KHvision.Core.Localization;

namespace KHvision.App.Views;

public enum UnsavedChangesChoice
{
    Cancel = 0,
    Save = 1,
    Discard = 2
}

/// <summary>
/// Dialogo compatto Dark Matte per la conferma in caso di modifiche non salvate nel progetto.
/// </summary>
public partial class UnsavedChangesDialog : Window
{
    public UnsavedChangesDialog()
        : this(LocalizationService.Instance.Get("Common_Untitled"))
    {
    }

    public UnsavedChangesDialog(string projectDisplayName)
    {
        InitializeComponent();
        string safeName = string.IsNullOrWhiteSpace(projectDisplayName)
            ? LocalizationService.Instance.Get("Common_Untitled")
            : projectDisplayName;
        PromptTitleText.Text = LocalizationService.Instance.Format("Unsaved_PromptTitle", safeName);
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Save);
    private void OnDiscardClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Discard);
    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(UnsavedChangesChoice.Cancel);
}
