using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel principale della console di regia KHvision.
/// Coordina il compositor GPU Direct3D 11, il motore audio WASAPI,
/// le anteprime WriteableBitmap zero-allocation, i monitor e la telemetria in tempo reale.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IVideoSwitcherEngine _switcherEngine;
    private readonly IAudioEngine _audioEngine;
    private readonly DispatcherTimer _uiRefreshTimer;
    private readonly Stopwatch _clockWatch = Stopwatch.StartNew();

    private double _lastTickSeconds;
    private double _ftbBlinkAccumulator;
    private double _telemetryAccumulator;
    private long _lastPreviewFrameSeq;
    private long _lastProgramFrameSeq;
    private bool _suppressOutputEvent;
    private bool _suppressAudioDeviceEvents;
    private bool _disposed;

    [ObservableProperty]
    private MonitorInfo? _selectedMonitor;

    [ObservableProperty]
    private bool _isOutputLive;

    [ObservableProperty]
    private InputSource? _previewSource;

    [ObservableProperty]
    private InputSource? _programSource;

    [ObservableProperty]
    private double _transitionProgress = 1.0;

    [ObservableProperty]
    private bool _isTransitioning;

    [ObservableProperty]
    private int _fadeDurationMs = 500;

    [ObservableProperty]
    private bool _isFadeToBlack;

    [ObservableProperty]
    private bool _isFtbBlinkLit;

    [ObservableProperty]
    private long _previewFrameVersion;

    [ObservableProperty]
    private long _programFrameVersion;

    [ObservableProperty]
    private AudioMeterLevels _previewAudioLevels = AudioMeterLevels.Silent;

    [ObservableProperty]
    private AudioMeterLevels _programAudioLevels = AudioMeterLevels.Silent;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedMasterAudioDevice;

    [ObservableProperty]
    private AudioDeviceInfo? _selectedCueAudioDevice;

    [ObservableProperty]
    private bool _isTestToneEnabled;

    [ObservableProperty]
    private string _telemetryStatusText = "Engine: D3D11 Hardware | Initializing...";

    [ObservableProperty]
    private string _statusMessage = "Pronto · Compositor D3D11 (60fps) + Audio WASAPI attivi";

    [ObservableProperty]
    private string _clockText = DateTime.Now.ToString("HH:mm:ss");

    public MainWindowViewModel(
        ISourceProvider sourceProvider,
        IVideoSwitcherEngine switcherEngine,
        IAudioEngine audioEngine)
    {
        _switcherEngine = switcherEngine;
        _audioEngine = audioEngine;

        AppVersionBadge = ResolveAppVersionBadge();

        var initialSources = sourceProvider.GetInitialSources();
        foreach (var src in initialSources)
        {
            Sources.Add(new SourceTileViewModel(src, SelectPreviewSource));
        }

        // Avvio sicuro: SAFE SLATE in Program, TEST BARS in Preview
        var initialProgram = initialSources.FirstOrDefault(s => s.Kind == SourceKind.SafeSlate) ?? initialSources[0];
        var initialPreview = initialSources.FirstOrDefault(s => s.Kind == SourceKind.TestBars) ?? initialSources[0];
        _switcherEngine.Initialize(initialPreview, initialProgram);

        // Prealloca i due WriteableBitmap BGRA32 (640x360) riutilizzati per tutta la durata della sessione
        var previewPixelSize = new PixelSize(_switcherEngine.PreviewFrameWidth, _switcherEngine.PreviewFrameHeight);
        var dpi = new Vector(96, 96);
        PreviewFrameBitmap = new WriteableBitmap(previewPixelSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);
        ProgramFrameBitmap = new WriteableBitmap(previewPixelSize, dpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);

        PreviewAudioStrip = new AudioStripViewModel(AudioBusType.Preview, "PVW", "CUE", isProgramBus: false, _audioEngine);
        ProgramAudioStrip = new AudioStripViewModel(AudioBusType.Program, "PGM", "MASTER", isProgramBus: true, _audioEngine);

        // Collega la sincronizzazione 60Hz dello switcher video al motore audio WASAPI (AFV / FADE / FTB)
        _switcherEngine.SwitcherStateUpdated += OnSwitcherStateUpdated;
        _audioEngine.AudioAlert += OnAudioEngineAlert;

        // Avvia compositor GPU e motore audio WASAPI (tono 1kHz tassativamente spento all'avvio)
        _audioEngine.IsTestToneEnabled = false;
        _audioEngine.Start();
        PopulateAudioDevices(announceStatus: false);

        _switcherEngine.Start();
        SyncSwitcherState();
        UpdateTelemetryText();

        // Loop UI ~30Hz per aggiornamento anteprime GPU, VU meter reali e telemetria
        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiRefreshTimer.Tick += OnUiTimerTick;
        _uiRefreshTimer.Start();
    }

    public event Action? MonitorRefreshRequested;
    public event Action<bool, MonitorInfo?>? OutputLiveStateChanged;

    public string AppVersionBadge { get; }

    public ObservableCollection<MonitorInfo> AvailableMonitors { get; } = [];
    public ObservableCollection<SourceTileViewModel> Sources { get; } = [];

    public ObservableCollection<AudioDeviceInfo> MasterAudioDevices { get; } = [];
    public ObservableCollection<AudioDeviceInfo> CueAudioDevices { get; } = [];

    public WriteableBitmap PreviewFrameBitmap { get; }
    public WriteableBitmap ProgramFrameBitmap { get; }

    public AudioStripViewModel PreviewAudioStrip { get; }
    public AudioStripViewModel ProgramAudioStrip { get; }

    public string OutputLiveLabel => IsOutputLive ? "OUTPUT LIVE: ON" : "OUTPUT LIVE: OFF";

    public string TargetOutputResolution => SelectedMonitor is not null
        ? $"Target Output: {SelectedMonitor.ResolutionText} (Display {SelectedMonitor.Index})"
        : "Target Output: Nessun monitor";

    public string PreviewHeaderName => PreviewSource?.Name ?? "—";
    public string ProgramHeaderName => ProgramSource?.Name ?? "—";
    public string ProgramStateBadge => IsFadeToBlack ? "FTB" : "ON AIR";

    public bool IsFade300Selected => FadeDurationMs == 300;
    public bool IsFade500Selected => FadeDurationMs == 500;
    public bool IsFade1000Selected => FadeDurationMs == 1000;

    public void AttachOutputWindow(nint hwnd, int width, int height) =>
        _switcherEngine.AttachOutputWindow(hwnd, width, height);

    public void ResizeOutputWindow(int width, int height) =>
        _switcherEngine.ResizeOutputWindow(width, height);

    public void DetachOutputWindow() =>
        _switcherEngine.DetachOutputWindow();

    public void UpdateMonitors(IReadOnlyList<MonitorInfo> monitors, bool announceStatus = false)
    {
        int? previousIndex = SelectedMonitor?.Index;
        AvailableMonitors.Clear();
        foreach (var monitor in monitors)
        {
            AvailableMonitors.Add(monitor);
        }

        if (AvailableMonitors.Count == 0)
        {
            SelectedMonitor = null;
            if (IsOutputLive)
            {
                SetOutputLiveWithoutEvent(false);
            }
        }
        else
        {
            MonitorInfo? preferred = previousIndex.HasValue
                ? AvailableMonitors.FirstOrDefault(m => m.Index == previousIndex.Value)
                : AvailableMonitors.FirstOrDefault(m => !m.IsPrimary);

            SelectedMonitor = preferred ?? AvailableMonitors[0];
        }

        OnPropertyChanged(nameof(TargetOutputResolution));

        if (announceStatus)
        {
            StatusMessage = $"Monitor aggiornati: {AvailableMonitors.Count} display rilevati";
        }
    }

    public void NotifyOutputClosedByEscape()
    {
        SetOutputLiveWithoutEvent(false);
        StatusMessage = "Output LIVE interrotto tramite tasto ESC";
    }

    public void NotifyOutputClosedExternally()
    {
        if (IsOutputLive)
        {
            SetOutputLiveWithoutEvent(false);
            StatusMessage = "Output LIVE disattivato";
        }
    }

    [RelayCommand]
    private void RefreshMonitors()
    {
        MonitorRefreshRequested?.Invoke();
    }

    [RelayCommand]
    private void RefreshAudioDevices()
    {
        PopulateAudioDevices(announceStatus: true);
    }

    [RelayCommand]
    private void Cut()
    {
        _switcherEngine.Cut();
        SyncSwitcherState();
        StatusMessage = $"CUT -> {ProgramSource?.Name}";
    }

    [RelayCommand]
    private void Fade()
    {
        _switcherEngine.StartFade(FadeDurationMs);
        SyncSwitcherState();
        StatusMessage = $"FADE ({FadeDurationMs}ms) -> {ProgramSource?.Name}";
    }

    [RelayCommand]
    private void SetFadeDuration(string durationMsText)
    {
        if (int.TryParse(durationMsText, out int ms) && ms is 300 or 500 or 1000)
        {
            FadeDurationMs = ms;
            StatusMessage = $"Durata transizione FADE impostata a {ms}ms";
        }
    }

    [RelayCommand]
    private void ToggleFtb()
    {
        _switcherEngine.ToggleFadeToBlack();
        _ftbBlinkAccumulator = 0.0;
        IsFtbBlinkLit = _switcherEngine.IsFadeToBlack;
        SyncSwitcherState();
        StatusMessage = IsFadeToBlack
            ? "FTB ATTIVO — Uscita Program oscurata a nero"
            : "FTB disattivato — Program ripristinato";
    }

    [RelayCommand]
    private void AddSourcePlaceholder()
    {
        StatusMessage = "Disponibile in Fase 4 — Input Media (FFmpeg), App Capture (WGC) e Camera (HDMI/SDI)";
    }

    private void SelectPreviewSource(InputSource source)
    {
        _switcherEngine.SetPreview(source);
        SyncSwitcherState();
        StatusMessage = $"PREVIEW impostato su {source.Name}";
    }

    partial void OnSelectedMonitorChanged(MonitorInfo? value)
    {
        OnPropertyChanged(nameof(TargetOutputResolution));

        if (IsOutputLive && !_suppressOutputEvent)
        {
            OutputLiveStateChanged?.Invoke(true, value);
            if (value is not null)
            {
                StatusMessage = $"Output LIVE spostato su Display {value.Index} ({value.ResolutionText}) — ESC per chiudere";
            }
        }
    }

    partial void OnIsOutputLiveChanged(bool value)
    {
        OnPropertyChanged(nameof(OutputLiveLabel));

        if (_suppressOutputEvent)
        {
            return;
        }

        if (value && SelectedMonitor is null)
        {
            SetOutputLiveWithoutEvent(false);
            StatusMessage = "Nessun monitor disponibile per Output LIVE";
            return;
        }

        OutputLiveStateChanged?.Invoke(value, SelectedMonitor);

        StatusMessage = value && SelectedMonitor is not null
            ? $"OUTPUT LIVE ATTIVO (D3D11 SwapChain) su Display {SelectedMonitor.Index} ({SelectedMonitor.ResolutionText}) — Premi ESC per uscire"
            : "Output LIVE disattivato";
    }

    partial void OnSelectedMasterAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        if (_audioEngine.SetMasterOutputDevice(value.Id))
        {
            StatusMessage = value.IsDisabled
                ? "Audio PGM OUT (Master) disabilitato"
                : $"Audio PGM OUT (Master): {value.Name} ({value.SampleRate} Hz)";
        }
    }

    partial void OnSelectedCueAudioDeviceChanged(AudioDeviceInfo? value)
    {
        if (_suppressAudioDeviceEvents || value is null)
        {
            return;
        }

        if (_audioEngine.SetCueOutputDevice(value.Id))
        {
            StatusMessage = value.IsDisabled
                ? "Audio CUE OUT (Monitor/Cuffie) disabilitato"
                : $"Audio CUE OUT (Monitor/Cuffie): {value.Name}";
        }
    }

    partial void OnIsTestToneEnabledChanged(bool value)
    {
        _audioEngine.IsTestToneEnabled = value;
        StatusMessage = value
            ? "1kHz TONE (-20 dBFS) ATTIVO su sorgente TEST BARS"
            : "1kHz TONE disattivato";
    }

    partial void OnFadeDurationMsChanged(int value)
    {
        OnPropertyChanged(nameof(IsFade300Selected));
        OnPropertyChanged(nameof(IsFade500Selected));
        OnPropertyChanged(nameof(IsFade1000Selected));
    }

    partial void OnIsFadeToBlackChanged(bool value)
    {
        OnPropertyChanged(nameof(ProgramStateBadge));
        if (!value)
        {
            IsFtbBlinkLit = false;
        }
    }

    private void OnSwitcherStateUpdated(AudioSwitcherSyncState state)
    {
        _audioEngine.UpdateSwitcherState(in state);
    }

    private void OnAudioEngineAlert(string alertMessage)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
            {
                StatusMessage = alertMessage;
            }
        });
    }

    private void PopulateAudioDevices(bool announceStatus)
    {
        var devices = _audioEngine.RefreshDevices();

        string? activeMasterId = _audioEngine.ActiveMasterDevice?.Id;
        string activeCueId = _audioEngine.ActiveCueDevice.Id;

        _suppressAudioDeviceEvents = true;
        try
        {
            MasterAudioDevices.Clear();
            MasterAudioDevices.Add(AudioDeviceInfo.Disabled);
            foreach (var d in devices)
            {
                MasterAudioDevices.Add(d);
            }

            CueAudioDevices.Clear();
            CueAudioDevices.Add(AudioDeviceInfo.Disabled);
            foreach (var d in devices)
            {
                CueAudioDevices.Add(d);
            }

            SelectedMasterAudioDevice = !string.IsNullOrEmpty(activeMasterId)
                ? MasterAudioDevices.FirstOrDefault(d => d.Id == activeMasterId) ?? AudioDeviceInfo.Disabled
                : AudioDeviceInfo.Disabled;

            SelectedCueAudioDevice = CueAudioDevices.FirstOrDefault(d => d.Id == activeCueId)
                ?? AudioDeviceInfo.Disabled;
        }
        finally
        {
            _suppressAudioDeviceEvents = false;
        }

        if (announceStatus)
        {
            StatusMessage = $"Dispositivi audio WASAPI aggiornati: {devices.Count} output rilevati";
        }
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        double now = _clockWatch.Elapsed.TotalSeconds;
        double delta = _lastTickSeconds <= 0 ? 0.033 : Math.Clamp(now - _lastTickSeconds, 0.001, 0.1);
        _lastTickSeconds = now;

        // 1. Copia in-place (zero allocazioni) dei frame GPU PVW e PGM
        if (TryUpdateBitmap(PreviewFrameBitmap, isProgram: false, ref _lastPreviewFrameSeq))
        {
            PreviewFrameVersion = _lastPreviewFrameSeq;
        }

        if (TryUpdateBitmap(ProgramFrameBitmap, isProgram: true, ref _lastProgramFrameSeq))
        {
            ProgramFrameVersion = _lastProgramFrameSeq;
        }

        // 2. Sincronizza stato transizioni / tally dallo switcher GPU
        SyncSwitcherState();

        // 3. Legge i livelli reali dBFS e lo stato Safety Limiter dal motore WASAPI
        PreviewAudioLevels = _audioEngine.PreviewLevels;
        ProgramAudioLevels = _audioEngine.ProgramLevels;
        ProgramAudioStrip.IsLimiting = _audioEngine.Telemetry.IsLimiting;

        // 4. Lampeggio FTB 1Hz
        if (IsFadeToBlack)
        {
            _ftbBlinkAccumulator += delta;
            if (_ftbBlinkAccumulator >= 0.5)
            {
                _ftbBlinkAccumulator = 0.0;
                IsFtbBlinkLit = !IsFtbBlinkLit;
            }
        }

        // 5. Aggiorna telemetria Status Bar ogni ~500ms
        _telemetryAccumulator += delta;
        if (_telemetryAccumulator >= 0.5)
        {
            _telemetryAccumulator = 0.0;
            UpdateTelemetryText();
        }

        string clockNow = DateTime.Now.ToString("HH:mm:ss");
        if (clockNow != ClockText)
        {
            ClockText = clockNow;
        }
    }

    private unsafe bool TryUpdateBitmap(WriteableBitmap bitmap, bool isProgram, ref long lastSeq)
    {
        using var fb = bitmap.Lock();
        int byteCount = fb.RowBytes * fb.Size.Height;
        var destSpan = new Span<byte>((void*)fb.Address, byteCount);

        return isProgram
            ? _switcherEngine.TryCopyProgramFrame(destSpan, ref lastSeq, out _)
            : _switcherEngine.TryCopyPreviewFrame(destSpan, ref lastSeq, out _);
    }

    private void UpdateTelemetryText()
    {
        EngineTelemetry t = _switcherEngine.Telemetry;
        AudioEngineTelemetry a = _audioEngine.Telemetry;
        string mode = t.IsHardwareAccelerated ? "D3D11 Hardware" : "D3D11 WARP";
        string fpsText = t.Fps.ToString("0.0", CultureInfo.InvariantCulture);
        string frameMsText = t.FrameTimeMs.ToString("0.00", CultureInfo.InvariantCulture);
        string audioTag = a.IsMasterActive ? $"WASAPI {a.SampleRate / 1000.0:0.#}kHz" : "WASAPI Off";

        TelemetryStatusText =
            $"Engine: {mode} | GPU: {t.GpuAdapterName} | {t.CanvasWidth}x{t.CanvasHeight} @ {fpsText} fps | Frame: {frameMsText} ms | Drops: {t.DroppedFrames} | {audioTag}";
    }

    private void SyncSwitcherState()
    {
        var pvw = _switcherEngine.PreviewSource;
        var pgm = _switcherEngine.ProgramSource;

        bool previewChanged = PreviewSource?.Id != pvw?.Id;
        bool programChanged = ProgramSource?.Id != pgm?.Id;

        PreviewSource = pvw;
        ProgramSource = pgm;
        TransitionProgress = _switcherEngine.TransitionProgress;
        IsTransitioning = _switcherEngine.IsTransitioning;
        IsFadeToBlack = _switcherEngine.IsFadeToBlack;

        if (previewChanged)
        {
            OnPropertyChanged(nameof(PreviewHeaderName));
        }

        if (programChanged)
        {
            OnPropertyChanged(nameof(ProgramHeaderName));
        }

        if (previewChanged || programChanged)
        {
            string? pvwId = pvw?.Id;
            string? pgmId = pgm?.Id;

            foreach (var tile in Sources)
            {
                tile.IsPreview = tile.Source.Id == pvwId;
                tile.IsProgram = tile.Source.Id == pgmId;
            }
        }
    }

    private void SetOutputLiveWithoutEvent(bool value)
    {
        _suppressOutputEvent = true;
        try
        {
            IsOutputLive = value;
        }
        finally
        {
            _suppressOutputEvent = false;
        }
    }

    private static string ResolveAppVersionBadge()
    {
        var assembly = Assembly.GetExecutingAssembly();
        string? infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            return $"v{infoVersion}";
        }

        Version? fallback = assembly.GetName().Version;
        return fallback is not null
            ? $"v{fallback.Major}.{fallback.Minor}.{fallback.Build}"
            : "v0.0.0";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uiRefreshTimer.Stop();
        _uiRefreshTimer.Tick -= OnUiTimerTick;

        _switcherEngine.SwitcherStateUpdated -= OnSwitcherStateUpdated;
        _audioEngine.AudioAlert -= OnAudioEngineAlert;

        _switcherEngine.DetachOutputWindow();
        _switcherEngine.Stop();
        _switcherEngine.Dispose();

        _audioEngine.Stop();
        _audioEngine.Dispose();

        PreviewFrameBitmap.Dispose();
        ProgramFrameBitmap.Dispose();
    }
}
