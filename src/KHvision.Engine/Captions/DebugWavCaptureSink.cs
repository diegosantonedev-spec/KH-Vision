using System.Buffers.Binary;
using System.Text;

namespace KHvision.Engine.Captions;

/// <summary>
/// Sink diagnostico on-demand per registrare un campione WAV standard (PCM 16-bit, 16 kHz, mono)
/// dello stream post-resampler / post-conditioner diretto al worker Whisper.
/// Gira esclusivamente sul thread background della pipeline Captions (zero impatto su WASAPI/D3D11).
/// </summary>
public sealed class DebugWavCaptureSink
{
    public const int TargetSampleRate = PcmResampler16k.TargetSampleRate;
    public const short Channels = 1;
    public const short BitsPerSample = 16;
    public const int WavHeaderSizeBytes = 44;

    private readonly object _sync = new();
    private readonly float[] _buffer;
    private readonly TaskCompletionSource<float[]> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private int _written;
    private bool _finished;

    public DebugWavCaptureSink(TimeSpan duration)
    {
        double clampedSec = Math.Clamp(duration.TotalSeconds, 0.1, 60.0);
        int targetSamples = Math.Max(1, (int)Math.Round(clampedSec * TargetSampleRate));
        _buffer = new float[targetSamples];
        TargetSampleCount = targetSamples;
    }

    public int TargetSampleCount { get; }
    public Task<float[]> CompletionTask => _completion.Task;

    /// <summary>
    /// Percorso diagnostico predefinito: %LocalAppData%\KHvision\logs\captions-debug-16k.wav.
    /// </summary>
    public static string GetDefaultDebugWavPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "KHvision", "logs", "captions-debug-16k.wav");
    }

    /// <summary>
    /// Alimenta campioni 16 kHz mono dal thread background. Restituisce true quando la cattura è completa.
    /// </summary>
    public bool AppendSamples(ReadOnlySpan<float> samples16kMono)
    {
        if (samples16kMono.IsEmpty)
        {
            return false;
        }

        float[]? completedData = null;
        lock (_sync)
        {
            if (_finished)
            {
                return true;
            }

            int remaining = _buffer.Length - _written;
            int toCopy = Math.Min(remaining, samples16kMono.Length);
            if (toCopy > 0)
            {
                samples16kMono.Slice(0, toCopy).CopyTo(_buffer.AsSpan(_written, toCopy));
                _written += toCopy;
            }

            if (_written >= _buffer.Length)
            {
                _finished = true;
                completedData = _buffer;
            }
        }

        if (completedData is not null)
        {
            _completion.TrySetResult(completedData);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Completa in anticipo la cattura (es. timeout se la sorgente audio è silenziosa/ferma)
    /// restituendo i campioni raccolti finora.
    /// </summary>
    public float[] CompleteEarly()
    {
        float[] result;
        lock (_sync)
        {
            _finished = true;
            if (_written == _buffer.Length)
            {
                result = _buffer;
            }
            else
            {
                result = new float[_written];
                Array.Copy(_buffer, result, _written);
            }
        }

        _completion.TrySetResult(result);
        return result;
    }

    public void Cancel()
    {
        lock (_sync)
        {
            _finished = true;
        }

        _completion.TrySetCanceled();
    }

    /// <summary>
    /// Scrive un file WAV RIFF/WAVE PCM 16-bit, 16 kHz, mono in modo atomico (.tmp -> Move).
    /// </summary>
    public static string WriteWavFileAtomic(string filePath, ReadOnlySpan<float> samples16kMono)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("WAV output path cannot be empty.", nameof(filePath));
        }

        string fullPath = Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                WriteWav16kMono(fs, samples16kMono);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return fullPath;
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Ignora cleanup tmp
            }

            throw;
        }
    }

    /// <summary>
    /// Scrive header WAV PCM 16-bit 16 kHz mono standard (44 byte) seguito dai campioni int16 LE.
    /// </summary>
    public static void WriteWav16kMono(Stream destination, ReadOnlySpan<float> samples16kMono)
    {
        ArgumentNullException.ThrowIfNull(destination);

        int dataBytes = checked(samples16kMono.Length * (BitsPerSample / 8));
        int riffChunkSize = checked(36 + dataBytes);
        int byteRate = TargetSampleRate * Channels * (BitsPerSample / 8);
        short blockAlign = (short)(Channels * (BitsPerSample / 8));

        Span<byte> header = stackalloc byte[WavHeaderSizeBytes];
        Encoding.ASCII.GetBytes("RIFF", header.Slice(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(4, 4), riffChunkSize);
        Encoding.ASCII.GetBytes("WAVE", header.Slice(8, 4));

        Encoding.ASCII.GetBytes("fmt ", header.Slice(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(16, 4), 16); // PCM fmt chunk size
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(20, 2), 1);  // AudioFormat = 1 (PCM)
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(22, 2), Channels);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(24, 4), TargetSampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(28, 4), byteRate);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(32, 2), blockAlign);
        BinaryPrimitives.WriteInt16LittleEndian(header.Slice(34, 2), BitsPerSample);

        Encoding.ASCII.GetBytes("data", header.Slice(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(40, 4), dataBytes);

        destination.Write(header);

        if (samples16kMono.IsEmpty)
        {
            return;
        }

        const int chunkSamples = 4096;
        byte[] pcmChunk = new byte[chunkSamples * 2];
        int offset = 0;

        while (offset < samples16kMono.Length)
        {
            int count = Math.Min(chunkSamples, samples16kMono.Length - offset);
            for (int i = 0; i < count; i++)
            {
                float s = samples16kMono[offset + i];
                if (!float.IsFinite(s))
                {
                    s = 0.0f;
                }

                float clamped = Math.Clamp(s, -1.0f, 1.0f);
                int scaled = (int)MathF.Round(clamped * 32767.0f);
                short pcm16 = (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(pcmChunk.AsSpan(i * 2, 2), pcm16);
            }

            destination.Write(pcmChunk, 0, count * 2);
            offset += count;
        }
    }
}
