using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class CaptionPipelineServiceTests : IDisposable
{
    private readonly string _tempDir;

    public CaptionPipelineServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"khv-caption-pipeline-test-{Guid.NewGuid():N}");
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
            // Ignora cleanup temp
        }
    }

    [Fact]
    public async Task StartAsync_WhenModelIsMissing_SetsModelMissingWithoutThrowing()
    {
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        int factoryCalls = 0;

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () =>
            {
                factoryCalls++;
                return new FakeSpeechTranscriber();
            },
            timeProvider: clock);

        await pipeline.StartAsync(new CaptionsSettings { SelectedModelId = CaptionModelCatalog.BaseQ51Id });

        Assert.Equal(CaptionPipelineStatus.ModelMissing, pipeline.CurrentState.Status);
        Assert.False(string.IsNullOrWhiteSpace(pipeline.CurrentState.LastError));
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task FullSegmentFlow_UpdatesStabilizerAndFansOutToMultipleSinksWithExceptionIsolation()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSpeechTranscriber();
        var fakeTap = new FakeAudioTapSource();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            programAudioTapSource: fakeTap,
            timeProvider: clock);

        var observedStates = new ConcurrentQueue<CaptionDisplayState>();
        pipeline.DisplayStateChanged += (_, s) => observedStates.Enqueue(s);

        var throwingSink = new ThrowingBroadcastSink();
        var healthySinkA = new RecordingBroadcastSink("SinkA");
        var healthySinkB = new RecordingBroadcastSink("SinkB");

        using IDisposable regThrow = pipeline.RegisterBroadcastSink(throwingSink);
        using IDisposable regA = pipeline.RegisterBroadcastSink(healthySinkA);
        using IDisposable regB = pipeline.RegisterBroadcastSink(healthySinkB);

        var settings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            AutoClearSilenceSec = 5.0
        };
        var overrides = new ProjectCaptionsOverrides
        {
            SourceLanguage = "it",
            CustomGlossary = ["KHvision", "Mario Rossi"]
        };

        await pipeline.StartAsync(settings, overrides);

        Assert.Equal(CaptionPipelineStatus.Running, pipeline.CurrentState.Status);
        Assert.NotNull(fakeTap.AttachedBuffer);
        Assert.Equal(["KHvision", "Mario Rossi"], transcriber.LastGlossaryHints);

        pipeline.SetOnAir(true);
        Assert.True(pipeline.CurrentState.IsOnAir);

        transcriber.EmitSegment(new CaptionSegment(
            Id: Guid.NewGuid(),
            Text: "Buongiorno e benvenuti alla trasmissione.",
            TranslatedText: null,
            DetectedLanguage: "it",
            IsFinal: true,
            Confidence: 0.96f,
            TimestampUtc: clock.GetUtcNow()));

        Assert.True(pipeline.CurrentState.HasVisibleText);
        Assert.Equal("Buongiorno e benvenuti alla trasmissione.", pipeline.CurrentState.Line1);
        Assert.Equal("it", pipeline.CurrentState.DetectedLanguage);

        // Exception in throwingSink must NOT stop healthySinkA or healthySinkB
        Assert.Equal(1, throwingSink.CallCount);
        CaptionBroadcastEvent evtA = Assert.Single(healthySinkA.Events);
        CaptionBroadcastEvent evtB = Assert.Single(healthySinkB.Events);
        Assert.Equal("Buongiorno e benvenuti alla trasmissione.", evtA.Text);
        Assert.Equal(evtA, evtB);
        Assert.False(evtA.IsCleared);

        await pipeline.StopAsync();
        Assert.Null(fakeTap.AttachedBuffer);
        Assert.Equal(CaptionPipelineStatus.Disabled, pipeline.CurrentState.Status);
    }

    [Fact]
    public async Task TranscriberCrash_ClearsScreenEntersRestartingAppliesBackoffAndFaultsAfterMaxAttempts()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();

        var createdTranscribers = new List<FakeSpeechTranscriber>();
        int startAttempt = 0;

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () =>
            {
                int idx = Interlocked.Increment(ref startAttempt);
                // 1st instance starts OK then crashes; next 3 restart attempts fail during StartAsync -> Faulted
                bool failOnStart = idx > 1;
                var t = new FakeSpeechTranscriber(failOnStart);
                createdTranscribers.Add(t);
                return t;
            },
            timeProvider: clock,
            restartBackoffDelays:
            [
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(6)
            ]);

        var statusHistory = new ConcurrentQueue<CaptionPipelineStatus>();
        var sink = new RecordingBroadcastSink("Monitor");
        using IDisposable reg = pipeline.RegisterBroadcastSink(sink);

        var faultedTcs = new TaskCompletionSource<CaptionDisplayState>(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.DisplayStateChanged += (_, s) =>
        {
            statusHistory.Enqueue(s.Status);
            if (s.Status == CaptionPipelineStatus.Faulted)
            {
                faultedTcs.TrySetResult(s);
            }
        };

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        // Emit visible text before crash
        createdTranscribers[0].EmitSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Testo visibile prima del crash.",
            null,
            "it",
            true,
            0.9f,
            clock.GetUtcNow()));
        Assert.True(pipeline.CurrentState.HasVisibleText);

        // Simulate native worker crash
        createdTranscribers[0].SimulateFault();

        // Screen must be cleared immediately and status set to Restarting
        Assert.Equal(CaptionPipelineStatus.Restarting, pipeline.CurrentState.Status);
        Assert.False(pipeline.CurrentState.HasVisibleText);
        Assert.Contains(sink.Events, e => e.IsCleared);

        // Advance through backoff schedule: 1s -> attempt 1 fails, 3s -> attempt 2 fails, 6s -> attempt 3 fails -> Faulted
        await WaitUntilAsync(() => pipeline.ConsecutiveRestartAttempts == 1);
        clock.Advance(TimeSpan.FromSeconds(1));

        await WaitUntilAsync(() => pipeline.ConsecutiveRestartAttempts == 2);
        clock.Advance(TimeSpan.FromSeconds(3));

        await WaitUntilAsync(() => pipeline.ConsecutiveRestartAttempts == 3);
        clock.Advance(TimeSpan.FromSeconds(6));

        CaptionDisplayState finalFaulted = await faultedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CaptionPipelineStatus.Faulted, finalFaulted.Status);
        Assert.False(string.IsNullOrWhiteSpace(finalFaulted.LastError));
        Assert.Equal(4, createdTranscribers.Count); // initial + 3 restart attempts
        Assert.Contains(CaptionPipelineStatus.Restarting, statusHistory);
    }

    [Fact]
    public async Task TranscriberCrash_RecoversAutomaticallyOnRestartAttempt()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();

        var createdTranscribers = new List<FakeSpeechTranscriber>();
        var recoveredTcs = new TaskCompletionSource<CaptionDisplayState>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () =>
            {
                var t = new FakeSpeechTranscriber(failOnStart: false);
                createdTranscribers.Add(t);
                return t;
            },
            timeProvider: clock,
            restartBackoffDelays:
            [
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(3),
                TimeSpan.FromSeconds(6)
            ]);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        pipeline.DisplayStateChanged += (_, s) =>
        {
            if (s.Status == CaptionPipelineStatus.Running && createdTranscribers.Count >= 2)
            {
                recoveredTcs.TrySetResult(s);
            }
        };

        createdTranscribers[0].SimulateFault();
        Assert.Equal(CaptionPipelineStatus.Restarting, pipeline.CurrentState.Status);

        await WaitUntilAsync(() => pipeline.ConsecutiveRestartAttempts == 1);
        clock.Advance(TimeSpan.FromSeconds(1));

        CaptionDisplayState recovered = await recoveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CaptionPipelineStatus.Running, recovered.Status);
        Assert.Equal(2, createdTranscribers.Count);

        // New transcriber emits captions cleanly
        createdTranscribers[1].EmitSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Ripristinato automaticamente.",
            null,
            "it",
            true,
            0.95f,
            clock.GetUtcNow()));
        Assert.Equal("Ripristinato automaticamente.", pipeline.CurrentState.Line1);
    }

    [Fact]
    public async Task ApplyCueAction_AndAutoClearSilence_WorkDeterministically()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSpeechTranscriber();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            timeProvider: clock);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            AutoClearSilenceSec = 4.0
        });

        // 1. OnAir via Cue
        pipeline.ApplyCueAction(new CueCaptionsAction { Mode = CueCaptionsMode.OnAir });
        Assert.True(pipeline.CurrentState.IsOnAir);

        // 2. Emit text and verify deterministic auto-clear after 4.0s silence via background expiration ticker
        var clearedTcs = new TaskCompletionSource<CaptionDisplayState>(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.DisplayStateChanged += (_, s) =>
        {
            if (!s.HasVisibleText && !s.IsPanicMuted && s.ExpiresAtUtc is null && s.Status == CaptionPipelineStatus.Running)
            {
                clearedTcs.TrySetResult(s);
            }
        };

        transcriber.EmitSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Frase temporanea prima del silenzio.",
            null,
            "it",
            true,
            0.9f,
            clock.GetUtcNow()));
        Assert.True(pipeline.CurrentState.HasVisibleText);

        // Advance to 3.75s -> still visible
        clock.Advance(TimeSpan.FromSeconds(3.75));
        await Task.Delay(30);
        Assert.True(pipeline.CurrentState.HasVisibleText);

        // Advance past 4.0s -> expiration ticker fires and clears text
        clock.Advance(TimeSpan.FromMilliseconds(500));
        CaptionDisplayState cleared = await clearedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(cleared.HasVisibleText);
        Assert.Equal(string.Empty, cleared.Line1);

        // 3. PanicClear via Cue -> clears immediately and blocks incoming segments
        transcriber.EmitSegment(new CaptionSegment(
            Guid.NewGuid(),
            "Testo da nascondere.",
            null,
            "it",
            true,
            0.9f,
            clock.GetUtcNow()));
        Assert.True(pipeline.CurrentState.HasVisibleText);

        pipeline.ApplyCueAction(new CueCaptionsAction { Mode = CueCaptionsMode.PanicClear });
        Assert.True(pipeline.CurrentState.IsPanicMuted);
        Assert.Equal(CaptionPipelineStatus.PanicMuted, pipeline.CurrentState.Status);
        Assert.False(pipeline.CurrentState.HasVisibleText);

        // 4. Cue OnAir resumes from PanicMuted and sets OnAir
        pipeline.ApplyCueAction(new CueCaptionsAction { Mode = CueCaptionsMode.OnAir });
        Assert.False(pipeline.CurrentState.IsPanicMuted);
        Assert.True(pipeline.CurrentState.IsOnAir);

        // 5. OffAir via Cue
        pipeline.ApplyCueAction(new CueCaptionsAction { Mode = CueCaptionsMode.OffAir });
        Assert.False(pipeline.CurrentState.IsOnAir);
    }

    [Fact]
    public async Task ProgramPreBgmAudioTap_FlowsThroughResamplerAndVadIntoTranscriber()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSpeechTranscriber();
        var fakeTap = new FakeAudioTapSource();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            programAudioTapSource: fakeTap,
            timeProvider: clock);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        Assert.NotNull(fakeTap.AttachedBuffer);

        // Feed 48kHz stereo: 600ms speech tone + 600ms silence (hangover 500ms -> emits final VAD chunk)
        int speechFrames = 48000 * 600 / 1000;
        int silenceFrames = 48000 * 600 / 1000;
        float[] stereo = new float[(speechFrames + silenceFrames) * 2];
        for (int i = 0; i < speechFrames; i++)
        {
            float s = 0.3f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 48000.0f);
            stereo[i * 2] = s;
            stereo[i * 2 + 1] = s;
        }

        fakeTap.AttachedBuffer!.Write(stereo);

        // Advance FakeTimeProvider in 20ms steps so AudioPumpLoop drains ring buffer
        for (int step = 0; step < 15 && transcriber.PushedAudioChunks == 0; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.True(transcriber.PushedAudioChunks >= 1);
    }

    [Fact]
    public async Task AdaptivePartialThrottling_WhenInferenceExceeds1200ms_SuppressesInterimsAndResumesWhenFast()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSegmentedSpeechTranscriber
        {
            SimulatedInferenceMs = 2400, // > 1200ms (slow CPU)
            SimulatedBackend = "CPU"
        };
        var fakeTap = new FakeAudioTapSource();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            programAudioTapSource: fakeTap,
            timeProvider: clock);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        Assert.Equal("CPU", pipeline.CurrentTelemetry.ActiveBackend);

        // 1. Con INF = 2400 ms (> 1200 ms): invia 2.5s di parlato continuo + 600ms silenzio -> ZERO intermedi, solo 1 finale
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 2500, silenceMs: 600);
        for (int step = 0; step < 30 && transcriber.FinalChunksCount < 1; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.Equal(0, transcriber.InterimChunksCount);
        Assert.True(transcriber.FinalChunksCount >= 1);

        // 2. Ora simula GPU Vulkan veloce (INF = 380 ms <= 1200 ms): gli intermedi riprendono regolarmente
        transcriber.SimulatedInferenceMs = 380;
        transcriber.SimulatedBackend = "Vulkan";
        Assert.Equal("Vulkan", pipeline.CurrentTelemetry.ActiveBackend);

        int finalsBefore = transcriber.FinalChunksCount;
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 2500, silenceMs: 600);
        for (int step = 0; step < 30 && transcriber.FinalChunksCount <= finalsBefore; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.True(transcriber.InterimChunksCount >= 2, $"Expected >=2 interims when INF <= 1200ms, got {transcriber.InterimChunksCount}");
        Assert.True(transcriber.FinalChunksCount > finalsBefore);
    }

    [Fact]
    public async Task UpdateLiveConfiguration_ChangingInferenceMode_RequiresWorkerRestart()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSpeechTranscriber();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            timeProvider: clock);

        var settings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            InferenceMode = CaptionInferenceMode.AutoGpuFallbackCpu
        };

        await pipeline.StartAsync(settings);

        CaptionsSettings sameMode = settings.Clone();
        pipeline.UpdateLiveConfiguration(sameMode, null, out bool restartSame);
        Assert.False(restartSame);

        CaptionsSettings switchedToCpu = settings.Clone();
        switchedToCpu.InferenceMode = CaptionInferenceMode.CpuOnly;
        pipeline.UpdateLiveConfiguration(switchedToCpu, null, out bool restartSwitched);
        Assert.True(restartSwitched);
    }

    [Fact]
    public async Task PartialThrottlingHysteresis_SuspendsAbove1300msHoldsDeadbandAndResumesBelow1050ms()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSegmentedSpeechTranscriber
        {
            SimulatedBackend = "Vulkan"
        };
        var fakeTap = new FakeAudioTapSource();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            programAudioTapSource: fakeTap,
            timeProvider: clock);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });

        // 1. Inferenze intorno ai 1200 ms (sotto 1300 ms): NON deve sospendere i parziali
        transcriber.EmitTimedSegment("Uno", 1180, clock.GetUtcNow());
        transcriber.EmitTimedSegment("Due", 1240, clock.GetUtcNow());
        transcriber.EmitTimedSegment("Tre", 1260, clock.GetUtcNow());
        Assert.False(pipeline.IsPartialThrottlingActive);

        // 2. Media mobile sale sopra 1300 ms -> attiva sospensione parziali
        transcriber.EmitTimedSegment("Quattro", 1600, clock.GetUtcNow()); // media (1180+1240+1260+1600)/4 = 1320 > 1300
        Assert.True(pipeline.IsPartialThrottlingActive);

        // Verifica che con sospensione attiva non vengano inviati chunk intermedi
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 2500, silenceMs: 600);
        for (int step = 0; step < 30 && transcriber.FinalChunksCount < 1; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.Equal(0, transcriber.InterimChunksCount);
        Assert.True(transcriber.FinalChunksCount >= 1);

        // 3. Inferenze scendono ma restano nella banda morta (1050..1300 ms): resta SOSPESO senza oscillare
        transcriber.EmitTimedSegment("Cinque", 1120, clock.GetUtcNow()); // window [1240, 1260, 1600, 1120] -> avg 1305
        Assert.True(pipeline.IsPartialThrottlingActive);
        transcriber.EmitTimedSegment("Sei", 1080, clock.GetUtcNow());    // window [1260, 1600, 1120, 1080] -> avg 1265
        Assert.True(pipeline.IsPartialThrottlingActive);
        transcriber.EmitTimedSegment("Sette", 1080, clock.GetUtcNow());  // window [1600, 1120, 1080, 1080] -> avg 1220
        Assert.True(pipeline.IsPartialThrottlingActive);
        transcriber.EmitTimedSegment("Otto", 1060, clock.GetUtcNow());   // window [1120, 1080, 1080, 1060] -> avg 1085 (>= 1050)
        Assert.True(pipeline.IsPartialThrottlingActive);

        // 4. Media mobile scende sotto 1050 ms -> riattiva i parziali
        transcriber.EmitTimedSegment("Nove", 900, clock.GetUtcNow());    // window [1080, 1080, 1060, 900] -> avg 1030 (< 1050)
        Assert.False(pipeline.IsPartialThrottlingActive);

        int finalsBefore = transcriber.FinalChunksCount;
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 2500, silenceMs: 600);
        for (int step = 0; step < 30 && transcriber.FinalChunksCount <= finalsBefore; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.True(transcriber.InterimChunksCount >= 2,
            $"Expected >=2 interims after hysteresis resumed below 1050ms, got {transcriber.InterimChunksCount}");

        // 5. Un singolo picco moderato (1250 ms) non riattiva la sospensione perché la media mobile resta sotto 1300 ms
        transcriber.EmitTimedSegment("Dieci", 1250, clock.GetUtcNow()); // window [1080, 1060, 900, 1250] -> avg 1072.5
        Assert.False(pipeline.IsPartialThrottlingActive);
    }

    [Fact]
    public async Task HybridSync_BypassesLiveAudioTapForCoveredVideo_SyncsAtZeroMsAndReturnsToLiveOnCameraSwitch()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        string mediaDir = Path.Combine(_tempDir, "media");
        string cacheDir = Path.Combine(_tempDir, "cache");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(cacheDir);

        string videoPath = Path.Combine(mediaDir, "promo.mp4");
        File.WriteAllBytes(videoPath, new byte[2048]);
        string sidecarPath = Path.Combine(mediaDir, "promo.it.srt");
        File.WriteAllText(
            sidecarPath,
            "1\n00:00:01,000 --> 00:00:04,000\nPrima battuta del video.\n\n2\n00:00:06,000 --> 00:00:09,000\nSeconda battuta sincronizzata.\n");

        using var modelManager = new CaptionModelManager(_tempDir);
        var diskCache = new CaptionTrackDiskCache(cacheDir);
        var clock = new FakeTimeProvider();
        var transcriber = new FakeSegmentedSpeechTranscriber { SimulatedBackend = "Vulkan" };
        var fakeTap = new FakeAudioTapSource();
        var broadcastSink = new RecordingBroadcastSink("HybridSink");

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => transcriber,
            programAudioTapSource: fakeTap,
            timeProvider: clock,
            diskCache: diskCache);

        using IDisposable sinkReg = pipeline.RegisterBroadcastSink(broadcastSink);

        await pipeline.StartAsync(new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        });
        pipeline.SetOnAir(true);

        // Carica video con sidecar .srt in PGM
        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("vid-promo", videoPath, "Promo.mp4", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);

        Assert.Equal(VideoCaptionPreRenderState.SidecarSrt, pipeline.GetVideoCaptionStatus("vid-promo").State);

        // 1. Posizione 2.0s in riproduzione -> attiva bypass live + sync 0 ms su battuta 1
        pipeline.SyncProgramVideoPosition("vid-promo", TimeSpan.FromSeconds(2.0), isPlaying: true);

        Assert.True(pipeline.IsLiveAudioBypassActive);
        Assert.Equal(CaptionPlaybackMode.SyncSidecarSrt, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Promo.mp4", pipeline.CurrentTelemetry.ActiveSyncSourceName);
        Assert.Equal("Prima battuta del video.", pipeline.CurrentState.Line1);

        // Alimenta audio live nel ring buffer mentre bypass è attivo -> ZERO chunk inviati al worker live
        int chunksBeforeBypass = transcriber.FinalChunksCount + transcriber.InterimChunksCount;
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 1200, silenceMs: 600);
        for (int step = 0; step < 12; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.Equal(chunksBeforeBypass, transcriber.FinalChunksCount + transcriber.InterimChunksCount);
        Assert.Equal(0, fakeTap.AttachedBuffer!.AvailableToRead); // Ring buffer drenato senza overflow

        // Eventuale segmento live in ritardo arrivato dal worker viene scartato senza sovrascrivere il video
        transcriber.EmitTimedSegment("Rumore live da ignorare", 250, clock.GetUtcNow());
        Assert.Equal("Prima battuta del video.", pipeline.CurrentState.Line1);

        // 2. Pausa tra battute (5.0s) -> svuota immediatamente
        pipeline.SyncProgramVideoPosition("vid-promo", TimeSpan.FromSeconds(5.0), isPlaying: true);
        Assert.False(pipeline.CurrentState.HasVisibleText);

        // 3. Seconda battuta (7.0s) -> appare istantaneamente a 0 ms e viene distribuita ai broadcast sink
        pipeline.SyncProgramVideoPosition("vid-promo", TimeSpan.FromSeconds(7.0), isPlaying: true);
        Assert.Equal("Seconda battuta sincronizzata.", pipeline.CurrentState.Line1);
        Assert.Contains(broadcastSink.Events, e => e.Text == "Seconda battuta sincronizzata." && !e.IsCleared);

        // 4. Switch PGM su telecamera (sourceId = null / non-video) -> disattiva bypass, pulisce residuo e rientra in Live
        pipeline.SyncProgramVideoPosition(null, TimeSpan.Zero, isPlaying: false);

        Assert.False(pipeline.IsLiveAudioBypassActive);
        Assert.Equal(CaptionPlaybackMode.Live, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Null(pipeline.CurrentTelemetry.ActiveSyncSourceName);
        Assert.False(pipeline.CurrentState.HasVisibleText);

        // Ora l'audio live riprende regolarmente a inviare chunk al worker
        FeedStereoSpeechAndSilence(fakeTap.AttachedBuffer!, speechMs: 1200, silenceMs: 600);
        for (int step = 0; step < 25 && transcriber.FinalChunksCount == 0; step++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(20));
            await Task.Delay(5);
        }

        Assert.True(transcriber.FinalChunksCount >= 1);
    }

    [Fact]
    public async Task HybridSync_SidecarSrtWorksAtZeroMsEvenWhenWorkerIsStopped()
    {
        string mediaDir = Path.Combine(_tempDir, "media-offline");
        string cacheDir = Path.Combine(_tempDir, "cache-offline");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(cacheDir);

        string videoPath = Path.Combine(mediaDir, "intro.mp4");
        File.WriteAllBytes(videoPath, new byte[1024]);
        File.WriteAllText(
            Path.Combine(mediaDir, "intro.srt"),
            "1\n00:00:00,500 --> 00:00:03,500\nSottotitolo SRT senza worker.\n");

        using var modelManager = new CaptionModelManager(_tempDir);
        var diskCache = new CaptionTrackDiskCache(cacheDir);
        var clock = new FakeTimeProvider();

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            timeProvider: clock,
            diskCache: diskCache);

        // Worker NON avviato, ma utente attiva ON AIR
        Assert.False(pipeline.IsRunning);
        pipeline.SetOnAir(true);

        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("vid-intro", videoPath, "Intro.mp4", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);

        pipeline.SyncProgramVideoPosition("vid-intro", TimeSpan.FromSeconds(1.5), isPlaying: true);

        Assert.Equal(CaptionPlaybackMode.SyncSidecarSrt, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Intro.mp4", pipeline.CurrentTelemetry.ActiveSyncSourceName);
        Assert.Equal("Sottotitolo SRT senza worker.", pipeline.CurrentState.Line1);
        Assert.True(pipeline.CurrentState.IsOnAir);

        // Pausa video -> pulisce subito e torna a stato idle
        pipeline.SyncProgramVideoPosition("vid-intro", TimeSpan.FromSeconds(1.5), isPlaying: false);
        Assert.False(pipeline.CurrentState.HasVisibleText);
        Assert.Equal(CaptionPlaybackMode.Live, pipeline.CurrentTelemetry.PlaybackMode);
    }

    [Fact]
    public async Task SettingsChange_AudioSourceInferenceThreads_PreservesReadyTracksOnAirAndZeroMsSync_WhileLangModelInvalidates()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        CreateInstalledModel(CaptionModelCatalog.SmallQ51);
        string mediaDir = Path.Combine(_tempDir, "media-preserve");
        string cacheDir = Path.Combine(_tempDir, "cache-preserve");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(cacheDir);

        string videoPath = Path.Combine(mediaDir, "lesson.mp4");
        File.WriteAllBytes(videoPath, new byte[2048]);

        using var modelManager = new CaptionModelManager(_tempDir);
        var diskCache = new CaptionTrackDiskCache(cacheDir);
        var clock = new FakeTimeProvider();
        var fakeTap = new FakeAudioTapSource();
        int dedicatedCaptureCreated = 0;
        int workerStartCalls = 0;
        int timedTranscribeCalls = 0;

        var extractor = new SimpleFakeAudioWindowExtractor(windowCount: 1);

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => new FakeTimedCapableTranscriber(
                onStart: () => Interlocked.Increment(ref workerStartCalls),
                onTimedTranscribe: (offset, settings) =>
                {
                    Interlocked.Increment(ref timedTranscribeCalls);
                    return
                    [
                        new TimedCaptionEntry(
                            TimeSpan.FromSeconds(1),
                            TimeSpan.FromSeconds(5),
                            $"Caption {settings.SourceLanguage} {settings.SelectedModelId}")
                    ];
                }),
            programAudioTapSource: fakeTap,
            dedicatedCaptureFactory: (devId, rb) =>
            {
                Interlocked.Increment(ref dedicatedCaptureCreated);
                return new FakeDedicatedCapture();
            },
            timeProvider: clock,
            diskCache: diskCache,
            audioWindowExtractor: extractor);

        var settings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            TranslateToEnglish = false,
            OperatingMode = CaptionOperatingMode.LiveAndVideos,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            InferenceMode = CaptionInferenceMode.AutoGpuFallbackCpu,
            CpuThreads = 0
        };

        await pipeline.StartAsync(settings);
        pipeline.SetOnAir(true);
        Assert.Equal(1, workerStartCalls);
        Assert.NotNull(fakeTap.AttachedBuffer);

        // Pre-render completo di lesson.mp4 in PGM
        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("vid-lesson", videoPath, "Lesson.mp4", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);

        await WaitUntilAsync(() => pipeline.GetVideoCaptionStatus("vid-lesson").State == VideoCaptionPreRenderState.Ready);
        Assert.Equal(1, timedTranscribeCalls);

        // Attiva sync 0 ms in PGM
        pipeline.SyncProgramVideoPosition("vid-lesson", TimeSpan.FromSeconds(2), isPlaying: true);
        Assert.Equal(CaptionPlaybackMode.SyncPreRendered, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Caption it ggml-base-q5_1", pipeline.CurrentState.Line1);
        Assert.True(pipeline.CurrentState.IsOnAir);

        // 1. Cambia AudioSourceMode + DedicatedInputDeviceId -> ricollega SOLO sorgente audio, NON riavvia worker, NON perde traccia/badge/IsOnAir
        CaptionsSettings audioChanged = settings.Clone();
        audioChanged.AudioSourceMode = CaptionAudioSourceMode.DedicatedInputDevice;
        audioChanged.DedicatedInputDeviceId = "usb-mic-1";
        pipeline.UpdateLiveConfiguration(audioChanged, null, out bool restartAfterAudio);
        Assert.True(restartAfterAudio);
        await pipeline.StartAsync(audioChanged);

        Assert.Equal(1, workerStartCalls); // Hot-rebind audio: zero restart del worker Whisper!
        Assert.Equal(1, dedicatedCaptureCreated);
        Assert.Null(fakeTap.AttachedBuffer); // PGM Pre-BGM staccato
        Assert.Equal(VideoCaptionPreRenderState.Ready, pipeline.GetVideoCaptionStatus("vid-lesson").State);
        Assert.Equal(1, timedTranscribeCalls); // Nessuna ri-trascrizione!
        Assert.True(pipeline.CurrentState.IsOnAir);
        Assert.Equal("Caption it ggml-base-q5_1", pipeline.CurrentState.Line1);

        // 2. Cambia InferenceMode + CpuThreads -> riavvia il worker MA preserva traccia Ready, badge, sync 0 ms e IsOnAir
        CaptionsSettings engineChanged = audioChanged.Clone();
        engineChanged.InferenceMode = CaptionInferenceMode.CpuOnly;
        engineChanged.CpuThreads = 4;
        pipeline.UpdateLiveConfiguration(engineChanged, null, out bool restartAfterEngine);
        Assert.True(restartAfterEngine);
        await pipeline.StartAsync(engineChanged);

        Assert.Equal(2, workerStartCalls);
        Assert.Equal(VideoCaptionPreRenderState.Ready, pipeline.GetVideoCaptionStatus("vid-lesson").State);
        Assert.Equal(1, timedTranscribeCalls); // Ancora 1: traccia preservata in RAM!
        Assert.True(pipeline.CurrentState.IsOnAir);
        pipeline.SyncProgramVideoPosition("vid-lesson", TimeSpan.FromSeconds(3), isPlaying: true);
        Assert.Equal(CaptionPlaybackMode.SyncPreRendered, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Caption it ggml-base-q5_1", pipeline.CurrentState.Line1);

        // 3. Cambia SourceLanguage -> DEVE invalidare la traccia e riprepararla per la nuova lingua
        CaptionsSettings langChanged = engineChanged.Clone();
        langChanged.SourceLanguage = "en";
        pipeline.UpdateLiveConfiguration(langChanged, null, out bool restartAfterLang);
        Assert.True(restartAfterLang);
        await pipeline.StartAsync(langChanged);

        await WaitUntilAsync(() =>
            pipeline.GetVideoCaptionStatus("vid-lesson").State == VideoCaptionPreRenderState.Ready &&
            Volatile.Read(ref timedTranscribeCalls) >= 2);

        pipeline.SyncProgramVideoPosition("vid-lesson", TimeSpan.FromSeconds(2), isPlaying: true);
        Assert.Equal("Caption en ggml-base-q5_1", pipeline.CurrentState.Line1);
        Assert.True(pipeline.CurrentState.IsOnAir);

        // 4. Cambia SelectedModelId -> DEVE invalidare la traccia e riprepararla per il nuovo modello
        CaptionsSettings modelChanged = langChanged.Clone();
        modelChanged.SelectedModelId = CaptionModelCatalog.SmallQ51Id;
        pipeline.UpdateLiveConfiguration(modelChanged, null, out bool restartAfterModel);
        Assert.True(restartAfterModel);
        await pipeline.StartAsync(modelChanged);

        await WaitUntilAsync(() =>
            pipeline.GetVideoCaptionStatus("vid-lesson").State == VideoCaptionPreRenderState.Ready &&
            Volatile.Read(ref timedTranscribeCalls) >= 3);

        pipeline.SyncProgramVideoPosition("vid-lesson", TimeSpan.FromSeconds(2), isPlaying: true);
        Assert.Equal("Caption en ggml-small-q5_1", pipeline.CurrentState.Line1);
    }

    [Fact]
    public async Task VideosOnlyMode_NeverAttachesLiveAudioOrStartsIdleWorker_AndSyncsSrtAndDiskCacheAtZeroMs()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        string mediaDir = Path.Combine(_tempDir, "media-videos-only-idle");
        string cacheDir = Path.Combine(_tempDir, "cache-videos-only-idle");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(cacheDir);

        string srtVideo = Path.Combine(mediaDir, "with_srt.mp4");
        File.WriteAllBytes(srtVideo, new byte[1024]);
        File.WriteAllText(
            Path.Combine(mediaDir, "with_srt.srt"),
            "1\n00:00:00,500 --> 00:00:04,000\nSottotitolo da SRT in VideosOnly.\n");

        string cachedVideo = Path.Combine(mediaDir, "with_cache.mp4");
        File.WriteAllBytes(cachedVideo, new byte[1024]);

        var diskCache = new CaptionTrackDiskCache(cacheDir);
        var settings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            OperatingMode = CaptionOperatingMode.VideosOnly,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        };
        diskCache.SaveTrackAtomic(
            cachedVideo,
            settings,
            [new TimedCaptionEntry(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "Sottotitolo da cache in VideosOnly.")]);

        using var modelManager = new CaptionModelManager(_tempDir);
        var clock = new FakeTimeProvider();
        var fakeTap = new FakeAudioTapSource();
        int dedicatedCaptureCreated = 0;
        int workerStartCalls = 0;

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => new FakeTimedCapableTranscriber(
                onStart: () => Interlocked.Increment(ref workerStartCalls)),
            programAudioTapSource: fakeTap,
            dedicatedCaptureFactory: (_, _) =>
            {
                Interlocked.Increment(ref dedicatedCaptureCreated);
                return new FakeDedicatedCapture();
            },
            timeProvider: clock,
            diskCache: diskCache,
            audioWindowExtractor: new SimpleFakeAudioWindowExtractor(windowCount: 1));

        // Arma VideosOnly + ON AIR
        await pipeline.StartAsync(settings);
        pipeline.SetOnAir(true);

        Assert.True(pipeline.IsRunning);
        Assert.False(pipeline.IsWorkerRunning);
        Assert.Equal(0, workerStartCalls);
        Assert.Null(fakeTap.AttachedBuffer);
        Assert.Equal(0, dedicatedCaptureCreated);
        Assert.Equal(CaptionOperatingMode.VideosOnly, pipeline.CurrentTelemetry.OperatingMode);
        Assert.False(pipeline.CurrentTelemetry.IsWorkerRunning);

        // Cambiare AudioSourceMode / DedicatedInputDeviceId in VideosOnly NON deve richiedere restart né avviare il worker
        CaptionsSettings audioSwitch = settings.Clone();
        audioSwitch.AudioSourceMode = CaptionAudioSourceMode.DedicatedInputDevice;
        audioSwitch.DedicatedInputDeviceId = "mic-unused";
        pipeline.UpdateLiveConfiguration(audioSwitch, null, out bool restartRequired);
        Assert.False(restartRequired);
        Assert.Equal(0, workerStartCalls);
        Assert.Equal(0, dedicatedCaptureCreated);

        // Carica video con sidecar .srt in PGM e video con cache disco in PVW -> entrambi sync 0 ms a StartCalls == 0
        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("v-srt", srtVideo, "WithSrt.mp4", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("v-cache", cachedVideo, "WithCache.mp4", VideoCaptionTargetRole.Pvw),
            standby: null);

        pipeline.SyncProgramVideoPosition("v-srt", TimeSpan.FromSeconds(2), isPlaying: true);
        Assert.Equal(CaptionPlaybackMode.SyncSidecarSrt, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Sottotitolo da SRT in VideosOnly.", pipeline.CurrentState.Line1);
        Assert.Equal(0, workerStartCalls);
        Assert.False(pipeline.IsWorkerRunning);

        // Porta il video cached in PGM -> sync 0 ms con worker ancora spento
        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("v-cache", cachedVideo, "WithCache.mp4", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);
        pipeline.SyncProgramVideoPosition("v-cache", TimeSpan.FromSeconds(2), isPlaying: true);
        Assert.Equal(CaptionPlaybackMode.SyncPreRendered, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Sottotitolo da cache in VideosOnly.", pipeline.CurrentState.Line1);
        Assert.Equal(0, workerStartCalls);
        Assert.False(pipeline.IsWorkerRunning);

        // Switch su sorgente non video (camera/mic/immagine) -> testo azzerato, zero worker avviato
        pipeline.SyncProgramVideoPosition(null, TimeSpan.Zero, isPlaying: false);
        Assert.False(pipeline.CurrentState.HasVisibleText);
        Assert.Equal(0, workerStartCalls);
        Assert.Null(fakeTap.AttachedBuffer);
    }

    [Fact]
    public async Task VideosOnlyMode_OnDemandWorkerStartsForUncachedVideo_AutoShutsDownAfterIdleGrace_AndKeepsZeroMsSync()
    {
        CreateInstalledModel(CaptionModelCatalog.BaseQ51);
        string mediaDir = Path.Combine(_tempDir, "media-videos-only-ondemand");
        string cacheDir = Path.Combine(_tempDir, "cache-videos-only-ondemand");
        Directory.CreateDirectory(mediaDir);
        Directory.CreateDirectory(cacheDir);

        string uncachedVideo1 = Path.Combine(mediaDir, "ondemand_1.mp4");
        string uncachedVideo2 = Path.Combine(mediaDir, "ondemand_2.mp4");
        File.WriteAllBytes(uncachedVideo1, new byte[2048]);
        File.WriteAllBytes(uncachedVideo2, new byte[2048]);

        using var modelManager = new CaptionModelManager(_tempDir);
        var diskCache = new CaptionTrackDiskCache(cacheDir);
        var clock = new FakeTimeProvider();
        var fakeTap = new FakeAudioTapSource();
        int startCalls = 0;
        int stopCalls = 0;

        var settings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            OperatingMode = CaptionOperatingMode.VideosOnly,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm
        };

        await using var pipeline = new CaptionPipelineService(
            modelManager,
            transcriberFactory: () => new FakeTimedCapableTranscriber(
                onStart: () => Interlocked.Increment(ref startCalls),
                onStop: () => Interlocked.Increment(ref stopCalls),
                onTimedTranscribe: (_, _) =>
                [
                    new TimedCaptionEntry(
                        TimeSpan.FromSeconds(1),
                        TimeSpan.FromSeconds(5),
                        "Generato on-demand in VideosOnly.")
                ]),
            programAudioTapSource: fakeTap,
            timeProvider: clock,
            diskCache: diskCache,
            audioWindowExtractor: new SimpleFakeAudioWindowExtractor(windowCount: 1),
            videosOnlyWorkerIdleTimeout: TimeSpan.FromSeconds(15));

        pipeline.UpdateLiveConfiguration(settings, null, out _);

        // Premere CAPTIONS ON AIR in VideosOnly arma automaticamente la modalità senza avviare il worker
        pipeline.SetOnAir(true);
        Assert.True(pipeline.IsRunning);
        Assert.Equal(0, startCalls);
        Assert.False(pipeline.IsWorkerRunning);
        Assert.Null(fakeTap.AttachedBuffer);

        // 1. Video senza .srt e senza cache entra in PVW -> avvia worker on-demand, pre-renderizza e salva su cache disco
        pipeline.UpdateVideoCaptionTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v-od-1", uncachedVideo1, "OnDemand1.mp4", VideoCaptionTargetRole.Pvw),
            standby: null);

        await WaitUntilAsync(() => pipeline.GetVideoCaptionStatus("v-od-1").State == VideoCaptionPreRenderState.Ready);
        Assert.Equal(1, Volatile.Read(ref startCalls));
        Assert.True(pipeline.IsWorkerRunning);
        Assert.NotNull(diskCache.TryLoadCachedTrack(uncachedVideo1, settings));
        Assert.Null(fakeTap.AttachedBuffer);

        // 2. Avanza FakeTimeProvider di 10s (< 15s grace period) -> worker ancora acceso
        clock.Advance(TimeSpan.FromSeconds(10));
        await Task.Delay(30);
        Assert.Equal(0, Volatile.Read(ref stopCalls));
        Assert.True(pipeline.IsWorkerRunning);

        // 3. Avanza FakeTimeProvider oltre i 15s totali -> auto-spegnimento pulito del worker!
        clock.Advance(TimeSpan.FromSeconds(6));
        await WaitUntilAsync(() => Volatile.Read(ref stopCalls) == 1 && !pipeline.IsWorkerRunning);
        Assert.Equal(1, Volatile.Read(ref stopCalls));
        Assert.False(pipeline.IsWorkerRunning);
        Assert.True(pipeline.IsRunning); // Modalità VideosOnly resta armata
        Assert.False(pipeline.CurrentTelemetry.IsWorkerRunning);

        // 4. Video pronto entra in PGM -> sincronizzazione 0 ms perfettamente attiva con worker spento!
        pipeline.UpdateVideoCaptionTargets(
            pgm: new VideoCaptionTarget("v-od-1", uncachedVideo1, "OnDemand1.mp4", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);
        pipeline.SyncProgramVideoPosition("v-od-1", TimeSpan.FromSeconds(2.5), isPlaying: true);
        Assert.Equal(CaptionPlaybackMode.SyncPreRendered, pipeline.CurrentTelemetry.PlaybackMode);
        Assert.Equal("Generato on-demand in VideosOnly.", pipeline.CurrentState.Line1);
        Assert.Equal(1, Volatile.Read(ref startCalls)); // Worker NON riavviato!
        Assert.False(pipeline.IsWorkerRunning);

        // 5. STOP esplicito: un nuovo video senza cache in PVW NON deve riavviare il worker
        await pipeline.StopAsync();
        Assert.False(pipeline.IsRunning);
        pipeline.UpdateVideoCaptionTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v-od-2", uncachedVideo2, "OnDemand2.mp4", VideoCaptionTargetRole.Pvw),
            standby: null);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref startCalls));
        Assert.False(pipeline.IsWorkerRunning);
    }

    private static void FeedStereoSpeechAndSilence(SpscAudioRingBuffer buffer, int speechMs, int silenceMs)
    {
        int speechFrames = 48000 * speechMs / 1000;
        int silenceFrames = 48000 * silenceMs / 1000;
        float[] stereo = new float[(speechFrames + silenceFrames) * 2];
        for (int i = 0; i < speechFrames; i++)
        {
            float s = 0.25f * MathF.Sin(2.0f * MathF.PI * 440.0f * i / 48000.0f);
            stereo[i * 2] = s;
            stereo[i * 2 + 1] = s;
        }

        buffer.Write(stereo);
    }

    private void CreateInstalledModel(CaptionModelDescriptor descriptor)
    {
        string path = Path.Combine(_tempDir, descriptor.FileName);
        byte[] payload = CaptionModelManagerTests.CreateFakeGgmlPayload(
            GgmlModelValidator.MagicGgml,
            sizeBytes: 1024 * 1024 + 64);
        File.WriteAllBytes(path, payload);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for expected pipeline condition.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FakeAudioTapSource : ICaptionAudioTapSource
    {
        public int ProgramSampleRate => 48000;
        public int ProgramChannels => 2;
        public SpscAudioRingBuffer? AttachedBuffer { get; private set; }

        public void AttachCaptionAudioTap(SpscAudioRingBuffer? ringBuffer)
        {
            AttachedBuffer = ringBuffer;
        }
    }

    private sealed class FakeSpeechTranscriber : ISpeechTranscriber
    {
        private readonly bool _failOnStart;

        public FakeSpeechTranscriber(bool failOnStart = false)
        {
            _failOnStart = failOnStart;
        }

        public CaptionPipelineStatus Status { get; private set; } = CaptionPipelineStatus.Disabled;
        public IReadOnlyList<string>? LastGlossaryHints { get; private set; }
        public int PushedAudioChunks { get; private set; }

        public event EventHandler<CaptionSegment>? SegmentReceived;
        public event EventHandler<CaptionPipelineStatus>? StatusChanged;

        public Task StartAsync(CaptionsSettings settings, IReadOnlyList<string>? glossaryHints, CancellationToken ct = default)
        {
            LastGlossaryHints = glossaryHints;
            if (_failOnStart)
            {
                Status = CaptionPipelineStatus.Faulted;
                throw new InvalidOperationException("Simulated worker startup crash.");
            }

            Status = CaptionPipelineStatus.Running;
            StatusChanged?.Invoke(this, Status);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Disabled;
            return Task.CompletedTask;
        }

        public ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default)
        {
            PushedAudioChunks++;
            return ValueTask.CompletedTask;
        }

        public void EmitSegment(CaptionSegment segment)
        {
            SegmentReceived?.Invoke(this, segment);
        }

        public void SimulateFault()
        {
            Status = CaptionPipelineStatus.Faulted;
            StatusChanged?.Invoke(this, Status);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSegmentedSpeechTranscriber : ISegmentedSpeechTranscriber
    {
        private int _interimChunks;
        private int _finalChunks;

        public CaptionPipelineStatus Status { get; private set; } = CaptionPipelineStatus.Disabled;
        public int SimulatedInferenceMs { get; set; }
        public string SimulatedBackend { get; set; } = "CPU";
        public int LastInferenceMs => SimulatedInferenceMs;
        public long DroppedWorkerChunks => 0;
        public string ActiveBackend => SimulatedBackend;
        public int InterimChunksCount => Volatile.Read(ref _interimChunks);
        public int FinalChunksCount => Volatile.Read(ref _finalChunks);

        public event EventHandler<CaptionSegment>? SegmentReceived;
        public event EventHandler<CaptionPipelineStatus>? StatusChanged;

        public Task StartAsync(CaptionsSettings settings, IReadOnlyList<string>? glossaryHints, CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Running;
            StatusChanged?.Invoke(this, Status);
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Disabled;
            return Task.CompletedTask;
        }

        public ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _finalChunks);
            return ValueTask.CompletedTask;
        }

        public ValueTask PushAudioChunkAsync(
            ReadOnlyMemory<float> samples16kMono,
            bool isFinal,
            int sequenceId,
            CancellationToken ct = default)
        {
            if (isFinal)
            {
                Interlocked.Increment(ref _finalChunks);
            }
            else
            {
                Interlocked.Increment(ref _interimChunks);
            }

            _ = SegmentReceived;
            return ValueTask.CompletedTask;
        }

        public void EmitTimedSegment(string text, int inferenceMs, DateTimeOffset timestampUtc)
        {
            SimulatedInferenceMs = inferenceMs;
            SegmentReceived?.Invoke(this, new CaptionSegment(
                Id: Guid.NewGuid(),
                Text: text,
                TranslatedText: null,
                DetectedLanguage: "it",
                IsFinal: true,
                Confidence: 0.95f,
                TimestampUtc: timestampUtc));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class RecordingBroadcastSink : ICaptionBroadcastSink
    {
        public RecordingBroadcastSink(string sinkName) => SinkName = sinkName;
        public string SinkName { get; }
        public ConcurrentQueue<CaptionBroadcastEvent> Events { get; } = new();

        public ValueTask PublishAsync(CaptionBroadcastEvent evt, CancellationToken ct = default)
        {
            Events.Enqueue(evt);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingBroadcastSink : ICaptionBroadcastSink
    {
        public string SinkName => "ThrowingSink";
        public int CallCount { get; private set; }

        public ValueTask PublishAsync(CaptionBroadcastEvent evt, CancellationToken ct = default)
        {
            CallCount++;
            throw new InvalidOperationException("Simulated sink failure.");
        }
    }

    private sealed class FakeDedicatedCapture : ICaptionAudioCapture
    {
        public bool IsCapturing { get; private set; }
        public int SourceSampleRate => 48000;
        public int SourceChannels => 1;
        public string? ActiveDeviceId => "fake-mic";
        public event Action<string>? DeviceFaulted;

        public bool Start()
        {
            IsCapturing = true;
            _ = DeviceFaulted;
            return true;
        }

        public void Stop() => IsCapturing = false;
        public void Dispose() => IsCapturing = false;
    }

    private sealed class SimpleFakeAudioWindowExtractor : IVideoAudioWindowExtractor
    {
        private readonly int _windowCount;
        public SimpleFakeAudioWindowExtractor(int windowCount) => _windowCount = windowCount;

        public async IAsyncEnumerable<AudioWindowChunk> ExtractWindowsAsync(
            string mediaFilePath,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            TimeSpan totalDuration = TimeSpan.FromSeconds(_windowCount * 10);
            for (int i = 0; i < _windowCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return new AudioWindowChunk(
                    Offset: TimeSpan.FromSeconds(i * 10),
                    TotalDuration: totalDuration,
                    Samples16kMono: new float[FfmpegAudioWindowExtractor.TargetSampleRate * 10]);
            }
        }
    }

    private sealed class FakeTimedCapableTranscriber : ISegmentedSpeechTranscriber, ITimedWindowSpeechTranscriber
    {
        private readonly Action? _onStart;
        private readonly Action? _onStop;
        private readonly Func<TimeSpan, CaptionsSettings, IReadOnlyList<TimedCaptionEntry>>? _onTimedTranscribe;
        private CaptionsSettings _activeSettings = new();
        private int _stoppedOnce;

        public FakeTimedCapableTranscriber(
            Action? onStart = null,
            Action? onStop = null,
            Func<TimeSpan, CaptionsSettings, IReadOnlyList<TimedCaptionEntry>>? onTimedTranscribe = null)
        {
            _onStart = onStart;
            _onStop = onStop;
            _onTimedTranscribe = onTimedTranscribe;
        }

        public CaptionPipelineStatus Status { get; private set; } = CaptionPipelineStatus.Disabled;
        public string ActiveBackend => "Vulkan";
        public int LastInferenceMs => 120;
        public long DroppedWorkerChunks => 0;

        public event EventHandler<CaptionSegment>? SegmentReceived;
        public event EventHandler<CaptionPipelineStatus>? StatusChanged;

        public Task StartAsync(CaptionsSettings settings, IReadOnlyList<string>? glossaryHints, CancellationToken ct = default)
        {
            _activeSettings = settings.Clone().Normalize();
            Interlocked.Exchange(ref _stoppedOnce, 0);
            _onStart?.Invoke();
            Status = CaptionPipelineStatus.Running;
            StatusChanged?.Invoke(this, Status);
            _ = SegmentReceived;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            Status = CaptionPipelineStatus.Disabled;
            if (Interlocked.Exchange(ref _stoppedOnce, 1) == 0)
            {
                _onStop?.Invoke();
            }

            return Task.CompletedTask;
        }

        public ValueTask PushAudio16kMonoAsync(ReadOnlyMemory<float> samples, CancellationToken ct = default) => ValueTask.CompletedTask;

        public ValueTask PushAudioChunkAsync(ReadOnlyMemory<float> samples16kMono, bool isFinal, int sequenceId, CancellationToken ct = default)
            => ValueTask.CompletedTask;

        public Task<IReadOnlyList<TimedCaptionEntry>> TranscribeTimedWindowAsync(
            ReadOnlyMemory<float> samples16kMono,
            TimeSpan windowOffset,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<TimedCaptionEntry> result = _onTimedTranscribe?.Invoke(windowOffset, _activeSettings)
                ?? [new TimedCaptionEntry(windowOffset + TimeSpan.FromSeconds(1), windowOffset + TimeSpan.FromSeconds(4), "OK")];
            return Task.FromResult(result);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
