namespace KHvision.Engine.Captions;

/// <summary>
/// Condizionamento segnale vocale a 16 kHz mono sul thread background (a valle di PcmResampler16k, zero impatto WASAPI):
/// 1. Filtro passa-alto Butterworth 2° ordine (~85 Hz) per rimuovere rimbombi di sala, colpi sul microfono e sub-bassi musicali.
/// 2. Telemetria live del livello di ingresso in dBFS (post-HPF, pre-AGC) per diagnosticare microfoni bassi o saturi.
/// 3. Normalizzazione RMS/Peak dolce (AGC per chunk parlato) verso ~-12 dBFS con tetto di guadagno massimo +20 dB,
///    silence gate (mai amplificare silenzio a rumore bianco) e soft limiter a -1 dBFS anti-clipping.
/// </summary>
public sealed class AudioSpeechConditioner16k
{
    public const int DefaultSampleRate = PcmResampler16k.TargetSampleRate;
    public const double DefaultHighPassCutoffHz = 85.0;
    public const double TargetSpeechRmsDbfs = -12.0;
    public const double MaxAgcGainDb = 20.0;
    public const double MinAgcGainDb = -12.0;
    public const double SilenceGateDbfs = -55.0;
    public const double ActiveFrameGateDbfs = -50.0;
    public const double SilenceFloorDbfs = -96.0;

    /// <summary>
    /// Soglia soft limiter: -1.0 dBFS (~0.89125f).
    /// </summary>
    public const float SoftLimiterThreshold = 0.89125094f;

    /// <summary>
    /// Tetto asintotico del soft limiter (&lt; 1.0f per prevenire qualsiasi clipping).
    /// </summary>
    public const float SoftLimiterCeiling = 0.985f;

    // Coefficienti biquad Direct Form II Transposed (double per massima stabilità numerica a fc/Fs = 85/16000)
    private readonly double _b0;
    private readonly double _b1;
    private readonly double _b2;
    private readonly double _a1;
    private readonly double _a2;

    private double _z1;
    private double _z2;

    private double _smoothedInputLevelDb = SilenceFloorDbfs;
    private long _publishedInputLevelDbBits = BitConverter.DoubleToInt64Bits(SilenceFloorDbfs);

    public AudioSpeechConditioner16k(
        int sampleRate = DefaultSampleRate,
        double highPassCutoffHz = DefaultHighPassCutoffHz)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        SampleRate = sampleRate;
        HighPassCutoffHz = Math.Clamp(highPassCutoffHz, 20.0, sampleRate * 0.25);

        // Butterworth 2nd-order High-Pass Filter (Q = 1 / sqrt(2))
        double w0 = 2.0 * Math.PI * HighPassCutoffHz / SampleRate;
        double cosW0 = Math.Cos(w0);
        double sinW0 = Math.Sin(w0);
        double alpha = sinW0 / Math.Sqrt(2.0); // sin(w0) / (2 * Q), con Q = 1/sqrt(2) -> 2*Q = sqrt(2)

        double a0 = 1.0 + alpha;
        _b0 = ((1.0 + cosW0) * 0.5) / a0;
        _b1 = -(1.0 + cosW0) / a0;
        _b2 = ((1.0 + cosW0) * 0.5) / a0;
        _a1 = (-2.0 * cosW0) / a0;
        _a2 = (1.0 - alpha) / a0;
    }

    public int SampleRate { get; }
    public double HighPassCutoffHz { get; }

    /// <summary>
    /// Livello di ingresso live in dBFS (post-HPF 85 Hz, pre-AGC), leggibile lock-free da qualsiasi thread.
    /// </summary>
    public double InputLevelDb => BitConverter.Int64BitsToDouble(Volatile.Read(ref _publishedInputLevelDbBits));

    public void Reset()
    {
        _z1 = 0.0;
        _z2 = 0.0;
        _smoothedInputLevelDb = SilenceFloorDbfs;
        Volatile.Write(ref _publishedInputLevelDbBits, BitConverter.DoubleToInt64Bits(SilenceFloorDbfs));
    }

    /// <summary>
    /// Applica in-place il filtro passa-alto IIR 2° ordine (~85 Hz) allo stream continuo 16 kHz mono
    /// e aggiorna la telemetria live InputLevelDb. Zero allocazioni.
    /// </summary>
    public double ProcessHighPassInPlace(Span<float> samples16kMono)
    {
        if (samples16kMono.IsEmpty)
        {
            return InputLevelDb;
        }

        double sumSq = 0.0;
        double b0 = _b0;
        double b1 = _b1;
        double b2 = _b2;
        double a1 = _a1;
        double a2 = _a2;
        double z1 = _z1;
        double z2 = _z2;

        for (int i = 0; i < samples16kMono.Length; i++)
        {
            float raw = samples16kMono[i];
            double x = float.IsFinite(raw) ? raw : 0.0;

            double y = b0 * x + z1;
            z1 = b1 * x - a1 * y + z2;
            z2 = b2 * x - a2 * y;

            // Previene denormali su lunghi periodi di silenzio digitale puro
            if (Math.Abs(z1) < 1e-24) z1 = 0.0;
            if (Math.Abs(z2) < 1e-24) z2 = 0.0;

            float outSample = (float)y;
            samples16kMono[i] = outSample;
            sumSq += y * y;
        }

        _z1 = z1;
        _z2 = z2;

        double rms = Math.Sqrt(sumSq / samples16kMono.Length);
        double blockDb = rms <= 1e-9
            ? SilenceFloorDbfs
            : Math.Clamp(20.0 * Math.Log10(rms), SilenceFloorDbfs, 0.0);

        // Smoothing asimmetrico per telemetria UI stabile: attacco veloce, rilascio moderato (~200 ms)
        double blockDurationSec = (double)samples16kMono.Length / SampleRate;
        double alpha = blockDb > _smoothedInputLevelDb
            ? 1.0 - Math.Exp(-blockDurationSec / 0.035)
            : 1.0 - Math.Exp(-blockDurationSec / 0.220);
        alpha = Math.Clamp(alpha, 0.05, 1.0);

        _smoothedInputLevelDb += alpha * (blockDb - _smoothedInputLevelDb);
        double clampedLevel = Math.Clamp(_smoothedInputLevelDb, SilenceFloorDbfs, 0.0);
        Volatile.Write(ref _publishedInputLevelDbBits, BitConverter.DoubleToInt64Bits(clampedLevel));
        return clampedLevel;
    }

    /// <summary>
    /// Normalizza in-place un chunk vocale segmentato dal VAD portando il parlato tipico broadcast
    /// (-28..-18 dBFS) verso ~-12 dBFS, con tetto guadagno +20 dB, silence gate e soft limiter a -1 dBFS.
    /// Restituisce il guadagno lineare applicato.
    /// </summary>
    public float NormalizeSpeechChunkInPlace(Span<float> speechChunk16kMono)
    {
        if (speechChunk16kMono.IsEmpty)
        {
            return 1.0f;
        }

        double speechRmsDb = ComputeActiveSpeechRmsDbfs(speechChunk16kMono, SampleRate);
        float linearGain = 1.0f;

        if (speechRmsDb > SilenceGateDbfs)
        {
            double desiredGainDb = Math.Clamp(
                TargetSpeechRmsDbfs - speechRmsDb,
                MinAgcGainDb,
                MaxAgcGainDb);
            linearGain = (float)Math.Pow(10.0, desiredGainDb / 20.0);
        }

        for (int i = 0; i < speechChunk16kMono.Length; i++)
        {
            float raw = speechChunk16kMono[i];
            float scaled = float.IsFinite(raw) ? raw * linearGain : 0.0f;
            speechChunk16kMono[i] = ApplySoftLimiter(scaled);
        }

        return linearGain;
    }

    /// <summary>
    /// Soft limiter continuo C1 con ginocchio a -1 dBFS (0.89125) e tetto asintotico &lt; 1.0f.
    /// Trasparente sotto soglia, previene qualsiasi hard clipping sopra -1 dBFS.
    /// </summary>
    public static float ApplySoftLimiter(float sample)
    {
        if (!float.IsFinite(sample))
        {
            return 0.0f;
        }

        float abs = MathF.Abs(sample);
        if (abs <= SoftLimiterThreshold)
        {
            return sample;
        }

        const double headroom = SoftLimiterCeiling - SoftLimiterThreshold;
        double excess = abs - SoftLimiterThreshold;
        double limited = SoftLimiterThreshold + headroom * Math.Tanh(excess / headroom);
        return sample < 0.0f ? (float)-limited : (float)limited;
    }

    /// <summary>
    /// Calcola l'RMS del parlato attivo su finestre da 20 ms escludendo eventuale pre-roll/hangover silenzioso,
    /// così l'AGC stima il livello reale della voce senza sovra-amplificare brevi enunciati.
    /// </summary>
    internal static double ComputeActiveSpeechRmsDbfs(ReadOnlySpan<float> samples, int sampleRate)
    {
        int frameLen = Math.Max(160, sampleRate / 50); // 20 ms
        double activeSumSq = 0.0;
        int activeCount = 0;
        double totalSumSq = 0.0;

        int offset = 0;
        while (offset < samples.Length)
        {
            int count = Math.Min(frameLen, samples.Length - offset);
            double frameSumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                float s = samples[offset + i];
                if (float.IsFinite(s))
                {
                    frameSumSq += (double)s * s;
                }
            }

            totalSumSq += frameSumSq;
            double frameRms = Math.Sqrt(frameSumSq / count);
            double frameDb = frameRms <= 1e-9 ? SilenceFloorDbfs : 20.0 * Math.Log10(frameRms);
            if (frameDb >= ActiveFrameGateDbfs)
            {
                activeSumSq += frameSumSq;
                activeCount += count;
            }

            offset += count;
        }

        double effectiveRms = activeCount > 0
            ? Math.Sqrt(activeSumSq / activeCount)
            : Math.Sqrt(totalSumSq / samples.Length);

        if (effectiveRms <= 1e-9)
        {
            return SilenceFloorDbfs;
        }

        return Math.Clamp(20.0 * Math.Log10(effectiveRms), SilenceFloorDbfs, 0.0);
    }
}
