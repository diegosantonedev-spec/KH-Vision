using KHvision.Core.Enums;
using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto del motore audio broadcast (mock dBFS in Fase 1, WASAPI in Fase 3).
/// </summary>
public interface IAudioEngine
{
    AudioMeterLevels PreviewLevels { get; }
    AudioMeterLevels ProgramLevels { get; }

    AudioChannelState GetChannelState(AudioBusType bus);
    void SetVolume(AudioBusType bus, double volume);
    void SetMute(AudioBusType bus, bool isMuted);
    void SetAudioFollowsVideo(AudioBusType bus, bool enabled);

    void Tick(
        InputSource? previewSource,
        InputSource? programSource,
        double fadeToBlackAmount,
        double deltaSeconds);
}
