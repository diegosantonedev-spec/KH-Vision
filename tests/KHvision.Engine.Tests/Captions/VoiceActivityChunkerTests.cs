using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class VoiceActivityChunkerTests
{
    private const int SampleRate = 16000;

    [Fact]
    public void SilenceOnly_EmitsZeroChunks()
    {
        var chunker = new VoiceActivityChunker();
        var emitted = new List<VadAudioChunk>();

        // 3 seconds of pure silence
        float[] silence = new float[SampleRate * 3];
        chunker.Process(silence, emitted);

        Assert.Empty(emitted);
        Assert.False(chunker.IsInSpeech);
        Assert.Null(chunker.Flush());
    }

    [Fact]
    public void SpeechFollowedByHangoverSilence_EmitsFinalChunkIncludingPreRoll()
    {
        var options = new VoiceActivityChunkerOptions
        {
            PreRollMs = 300,
            HangoverMs = 500,
            InterimEmitIntervalMs = 1500,
            MaxSegmentDurationMs = 7000
        };
        var chunker = new VoiceActivityChunker(options);
        var emitted = new List<VadAudioChunk>();

        // 400ms quiet pre-roll + 800ms speech tone + 600ms silence hangover
        float[] preRoll = GenerateTone(durationMs: 400, amplitude: 0.0002f); // below threshold
        float[] speech = GenerateTone(durationMs: 800, amplitude: 0.25f);    // ~ -15 dBFS
        float[] trailingSilence = new float[SampleRate * 600 / 1000];

        chunker.Process(preRoll, emitted);
        Assert.Empty(emitted);

        chunker.Process(speech, emitted);
        Assert.True(chunker.IsInSpeech);
        Assert.Empty(emitted); // < 1500ms interim threshold

        chunker.Process(trailingSilence, emitted);

        VadAudioChunk finalChunk = Assert.Single(emitted);
        Assert.True(finalChunk.IsFinal);
        Assert.Equal(1, finalChunk.SequenceId);
        Assert.False(chunker.IsInSpeech);

        // Duration should include 300ms pre-roll + 800ms speech + 500ms hangover = ~1.6s
        Assert.InRange(finalChunk.Duration.TotalMilliseconds, 1500, 1700);
    }

    [Fact]
    public void ContinuousSpeech_EmitsInterimChunksAndClosesAtMaxDurationCap()
    {
        var options = new VoiceActivityChunkerOptions
        {
            PreRollMs = 200,
            HangoverMs = 500,
            InterimEmitIntervalMs = 1500,
            MaxSegmentDurationMs = 6500
        };
        var chunker = new VoiceActivityChunker(options);
        var emitted = new List<VadAudioChunk>();

        // Feed 200ms silence then 7.2 seconds of continuous speech
        chunker.Process(new float[SampleRate * 200 / 1000], emitted);
        chunker.Process(GenerateTone(durationMs: 7200, amplitude: 0.3f), emitted);

        var interims = emitted.Where(c => !c.IsFinal).ToList();
        var finals = emitted.Where(c => c.IsFinal).ToList();

        Assert.True(interims.Count >= 3, $"Expected at least 3 interim emissions, got {interims.Count}");
        Assert.Single(finals);

        // Interim chunks share the same SequenceId as the closed segment
        int closedSeq = finals[0].SequenceId;
        Assert.All(interims, c => Assert.Equal(closedSeq, c.SequenceId));

        // Max segment cap respected (~6.5s)
        Assert.InRange(finals[0].Duration.TotalMilliseconds, 6400, 6600);
    }

    [Fact]
    public void DefaultLowLatencyProfile_EmitsFastInterimsAndPreserves300msOverlapOnForcedCut()
    {
        var defaults = new VoiceActivityChunkerOptions();
        Assert.Equal(300, defaults.PreRollMs);
        Assert.Equal(450, defaults.HangoverMs);
        Assert.Equal(450, defaults.MinSpeechDurationMs);
        Assert.Equal(900, defaults.InterimEmitIntervalMs);
        Assert.Equal(4500, defaults.MaxSegmentDurationMs);
        Assert.Equal(300, defaults.ForcedCutOverlapMs);

        var chunker = new VoiceActivityChunker(defaults);
        var emitted = new List<VadAudioChunk>();

        // 300ms silenzio + 5.6s di parlato continuo con campioni identificabili + 500ms silenzio finale (hangover 450ms)
        chunker.Process(new float[SampleRate * 300 / 1000], emitted);
        float[] continuousSpeech = GenerateTone(durationMs: 5600, amplitude: 0.3f, freqHz: 430.0f);
        chunker.Process(continuousSpeech, emitted);
        Assert.True(chunker.IsSpeechActive);

        chunker.Process(new float[SampleRate * 500 / 1000], emitted);
        Assert.False(chunker.IsSpeechActive);

        var finals = emitted.Where(c => c.IsFinal).ToList();
        var interimsSeg1 = emitted.Where(c => !c.IsFinal && c.SequenceId == finals[0].SequenceId).ToList();

        Assert.Equal(2, finals.Count);
        Assert.True(interimsSeg1.Count >= 4, $"Expected >=4 fast interims (~900ms) in 4.5s segment, got {interimsSeg1.Count}");

        // Segmento 1 chiuso al tetto ~4.5s
        Assert.InRange(finals[0].Duration.TotalMilliseconds, 4450, 4600);

        // Segmento 2 deve iniziare esattamente con gli ultimi 300ms (4800 campioni) del segmento 1 (bit-exact!)
        int overlapSamples = chunker.ForcedCutOverlapSamples;
        Assert.Equal(SampleRate * 300 / 1000, overlapSamples);
        Assert.True(finals[1].Samples16kMono.Length > overlapSamples);

        int tailStart = finals[0].Samples16kMono.Length - overlapSamples;
        for (int i = 0; i < overlapSamples; i++)
        {
            Assert.Equal(finals[0].Samples16kMono[tailStart + i], finals[1].Samples16kMono[i]);
        }
    }

    [Fact]
    public void AdaptiveNoiseFloor_RejectsSteadyBackgroundNoiseWhileDetectingNormalSpeech()
    {
        var chunker = new VoiceActivityChunker();
        var emitted = new List<VadAudioChunk>();

        // 6 secondi di rumore di fondo / tappeto musicale costante a -34 dBFS (amplitude ~0.0282)
        float steadyNoiseAmp = (float)(Math.Pow(10.0, -34.0 / 20.0) * Math.Sqrt(2.0));
        chunker.Process(GenerateTone(durationMs: 6000, amplitude: steadyNoiseAmp, freqHz: 250.0f), emitted);

        // Il VAD adattivo deve stabilizzarsi e richiudersi anziché restare bloccato sempre aperto sul rumore costante
        Assert.False(chunker.IsSpeechActive);

        emitted.Clear();

        // Ora arriva parlato reale a -14 dBFS sopra il rumore di fondo + 500 ms di ritorno al rumore di fondo (> hangover 450ms)
        float speechAmp = (float)(Math.Pow(10.0, -14.0 / 20.0) * Math.Sqrt(2.0));
        chunker.Process(GenerateTone(durationMs: 700, amplitude: speechAmp, freqHz: 500.0f), emitted);
        Assert.True(chunker.IsSpeechActive);

        chunker.Process(GenerateTone(durationMs: 500, amplitude: steadyNoiseAmp, freqHz: 250.0f), emitted);
        Assert.False(chunker.IsSpeechActive);
        Assert.Contains(emitted, c => c.IsFinal);
    }

    [Fact]
    public void Hysteresis_Minus22DbSpeechWithWeakMinus33DbSyllables_StaysActiveWithoutPrematureDrop()
    {
        var chunker = new VoiceActivityChunker();
        var emitted = new List<VadAudioChunk>();

        float ampMinus58 = (float)(Math.Pow(10.0, -58.0 / 20.0) * Math.Sqrt(2.0));
        float ampMinus22 = (float)(Math.Pow(10.0, -22.0 / 20.0) * Math.Sqrt(2.0));
        float ampMinus33 = (float)(Math.Pow(10.0, -33.0 / 20.0) * Math.Sqrt(2.0));

        // 1. Silenzio di sala (-58 dBFS) per stabilizzare il noise floor
        chunker.Process(GenerateTone(durationMs: 600, amplitude: ampMinus58, freqHz: 180.0f), emitted);
        Assert.False(chunker.IsSpeechActive);
        Assert.True(chunker.CurrentOpenThresholdDbfs > chunker.CurrentCloseThresholdDbfs);

        // 2. Parlato a -22 dBFS con sillabe deboli che scendono fino a -33 dBFS per 360 ms ciascuna
        chunker.Process(GenerateTone(durationMs: 400, amplitude: ampMinus22, freqHz: 420.0f), emitted);
        Assert.True(chunker.IsSpeechActive);

        chunker.Process(GenerateTone(durationMs: 360, amplitude: ampMinus33, freqHz: 350.0f), emitted);
        Assert.True(chunker.IsSpeechActive, "VAD must NOT drop to IDLE on -33 dBFS weak syllables during -22 dBFS speech");

        chunker.Process(GenerateTone(durationMs: 400, amplitude: ampMinus22, freqHz: 460.0f), emitted);
        Assert.True(chunker.IsSpeechActive);

        chunker.Process(GenerateTone(durationMs: 360, amplitude: ampMinus33, freqHz: 320.0f), emitted);
        Assert.True(chunker.IsSpeechActive);

        chunker.Process(GenerateTone(durationMs: 300, amplitude: ampMinus22, freqHz: 440.0f), emitted);
        Assert.True(chunker.IsSpeechActive);

        // Nessun chunk finale prematuro prima della fine della frase
        Assert.DoesNotContain(emitted, c => c.IsFinal);

        // 3. Pausa finale di silenzio (520 ms > hangover 450 ms) -> chiude un unico segmento coerente
        chunker.Process(GenerateTone(durationMs: 520, amplitude: ampMinus58, freqHz: 180.0f), emitted);
        Assert.False(chunker.IsSpeechActive);

        VadAudioChunk finalChunk = Assert.Single(emitted, c => c.IsFinal);
        Assert.InRange(finalChunk.Duration.TotalMilliseconds, 2450, 2750);
    }

    [Fact]
    public void ShortMicroPuffBelow450ms_IsDiscardedWithoutEmittingChunk()
    {
        var chunker = new VoiceActivityChunker();
        var emitted = new List<VadAudioChunk>();

        float ampMinus20 = (float)(Math.Pow(10.0, -20.0 / 20.0) * Math.Sqrt(2.0));
        chunker.Process(new float[SampleRate * 400 / 1000], emitted);
        chunker.Process(GenerateTone(durationMs: 200, amplitude: ampMinus20, freqHz: 500.0f), emitted);
        chunker.Process(new float[SampleRate * 600 / 1000], emitted);

        Assert.False(chunker.IsSpeechActive);
        Assert.Empty(emitted);
    }

    [Fact]
    public void SuppressInterims_WhenEnabled_SkipsPartialsAndEmitsOnlyFinalChunksWithOverlap()
    {
        var chunker = new VoiceActivityChunker { SuppressInterims = true };
        var emitted = new List<VadAudioChunk>();

        chunker.Process(new float[SampleRate * 300 / 1000], emitted);
        chunker.Process(GenerateTone(durationMs: 5500, amplitude: 0.25f, freqHz: 440.0f), emitted);
        chunker.Process(new float[SampleRate * 500 / 1000], emitted);

        Assert.DoesNotContain(emitted, c => !c.IsFinal);
        var finals = emitted.Where(c => c.IsFinal).ToList();
        Assert.Equal(2, finals.Count);
        Assert.InRange(finals[0].Duration.TotalMilliseconds, 4450, 4600);
    }

    private static float[] GenerateTone(int durationMs, float amplitude, float freqHz = 400.0f)
    {
        int count = SampleRate * durationMs / 1000;
        float[] samples = new float[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = amplitude * MathF.Sin(2.0f * MathF.PI * freqHz * i / SampleRate);
        }

        return samples;
    }
}
