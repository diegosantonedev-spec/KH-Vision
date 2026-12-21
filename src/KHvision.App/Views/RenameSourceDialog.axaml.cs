using Avalonia.Controls;
using Avalonia.Interactivity;

namespace KHvision.App.Views;

/// <summary>
/// Dialogo compatto Dark Matte per rinominare una sorgente utente del Deck.
/// </summary>
public partial class RenameSourceDialog : Window
{
    public RenameSourceDialog()
        : this(string.Empty)
    {
    }

    public RenameSourceDialog(
        string currentName,
        string? windowTitle = null,
        string? headerTitle = null,
        string? fieldLabel = null,
        string? watermark = null)
    {
        InitializeComponent();
        if (!string.IsNullOrWhiteSpace(windowTitle)) Title = windowTitle;
        if (!string.IsNullOrWhiteSpace(headerTitle)) HeaderTitleText.Text = headerTitle;
        if (!string.IsNullOrWhiteSpace(fieldLabel)) FieldLabelText.Text = fieldLabel;
        if (!string.IsNullOrWhiteSpace(watermark)) NameTextBox.Watermark = watermark;

        NameTextBox.Text = currentName;

        Opened += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    private void OnConfirmClick(object? sender, RoutedEventArgs e)
    {
        string trimmed = (NameTextBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            NameTextBox.Focus();
            return;
        }

        Close(trimmed);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
