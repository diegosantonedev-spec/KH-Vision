namespace KHvision.Engine.Audio;

/// <summary>
/// Contratto modulare di un feed audio 32-bit IEEE Float Stereo (48.000 Hz).
/// Progettato per zero allocazioni nel thread audio e pronto per i feed reali di Fase 4 (FFmpeg/WGC/Capture).
/// </summary>
public interface IAudioSourceFeed
{
    string SourceId { get; }

    /// <summary>
    /// Riempie il buffer stereo interleaved con <paramref name="sampleCount"/> campioni float (frame * 2).
    /// </summary>
    void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled);
}

/// <summary>
/// Sorgente silenziosa digitale pura (usata da SAFE SLATE).
/// </summary>
public sealed class SilenceSourceFeed(string sourceId) : IAudioSourceFeed
{
    public string SourceId { get; } = sourceId;

    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        Array.Clear(buffer, offset, sampleCount);
    }
}

/// <summary>
/// Generatore sinusoidale di riferimento broadcast 1 kHz stereo a -20 dBFS (associato a TEST BARS).
/// Attivo esclusivamente quando <c>isTestToneEnabled == true</c>, con rampa anti-click (~10ms).
/// </summary>
public sealed class SineTestToneSourceFeed : IAudioSourceFeed
{
    private const double FrequencyHz = 1000.0;
    private const float ReferenceAmplitude = 0.1f; // -20.0 dBFS esatti (10^(-20/20))

    // Stato di fase indipendente per chiamante (ogni istanza ha la propria fase continua senza salti)
    private double _phaseRadians;
    private float _currentEnvelope;

    public SineTestToneSourceFeed(string sourceId)
    {
        SourceId = sourceId;
    }

    public string SourceId { get; }

    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        float targetEnv = isTestToneEnabled ? 1.0f : 0.0f;

        // Fast-path silenzio puro se il tono è spento e la rampa è già arrivata a zero
        if (!isTestToneEnabled && _currentEnvelope <= 0.00001f)
        {
            _currentEnvelope = 0.0f;
            Array.Clear(buffer, offset, sampleCount);
            return;
        }

        double phaseStep = (2.0 * Math.PI * FrequencyHz) / sampleRate;
        float rampStep = 1.0f / Math.Max(1.0f, sampleRate * 0.010f); // ~10ms click-free
        int frames = sampleCount / 2;

        for (int i = 0; i < frames; i++)
        {
            if (_currentEnvelope < targetEnv)
            {
                _currentEnvelope = Math.Min(targetEnv, _currentEnvelope + rampStep);
            }
            else if (_currentEnvelope > targetEnv)
            {
                _currentEnvelope = Math.Max(targetEnv, _currentEnvelope - rampStep);
            }

            float sample = (float)Math.Sin(_phaseRadians) * ReferenceAmplitude * _currentEnvelope;
            _phaseRadians += phaseStep;
            if (_phaseRadians >= 2.0 * Math.PI)
            {
                _phaseRadians -= 2.0 * Math.PI;
            }

            int idx = offset + i * 2;
            buffer[idx] = sample;
            buffer[idx + 1] = sample;
        }
    }
}
