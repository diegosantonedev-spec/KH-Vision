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
