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

    void Initialize(InputSource initialPreview, InputSource initialProgram);
    void Start();
    void Stop();

    void SetPreview(InputSource source);
    void Cut();
    void StartFade(int durationMs);
    void ToggleFadeToBlack(int durationMs = 350);

    // Gestione sorgenti dinamiche a runtime
    IReadOnlyList<WindowCaptureTarget> GetCapturableWindows();
    Task<IReadOnlyList<CameraDeviceInfo>> GetCameraDevicesAsync(CancellationToken ct = default);
    SourceOperationResult AddImageSource(string filePath, int slotNumber);
    SourceOperationResult AddVideoSource(string filePath, int slotNumber);
    SourceOperationResult AddWindowCaptureSource(WindowCaptureTarget target, int slotNumber, bool captureCursor = false);
    Task<SourceOperationResult> AddCameraSourceAsync(
        CameraDeviceInfo device,
        int slotNumber,
        CameraFormatOption? format = null,
        string? audioCaptureDeviceId = null,
        bool flipHorizontal = false);
    void SetWindowCaptureCursor(string sourceId, bool captureCursor);
    bool GetWindowCaptureCursor(string sourceId);
    void SetCameraFlipHorizontal(string sourceId, bool flipHorizontal);
    bool GetCameraFlipHorizontal(string sourceId);
    string? GetCameraActualResolutionLabel(string sourceId);
    Task<SourceOperationResult> ReconnectCameraSourceAsync(string sourceId);
    bool IsSourceSignalLost(string sourceId);
    bool RemoveSource(string sourceId);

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
