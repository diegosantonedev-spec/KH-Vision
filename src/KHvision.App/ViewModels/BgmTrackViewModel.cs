using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.App.ViewModels;

/// <summary>
/// ViewModel di una singola traccia solo-audio (BGM / Cantico) nel pannello AUDIO / BGM.
/// </summary>
public sealed partial class BgmTrackViewModel : ObservableObject, IDisposable
{
    private readonly IAudioEngine _audioEngine;
    private readonly Action<BgmTrackViewModel> _onRemove;
    private bool _suppressCallbacks;
    private bool _disposed;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private bool _isFadingIn;

    [ObservableProperty]
    private bool _isFadingOut;

    [ObservableProperty]
    private bool _loop;

    [ObservableProperty]
    private bool _isCueEnabled;

    [ObservableProperty]
    private double _volumeDb;

    [ObservableProperty]
    private double _positionSeconds;

    [ObservableProperty]
    private double _durationSeconds;

    [ObservableProperty]
    private string _timecodeText = "00:00 / -00:00";

    [ObservableProperty]
    private bool _isSafeLocked;

    public BgmTrackViewModel(
        BgmTrackInfo info,
        IAudioEngine audioEngine,
        Action<BgmTrackViewModel> onRemove,
        bool isSafeLocked = false)
    {
        TrackId = info.Id;
        Name = info.Name;
        FilePath = info.FilePath;
        _audioEngine = audioEngine;
        _onRemove = onRemove;
        _isSafeLocked = isSafeLocked;

        _suppressCallbacks = true;
        try
        {
            VolumeDb = Math.Clamp(info.VolumeDb, -60.0, 6.0);
            Loop = info.Loop;
            IsCueEnabled = info.IsCueEnabled;
            DurationSeconds = Math.Max(0.1, info.Duration.TotalSeconds);
            TimecodeText = $"00:00 / -{FormatTime(info.Duration)}";
        }
        finally
        {
            _suppressCallbacks = false;
        }

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    public event Action? UserModified;

    public string TrackId { get; }
    public string Name { get; }
    public string FilePath { get; }

    public bool CanRemoveNow => !IsSafeLocked;
    public string PlayPauseLabel => IsPlaying ? "PAUSE" : "PLAY";
    public string FadeButtonLabel => (IsPlaying && !IsFadingOut) ? "FADE OUT" : "FADE IN";
    public bool IsOnAir => IsPlaying && !IsCueEnabled;
    public bool IsCuePlaying => IsPlaying && IsCueEnabled;
    public bool IsFading => IsFadingIn || IsFadingOut;

    public string StatusTag => IsFadingOut
        ? "FADE OUT"
        : (IsFadingIn
            ? "FADE IN"
            : (IsPlaying ? (IsCueEnabled ? "CUE" : "ON AIR") : "STOP"));

    public string VolumeDbLabel => VolumeDb <= -59.5
        ? "-∞ dB"
        : string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0;0.0} dB", VolumeDb);

    public void UpdateFromTransportState(BgmTrackTransportState state)
    {
        _suppressCallbacks = true;
        try
        {
            IsPlaying = state.IsPlaying;
            IsFadingIn = state.IsFadingIn;
            IsFadingOut = state.IsFadingOut;
            Loop = state.Loop;
            IsCueEnabled = state.IsCueEnabled;

            double dur = Math.Max(0.1, state.Duration.TotalSeconds);
            DurationSeconds = dur;
            PositionSeconds = Math.Clamp(state.Position.TotalSeconds, 0.0, dur);
            TimecodeText = $"{FormatTime(state.Position)} / -{FormatTime(state.Remaining)}";
        }
        finally
        {
            _suppressCallbacks = false;
        }

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    [RelayCommand]
    private void TogglePlayPause()
    {
        if (IsPlaying)
        {
            _audioEngine.BgmPause(TrackId);
        }
        else
        {
            _audioEngine.BgmPlay(TrackId);
        }
    }

    [RelayCommand]
    private void ToggleFade()
    {
        if (IsPlaying && !IsFadingOut)
        {
            _audioEngine.BgmFadeOut(TrackId, 1500);
        }
        else
        {
            _audioEngine.BgmFadeIn(TrackId, 1500);
        }
    }

    [RelayCommand]
    private void Stop()
    {
        _audioEngine.BgmStop(TrackId);
    }

    [RelayCommand]
    private void ResetVolume()
    {
        VolumeDb = 0.0;
    }

    /// <summary>
    /// Aggiorna il fader UI da una rampa BGM eseguita da Cue senza ri-notificare il motore o sporcare il progetto.
    /// </summary>
    public void ApplyVolumeDbFromCue(double volumeDb)
    {
        double clamped = Math.Clamp(volumeDb, -60.0, 6.0);
        _suppressCallbacks = true;
        try
        {
            VolumeDb = clamped;
        }
        finally
        {
            _suppressCallbacks = false;
        }

        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
    }

    [RelayCommand]
    private void Remove()
    {
        if (CanRemoveNow)
        {
            _onRemove(this);
        }
    }

    partial void OnIsPlayingChanged(bool value)
    {
        NotifyStatusComputed();
    }

    partial void OnIsFadingInChanged(bool value)
    {
        NotifyStatusComputed();
    }

    partial void OnIsFadingOutChanged(bool value)
    {
        NotifyStatusComputed();
    }

    partial void OnIsCueEnabledChanged(bool value)
    {
        NotifyStatusComputed();
        if (!_suppressCallbacks)
        {
            _audioEngine.BgmSetCue(TrackId, value);
        }
    }

    partial void OnLoopChanged(bool value)
    {
        if (!_suppressCallbacks)
        {
            _audioEngine.BgmSetLoop(TrackId, value);
            UserModified?.Invoke();
        }
    }

    partial void OnVolumeDbChanged(double value)
    {
        OnPropertyChanged(nameof(VolumeDbLabel));
        if (!_suppressCallbacks)
        {
            _audioEngine.BgmSetVolumeDb(TrackId, value);
            UserModified?.Invoke();
        }
    }

    partial void OnIsSafeLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRemoveNow));
    }

    private void NotifyStatusComputed()
    {
        OnPropertyChanged(nameof(PlayPauseLabel));
        OnPropertyChanged(nameof(FadeButtonLabel));
        OnPropertyChanged(nameof(IsOnAir));
        OnPropertyChanged(nameof(IsCuePlaying));
        OnPropertyChanged(nameof(IsFading));
        OnPropertyChanged(nameof(StatusTag));
    }

    private void OnLanguageChanged(object? sender, string languageCode)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            NotifyStatusComputed();
            OnPropertyChanged(nameof(VolumeDbLabel));
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                NotifyStatusComputed();
                OnPropertyChanged(nameof(VolumeDbLabel));
            }, DispatcherPriority.Normal);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private static string FormatTime(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero)
        {
            ts = TimeSpan.Zero;
        }

        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}
