using KHvision.Core.Interfaces;

namespace KHvision.Engine.Audio;

/// <summary>
/// Interfaccia interna per feed audio che mantengono due buffer indipendenti per PGM e PVW
/// (impedisce che i due bus WASAPI consumino campioni dallo stesso ring-buffer).
/// </summary>
internal interface IDualBusAudioSourceFeed : IAudioSourceFeed
{
    IAudioSourceFeed ProgramFeed { get; }
    IAudioSourceFeed PreviewFeed { get; }
}

/// <summary>
/// Sorgente silenziosa digitale pura (usata da SAFE SLATE e immagini statiche).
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
public sealed class SineTestToneSourceFeed(string sourceId) : IAudioSourceFeed
{
    private const double FrequencyHz = 1000.0;
    private const float ReferenceAmplitude = 0.1f; // -20.0 dBFS esatti

    private double _phaseRadians;
    private float _currentEnvelope;

    public string SourceId { get; } = sourceId;

    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        float targetEnv = isTestToneEnabled ? 1.0f : 0.0f;

        if (!isTestToneEnabled && _currentEnvelope <= 0.00001f)
        {
            _currentEnvelope = 0.0f;
            Array.Clear(buffer, offset, sampleCount);
            return;
        }

        double phaseStep = (2.0 * Math.PI * FrequencyHz) / sampleRate;
        float rampStep = 1.0f / Math.Max(1.0f, sampleRate * 0.010f);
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
