using System.ComponentModel;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using KHvision.App.ViewModels;

namespace KHvision.App.Views;

/// <summary>
/// Finestra compatta di configurazione e test del connettore nativo KH Timer (UDP JSON/MM:SS + Simulatore).
/// </summary>
public partial class KhTimerDialog : Window
{
    private readonly MainWindowViewModel? _viewModel;

    public KhTimerDialog()
    {
        InitializeComponent();
    }

    public KhTimerDialog(MainWindowViewModel viewModel) : this()
    {
        _viewModel = viewModel;
        DataContext = viewModel;

        EnabledCheckBox.IsChecked = viewModel.KhTimerEnabled;
        UdpPortTextBox.Text = viewModel.KhTimerUdpPort.ToString(CultureInfo.InvariantCulture);
        WarningSecondsTextBox.Text = viewModel.KhTimerWarningThresholdSeconds.ToString(CultureInfo.InvariantCulture);
        ShowOnProgramCheckBox.IsChecked = viewModel.ShowKhTimerOnProgram;

        UpdateSimulatorButtonLabel();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainWindowViewModel.IsKhTimerSimulating))
        {
            UpdateSimulatorButtonLabel();
        }
    }

    private void UpdateSimulatorButtonLabel()
    {
        SimulatorButton.Content = _viewModel?.IsKhTimerSimulating == true
            ? "Ferma Simulatore"
            : "Avvia Simulatore";
    }

    private void OnToggleSimulatorClick(object? sender, RoutedEventArgs e)
    {
        _viewModel?.ToggleKhTimerSimulation();
        UpdateSimulatorButtonLabel();
    }

    private void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            Close();
            return;
        }

        ValidationText.Text = string.Empty;

        if (!int.TryParse(UdpPortTextBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
            port < 1024 || port > 65535)
        {
            ValidationText.Text = "Porta UDP non valida (1024–65535).";
            return;
        }

        if (!int.TryParse(WarningSecondsTextBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int warnSec) ||
            warnSec < 5 || warnSec > 3600)
        {
            ValidationText.Text = "Soglia avviso non valida (5–3600 sec).";
            return;
        }

        bool enabled = EnabledCheckBox.IsChecked == true;
        bool showOnPgm = ShowOnProgramCheckBox.IsChecked == true;
        _viewModel.ApplyKhTimerSettings(enabled, port, warnSec, showOnPgm);
        Close();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
