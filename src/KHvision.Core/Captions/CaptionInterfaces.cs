using KHvision.Core.Cues;

namespace KHvision.Core.Captions;

/// <summary>
/// Contratto per il trascrittore vocale locale (implementazione processo/worker in Step 8B).
/// </summary>
public interface ISpeechTranscriber : IAsyncDisposable
{
    CaptionPipelineStatus Status { get; }

    Task StartAsync(
        CaptionsSettings settings,
        IReadOnlyList<string>? glossaryHints,
        CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default);

    event EventHandler<CaptionSegment>? SegmentReceived;
    event EventHandler<CaptionPipelineStatus>? StatusChanged;
}

/// <summary>
/// Contratto opzionale per un traduttore offline locale pluggabile (Step 8B/8C).
/// </summary>
public interface IOfflineTranslator : IAsyncDisposable
{
    string ProviderName { get; }
    bool IsAvailable { get; }
    IReadOnlyList<string> SupportedTargetLanguages { get; }

    Task<string?> TranslateAsync(
        string text,
        string sourceLanguage,
        string targetLanguage,
        CancellationToken ct = default);
}

/// <summary>
/// Bus di uscita pulito per i sink di distribuzione sottotitoli live (Step 8D QR / LAN).
/// </summary>
public interface ICaptionBroadcastSink
{
    string SinkName { get; }

    ValueTask PublishAsync(CaptionBroadcastEvent evt, CancellationToken ct = default);
}

/// <summary>
/// Orchestratore ad alto livello della pipeline Offline Live Captions esposto verso Engine/App/Cues.
/// </summary>
public interface ICaptionPipeline : IAsyncDisposable
{
    CaptionDisplayState CurrentState { get; }
    CaptionRuntimeTelemetry CurrentTelemetry { get; }

    Task StartAsync(
        CaptionsSettings settings,
        ProjectCaptionsOverrides? projectOverrides = null,
        CancellationToken ct = default);

    Task StopAsync(CancellationToken ct = default);

    Task<string> CaptureDebugAudioSampleAsync(TimeSpan duration, CancellationToken ct = default);

    void SetOnAir(bool onAir);
    void TriggerPanicClear();
    void ResumeFromPanic();
    void ApplyCueAction(CueCaptionsAction action);
    IDisposable RegisterBroadcastSink(ICaptionBroadcastSink sink);

    void UpdateVideoCaptionTargets(
        VideoCaptionTarget? pgm,
        VideoCaptionTarget? pvw,
        VideoCaptionTarget? standby);

    void SyncProgramVideoPosition(string? sourceId, TimeSpan position, bool isPlaying);

    VideoCaptionStatusSnapshot GetVideoCaptionStatus(string sourceId);
    VideoCaptionStatusSnapshot? ActivePreRenderJob { get; }

    event EventHandler<CaptionDisplayState>? DisplayStateChanged;
    event EventHandler<VideoCaptionStatusSnapshot>? VideoCaptionStatusChanged;
}
