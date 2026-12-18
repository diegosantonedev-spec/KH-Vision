using KHvision.Core.Models;

namespace KHvision.Engine.Audio;

/// <summary>
/// Analizzatore stereo RMS + Peak + Peak Hold (1.5s) + Clip (-0.5 dBFS) a zero allocazioni per il thread audio.
/// </summary>
public sealed class AudioBusMeter
{
    private const double PeakHoldDurationSeconds = 1.5;
    private const double PeakHoldDecayDbPerSecond = 18.0;
    private const double MeterReleaseDbPerSecond = 38.0;
    private const double ClipHoldSeconds = 0.85;

    private readonly object _snapshotLock = new();
    private AudioMeterLevels _latestLevels = AudioMeterLevels.Silent;

    private double _smoothedRmsL = AudioMeterLevels.MinDb;
    private double _smoothedRmsR = AudioMeterLevels.MinDb;
    private double _smoothedPeakL = AudioMeterLevels.MinDb;
    private double _smoothedPeakR = AudioMeterLevels.MinDb;

    private double _peakHoldL = AudioMeterLevels.MinDb;
    private double _peakHoldR = AudioMeterLevels.MinDb;
    private double _holdTimerL;
    private double _holdTimerR;

    private double _clipTimerL;
    private double _clipTimerR;

    public AudioMeterLevels Snapshot
    {
        get
        {
            lock (_snapshotLock)
            {
                return _latestLevels;
            }
        }
    }

    public void Reset()
    {
        _smoothedRmsL = AudioMeterLevels.MinDb;
        _smoothedRmsR = AudioMeterLevels.MinDb;
        _smoothedPeakL = AudioMeterLevels.MinDb;
        _smoothedPeakR = AudioMeterLevels.MinDb;
        _peakHoldL = AudioMeterLevels.MinDb;
        _peakHoldR = AudioMeterLevels.MinDb;
        _holdTimerL = 0.0;
        _holdTimerR = 0.0;
        _clipTimerL = 0.0;
        _clipTimerR = 0.0;

        lock (_snapshotLock)
        {
            _latestLevels = AudioMeterLevels.Silent;
        }
    }

    /// <summary>
    /// Elabora un blocco stereo interleaved float32 senza alcuna allocazione sul heap.
    /// </summary>
    public void ProcessBlock(float[] buffer, int offset, int sampleCount, int sampleRate)
    {
        int frames = sampleCount / 2;
        if (frames <= 0 || sampleRate <= 0)
        {
            return;
        }

        double sumSqL = 0.0;
        double sumSqR = 0.0;
        float maxAbsL = 0.0f;
        float maxAbsR = 0.0f;

        for (int i = 0; i < frames; i++)
        {
            int idx = offset + i * 2;
            float l = buffer[idx];
            float r = buffer[idx + 1];

            float absL = MathF.Abs(l);
            float absR = MathF.Abs(r);
            if (absL > maxAbsL) maxAbsL = absL;
            if (absR > maxAbsR) maxAbsR = absR;

            sumSqL += l * l;
            sumSqR += r * r;
        }

        double blockSeconds = frames / (double)sampleRate;

        double instRmsL = AudioGainCurve.LinearToDb(Math.Sqrt(sumSqL / frames), AudioMeterLevels.MinDb);
        double instRmsR = AudioGainCurve.LinearToDb(Math.Sqrt(sumSqR / frames), AudioMeterLevels.MinDb);
        double instPeakL = AudioGainCurve.LinearToDb(maxAbsL, AudioMeterLevels.MinDb);
        double instPeakR = AudioGainCurve.LinearToDb(maxAbsR, AudioMeterLevels.MinDb);

        double releaseStep = MeterReleaseDbPerSecond * blockSeconds;
        _smoothedRmsL = instRmsL >= _smoothedRmsL ? instRmsL : Math.Max(instRmsL, _smoothedRmsL - releaseStep);
        _smoothedRmsR = instRmsR >= _smoothedRmsR ? instRmsR : Math.Max(instRmsR, _smoothedRmsR - releaseStep);
        _smoothedPeakL = instPeakL >= _smoothedPeakL ? instPeakL : Math.Max(instPeakL, _smoothedPeakL - releaseStep);
        _smoothedPeakR = instPeakR >= _smoothedPeakR ? instPeakR : Math.Max(instPeakR, _smoothedPeakR - releaseStep);

        UpdatePeakHold(instPeakL, blockSeconds, ref _peakHoldL, ref _holdTimerL);
        UpdatePeakHold(instPeakR, blockSeconds, ref _peakHoldR, ref _holdTimerR);

        UpdateClipTimer(instPeakL, blockSeconds, ref _clipTimerL);
        UpdateClipTimer(instPeakR, blockSeconds, ref _clipTimerR);

        var levels = new AudioMeterLevels(
            RmsLeftDb: _smoothedRmsL,
            RmsRightDb: _smoothedRmsR,
            PeakLeftDb: _smoothedPeakL,
            PeakRightDb: _smoothedPeakR,
            PeakHoldLeftDb: _peakHoldL,
            PeakHoldRightDb: _peakHoldR,
            IsClippingLeft: _clipTimerL > 0.0,
            IsClippingRight: _clipTimerR > 0.0);

        lock (_snapshotLock)
        {
            _latestLevels = levels;
        }
    }

    private static void UpdatePeakHold(double instPeakDb, double dt, ref double holdDb, ref double holdTimer)
    {
        if (instPeakDb >= holdDb)
        {
            holdDb = instPeakDb;
            holdTimer = PeakHoldDurationSeconds;
            return;
        }

        if (holdTimer > 0.0)
        {
            holdTimer = Math.Max(0.0, holdTimer - dt);
            return;
        }

        holdDb = Math.Max(instPeakDb, holdDb - PeakHoldDecayDbPerSecond * dt);
        holdDb = Math.Max(AudioMeterLevels.MinDb, holdDb);
    }

    private static void UpdateClipTimer(double instPeakDb, double dt, ref double clipTimer)
    {
        if (instPeakDb >= AudioMeterLevels.ClipThresholdDb)
        {
            clipTimer = ClipHoldSeconds;
        }
        else if (clipTimer > 0.0)
        {
            clipTimer = Math.Max(0.0, clipTimer - dt);
        }
    }
}
