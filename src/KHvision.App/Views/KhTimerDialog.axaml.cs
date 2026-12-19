using Avalonia.Controls;
using Avalonia.Interactivity;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Dialogo rapido di connessione al server locale KH Timer (HTTP + PIN / QR /pair?t=..., cookie kht_sid solo in RAM).
/// Sincronizzato con il ViewModel e con la tab KH Timer in SettingsWindow.
/// </summary>
public partial class KhTimerDialog : Window
{
    private readonly MainWindowViewModel? _viewModel;
    private bool _suppressOverlayCallback;

    public KhTimerDialog()
    {
        InitializeComponent();
    }

    public KhTimerDialog(MainWindowViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        ServerUrlTextBox.Text = viewModel.KhTimerServerUrl;
        PinTextBox.Text = string.Empty;

        _suppressOverlayCallback = true;
        try
        {
            ShowOnProgramCheckBox.IsChecked = viewModel.ShowKhTimerOnProgram;
        }
        finally
        {
            _suppressOverlayCallback = false;
        }
    }

    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        string url = ServerUrlTextBox.Text?.Trim() ?? string.Empty;
        string pin = PinTextBox.Text ?? string.Empty;
        FeedbackText.Text = string.Empty;

        KhTimerConnectResult res = await _viewModel.ConnectKhTimerAsync(url, pin);
        PinTextBox.Text = string.Empty; // Azzera subito il PIN dal campo UI

        if (!string.IsNullOrWhiteSpace(res.NormalizedServerUrl))
        {
            ServerUrlTextBox.Text = res.NormalizedServerUrl;
        }

        if (!res.Success)
        {
            FeedbackText.Text = res.Message;
        }
    }

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            return;
        }

        FeedbackText.Text = string.Empty;
        await _viewModel.DisconnectKhTimerAsync();
    }

    private void OnShowOnProgramChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressOverlayCallback || _viewModel is null)
        {
            return;
        }

        bool enabled = ShowOnProgramCheckBox.IsChecked == true;
        _viewModel.SetShowKhTimerOnProgram(enabled);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
