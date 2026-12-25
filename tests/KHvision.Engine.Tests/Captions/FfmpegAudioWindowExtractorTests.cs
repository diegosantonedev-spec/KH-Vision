using System.Buffers.Binary;
using KHvision.Core.Interfaces;
using KHvision.Engine.Captions;
using KHvision.Engine.Video;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class FfmpegAudioWindowExtractorTests : IDisposable
{
    private readonly string _tempDir;

    public FfmpegAudioWindowExtractorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"khv-ffmpeg-extract-test-{Guid.NewGuid():N}");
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
            // Ignore cleanup
        }
    }

    [Fact]
    public async Task ExtractWindowsAsync_RealStereo48kWav_ProducesExpected16kMonoWindowsWithRealFFmpeg()
    {
        if (!FFmpegBootstrap.EnsureInitialized(out _))
        {
            // Clean skip only when native FFmpeg DLLs are absent from the test runner environment
            return;
        }

        string wavPath = Path.Combine(_tempDir, "speech_48k_stereo_6s.wav");
        WriteSyntheticPcm16Wav(wavPath, sampleRate: 48000, channels: 2, durationSeconds: 6.0, frequencyHz: 440.0);

        var logger = new CapturingLogger();
        var extractor = new FfmpegAudioWindowExtractor(
            logger: logger,
            windowDurationSeconds: 3.0,
            overlapDurationSeconds: 0.5);

        var chunks = new List<AudioWindowChunk>();
        await foreach (AudioWindowChunk chunk in extractor.ExtractWindowsAsync(wavPath, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Empty(logger.Warnings);
        Assert.NotEmpty(chunks);
        // 6s audio with 3.0s window and 0.5s overlap (stride 2.5s) -> offsets ~0.0s, ~2.5s, ~5.0s
        Assert.True(chunks.Count >= 2, $"Expected >= 2 chunks, got {chunks.Count}");
        Assert.Equal(TimeSpan.Zero, chunks[0].Offset);
        Assert.Equal(3 * FfmpegAudioWindowExtractor.TargetSampleRate, chunks[0].Samples16kMono.Length);
        Assert.True(chunks[0].TotalDuration >= TimeSpan.FromSeconds(5.8), $"Unexpected TotalDuration={chunks[0].TotalDuration}");

        // Verify non-silent audio signal survived resampling + HPF + AGC
        float maxAbs = 0f;
        for (int i = 0; i < chunks[0].Samples16kMono.Length; i++)
        {
            float a = MathF.Abs(chunks[0].Samples16kMono[i]);
            if (a > maxAbs)
            {
                maxAbs = a;
            }
        }

        Assert.True(maxAbs > 0.05f, $"Expected audible resampled signal, maxAbs={maxAbs}");
    }

    [Fact]
    public async Task ExtractWindowsAsync_ShortMono44kWav_EmitsSingleTailWindow()
    {
        if (!FFmpegBootstrap.EnsureInitialized(out _))
        {
            return;
        }

        string wavPath = Path.Combine(_tempDir, "short_44k_mono_1_5s.wav");
        WriteSyntheticPcm16Wav(wavPath, sampleRate: 44100, channels: 1, durationSeconds: 1.5, frequencyHz: 300.0);

        var logger = new CapturingLogger();
        var extractor = new FfmpegAudioWindowExtractor(
            logger: logger,
            windowDurationSeconds: 11.0,
            overlapDurationSeconds: 0.5);

        var chunks = new List<AudioWindowChunk>();
        await foreach (AudioWindowChunk chunk in extractor.ExtractWindowsAsync(wavPath, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Empty(logger.Warnings);
        Assert.Single(chunks);
        Assert.InRange(chunks[0].Samples16kMono.Length, 20000, 26000); // ~1.5s @ 16 kHz = 24000
        Assert.True(chunks[0].TotalDuration >= TimeSpan.FromSeconds(1.4));
    }

    [Fact]
    public async Task ExtractWindowsAsync_RealIeeeFloat32StereoWav_ProducesClean16kMonoWindows()
    {
        if (!FFmpegBootstrap.EnsureInitialized(out _))
        {
            return;
        }

        string wavPath = Path.Combine(_tempDir, "float32_48k_stereo_4s.wav");
        WriteSyntheticFloat32Wav(wavPath, sampleRate: 48000, channels: 2, durationSeconds: 4.0, frequencyHz: 520.0);

        var logger = new CapturingLogger();
        var extractor = new FfmpegAudioWindowExtractor(
            logger: logger,
            windowDurationSeconds: 2.5,
            overlapDurationSeconds: 0.5);

        var chunks = new List<AudioWindowChunk>();
        await foreach (AudioWindowChunk chunk in extractor.ExtractWindowsAsync(wavPath, CancellationToken.None))
        {
            chunks.Add(chunk);
        }

        Assert.Empty(logger.Warnings);
        Assert.True(chunks.Count >= 2);
        Assert.Equal(TimeSpan.Zero, chunks[0].Offset);
        Assert.Equal(TimeSpan.FromSeconds(2.0), chunks[1].Offset);
    }

    private static void WriteSyntheticFloat32Wav(
        string path,
        int sampleRate,
        int channels,
        double durationSeconds,
        double frequencyHz)
    {
        int totalFrames = (int)Math.Round(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * sizeof(float);
        byte[] fileBytes = new byte[44 + dataBytes];

        "RIFF"u8.CopyTo(fileBytes.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(fileBytes.AsSpan(8, 4));
        "fmt "u8.CopyTo(fileBytes.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(20, 2), 3); // IEEE Float
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(28, 4), sampleRate * channels * sizeof(float));
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(32, 2), (short)(channels * sizeof(float)));
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(34, 2), 32);
        "data"u8.CopyTo(fileBytes.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(40, 4), dataBytes);

        int offset = 44;
        for (int i = 0; i < totalFrames; i++)
        {
            double t = i / (double)sampleRate;
            float sample = (float)(Math.Sin(2.0 * Math.PI * frequencyHz * t) * 0.25);
            for (int c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(fileBytes.AsSpan(offset, 4), sample);
                offset += 4;
            }
        }

        File.WriteAllBytes(path, fileBytes);
    }

    private static void WriteSyntheticPcm16Wav(
        string path,
        int sampleRate,
        int channels,
        double durationSeconds,
        double frequencyHz)
    {
        int totalFrames = (int)Math.Round(sampleRate * durationSeconds);
        int dataBytes = totalFrames * channels * sizeof(short);
        byte[] fileBytes = new byte[44 + dataBytes];

        // RIFF header
        "RIFF"u8.CopyTo(fileBytes.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(fileBytes.AsSpan(8, 4));
        "fmt "u8.CopyTo(fileBytes.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(20, 2), 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(22, 2), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(28, 4), sampleRate * channels * sizeof(short));
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(32, 2), (short)(channels * sizeof(short)));
        BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(34, 2), 16);
        "data"u8.CopyTo(fileBytes.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(fileBytes.AsSpan(40, 4), dataBytes);

        int offset = 44;
        for (int i = 0; i < totalFrames; i++)
        {
            double t = i / (double)sampleRate;
            short sample = (short)Math.Round(Math.Sin(2.0 * Math.PI * frequencyHz * t) * 10000.0);
            for (int c = 0; c < channels; c++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(fileBytes.AsSpan(offset, 2), sample);
                offset += 2;
            }
        }

        File.WriteAllBytes(path, fileBytes);
    }

    private sealed class CapturingLogger : IAppLogger
    {
        public List<string> Warnings { get; } = [];
        public string LogDirectoryPath => string.Empty;
        public string CurrentLogFilePath => string.Empty;
        public void Info(string category, string message) { }
        public void Warn(string category, string message) => Warnings.Add($"[{category}] {message}");
        public void Error(string category, string message, Exception? exception = null) => Warnings.Add($"[ERR:{category}] {message} {exception?.Message}");
        public IReadOnlyList<string> GetRecentLines(int maxLines = 200) => [];
        public void Flush() { }
        public void Dispose() { }
    }
}
