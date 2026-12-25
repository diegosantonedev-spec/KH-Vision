using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KHvision.Captions.Protocol;

/// <summary>
/// Tipi di messaggio del protocollo binario length-prefixed su Named Pipe locale tra KHvision.Engine e KHvision.CaptionsWorker.
/// Formato frame: [1 byte MessageType][4 byte PayloadLength LE][Payload].
/// </summary>
public enum CaptionPipeMessageType : byte
{
    Init = 1,
    InitAck = 2,
    AudioChunk = 3,
    Segment = 4,
    Ping = 5,
    Pong = 6,
    Shutdown = 7,
    Error = 8,
    TimedWindowRequest = 9,
    TimedWindowResult = 10
}

public sealed record CaptionPipeFrame(
    CaptionPipeMessageType Type,
    byte[] Payload);

public sealed record CaptionPipeInitRequest(
    string ModelPath,
    string SourceLanguage,
    bool TranslateToEnglish,
    int CpuThreads,
    string InferenceMode,
    IReadOnlyList<string>? GlossaryHints);

public sealed record CaptionPipeInitAck(
    bool Ok,
    string? Error,
    string? RuntimeInfo,
    string? ActiveBackend = null);

public sealed record CaptionPipeAudioChunk(
    bool IsFinal,
    int SequenceId,
    float[] Samples);

public sealed record CaptionPipeSegmentMessage(
    string Text,
    string? DetectedLanguage,
    bool IsFinal,
    float Confidence,
    DateTimeOffset TimestampUtc,
    int SequenceId = 0,
    int InferenceMs = 0,
    long DroppedChunks = 0);

public sealed record CaptionPipeErrorMessage(
    string Code,
    string Message,
    bool IsFatal);

public sealed record CaptionPipeTimedWindowRequest(
    int RequestId,
    long WindowOffsetMs,
    float[] Samples);

public sealed record CaptionPipeTimedEntry(
    long StartMs,
    long EndMs,
    string Text);

public sealed record CaptionPipeTimedWindowResult(
    int RequestId,
    IReadOnlyList<CaptionPipeTimedEntry> Entries,
    int InferenceMs = 0,
    string? Error = null);

/// <summary>
/// Serializzazione/deserializzazione deterministica del protocollo Named Pipe per Offline Live Captions.
/// Zero dipendenze esterne (solo BCL) così può essere condiviso senza bloat tra KHvision.Engine e KHvision.CaptionsWorker.
/// </summary>
public static class CaptionPipeProtocol
{
    /// <summary>
    /// Limite massimo difensivo per singolo frame (4 MB) contro corruzione o stream fuori sincrono.
    /// </summary>
    public const int MaxFramePayloadBytes = 4 * 1024 * 1024;

    private const int HeaderSizeBytes = 5; // 1 byte type + 4 byte length LE
    private const int AudioChunkHeaderBytes = 5; // 1 byte isFinal + 4 byte sequenceId LE
    private const int TimedWindowHeaderBytes = 12; // 4 byte requestId LE + 8 byte windowOffsetMs LE

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string CreatePipeName(int processId) =>
        $"khvision-captions-{processId}-{Guid.NewGuid():N}";

    public static async ValueTask WriteFrameAsync(
        Stream stream,
        CaptionPipeMessageType type,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (payload.Length > MaxFramePayloadBytes)
        {
            throw new InvalidDataException(
                $"Caption pipe frame payload size ({payload.Length} bytes) exceeds max limit ({MaxFramePayloadBytes} bytes).");
        }

        byte[] header = new byte[HeaderSizeBytes];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1, 4), payload.Length);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Legge un frame completo dallo stream. Restituisce null su chiusura pulita (EOF prima dell'header).
    /// </summary>
    public static async ValueTask<CaptionPipeFrame?> ReadFrameAsync(
        Stream stream,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        byte[] header = new byte[HeaderSizeBytes];
        int headerRead = await ReadExactOrEofAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < HeaderSizeBytes)
        {
            throw new EndOfStreamException("Truncated caption pipe frame header.");
        }

        var messageType = (CaptionPipeMessageType)header[0];
        if (!Enum.IsDefined(messageType))
        {
            throw new InvalidDataException($"Unknown caption pipe message type: {header[0]}.");
        }

        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
        if (payloadLength < 0 || payloadLength > MaxFramePayloadBytes)
        {
            throw new InvalidDataException(
                $"Caption pipe frame length ({payloadLength} bytes) is outside valid range [0..{MaxFramePayloadBytes}].");
        }

        if (payloadLength == 0)
        {
            return new CaptionPipeFrame(messageType, []);
        }

        byte[] payload = new byte[payloadLength];
        int payloadRead = await ReadExactOrEofAsync(stream, payload, ct).ConfigureAwait(false);
        if (payloadRead < payloadLength)
        {
            throw new EndOfStreamException(
                $"Truncated caption pipe payload: expected {payloadLength} bytes, got {payloadRead}.");
        }

        return new CaptionPipeFrame(messageType, payload);
    }

    public static byte[] EncodeInit(CaptionPipeInitRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToUtf8Bytes(request, JsonOptions);
    }

    public static CaptionPipeInitRequest DecodeInit(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<CaptionPipeInitRequest>(payload, JsonOptions)
        ?? throw new InvalidDataException("Invalid Init payload.");

    public static byte[] EncodeInitAck(CaptionPipeInitAck ack)
    {
        ArgumentNullException.ThrowIfNull(ack);
        return JsonSerializer.SerializeToUtf8Bytes(ack, JsonOptions);
    }

    public static CaptionPipeInitAck DecodeInitAck(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<CaptionPipeInitAck>(payload, JsonOptions)
        ?? throw new InvalidDataException("Invalid InitAck payload.");

    /// <summary>
    /// Codifica un chunk audio in binario puro senza JSON:
    /// [1 byte isFinal][4 byte sequenceId LE][N * 4 byte float32 LE PCM 16kHz mono].
    /// </summary>
    public static byte[] EncodeAudioChunk(bool isFinal, int sequenceId, ReadOnlySpan<float> samples)
    {
        int sampleBytes = checked(samples.Length * sizeof(float));
        int totalBytes = checked(AudioChunkHeaderBytes + sampleBytes);
        if (totalBytes > MaxFramePayloadBytes)
        {
            throw new InvalidDataException(
                $"AudioChunk size ({totalBytes} bytes) exceeds max frame limit ({MaxFramePayloadBytes} bytes).");
        }

        byte[] payload = new byte[totalBytes];
        payload[0] = isFinal ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1, 4), sequenceId);

        if (!samples.IsEmpty)
        {
            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(samples).CopyTo(payload.AsSpan(AudioChunkHeaderBytes));
            }
            else
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(
                        payload.AsSpan(AudioChunkHeaderBytes + i * 4, 4),
                        samples[i]);
                }
            }
        }

        return payload;
    }

    public static CaptionPipeAudioChunk DecodeAudioChunk(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < AudioChunkHeaderBytes)
        {
            throw new InvalidDataException($"AudioChunk payload too short ({payload.Length} bytes).");
        }

        int pcmBytes = payload.Length - AudioChunkHeaderBytes;
        if ((pcmBytes & 3) != 0)
        {
            throw new InvalidDataException($"AudioChunk PCM byte length ({pcmBytes}) is not a multiple of 4.");
        }

        bool isFinal = payload[0] != 0;
        int sequenceId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(1, 4));
        int sampleCount = pcmBytes / sizeof(float);
        float[] samples = new float[sampleCount];

        if (sampleCount > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                payload.Slice(AudioChunkHeaderBytes).CopyTo(MemoryMarshal.AsBytes(samples.AsSpan()));
            }
            else
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    samples[i] = BinaryPrimitives.ReadSingleLittleEndian(
                        payload.Slice(AudioChunkHeaderBytes + i * 4, 4));
                }
            }
        }

        return new CaptionPipeAudioChunk(isFinal, sequenceId, samples);
    }

    public static byte[] EncodeSegment(CaptionPipeSegmentMessage segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return JsonSerializer.SerializeToUtf8Bytes(segment, JsonOptions);
    }

    public static CaptionPipeSegmentMessage DecodeSegment(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<CaptionPipeSegmentMessage>(payload, JsonOptions)
        ?? throw new InvalidDataException("Invalid Segment payload.");

    public static byte[] EncodeHeartbeat(long nonce)
    {
        byte[] payload = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(payload, nonce);
        return payload;
    }

    public static long DecodeHeartbeat(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 8)
        {
            return 0;
        }

        return BinaryPrimitives.ReadInt64LittleEndian(payload);
    }

    public static byte[] EncodeError(CaptionPipeErrorMessage error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return JsonSerializer.SerializeToUtf8Bytes(error, JsonOptions);
    }

    public static CaptionPipeErrorMessage DecodeError(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<CaptionPipeErrorMessage>(payload, JsonOptions)
        ?? throw new InvalidDataException("Invalid Error payload.");

    /// <summary>
    /// Codifica una richiesta TimedWindow in binario puro senza JSON:
    /// [4 byte requestId LE][8 byte windowOffsetMs LE][N * 4 byte float32 LE PCM 16kHz mono].
    /// </summary>
    public static byte[] EncodeTimedWindowRequest(
        int requestId,
        long windowOffsetMs,
        ReadOnlySpan<float> samples)
    {
        int sampleBytes = checked(samples.Length * sizeof(float));
        int totalBytes = checked(TimedWindowHeaderBytes + sampleBytes);
        if (totalBytes > MaxFramePayloadBytes)
        {
            throw new InvalidDataException(
                $"TimedWindowRequest size ({totalBytes} bytes) exceeds max frame limit ({MaxFramePayloadBytes} bytes).");
        }

        byte[] payload = new byte[totalBytes];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), requestId);
        BinaryPrimitives.WriteInt64LittleEndian(payload.AsSpan(4, 8), windowOffsetMs);

        if (!samples.IsEmpty)
        {
            if (BitConverter.IsLittleEndian)
            {
                MemoryMarshal.AsBytes(samples).CopyTo(payload.AsSpan(TimedWindowHeaderBytes));
            }
            else
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    BinaryPrimitives.WriteSingleLittleEndian(
                        payload.AsSpan(TimedWindowHeaderBytes + i * 4, 4),
                        samples[i]);
                }
            }
        }

        return payload;
    }

    public static CaptionPipeTimedWindowRequest DecodeTimedWindowRequest(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < TimedWindowHeaderBytes)
        {
            throw new InvalidDataException($"TimedWindowRequest payload too short ({payload.Length} bytes).");
        }

        int pcmBytes = payload.Length - TimedWindowHeaderBytes;
        if ((pcmBytes & 3) != 0)
        {
            throw new InvalidDataException($"TimedWindowRequest PCM byte length ({pcmBytes}) is not a multiple of 4.");
        }

        int requestId = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(0, 4));
        long windowOffsetMs = BinaryPrimitives.ReadInt64LittleEndian(payload.Slice(4, 8));
        int sampleCount = pcmBytes / sizeof(float);
        float[] samples = new float[sampleCount];

        if (sampleCount > 0)
        {
            if (BitConverter.IsLittleEndian)
            {
                payload.Slice(TimedWindowHeaderBytes).CopyTo(MemoryMarshal.AsBytes(samples.AsSpan()));
            }
            else
            {
                for (int i = 0; i < sampleCount; i++)
                {
                    samples[i] = BinaryPrimitives.ReadSingleLittleEndian(
                        payload.Slice(TimedWindowHeaderBytes + i * 4, 4));
                }
            }
        }

        return new CaptionPipeTimedWindowRequest(requestId, windowOffsetMs, samples);
    }

    public static byte[] EncodeTimedWindowResult(CaptionPipeTimedWindowResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return JsonSerializer.SerializeToUtf8Bytes(result, JsonOptions);
    }

    public static CaptionPipeTimedWindowResult DecodeTimedWindowResult(ReadOnlySpan<byte> payload)
    {
        CaptionPipeTimedWindowResult decoded = JsonSerializer.Deserialize<CaptionPipeTimedWindowResult>(payload, JsonOptions)
            ?? throw new InvalidDataException("Invalid TimedWindowResult payload.");
        return decoded.Entries is null
            ? decoded with { Entries = [] }
            : decoded;
    }

    private static async ValueTask<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                return totalRead;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
