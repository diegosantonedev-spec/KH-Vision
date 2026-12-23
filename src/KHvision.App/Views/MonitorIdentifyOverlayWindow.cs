using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra leggera non bloccante (2.5s) per identificare visivamente ciascun monitor fisico collegato.
/// Mostra indice grande (es. "DISPLAY 2"), risoluzione e nome dispositivo in stile Dark Matte Broadcast.
/// </summary>
public sealed class MonitorIdentifyOverlayWindow : Window
{
    private readonly DispatcherTimer _autoCloseTimer;

    public MonitorIdentifyOverlayWindow(MonitorInfo monitor)
    {
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        Focusable = false;
        Width = 340;
        Height = 160;
        Background = new SolidColorBrush(Color.Parse("#111214"));
        WindowStartupLocation = WindowStartupLocation.Manual;

        double scaling = monitor.Scaling > 0 ? monitor.Scaling : 1.0;
        int centerX = monitor.X + (int)((monitor.Width - (Width * scaling)) * 0.5);
        int centerY = monitor.Y + (int)((monitor.Height - (Height * scaling)) * 0.5);
        Position = new PixelPoint(centerX, centerY);

        var monoFont = new FontFamily("Cascadia Mono, Consolas, Courier New, Monospace");

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 6
        };

        stack.Children.Add(new TextBlock
        {
            Text = $"DISPLAY {monitor.Index}",
            FontFamily = monoFont,
            FontSize = 36,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#22C55E")),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        stack.Children.Add(new TextBlock
        {
            Text = monitor.IsPrimary
                ? LocalizationService.Instance.Format("Monitor_IdentifyPrimary", monitor.ResolutionText)
                : monitor.ResolutionText,
            FontFamily = monoFont,
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#E6E8EC")),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        stack.Children.Add(new TextBlock
        {
            Text = monitor.DeviceName,
            FontFamily = monoFont,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.Parse("#8E95A2")),
            HorizontalAlignment = HorizontalAlignment.Center
        });

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#181A1E")),
            BorderBrush = new SolidColorBrush(Color.Parse("#22C55E")),
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(20, 16),
            Child = stack
        };

        _autoCloseTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2400)
        };
        _autoCloseTimer.Tick += (_, _) =>
        {
            _autoCloseTimer.Stop();
            Close();
        };

        Opened += (_, _) => _autoCloseTimer.Start();
        Closed += (_, _) => _autoCloseTimer.Stop();
    }
}
