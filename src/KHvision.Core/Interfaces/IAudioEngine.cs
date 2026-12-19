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
    IReadOnlyList<AudioCaptureDeviceInfo> GetCaptureDevices();

    bool SetMasterOutputDevice(string? deviceId);
    bool SetCueOutputDevice(string? deviceId);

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
