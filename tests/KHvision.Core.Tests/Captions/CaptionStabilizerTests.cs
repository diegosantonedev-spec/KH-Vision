using KHvision.Core.Captions;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class CaptionStabilizerTests
{
    [Fact]
    public void ProcessSegment_WrapsToTwoLinesOnWordBoundariesWithoutSplittingNormalWords()
    {
        var clock = new FakeTimeProvider();
        var settings = new CaptionsSettings
        {
            MaxCharsPerLine = 32,
            MaxLines = 2
        };
        var stabilizer = new CaptionStabilizer(settings, clock);

        bool accepted = stabilizer.ProcessSegment(new CaptionSegment(
            Id: Guid.NewGuid(),
            Text: "Welcome everyone to this morning broadcast session",
            TranslatedText: null,
            DetectedLanguage: "en",
            IsFinal: true,
            Confidence: 0.95f,
            TimestampUtc: clock.GetUtcNow()));

        Assert.True(accepted);
        CaptionDisplayState state = stabilizer.CurrentState;
        Assert.True(state.HasVisibleText);
        Assert.Equal("Welcome everyone to this morning", state.Line1);
        Assert.Equal("broadcast session", state.Line2);
        Assert.True(state.Line1.Length <= 32);
        Assert.True(state.Line2.Length <= 32);
        Assert.Equal("en", state.DetectedLanguage);
        Assert.False(state.IsTranslated);
        Assert.Equal(1, state.SequenceNumber);
    }

    [Fact]
    public void ProcessSegment_RollsSmoothlyKeepingLastMaxLinesOnLongText()
    {
        var clock = new FakeTimeProvider();
        var settings = new CaptionsSettings
        {
            MaxCharsPerLine = 24,
            MaxLines = 2
        };
        var stabilizer = new CaptionStabilizer(settings, clock);

        const string longText =
            "First sentence opens the event and then the second part continues smoothly onto the final visible lines";

        bool accepted = stabilizer.ProcessSegment(new CaptionSegment(
            Id: Guid.NewGuid(),
            Text: longText,
            TranslatedText: null,
            DetectedLanguage: "en",
            IsFinal: true,
            Confidence: 0.92f,
            TimestampUtc: clock.GetUtcNow()));

        Assert.True(accepted);
        CaptionDisplayState state = stabilizer.CurrentState;
        Assert.True(state.Line1.Length <= 24);
        Assert.True(state.Line2.Length <= 24);
        Assert.Contains("visible lines", $"{state.Line1} {state.Line2}", StringComparison.Ordinal);
        Assert.DoesNotContain("First sentence", state.Line1, StringComparison.Ordinal);
        Assert.DoesNotContain("First sentence", state.Line2, StringComparison.Ordinal);
    }

    [Fact]
    public void ProcessSegment_SplitsOversizedSingleWordAtMaxCharsPerLine()
    {
        var clock = new FakeTimeProvider();
        var settings = new CaptionsSettings
        {
            MaxCharsPerLine = 24,
            MaxLines = 2
        };
        var stabilizer = new CaptionStabilizer(settings, clock);

        string hugeWord = new string('A', 30) + new string('B', 10);

        bool accepted = stabilizer.ProcessSegment(new CaptionSegment(
            Id: Guid.NewGuid(),
            Text: hugeWord,
            TranslatedText: null,
            DetectedLanguage: "en",
            IsFinal: true,
            Confidence: 0.9f,
            TimestampUtc: clock.GetUtcNow()));

        Assert.True(accepted);
        CaptionDisplayState state = stabilizer.CurrentState;
        Assert.Equal(new string('A', 24), state.Line1);
        Assert.Equal("AAAAAABBBBBBBBBB", state.Line2);
        Assert.True(state.Line1.Length <= 24);
        Assert.True(state.Line2.Length <= 24);
    }

    [Fact]
    public void ProcessSegment_InterimUpdatesReplaceWithoutDuplication_ThenFinalCommits()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings { MaxCharsPerLine = 42, MaxLines = 2 }, clock);
        Guid segmentId = Guid.NewGuid();

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            segmentId, "Buongiorno a", null, "it", IsFinal: false, 0.7f, clock.GetUtcNow())));
        Assert.Equal("Buongiorno a", stabilizer.CurrentState.Line1);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            segmentId, "Buongiorno a tutti", null, "it", IsFinal: false, 0.85f, clock.GetUtcNow())));
        Assert.Equal("Buongiorno a tutti", stabilizer.CurrentState.Line1);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            segmentId, "Buongiorno a tutti voi.", null, "it", IsFinal: true, 0.96f, clock.GetUtcNow())));
        Assert.Equal("Buongiorno a tutti voi.", stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);
    }

    [Fact]
    public void CheckExpiration_DeterministicWithFakeTimeProvider_ClearsAtExactThreshold()
    {
        var clock = new FakeTimeProvider();
        var settings = new CaptionsSettings { AutoClearSilenceSec = 6.0 };
        var stabilizer = new CaptionStabilizer(settings, clock);

        var states = new List<CaptionDisplayState>();
        var events = new List<CaptionBroadcastEvent>();
        stabilizer.DisplayStateChanged += (_, s) => states.Add(s);
        stabilizer.BroadcastEventEmitted += (_, e) => events.Add(e);

        DateTimeOffset start = clock.GetUtcNow();
        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Il programma sta per iniziare.",
            null,
            "it",
            IsFinal: true,
            Confidence: 0.95f,
            TimestampUtc: start)));

        Assert.Equal(start.AddSeconds(6.0), stabilizer.CurrentState.ExpiresAtUtc);
        Assert.Single(events);
        Assert.False(events[0].IsCleared);

        // At 5.9s: must NOT clear yet
        clock.Advance(TimeSpan.FromSeconds(5.9));
        Assert.False(stabilizer.CheckExpiration());
        Assert.True(stabilizer.CurrentState.HasVisibleText);
        Assert.Equal("Il programma sta per iniziare.", stabilizer.CurrentState.Line1);
        Assert.Single(events);

        // At 6.0s exact: MUST clear and emit clear broadcast event
        clock.Advance(TimeSpan.FromSeconds(0.1));
        Assert.True(stabilizer.CheckExpiration());

        CaptionDisplayState clearedState = stabilizer.CurrentState;
        Assert.False(clearedState.HasVisibleText);
        Assert.Equal(string.Empty, clearedState.Line1);
        Assert.Equal(string.Empty, clearedState.Line2);
        Assert.Null(clearedState.ExpiresAtUtc);
        Assert.Equal(2, clearedState.SequenceNumber);

        Assert.Equal(2, events.Count);
        Assert.True(events[1].IsCleared);
        Assert.Equal(string.Empty, events[1].Text);
        Assert.Equal(clearedState.SequenceNumber, events[1].SequenceNumber);

        // Subsequent CheckExpiration after already cleared is a no-op
        clock.Advance(TimeSpan.FromSeconds(2.0));
        Assert.False(stabilizer.CheckExpiration());
        Assert.Equal(2, events.Count);
        Assert.Equal(2, states.Count);
    }

    [Fact]
    public void TriggerPanicClear_ClearsImmediatelyBlocksIncomingSegments_AndResumeFromPanicRestores()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings(), clock);
        stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running);
        stabilizer.SetOnAir(true);

        var broadcastEvents = new List<CaptionBroadcastEvent>();
        stabilizer.BroadcastEventEmitted += (_, e) => broadcastEvents.Add(e);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Messaggio in onda.", null, "it", true, 0.9f, clock.GetUtcNow())));
        Assert.True(stabilizer.CurrentState.HasVisibleText);

        long seqBeforePanic = stabilizer.CurrentState.SequenceNumber;

        stabilizer.TriggerPanicClear();

        CaptionDisplayState panicState = stabilizer.CurrentState;
        Assert.True(panicState.IsPanicMuted);
        Assert.Equal(CaptionPipelineStatus.PanicMuted, panicState.Status);
        Assert.False(panicState.HasVisibleText);
        Assert.Equal(string.Empty, panicState.Line1);
        Assert.Equal(string.Empty, panicState.Line2);
        Assert.Null(panicState.ExpiresAtUtc);
        Assert.True(panicState.SequenceNumber > seqBeforePanic);

        CaptionBroadcastEvent clearEvt = broadcastEvents[^1];
        Assert.True(clearEvt.IsCleared);
        Assert.Equal(panicState.SequenceNumber, clearEvt.SequenceNumber);

        // Incoming segments while PanicMuted must be ignored completely
        int eventCountWhileMuted = broadcastEvents.Count;
        long seqWhileMuted = stabilizer.CurrentState.SequenceNumber;

        bool acceptedWhileMuted = stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Questo testo non deve apparire.", null, "it", true, 0.99f, clock.GetUtcNow()));

        Assert.False(acceptedWhileMuted);
        Assert.False(stabilizer.CurrentState.HasVisibleText);
        Assert.Equal(seqWhileMuted, stabilizer.CurrentState.SequenceNumber);
        Assert.Equal(eventCountWhileMuted, broadcastEvents.Count);

        // ResumeFromPanic restores reception with a clean buffer
        stabilizer.ResumeFromPanic();
        Assert.False(stabilizer.CurrentState.IsPanicMuted);
        Assert.Equal(CaptionPipelineStatus.Running, stabilizer.CurrentState.Status);

        bool acceptedAfterResume = stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Ripresa regolare.", null, "it", true, 0.95f, clock.GetUtcNow()));

        Assert.True(acceptedAfterResume);
        Assert.Equal("Ripresa regolare.", stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);
        Assert.False(broadcastEvents[^1].IsCleared);
        Assert.Equal("Ripresa regolare.", broadcastEvents[^1].Text);
    }

    [Fact]
    public void SequenceNumbers_IncreaseMonotonicallyAcrossStateChangesAndBroadcastEvents_WithTranslation()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings(), clock);

        var observedStateSeqs = new List<long>();
        var observedEventSeqs = new List<long>();
        var observedEvents = new List<CaptionBroadcastEvent>();

        stabilizer.DisplayStateChanged += (_, s) => observedStateSeqs.Add(s.SequenceNumber);
        stabilizer.BroadcastEventEmitted += (_, e) =>
        {
            observedEventSeqs.Add(e.SequenceNumber);
            observedEvents.Add(e);
        };

        stabilizer.SetPipelineStatus(CaptionPipelineStatus.Starting);
        stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running);
        stabilizer.SetOnAir(true);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            Text: "Benvenuti all'evento.",
            TranslatedText: "Welcome to the event.",
            DetectedLanguage: "IT",
            IsFinal: true,
            Confidence: 0.94f,
            TimestampUtc: clock.GetUtcNow())));

        Assert.True(stabilizer.CurrentState.IsTranslated);
        Assert.Equal("Welcome to the event.", stabilizer.CurrentState.Line1);
        Assert.Equal("it", stabilizer.CurrentState.DetectedLanguage);

        Assert.Single(observedEvents);
        Assert.Equal("Benvenuti all'evento.", observedEvents[0].Text);
        Assert.Equal("Welcome to the event.", observedEvents[0].TranslatedText);
        Assert.Equal("it", observedEvents[0].SourceLanguage);
        Assert.False(observedEvents[0].IsCleared);

        // Hallucination segment should NOT increment SequenceNumber or emit events
        long seqBeforeHallucination = stabilizer.CurrentState.SequenceNumber;
        Assert.False(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            Text: "Thank you for watching!",
            TranslatedText: null,
            DetectedLanguage: "en",
            IsFinal: true,
            Confidence: 0.4f,
            TimestampUtc: clock.GetUtcNow())));
        Assert.Equal(seqBeforeHallucination, stabilizer.CurrentState.SequenceNumber);

        clock.Advance(TimeSpan.FromSeconds(6.0));
        Assert.True(stabilizer.CheckExpiration());

        stabilizer.SetOnAir(false);

        Assert.True(observedStateSeqs.Count >= 5);
        for (int i = 1; i < observedStateSeqs.Count; i++)
        {
            Assert.True(observedStateSeqs[i] > observedStateSeqs[i - 1]);
        }

        Assert.Equal(2, observedEventSeqs.Count);
        Assert.True(observedEventSeqs[1] > observedEventSeqs[0]);
    }

    [Fact]
    public void ProcessSegment_MultipleInterimsEvenWithDifferentIds_ReplaceDraftWithoutDuplicationAndCommitCleanly()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings { MaxCharsPerLine = 48, MaxLines = 2 }, clock);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Questa mattina parliamo", null, "it", IsFinal: false, 0.7f, clock.GetUtcNow())));
        Assert.Equal("Questa mattina parliamo", stabilizer.CurrentState.Line1);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Questa mattina parliamo di regia", null, "it", IsFinal: false, 0.85f, clock.GetUtcNow())));
        Assert.Equal("Questa mattina parliamo di regia", stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);

        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Questa mattina parliamo di regia live.", null, "it", IsFinal: true, 0.95f, clock.GetUtcNow())));
        Assert.Equal("Questa mattina parliamo di regia live.", stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);
    }

    [Fact]
    public void ProcessSegment_ForcedCutOverlap_DeduplicatesBoundaryWordsAcrossFinalAndInterimSegments()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings { MaxCharsPerLine = 64, MaxLines = 2 }, clock);

        // Segmento 1 chiuso al taglio forzato 4.2s
        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            "E poi disse ai suoi",
            null,
            "it",
            IsFinal: true,
            Confidence: 0.95f,
            TimestampUtc: clock.GetUtcNow())));
        Assert.Equal("E poi disse ai suoi", stabilizer.CurrentState.Line1);

        // Intermedio del segmento 2 con overlap 300 ms ("ai suoi" ripetuto all'inizio)
        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            "ai suoi discepoli di",
            null,
            "it",
            IsFinal: false,
            Confidence: 0.85f,
            TimestampUtc: clock.GetUtcNow())));
        Assert.Equal("E poi disse ai suoi discepoli di", stabilizer.CurrentState.Line1);

        // Finale del segmento 2: consolida senza duplicare "ai suoi"
        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Ai suoi discepoli di ascoltare.",
            null,
            "it",
            IsFinal: true,
            Confidence: 0.96f,
            TimestampUtc: clock.GetUtcNow())));
        Assert.Equal("E poi disse ai suoi discepoli di ascoltare.", stabilizer.CurrentState.Line1);

        // Duplicato completo del suffisso viene scartato senza incrementare SequenceNumber
        long seqBeforeDup = stabilizer.CurrentState.SequenceNumber;
        Assert.False(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(),
            "di ascoltare",
            null,
            "it",
            IsFinal: true,
            Confidence: 0.8f,
            TimestampUtc: clock.GetUtcNow())));
        Assert.Equal(seqBeforeDup, stabilizer.CurrentState.SequenceNumber);
    }

    [Fact]
    public void ApplyTimedCaption_ReplacesCleanlyWithoutAccumulating_DeduplicatesAndClearsImmediately()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings
        {
            MaxCharsPerLine = 32,
            MaxLines = 2,
            AutoClearSilenceSec = 6.0
        }, clock);
        stabilizer.SetOnAir(true);

        var states = new List<CaptionDisplayState>();
        var events = new List<CaptionBroadcastEvent>();
        stabilizer.DisplayStateChanged += (_, s) => states.Add(s);
        stabilizer.BroadcastEventEmitted += (_, e) => events.Add(e);

        // Seed con un segmento live precedente: ApplyTimedCaption deve sostituire pulitamente senza accodare
        Assert.True(stabilizer.ProcessSegment(new CaptionSegment(
            Guid.NewGuid(), "Frase live precedente.", null, "it", IsFinal: true, 0.9f, clock.GetUtcNow())));
        Assert.Equal("Frase live precedente.", stabilizer.CurrentState.Line1);

        int stateCountBefore = states.Count;
        int eventCountBefore = events.Count;

        // Cue temporizzato 1 (multi-linea SRT): sostituisce completamente il testo precedente
        Assert.True(stabilizer.ApplyTimedCaption("Prima riga video\nSeconda riga video", "it", isTranslated: false));
        Assert.Equal("Prima riga video", stabilizer.CurrentState.Line1);
        Assert.Equal("Seconda riga video", stabilizer.CurrentState.Line2);
        Assert.True(stabilizer.CurrentState.IsOnAir);
        Assert.Null(stabilizer.CurrentState.ExpiresAtUtc);
        Assert.Equal(stateCountBefore + 1, states.Count);
        Assert.Equal(eventCountBefore + 1, events.Count);
        Assert.False(events[^1].IsCleared);
        Assert.Equal("Prima riga video Seconda riga video", events[^1].Text);

        // Richiamata sullo stesso testo (es. tick successivo 120ms): NO-OP, nessun evento duplicato
        Assert.False(stabilizer.ApplyTimedCaption("Prima riga video\nSeconda riga video", "it", isTranslated: false));
        Assert.Equal(stateCountBefore + 1, states.Count);
        Assert.Equal(eventCountBefore + 1, events.Count);

        // Cue temporizzato 2: sostituisce pulitamente senza accodare al cue 1
        Assert.True(stabilizer.ApplyTimedCaption("Nuova battuta tradotta", "en", isTranslated: true));
        Assert.Equal("Nuova battuta tradotta", stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);
        Assert.True(stabilizer.CurrentState.IsTranslated);
        Assert.Equal("Nuova battuta tradotta", events[^1].TranslatedText);

        // Pausa tra battute (null/vuoto): svuota subito senza attendere AutoClearSilenceSec
        Assert.True(stabilizer.ApplyTimedCaption(null, null, isTranslated: false));
        Assert.False(stabilizer.CurrentState.HasVisibleText);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line1);
        Assert.Equal(string.Empty, stabilizer.CurrentState.Line2);
        Assert.True(events[^1].IsCleared);

        // Secondo clear consecutivo su stato già vuoto: NO-OP
        int countAfterClear = events.Count;
        Assert.False(stabilizer.ApplyTimedCaption("   ", null, isTranslated: false));
        Assert.Equal(countAfterClear, events.Count);
    }

    [Fact]
    public void ApplyTimedCaption_RespectsPanicClearAndPreservesIsOnAir()
    {
        var clock = new FakeTimeProvider();
        var stabilizer = new CaptionStabilizer(new CaptionsSettings(), clock);
        stabilizer.SetPipelineStatus(CaptionPipelineStatus.Running);
        stabilizer.SetOnAir(false);

        var events = new List<CaptionBroadcastEvent>();
        stabilizer.BroadcastEventEmitted += (_, e) => events.Add(e);

        // Funziona anche in OFF AIR (per anteprima console) mantenendo IsOnAir == false
        Assert.True(stabilizer.ApplyTimedCaption("Anteprima video", "it", isTranslated: false));
        Assert.False(stabilizer.CurrentState.IsOnAir);
        Assert.Equal("Anteprima video", stabilizer.CurrentState.Line1);

        // Attiva ON AIR e poi PANIC CLEAR
        stabilizer.SetOnAir(true);
        stabilizer.TriggerPanicClear();
        Assert.True(stabilizer.CurrentState.IsPanicMuted);
        Assert.False(stabilizer.CurrentState.HasVisibleText);

        int eventsWhileMuted = events.Count;
        long seqWhileMuted = stabilizer.CurrentState.SequenceNumber;

        // Durante PANIC CLEAR qualsiasi sottotitolo timed deve essere completamente ignorato
        Assert.False(stabilizer.ApplyTimedCaption("Non deve comparire in PANIC", "it", isTranslated: false));
        Assert.False(stabilizer.CurrentState.HasVisibleText);
        Assert.Equal(eventsWhileMuted, events.Count);
        Assert.Equal(seqWhileMuted, stabilizer.CurrentState.SequenceNumber);

        // Dopo RESUME accetta subito il sottotitolo temporizzato corrente
        stabilizer.ResumeFromPanic();
        Assert.False(stabilizer.CurrentState.IsPanicMuted);
        Assert.True(stabilizer.ApplyTimedCaption("Sottotitolo ripreso", "it", isTranslated: false));
        Assert.Equal("Sottotitolo ripreso", stabilizer.CurrentState.Line1);
        Assert.True(stabilizer.CurrentState.IsOnAir);
        Assert.Equal("Sottotitolo ripreso", events[^1].Text);
        Assert.False(events[^1].IsCleared);
    }
}
