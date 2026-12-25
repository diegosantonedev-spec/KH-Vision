using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class AudioSpeechConditioner16kTests
{
    private const int SampleRate = 16000;

    [Fact]
    public void HighPassFilter_Attenuates30HzRumbleAndPreserves1kHzSpeech()
    {
        var conditionerLow = new AudioSpeechConditioner16k(SampleRate, 85.0);
        float[] rumble30Hz = GenerateSine(freqHz: 30.0, durationMs: 1000, amplitude: 0.5f);
        double inputRmsLow = ComputeRms(rumble30Hz.AsSpan(SampleRate / 4));

        conditionerLow.ProcessHighPassInPlace(rumble30Hz);
        // Misura a regime (dopo transitorio iniziale di 250 ms)
        double outputRmsLow = ComputeRms(rumble30Hz.AsSpan(SampleRate / 4));
        double attenuationDb = 20.0 * Math.Log10(outputRmsLow / inputRmsLow);

        Assert.True(attenuationDb < -14.0, $"Expected >14 dB attenuation at 30 Hz, got {attenuationDb:0.00} dB");

        var conditionerMid = new AudioSpeechConditioner16k(SampleRate, 85.0);
        float[] speech1kHz = GenerateSine(freqHz: 1000.0, durationMs: 1000, amplitude: 0.5f);
        double inputRmsMid = ComputeRms(speech1kHz.AsSpan(SampleRate / 4));

        conditionerMid.ProcessHighPassInPlace(speech1kHz);
        double outputRmsMid = ComputeRms(speech1kHz.AsSpan(SampleRate / 4));
        double midChangeDb = 20.0 * Math.Log10(outputRmsMid / inputRmsMid);

        Assert.InRange(midChangeDb, -0.25, 0.1);
        Assert.InRange(conditionerMid.InputLevelDb, -10.5, -8.0); // 0.5 * 0.7071 => -9.03 dBFS
    }

    [Fact]
    public void NormalizeSpeechChunk_BoostsBroadcastSpeechAtMinus24DbfsTowardMinus12Dbfs()
    {
        var conditioner = new AudioSpeechConditioner16k(SampleRate);

        // Sinusoide 500 Hz con RMS = -24 dBFS -> amplitude = 10^(-24/20) * sqrt(2) = 0.08923
        float ampMinus24 = (float)(Math.Pow(10.0, -24.0 / 20.0) * Math.Sqrt(2.0));
        float[] chunk = GenerateSine(freqHz: 500.0, durationMs: 1000, amplitude: ampMinus24);

        float gainApplied = conditioner.NormalizeSpeechChunkInPlace(chunk);
        double outRms = ComputeRms(chunk);
        double outRmsDb = 20.0 * Math.Log10(outRms);

        Assert.InRange(gainApplied, 3.5f, 4.5f); // ~+12 dB = 3.98x
        Assert.InRange(outRmsDb, -13.0, -11.0);
    }

    [Fact]
    public void NormalizeSpeechChunk_NeverBoostsSilenceAndRespectsPlus20DbCap()
    {
        var conditioner = new AudioSpeechConditioner16k(SampleRate);

        // 1. Silenzio/rumore bassissimo (-70 dBFS): nessun boost (gain == 1.0)
        float ampMinus70 = (float)(Math.Pow(10.0, -70.0 / 20.0) * Math.Sqrt(2.0));
        float[] quietSilence = GenerateSine(freqHz: 400.0, durationMs: 500, amplitude: ampMinus70);
        float gainOnSilence = conditioner.NormalizeSpeechChunkInPlace(quietSilence);

        Assert.Equal(1.0f, gainOnSilence);
        double silenceOutDb = 20.0 * Math.Log10(ComputeRms(quietSilence));
        Assert.True(silenceOutDb < -68.0, $"Silence should stay quiet, got {silenceOutDb:0.0} dBFS");

        // 2. Parlato molto basso (-44 dBFS): guadagno limitato rigidamente al tetto +20 dB (10.0x)
        float ampMinus44 = (float)(Math.Pow(10.0, -44.0 / 20.0) * Math.Sqrt(2.0));
        float[] veryLowSpeech = GenerateSine(freqHz: 600.0, durationMs: 500, amplitude: ampMinus44);
        float gainOnVeryLow = conditioner.NormalizeSpeechChunkInPlace(veryLowSpeech);
        double maxExpectedLinear = Math.Pow(10.0, AudioSpeechConditioner16k.MaxAgcGainDb / 20.0);

        Assert.True(gainOnVeryLow <= maxExpectedLinear + 0.01, $"Gain {gainOnVeryLow} exceeded +20 dB cap");
        double cappedOutDb = 20.0 * Math.Log10(ComputeRms(veryLowSpeech));
        Assert.InRange(cappedOutDb, -25.5, -23.0); // -44 + 20 = -24 dBFS
    }

    [Fact]
    public void SoftLimiter_PreventsClippingEvenOnHotTransients()
    {
        var conditioner = new AudioSpeechConditioner16k(SampleRate);

        // Segnale con picchi estremi oltre 0 dBFS e transienti improvvisi
        float[] hotSignal = GenerateSine(freqHz: 800.0, durationMs: 400, amplitude: 0.15f);
        hotSignal[100] = 3.5f;
        hotSignal[200] = -4.2f;
        hotSignal[300] = float.NaN;

        conditioner.NormalizeSpeechChunkInPlace(hotSignal);

        float maxAbs = 0.0f;
        for (int i = 0; i < hotSignal.Length; i++)
        {
            Assert.True(float.IsFinite(hotSignal[i]));
            float abs = MathF.Abs(hotSignal[i]);
            if (abs > maxAbs)
            {
                maxAbs = abs;
            }
        }

        Assert.True(maxAbs < 1.0f, $"Soft limiter must never clip (>= 1.0f), got peak {maxAbs}");
        Assert.True(maxAbs <= AudioSpeechConditioner16k.SoftLimiterCeiling + 0.001f);
        Assert.Equal(0.0f, hotSignal[300]);
    }

    private static float[] GenerateSine(double freqHz, int durationMs, float amplitude)
    {
        int count = SampleRate * durationMs / 1000;
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / SampleRate));
        }

        return samples;
    }

    private static double ComputeRms(ReadOnlySpan<float> samples)
    {
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            double s = samples[i];
            sumSq += s * s;
        }

        return Math.Sqrt(sumSq / samples.Length);
    }
}
