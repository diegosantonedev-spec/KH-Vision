using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra Monitor di Palco / Confidence Monitor fullscreen borderless (Avalonia puro, leggera).
/// Mostra orologio ad alto contrasto, countdown KH Timer gigante con colori semantici e anteprima PGM
/// riutilizzando direttamente il feed WriteableBitmap del Program senza carico GPU aggiuntivo.
/// </summary>
public partial class StageMonitorWindow : Window
{
    private MonitorInfo? _targetMonitor;
    private MainWindowViewModel? _boundViewModel;
    private bool _escapeHandled;
    private bool _isWindowOpen;
    private bool? _lastLayoutShowLeft;
    private bool? _lastLayoutShowPreview;

    public StageMonitorWindow()
    {
        InitializeComponent();

        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);

        Opened += OnStageWindowOpened;
        Closed += OnStageWindowClosed;
    }

    public event Action? EscapePressed;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _boundViewModel.SetStageMonitorWindowVisible(false);
        }

        _boundViewModel = DataContext as MainWindowViewModel;
        _lastLayoutShowLeft = null;
        _lastLayoutShowPreview = null;

        if (_boundViewModel is not null)
        {
            _boundViewModel.PropertyChanged += OnViewModelPropertyChanged;
            UpdateSplitLayout();
            if (_isWindowOpen)
            {
                _boundViewModel.SetStageMonitorWindowVisible(IsVisible);
            }
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == IsVisibleProperty && _isWindowOpen)
        {
            _boundViewModel?.SetStageMonitorWindowVisible(IsVisible);
        }
    }

    public void ApplyMonitorBounds(MonitorInfo monitor)
    {
        _targetMonitor = monitor;
        double scaling = monitor.Scaling > 0 ? monitor.Scaling : 1.0;
        ApplyBoundsIfChanged(monitor.X, monitor.Y, monitor.Width / scaling, monitor.Height / scaling);
    }

    private void OnStageWindowOpened(object? sender, EventArgs e)
    {
        if (_targetMonitor is not null)
        {
            // Usa RenderScaling nativo della finestra senza enumerazioni sincrone pesanti su Screens
            double scaling = RenderScaling > 0 ? RenderScaling : (_targetMonitor.Scaling > 0 ? _targetMonitor.Scaling : 1.0);
            ApplyBoundsIfChanged(_targetMonitor.X, _targetMonitor.Y, _targetMonitor.Width / scaling, _targetMonitor.Height / scaling);
        }

        _isWindowOpen = true;
        UpdateSplitLayout();
        _boundViewModel?.SetStageMonitorWindowVisible(IsVisible);
    }

    private void ApplyBoundsIfChanged(int x, int y, double width, double height)
    {
        var targetPos = new PixelPoint(x, y);
        if (Position != targetPos)
        {
            Position = targetPos;
        }

        if (Math.Abs(Width - width) > 0.5)
        {
            Width = width;
        }

        if (Math.Abs(Height - height) > 0.5)
        {
            Height = height;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.StageShowLeftColumn)
            or nameof(MainWindowViewModel.StageShowProgramPreview))
        {
            UpdateSplitLayout();
        }
    }

    private void UpdateSplitLayout()
    {
        if (_boundViewModel is null || MainSplitGrid is null)
        {
            return;
        }

        bool showLeft = _boundViewModel.StageShowLeftColumn;
        bool showPreview = _boundViewModel.StageShowProgramPreview;
        if (_lastLayoutShowLeft == showLeft && _lastLayoutShowPreview == showPreview)
        {
            return;
        }

        _lastLayoutShowLeft = showLeft;
        _lastLayoutShowPreview = showPreview;

        if (showLeft && showPreview)
        {
            MainSplitGrid.ColumnDefinitions = new ColumnDefinitions("1.15*,28,0.85*");
        }
        else if (showLeft)
        {
            MainSplitGrid.ColumnDefinitions = new ColumnDefinitions("*,0,0");
        }
        else
        {
            MainSplitGrid.ColumnDefinitions = new ColumnDefinitions("0,0,*");
        }
    }

    private void OnTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            e.Handled = true;
            TriggerEscapeClose();
        }
    }

    private void TriggerEscapeClose()
    {
        if (DataContext is MainWindowViewModel vm && (!vm.EscClosesOutput || vm.IsSafeLocked))
        {
            return;
        }

        if (_escapeHandled)
        {
            return;
        }

        _escapeHandled = true;
        EscapePressed?.Invoke();
        Close();
    }

    private void OnStageWindowClosed(object? sender, EventArgs e)
    {
        _isWindowOpen = false;
        if (_boundViewModel is not null)
        {
            _boundViewModel.SetStageMonitorWindowVisible(false);
            _boundViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _boundViewModel = null;
        }
    }
}
