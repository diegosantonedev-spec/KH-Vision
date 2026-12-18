using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.Engine.Audio;

/// <summary>
/// Generatore di telemetria audio dBFS simulata per Fase 1.
/// Espone livelli stereo (L/R) e Peak Hold strutturati per la sostituzione diretta con WASAPI in Fase 3.
/// </summary>
public sealed class MockAudioEngine : IAudioEngine
{
    private const double PeakDecayDbPerSecond = 14.0;
    private const double PeakHoldSeconds = 0.65;

    private AudioChannelState _previewChannel = new()
    {
        Bus = AudioBusType.Preview,
        Volume = 0.80,
        IsMuted = false,
        AudioFollowsVideo = true
    };

    private AudioChannelState _programChannel = new()
    {
        Bus = AudioBusType.Program,
        Volume = 0.85,
        IsMuted = false,
        AudioFollowsVideo = true
    };

    private double _elapsedSeconds;

    private double _pvwLeftPeak = AudioMeterLevels.MinDb;
    private double _pvwRightPeak = AudioMeterLevels.MinDb;
    private double _pvwLeftHold;
    private double _pvwRightHold;

    private double _pgmLeftPeak = AudioMeterLevels.MinDb;
    private double _pgmRightPeak = AudioMeterLevels.MinDb;
    private double _pgmLeftHold;
    private double _pgmRightHold;

    public AudioMeterLevels PreviewLevels { get; private set; } = AudioMeterLevels.Silent;
    public AudioMeterLevels ProgramLevels { get; private set; } = AudioMeterLevels.Silent;

    public AudioChannelState GetChannelState(AudioBusType bus) =>
        bus == AudioBusType.Preview ? _previewChannel : _programChannel;

    public void SetVolume(AudioBusType bus, double volume)
    {
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        if (bus == AudioBusType.Preview)
        {
            _previewChannel = _previewChannel with { Volume = clamped };
        }
        else
        {
            _programChannel = _programChannel with { Volume = clamped };
        }
    }

    public void SetMute(AudioBusType bus, bool isMuted)
    {
        if (bus == AudioBusType.Preview)
        {
            _previewChannel = _previewChannel with { IsMuted = isMuted };
        }
        else
        {
            _programChannel = _programChannel with { IsMuted = isMuted };
        }
    }

    public void SetAudioFollowsVideo(AudioBusType bus, bool enabled)
    {
        if (bus == AudioBusType.Preview)
        {
            _previewChannel = _previewChannel with { AudioFollowsVideo = enabled };
        }
        else
        {
            _programChannel = _programChannel with { AudioFollowsVideo = enabled };
        }
    }

    public void Tick(
        InputSource? previewSource,
        InputSource? programSource,
        double fadeToBlackAmount,
        double deltaSeconds)
    {
        if (deltaSeconds <= 0)
        {
            return;
        }

        _elapsedSeconds += deltaSeconds;

        PreviewLevels = ComputeBusLevels(
            previewSource,
            _previewChannel,
            ftbAttenuation: 1.0,
            deltaSeconds,
            ref _pvwLeftPeak,
            ref _pvwRightPeak,
            ref _pvwLeftHold,
            ref _pvwRightHold);

        double pgmFtbGain = _programChannel.AudioFollowsVideo
            ? Math.Clamp(1.0 - fadeToBlackAmount, 0.0, 1.0)
            : 1.0;

        ProgramLevels = ComputeBusLevels(
            programSource,
            _programChannel,
            ftbAttenuation: pgmFtbGain,
            deltaSeconds,
            ref _pgmLeftPeak,
            ref _pgmRightPeak,
            ref _pgmLeftHold,
            ref _pgmRightHold);
    }

    private AudioMeterLevels ComputeBusLevels(
        InputSource? source,
        AudioChannelState channel,
        double ftbAttenuation,
        double deltaSeconds,
        ref double peakLeft,
        ref double peakRight,
        ref double holdLeft,
        ref double holdRight)
    {
        double leftDb = AudioMeterLevels.MinDb;
        double rightDb = AudioMeterLevels.MinDb;

        bool sourcePasses = source is not null && (source.HasAudio || !channel.AudioFollowsVideo);
        double effectiveGain = channel.IsMuted ? 0.0 : channel.Volume * ftbAttenuation;

        if (source is not null && sourcePasses && effectiveGain > 0.001)
        {
            (double rawLeftDb, double rawRightDb) = SampleSourceRawDb(source, _elapsedSeconds);
            double faderDb = LinearToBroadcastDb(effectiveGain);

            leftDb = Math.Clamp(rawLeftDb + faderDb, AudioMeterLevels.MinDb, AudioMeterLevels.MaxDb);
            rightDb = Math.Clamp(rawRightDb + faderDb, AudioMeterLevels.MinDb, AudioMeterLevels.MaxDb);
        }

        UpdatePeak(leftDb, deltaSeconds, ref peakLeft, ref holdLeft);
        UpdatePeak(rightDb, deltaSeconds, ref peakRight, ref holdRight);

        return new AudioMeterLevels(leftDb, rightDb, peakLeft, peakRight);
    }

    private static (double LeftDb, double RightDb) SampleSourceRawDb(InputSource source, double t)
    {
        double seed = source.AudioSeed;

        return source.Kind switch
        {
            // SAFE SLATE: silenzioso (o rumore di fondo sotto soglia se AFV disattivato)
            SourceKind.SafeSlate => (-58.0, -58.0),

            // TEST BARS: tono di calibrazione broadcast EBU -18 dBFS stabile
            SourceKind.TestBars => (
                -18.0 + Math.Sin(t * 2.0) * 0.25,
                -18.0 + Math.Cos(t * 2.0) * 0.25),

            // MEDIA 01: programma musicale/video dinamico (-16 .. -3 dBFS)
            SourceKind.Media => (
                -11.5 + Math.Sin(t * 4.8 + seed) * 4.8 + Math.Sin(t * 11.3 + seed) * 2.6 + Math.Cos(t * 2.1) * 2.0,
                -11.8 + Math.Sin(t * 4.6 + seed + 0.7) * 4.6 + Math.Cos(t * 10.7 + seed) * 2.7 + Math.Sin(t * 2.3) * 1.8),

            // CAM 01: parlato microfono sala con pause naturali (-24 .. -8 dBFS)
            SourceKind.Camera => SampleSpeechEnvelope(t, seed),

            // APP CAPTURE: audio applicativo moderato (-22 .. -11 dBFS)
            SourceKind.AppCapture => (
                -17.0 + Math.Sin(t * 3.4 + seed) * 3.5 + Math.Sin(t * 8.1) * 1.8,
                -17.5 + Math.Cos(t * 3.2 + seed) * 3.5 + Math.Sin(t * 7.6 + 0.4) * 1.8),

            _ => (AudioMeterLevels.MinDb, AudioMeterLevels.MinDb)
        };
    }

    private static (double LeftDb, double RightDb) SampleSpeechEnvelope(double t, double seed)
    {
        double cadence = Math.Sin(t * 1.45 + seed);
        if (cadence < -0.35)
        {
            // Breve pausa tra frasi
            return (-44.0 + Math.Sin(t * 7.0) * 1.2, -44.5 + Math.Cos(t * 6.5) * 1.2);
        }

        double syllable = Math.Sin(t * 9.2 + seed) * 3.8 + Math.Sin(t * 15.1) * 1.8;
        double level = -14.5 + cadence * 3.5 + syllable;
        return (level, level - 0.6 + Math.Sin(t * 3.1) * 0.5);
    }

    private static void UpdatePeak(double currentDb, double deltaSeconds, ref double peakDb, ref double holdTimer)
    {
        if (currentDb >= peakDb)
        {
            peakDb = currentDb;
            holdTimer = PeakHoldSeconds;
            return;
        }

        if (holdTimer > 0)
        {
            holdTimer -= deltaSeconds;
            return;
        }

        peakDb = Math.Max(currentDb, peakDb - PeakDecayDbPerSecond * deltaSeconds);
        peakDb = Math.Max(AudioMeterLevels.MinDb, peakDb);
    }

    /// <summary>
    /// Converte posizione fader [0..1] in guadagno dB (0.85 = 0.0 dB nominale, 1.0 = +3.0 dB headroom).
    /// </summary>
    public static double LinearToBroadcastDb(double normalized)
    {
        if (normalized <= 0.001)
        {
            return AudioMeterLevels.MinDb;
        }

        // 0.85 corrisponde allo 0 dB nominale da console broadcast
        double ratio = normalized / 0.85;
        return Math.Clamp(20.0 * Math.Log10(ratio), AudioMeterLevels.MinDb, 3.0);
    }
}
