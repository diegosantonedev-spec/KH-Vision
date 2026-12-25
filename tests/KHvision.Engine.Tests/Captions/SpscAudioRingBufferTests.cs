using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class SpscAudioRingBufferTests
{
    [Fact]
    public void WriteAndRead_WrapAround_PreservesExactOrderAndValues()
    {
        var rb = new SpscAudioRingBuffer(capacitySamples: 1024, sampleRate: 48000, channels: 2);
        Assert.Equal(1024, rb.Capacity);

        float[] chunk1 = Enumerable.Range(0, 700).Select(i => (float)i).ToArray();
        Assert.Equal(700, rb.Write(chunk1));
        Assert.Equal(700, rb.AvailableToRead);

        float[] out1 = new float[500];
        Assert.Equal(500, rb.Read(out1));
        for (int i = 0; i < 500; i++)
        {
            Assert.Equal((float)i, out1[i]);
        }

        Assert.Equal(200, rb.AvailableToRead);

        // Second write wraps around index 1024 -> 0
        float[] chunk2 = Enumerable.Range(700, 800).Select(i => (float)i).ToArray();
        Assert.Equal(800, rb.Write(chunk2));
        Assert.Equal(1000, rb.AvailableToRead);
        Assert.Equal(0, rb.DroppedSamples);

        float[] out2 = new float[1000];
        Assert.Equal(1000, rb.Read(out2));
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal((float)(500 + i), out2[i]);
        }

        Assert.Equal(0, rb.AvailableToRead);
    }

    [Fact]
    public void Write_WhenFull_DropsNewestAndTracksDroppedSamplesWithoutBlocking()
    {
        var rb = new SpscAudioRingBuffer(capacitySamples: 1024);

        float[] first = Enumerable.Range(1, 900).Select(i => (float)i).ToArray();
        Assert.Equal(900, rb.Write(first));

        // Only 124 slots remain; writing 300 writes 124 and drops 176 newest samples
        float[] overflow = Enumerable.Range(901, 300).Select(i => (float)i).ToArray();
        int written = rb.Write(overflow);

        Assert.Equal(124, written);
        Assert.Equal(176, rb.DroppedSamples);
        Assert.Equal(1024, rb.AvailableToRead);

        // Additional write while completely full drops all samples
        Assert.Equal(0, rb.Write(new float[50]));
        Assert.Equal(226, rb.DroppedSamples);

        // Existing buffered samples remain intact
        float[] readBack = new float[1024];
        Assert.Equal(1024, rb.Read(readBack));
        for (int i = 0; i < 1024; i++)
        {
            Assert.Equal((float)(i + 1), readBack[i]);
        }
    }

    [Fact]
    public async Task ConcurrentProducerConsumer_TransfersOrderedSequenceWithoutCorruption()
    {
        const int totalSamples = 200_000;
        var rb = new SpscAudioRingBuffer(capacitySamples: 4096);

        var producer = Task.Run(() =>
        {
            float[] block = new float[257]; // prime block size to stress wrap boundaries
            int sent = 0;
            while (sent < totalSamples)
            {
                int count = Math.Min(block.Length, totalSamples - sent);
                for (int i = 0; i < count; i++)
                {
                    block[i] = sent + i;
                }

                int offset = 0;
                while (offset < count)
                {
                    int w = rb.Write(block.AsSpan(offset, count - offset));
                    if (w > 0)
                    {
                        offset += w;
                    }
                    else
                    {
                        Thread.SpinWait(16);
                    }
                }

                sent += count;
            }
        });

        var consumer = Task.Run(() =>
        {
            float[] readBuf = new float[313]; // different prime size
            int received = 0;
            while (received < totalSamples)
            {
                int r = rb.Read(readBuf);
                if (r == 0)
                {
                    Thread.SpinWait(16);
                    continue;
                }

                for (int i = 0; i < r; i++)
                {
                    Assert.Equal((float)(received + i), readBuf[i]);
                }

                received += r;
            }
        });

        await Task.WhenAll(producer, consumer);
        Assert.Equal(0, rb.AvailableToRead);
    }

    [Fact]
    public void Write_MultiChannelOverflow_PreservesWholeFrameAlignmentWithoutChannelStrideShift()
    {
        // Capacità 1024 con 6 canali: 1024 % 6 == 4 -> un overflow naive spezzerebbe un frame spostando i canali!
        var rb = new SpscAudioRingBuffer(capacitySamples: 1024, sampleRate: 48000, channels: 6);

        // Scrivi 170 frame completi (1020 campioni): restano 4 slot liberi (< 1 frame da 6 canali)
        float[] initial = new float[170 * 6];
        for (int i = 0; i < initial.Length; i++)
        {
            initial[i] = i;
        }

        Assert.Equal(1020, rb.Write(initial));

        // Scrivere 2 nuovi frame (12 campioni) quando ci sono solo 4 slot liberi deve droppare tutti i 12 campioni
        // anziché scrivere 4/6 di un frame!
        float[] overflowFrames = new float[12];
        int written = rb.Write(overflowFrames);
        Assert.Equal(0, written);
        Assert.Equal(12, rb.DroppedSamples);
        Assert.Equal(1020, rb.AvailableToRead);
        Assert.Equal(0, rb.AvailableToRead % 6);
    }
}
