using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Risultato confermato dal selettore finestre WGC.
/// </summary>
public sealed record WindowPickerResult(WindowCaptureTarget Target, bool CaptureCursor);

/// <summary>
/// Dialogo modale compatto in stile Broadcast Dark Matte per la selezione della finestra/app da catturare via WGC.
/// </summary>
public partial class WindowPickerDialog : Window
{
    private readonly Func<IReadOnlyList<WindowCaptureTarget>> _enumerateWindows;
    private IReadOnlyList<WindowCaptureTarget> _allWindows = [];

    public WindowPickerDialog()
        : this(() => [])
    {
    }

    public WindowPickerDialog(Func<IReadOnlyList<WindowCaptureTarget>> enumerateWindows)
    {
        _enumerateWindows = enumerateWindows;
        InitializeComponent();
        Opened += (_, _) =>
        {
            RefreshWindows();
            FilterTextBox.Focus();
        };
    }

    private void RefreshWindows()
    {
        nint previousHandle = (WindowsListBox.SelectedItem as WindowCaptureTarget)?.Handle ?? nint.Zero;
        _allWindows = _enumerateWindows();
        ApplyFilter(previousHandle);
    }

    private void ApplyFilter(nint preferredHandle = 0)
    {
        string query = FilterTextBox.Text?.Trim() ?? string.Empty;

        IReadOnlyList<WindowCaptureTarget> filtered = string.IsNullOrEmpty(query)
            ? _allWindows
            : _allWindows
                .Where(w =>
                    w.ProcessName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    w.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        WindowsListBox.ItemsSource = filtered;
        EmptyStateText.IsVisible = filtered.Count == 0;
        WindowCountText.Text = filtered.Count == 1
            ? LocalizationService.Instance.Get("WindowPicker_CountSingle")
            : LocalizationService.Instance.Format("WindowPicker_CountMultiple", filtered.Count);

        if (filtered.Count > 0)
        {
            WindowCaptureTarget? toSelect = preferredHandle != nint.Zero
                ? filtered.FirstOrDefault(w => w.Handle == preferredHandle)
                : null;
            WindowsListBox.SelectedItem = toSelect ?? filtered[0];
        }
        else
        {
            WindowsListBox.SelectedItem = null;
        }

        UpdateConfirmState();
    }

    private void UpdateConfirmState()
    {
        ConfirmButton.IsEnabled = WindowsListBox.SelectedItem is WindowCaptureTarget;
    }

    private void ConfirmSelection()
    {
        if (WindowsListBox.SelectedItem is not WindowCaptureTarget selected)
        {
            return;
        }

        bool includeCursor = CaptureCursorCheckBox.IsChecked == true;
        Close(new WindowPickerResult(selected, includeCursor));
    }

    private void OnFilterTextChanged(object? sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnRefreshClick(object? sender, RoutedEventArgs e) => RefreshWindows();

    private void OnWindowSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateConfirmState();

    private void OnWindowDoubleTapped(object? sender, TappedEventArgs e) => ConfirmSelection();

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => ConfirmSelection();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);
}
