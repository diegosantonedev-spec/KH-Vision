using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra leggera Broadcast Dark Matte per visualizzare metriche di stabilità (RAM, Handle, Texture D3D11, Log).
/// </summary>
public partial class DiagnosticsWindow : Window
{
    private readonly Func<DiagnosticsSnapshot>? _snapshotProvider;
    private readonly Func<string>? _engineSummaryProvider;
    private readonly string _logDirectory;
    private readonly DispatcherTimer _refreshTimer;

    public DiagnosticsWindow()
        : this(null, null, string.Empty)
    {
    }

    public DiagnosticsWindow(
        Func<DiagnosticsSnapshot>? snapshotProvider,
        Func<string>? engineSummaryProvider,
        string logDirectory)
    {
        InitializeComponent();
        _snapshotProvider = snapshotProvider;
        _engineSummaryProvider = engineSummaryProvider;
        _logDirectory = logDirectory;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.5)
        };
        _refreshTimer.Tick += (_, _) => RefreshMetrics();

        Opened += (_, _) =>
        {
            RefreshMetrics();
            _refreshTimer.Start();
        };

        Closed += (_, _) => _refreshTimer.Stop();
    }

    private void RefreshMetrics()
    {
        if (_snapshotProvider is null)
        {
            return;
        }

        if (_engineSummaryProvider is not null)
        {
            EngineSummaryText.Text = _engineSummaryProvider();
        }

        DiagnosticsSnapshot snap = _snapshotProvider();
        UptimeText.Text = $"{(int)snap.Uptime.TotalHours:D2}:{snap.Uptime.Minutes:D2}:{snap.Uptime.Seconds:D2}";
        WorkingSetText.Text = $"{snap.WorkingSetMb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        ManagedMemText.Text = $"{snap.ManagedMemoryMb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        HandlesText.Text = snap.ProcessHandleCount.ToString(CultureInfo.InvariantCulture);
        TexturesText.Text = snap.ActiveD3DTextures.ToString(CultureInfo.InvariantCulture);
        DropsText.Text = snap.DroppedFrames.ToString(CultureInfo.InvariantCulture);
        LogPathTextBox.Text = string.IsNullOrWhiteSpace(snap.LogFilePath) ? _logDirectory : snap.LogFilePath;
    }

    private void OnOpenLogsFolderClick(object? sender, RoutedEventArgs e)
    {
        string targetDir = _logDirectory;
        if (string.IsNullOrWhiteSpace(targetDir) && !string.IsNullOrWhiteSpace(LogPathTextBox.Text))
        {
            targetDir = Path.GetDirectoryName(LogPathTextBox.Text) ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(targetDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{targetDir}\"")
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignora errori shell esterni
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Close();
    }
}
