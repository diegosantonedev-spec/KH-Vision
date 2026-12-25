namespace KHvision.Engine.Captions;

/// <summary>
/// Resampler streaming PCM float interleaved -> 16.000 Hz mono float per Whisper:
/// - Downsampling continuo via integrazione a finestra box (anti-alias naturale; per 48kHz->16kHz è media esatta 3:1)
/// - Upsampling continuo via interpolazione lineare per ingressi &lt; 16 kHz
/// - Stato continuo tra buffer spezzati (zero click ai bordi, bit-exact rispetto a blocchi unici)
/// - Zero allocazioni durante Resample().
/// </summary>
public sealed class PcmResampler16k
{
    public const int TargetSampleRate = 16000;

    private readonly double _step;
    private readonly float _invChannels;

    // Buffer di carry-over per eventuali campioni residui < SourceChannels tra blocchi spezzati
    // (evita qualsiasi sfasamento di stride anche su sorgenti 3ch/6ch o letture non allineate).
    private readonly float[] _partialFrame;
    private int _partialFrameCount;

    // Stato continuo per downsampling / 1:1 (integrazione box frazionaria)
    private double _accumSum;
    private double _accumWeight;

    // Stato continuo per upsampling lineare (< 16 kHz)
    private double _upPhase;
    private float _prevMonoSample;
    private bool _hasPrevMonoSample;

    public PcmResampler16k(int sourceSampleRate, int sourceChannels)
    {
        if (sourceSampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceSampleRate));
        }

        if (sourceChannels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannels));
        }

        SourceSampleRate = sourceSampleRate;
        SourceChannels = sourceChannels;
        _step = (double)sourceSampleRate / TargetSampleRate;
        _invChannels = 1.0f / sourceChannels;
        _partialFrame = sourceChannels > 1 ? new float[sourceChannels] : [];
    }

    public int SourceSampleRate { get; }
    public int SourceChannels { get; }

    /// <summary>
    /// Calcola il numero massimo conservativo di campioni 16kHz mono producibili per un blocco interleaved in ingresso.
    /// </summary>
    public int GetMaxOutputSamples(int interleavedInputSampleCount)
    {
        if (interleavedInputSampleCount <= 0)
        {
            return 0;
        }

        int inputFrames = (interleavedInputSampleCount + SourceChannels - 1) / SourceChannels;
        return (int)Math.Ceiling(inputFrames / _step) + 4;
    }

    public void Reset()
    {
        _partialFrameCount = 0;
        _accumSum = 0.0;
        _accumWeight = 0.0;
        _upPhase = 0.0;
        _prevMonoSample = 0.0f;
        _hasPrevMonoSample = false;
    }

    /// <summary>
    /// Converte campioni PCM float interleaved nel formato 16.000 Hz mono float.
    /// Restituisce il numero effettivo di campioni scritti in <paramref name="destination16kMono"/>.
    /// </summary>
    public int Resample(ReadOnlySpan<float> interleavedInput, Span<float> destination16kMono)
    {
        if (interleavedInput.IsEmpty || destination16kMono.IsEmpty)
        {
            return 0;
        }

        int outIndex = 0;
        int inputOffset = 0;

        // 1. Completa eventuale frame parziale rimasto dal blocco precedente (zero allocazioni)
        if (_partialFrameCount > 0)
        {
            int needed = SourceChannels - _partialFrameCount;
            int toCopy = Math.Min(needed, interleavedInput.Length);
            interleavedInput.Slice(0, toCopy).CopyTo(_partialFrame.AsSpan(_partialFrameCount, toCopy));
            _partialFrameCount += toCopy;
            inputOffset += toCopy;

            if (_partialFrameCount < SourceChannels)
            {
                return 0;
            }

            float completedMono = ComputeMonoFromSpan(_partialFrame);
            _partialFrameCount = 0;
            outIndex += ProcessSingleMonoFrame(completedMono, destination16kMono.Slice(outIndex));
        }

        ReadOnlySpan<float> remainingInput = interleavedInput.Slice(inputOffset);
        int inputFrames = remainingInput.Length / SourceChannels;
        int consumedSamples = inputFrames * SourceChannels;

        if (inputFrames > 0 && outIndex < destination16kMono.Length)
        {
            Span<float> remainingOut = destination16kMono.Slice(outIndex);
            if (SourceSampleRate == TargetSampleRate)
            {
                outIndex += ResampleDirectMono(remainingInput, inputFrames, remainingOut);
            }
            else if (SourceSampleRate > TargetSampleRate)
            {
                outIndex += DownsampleBoxContinuous(remainingInput, inputFrames, remainingOut);
            }
            else
            {
                outIndex += UpsampleLinearContinuous(remainingInput, inputFrames, remainingOut);
            }
        }

        // 2. Conserva eventuale coda < SourceChannels per il blocco successivo
        int trailingSamples = remainingInput.Length - consumedSamples;
        if (trailingSamples > 0 && _partialFrame.Length >= trailingSamples)
        {
            remainingInput.Slice(consumedSamples, trailingSamples).CopyTo(_partialFrame.AsSpan(0, trailingSamples));
            _partialFrameCount = trailingSamples;
        }

        return outIndex;
    }

    private int ProcessSingleMonoFrame(float mono, Span<float> output)
    {
        if (output.IsEmpty)
        {
            return 0;
        }

        if (SourceSampleRate == TargetSampleRate)
        {
            output[0] = mono;
            return 1;
        }

        if (SourceSampleRate > TargetSampleRate)
        {
            const double epsilon = 1e-12;
            int outIndex = 0;
            double remaining = 1.0;

            while (remaining > epsilon)
            {
                double needed = _step - _accumWeight;
                if (remaining + epsilon >= needed)
                {
                    _accumSum += mono * needed;
                    if (outIndex < output.Length)
                    {
                        output[outIndex++] = (float)(_accumSum / _step);
                    }

                    _accumSum = 0.0;
                    _accumWeight = 0.0;
                    remaining -= needed;
                }
                else
                {
                    _accumSum += mono * remaining;
                    _accumWeight += remaining;
                    remaining = 0.0;
                }
            }

            return outIndex;
        }

        if (!_hasPrevMonoSample)
        {
            _prevMonoSample = mono;
            _hasPrevMonoSample = true;
            output[0] = mono;
            _upPhase = _step;
            return 1;
        }

        int upOut = 0;
        while (_upPhase < 1.0 && upOut < output.Length)
        {
            float t = (float)_upPhase;
            output[upOut++] = _prevMonoSample + (mono - _prevMonoSample) * t;
            _upPhase += _step;
        }

        _upPhase -= 1.0;
        _prevMonoSample = mono;
        return upOut;
    }

    private float ComputeMonoFromSpan(ReadOnlySpan<float> singleFrame)
    {
        if (SourceChannels == 1)
        {
            return singleFrame[0];
        }

        if (SourceChannels == 2)
        {
            return (singleFrame[0] + singleFrame[1]) * 0.5f;
        }

        float sum = 0.0f;
        for (int ch = 0; ch < SourceChannels; ch++)
        {
            sum += singleFrame[ch];
        }

        return sum * _invChannels;
    }

    private int ResampleDirectMono(ReadOnlySpan<float> input, int inputFrames, Span<float> output)
    {
        int count = Math.Min(inputFrames, output.Length);
        if (SourceChannels == 1)
        {
            input.Slice(0, count).CopyTo(output);
            return count;
        }

        for (int frame = 0; frame < count; frame++)
        {
            output[frame] = ReadMonoFrame(input, frame);
        }

        return count;
    }

    private int DownsampleBoxContinuous(ReadOnlySpan<float> input, int inputFrames, Span<float> output)
    {
        const double epsilon = 1e-12;
        int outIndex = 0;

        for (int frame = 0; frame < inputFrames; frame++)
        {
            double mono = ReadMonoFrame(input, frame);
            double remaining = 1.0;

            while (remaining > epsilon)
            {
                double needed = _step - _accumWeight;
                if (remaining + epsilon >= needed)
                {
                    _accumSum += mono * needed;
                    if (outIndex < output.Length)
                    {
                        output[outIndex++] = (float)(_accumSum / _step);
                    }

                    _accumSum = 0.0;
                    _accumWeight = 0.0;
                    remaining -= needed;
                }
                else
                {
                    _accumSum += mono * remaining;
                    _accumWeight += remaining;
                    remaining = 0.0;
                }
            }
        }

        return outIndex;
    }

    private int UpsampleLinearContinuous(ReadOnlySpan<float> input, int inputFrames, Span<float> output)
    {
        int outIndex = 0;

        for (int frame = 0; frame < inputFrames; frame++)
        {
            float current = ReadMonoFrame(input, frame);
            if (!_hasPrevMonoSample)
            {
                _prevMonoSample = current;
                _hasPrevMonoSample = true;
                if (outIndex < output.Length)
                {
                    output[outIndex++] = current;
                }

                _upPhase = _step;
                continue;
            }

            while (_upPhase < 1.0 && outIndex < output.Length)
            {
                float t = (float)_upPhase;
                output[outIndex++] = _prevMonoSample + (current - _prevMonoSample) * t;
                _upPhase += _step;
            }

            _upPhase -= 1.0;
            _prevMonoSample = current;
        }

        return outIndex;
    }

    private float ReadMonoFrame(ReadOnlySpan<float> interleaved, int frameIndex)
    {
        int baseIdx = frameIndex * SourceChannels;
        if (SourceChannels == 1)
        {
            return interleaved[baseIdx];
        }

        if (SourceChannels == 2)
        {
            return (interleaved[baseIdx] + interleaved[baseIdx + 1]) * 0.5f;
        }

        float sum = 0.0f;
        for (int ch = 0; ch < SourceChannels; ch++)
        {
            sum += interleaved[baseIdx + ch];
        }

        return sum * _invChannels;
    }
}
