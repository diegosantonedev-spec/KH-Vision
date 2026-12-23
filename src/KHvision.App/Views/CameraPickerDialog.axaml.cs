using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.Views;

/// <summary>
/// Risultato confermato dal dialogo di selezione telecamera / capture card HDMI.
/// </summary>
public sealed record CameraPickerResult(
    CameraDeviceInfo Device,
    CameraFormatOption? SelectedFormat,
    string? AudioCaptureDeviceId,
    bool FlipHorizontal);

/// <summary>
/// Dialogo modale compatto in stile Broadcast Dark Matte per aggiungere una telecamera USB o capture card HDMI.
/// </summary>
public partial class CameraPickerDialog : Window
{
    private static readonly CameraFormatOption AutoFormatPlaceholder =
        new("__auto__", 0, 0, 0, "AUTO");

    private readonly Func<CancellationToken, Task<IReadOnlyList<CameraDeviceInfo>>> _enumerateCameras;
    private readonly Func<CancellationToken, Task<IReadOnlyList<AudioCaptureDeviceInfo>>> _enumerateAudioInputs;
    private CancellationTokenSource? _loadCts;

    public CameraPickerDialog()
        : this(
            _ => Task.FromResult<IReadOnlyList<CameraDeviceInfo>>([]),
            _ => Task.FromResult<IReadOnlyList<AudioCaptureDeviceInfo>>([AudioCaptureDeviceInfo.None]))
    {
    }

    public CameraPickerDialog(
        Func<CancellationToken, Task<IReadOnlyList<CameraDeviceInfo>>> enumerateCameras,
        Func<CancellationToken, Task<IReadOnlyList<AudioCaptureDeviceInfo>>> enumerateAudioInputs)
    {
        _enumerateCameras = enumerateCameras;
        _enumerateAudioInputs = enumerateAudioInputs;
        InitializeComponent();

        Opened += async (_, _) => await RefreshDevicesAsync();
        Closed += (_, _) => CancelPendingLoad();
    }

    private async Task RefreshDevicesAsync()
    {
        CancelPendingLoad();
        _loadCts = new CancellationTokenSource();
        CancellationToken ct = _loadCts.Token;

        RefreshButton.IsEnabled = false;
        ConfirmButton.IsEnabled = false;
        EmptyStateText.IsVisible = false;
        EmptyStateText.Text = LocalizationService.Instance.Get("Camera_EmptyState");
        DeviceCountText.Text = LocalizationService.Instance.Get("Camera_Searching");

        string? previousDeviceId = (CamerasListBox.SelectedItem as CameraDeviceInfo)?.DeviceId;
        string? prevAudioId = (AudioDeviceComboBox.SelectedItem as AudioCaptureDeviceInfo)?.Id;

        if (AudioDeviceComboBox.ItemsSource is null)
        {
            AudioDeviceComboBox.ItemsSource = new[] { AudioCaptureDeviceInfo.None };
            AudioDeviceComboBox.SelectedIndex = 0;
        }

        try
        {
            // Enumera telecamere e ingressi audio WASAPI in parallelo fuori dal thread UI
            Task<IReadOnlyList<CameraDeviceInfo>> camerasTask = _enumerateCameras(ct);
            Task<IReadOnlyList<AudioCaptureDeviceInfo>> audioTask = _enumerateAudioInputs(ct);

            await Task.WhenAll(camerasTask, audioTask);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            IReadOnlyList<AudioCaptureDeviceInfo> audioDevices = audioTask.Result;
            if (audioDevices.Count == 0)
            {
                audioDevices = [AudioCaptureDeviceInfo.None];
            }

            AudioDeviceComboBox.ItemsSource = audioDevices;
            AudioDeviceComboBox.SelectedItem = !string.IsNullOrEmpty(prevAudioId)
                ? audioDevices.FirstOrDefault(a => a.Id == prevAudioId) ?? audioDevices[0]
                : audioDevices[0];

            IReadOnlyList<CameraDeviceInfo> cameras = camerasTask.Result;

            CamerasListBox.ItemsSource = cameras;
            EmptyStateText.IsVisible = cameras.Count == 0;
            DeviceCountText.Text = cameras.Count == 1
                ? LocalizationService.Instance.Get("Camera_DeviceCountSingle")
                : LocalizationService.Instance.Format("Camera_DeviceCountMultiple", cameras.Count);

            if (cameras.Count > 0)
            {
                CameraDeviceInfo? preferred = !string.IsNullOrEmpty(previousDeviceId)
                    ? cameras.FirstOrDefault(c => c.DeviceId == previousDeviceId)
                    : null;
                CamerasListBox.SelectedItem = preferred ?? cameras[0];
            }
            else
            {
                CamerasListBox.SelectedItem = null;
                PopulateFormats(null);
            }
        }
        catch (OperationCanceledException)
        {
            // Dialogo chiuso o nuova scansione avviata
        }
        catch (Exception ex)
        {
            CamerasListBox.ItemsSource = Array.Empty<CameraDeviceInfo>();
            EmptyStateText.Text = LocalizationService.Instance.Format("Camera_ScanError", ex.Message);
            EmptyStateText.IsVisible = true;
            DeviceCountText.Text = LocalizationService.Instance.Get("Common_Error");
            PopulateFormats(null);
        }
        finally
        {
            RefreshButton.IsEnabled = true;
            UpdateConfirmState();
        }
    }

    private void PopulateFormats(CameraDeviceInfo? camera)
    {
        if (camera is null || camera.SupportedFormats.Count == 0)
        {
            FormatComboBox.ItemsSource = new[]
            {
                AutoFormatPlaceholder with { Subtype = LocalizationService.Instance.Get("Camera_FormatAuto") }
            };
            FormatComboBox.SelectedIndex = 0;
            FormatComboBox.IsEnabled = false;
            return;
        }

        FormatComboBox.ItemsSource = camera.SupportedFormats;
        FormatComboBox.SelectedItem = camera.RecommendedFormat ?? camera.SupportedFormats[0];
        FormatComboBox.IsEnabled = true;
    }

    private void UpdateConfirmState()
    {
        ConfirmButton.IsEnabled = CamerasListBox.SelectedItem is CameraDeviceInfo;
    }

    private void ConfirmSelection()
    {
        if (CamerasListBox.SelectedItem is not CameraDeviceInfo selectedCamera)
        {
            return;
        }

        CameraFormatOption? selectedFormat = FormatComboBox.SelectedItem as CameraFormatOption;
        if (selectedFormat is not null && selectedFormat.FormatId == AutoFormatPlaceholder.FormatId)
        {
            selectedFormat = null;
        }

        var selectedAudio = AudioDeviceComboBox.SelectedItem as AudioCaptureDeviceInfo;
        string? audioId = selectedAudio is not null && !selectedAudio.IsNone ? selectedAudio.Id : null;
        bool flipH = FlipHorizontalCheckBox.IsChecked == true;

        Close(new CameraPickerResult(selectedCamera, selectedFormat, audioId, flipH));
    }

    private void CancelPendingLoad()
    {
        if (_loadCts is not null)
        {
            _loadCts.Cancel();
            _loadCts.Dispose();
            _loadCts = null;
        }
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private void OnCameraSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        PopulateFormats(CamerasListBox.SelectedItem as CameraDeviceInfo);
        UpdateConfirmState();
    }

    private void OnCameraDoubleTapped(object? sender, TappedEventArgs e) => ConfirmSelection();

    private void OnConfirmClick(object? sender, RoutedEventArgs e) => ConfirmSelection();

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(null);
}
