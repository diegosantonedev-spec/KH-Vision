namespace KHvision.Engine.Captions;

/// <summary>
/// Parametri configurabili del Voice Activity Detector / Chunker a 16 kHz mono
/// calibrato per parlato broadcast (-28..-18 dBFS con sillabe deboli fino a -33..-38 dBFS).
/// </summary>
public sealed record VoiceActivityChunkerOptions
{
    public int SampleRate { get; init; } = PcmResampler16k.TargetSampleRate;
    public int FrameMs { get; init; } = 20;
    public int PreRollMs { get; init; } = 300;
    public int HangoverMs { get; init; } = 450;
    public int MinSpeechDurationMs { get; init; } = 450;
    public int InterimEmitIntervalMs { get; init; } = 900;
    public int MaxSegmentDurationMs { get; init; } = 4500;
    public int ForcedCutOverlapMs { get; init; } = 300;

    // Isteresi: soglia apertura più alta per evitare falsi trigger, soglia chiusura più bassa
    // (-40 dBFS base sopra noise floor adattivo) per mantenere agganciate le sillabe deboli (-33 dB).
    public float BaseOpenThresholdDbfs { get; init; } = -35.0f;
    public float BaseCloseThresholdDbfs { get; init; } = -40.0f;
    public float OpenNoiseFloorMarginDb { get; init; } = 8.0f;
    public float CloseNoiseFloorMarginDb { get; init; } = 3.5f;
    public float MaxOpenThresholdDbfs { get; init; } = -25.0f;
    public float MaxCloseThresholdDbfs { get; init; } = -31.0f;
    public float NoiseFloorAlpha { get; init; } = 0.03f;
    public float SteadyNoiseMaxSpreadDb { get; init; } = 5.0f;
}

/// <summary>
/// Blocco vocale segmentato a 16 kHz mono float pronto per l'invio al worker di trascrizione.
/// </summary>
public sealed record VadAudioChunk(
    int SequenceId,
    float[] Samples16kMono,
    bool IsFinal,
    TimeSpan Duration);

/// <summary>
/// VAD + Chunker con isteresi calibrata per parlato broadcast (-28..-18 dBFS) su frame da 20 ms a 16 kHz mono:
/// - Pre-roll circolare (300 ms) per non tagliare la prima sillaba
/// - Doppia soglia con isteresi (apertura ~-35 dBFS / chiusura ~-40 dBFS adattive sopra il noise floor)
///   così sillabe deboli a -33 dBFS restano agganciate senza far tornare VAD: IDLE prematuramente
/// - Protezione anti-blocco su rumore/musica costante (adatta il floor solo su segnali piatti a bassa dinamica)
/// - Hangover (450 ms) e durata minima parlato (450 ms) per scartare micro-sbuffi/click
/// - Emissione intermedia (IsFinal = false) ogni ~900 ms disattivabile dinamicamente via SuppressInterims
///   quando l'inferenza supera 1200 ms (PC solo CPU lento)
/// - Cap durata massima (4.5 s) con audio overlap (300 ms) conservato all'inizio del segmento successivo.
/// </summary>
public sealed class VoiceActivityChunker
{
    private const float MinFloorDbfs = -96.0f;
    private const float MinHysteresisGapDb = 2.0f;
    private const int RollingWindowFrames = 50; // ~1000 ms a frame da 20 ms

    private readonly VoiceActivityChunkerOptions _options;
    private readonly int _frameSamples;
    private readonly int _preRollSamples;
    private readonly int _hangoverFrames;
    private readonly int _minSpeechFrames;
    private readonly int _interimIntervalFrames;
    private readonly int _maxSegmentSamples;
    private readonly int _forcedCutOverlapSamples;

    private readonly float[] _pendingFrame;
    private int _pendingFrameCount;

    private readonly float[] _preRollBuffer;
    private int _preRollWritePos;
    private int _preRollFilled;

    private readonly float[] _recentFrameDbfs = new float[RollingWindowFrames];
    private int _recentFrameWritePos;
    private int _recentFrameCount;

    private readonly List<float> _activeSpeechBuffer;
    private bool _inSpeech;
    private int _silenceFrames;
    private int _speechFramesSinceOnset;
    private int _activeSpeechSpanFrames;
    private int _framesSinceLastInterim;
    private bool _emittedInterimInSegment;
    private int _sequenceId;
    private float _noiseFloorDbfs = -60.0f;

    public VoiceActivityChunker(VoiceActivityChunkerOptions? options = null)
    {
        _options = options ?? new VoiceActivityChunkerOptions();
        int sampleRate = Math.Max(8000, _options.SampleRate);
        int frameMs = Math.Clamp(_options.FrameMs, 10, 40);

        _frameSamples = sampleRate * frameMs / 1000;
        int preRollFrames = Math.Max(1, (int)Math.Round((double)_options.PreRollMs / frameMs));
        _preRollSamples = preRollFrames * _frameSamples;
        _hangoverFrames = Math.Max(1, (int)Math.Ceiling((double)_options.HangoverMs / frameMs));
        _minSpeechFrames = _options.MinSpeechDurationMs <= 0
            ? 1
            : Math.Max(1, (int)Math.Ceiling((double)_options.MinSpeechDurationMs / frameMs));
        _interimIntervalFrames = Math.Max(1, (int)Math.Ceiling((double)_options.InterimEmitIntervalMs / frameMs));
        _maxSegmentSamples = Math.Max(
            _frameSamples * 4,
            (int)Math.Ceiling(sampleRate * (_options.MaxSegmentDurationMs / 1000.0)));

        int requestedOverlapSamples = _options.ForcedCutOverlapMs <= 0
            ? 0
            : (int)Math.Round(sampleRate * (_options.ForcedCutOverlapMs / 1000.0));
        _forcedCutOverlapSamples = Math.Clamp(requestedOverlapSamples, 0, Math.Max(0, _maxSegmentSamples / 2));

        _pendingFrame = new float[_frameSamples];
        _preRollBuffer = new float[_preRollSamples];
        _activeSpeechBuffer = new List<float>(_maxSegmentSamples + _frameSamples);
    }

    public int FrameSamples => _frameSamples;
    public int ForcedCutOverlapSamples => _forcedCutOverlapSamples;
    public bool IsInSpeech => _inSpeech;
    public bool IsSpeechActive => _inSpeech;
    public float CurrentNoiseFloorDbfs => _noiseFloorDbfs;

    /// <summary>
    /// Se true, sospende l'emissione dei chunk intermedi (IsFinal = false) ed emette solo segmenti completi
    /// (IsFinal = true) su hangover o al cap massimo (4.5s con overlap 300ms). Usato per throttling adattivo
    /// quando LastInferenceMs > 1200 ms.
    /// </summary>
    public bool SuppressInterims { get; set; }

    public float CurrentOpenThresholdDbfs
    {
        get
        {
            ComputeThresholds(out float openThreshold, out _);
            return openThreshold;
        }
    }

    public float CurrentCloseThresholdDbfs
    {
        get
        {
            ComputeThresholds(out _, out float closeThreshold);
            return closeThreshold;
        }
    }

    /// <summary>
    /// Alimenta campioni 16 kHz mono e accoda eventuali chunk vocali prodotti in <paramref name="emittedChunks"/>.
    /// </summary>
    public void Process(ReadOnlySpan<float> samples16kMono, List<VadAudioChunk> emittedChunks)
    {
        ArgumentNullException.ThrowIfNull(emittedChunks);

        int offset = 0;
        while (offset < samples16kMono.Length)
        {
            int needed = _frameSamples - _pendingFrameCount;
            int toCopy = Math.Min(needed, samples16kMono.Length - offset);
            samples16kMono.Slice(offset, toCopy).CopyTo(_pendingFrame.AsSpan(_pendingFrameCount, toCopy));
            _pendingFrameCount += toCopy;
            offset += toCopy;

            if (_pendingFrameCount == _frameSamples)
            {
                ProcessFrame(_pendingFrame, emittedChunks);
                _pendingFrameCount = 0;
            }
        }
    }

    /// <summary>
    /// Chiude ed emette eventuale parlato valido ancora attivo nel buffer (es. allo stop della pipeline).
    /// </summary>
    public VadAudioChunk? Flush()
    {
        if (!_inSpeech || _activeSpeechBuffer.Count == 0)
        {
            return null;
        }

        VadAudioChunk? finalChunk = (_activeSpeechSpanFrames >= _minSpeechFrames || _emittedInterimInSegment)
            ? CreateChunk(isFinal: true)
            : null;
        ResetActiveSpeechState();
        return finalChunk;
    }

    public void Reset()
    {
        _pendingFrameCount = 0;
        _preRollWritePos = 0;
        _preRollFilled = 0;
        _recentFrameWritePos = 0;
        _recentFrameCount = 0;
        _noiseFloorDbfs = -60.0f;
        ResetActiveSpeechState();
    }

    private void ComputeThresholds(out float openThreshold, out float closeThreshold)
    {
        float maxSafeFloor = _options.MaxOpenThresholdDbfs - _options.OpenNoiseFloorMarginDb;
        float clampedFloor = MathF.Min(_noiseFloorDbfs, maxSafeFloor);

        openThreshold = MathF.Min(
            _options.MaxOpenThresholdDbfs,
            MathF.Max(_options.BaseOpenThresholdDbfs, clampedFloor + _options.OpenNoiseFloorMarginDb));

        float rawClose = MathF.Min(
            _options.MaxCloseThresholdDbfs,
            MathF.Max(_options.BaseCloseThresholdDbfs, clampedFloor + _options.CloseNoiseFloorMarginDb));

        closeThreshold = MathF.Min(rawClose, openThreshold - MinHysteresisGapDb);
    }

    private void ProcessFrame(ReadOnlySpan<float> frame, List<VadAudioChunk> emittedChunks)
    {
        float frameDbfs = ComputeRmsDbfs(frame);
        UpdateRollingStats(frameDbfs, out float rollingMinDbfs, out float rollingMaxDbfs);

        float maxSafeFloor = _options.MaxOpenThresholdDbfs - _options.OpenNoiseFloorMarginDb;
        ComputeThresholds(out float openThreshold, out float closeThreshold);

        if (!_inSpeech)
        {
            bool isOpenFrame = frameDbfs >= openThreshold;
            if (isOpenFrame)
            {
                _inSpeech = true;
                _sequenceId++;
                _silenceFrames = 0;
                _speechFramesSinceOnset = 1;
                _activeSpeechSpanFrames = 1;
                _framesSinceLastInterim = 0;
                _emittedInterimInSegment = false;
                _activeSpeechBuffer.Clear();

                AppendPreRollToActiveBuffer();
                AppendFrameToActiveBuffer(frame);

                if (_activeSpeechBuffer.Count >= _maxSegmentSamples)
                {
                    EmitForcedCutSegment(emittedChunks, continueSpeech: true);
                }
            }
            else
            {
                AdaptNoiseFloorInSilence(frameDbfs, maxSafeFloor);
                PushToPreRoll(frame);
            }

            return;
        }

        // Siamo in parlato attivo: applica soglia di mantenimento/chiusura (isteresi)
        AppendFrameToActiveBuffer(frame);
        _speechFramesSinceOnset++;
        _framesSinceLastInterim++;

        bool isHoldFrame = frameDbfs >= closeThreshold;
        if (isHoldFrame)
        {
            _silenceFrames = 0;
            _activeSpeechSpanFrames = _speechFramesSinceOnset;

            // Protezione anti-blocco su rumore ambientale costante / letto musicale piatto:
            // adatta il noise floor durante lo stato attivo SOLO se il segnale è piatto (spread <= 5 dB su ~1s),
            // evitando di alzare il floor sul parlato umano modulato (-22 dB con sillabe deboli a -33 dB).
            float rollingSpreadDb = rollingMaxDbfs - rollingMinDbfs;
            if (_recentFrameCount >= RollingWindowFrames &&
                rollingSpreadDb <= _options.SteadyNoiseMaxSpreadDb &&
                rollingMinDbfs > _noiseFloorDbfs)
            {
                float targetFloor = MathF.Min(rollingMinDbfs, maxSafeFloor);
                if (targetFloor > _noiseFloorDbfs)
                {
                    _noiseFloorDbfs += 0.04f * (targetFloor - _noiseFloorDbfs);
                }
            }
        }
        else
        {
            _silenceFrames++;
            AdaptNoiseFloorInSilence(frameDbfs, maxSafeFloor, scale: 0.4f);
        }

        // 1. Cap durata massima (4.5 s): chiude come IsFinal = true conservando 300 ms di overlap
        if (_activeSpeechBuffer.Count >= _maxSegmentSamples)
        {
            EmitForcedCutSegment(emittedChunks, continueSpeech: isHoldFrame);
            return;
        }

        // 2. Hangover di silenzio completato (450 ms): emette IsFinal = true solo se durata parlato >= 450 ms
        if (_silenceFrames >= _hangoverFrames)
        {
            if (_activeSpeechSpanFrames >= _minSpeechFrames || _emittedInterimInSegment)
            {
                emittedChunks.Add(CreateChunk(isFinal: true));
            }

            ResetActiveSpeechState();
            PushToPreRoll(frame);
            return;
        }

        // 3. Parlato continuo: emette aggiornamento intermedio (IsFinal = false) ogni ~900 ms
        //    salvo throttling attivo (SuppressInterims = true quando LastInferenceMs > 1200 ms)
        if (!SuppressInterims &&
            _framesSinceLastInterim >= _interimIntervalFrames &&
            _activeSpeechSpanFrames >= _minSpeechFrames)
        {
            emittedChunks.Add(CreateChunk(isFinal: false));
            _emittedInterimInSegment = true;
            _framesSinceLastInterim = 0;
        }
    }

    private void EmitForcedCutSegment(List<VadAudioChunk> emittedChunks, bool continueSpeech)
    {
        VadAudioChunk finalChunk = CreateChunk(isFinal: true);
        emittedChunks.Add(finalChunk);

        int overlapCount = Math.Min(_forcedCutOverlapSamples, finalChunk.Samples16kMono.Length);

        if (continueSpeech)
        {
            // Mantieni la continuità del parlato seeded con gli ultimi ~300 ms per non troncare parole sul bordo
            _sequenceId++;
            _inSpeech = true;
            _silenceFrames = 0;
            int overlapFrames = Math.Max(1, overlapCount / _frameSamples);
            _speechFramesSinceOnset = overlapFrames;
            _activeSpeechSpanFrames = overlapFrames;
            _framesSinceLastInterim = 0;
            _emittedInterimInSegment = false;
            _activeSpeechBuffer.Clear();

            if (overlapCount > 0)
            {
                int start = finalChunk.Samples16kMono.Length - overlapCount;
                for (int i = 0; i < overlapCount; i++)
                {
                    _activeSpeechBuffer.Add(finalChunk.Samples16kMono[start + i]);
                }
            }
        }
        else
        {
            ResetActiveSpeechState();
            if (overlapCount > 0)
            {
                int start = finalChunk.Samples16kMono.Length - overlapCount;
                PushToPreRoll(finalChunk.Samples16kMono.AsSpan(start, overlapCount));
            }
        }
    }

    private void AdaptNoiseFloorInSilence(float frameDbfs, float maxSafeFloor, float scale = 1.0f)
    {
        // Discesa più rapida per recuperare subito quando il rumore cessa, salita moderata per inseguire il fondo
        float baseAlpha = frameDbfs < _noiseFloorDbfs
            ? MathF.Max(_options.NoiseFloorAlpha * 2.5f, 0.08f)
            : _options.NoiseFloorAlpha;
        float alpha = Math.Clamp(baseAlpha * scale, 0.002f, 0.25f);

        _noiseFloorDbfs += alpha * (frameDbfs - _noiseFloorDbfs);
        _noiseFloorDbfs = Math.Clamp(_noiseFloorDbfs, MinFloorDbfs, maxSafeFloor);
    }

    private void UpdateRollingStats(float frameDbfs, out float minVal, out float maxVal)
    {
        _recentFrameDbfs[_recentFrameWritePos] = frameDbfs;
        _recentFrameWritePos = (_recentFrameWritePos + 1) % RollingWindowFrames;
        if (_recentFrameCount < RollingWindowFrames)
        {
            _recentFrameCount++;
        }

        minVal = _recentFrameDbfs[0];
        maxVal = _recentFrameDbfs[0];
        for (int i = 1; i < _recentFrameCount; i++)
        {
            float v = _recentFrameDbfs[i];
            if (v < minVal) minVal = v;
            if (v > maxVal) maxVal = v;
        }
    }

    private void PushToPreRoll(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            _preRollBuffer[_preRollWritePos] = samples[i];
            _preRollWritePos++;
            if (_preRollWritePos >= _preRollSamples)
            {
                _preRollWritePos = 0;
            }
        }

        _preRollFilled = Math.Min(_preRollSamples, _preRollFilled + samples.Length);
    }

    private void AppendPreRollToActiveBuffer()
    {
        if (_preRollFilled <= 0)
        {
            return;
        }

        int startIndex = _preRollWritePos - _preRollFilled;
        if (startIndex < 0)
        {
            startIndex += _preRollSamples;
        }

        int firstChunk = Math.Min(_preRollFilled, _preRollSamples - startIndex);
        for (int i = 0; i < firstChunk; i++)
        {
            _activeSpeechBuffer.Add(_preRollBuffer[startIndex + i]);
        }

        int remaining = _preRollFilled - firstChunk;
        for (int i = 0; i < remaining; i++)
        {
            _activeSpeechBuffer.Add(_preRollBuffer[i]);
        }

        _preRollWritePos = 0;
        _preRollFilled = 0;
    }

    private void AppendFrameToActiveBuffer(ReadOnlySpan<float> frame)
    {
        for (int i = 0; i < frame.Length; i++)
        {
            _activeSpeechBuffer.Add(frame[i]);
        }
    }

    private VadAudioChunk CreateChunk(bool isFinal)
    {
        float[] copy = _activeSpeechBuffer.ToArray();
        TimeSpan duration = TimeSpan.FromSeconds((double)copy.Length / Math.Max(8000, _options.SampleRate));
        return new VadAudioChunk(_sequenceId, copy, isFinal, duration);
    }

    private void ResetActiveSpeechState()
    {
        _inSpeech = false;
        _silenceFrames = 0;
        _speechFramesSinceOnset = 0;
        _activeSpeechSpanFrames = 0;
        _framesSinceLastInterim = 0;
        _emittedInterimInSegment = false;
        _activeSpeechBuffer.Clear();
    }

    public static float ComputeRmsDbfs(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return MinFloorDbfs;
        }

        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }

        double rms = Math.Sqrt(sumSq / samples.Length);
        if (rms <= 1e-9)
        {
            return MinFloorDbfs;
        }

        float dbfs = (float)(20.0 * Math.Log10(rms));
        return MathF.Max(MinFloorDbfs, dbfs);
    }
}
