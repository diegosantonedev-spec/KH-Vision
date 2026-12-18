using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Engine.Audio;

namespace KHvision.App.ViewModels;

/// <summary>
/// Strip verticale del Mixer Audio Essenziale (PVW Cue o PGM Master).
/// </summary>
public sealed partial class AudioStripViewModel : ObservableObject
{
    private readonly IAudioEngine _audioEngine;

    [ObservableProperty]
    private double _volumePercent;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private bool _audioFollowsVideo;

    public AudioStripViewModel(
        AudioBusType bus,
        string title,
        string subtitle,
        bool isProgramBus,
        IAudioEngine audioEngine)
    {
        Bus = bus;
        Title = title;
        Subtitle = subtitle;
        IsProgramBus = isProgramBus;
        _audioEngine = audioEngine;

        var initial = _audioEngine.GetChannelState(bus);
        _volumePercent = Math.Round(initial.Volume * 100.0);
        _isMuted = initial.IsMuted;
        _audioFollowsVideo = initial.AudioFollowsVideo;
    }

    public AudioBusType Bus { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool IsProgramBus { get; }

    public string VolumeDbText
    {
        get
        {
            if (IsMuted || VolumePercent <= 0.5)
            {
                return "-∞ dB";
            }

            double db = MockAudioEngine.LinearToBroadcastDb(VolumePercent / 100.0);
            string sign = db > 0.05 ? "+" : string.Empty;
            return $"{sign}{db.ToString("0.0", CultureInfo.InvariantCulture)} dB";
        }
    }

    partial void OnVolumePercentChanged(double value)
    {
        _audioEngine.SetVolume(Bus, Math.Clamp(value / 100.0, 0.0, 1.0));
        OnPropertyChanged(nameof(VolumeDbText));
    }

    partial void OnIsMutedChanged(bool value)
    {
        _audioEngine.SetMute(Bus, value);
        OnPropertyChanged(nameof(VolumeDbText));
    }

    partial void OnAudioFollowsVideoChanged(bool value)
    {
        _audioEngine.SetAudioFollowsVideo(Bus, value);
    }
}
