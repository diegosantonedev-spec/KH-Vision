using KHvision.Core.Cues;
using Xunit;

namespace KHvision.Core.Tests;

public sealed class ShowCueEngineTests
{
    private static CueItem CreateHeader(string title) => new()
    {
        Type = CueItemType.SectionHeader,
        Title = title
    };

    private static CueItem CreateStandardCue(
        string number,
        string title,
        string? sourceId = null,
        CueEndOfMediaBehavior endBehavior = CueEndOfMediaBehavior.None,
        int preRollOffsetMs = CueEndOfMediaAction.DefaultPreRollOffsetMs) => new()
    {
        Number = number,
        Type = CueItemType.Standard,
        Title = title,
        Video = sourceId is null && endBehavior == CueEndOfMediaBehavior.None
            ? null
            : new CueVideoAction
            {
                TargetSourceId = sourceId,
                Transition = CueTransitionMode.Cut,
                MediaStartMode = CueMediaStartMode.PlayFromStart,
                EndOfMedia = endBehavior == CueEndOfMediaBehavior.None
                    ? null
                    : new CueEndOfMediaAction
                    {
                        Behavior = endBehavior,
                        PreRollOffsetMs = preRollOffsetMs
                    }
            }
    };

    private static CueItem CreateNoteCue(string number, string title, string stageMessage) => new()
    {
        Number = number,
        Type = CueItemType.NoteOnly,
        Title = title,
        Stage = new CueStageAction { StageMessage = stageMessage }
    };

    [Fact]
    public async Task NavigationAndGo_AlwaysSkipSectionHeaders()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2", "cam-3");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem header1 = CreateHeader("PARTE 1");
        CueItem cue1 = CreateStandardCue("1", "Apertura", "cam-1");
        CueItem header2 = CreateHeader("PARTE 2");
        CueItem header3 = CreateHeader("SOTTOSEZIONE");
        CueItem cue2 = CreateStandardCue("2", "Discorso", "cam-2");
        CueItem cue3 = CreateStandardCue("3", "Chiusura", "cam-3");

        ShowCueSheet sheet = new()
        {
            GoDebounceMs = 0,
            Cues = [header1, cue1, header2, header3, cue2, cue3]
        };

        engine.LoadSheet(sheet);

        Assert.Equal(CueEngineState.Idle, engine.CurrentSnapshot.State);
        Assert.Null(engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.StandbyCueId);

        // SetStandbyCue rifiuta SectionHeader e ID sconosciuti
        Assert.False(engine.SetStandbyCue(header2.Id));
        Assert.False(engine.SetStandbyCue(Guid.NewGuid()));
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.StandbyCueId);

        // MoveStandbyNext salta header2 e header3 atterrando su cue2
        Assert.True(engine.MoveStandbyNext());
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);

        // MoveStandbyPrevious salta header3 e header2 tornando su cue1
        Assert.True(engine.MoveStandbyPrevious());
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.StandbyCueId);

        // Prima di cue1 c'è solo header1 -> false
        Assert.False(engine.MoveStandbyPrevious());

        // GO su cue1 avanza standby a cue2 saltando header2 e header3
        CueGoResult go1 = await engine.GoAsync();
        Assert.True(go1.Executed);
        Assert.Equal(cue1.Id, go1.ExecutedCue?.Id);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);

        // GO su cue2 -> standby cue3
        CueGoResult go2 = await engine.GoAsync();
        Assert.True(go2.Executed);
        Assert.Equal(cue3.Id, engine.CurrentSnapshot.StandbyCueId);

        // GO su cue3 -> fine scaletta (standby null)
        CueGoResult go3 = await engine.GoAsync();
        Assert.True(go3.Executed);
        Assert.Equal(cue3.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Null(engine.CurrentSnapshot.StandbyCueId);

        // Ulteriore GO a fine scaletta -> NoStandbyCue
        CueGoResult go4 = await engine.GoAsync();
        Assert.False(go4.Executed);
        Assert.Equal(CueGoBlockReason.NoStandbyCue, go4.BlockReason);

        // StopAndReset riporta a Idle sul primo cue eseguibile
        engine.StopAndReset();
        Assert.Equal(CueEngineState.Idle, engine.CurrentSnapshot.State);
        Assert.Null(engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(Guid.Empty, engine.CurrentSnapshot.ActiveRunToken);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.StandbyCueId);
    }

    [Fact]
    public async Task GoDebounce_BlocksRapidDoubleClick_AndAllowsAfterWindowExpires()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Cue 1", "cam-1");
        CueItem cue2 = CreateStandardCue("2", "Cue 2", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            GoDebounceMs = 450,
            Cues = [cue1, cue2]
        });

        CueGoResult first = await engine.GoAsync();
        Assert.True(first.Executed);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);

        // 200ms dopo -> bloccato dal debounce (450ms) senza toccare stato né bridge
        clock.AdvanceMs(200);
        CueRuntimeSnapshot snapshotBeforeDebounce = engine.CurrentSnapshot;
        int stateEvents = 0;
        engine.StateChanged += (_, _) => stateEvents++;

        CueGoResult debounced = await engine.GoAsync();
        Assert.False(debounced.Executed);
        Assert.Equal(CueGoBlockReason.Debounced, debounced.BlockReason);
        Assert.Equal(snapshotBeforeDebounce, engine.CurrentSnapshot);
        Assert.Equal(0, stateEvents);
        Assert.Single(bridge.ExecutedCues);

        // Avanzando di altri 251ms (totale 451ms dal primo GO) -> esegue cue2
        clock.AdvanceMs(251);
        CueGoResult second = await engine.GoAsync();
        Assert.True(second.Executed);
        Assert.Equal(cue2.Id, second.ExecutedCue?.Id);
        Assert.Equal(2, bridge.ExecutedCues.Count);
        Assert.Equal(1, stateEvents);
    }

    [Fact]
    public async Task PreFlightCheck_WhenSourceMissing_BlocksGoSetsWarningAndPreservesStandby()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1"); // "video-missing" assente
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cueMissing = CreateStandardCue("1", "Video Scollegato", "video-missing");
        CueItem cueNext = CreateStandardCue("2", "Camera 1", "cam-1");

        engine.LoadSheet(new ShowCueSheet
        {
            Cues = [cueMissing, cueNext]
        });

        CueRuntimeSnapshot? emittedSnapshot = null;
        engine.StateChanged += (_, snap) => emittedSnapshot = snap;

        CueGoResult result = await engine.GoAsync();

        Assert.False(result.Executed);
        Assert.Equal(CueGoBlockReason.PreFlightSourceMissing, result.BlockReason);
        Assert.Empty(bridge.ExecutedCues);
        Assert.Equal(cueMissing.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Null(engine.CurrentSnapshot.ActiveCueId);
        Assert.False(string.IsNullOrWhiteSpace(engine.CurrentSnapshot.LastWarning));
        Assert.Contains("video-missing", engine.CurrentSnapshot.LastWarning, StringComparison.Ordinal);
        Assert.Equal(engine.CurrentSnapshot, emittedSnapshot);
    }

    [Fact]
    public async Task AutoPreviewNextCue_PreloadsNextExecutableVideoSourceSkippingHeaders()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Uno", "cam-1");
        CueItem header = CreateHeader("SEZIONE 2");
        CueItem cue2 = CreateStandardCue("2", "Due", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            AutoPreviewNextCue = true,
            Cues = [cue1, header, cue2]
        });

        CueGoResult result = await engine.GoAsync();

        Assert.True(result.Executed);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Equal(["cam-2"], bridge.PreloadedSources);
        Assert.Null(engine.CurrentSnapshot.LastWarning);
    }

    [Fact]
    public async Task AutoPreviewFailure_SetsWarningButDoesNotFailGo()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2")
        {
            PreloadHandler = (_, _) => throw new InvalidOperationException("Decoder occupato")
        };
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Uno", "cam-1");
        CueItem cue2 = CreateStandardCue("2", "Due", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            AutoPreviewNextCue = true,
            Cues = [cue1, cue2]
        });

        CueGoResult result = await engine.GoAsync();

        Assert.True(result.Executed);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Contains("Decoder occupato", engine.CurrentSnapshot.LastWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualOverride_CancelsPendingAutoFollowKeepsStandbyAndAllowsCleanResume()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("vid-1", "cam-2");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue(
            "1",
            "Video con AutoFollow",
            "vid-1",
            CueEndOfMediaBehavior.AutoFollowNextCue,
            preRollOffsetMs: 400);
        CueItem cue2 = CreateStandardCue("2", "Camera Oratore", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            GoDebounceMs = 450,
            Cues = [cue1, cue2]
        });

        CueGoResult go1 = await engine.GoAsync();
        Assert.True(go1.Executed);
        Assert.Equal(CueEngineState.AutoFollowArmed, engine.CurrentSnapshot.State);
        Guid token1 = engine.CurrentSnapshot.ActiveRunToken;
        Assert.NotEqual(Guid.Empty, token1);

        // Intervento manuale operatore
        engine.NotifyManualOverride("Taglio manuale operatore");

        Assert.Equal(CueEngineState.Overridden, engine.CurrentSnapshot.State);
        Assert.Equal(Guid.Empty, engine.CurrentSnapshot.ActiveRunToken);
        Assert.Null(engine.CurrentSnapshot.AutoFollowRemainingSec);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);

        // Un tick di fine media con il vecchio token non deve far scattare l'Auto-Follow
        bool fired = await engine.ReportActiveMediaProgressAsync(token1, remainingSeconds: 0.1);
        Assert.False(fired);
        Assert.Single(bridge.ExecutedCues);

        // Il prossimo GO riprende pulitamente dal Cue 2 rimasto in Standby
        clock.AdvanceMs(500);
        CueGoResult go2 = await engine.GoAsync();
        Assert.True(go2.Executed);
        Assert.Equal(cue2.Id, go2.ExecutedCue?.Id);
        Assert.Equal(CueEngineState.Running, engine.CurrentSnapshot.State);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.ActiveCueId);
    }

    [Fact]
    public async Task AutoFollow_UpdatesCountdownIgnoresStaleTokensRespectsHoldAndSingleFiresAtPreRoll()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("vid-1", "cam-2", "cam-3");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue(
            "1",
            "Video Breve",
            "vid-1",
            CueEndOfMediaBehavior.AutoFollowNextCue,
            preRollOffsetMs: 400);
        CueItem cue2 = CreateStandardCue("2", "Camera 2", "cam-2");
        CueItem cue3 = CreateStandardCue("3", "Camera 3", "cam-3");

        engine.LoadSheet(new ShowCueSheet
        {
            GoDebounceMs = 450,
            Cues = [cue1, cue2, cue3]
        });

        CueGoResult go1 = await engine.GoAsync();
        Assert.True(go1.Executed);
        Assert.Equal(CueEngineState.AutoFollowArmed, engine.CurrentSnapshot.State);
        Guid token1 = engine.CurrentSnapshot.ActiveRunToken;

        // Token errato o vuoto -> ignorato silenziosamente
        Assert.False(await engine.ReportActiveMediaProgressAsync(Guid.NewGuid(), 0.1));
        Assert.False(await engine.ReportActiveMediaProgressAsync(Guid.Empty, 0.1));
        Assert.Null(engine.CurrentSnapshot.AutoFollowRemainingSec);

        // Sopra soglia pre-roll (2.5s > 0.4s) -> aggiorna countdown senza sparare GO
        Assert.False(await engine.ReportActiveMediaProgressAsync(token1, 2.5));
        Assert.Equal(2.5, engine.CurrentSnapshot.AutoFollowRemainingSec);
        Assert.Single(bridge.ExecutedCues);

        // Con Hold attivo, anche sotto soglia non scatta
        engine.SetAutoFollowHold(true);
        Assert.True(engine.CurrentSnapshot.IsAutoFollowHeld);
        Assert.False(await engine.ReportActiveMediaProgressAsync(token1, 0.2));
        Assert.Single(bridge.ExecutedCues);

        // Riattivando Hold con ToggleAutoFollowHold, il tick sotto soglia (0.35s <= 400ms)
        // scatta GO bypassando anche il debounce umano (clock non avanzato)
        engine.ToggleAutoFollowHold();
        Assert.False(engine.CurrentSnapshot.IsAutoFollowHeld);

        bool firstTrigger = await engine.ReportActiveMediaProgressAsync(token1, 0.35);
        Assert.True(firstTrigger);
        Assert.Equal(2, bridge.ExecutedCues.Count);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue3.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Equal(CueEngineState.Running, engine.CurrentSnapshot.State);

        // Garanzia single-fire: tick consecutivi ravvicinati con lo stesso token1 vengono ignorati
        Assert.False(await engine.ReportActiveMediaProgressAsync(token1, 0.20));
        Assert.False(await engine.ReportActiveMediaProgressAsync(token1, 0.05));
        Assert.False(await engine.ReportActiveMediaProgressAsync(token1, 0.00));
        Assert.Equal(2, bridge.ExecutedCues.Count);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.ActiveCueId);
    }

    [Fact]
    public async Task RefireActiveCue_And_NoteOnlyCue_BehaveDeterministically()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Camera 1", "cam-1");
        CueItem noteCue = CreateNoteCue("1.5", "Nota Palco", "Preparare microfono #2");
        CueItem cue2 = CreateStandardCue("2", "Camera 2", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            GoDebounceMs = 0,
            Cues = [cue1, noteCue, cue2]
        });

        // Esegue cue1 -> standby su noteCue
        CueGoResult go1 = await engine.GoAsync();
        Assert.True(go1.Executed);
        Guid tokenAfterGo1 = engine.CurrentSnapshot.ActiveRunToken;
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(noteCue.Id, engine.CurrentSnapshot.StandbyCueId);

        // Re-fire di cue1: rilancia cue1, aggiorna ActiveRunToken, NON sposta StandbyCueId
        CueGoResult refire = await engine.RefireActiveCueAsync();
        Assert.True(refire.Executed);
        Assert.Equal(cue1.Id, refire.ExecutedCue?.Id);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(noteCue.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.NotEqual(tokenAfterGo1, engine.CurrentSnapshot.ActiveRunToken);
        Assert.Equal(2, bridge.ExecutedCues.Count);

        // Se la sorgente del Cue attivo diventa non disponibile, il re-fire viene bloccato dal Pre-Flight Check
        bridge.SetSourceAvailable("cam-1", false);
        CueGoResult blockedRefire = await engine.RefireActiveCueAsync();
        Assert.False(blockedRefire.Executed);
        Assert.Equal(CueGoBlockReason.PreFlightSourceMissing, blockedRefire.BlockReason);
        Assert.Equal(noteCue.Id, engine.CurrentSnapshot.StandbyCueId);

        // Esegue NoteOnly: nessun pre-flight video richiesto, notifica bridge e avanza standby su cue2
        CueGoResult goNote = await engine.GoAsync();
        Assert.True(goNote.Executed);
        Assert.Equal(noteCue.Id, goNote.ExecutedCue?.Id);
        Assert.Equal(noteCue.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue2.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Equal("Preparare microfono #2", bridge.ExecutedCues[^1].Stage?.StageMessage);
    }

    [Fact]
    public async Task ConcurrentGo_WhileExecutionInFlight_ReturnsBusyWithoutDoubleFire()
    {
        FakeTimeProvider clock = new();
        TaskCompletionSource<CueExecutionOutcome> gateTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource enteredExecuteTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        FakeCueExecutionBridge bridge = new("cam-1", "cam-2")
        {
            ExecuteHandler = async (_, _) =>
            {
                enteredExecuteTcs.TrySetResult();
                return await gateTcs.Task.ConfigureAwait(false);
            }
        };

        using ShowCueEngine engine = new(bridge, clock);
        engine.LoadSheet(new ShowCueSheet
        {
            GoDebounceMs = 0,
            Cues =
            [
                CreateStandardCue("1", "Cue 1", "cam-1"),
                CreateStandardCue("2", "Cue 2", "cam-2")
            ]
        });

        Task<CueGoResult> firstGoTask = engine.GoAsync();
        await enteredExecuteTcs.Task;

        // Secondo GO concorrente mentre il primo è ancora in corso
        CueGoResult concurrentResult = await engine.GoAsync();
        Assert.False(concurrentResult.Executed);
        Assert.Equal(CueGoBlockReason.Busy, concurrentResult.BlockReason);

        gateTcs.SetResult(new CueExecutionOutcome(Succeeded: true));
        CueGoResult firstResult = await firstGoTask;
        Assert.True(firstResult.Executed);
        Assert.Single(bridge.ExecutedCues);
    }

    [Fact]
    public async Task PreloadStandbyPreviewAsync_PreloadsAfterStandbyNavigation()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Cue 1", "cam-1");
        CueItem cue2 = CreateStandardCue("2", "Cue 2", "cam-2");

        engine.LoadSheet(new ShowCueSheet
        {
            Cues = [cue1, cue2]
        });

        Assert.True(engine.MoveStandbyNext());
        await engine.PreloadStandbyPreviewAsync();

        Assert.Equal(["cam-2"], bridge.PreloadedSources);
    }

    [Fact]
    public async Task GoAsync_WhenNoSheetLoaded_ReturnsNoSheetLoaded()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new();
        using ShowCueEngine engine = new(bridge, clock);

        CueGoResult beforeLoad = await engine.GoAsync();
        Assert.False(beforeLoad.Executed);
        Assert.Equal(CueGoBlockReason.NoSheetLoaded, beforeLoad.BlockReason);

        engine.LoadSheet(null);
        CueGoResult afterClear = await engine.GoAsync();
        Assert.False(afterClear.Executed);
        Assert.Equal(CueGoBlockReason.NoSheetLoaded, afterClear.BlockReason);
    }

    [Fact]
    public async Task GoAsync_WhenBridgeExecutionFails_ReturnsExecutionFailedAndKeepsStateCoherent()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("cam-1", "cam-2")
        {
            ExecuteHandler = (_, _) => Task.FromResult(
                new CueExecutionOutcome(Succeeded: false, ErrorMessage: "Errore bridge simulato"))
        };
        using ShowCueEngine engine = new(bridge, clock);

        CueItem cue1 = CreateStandardCue("1", "Cue 1", "cam-1");
        CueItem cue2 = CreateStandardCue("2", "Cue 2", "cam-2");

        engine.LoadSheet(new ShowCueSheet { Cues = [cue1, cue2] });

        CueGoResult result = await engine.GoAsync();

        Assert.False(result.Executed);
        Assert.Equal(CueGoBlockReason.ExecutionFailed, result.BlockReason);
        Assert.Equal(CueEngineState.Idle, engine.CurrentSnapshot.State);
        Assert.Null(engine.CurrentSnapshot.ActiveCueId);
        Assert.Equal(cue1.Id, engine.CurrentSnapshot.StandbyCueId);
        Assert.Equal("Errore bridge simulato", engine.CurrentSnapshot.LastWarning);
    }

    [Fact]
    public async Task AutoFollowOnLastCue_StaysRunningBecauseNoNextStandbyExists()
    {
        FakeTimeProvider clock = new();
        FakeCueExecutionBridge bridge = new("vid-final");
        using ShowCueEngine engine = new(bridge, clock);

        CueItem finalCue = CreateStandardCue(
            "1",
            "Video Finale",
            "vid-final",
            CueEndOfMediaBehavior.AutoFollowNextCue,
            preRollOffsetMs: 400);

        engine.LoadSheet(new ShowCueSheet { Cues = [finalCue] });

        CueGoResult go = await engine.GoAsync();

        Assert.True(go.Executed);
        Assert.Equal(CueEngineState.Running, engine.CurrentSnapshot.State);
        Assert.Equal(finalCue.Id, engine.CurrentSnapshot.ActiveCueId);
        Assert.Null(engine.CurrentSnapshot.StandbyCueId);
    }
}
