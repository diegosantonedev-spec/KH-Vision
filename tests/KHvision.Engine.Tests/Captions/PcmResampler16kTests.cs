using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class PcmResampler16kTests
{
    [Fact]
    public void Resample_48kHzStereoTo16kHzMono_ExactLengthAndPreservesSineFrequencyAndAmplitude()
    {
        const int srcRate = 48000;
        const int channels = 2;
        const int durationSeconds = 1;
        const double freqHz = 440.0;
        const float amplitude = 0.8f;

        int srcFrames = srcRate * durationSeconds;
        float[] interleaved = new float[srcFrames * channels];
        for (int i = 0; i < srcFrames; i++)
        {
            float s = amplitude * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / srcRate));
            interleaved[i * 2] = s;
            interleaved[i * 2 + 1] = s;
        }

        var resampler = new PcmResampler16k(srcRate, channels);
        float[] output = new float[resampler.GetMaxOutputSamples(interleaved.Length)];

        int written = resampler.Resample(interleaved, output);

        Assert.Equal(16000, written);

        // Verify peak amplitude preservation (>98% of 0.8f)
        float maxAbs = 0.0f;
        for (int i = 100; i < written - 100; i++)
        {
            float abs = MathF.Abs(output[i]);
            if (abs > maxAbs)
            {
                maxAbs = abs;
            }
        }

        Assert.InRange(maxAbs, amplitude * 0.98f, amplitude * 1.01f);

        // Verify dominant frequency via positive zero-crossings (~440 cycles/sec)
        int risingCrossings = 0;
        for (int i = 1; i < written; i++)
        {
            if (output[i - 1] <= 0.0f && output[i] > 0.0f)
            {
                risingCrossings++;
            }
        }

        Assert.InRange(risingCrossings, 438, 442);
    }

    [Fact]
    public void Resample_44100HzMonoTo16kHzMono_ProducesExpectedSampleCountAndFrequency()
    {
        const int srcRate = 44100;
        const double freqHz = 500.0;
        float[] input = new float[srcRate];
        for (int i = 0; i < srcRate; i++)
        {
            input[i] = 0.75f * MathF.Sin((float)(2.0 * Math.PI * freqHz * i / srcRate));
        }

        var resampler = new PcmResampler16k(srcRate, sourceChannels: 1);
        float[] output = new float[resampler.GetMaxOutputSamples(input.Length)];

        int written = resampler.Resample(input, output);

        Assert.InRange(written, 15999, 16001);

        int risingCrossings = 0;
        for (int i = 1; i < written; i++)
        {
            if (output[i - 1] <= 0.0f && output[i] > 0.0f)
            {
                risingCrossings++;
            }
        }

        Assert.InRange(risingCrossings, 498, 502);
    }

    [Fact]
    public void Resample_SplitAcrossIrregularBuffers_MatchesSinglePassBitExact()
    {
        const int srcRate = 48000;
        const int channels = 2;
        int totalFrames = 12345;
        float[] fullInput = new float[totalFrames * channels];
        for (int i = 0; i < totalFrames; i++)
        {
            float left = 0.6f * MathF.Sin(2.0f * MathF.PI * 330.0f * i / srcRate);
            float right = 0.4f * MathF.Cos(2.0f * MathF.PI * 660.0f * i / srcRate);
            fullInput[i * 2] = left;
            fullInput[i * 2 + 1] = right;
        }

        // Single pass
        var singleResampler = new PcmResampler16k(srcRate, channels);
        float[] singleOut = new float[singleResampler.GetMaxOutputSamples(fullInput.Length)];
        int singleWritten = singleResampler.Resample(fullInput, singleOut);

        // Chunked pass with irregular frame sizes (not multiples of 3)
        var chunkedResampler = new PcmResampler16k(srcRate, channels);
        var chunkedOut = new List<float>(singleWritten);
        int[] frameSteps = [7, 13, 1, 29, 101, 5, 64];
        int frameOffset = 0;
        int stepIdx = 0;
        float[] scratch = new float[512];

        while (frameOffset < totalFrames)
        {
            int frames = Math.Min(frameSteps[stepIdx % frameSteps.Length], totalFrames - frameOffset);
            stepIdx++;

            ReadOnlySpan<float> slice = fullInput.AsSpan(frameOffset * channels, frames * channels);
            int w = chunkedResampler.Resample(slice, scratch);
            for (int i = 0; i < w; i++)
            {
                chunkedOut.Add(scratch[i]);
            }

            frameOffset += frames;
        }

        Assert.Equal(singleWritten, chunkedOut.Count);
        for (int i = 0; i < singleWritten; i++)
        {
            Assert.Equal(singleOut[i], chunkedOut[i], precision: 6);
        }
    }

    [Fact]
    public void Resample_SixChannelInterleavedWithNonFrameAlignedBufferSplits_MatchesSinglePassBitExact()
    {
        const int srcRate = 48000;
        const int channels = 6; // 5.1 USB mixer: 8192 % 6 != 0 -> verifica zero striding shift
        const int totalFrames = 6000;
        float[] fullInput = new float[totalFrames * channels];
        for (int frame = 0; frame < totalFrames; frame++)
        {
            float baseTone = 0.5f * MathF.Sin(2.0f * MathF.PI * 440.0f * frame / srcRate);
            for (int ch = 0; ch < channels; ch++)
            {
                fullInput[frame * channels + ch] = baseTone * (0.5f + 0.1f * ch);
            }
        }

        var singleResampler = new PcmResampler16k(srcRate, channels);
        float[] singleOut = new float[singleResampler.GetMaxOutputSamples(fullInput.Length)];
        int singleWritten = singleResampler.Resample(fullInput, singleOut);

        var splitResampler = new PcmResampler16k(srcRate, channels);
        var splitOut = new List<float>(singleWritten);
        int[] rawSampleSteps = [17, 1, 5, 1001, 253, 8192, 13]; // volontariamente non multipli di 6!
        int sampleOffset = 0;
        int stepIdx = 0;
        float[] scratch = new float[splitResampler.GetMaxOutputSamples(8192)];

        while (sampleOffset < fullInput.Length)
        {
            int count = Math.Min(rawSampleSteps[stepIdx % rawSampleSteps.Length], fullInput.Length - sampleOffset);
            stepIdx++;

            int w = splitResampler.Resample(fullInput.AsSpan(sampleOffset, count), scratch);
            for (int i = 0; i < w; i++)
            {
                splitOut.Add(scratch[i]);
            }

            sampleOffset += count;
        }

        Assert.Equal(singleWritten, splitOut.Count);
        for (int i = 0; i < singleWritten; i++)
        {
            Assert.Equal(singleOut[i], splitOut[i], precision: 6);
        }
    }
}
