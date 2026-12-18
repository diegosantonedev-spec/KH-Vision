using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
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
/// Coordina il compositor GPU Direct3D 11, le anteprime WriteableBitmap zero-allocation,
/// il mixer audio, la selezione monitor e la telemetria in tempo reale.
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
    private string _telemetryStatusText = "Engine: D3D11 Hardware | Initializing...";

    [ObservableProperty]
    private string _statusMessage = "Pronto · Compositor GPU Direct3D 11 attivo (60fps)";

    [ObservableProperty]
    private string _clockText = DateTime.Now.ToString("HH:mm:ss");

    public MainWindowViewModel(
        ISourceProvider sourceProvider,
        IVideoSwitcherEngine switcherEngine,
        IAudioEngine audioEngine)
    {
        _switcherEngine = switcherEngine;
        _audioEngine = audioEngine;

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

        // Avvia il thread compositor GPU a 60fps
        _switcherEngine.Start();
        SyncSwitcherState();
        UpdateTelemetryText();

        // Loop UI ~30Hz per aggiornamento anteprime GPU, VU meter e telemetria senza saturare il UI thread
        _uiRefreshTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _uiRefreshTimer.Tick += OnUiTimerTick;
        _uiRefreshTimer.Start();
    }

    public event Action? MonitorRefreshRequested;
    public event Action<bool, MonitorInfo?>? OutputLiveStateChanged;

    public ObservableCollection<MonitorInfo> AvailableMonitors { get; } = [];
    public ObservableCollection<SourceTileViewModel> Sources { get; } = [];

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

    public void AttachOutputWindow(nint hwnd, int width, int height)
    {
        _switcherEngine.AttachOutputWindow(hwnd, width, height);
    }

    public void ResizeOutputWindow(int width, int height)
    {
        _switcherEngine.ResizeOutputWindow(width, height);
    }

    public void DetachOutputWindow()
    {
        _switcherEngine.DetachOutputWindow();
    }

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

        // 3. Aggiorna VU meter audio (mock in attesa di WASAPI Fase 3)
        _audioEngine.Tick(
            _switcherEngine.PreviewSource,
            _switcherEngine.ProgramSource,
            _switcherEngine.FadeToBlackAmount,
            delta);

        PreviewAudioLevels = _audioEngine.PreviewLevels;
        ProgramAudioLevels = _audioEngine.ProgramLevels;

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
        string mode = t.IsHardwareAccelerated ? "D3D11 Hardware" : "D3D11 WARP";
        string fpsText = t.Fps.ToString("0.0", CultureInfo.InvariantCulture);
        string frameMsText = t.FrameTimeMs.ToString("0.00", CultureInfo.InvariantCulture);

        TelemetryStatusText =
            $"Engine: {mode} | GPU: {t.GpuAdapterName} | {t.CanvasWidth}x{t.CanvasHeight} @ {fpsText} fps | Frame: {frameMsText} ms | Drops: {t.DroppedFrames}";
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _uiRefreshTimer.Stop();
        _uiRefreshTimer.Tick -= OnUiTimerTick;

        _switcherEngine.DetachOutputWindow();
        _switcherEngine.Stop();
        _switcherEngine.Dispose();

        PreviewFrameBitmap.Dispose();
        ProgramFrameBitmap.Dispose();
    }
}
