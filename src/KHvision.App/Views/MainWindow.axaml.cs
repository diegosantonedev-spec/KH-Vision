using Avalonia.Controls;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra principale di regia KHvision.
/// Gestisce esclusivamente l'interazione con i monitor fisici (Screens.All) e il ciclo di vita di OutputWindow.
/// </summary>
public partial class MainWindow : Window
{
    private OutputWindow? _outputWindow;
    private MainWindowViewModel? _boundViewModel;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnMainWindowOpened;
        Closed += OnMainWindowClosed;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested -= OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged -= OnOutputLiveStateChanged;
        }

        _boundViewModel = DataContext as MainWindowViewModel;

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested += OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged += OnOutputLiveStateChanged;
        }
    }

    private void OnMainWindowOpened(object? sender, EventArgs e)
    {
        PopulateMonitors(announceStatus: false);
    }

    private void OnMonitorRefreshRequested()
    {
        PopulateMonitors(announceStatus: true);
    }

    private void PopulateMonitors(bool announceStatus)
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var monitors = new List<MonitorInfo>();
        var screens = Screens.All;

        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            monitors.Add(new MonitorInfo
            {
                Index = i + 1,
                DeviceName = string.IsNullOrWhiteSpace(s.DisplayName) ? $"Display {i + 1}" : s.DisplayName,
                X = s.Bounds.X,
                Y = s.Bounds.Y,
                Width = s.Bounds.Width,
                Height = s.Bounds.Height,
                Scaling = s.Scaling,
                IsPrimary = s.IsPrimary
            });
        }

        _boundViewModel.UpdateMonitors(monitors, announceStatus);
    }

    private void OnOutputLiveStateChanged(bool isLive, MonitorInfo? monitor)
    {
        if (!isLive || monitor is null)
        {
            CloseOutputWindow(notifyViewModel: false);
            return;
        }

        if (_outputWindow is not null)
        {
            // Ricrea la OutputWindow sul nuovo monitor per garantire DPI e SwapChain VSync puliti
            CloseOutputWindow(notifyViewModel: false);
        }

        _outputWindow = new OutputWindow
        {
            DataContext = _boundViewModel
        };

        _outputWindow.EscapePressed += OnOutputEscapePressed;
        _outputWindow.Closed += OnOutputWindowClosed;
        _outputWindow.ApplyMonitorBounds(monitor);
        _outputWindow.Show();
    }

    private void OnOutputEscapePressed()
    {
        _boundViewModel?.NotifyOutputClosedByEscape();
    }

    private void OnOutputWindowClosed(object? sender, EventArgs e)
    {
        if (_outputWindow is not null)
        {
            _outputWindow.EscapePressed -= OnOutputEscapePressed;
            _outputWindow.Closed -= OnOutputWindowClosed;
            _outputWindow = null;
        }

        _boundViewModel?.NotifyOutputClosedExternally();
        Activate();
    }

    private void CloseOutputWindow(bool notifyViewModel)
    {
        if (_outputWindow is null)
        {
            return;
        }

        var win = _outputWindow;
        _outputWindow = null;

        win.EscapePressed -= OnOutputEscapePressed;
        win.Closed -= OnOutputWindowClosed;
        win.Close();

        if (notifyViewModel)
        {
            _boundViewModel?.NotifyOutputClosedExternally();
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        CloseOutputWindow(notifyViewModel: false);
        _boundViewModel?.Dispose();
    }
}
