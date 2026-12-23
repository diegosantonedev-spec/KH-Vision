using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KHvision.App.ViewModels;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Dialogo rapido per il micro-server Web-Remote &amp; Tally Light (QR Code, URL LAN, PIN in RAM, stato client).
/// Resta apribile anche in SAFE LOCK per consultare QR e PIN in sola visualizzazione.
/// </summary>
public partial class WebRemoteDialog : Window
{
    private readonly MainWindowViewModel? _viewModel;
    private bool _suppressCallbacks;

    public WebRemoteDialog()
    {
        InitializeComponent();
    }

    public WebRemoteDialog(MainWindowViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        SyncControlsFromViewModel();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => viewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.WebRemoteEnabled) or
            nameof(MainWindowViewModel.WebRemotePort) or
            nameof(MainWindowViewModel.WebRemoteAllowCommands) or
            nameof(MainWindowViewModel.WebRemoteIncludePipInTally) or
            nameof(MainWindowViewModel.IsWebRemoteRunning))
        {
            SyncControlsFromViewModel();
        }
    }

    private void SyncControlsFromViewModel()
    {
        if (_viewModel is null)
        {
            return;
        }

        _suppressCallbacks = true;
        try
        {
            EnableServerCheckBox.IsChecked = _viewModel.WebRemoteEnabled;
            PortTextBox.Text = _viewModel.WebRemotePort.ToString();
            AllowCommandsCheckBox.IsChecked = _viewModel.WebRemoteAllowCommands;
            IncludePipCheckBox.IsChecked = _viewModel.WebRemoteIncludePipInTally;
        }
        finally
        {
            _suppressCallbacks = false;
        }
    }

    private async void OnEnableServerChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressCallbacks || _viewModel is null)
        {
            return;
        }

        ApplyPortInputIfValid();
        bool enable = EnableServerCheckBox.IsChecked == true;
        FeedbackText.Text = enable
            ? LocalizationService.Instance.Get("Settings_Footer_WebRemoteStarting")
            : LocalizationService.Instance.Get("Settings_Footer_WebRemoteStopping");
        await _viewModel.SetWebRemoteEnabledAsync(enable);
        SyncControlsFromViewModel();
        FeedbackText.Text = _viewModel.IsWebRemoteRunning
            ? LocalizationService.Instance.Format("WebRemote_Feedback_ActiveOn", _viewModel.WebRemoteListenUrl)
            : (_viewModel.HasWebRemoteError
                ? _viewModel.WebRemoteErrorMessage
                : LocalizationService.Instance.Get("WebRemote_Feedback_Stopped"));
    }

    private void OnPortLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_suppressCallbacks || _viewModel is null)
        {
            return;
        }

        ApplyPortInputIfValid();
    }

    private void ApplyPortInputIfValid()
    {
        if (_viewModel is null || _viewModel.IsWebRemoteRunning)
        {
            return;
        }

        if (int.TryParse(PortTextBox.Text?.Trim(), out int port) &&
            port is >= WebRemoteSettings.MinPort and <= WebRemoteSettings.MaxPort)
        {
            if (port != _viewModel.WebRemotePort)
            {
                _viewModel.SetWebRemotePort(port);
                FeedbackText.Text = LocalizationService.Instance.Format("WebRemote_Feedback_PortSet", port);
            }
        }
        else
        {
            PortTextBox.Text = _viewModel.WebRemotePort.ToString();
            FeedbackText.Text = LocalizationService.Instance.Format(
                "WebRemote_Feedback_PortInvalid",
                WebRemoteSettings.MinPort,
                WebRemoteSettings.MaxPort);
        }
    }

    private void OnAllowCommandsChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressCallbacks || _viewModel is null)
        {
            return;
        }

        bool allow = AllowCommandsCheckBox.IsChecked == true;
        _viewModel.SetWebRemoteAllowCommands(allow);
        SyncControlsFromViewModel();
        FeedbackText.Text = allow
            ? LocalizationService.Instance.Get("WebRemote_Feedback_CommandsOn")
            : LocalizationService.Instance.Get("WebRemote_Feedback_ReadOnlyOn");
    }

    private void OnIncludePipChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressCallbacks || _viewModel is null)
        {
            return;
        }

        bool include = IncludePipCheckBox.IsChecked == true;
        _viewModel.SetWebRemoteIncludePipInTally(include);
        SyncControlsFromViewModel();
    }

    private async void OnCopyUrlClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || string.IsNullOrWhiteSpace(_viewModel.WebRemoteListenUrl))
        {
            return;
        }

        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(_viewModel.WebRemoteListenUrl);
            FeedbackText.Text = LocalizationService.Instance.Get("WebRemote_Feedback_UrlCopied");
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
