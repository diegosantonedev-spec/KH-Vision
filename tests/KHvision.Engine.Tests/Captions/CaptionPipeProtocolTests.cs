using System.Buffers.Binary;
using KHvision.Captions.Protocol;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class CaptionPipeProtocolTests
{
    [Fact]
    public async Task RoundTrip_AllMessageTypes_PreservesExactDataAndBitExactAudio()
    {
        using var stream = new MemoryStream();

        var initReq = new CaptionPipeInitRequest(
            ModelPath: @"C:\models\ggml-base-q5_1.bin",
            SourceLanguage: "it",
            TranslateToEnglish: true,
            CpuThreads: 4,
            InferenceMode: "CpuOnly",
            GlossaryHints: ["KHvision", "Mario Rossi"]);

        var initAck = new CaptionPipeInitAck(Ok: true, Error: null, RuntimeInfo: "Whisper.net Vulkan (loaded=Vulkan)", ActiveBackend: "Vulkan");

        float[] pcm = [0.0f, -1.0f, 1.0f, 0.12345679f, -0.9876543f, float.Epsilon, -0.0001234f];
        var segment = new CaptionPipeSegmentMessage(
            Text: "Benvenuti alla sessione mattutina.",
            DetectedLanguage: "it",
            IsFinal: true,
            Confidence: 0.94f,
            TimestampUtc: new DateTimeOffset(2026, 12, 23, 14, 30, 0, TimeSpan.Zero),
            SequenceId: 42,
            InferenceMs: 340,
            DroppedChunks: 2);

        var errMsg = new CaptionPipeErrorMessage("MODEL_LOAD", "Corrupt file", IsFatal: true);

        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Init, CaptionPipeProtocol.EncodeInit(initReq));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.InitAck, CaptionPipeProtocol.EncodeInitAck(initAck));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.AudioChunk, CaptionPipeProtocol.EncodeAudioChunk(isFinal: true, sequenceId: 42, pcm));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Segment, CaptionPipeProtocol.EncodeSegment(segment));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Ping, CaptionPipeProtocol.EncodeHeartbeat(999123456789L));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Pong, CaptionPipeProtocol.EncodeHeartbeat(999123456789L));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Error, CaptionPipeProtocol.EncodeError(errMsg));
        await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.Shutdown, ReadOnlyMemory<byte>.Empty);

        stream.Position = 0;

        // 1. Init
        CaptionPipeFrame? f1 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f1);
        Assert.Equal(CaptionPipeMessageType.Init, f1!.Type);
        CaptionPipeInitRequest decodedInit = CaptionPipeProtocol.DecodeInit(f1.Payload);
        Assert.Equal(initReq.ModelPath, decodedInit.ModelPath);
        Assert.Equal("it", decodedInit.SourceLanguage);
        Assert.True(decodedInit.TranslateToEnglish);
        Assert.Equal(4, decodedInit.CpuThreads);
        Assert.Equal(["KHvision", "Mario Rossi"], decodedInit.GlossaryHints);

        // 2. InitAck
        CaptionPipeFrame? f2 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f2);
        Assert.Equal(CaptionPipeMessageType.InitAck, f2!.Type);
        CaptionPipeInitAck decodedAck = CaptionPipeProtocol.DecodeInitAck(f2.Payload);
        Assert.True(decodedAck.Ok);
        Assert.Null(decodedAck.Error);
        Assert.Equal("Whisper.net Vulkan (loaded=Vulkan)", decodedAck.RuntimeInfo);
        Assert.Equal("Vulkan", decodedAck.ActiveBackend);

        // 3. AudioChunk (bit-exact float32)
        CaptionPipeFrame? f3 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f3);
        Assert.Equal(CaptionPipeMessageType.AudioChunk, f3!.Type);
        CaptionPipeAudioChunk decodedAudio = CaptionPipeProtocol.DecodeAudioChunk(f3.Payload);
        Assert.True(decodedAudio.IsFinal);
        Assert.Equal(42, decodedAudio.SequenceId);
        Assert.Equal(pcm.Length, decodedAudio.Samples.Length);
        for (int i = 0; i < pcm.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(pcm[i]), BitConverter.SingleToInt32Bits(decodedAudio.Samples[i]));
        }

        // 4. Segment
        CaptionPipeFrame? f4 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f4);
        Assert.Equal(CaptionPipeMessageType.Segment, f4!.Type);
        CaptionPipeSegmentMessage decodedSeg = CaptionPipeProtocol.DecodeSegment(f4.Payload);
        Assert.Equal(segment, decodedSeg);

        // 5. Ping / 6. Pong
        CaptionPipeFrame? f5 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.Equal(CaptionPipeMessageType.Ping, f5!.Type);
        Assert.Equal(999123456789L, CaptionPipeProtocol.DecodeHeartbeat(f5.Payload));

        CaptionPipeFrame? f6 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.Equal(CaptionPipeMessageType.Pong, f6!.Type);
        Assert.Equal(999123456789L, CaptionPipeProtocol.DecodeHeartbeat(f6.Payload));

        // 7. Error
        CaptionPipeFrame? f7 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.Equal(CaptionPipeMessageType.Error, f7!.Type);
        Assert.Equal(errMsg, CaptionPipeProtocol.DecodeError(f7.Payload));

        // 8. Shutdown
        CaptionPipeFrame? f8 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.Equal(CaptionPipeMessageType.Shutdown, f8!.Type);
        Assert.Empty(f8.Payload);

        // 9. Clean EOF
        Assert.Null(await CaptionPipeProtocol.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task ReadFrameAsync_RejectsFrameExceedingMaxPayloadLimit()
    {
        byte[] header = new byte[5];
        header[0] = (byte)CaptionPipeMessageType.AudioChunk;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1, 4), CaptionPipeProtocol.MaxFramePayloadBytes + 1);

        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await CaptionPipeProtocol.ReadFrameAsync(stream));
    }

    [Fact]
    public async Task WriteFrameAsync_RejectsPayloadExceedingMaxLimit()
    {
        using var stream = new MemoryStream();
        byte[] oversized = new byte[CaptionPipeProtocol.MaxFramePayloadBytes + 1];

        await Assert.ThrowsAsync<InvalidDataException>(
            async () => await CaptionPipeProtocol.WriteFrameAsync(stream, CaptionPipeMessageType.AudioChunk, oversized));
    }

    [Fact]
    public void DecodeSegment_LegacyJsonWithoutInferenceMetrics_DefaultsToZero()
    {
        byte[] legacyJson = System.Text.Encoding.UTF8.GetBytes(
            """{"text":"Ciao","detectedLanguage":"it","isFinal":true,"confidence":0.9,"timestampUtc":"2026-12-24T12:00:00Z","sequenceId":7}""");

        CaptionPipeSegmentMessage decoded = CaptionPipeProtocol.DecodeSegment(legacyJson);

        Assert.Equal("Ciao", decoded.Text);
        Assert.Equal(7, decoded.SequenceId);
        Assert.Equal(0, decoded.InferenceMs);
        Assert.Equal(0, decoded.DroppedChunks);
    }

    [Fact]
    public async Task RoundTrip_TimedWindowRequestAndResult_PreservesExactDataAndBitExactAudio()
    {
        using var stream = new MemoryStream();

        float[] windowPcm = [0.0f, 0.5f, -0.5f, 0.12345679f, -0.9876543f, 0.00024414062f];
        const int requestId = 17;
        const long windowOffsetMs = 125_400L;

        var timedResult = new CaptionPipeTimedWindowResult(
            RequestId: requestId,
            Entries:
            [
                new CaptionPipeTimedEntry(125_650L, 128_900L, "Prima battuta del video."),
                new CaptionPipeTimedEntry(129_100L, 134_200L, "Seconda battuta sincronizzata.")
            ],
            InferenceMs: 615,
            Error: null);

        var timedError = new CaptionPipeTimedWindowResult(
            RequestId: 18,
            Entries: [],
            InferenceMs: 42,
            Error: "Simulated decode error");

        await CaptionPipeProtocol.WriteFrameAsync(
            stream,
            CaptionPipeMessageType.TimedWindowRequest,
            CaptionPipeProtocol.EncodeTimedWindowRequest(requestId, windowOffsetMs, windowPcm));
        await CaptionPipeProtocol.WriteFrameAsync(
            stream,
            CaptionPipeMessageType.TimedWindowResult,
            CaptionPipeProtocol.EncodeTimedWindowResult(timedResult));
        await CaptionPipeProtocol.WriteFrameAsync(
            stream,
            CaptionPipeMessageType.TimedWindowResult,
            CaptionPipeProtocol.EncodeTimedWindowResult(timedError));

        stream.Position = 0;

        // 1. TimedWindowRequest (binario bit-exact)
        CaptionPipeFrame? f1 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f1);
        Assert.Equal(CaptionPipeMessageType.TimedWindowRequest, f1!.Type);
        CaptionPipeTimedWindowRequest decodedReq = CaptionPipeProtocol.DecodeTimedWindowRequest(f1.Payload);
        Assert.Equal(requestId, decodedReq.RequestId);
        Assert.Equal(windowOffsetMs, decodedReq.WindowOffsetMs);
        Assert.Equal(windowPcm.Length, decodedReq.Samples.Length);
        for (int i = 0; i < windowPcm.Length; i++)
        {
            Assert.Equal(
                BitConverter.SingleToInt32Bits(windowPcm[i]),
                BitConverter.SingleToInt32Bits(decodedReq.Samples[i]));
        }

        // 2. TimedWindowResult OK (JSON)
        CaptionPipeFrame? f2 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f2);
        Assert.Equal(CaptionPipeMessageType.TimedWindowResult, f2!.Type);
        CaptionPipeTimedWindowResult decodedRes = CaptionPipeProtocol.DecodeTimedWindowResult(f2.Payload);
        Assert.Equal(requestId, decodedRes.RequestId);
        Assert.Equal(615, decodedRes.InferenceMs);
        Assert.Null(decodedRes.Error);
        Assert.Equal(2, decodedRes.Entries.Count);
        Assert.Equal(timedResult.Entries[0], decodedRes.Entries[0]);
        Assert.Equal(timedResult.Entries[1], decodedRes.Entries[1]);

        // 3. TimedWindowResult con errore
        CaptionPipeFrame? f3 = await CaptionPipeProtocol.ReadFrameAsync(stream);
        Assert.NotNull(f3);
        Assert.Equal(CaptionPipeMessageType.TimedWindowResult, f3!.Type);
        CaptionPipeTimedWindowResult decodedErr = CaptionPipeProtocol.DecodeTimedWindowResult(f3.Payload);
        Assert.Equal(18, decodedErr.RequestId);
        Assert.Empty(decodedErr.Entries);
        Assert.Equal(42, decodedErr.InferenceMs);
        Assert.Equal("Simulated decode error", decodedErr.Error);
    }

    [Fact]
    public void DecodeTimedWindowRequest_RejectsTruncatedOrUnalignedPayloads()
    {
        Assert.Throws<InvalidDataException>(() => CaptionPipeProtocol.DecodeTimedWindowRequest(new byte[11]));
        Assert.Throws<InvalidDataException>(() => CaptionPipeProtocol.DecodeTimedWindowRequest(new byte[14]));
    }
}
