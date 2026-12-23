using KHvision.Core.Cues;
using Xunit;

namespace KHvision.Core.Tests;

public sealed class CueTelemetryHelperTests
{
    [Theory]
    [InlineData(null, CueRemainingSeverity.Neutral)]
    [InlineData(double.NaN, CueRemainingSeverity.Neutral)]
    [InlineData(double.PositiveInfinity, CueRemainingSeverity.Neutral)]
    [InlineData(60.0, CueRemainingSeverity.Neutral)]
    [InlineData(15.01, CueRemainingSeverity.Neutral)]
    [InlineData(15.0, CueRemainingSeverity.Warning)]
    [InlineData(10.5, CueRemainingSeverity.Warning)]
    [InlineData(5.01, CueRemainingSeverity.Warning)]
    [InlineData(5.0, CueRemainingSeverity.Critical)]
    [InlineData(0.2, CueRemainingSeverity.Critical)]
    [InlineData(0.0, CueRemainingSeverity.Critical)]
    [InlineData(-2.0, CueRemainingSeverity.Critical)]
    public void GetRemainingSeverity_ClassifiesBroadcastThresholds(double? remaining, CueRemainingSeverity expected)
    {
        Assert.Equal(expected, CueTelemetryHelper.GetRemainingSeverity(remaining));
    }

    [Theory]
    [InlineData(-5.0, "00:00")]
    [InlineData(0.0, "00:00")]
    [InlineData(double.NaN, "00:00")]
    [InlineData(0.1, "00:01")]
    [InlineData(4.0, "00:04")]
    [InlineData(15.0, "00:15")]
    [InlineData(65.0, "01:05")]
    [InlineData(3661.0, "1:01:01")]
    public void FormatCountdown_FormatsCompactBroadcastTime(double seconds, string expected)
    {
        Assert.Equal(expected, CueTelemetryHelper.FormatCountdown(seconds));
    }

    [Fact]
    public void FormatAutoFollowBadge_HandlesHeldAndCountdown()
    {
        Assert.Equal("AUTO HOLD", CueTelemetryHelper.FormatAutoFollowBadge(4.2, isHeld: true));
        Assert.Equal("AUTO HOLD", CueTelemetryHelper.FormatAutoFollowBadge(null, isHeld: true));
        Assert.Equal("AUTO 00:05", CueTelemetryHelper.FormatAutoFollowBadge(4.2, isHeld: false));
        Assert.Equal("AUTO 00:04", CueTelemetryHelper.FormatAutoFollowBadge(4.0, isHeld: false));
        Assert.Equal("AUTO", CueTelemetryHelper.FormatAutoFollowBadge(null, isHeld: false));
    }

    [Fact]
    public void ComputeProgressRatio_ClampsAndHandlesInvalidInput()
    {
        Assert.Equal(0.0, CueTelemetryHelper.ComputeProgressRatio(null, 30.0));
        Assert.Equal(0.0, CueTelemetryHelper.ComputeProgressRatio(10.0, 0.0));
        Assert.Equal(0.0, CueTelemetryHelper.ComputeProgressRatio(30.0, 30.0));
        Assert.Equal(0.75, CueTelemetryHelper.ComputeProgressRatio(7.5, 30.0), precision: 4);
        Assert.Equal(1.0, CueTelemetryHelper.ComputeProgressRatio(0.0, 30.0));
        Assert.Equal(1.0, CueTelemetryHelper.ComputeProgressRatio(-2.0, 30.0));
    }

    [Fact]
    public void CueMediaSeekGuard_BlocksStaleEofAfterPlayFromStartUntilSeekZeroConfirmed()
    {
        CueMediaSeekGuard guard = new();
        Guid run1 = Guid.NewGuid();

        // Clip precedentemente rimasta a fine corsa (pos=30.0 / dur=30.0): NON deve triggerare
        Assert.False(guard.ShouldReportProgress(run1, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 30.0, durationSeconds: 30.0));
        Assert.True(guard.IsAwaitingStartReset);
        Assert.False(guard.ShouldReportProgress(run1, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 29.7, durationSeconds: 30.0));

        // Seek a 0 applicato (pos=0.05s): guardia sbloccata
        Assert.True(guard.ShouldReportProgress(run1, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 0.05, durationSeconds: 30.0));
        Assert.False(guard.IsAwaitingStartReset);

        // Quando il video arriva realmente alla fine, il reporting è consentito
        Assert.True(guard.ShouldReportProgress(run1, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 29.8, durationSeconds: 30.0));

        // Su un nuovo runToken (es. Re-Fire), la guardia si riarma
        Guid run2 = Guid.NewGuid();
        Assert.False(guard.ShouldReportProgress(run2, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 29.9, durationSeconds: 30.0));
        Assert.True(guard.ShouldReportProgress(run2, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 0.0, durationSeconds: 30.0));
    }

    [Fact]
    public void CueMediaSeekGuard_AllowsImmediateReportingForResumeAndBlocksWhenPaused()
    {
        CueMediaSeekGuard guard = new();
        Guid run = Guid.NewGuid();

        Assert.False(guard.ShouldReportProgress(run, CueMediaStartMode.Resume, isPlaying: false, positionSeconds: 29.8, durationSeconds: 30.0));
        Assert.True(guard.ShouldReportProgress(run, CueMediaStartMode.Resume, isPlaying: true, positionSeconds: 29.8, durationSeconds: 30.0));
        Assert.False(guard.ShouldReportProgress(Guid.Empty, CueMediaStartMode.Resume, isPlaying: true, positionSeconds: 5.0, durationSeconds: 30.0));
        Assert.False(guard.ShouldReportProgress(run, CueMediaStartMode.Resume, isPlaying: true, positionSeconds: 0.0, durationSeconds: 0.0));
    }

    [Fact]
    public async Task CueMediaSeekGuard_WithShowCueEngine_PreventsPrematureAutoFollowOnStaleEof()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("clip-1", "cam-1");
        using ShowCueEngine engine = new(bridge, clock);
        CueMediaSeekGuard guard = new();

        CueItem cue1 = new()
        {
            Number = "1",
            Type = CueItemType.Standard,
            Title = "Video Esperienza",
            Video = new CueVideoAction
            {
                TargetSourceId = "clip-1",
                Transition = CueTransitionMode.Cut,
                MediaStartMode = CueMediaStartMode.PlayFromStart,
                EndOfMedia = new CueEndOfMediaAction
                {
                    Behavior = CueEndOfMediaBehavior.AutoFollowNextCue,
                    PreRollOffsetMs = 400
                }
            }
        };
        CueItem cue2 = new()
        {
            Number = "2",
            Type = CueItemType.Standard,
            Title = "Camera Oratore",
            Video = new CueVideoAction
            {
                TargetSourceId = "cam-1",
                Transition = CueTransitionMode.Fade
            }
        };

        engine.LoadSheet(new ShowCueSheet { GoDebounceMs = 0, Cues = [cue1, cue2] });

        CueGoResult go1 = await engine.GoAsync();
        Assert.True(go1.Executed);
        Assert.Equal(CueEngineState.AutoFollowArmed, engine.CurrentSnapshot.State);
        Guid token = engine.CurrentSnapshot.ActiveRunToken;

        // Tick 1 (stale EOF 0.0s prima che il seek a 0 sia applicato): bloccato dalla guardia
        if (guard.ShouldReportProgress(token, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 30.0, durationSeconds: 30.0))
        {
            await engine.ReportActiveMediaProgressAsync(token, 0.0);
        }

        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(CueEngineState.AutoFollowArmed, engine.CurrentSnapshot.State);

        // Tick 2 (seek applicato a 0.1s): inizia reporting progress senza triggerare
        Assert.True(guard.ShouldReportProgress(token, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 0.1, durationSeconds: 30.0));
        bool triggeredEarly = await engine.ReportActiveMediaProgressAsync(token, 29.9);
        Assert.False(triggeredEarly);
        Assert.Equal(29.9, engine.CurrentSnapshot.AutoFollowRemainingSec);

        // Tick 3 (fine clip reale entro preRollOffsetMs=400ms): Auto-Follow scatta
        Assert.True(guard.ShouldReportProgress(token, CueMediaStartMode.PlayFromStart, isPlaying: true, positionSeconds: 29.7, durationSeconds: 30.0));
        bool triggeredAtEnd = await engine.ReportActiveMediaProgressAsync(token, 0.3);
        Assert.True(triggeredAtEnd);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(CueEngineState.Running, engine.CurrentSnapshot.State);
    }

    [Fact]
    public void CueLocalCountdownTracker_TicksPausesResetsAndYieldsToKhTimer()
    {
        FakeTimeProvider clock = new();
        CueLocalCountdownTracker tracker = new(clock);

        Assert.False(tracker.GetSnapshot().IsActive);

        tracker.Start(30);
        CueLocalCountdownSnapshot startSnap = tracker.GetSnapshot();
        Assert.True(startSnap.IsActive);
        Assert.True(startSnap.IsRunning);
        Assert.Equal(30.0, startSnap.RemainingSeconds, precision: 3);
        Assert.Equal(0.0, startSnap.ProgressRatio, precision: 3);

        clock.Advance(TimeSpan.FromSeconds(15));
        CueLocalCountdownSnapshot midSnap = tracker.GetSnapshot();
        Assert.Equal(15.0, midSnap.RemainingSeconds, precision: 3);
        Assert.Equal(0.5, midSnap.ProgressRatio, precision: 3);
        Assert.Equal(CueRemainingSeverity.Warning, CueTelemetryHelper.GetRemainingSeverity(midSnap.RemainingSeconds));

        tracker.Pause();
        clock.Advance(TimeSpan.FromSeconds(10));
        CueLocalCountdownSnapshot pausedSnap = tracker.GetSnapshot();
        Assert.True(pausedSnap.IsActive);
        Assert.False(pausedSnap.IsRunning);
        Assert.Equal(15.0, pausedSnap.RemainingSeconds, precision: 3);

        tracker.Start(4);
        clock.Advance(TimeSpan.FromSeconds(10));
        CueLocalCountdownSnapshot endedSnap = tracker.GetSnapshot();
        Assert.True(endedSnap.IsActive);
        Assert.False(endedSnap.IsRunning);
        Assert.Equal(0.0, endedSnap.RemainingSeconds, precision: 3);
        Assert.Equal(1.0, endedSnap.ProgressRatio, precision: 3);
        Assert.Equal(CueRemainingSeverity.Critical, CueTelemetryHelper.GetRemainingSeverity(endedSnap.RemainingSeconds));

        tracker.SyncKhTimer();
        Assert.False(tracker.GetSnapshot().IsActive);
    }
}
