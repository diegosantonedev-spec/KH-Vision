using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using KHvision.App.ViewModels;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Finestra principale di regia KHvision.
/// Gestisce l'interazione con i monitor fisici (Screens.All), il ciclo di vita di OutputWindow,
/// i file picker nativi (StorageProvider) e l'interazione dello slider Media Seek.
/// </summary>
public partial class MainWindow : Window
{
    private static readonly FilePickerFileType ImageFileFilter = new("Immagini (PNG, JPG, BMP)")
    {
        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.bmp"]
    };

    private static readonly FilePickerFileType VideoFileFilter = new("Video / Media (MP4, MOV, MKV, WEBM)")
    {
        Patterns = ["*.mp4", "*.mov", "*.mkv", "*.webm", "*.m4v", "*.avi"]
    };

    private OutputWindow? _outputWindow;
    private MainWindowViewModel? _boundViewModel;

    public MainWindow()
    {
        InitializeComponent();
        Opened += OnMainWindowOpened;
        Closed += OnMainWindowClosed;

        MediaSeekSlider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel);
        MediaSeekSlider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel);
        MediaSeekSlider.PointerCaptureLost += OnSeekPointerCaptureLost;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested -= OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged -= OnOutputLiveStateChanged;
            _boundViewModel.AddImageFileRequested -= OnAddImageFileRequested;
            _boundViewModel.AddVideoFileRequested -= OnAddVideoFileRequested;
            _boundViewModel.AddWindowCaptureRequested -= OnAddWindowCaptureRequested;
            _boundViewModel.AddCameraRequested -= OnAddCameraRequested;
        }

        _boundViewModel = DataContext as MainWindowViewModel;

        if (_boundViewModel is not null)
        {
            _boundViewModel.MonitorRefreshRequested += OnMonitorRefreshRequested;
            _boundViewModel.OutputLiveStateChanged += OnOutputLiveStateChanged;
            _boundViewModel.AddImageFileRequested += OnAddImageFileRequested;
            _boundViewModel.AddVideoFileRequested += OnAddVideoFileRequested;
            _boundViewModel.AddWindowCaptureRequested += OnAddWindowCaptureRequested;
            _boundViewModel.AddCameraRequested += OnAddCameraRequested;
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

    private async void OnAddImageFileRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Seleziona immagine (PNG / JPG / BMP)",
            AllowMultiple = false,
            FileTypeFilter = [ImageFileFilter]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _boundViewModel.ImportImageFromFile(path);
        }
    }

    private async void OnAddVideoFileRequested()
    {
        if (_boundViewModel is null || StorageProvider is null)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Seleziona video (MP4 / MOV / MKV / WEBM)",
            AllowMultiple = false,
            FileTypeFilter = [VideoFileFilter]
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            _boundViewModel.ImportVideoFromFile(path);
        }
    }

    private async void OnAddWindowCaptureRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new WindowPickerDialog(_boundViewModel.GetCapturableWindows);
        WindowPickerResult? result = await dialog.ShowDialog<WindowPickerResult?>(this);
        if (result is not null)
        {
            _boundViewModel.ImportWindowCapture(result.Target, result.CaptureCursor);
        }
    }

    private async void OnAddCameraRequested()
    {
        if (_boundViewModel is null)
        {
            return;
        }

        var dialog = new CameraPickerDialog(
            _boundViewModel.GetCameraDevicesAsync,
            _boundViewModel.GetAudioCaptureDevices);

        CameraPickerResult? result = await dialog.ShowDialog<CameraPickerResult?>(this);
        if (result is not null)
        {
            await _boundViewModel.ImportCameraAsync(
                result.Device,
                result.SelectedFormat,
                result.AudioCaptureDeviceId,
                result.FlipHorizontal);
        }
    }

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _boundViewModel?.BeginMediaSeek();
    }

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _boundViewModel?.CommitMediaSeek(MediaSeekSlider.Value);
    }

    private void OnSeekPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        _boundViewModel?.CommitMediaSeek(MediaSeekSlider.Value);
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
