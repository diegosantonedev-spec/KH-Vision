using System.Collections.Concurrent;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using KHvision.Engine.Captions;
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
    private readonly ConcurrentDictionary<string, float> _sourceInputGains = new(StringComparer.Ordinal);
    private readonly IAudioSourceFeed _silenceFeed;
    private readonly MasterSafetyLimiter? _safetyLimiter;
    private readonly AudioBusMeter _meter;

    private readonly object _paramLock = new();
    private readonly object _readLock = new();
    private float _targetLinearGain = AudioGainCurve.NormalizedToLinearGain(0.75);
    private bool _isMuted;
    private bool _audioFollowsVideo = true;
    private bool _isTestToneEnabled;
    private bool _bgmFollowsFtb = true;
    private AudioSwitcherSyncState _switcherState;
    private string? _lockedSourceId;
    private FFmpegAudioOnlySource[] _bgmTracksSnapshot = [];
    private SpscAudioRingBuffer? _captionAudioTap;

    // Stato DSP continuo del thread audio (solo dal callback Read())
    private float _currentBusGain = AudioGainCurve.NormalizedToLinearGain(0.75);
    private float _currentFtbGain = 1.0f;
    private float _currentBgmMuteGain = 1.0f;
    private float _currentBgmFtbGain = 1.0f;
    private float _currentPrimaryInputGain = 1.0f;
    private float _currentOutgoingInputGain = 1.0f;
    private float _currentCrossfadeMix = 1.0f;
    private string? _lastPrimarySourceId;
    private string? _lastOutgoingSourceId;
    private float _cutFadeInGain = 1.0f;

    // Scratch buffer preallocati (zero allocazioni a regime nel callback audio)
    private float[] _scratchA = new float[8192];
    private float[] _scratchB = new float[8192];
    private float[] _scratchBgm = new float[8192];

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
        _sourceInputGains.TryRemove(sourceId, out _);
    }

    public void SetSourceInputGainDb(string sourceId, double gainDb)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        double clamped = Math.Clamp(gainDb, -24.0, 12.0);
        float linear = (float)AudioGainCurve.DbToLinear(clamped);
        _sourceInputGains[sourceId] = linear;
    }

    public void SetBgmTracksSnapshot(FFmpegAudioOnlySource[] snapshot)
    {
        Volatile.Write(ref _bgmTracksSnapshot, snapshot);
    }

    /// <summary>
    /// Collega o scollega il tap audio lock-free Pre-BGM per Offline Live Captions.
    /// </summary>
    public void AttachCaptionAudioTap(SpscAudioRingBuffer? ringBuffer)
    {
        Volatile.Write(ref _captionAudioTap, ringBuffer);
    }

    public void SetBgmFollowsFtb(bool enabled)
    {
        lock (_paramLock)
        {
            _bgmFollowsFtb = enabled;
        }
    }

    /// <summary>
    /// Attende il completamento di un eventuale callback Read() in corso prima di liberare una traccia BGM rimossa.
    /// </summary>
    public void WaitAudioCallbackBarrier()
    {
        lock (_readLock)
        {
            // Barriera deterministica: garantisce che nessun thread audio stia più usando lo snapshot precedente.
        }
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
            _scratchBgm = new float[newSize];
        }

        float targetBusGain;
        bool isMuted;
        bool afv;
        bool toneEnabled;
        bool bgmFollowsFtb;
        AudioSwitcherSyncState sw;
        string? lockedId;

        lock (_paramLock)
        {
            isMuted = _isMuted;
            targetBusGain = _isMuted ? 0.0f : _targetLinearGain;
            afv = _audioFollowsVideo;
            toneEnabled = _isTestToneEnabled;
            bgmFollowsFtb = _bgmFollowsFtb;
            sw = _switcherState;
            lockedId = _lockedSourceId;
        }

        string? primaryId;
        string? outgoingId = null;
        float targetMix = 1.0f;
        float targetFtbGain = 1.0f;
        float targetBgmFtbGain = 1.0f;
        float targetBgmMuteGain = isMuted ? 0.0f : 1.0f;

        if (_busType == AudioBusType.Program)
        {
            float videoFtbGain = (float)Math.Clamp(1.0 - sw.FadeToBlackAmount, 0.0, 1.0);
            targetBgmFtbGain = bgmFollowsFtb ? videoFtbGain : 1.0f;

            if (afv)
            {
                primaryId = sw.ProgramSourceId;
                if (sw.IsTransitioning && !string.IsNullOrEmpty(sw.OutgoingProgramSourceId))
                {
                    outgoingId = sw.OutgoingProgramSourceId;
                    targetMix = (float)Math.Clamp(sw.TransitionProgress, 0.0, 1.0);
                }

                // Quando FTB è attivo sul Program con AFV ON, sfuma l'audio a silenzio puro in sincronia col nero
                targetFtbGain = videoFtbGain;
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
            targetBgmFtbGain = 1.0f;
        }

        float targetPrimaryInputGain = ResolveSourceInputGain(primaryId);
        float targetOutgoingInputGain = 1.0f;

        bool isCrossfading = outgoingId is not null && !string.Equals(outgoingId, primaryId, StringComparison.Ordinal);

        if (isCrossfading)
        {
            if (!string.Equals(primaryId, _lastPrimarySourceId, StringComparison.Ordinal))
            {
                _currentPrimaryInputGain = targetPrimaryInputGain;
                _lastPrimarySourceId = primaryId;
            }

            targetOutgoingInputGain = ResolveSourceInputGain(outgoingId);
            if (!string.Equals(outgoingId, _lastOutgoingSourceId, StringComparison.Ordinal))
            {
                _currentOutgoingInputGain = targetOutgoingInputGain;
                _lastOutgoingSourceId = outgoingId;
                // All'avvio di un nuovo crossfade aggancia subito il mix al progresso corrente (0.0)
                // evitando il ramp inverso 1.0 -> 0.0 sul primo blocco audio.
                _currentCrossfadeMix = targetMix;
            }

            _cutFadeInGain = 1.0f;
        }
        else
        {
            if (_lastOutgoingSourceId is not null)
            {
                // Fine crossfade (naturale a 1.0 o CUT immediato a metà FADE): sgancia subito l'uscente
                // e porta la sorgente entrante a 1.0 dal livello raggiunto con rampa click-free 10ms.
                _cutFadeInGain = string.Equals(primaryId, _lastPrimarySourceId, StringComparison.Ordinal)
                    ? Math.Clamp(_currentCrossfadeMix, 0.0f, 1.0f)
                    : 0.0f;
                _currentPrimaryInputGain = targetPrimaryInputGain;
                _lastPrimarySourceId = primaryId;
                _lastOutgoingSourceId = null;
                _currentCrossfadeMix = 1.0f;
            }
            else if (!string.Equals(primaryId, _lastPrimarySourceId, StringComparison.Ordinal))
            {
                // CUT istantaneo da stato stabile: micro-rampa 10ms anti-click
                _cutFadeInGain = 0.0f;
                _currentPrimaryInputGain = targetPrimaryInputGain;
                _lastPrimarySourceId = primaryId;
            }
        }

        IAudioSourceFeed primaryFeed = ResolveFeed(primaryId);
        primaryFeed.ReadSamples(_scratchA, 0, count, EngineSampleRate, toneEnabled);

        if (isCrossfading)
        {
            IAudioSourceFeed outgoingFeed = ResolveFeed(outgoingId);
            outgoingFeed.ReadSamples(_scratchB, 0, count, EngineSampleRate, toneEnabled);
        }

        int frames = count / 2;
        float gainStep = 1.0f / (EngineSampleRate * RampDurationSeconds); // ~10ms per-sample ramp
        float mixStep = 1.0f / Math.Max(1.0f, frames);

        for (int i = 0; i < frames; i++)
        {
            _currentBusGain = StepToward(_currentBusGain, targetBusGain, gainStep * MathF.Max(1.0f, targetBusGain));
            _currentFtbGain = StepToward(_currentFtbGain, targetFtbGain, gainStep);
            _cutFadeInGain = StepToward(_cutFadeInGain, 1.0f, gainStep);
            _currentPrimaryInputGain = StepToward(
                _currentPrimaryInputGain,
                targetPrimaryInputGain,
                gainStep * MathF.Max(1.0f, targetPrimaryInputGain));

            int sIdx = i * 2;
            float left;
            float right;

            if (isCrossfading)
            {
                _currentOutgoingInputGain = StepToward(
                    _currentOutgoingInputGain,
                    targetOutgoingInputGain,
                    gainStep * MathF.Max(1.0f, targetOutgoingInputGain));
                _currentCrossfadeMix = StepToward(_currentCrossfadeMix, targetMix, mixStep);
                float inGain = _currentCrossfadeMix * _currentPrimaryInputGain;
                float outGain = (1.0f - _currentCrossfadeMix) * _currentOutgoingInputGain;

                left = _scratchB[sIdx] * outGain + _scratchA[sIdx] * inGain;
                right = _scratchB[sIdx + 1] * outGain + _scratchA[sIdx + 1] * inGain;
            }
            else
            {
                float primGain = _cutFadeInGain * _currentPrimaryInputGain;
                left = _scratchA[sIdx] * primGain;
                right = _scratchA[sIdx + 1] * primGain;
            }

            float totalGain = _currentBusGain * _currentFtbGain;
            int outIdx = offset + sIdx;
            buffer[outIdx] = left * totalGain;
            buffer[outIdx + 1] = right * totalGain;
        }

        // Tap audio lock-free Pre-BGM per Offline Live Captions (PGM già miscelato, PRIMA di sommare BGM)
        SpscAudioRingBuffer? captionTap = Volatile.Read(ref _captionAudioTap);
        if (captionTap is not null)
        {
            captionTap.Write(buffer.AsSpan(offset, count));
        }

        // Bus Dedicato BGM / Audio Player: sommato PRIMA del MasterSafetyLimiter e PRIMA del VU Meter
        FFmpegAudioOnlySource[] bgmTracks = Volatile.Read(ref _bgmTracksSnapshot);
        if (bgmTracks.Length > 0)
        {
            bool isProgramBus = _busType == AudioBusType.Program;
            bool anyBgmSignal = false;

            for (int t = 0; t < bgmTracks.Length; t++)
            {
                var track = bgmTracks[t];
                if (track.ReadProcessedSamples(isProgramBus, _scratchBgm, 0, count, EngineSampleRate))
                {
                    if (!anyBgmSignal)
                    {
                        anyBgmSignal = true;
                        // Copia la prima traccia attiva in _scratchA (riuso zero-allocazioni) per somma pulita
                        Array.Copy(_scratchBgm, 0, _scratchA, 0, count);
                    }
                    else
                    {
                        for (int s = 0; s < count; s++)
                        {
                            _scratchA[s] += _scratchBgm[s];
                        }
                    }
                }
            }

            if (anyBgmSignal)
            {
                for (int i = 0; i < frames; i++)
                {
                    _currentBgmMuteGain = StepToward(_currentBgmMuteGain, targetBgmMuteGain, gainStep);
                    _currentBgmFtbGain = StepToward(_currentBgmFtbGain, targetBgmFtbGain, gainStep);
                    float bgmBusGain = _currentBgmMuteGain * _currentBgmFtbGain;

                    int sIdx = i * 2;
                    int outIdx = offset + sIdx;
                    buffer[outIdx] += _scratchA[sIdx] * bgmBusGain;
                    buffer[outIdx + 1] += _scratchA[sIdx + 1] * bgmBusGain;
                }
            }
            else
            {
                _currentBgmMuteGain = targetBgmMuteGain;
                _currentBgmFtbGain = targetBgmFtbGain;
            }
        }
        else
        {
            _currentBgmMuteGain = targetBgmMuteGain;
            _currentBgmFtbGain = targetBgmFtbGain;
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

    private float ResolveSourceInputGain(string? sourceId)
    {
        if (!string.IsNullOrEmpty(sourceId) && _sourceInputGains.TryGetValue(sourceId, out float gain))
        {
            return gain;
        }

        return 1.0f;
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
