using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del motore audio broadcast reale (WASAPI 32-bit float 48kHz stereo).
/// Privo di dipendenze NAudio o Windows API.
/// </summary>
public interface IAudioEngine : IDisposable
{
    AudioMeterLevels PreviewLevels { get; }
    AudioMeterLevels ProgramLevels { get; }
    AudioEngineTelemetry Telemetry { get; }

    /// <summary>
    /// Abilita il tono di test sinusoidale 1 kHz stereo a -20 dBFS associato a TEST BARS (default: false).
    /// </summary>
    bool IsTestToneEnabled { get; set; }

    /// <summary>
    /// Soglia corrente del Master Safety Limiter in dBFS (es. -0.5, -1.0, -2.0, -3.0).
    /// </summary>
    double LimiterCeilingDb { get; }
    void SetLimiterCeilingDb(double ceilingDb);

    AudioDeviceInfo? ActiveMasterDevice { get; }
    AudioDeviceInfo ActiveCueDevice { get; }

    /// <summary>
    /// Notifica discreta di eventi hardware audio (es. scollegamento cuffie/USB) senza bloccare il video.
    /// </summary>
    event Action<string>? AudioAlert;

    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();
    IReadOnlyList<AudioDeviceInfo> RefreshDevices();
    Task<IReadOnlyList<AudioDeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default);
    IReadOnlyList<AudioCaptureDeviceInfo> GetCachedCaptureDevices();
    IReadOnlyList<AudioCaptureDeviceInfo> GetCaptureDevices();
    Task<IReadOnlyList<AudioCaptureDeviceInfo>> GetCaptureDevicesAsync(CancellationToken ct = default);

    bool SetMasterOutputDevice(string? deviceId);
    bool SetCueOutputDevice(string? deviceId);
    Task<bool> SetMasterOutputDeviceAsync(string? deviceId, CancellationToken ct = default);
    Task<bool> SetCueOutputDeviceAsync(string? deviceId, CancellationToken ct = default);

    AudioChannelState GetChannelState(AudioBusType bus);
    void SetVolume(AudioBusType bus, double volume);
    void SetMute(AudioBusType bus, bool isMuted);
    void SetAudioFollowsVideo(AudioBusType bus, bool enabled);

    /// <summary>
    /// Registra un feed audio dinamico per una sorgente utente (es. traccia audio video FFmpeg o silenzio per immagine).
    /// </summary>
    void RegisterSourceFeed(string sourceId, IAudioSourceFeed feed);

    /// <summary>
    /// Rimuove il feed audio di una sorgente eliminata in modo thread-safe.
    /// </summary>
    void UnregisterSourceFeed(string sourceId);

    /// <summary>
    /// Imposta il guadagno/trim in dB (-24.0 .. +12.0 dB) per una singola sorgente video/camera (rampa click-free 10ms).
    /// </summary>
    void SetSourceInputGainDb(string sourceId, double gainDb);

    /// <summary>
    /// Restituisce il guadagno/trim corrente in dB per la sorgente specificata (default 0.0 dB).
    /// </summary>
    double GetSourceInputGainDb(string sourceId);

    // =========================================================================
    // BUS DEDICATO BGM / AUDIO PLAYER (MP3 / WAV / AAC / FLAC)
    // =========================================================================

    /// <summary>
    /// Se true (default), la musica di sottofondo sfuma insieme all'oscuramento FTB del bus PGM.
    /// </summary>
    bool BgmFollowsFtb { get; set; }

    bool AddBgmTrack(
        string filePath,
        out BgmTrackInfo? track,
        out string? errorMessage,
        string? customName = null,
        string? preferredId = null,
        double volumeDb = 0.0,
        bool loop = false);

    bool RemoveBgmTrack(string trackId);
    void ClearBgmTracks();
    IReadOnlyList<BgmTrackInfo> GetBgmTracks();
    BgmTrackTransportState? GetBgmTrackState(string trackId);

    void BgmPlay(string trackId);
    void BgmPause(string trackId);
    void BgmStop(string trackId);
    void BgmSeek(string trackId, TimeSpan position);
    void BgmFadeIn(string trackId, int durationMs = 1500);
    void BgmFadeOut(string trackId, int durationMs = 1500);
    void BgmSetLoop(string trackId, bool loop);
    void BgmSetVolumeDb(string trackId, double volumeDb);
    void BgmSetCue(string trackId, bool enabled);

    /// <summary>
    /// Converte posizione fader normalizzata [0.0..1.0] in guadagno dB secondo la curva logaritmica broadcast.
    /// </summary>
    double NormalizedToGainDb(double normalized);

    /// <summary>
    /// Riceve lo stato corrente dello switcher video per sincronizzare AFV, crossfade FADE e oscuramento FTB.
    /// </summary>
    void UpdateSwitcherState(in AudioSwitcherSyncState state);

    void Start();
    void Stop();
}
