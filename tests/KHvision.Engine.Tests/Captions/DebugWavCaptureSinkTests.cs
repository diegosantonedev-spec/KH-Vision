using System.Buffers.Binary;
using System.Text;
using KHvision.Core.Captions;
using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class DebugWavCaptureSinkTests : IDisposable
{
    private readonly string _tempDir;

    public DebugWavCaptureSinkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"khv-debug-wav-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignora cleanup temp
        }
    }

    [Fact]
    public void WriteWav16kMono_WritesValidRiffWaveHeaderAndExactPcm16Samples()
    {
        float[] samples = [0.0f, 0.5f, -0.5f, 1.0f, -1.0f, 2.5f, -3.0f, float.NaN];
        using var ms = new MemoryStream();

        DebugWavCaptureSink.WriteWav16kMono(ms, samples);

        byte[] bytes = ms.ToArray();
        int expectedDataBytes = samples.Length * 2;
        Assert.Equal(44 + expectedDataBytes, bytes.Length);

        // Verifica header RIFF/WAVE PCM 16-bit 16 kHz mono
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal(36 + expectedDataBytes, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4, 4)));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(bytes, 12, 4));
        Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(16, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(20, 2)));     // PCM
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(22, 2)));     // Mono
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24, 4))); // 16 kHz
        Assert.Equal(32000, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(28, 4))); // ByteRate
        Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(32, 2)));     // BlockAlign
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(34, 2)));    // BitsPerSample
        Assert.Equal("data", Encoding.ASCII.GetString(bytes, 36, 4));
        Assert.Equal(expectedDataBytes, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(40, 4)));

        // Verifica campioni int16 LE
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44, 2)));
        Assert.InRange(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(46, 2)), 16383, 16384);
        Assert.InRange(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(48, 2)), -16384, -16383);
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(50, 2)));
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(52, 2)));
        Assert.Equal(32767, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(54, 2)));  // Clamped +2.5
        Assert.Equal(-32767, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(56, 2))); // Clamped -3.0
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(58, 2)));      // Sanitized NaN
    }

    [Fact]
    public async Task CaptureDebugAudioSampleAsync_RecordsPostResamplerConditioned16kMonoWav()
    {
        string modelPath = Path.Combine(_tempDir, CaptionModelCatalog.BaseQ51.FileName);
        File.WriteAllBytes(
            modelPath,
            CaptionModelManagerTests.CreateFakeGgmlPayload(GgmlModelValidator.MagicGgml, 1024 * 1024 + 64));

        string wavOutputPath = Path.Combine(_tempDir, "logs", "captions-debug-16k.wav");
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var tap = new TestTapSource();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => new DummyTranscriber(),
            programAudioTapSource: tap,
            timeProvider: clock,
            debugWavOutputPath: wavOutputPath);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        Task<string> captureTask = pipeline.CaptureDebugAudioSampleAsync(TimeSpan.FromMilliseconds(250));

        // Alimenta 400 ms di sinusoide 440 Hz stereo a 48 kHz nel tap audio
        int frames48k = 48000 * 400 / 1000;
        float[] stereo48k = new float[frames48k * 2];
        for (int i = 0; i < frames48k; i++)
        {
            float s = 0.4f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 48000.0f);
            stereo48k[i * 2] = s;
            stereo48k[i * 2 + 1] = s;
        }

        tap.AttachedBuffer!.Write(stereo48k);

        for (int step = 0; step < 20 && !captureTask.IsCompleted; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        string savedPath = await captureTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(Path.GetFullPath(wavOutputPath), savedPath);
        Assert.True(File.Exists(savedPath));

        byte[] fileBytes = await File.ReadAllBytesAsync(savedPath);
        int expectedSamples = 16000 * 250 / 1000; // 4000 campioni
        Assert.Equal(44 + expectedSamples * 2, fileBytes.Length);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(fileBytes, 0, 4));
        Assert.Equal(16000, BinaryPrimitives.ReadInt32LittleEndian(fileBytes.AsSpan(24, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(fileBytes.AsSpan(22, 2)));
        Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(fileBytes.AsSpan(34, 2)));

        // Verifica segnale non nullo e frequenza preservata (~110 cicli in 250 ms a 440 Hz)
        int risingCrossings = 0;
        short prev = 0;
        for (int i = 0; i < expectedSamples; i++)
        {
            short curr = BinaryPrimitives.ReadInt16LittleEndian(fileBytes.AsSpan(44 + i * 2, 2));
            if (i > 0 && prev <= 0 && curr > 0)
            {
                risingCrossings++;
            }

            prev = curr;
        }

        Assert.InRange(risingCrossings, 106, 114);
    }

    private sealed class TestTapSource : ICaptionAudioTapSource
    {
        public int ProgramSampleRate => 48000;
        public int ProgramChannels => 2;
        public SpscAudioRingBuffer? AttachedBuffer { get; private set; }
        public void AttachCaptionAudioTap(SpscAudioRingBuffer? ringBuffer) => AttachedBuffer = ringBuffer;
    }

    private sealed class DummyTranscriber : ISpeechTranscriber
    {
        public CaptionPipelineStatus Status { get; private set; } = CaptionPipelineStatus.Disabled;
        public event EventHandler<CaptionSegment>? SegmentReceived { add { } remove { } }
        public event EventHandler<CaptionPipelineStatus>? StatusChanged { add { } remove { } }
        public Task StartAsync(CaptionsSettings settings, IReadOnlyList<string>? glossaryHints, CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Running;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Disabled;
            return Task.CompletedTask;
        }

        public ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
