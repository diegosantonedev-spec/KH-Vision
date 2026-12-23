using KHvision.Core.Cues;

namespace KHvision.Core.Tests;

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset? initialUtcNow = null)
    {
        _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);
    }

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public override long GetTimestamp() => _utcNow.UtcTicks;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);

    public void AdvanceMs(double milliseconds) => _utcNow = _utcNow.AddMilliseconds(milliseconds);
}

internal sealed class FakeCueExecutionBridge : ICueExecutionBridge
{
    private readonly HashSet<string> _availableSources = new(StringComparer.Ordinal);

    public List<CueItem> ExecutedCues { get; } = [];
    public List<string> PreloadedSources { get; } = [];

    public Func<CueItem, CancellationToken, Task<CueExecutionOutcome>>? ExecuteHandler { get; set; }
    public Func<string, CancellationToken, Task>? PreloadHandler { get; set; }

    public FakeCueExecutionBridge(params string[] availableSources)
    {
        foreach (string sourceId in availableSources)
        {
            _availableSources.Add(sourceId);
        }
    }

    public void SetSourceAvailable(string sourceId, bool available)
    {
        if (available)
        {
            _availableSources.Add(sourceId);
        }
        else
        {
            _availableSources.Remove(sourceId);
        }
    }

    public bool IsSourceAvailable(string sourceId) => _availableSources.Contains(sourceId);

    public async Task<CueExecutionOutcome> ExecuteCueAsync(CueItem cue, CancellationToken ct = default)
    {
        ExecutedCues.Add(cue);

        if (ExecuteHandler is not null)
        {
            return await ExecuteHandler(cue, ct).ConfigureAwait(false);
        }

        return new CueExecutionOutcome(Succeeded: true);
    }

    public async Task PreloadPreviewAsync(string sourceId, CancellationToken ct = default)
    {
        PreloadedSources.Add(sourceId);

        if (PreloadHandler is not null)
        {
            await PreloadHandler(sourceId, ct).ConfigureAwait(false);
        }
    }
}
