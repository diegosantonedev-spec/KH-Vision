namespace KHvision.Engine.Captions;

/// <summary>
/// Contratto per agganciare un tap audio lock-free Pre-BGM dal motore audio broadcast (PGM prima di BGM).
/// </summary>
public interface ICaptionAudioTapSource
{
    int ProgramSampleRate { get; }
    int ProgramChannels { get; }
    void AttachCaptionAudioTap(SpscAudioRingBuffer? ringBuffer);
}

/// <summary>
/// Contratto per una sorgente dedicata di cattura audio per Live Captions (es. microfono/interfaccia USB WASAPI).
/// </summary>
public interface ICaptionAudioCapture : IDisposable
{
    int SourceSampleRate { get; }
    int SourceChannels { get; }
    bool IsCapturing { get; }
    event Action<string>? DeviceFaulted;
    bool Start();
    void Stop();
}

/// <summary>
/// Ring buffer Single-Producer / Single-Consumer (SPSC) lock-free su array float[] pre-allocato
/// con capacità potenza di 2. Sincronizzato esclusivamente via Volatile.Read / Volatile.Write.
/// - Zero allocazioni e zero lock sul thread audio real-time WASAPI.
/// - Politica overflow drop-newest con contatore diagnostico DroppedSamples.
/// </summary>
public sealed class SpscAudioRingBuffer
{
    /// <summary>
    /// Capacità predefinita: 524.288 campioni (~5.46 secondi stereo a 48 kHz).
    /// </summary>
    public const int DefaultCapacitySamples = 524_288;

    private const int MinCapacitySamples = 1024;

    private readonly float[] _buffer;
    private readonly int _capacity;
    private readonly int _mask;

    private int _sampleRate;
    private int _channels;
    private long _writePos;
    private long _readPos;
    private long _droppedSamples;

    public SpscAudioRingBuffer(
        int capacitySamples = DefaultCapacitySamples,
        int sampleRate = 48000,
        int channels = 2)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }

        if (channels <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channels));
        }

        _capacity = NextPowerOfTwo(Math.Max(MinCapacitySamples, capacitySamples));
        _mask = _capacity - 1;
        _buffer = new float[_capacity];
        _sampleRate = sampleRate;
        _channels = channels;
    }

    public int Capacity => _capacity;
    public int SampleRate => Volatile.Read(ref _sampleRate);
    public int Channels => Volatile.Read(ref _channels);

    /// <summary>
    /// Aggiorna i metadati reali di formato (es. dopo l'apertura di un dispositivo WASAPI dedicato).
    /// </summary>
    internal void UpdateFormatMetadata(int sampleRate, int channels)
    {
        if (sampleRate > 0)
        {
            Volatile.Write(ref _sampleRate, sampleRate);
        }

        if (channels > 0)
        {
            Volatile.Write(ref _channels, channels);
        }
    }

    public int AvailableToRead
    {
        get
        {
            long writePos = Volatile.Read(ref _writePos);
            long readPos = Volatile.Read(ref _readPos);
            long diff = writePos - readPos;
            if (diff <= 0)
            {
                return 0;
            }

            return diff > _capacity ? _capacity : (int)diff;
        }
    }

    public long DroppedSamples => Volatile.Read(ref _droppedSamples);

    /// <summary>
    /// Scrive campioni dal thread producer (WASAPI). Mai bloccante, zero allocazioni, zero lock.
    /// In caso di buffer pieno scarta i nuovi campioni eccedenti (drop-newest) incrementando DroppedSamples.
    /// </summary>
    public int Write(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty)
        {
            return 0;
        }

        long writePos = Volatile.Read(ref _writePos);
        long readPos = Volatile.Read(ref _readPos);
        int used = (int)(writePos - readPos);
        int free = _capacity - used;

        if (free <= 0)
        {
            Volatile.Write(ref _droppedSamples, Volatile.Read(ref _droppedSamples) + samples.Length);
            return 0;
        }

        int toWrite = samples.Length <= free ? samples.Length : free;
        int channels = Volatile.Read(ref _channels);
        if (channels > 1 && toWrite < samples.Length)
        {
            // In overflow multi-canale, scrivi sempre frame interi per non spostare mai lo stride dei canali.
            toWrite = (toWrite / channels) * channels;
        }

        int dropped = samples.Length - toWrite;
        if (dropped > 0)
        {
            Volatile.Write(ref _droppedSamples, Volatile.Read(ref _droppedSamples) + dropped);
        }

        if (toWrite <= 0)
        {
            return 0;
        }

        int writeIndex = (int)(writePos & _mask);
        int firstChunk = Math.Min(toWrite, _capacity - writeIndex);
        samples.Slice(0, firstChunk).CopyTo(_buffer.AsSpan(writeIndex, firstChunk));

        int remaining = toWrite - firstChunk;
        if (remaining > 0)
        {
            samples.Slice(firstChunk, remaining).CopyTo(_buffer.AsSpan(0, remaining));
        }

        Volatile.Write(ref _writePos, writePos + toWrite);
        return toWrite;
    }

    /// <summary>
    /// Legge campioni dal thread consumer (background resampler/VAD). Zero allocazioni, zero lock.
    /// </summary>
    public int Read(Span<float> destination)
    {
        if (destination.IsEmpty)
        {
            return 0;
        }

        long readPos = Volatile.Read(ref _readPos);
        long writePos = Volatile.Read(ref _writePos);
        int available = (int)(writePos - readPos);
        if (available <= 0)
        {
            return 0;
        }

        int toRead = destination.Length <= available ? destination.Length : available;
        int readIndex = (int)(readPos & _mask);
        int firstChunk = Math.Min(toRead, _capacity - readIndex);
        _buffer.AsSpan(readIndex, firstChunk).CopyTo(destination.Slice(0, firstChunk));

        int remaining = toRead - firstChunk;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstChunk, remaining));
        }

        Volatile.Write(ref _readPos, readPos + toRead);
        return toRead;
    }

    /// <summary>
    /// Svuota logicamente il buffer lato consumer (sicuro senza lock).
    /// </summary>
    public void Clear()
    {
        long writePos = Volatile.Read(ref _writePos);
        Volatile.Write(ref _readPos, writePos);
    }

    private static int NextPowerOfTwo(int value)
    {
        if (value <= 1)
        {
            return 1;
        }

        int v = value - 1;
        v |= v >> 1;
        v |= v >> 2;
        v |= v >> 4;
        v |= v >> 8;
        v |= v >> 16;
        return v + 1;
    }
}
