namespace KHvision.Engine.Captions;

/// <summary>
/// Parametri configurabili del Voice Activity Detector / Chunker a 16 kHz mono.
/// </summary>
public sealed record VoiceActivityChunkerOptions
{
    public int SampleRate { get; init; } = PcmResampler16k.TargetSampleRate;
    public int FrameMs { get; init; } = 20;
    public int PreRollMs { get; init; } = 300;
    public int HangoverMs { get; init; } = 500;
    public int InterimEmitIntervalMs { get; init; } = 1500;
    public int MaxSegmentDurationMs { get; init; } = 7000;
    public float BaseThresholdDbfs { get; init; } = -42.0f;
    public float NoiseFloorMarginDb { get; init; } = 8.0f;
    public float MaxAdaptiveThresholdDbfs { get; init; } = -24.0f;
    public float NoiseFloorAlpha { get; init; } = 0.02f;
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
/// VAD + Chunker leggero e deterministico su frame da 20–30 ms a 16 kHz mono:
/// - Pre-roll circolare (~300 ms) per non tagliare la prima sillaba
/// - Rilevamento RMS/dBFS con adattamento lento al rumore di fondo
/// - Hangover (~500 ms) di silenzio per chiudere il segmento come IsFinal = true
/// - Emissione intermedia (IsFinal = false) ogni ~1.5 s durante parlato continuo
/// - Chiusura forzata al raggiungimento della durata massima (~7 s) per latenza e RAM costanti.
/// </summary>
public sealed class VoiceActivityChunker
{
    private const float MinFloorDbfs = -96.0f;

    private readonly VoiceActivityChunkerOptions _options;
    private readonly int _frameSamples;
    private readonly int _preRollSamples;
    private readonly int _hangoverFrames;
    private readonly int _interimIntervalFrames;
    private readonly int _maxSegmentSamples;

    private readonly float[] _pendingFrame;
    private int _pendingFrameCount;

    private readonly float[] _preRollBuffer;
    private int _preRollWritePos;
    private int _preRollFilled;

    private readonly List<float> _activeSpeechBuffer;
    private bool _inSpeech;
    private int _silenceFrames;
    private int _framesSinceLastInterim;
    private int _sequenceId;
    private float _noiseFloorDbfs = -60.0f;

    public VoiceActivityChunker(VoiceActivityChunkerOptions? options = null)
    {
        _options = options ?? new VoiceActivityChunkerOptions();
        int sampleRate = Math.Max(8000, _options.SampleRate);
        int frameMs = Math.Clamp(_options.FrameMs, 10, 40);

        _frameSamples = sampleRate * frameMs / 1000;
        int preRollFrames = Math.Max(1, _options.PreRollMs / frameMs);
        _preRollSamples = preRollFrames * _frameSamples;
        _hangoverFrames = Math.Max(1, (int)Math.Ceiling((double)_options.HangoverMs / frameMs));
        _interimIntervalFrames = Math.Max(1, (int)Math.Ceiling((double)_options.InterimEmitIntervalMs / frameMs));
        _maxSegmentSamples = Math.Max(
            _frameSamples * 4,
            (int)Math.Ceiling(sampleRate * (_options.MaxSegmentDurationMs / 1000.0)));

        _pendingFrame = new float[_frameSamples];
        _preRollBuffer = new float[_preRollSamples];
        _activeSpeechBuffer = new List<float>(_maxSegmentSamples + _frameSamples);
    }

    public int FrameSamples => _frameSamples;
    public bool IsInSpeech => _inSpeech;
    public float CurrentNoiseFloorDbfs => _noiseFloorDbfs;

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
    /// Chiude ed emette eventuale parlato ancora attivo nel buffer (es. allo stop della pipeline).
    /// </summary>
    public VadAudioChunk? Flush()
    {
        if (!_inSpeech || _activeSpeechBuffer.Count == 0)
        {
            return null;
        }

        VadAudioChunk finalChunk = CreateChunk(isFinal: true);
        ResetActiveSpeechState();
        return finalChunk;
    }

    public void Reset()
    {
        _pendingFrameCount = 0;
        _preRollWritePos = 0;
        _preRollFilled = 0;
        _noiseFloorDbfs = -60.0f;
        ResetActiveSpeechState();
    }

    private void ProcessFrame(ReadOnlySpan<float> frame, List<VadAudioChunk> emittedChunks)
    {
        float frameDbfs = ComputeRmsDbfs(frame);
        float adaptiveThreshold = MathF.Min(
            _options.MaxAdaptiveThresholdDbfs,
            MathF.Max(_options.BaseThresholdDbfs, _noiseFloorDbfs + _options.NoiseFloorMarginDb));

        bool isSpeechFrame = frameDbfs >= adaptiveThreshold;

        if (!_inSpeech)
        {
            if (isSpeechFrame)
            {
                _inSpeech = true;
                _sequenceId++;
                _silenceFrames = 0;
                _framesSinceLastInterim = 0;
                _activeSpeechBuffer.Clear();

                AppendPreRollToActiveBuffer();
                AppendFrameToActiveBuffer(frame);

                if (_activeSpeechBuffer.Count >= _maxSegmentSamples)
                {
                    emittedChunks.Add(CreateChunk(isFinal: true));
                    ResetActiveSpeechState();
                }
            }
            else
            {
                // Adattamento lento del rumore di fondo solo durante il silenzio
                _noiseFloorDbfs += _options.NoiseFloorAlpha * (frameDbfs - _noiseFloorDbfs);
                PushToPreRoll(frame);
            }

            return;
        }

        // Siamo in parlato attivo
        AppendFrameToActiveBuffer(frame);
        _framesSinceLastInterim++;

        if (isSpeechFrame)
        {
            _silenceFrames = 0;
        }
        else
        {
            _silenceFrames++;
            _noiseFloorDbfs += (_options.NoiseFloorAlpha * 0.25f) * (frameDbfs - _noiseFloorDbfs);
        }

        // 1. Cap durata massima: forza chiusura IsFinal = true per latenza e RAM costanti
        if (_activeSpeechBuffer.Count >= _maxSegmentSamples)
        {
            emittedChunks.Add(CreateChunk(isFinal: true));
            ResetActiveSpeechState();
            PushToPreRoll(frame);
            return;
        }

        // 2. Hangover di silenzio completato: chiude il segmento come IsFinal = true
        if (_silenceFrames >= _hangoverFrames)
        {
            emittedChunks.Add(CreateChunk(isFinal: true));
            ResetActiveSpeechState();
            PushToPreRoll(frame);
            return;
        }

        // 3. Parlato continuo: emette aggiornamento intermedio (IsFinal = false)
        if (_framesSinceLastInterim >= _interimIntervalFrames)
        {
            emittedChunks.Add(CreateChunk(isFinal: false));
            _framesSinceLastInterim = 0;
        }
    }

    private void PushToPreRoll(ReadOnlySpan<float> frame)
    {
        for (int i = 0; i < frame.Length; i++)
        {
            _preRollBuffer[_preRollWritePos] = frame[i];
            _preRollWritePos++;
            if (_preRollWritePos >= _preRollSamples)
            {
                _preRollWritePos = 0;
            }
        }

        _preRollFilled = Math.Min(_preRollSamples, _preRollFilled + frame.Length);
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
        _framesSinceLastInterim = 0;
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
