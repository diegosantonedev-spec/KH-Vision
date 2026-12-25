using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using KHvision.Core.Captions;
using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class VideoCaptionPreRenderCoordinatorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mediaDir;
    private readonly string _cacheDir;

    public VideoCaptionPreRenderCoordinatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"khv-prerender-test-{Guid.NewGuid():N}");
        _mediaDir = Path.Combine(_tempRoot, "media");
        _cacheDir = Path.Combine(_tempRoot, "cache");
        Directory.CreateDirectory(_mediaDir);
        Directory.CreateDirectory(_cacheDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignora cleanup temp
        }
    }

    [Fact]
    public async Task VideosOutsideActiveSlots_AreNeverExtractedOrTranscribed()
    {
        string deckOnlyVideo = CreateDummyVideoFile("deck_only.mp4");
        string activeVideo = CreateDummyVideoFile("pvw_video.mp4");

        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var transcriber = new FakeTimedTranscriber();
        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);

        // Aggiorna solo PVW con activeVideo: deckOnlyVideo non è in PGM/PVW/STANDBY -> mai toccato
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("vid-pvw", activeVideo, "PVW Clip", VideoCaptionTargetRole.Pvw),
            standby: null);

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("vid-pvw").State == VideoCaptionPreRenderState.Ready);

        Assert.DoesNotContain(deckOnlyVideo, extractor.ExtractedPaths);
        Assert.Equal([activeVideo], extractor.ExtractedPaths.ToArray());
        Assert.Equal(2, transcriber.TotalCalls);
        Assert.Null(coordinator.TryGetTrack("vid-deck-only"));
        Assert.Equal(VideoCaptionPreRenderState.None, coordinator.GetSourceStatus("vid-deck-only").State);
    }

    [Fact]
    public async Task SidecarSrtAndValidDiskCache_SkipExtractorAndWorkerCompletely_EvenWhenWorkerStopped()
    {
        string sidecarVideo = CreateDummyVideoFile("sermon.mp4");
        string sidecarSrt = Path.Combine(_mediaDir, "sermon.it.srt");
        File.WriteAllText(sidecarSrt, "1\n00:00:01,000 --> 00:00:04,000\nTesto da file sidecar.\n");

        string cachedVideo = CreateDummyVideoFile("cached.mp4");
        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var settings = CreateDefaultSettings();
        diskCache.SaveTrackAtomic(
            cachedVideo,
            settings,
            [new TimedCaptionEntry(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), "Testo da cache disco.")]);

        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var transcriber = new FakeTimedTranscriber();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => null, // Worker spento!
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(false);

        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("v-srt", sidecarVideo, "Sermon", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("v-cache", cachedVideo, "Cached", VideoCaptionTargetRole.Pvw),
            standby: null);

        // Stato immediato zero-CPU anche con worker spento
        Assert.Equal(VideoCaptionPreRenderState.SidecarSrt, coordinator.GetSourceStatus("v-srt").State);
        Assert.Equal(1.0, coordinator.GetSourceStatus("v-srt").Progress01);
        Assert.Equal("Testo da file sidecar.", coordinator.TryGetTrack("v-srt")?.GetActiveEntryAt(TimeSpan.FromSeconds(2))?.Text);

        Assert.Equal(VideoCaptionPreRenderState.Ready, coordinator.GetSourceStatus("v-cache").State);
        Assert.Equal(1.0, coordinator.GetSourceStatus("v-cache").Progress01);
        Assert.Equal("Testo da cache disco.", coordinator.TryGetTrack("v-cache")?.GetActiveEntryAt(TimeSpan.FromSeconds(3))?.Text);

        // 0 chiamate a FFmpeg e 0 chiamate al worker
        Assert.Empty(extractor.ExtractedPaths);
        Assert.Equal(0, transcriber.TotalCalls);
    }

    [Fact]
    public async Task PriorityOrder_ProcessesPgmThenPvwThenStandby_WithStrictConcurrencyOne()
    {
        string pgmFile = CreateDummyVideoFile("pgm.mp4");
        string pvwFile = CreateDummyVideoFile("pvw.mp4");
        string standbyFile = CreateDummyVideoFile("standby.mp4");

        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var completionOrder = new ConcurrentQueue<string>();

        var transcriber = new FakeTimedTranscriber(delayMs: 15);
        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.SourceStatusChanged += (_, snap) =>
        {
            if (snap.State == VideoCaptionPreRenderState.Ready)
            {
                completionOrder.Enqueue(snap.SourceId);
            }
        };

        coordinator.NotifyWorkerStateChanged(true);
        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("src-pgm", pgmFile, "PGM", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("src-pvw", pvwFile, "PVW", VideoCaptionTargetRole.Pvw),
            standby: new VideoCaptionTarget("src-standby", standbyFile, "STANDBY", VideoCaptionTargetRole.Standby));

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("src-pgm").State == VideoCaptionPreRenderState.Ready &&
            coordinator.GetSourceStatus("src-pvw").State == VideoCaptionPreRenderState.Ready &&
            coordinator.GetSourceStatus("src-standby").State == VideoCaptionPreRenderState.Ready);

        Assert.Equal(["src-pgm", "src-pvw", "src-standby"], completionOrder.ToArray());
        Assert.Equal(1, extractor.MaxObservedConcurrency);
        Assert.Equal(1, transcriber.MaxObservedConcurrency);
        Assert.Equal(3, coordinator.InMemoryTrackCount);
    }

    [Fact]
    public async Task ChangingPvwDuringPreRender_CancelsImmediatelyWithoutSavingPartialCache()
    {
        string firstVideo = CreateDummyVideoFile("first.mp4");
        string secondVideo = CreateDummyVideoFile("second.mp4");

        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var firstWindowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var extractor = new FakeAudioWindowExtractor(
            windowCount: 4,
            onWindowYielded: (path, index) =>
            {
                if (path == firstVideo && index == 0)
                {
                    firstWindowStarted.TrySetResult();
                }
            });

        var transcriber = new FakeTimedTranscriber(
            customHandler: async (offset, ct) =>
            {
                if (offset == TimeSpan.Zero && !firstCanceled.Task.IsCompleted)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(10), ct);
                    }
                    catch (OperationCanceledException)
                    {
                        firstCanceled.TrySetResult();
                        throw;
                    }
                }

                return [new TimedCaptionEntry(offset + TimeSpan.FromSeconds(1), offset + TimeSpan.FromSeconds(3), "OK")];
            });

        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);

        // Avvia pre-render su firstVideo in PVW
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v1", firstVideo, "First", VideoCaptionTargetRole.Pvw),
            standby: null);

        await firstWindowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Cambia subito PVW su secondVideo: v1 deve cancellarsi subito senza salvare file parziali su disco
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v2", secondVideo, "Second", VideoCaptionTargetRole.Pvw),
            standby: null);

        await firstCanceled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await WaitUntilAsync(() => coordinator.GetSourceStatus("v2").State == VideoCaptionPreRenderState.Ready);

        // Nessuna cache parziale su disco per firstVideo; solo secondVideo salvato atomicamente
        Assert.Null(diskCache.TryLoadCachedTrack(firstVideo, settings));
        Assert.NotNull(diskCache.TryLoadCachedTrack(secondVideo, settings));
        Assert.Null(coordinator.TryGetTrack("v1"));
        Assert.Equal(VideoCaptionPreRenderState.None, coordinator.GetSourceStatus("v1").State);
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));
    }

    [Fact]
    public async Task RamLruCap_NeverExceedsThreeTracksAndEvictsLeavingTargetsWhileKeepingDiskCache()
    {
        string v1 = CreateDummyVideoFile("v1.mp4");
        string v2 = CreateDummyVideoFile("v2.mp4");
        string v3 = CreateDummyVideoFile("v3.mp4");
        string v4 = CreateDummyVideoFile("v4.mp4");

        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 1);
        var transcriber = new FakeTimedTranscriber();
        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);

        // Popola tutti e 3 gli slot attivi
        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("v1", v1, "V1", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("v2", v2, "V2", VideoCaptionTargetRole.Pvw),
            standby: new VideoCaptionTarget("v3", v3, "V3", VideoCaptionTargetRole.Standby));

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("v1").State == VideoCaptionPreRenderState.Ready &&
            coordinator.GetSourceStatus("v2").State == VideoCaptionPreRenderState.Ready &&
            coordinator.GetSourceStatus("v3").State == VideoCaptionPreRenderState.Ready);

        Assert.Equal(3, coordinator.InMemoryTrackCount);

        // Entra v4 in STANDBY al posto di v3: v3 deve essere rimosso dalla RAM (LRU <= 3)
        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("v1", v1, "V1", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("v2", v2, "V2", VideoCaptionTargetRole.Pvw),
            standby: new VideoCaptionTarget("v4", v4, "V4", VideoCaptionTargetRole.Standby));

        Assert.Null(coordinator.TryGetTrack("v3"));
        Assert.True(coordinator.InMemoryTrackCount <= VideoCaptionPreRenderCoordinator.MaxInMemoryTracks);

        await WaitUntilAsync(() => coordinator.GetSourceStatus("v4").State == VideoCaptionPreRenderState.Ready);
        Assert.Equal(3, coordinator.InMemoryTrackCount);
        Assert.NotNull(coordinator.TryGetTrack("v4"));

        // Quando v3 rientra in PVW, viene ricaricato dalla cache disco con 0 nuove chiamate al worker!
        int callsBeforeReload = transcriber.TotalCalls;
        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("v1", v1, "V1", VideoCaptionTargetRole.Pgm),
            pvw: new VideoCaptionTarget("v3", v3, "V3", VideoCaptionTargetRole.Pvw),
            standby: new VideoCaptionTarget("v4", v4, "V4", VideoCaptionTargetRole.Standby));

        Assert.NotNull(coordinator.TryGetTrack("v3"));
        Assert.Null(coordinator.TryGetTrack("v2")); // v2 evicted
        Assert.Equal(3, coordinator.InMemoryTrackCount);
        Assert.Equal(callsBeforeReload, transcriber.TotalCalls);
    }

    [Fact]
    public async Task CompletedPreRender_FiltersHallucinationsAndSavesAtomicallyToDiskCache()
    {
        string videoPath = CreateDummyVideoFile("talk.mp4");
        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var transcriber = new FakeTimedTranscriber(customHandler: (offset, _) =>
        {
            if (offset == TimeSpan.Zero)
            {
                return Task.FromResult<IReadOnlyList<TimedCaptionEntry>>(
                [
                    new TimedCaptionEntry(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), "Benvenuti al programma."),
                    new TimedCaptionEntry(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(7), "Thank you for watching!") // allucinazione
                ]);
            }

            return Task.FromResult<IReadOnlyList<TimedCaptionEntry>>(
            [
                new TimedCaptionEntry(offset + TimeSpan.FromSeconds(1), offset + TimeSpan.FromSeconds(4), "Seconda parte pulita.")
            ]);
        });

        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);
        coordinator.UpdateActiveTargets(
            pgm: new VideoCaptionTarget("v-talk", videoPath, "Talk", VideoCaptionTargetRole.Pgm),
            pvw: null,
            standby: null);

        await WaitUntilAsync(() => coordinator.GetSourceStatus("v-talk").State == VideoCaptionPreRenderState.Ready);

        VideoCaptionStatusSnapshot status = coordinator.GetSourceStatus("v-talk");
        Assert.Equal(1.0, status.Progress01);
        Assert.Equal(2, status.EntryCount);
        Assert.False(string.IsNullOrWhiteSpace(status.CacheOrSrtPath));
        Assert.True(File.Exists(status.CacheOrSrtPath));
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));

        TimedCaptionTrack? reloaded = diskCache.TryLoadCachedTrack(videoPath, settings);
        Assert.NotNull(reloaded);
        Assert.Equal(2, reloaded!.Count);
        Assert.Equal("Benvenuti al programma.", reloaded.GetActiveEntryAt(TimeSpan.FromSeconds(2))?.Text);
        Assert.Null(reloaded.GetActiveEntryAt(TimeSpan.FromSeconds(6))); // allucinazione rimossa
        Assert.Equal("Seconda parte pulita.", reloaded.GetActiveEntryAt(TimeSpan.FromSeconds(12))?.Text);
    }

    [Fact]
    public async Task VideoAlreadyInPvw_WhenWorkerStartsLater_TriggersPreRenderAutomatically()
    {
        string pvwVideo = CreateDummyVideoFile("already_in_pvw.mp4");
        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var transcriber = new FakeTimedTranscriber();
        var settings = CreateDefaultSettings();

        bool workerRunning = false;

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => workerRunning ? transcriber : null,
            getEffectiveSettings: () => settings);

        // Video entra in PVW PRIMA che l'operatore prema START
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v-pre-start", pvwVideo, "Already In PVW", VideoCaptionTargetRole.Pvw),
            standby: null);

        Assert.Equal(0, transcriber.TotalCalls);
        Assert.Equal(VideoCaptionPreRenderState.None, coordinator.GetSourceStatus("v-pre-start").State);

        // L'operatore avvia il motore Captions: il pre-render deve partire automaticamente
        workerRunning = true;
        coordinator.NotifyWorkerStateChanged(true);

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("v-pre-start").State == VideoCaptionPreRenderState.Ready);

        Assert.Equal(2, transcriber.TotalCalls);
        Assert.NotNull(coordinator.TryGetTrack("v-pre-start"));
    }

    [Fact]
    public async Task NoDecodableAudioWindows_ReportsExplicitFailedStatusInsteadOfSilentEmpty()
    {
        string badVideo = CreateDummyVideoFile("broken_audio.mp4");
        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var extractor = new FakeAudioWindowExtractor(windowCount: 0);
        var transcriber = new FakeTimedTranscriber();
        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v-bad", badVideo, "Broken Audio", VideoCaptionTargetRole.Pvw, HasAudio: true),
            standby: null);

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("v-bad").State == VideoCaptionPreRenderState.Failed);

        VideoCaptionStatusSnapshot snap = coordinator.GetSourceStatus("v-bad");
        Assert.Equal(VideoCaptionPreRenderState.Failed, snap.State);
        Assert.False(string.IsNullOrWhiteSpace(snap.ErrorMessage));
        Assert.Equal(VideoCaptionTargetRole.Pvw, snap.ActiveRole);
        Assert.Null(coordinator.TryGetTrack("v-bad"));
    }

    [Fact]
    public async Task MidFlightWorkerRestart_IoExceptionDoesNotMarkFailed_AndResumesCleanlyToReady()
    {
        string videoPath = CreateDummyVideoFile("restart_midflight.mp4");
        var diskCache = new CaptionTrackDiskCache(_cacheDir);
        var firstWindowEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWindowWithIoError = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int callNum = 0;

        var extractor = new FakeAudioWindowExtractor(windowCount: 2);
        var transcriber = new FakeTimedTranscriber(customHandler: async (offset, ct) =>
        {
            int n = Interlocked.Increment(ref callNum);
            if (n == 1)
            {
                firstWindowEntered.TrySetResult();
                await releaseFirstWindowWithIoError.Task.ConfigureAwait(false);
                // Simula la disconnessione pipe durante restart InferenceMode/CpuThreads
                throw new IOException("CaptionsWorker session stopped.");
            }

            ct.ThrowIfCancellationRequested();
            return [new TimedCaptionEntry(offset + TimeSpan.FromSeconds(1), offset + TimeSpan.FromSeconds(3), "Ripreso")];
        });

        var settings = CreateDefaultSettings();

        await using var coordinator = new VideoCaptionPreRenderCoordinator(
            diskCache,
            extractor,
            getActiveTranscriber: () => transcriber,
            getEffectiveSettings: () => settings);

        coordinator.NotifyWorkerStateChanged(true);
        coordinator.UpdateActiveTargets(
            pgm: null,
            pvw: new VideoCaptionTarget("v-mid", videoPath, "MidFlight", VideoCaptionTargetRole.Pvw),
            standby: null);

        await firstWindowEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Simula stop del worker durante restart per cambio InferenceMode/CpuThreads
        coordinator.NotifyWorkerStateChanged(false);
        releaseFirstWindowWithIoError.TrySetResult();

        // Attendi che il job interrotto chiuda pulitamente senza diventare Failed
        await WaitUntilAsync(() =>
            coordinator.ActiveJobSnapshot is null &&
            coordinator.GetSourceStatus("v-mid").State == VideoCaptionPreRenderState.None);

        Assert.NotEqual(VideoCaptionPreRenderState.Failed, coordinator.GetSourceStatus("v-mid").State);

        // Il worker riparte: il coordinatore deve riprendere pulitamente dal target attivo fino a Ready
        coordinator.NotifyWorkerStateChanged(true);

        await WaitUntilAsync(() =>
            coordinator.GetSourceStatus("v-mid").State == VideoCaptionPreRenderState.Ready);

        Assert.NotNull(coordinator.TryGetTrack("v-mid"));
        Assert.Equal("Ripreso", coordinator.TryGetTrack("v-mid")!.GetActiveEntryAt(TimeSpan.FromSeconds(2))?.Text);
    }

    [Fact]
    public void DiskCacheFingerprint_IgnoresAudioSourceInferenceThreadsAndOperatingMode()
    {
        string videoPath = CreateDummyVideoFile("fingerprint_invariance.mp4");

        var baseSettings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            TranslateToEnglish = false,
            OperatingMode = CaptionOperatingMode.LiveAndVideos,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            DedicatedInputDeviceId = null,
            InferenceMode = CaptionInferenceMode.AutoGpuFallbackCpu,
            CpuThreads = 0
        };

        var runtimeChanged = baseSettings.Clone();
        runtimeChanged.OperatingMode = CaptionOperatingMode.VideosOnly;
        runtimeChanged.AudioSourceMode = CaptionAudioSourceMode.DedicatedInputDevice;
        runtimeChanged.DedicatedInputDeviceId = "wasapi-usb-mic-123";
        runtimeChanged.InferenceMode = CaptionInferenceMode.CpuOnly;
        runtimeChanged.CpuThreads = 6;

        Assert.True(CaptionTrackDiskCache.TryComputeFingerprint(videoPath, baseSettings, out string fpBase));
        Assert.True(CaptionTrackDiskCache.TryComputeFingerprint(videoPath, runtimeChanged, out string fpRuntime));
        Assert.Equal(fpBase, fpRuntime);

        // Cambiare lingua, modello o translate DEVE invece cambiare fingerprint
        var langChanged = baseSettings.Clone();
        langChanged.SourceLanguage = "en";
        Assert.True(CaptionTrackDiskCache.TryComputeFingerprint(videoPath, langChanged, out string fpLang));
        Assert.NotEqual(fpBase, fpLang);

        var modelChanged = baseSettings.Clone();
        modelChanged.SelectedModelId = CaptionModelCatalog.SmallQ51Id;
        Assert.True(CaptionTrackDiskCache.TryComputeFingerprint(videoPath, modelChanged, out string fpModel));
        Assert.NotEqual(fpBase, fpModel);
    }

    private string CreateDummyVideoFile(string fileName)
    {
        string path = Path.Combine(_mediaDir, fileName);
        File.WriteAllBytes(path, new byte[1024]);
        return path;
    }

    private static CaptionsSettings CreateDefaultSettings() => new()
    {
        SelectedModelId = CaptionModelCatalog.BaseQ51Id,
        SourceLanguage = "it",
        TranslateToEnglish = false
    };

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 4000)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for pre-render coordinator condition.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class FakeAudioWindowExtractor : IVideoAudioWindowExtractor
    {
        private readonly int _windowCount;
        private readonly Action<string, int>? _onWindowYielded;
        private int _activeConcurrency;
        private int _maxObservedConcurrency;

        public FakeAudioWindowExtractor(int windowCount, Action<string, int>? onWindowYielded = null)
        {
            _windowCount = windowCount;
            _onWindowYielded = onWindowYielded;
        }

        public ConcurrentQueue<string> ExtractedPaths { get; } = new();
        public int MaxObservedConcurrency => Volatile.Read(ref _maxObservedConcurrency);

        public async IAsyncEnumerable<AudioWindowChunk> ExtractWindowsAsync(
            string mediaFilePath,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            ExtractedPaths.Enqueue(mediaFilePath);
            int current = Interlocked.Increment(ref _activeConcurrency);
            UpdateMax(ref _maxObservedConcurrency, current);

            try
            {
                TimeSpan totalDuration = TimeSpan.FromSeconds(_windowCount * 10);
                for (int i = 0; i < _windowCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    _onWindowYielded?.Invoke(mediaFilePath, i);
                    await Task.Yield();

                    float[] samples = new float[FfmpegAudioWindowExtractor.TargetSampleRate * 10];
                    yield return new AudioWindowChunk(
                        Offset: TimeSpan.FromSeconds(i * 10),
                        TotalDuration: totalDuration,
                        Samples16kMono: samples);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeConcurrency);
            }
        }
    }

    private sealed class FakeTimedTranscriber : ITimedWindowSpeechTranscriber
    {
        private readonly int _delayMs;
        private readonly Func<TimeSpan, CancellationToken, Task<IReadOnlyList<TimedCaptionEntry>>>? _customHandler;
        private int _totalCalls;
        private int _activeConcurrency;
        private int _maxObservedConcurrency;

        public FakeTimedTranscriber(
            int delayMs = 0,
            Func<TimeSpan, CancellationToken, Task<IReadOnlyList<TimedCaptionEntry>>>? customHandler = null)
        {
            _delayMs = delayMs;
            _customHandler = customHandler;
        }

        public int TotalCalls => Volatile.Read(ref _totalCalls);
        public int MaxObservedConcurrency => Volatile.Read(ref _maxObservedConcurrency);

        public async Task<IReadOnlyList<TimedCaptionEntry>> TranscribeTimedWindowAsync(
            ReadOnlyMemory<float> samples16kMono,
            TimeSpan windowOffset,
            CancellationToken ct = default)
        {
            Interlocked.Increment(ref _totalCalls);
            int current = Interlocked.Increment(ref _activeConcurrency);
            UpdateMax(ref _maxObservedConcurrency, current);

            try
            {
                if (_customHandler is not null)
                {
                    return await _customHandler(windowOffset, ct).ConfigureAwait(false);
                }

                if (_delayMs > 0)
                {
                    await Task.Delay(_delayMs, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                return
                [
                    new TimedCaptionEntry(
                        windowOffset + TimeSpan.FromSeconds(1),
                        windowOffset + TimeSpan.FromSeconds(4),
                        $"Subtitle at {windowOffset.TotalSeconds:0}s")
                ];
            }
            finally
            {
                Interlocked.Decrement(ref _activeConcurrency);
            }
        }
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        while (true)
        {
            int current = Volatile.Read(ref target);
            if (candidate <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
            {
                return;
            }
        }
    }
}
