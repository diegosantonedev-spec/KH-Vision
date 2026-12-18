using System.Collections.Concurrent;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using NAudio.Wave;

namespace KHvision.Engine.Audio;

/// <summary>
/// Catena DSP per un bus stereo broadcast (48.000 Hz, 32-bit IEEE Float):
/// - Routing sorgenti modulari con logica AFV e crossfade sincronizzato con FADE/FTB video
/// - Rampa click-free (~10ms) su volume, Mute, CUT, FADE e FTB
/// - Master Safety Limiter (-1.0 dBFS) sul bus PGM
/// - Metering reale RMS / Peak / Peak Hold / Clip a zero allocazioni nel callback Read()
/// </summary>
internal sealed class BroadcastBusSampleProvider : ISampleProvider
{
    public const int EngineSampleRate = 48000;
    public const int EngineChannels = 2;
    private const float RampDurationSeconds = 0.010f; // 10ms click-free ramping

    private readonly AudioBusType _busType;
    private readonly ConcurrentDictionary<string, IAudioSourceFeed> _feeds;
    private readonly IAudioSourceFeed _silenceFeed;
    private readonly MasterSafetyLimiter? _safetyLimiter;
    private readonly AudioBusMeter _meter;

    private readonly object _paramLock = new();
    private readonly object _readLock = new();
    private float _targetLinearGain = AudioGainCurve.NormalizedToLinearGain(0.75);
    private bool _isMuted;
    private bool _audioFollowsVideo = true;
    private bool _isTestToneEnabled;
    private AudioSwitcherSyncState _switcherState;
    private string? _lockedSourceId;

    // Stato DSP continuo del thread audio (solo dal callback Read())
    private float _currentBusGain = AudioGainCurve.NormalizedToLinearGain(0.75);
    private float _currentFtbGain = 1.0f;
    private float _currentCrossfadeMix = 1.0f;
    private string? _lastPrimarySourceId;
    private float _cutFadeInGain = 1.0f;

    // Scratch buffer preallocati (zero allocazioni a regime nel callback audio)
    private float[] _scratchA = new float[8192];
    private float[] _scratchB = new float[8192];

    public BroadcastBusSampleProvider(
        AudioBusType busType,
        IReadOnlyDictionary<string, IAudioSourceFeed> feeds,
        MasterSafetyLimiter? safetyLimiter,
        AudioBusMeter meter)
    {
        _busType = busType;
        _feeds = new ConcurrentDictionary<string, IAudioSourceFeed>(feeds, StringComparer.Ordinal);
        _silenceFeed = new SilenceSourceFeed("__silence__");
        _safetyLimiter = safetyLimiter;
        _meter = meter;

        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(EngineSampleRate, EngineChannels);
    }

    public WaveFormat WaveFormat { get; }

    public void RegisterFeed(string sourceId, IAudioSourceFeed feed)
    {
        _feeds[sourceId] = feed;
    }

    public void UnregisterFeed(string sourceId)
    {
        _feeds.TryRemove(sourceId, out _);
    }

    public void UpdateBusControls(double normalizedVolume, bool isMuted, bool audioFollowsVideo)
    {
        float linear = AudioGainCurve.NormalizedToLinearGain(normalizedVolume);
        lock (_paramLock)
        {
            _targetLinearGain = linear;
            _isMuted = isMuted;

            if (!audioFollowsVideo && _audioFollowsVideo)
            {
                // Se AFV viene disattivato, blocca la sorgente attualmente instradata sul bus
                _lockedSourceId = _busType == AudioBusType.Program
                    ? _switcherState.ProgramSourceId
                    : _switcherState.PreviewSourceId;
            }
            else if (audioFollowsVideo)
            {
                _lockedSourceId = null;
            }

            _audioFollowsVideo = audioFollowsVideo;
        }
    }

    public void SetTestToneEnabled(bool enabled)
    {
        lock (_paramLock)
        {
            _isTestToneEnabled = enabled;
        }
    }

    public void UpdateSwitcherState(in AudioSwitcherSyncState state)
    {
        lock (_paramLock)
        {
            _switcherState = state;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (count <= 0)
        {
            return 0;
        }

        // Mutua esclusione leggera (non contesa a regime) per impedire double-read
        // durante il passaggio a caldo tra IdleMeterPumpLoop e WasapiOut.
        lock (_readLock)
        {
            return ReadCore(buffer, offset, count);
        }
    }

    private int ReadCore(float[] buffer, int offset, int count)
    {
        // Assicura capacità scratch buffer solo se arriva un blocco eccezionalmente grande
        if (_scratchA.Length < count)
        {
            int newSize = Math.Max(count, _scratchA.Length * 2);
            _scratchA = new float[newSize];
            _scratchB = new float[newSize];
        }

        float targetBusGain;
        bool afv;
        bool toneEnabled;
        AudioSwitcherSyncState sw;
        string? lockedId;

        lock (_paramLock)
        {
            targetBusGain = _isMuted ? 0.0f : _targetLinearGain;
            afv = _audioFollowsVideo;
            toneEnabled = _isTestToneEnabled;
            sw = _switcherState;
            lockedId = _lockedSourceId;
        }

        string? primaryId;
        string? outgoingId = null;
        float targetMix = 1.0f;
        float targetFtbGain = 1.0f;

        if (_busType == AudioBusType.Program)
        {
            if (afv)
            {
                primaryId = sw.ProgramSourceId;
                if (sw.IsTransitioning && !string.IsNullOrEmpty(sw.OutgoingProgramSourceId))
                {
                    outgoingId = sw.OutgoingProgramSourceId;
                    targetMix = (float)Math.Clamp(sw.TransitionProgress, 0.0, 1.0);
                }

                // Quando FTB è attivo sul Program con AFV ON, sfuma l'audio a silenzio puro in sincronia col nero
                targetFtbGain = (float)Math.Clamp(1.0 - sw.FadeToBlackAmount, 0.0, 1.0);
            }
            else
            {
                primaryId = lockedId ?? sw.ProgramSourceId;
                targetFtbGain = 1.0f;
            }
        }
        else
        {
            // Bus PVW (Cue): ascolta sempre la sorgente in Preview (o sorgente bloccata se AFV OFF)
            primaryId = afv ? sw.PreviewSourceId : (lockedId ?? sw.PreviewSourceId);
            targetFtbGain = 1.0f;
        }

        // Rileva CUT istantaneo (cambio sorgente senza crossfade) per applicare micro-rampa 10ms anti-click
        if (outgoingId is null && !string.Equals(primaryId, _lastPrimarySourceId, StringComparison.Ordinal))
        {
            _cutFadeInGain = 0.0f;
            _lastPrimarySourceId = primaryId;
        }
        else if (outgoingId is not null)
        {
            _lastPrimarySourceId = primaryId;
            _cutFadeInGain = 1.0f;
        }

        IAudioSourceFeed primaryFeed = ResolveFeed(primaryId);
        primaryFeed.ReadSamples(_scratchA, 0, count, EngineSampleRate, toneEnabled);

        bool isCrossfading = outgoingId is not null && !string.Equals(outgoingId, primaryId, StringComparison.Ordinal);
        if (isCrossfading)
        {
            IAudioSourceFeed outgoingFeed = ResolveFeed(outgoingId);
            outgoingFeed.ReadSamples(_scratchB, 0, count, EngineSampleRate, toneEnabled);
        }
        else
        {
            _currentCrossfadeMix = 1.0f;
        }

        int frames = count / 2;
        float gainStep = 1.0f / (EngineSampleRate * RampDurationSeconds); // ~10ms per-sample ramp
        float mixStep = 1.0f / Math.Max(1.0f, frames);

        for (int i = 0; i < frames; i++)
        {
            _currentBusGain = StepToward(_currentBusGain, targetBusGain, gainStep * Math.Max(1.0f, targetBusGain));
            _currentFtbGain = StepToward(_currentFtbGain, targetFtbGain, gainStep);
            _cutFadeInGain = StepToward(_cutFadeInGain, 1.0f, gainStep);

            int sIdx = i * 2;
            float left;
            float right;

            if (isCrossfading)
            {
                _currentCrossfadeMix = StepToward(_currentCrossfadeMix, targetMix, mixStep);
                float inGain = _currentCrossfadeMix;
                float outGain = 1.0f - inGain;

                left = _scratchB[sIdx] * outGain + _scratchA[sIdx] * inGain;
                right = _scratchB[sIdx + 1] * outGain + _scratchA[sIdx + 1] * inGain;
            }
            else
            {
                left = _scratchA[sIdx] * _cutFadeInGain;
                right = _scratchA[sIdx + 1] * _cutFadeInGain;
            }

            float totalGain = _currentBusGain * _currentFtbGain;
            int outIdx = offset + sIdx;
            buffer[outIdx] = left * totalGain;
            buffer[outIdx + 1] = right * totalGain;
        }

        // Applica Safety Limiter (-1.0 dBFS) esclusivamente sul bus PGM Master
        _safetyLimiter?.ProcessInPlace(buffer, offset, count, EngineSampleRate);

        // Calcola livelli reali dBFS (RMS + Peak + Peak Hold + Clip)
        _meter.ProcessBlock(buffer, offset, count, EngineSampleRate);

        return count;
    }

    private IAudioSourceFeed ResolveFeed(string? sourceId)
    {
        if (!string.IsNullOrEmpty(sourceId) && _feeds.TryGetValue(sourceId, out var feed))
        {
            return feed;
        }

        return _silenceFeed;
    }

    private static float StepToward(float current, float target, float maxDelta)
    {
        float diff = target - current;
        if (MathF.Abs(diff) <= maxDelta)
        {
            return target;
        }

        return current + MathF.Sign(diff) * maxDelta;
    }
}
