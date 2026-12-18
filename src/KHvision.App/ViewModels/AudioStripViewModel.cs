using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;

namespace KHvision.App.ViewModels;

/// <summary>
/// Strip verticale del Mixer Audio (PVW Cue o PGM Master) collegato alla curva logaritmica broadcast WASAPI.
/// </summary>
public sealed partial class AudioStripViewModel : ObservableObject
{
    private readonly IAudioEngine _audioEngine;
    private bool _suppressModifiedEvent;

    [ObservableProperty]
    private double _volumePercent;

    [ObservableProperty]
    private bool _isMuted;

    [ObservableProperty]
    private bool _audioFollowsVideo;

    [ObservableProperty]
    private bool _isLimiting;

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

    public event Action? UserModified;

    public AudioBusType Bus { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public bool IsProgramBus { get; }

    public string VolumeDbText
    {
        get
        {
            if (IsMuted)
            {
                return "-∞ dB";
            }

            double db = _audioEngine.NormalizedToGainDb(VolumePercent / 100.0);
            if (double.IsNegativeInfinity(db))
            {
                return "-∞ dB";
            }

            string sign = db > 0.05 ? "+" : string.Empty;
            return $"{sign}{db.ToString("0.0", CultureInfo.InvariantCulture)} dB";
        }
    }

    public void ApplyState(double volumeNormalized, bool isMuted, bool audioFollowsVideo)
    {
        _suppressModifiedEvent = true;
        try
        {
            VolumePercent = Math.Round(Math.Clamp(volumeNormalized, 0.0, 1.0) * 100.0);
            IsMuted = isMuted;
            AudioFollowsVideo = audioFollowsVideo;
        }
        finally
        {
            _suppressModifiedEvent = false;
        }
    }

    partial void OnVolumePercentChanged(double value)
    {
        _audioEngine.SetVolume(Bus, Math.Clamp(value / 100.0, 0.0, 1.0));
        OnPropertyChanged(nameof(VolumeDbText));
        if (!_suppressModifiedEvent)
        {
            UserModified?.Invoke();
        }
    }

    partial void OnIsMutedChanged(bool value)
    {
        _audioEngine.SetMute(Bus, value);
        OnPropertyChanged(nameof(VolumeDbText));
        if (!_suppressModifiedEvent)
        {
            UserModified?.Invoke();
        }
    }

    partial void OnAudioFollowsVideoChanged(bool value)
    {
        _audioEngine.SetAudioFollowsVideo(Bus, value);
        if (!_suppressModifiedEvent)
        {
            UserModified?.Invoke();
        }
    }
}
