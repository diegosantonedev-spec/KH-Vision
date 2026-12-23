using KHvision.Core.Captions;
using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del motore di commutazione e compositing video GPU (Preview / Program + Output Live + Media).
/// Privo di qualsiasi dipendenza da framework UI o librerie grafiche OS-specifiche.
/// </summary>
public interface IVideoSwitcherEngine : IDisposable
{
    InputSource? PreviewSource { get; }
    InputSource? ProgramSource { get; }
    InputSource? OutgoingProgramSource { get; }

    /// <summary>
    /// Avanzamento della transizione attiva (0.0 .. 1.0). Vale 1.0 a riposo.
    /// </summary>
    double TransitionProgress { get; }

    bool IsTransitioning { get; }
    bool IsFadeToBlack { get; }

    /// <summary>
    /// Opacità corrente dell'oscuramento Fade to Black (0.0 = visibile, 1.0 = nero pieno).
    /// </summary>
    double FadeToBlackAmount { get; }

    int PreviewFrameWidth { get; }
    int PreviewFrameHeight { get; }
    int TargetFps { get; }

    EngineTelemetry Telemetry { get; }
    string EngineStatusText { get; }

    /// <summary>
    /// Notifica ad ogni frame (60Hz) lo stato dello switcher video per sincronizzare il motore audio (AFV/FADE/FTB).
    /// </summary>
    event Action<AudioSwitcherSyncState>? SwitcherStateUpdated;

    /// <summary>
    /// Notifica esplicita di eventuali errori del decoder media (zero errori silenziosi).
    /// </summary>
    event Action<string>? MediaAlert;

    /// <summary>
    /// Notifica quando una sorgente live (es. finestra WGC) si chiude o perde il segnale.
    /// Parametri: (sourceId, messaggio descrittivo).
    /// </summary>
    event Action<string, string>? SourceSignalLost;

    /// <summary>
    /// Notifica un errore DXGI/SwapChain sull'uscita fullscreen (es. monitor HDMI scollegato o device reset).
    /// </summary>
    event Action<string>? OutputFaulted;

    /// <summary>
    /// Notifica discreta quando il layer PiP/LIS viene disattivato automaticamente in sicurezza
    /// (es. sorgente rimossa o segnale perso) o non può andare ON AIR.
    /// </summary>
    event Action<string>? PipAlert;

    /// <summary>
    /// Notifica dal thread compositor quando un nuovo frame PVW 640x360 è disponibile nel buffer CPU.
    /// </summary>
    event Action<PreviewFrameData>? PreviewFrameReady;

    /// <summary>
    /// Notifica dal thread compositor quando un nuovo frame PGM 640x360 è disponibile nel buffer CPU.
    /// </summary>
    event Action<PreviewFrameData>? ProgramFrameReady;

    void Initialize(InputSource initialPreview, InputSource initialProgram);
    void Start();
    void Stop();
    void SetTargetFps(int fps);

    void SetPreview(InputSource source);
    void Cut();
    void StartFade(int durationMs);
    void ToggleFadeToBlack(int durationMs = 350);

    // Downstream Keyer (DSK) indipendente in GPU sopra PGM/PiP e sotto FTB
    DskState CurrentDskState { get; }
    void UpdateDskState(DskState state);
    void ToggleDskOnAir(int? durationMs = null);
    void SetDskFadeDuration(int durationMs);
    bool SetDskLogoImage(string? imagePath, out string? errorMessage);
    void UpdateKhTimerOverlayState(KhTimerState timerState);

    // Picture-in-Picture (PiP / LIS) hardware in GPU sopra PGM e sotto DSK/FTB
    PipRuntimeState CurrentPipState { get; }
    void UpdatePipConfig(PipConfig config);
    void TogglePipOnAir();
    void SetPipOnAir(bool onAir);

    // Offline Live Captions layer dedicato in GPU sopra DSK/PiP e sotto FTB (non bloccante)
    void SetCaptionOverlay(CaptionDisplayState state, CaptionsSettings settings);

    // Gestione sorgenti dinamiche a runtime
    IReadOnlyList<WindowCaptureTarget> GetCapturableWindows();
    Task<IReadOnlyList<CameraDeviceInfo>> GetCameraDevicesAsync(CancellationToken ct = default);
    SourceOperationResult AddImageSource(
        string filePath,
        int slotNumber,
        string? customName = null,
        string? preferredSourceId = null);
    SourceOperationResult AddVideoSource(
        string filePath,
        int slotNumber,
        bool autoStartOnLive = true,
        MediaEndAction endAction = MediaEndAction.HoldLastFrame,
        string? customName = null,
        string? preferredSourceId = null);
    SourceOperationResult AddWindowCaptureSource(
        WindowCaptureTarget target,
        int slotNumber,
        bool captureCursor = false,
        string? customName = null,
        string? preferredSourceId = null);
    SourceOperationResult AddOfflineWindowCapturePlaceholder(
        string processName,
        string windowTitle,
        int slotNumber,
        bool captureCursor = false,
        string? customName = null,
        string? preferredSourceId = null);
    Task<SourceOperationResult> AddCameraSourceAsync(
        CameraDeviceInfo device,
        int slotNumber,
        CameraFormatOption? format = null,
        string? audioCaptureDeviceId = null,
        bool flipHorizontal = false,
        string? customName = null,
        string? preferredSourceId = null);
    SourceOperationResult AddOfflineCameraPlaceholder(
        string deviceId,
        string displayName,
        int slotNumber,
        string? preferredFormatId = null,
        string? audioCaptureDeviceId = null,
        bool flipHorizontal = false,
        string? customName = null,
        string? preferredSourceId = null);
    void SetWindowCaptureCursor(string sourceId, bool captureCursor);
    bool GetWindowCaptureCursor(string sourceId);
    void SetCameraFlipHorizontal(string sourceId, bool flipHorizontal);
    bool GetCameraFlipHorizontal(string sourceId);
    string? GetCameraActualResolutionLabel(string sourceId);
    Task<SourceOperationResult> ReconnectCameraSourceAsync(string sourceId);
    Task<SourceOperationResult> ReconnectWindowCaptureSourceAsync(string sourceId);
    bool IsSourceSignalLost(string sourceId);
    bool RenameSource(string sourceId, string newName);
    void UpdateSourceSlotNumber(string sourceId, int slotNumber);
    void SetSourceInputGainDb(string sourceId, double gainDb);
    bool RemoveSource(string sourceId);

    /// <summary>
    /// Riporta PVW e PGM su SAFE SLATE e rilascia immediatamente tutte le sorgenti utente (texture D3D11, FFmpeg, WGC, Camera, Audio).
    /// </summary>
    void ClearUserSources();

    /// <summary>
    /// Restituisce metriche leggere di stabilità (RAM, handle OS, texture D3D11, frame drop, log).
    /// </summary>
    DiagnosticsSnapshot GetDiagnosticsSnapshot();

    /// <summary>
    /// Recupera la miniatura BGRA32 (320x180) generata per una sorgente utente.
    /// </summary>
    bool TryGetSourceThumbnail(string sourceId, out byte[] bgraPixels, out int width, out int height);

    /// <summary>
    /// Restituisce la versione corrente della miniatura (incrementa su cattura iniziale/resize WGC).
    /// </summary>
    long GetSourceThumbnailVersion(string sourceId);

    // Controlli trasporto Media (solo sorgenti Video)
    void MediaPlay(string sourceId);
    void MediaPause(string sourceId);
    void MediaStopAndReset(string sourceId);
    void MediaSeek(string sourceId, TimeSpan position);
    void MediaSetAutoStart(string sourceId, bool enabled);
    void MediaSetEndAction(string sourceId, MediaEndAction action);
    MediaTransportState? GetMediaTransportState(string sourceId);

    /// <summary>
    /// Collega l'handle Win32 (HWND) dedicato all'uscita fullscreen SwapChain zero-copy.
    /// </summary>
    void AttachOutputWindow(nint hwnd, int width, int height);

    /// <summary>
    /// Ridimensiona la SwapChain dell'uscita fullscreen in seguito a cambio risoluzione o monitor.
    /// </summary>
    void ResizeOutputWindow(int width, int height);

    /// <summary>
    /// Scollega e rilascia in modo deterministico tutte le risorse GPU legate alla OutputWindow.
    /// </summary>
    void DetachOutputWindow();

    /// <summary>
    /// Copia il frame di anteprima PVW in un buffer BGRA32 preallocato dalla UI senza allocazioni.
    /// </summary>
    bool TryCopyPreviewFrame(Span<byte> destinationBgra, ref long lastSequence, out PreviewFrameData frameInfo);

    /// <summary>
    /// Copia il frame di anteprima PGM in un buffer BGRA32 preallocato dalla UI senza allocazioni.
    /// </summary>
    bool TryCopyProgramFrame(Span<byte> destinationBgra, ref long lastSequence, out PreviewFrameData frameInfo);
}
