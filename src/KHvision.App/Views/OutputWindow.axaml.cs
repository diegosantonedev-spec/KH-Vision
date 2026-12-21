using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra dedicata di uscita LIVE a schermo intero senza bordi, sempre in primo piano e con cursore nascosto.
/// Presenta direttamente la IDXGISwapChain1 Direct3D 11 zero-copy tramite <see cref="Controls.D3D11SwapChainHost"/>.
/// Garantisce l'uscita immediata di sicurezza premendo ESC sia su Avalonia che nella WndProc Win32 nativa.
/// </summary>
public partial class OutputWindow : Window
{
    private MonitorInfo? _targetMonitor;
    private bool _escapeHandled;

    public OutputWindow()
    {
        InitializeComponent();

        // Doppia sicurezza ESC: intercetta sia su finestra Avalonia (Tunnel) che sulla child Win32 nativa
        AddHandler(KeyDownEvent, OnTunnelKeyDown, RoutingStrategies.Tunnel);

        GpuOutputHost.SurfaceCreated += OnSurfaceCreated;
        GpuOutputHost.SurfaceResized += OnSurfaceResized;
        GpuOutputHost.SurfaceDestroying += OnSurfaceDestroying;
        GpuOutputHost.EscapePressed += TriggerEscapeClose;

        Opened += OnOutputWindowOpened;
        Closed += OnOutputWindowClosed;
    }

    public event Action? EscapePressed;

    public void ApplyMonitorBounds(MonitorInfo monitor)
    {
        _targetMonitor = monitor;
        double scaling = monitor.Scaling > 0 ? monitor.Scaling : 1.0;

        ApplyBoundsIfChanged(monitor.X, monitor.Y, monitor.Width / scaling, monitor.Height / scaling);

        if (IsVisible && GpuOutputHost.NativeHandle != nint.Zero)
        {
            (DataContext as MainWindowViewModel)?.ResizeOutputWindow(monitor.Width, monitor.Height);
            GpuOutputHost.FocusSurface();
        }
    }

    private void OnOutputWindowOpened(object? sender, EventArgs e)
    {
        if (_targetMonitor is not null)
        {
            // Usa RenderScaling nativo della finestra senza enumerazioni sincrone pesanti su Screens
            double scaling = RenderScaling > 0 ? RenderScaling : (_targetMonitor.Scaling > 0 ? _targetMonitor.Scaling : 1.0);
            ApplyBoundsIfChanged(_targetMonitor.X, _targetMonitor.Y, _targetMonitor.Width / scaling, _targetMonitor.Height / scaling);
        }

        Activate();
        Focus();
        GpuOutputHost.FocusSurface();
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

    private void OnSurfaceCreated(nint hwnd, int width, int height)
    {
        int targetW = _targetMonitor?.Width ?? width;
        int targetH = _targetMonitor?.Height ?? height;
        (DataContext as MainWindowViewModel)?.AttachOutputWindow(hwnd, Math.Max(1, targetW), Math.Max(1, targetH));
    }

    private void OnSurfaceResized(int width, int height)
    {
        (DataContext as MainWindowViewModel)?.ResizeOutputWindow(width, height);
    }

    private void OnSurfaceDestroying()
    {
        (DataContext as MainWindowViewModel)?.DetachOutputWindow();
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
        if (DataContext is MainWindowViewModel vm && !vm.EscClosesOutput)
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

    private void OnOutputWindowClosed(object? sender, EventArgs e)
    {
        GpuOutputHost.SurfaceCreated -= OnSurfaceCreated;
        GpuOutputHost.SurfaceResized -= OnSurfaceResized;
        GpuOutputHost.SurfaceDestroying -= OnSurfaceDestroying;
        GpuOutputHost.EscapePressed -= TriggerEscapeClose;

        (DataContext as MainWindowViewModel)?.DetachOutputWindow();
    }
}
