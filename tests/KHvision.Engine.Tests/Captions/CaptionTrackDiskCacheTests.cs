using KHvision.Core.Captions;
using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class CaptionTrackDiskCacheTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _mediaDir;
    private readonly string _cacheDir;

    public CaptionTrackDiskCacheTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"khv-caption-cache-test-{Guid.NewGuid():N}");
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
    public void TryFindSidecarSrtPath_PrefersLocalizedSrtOverGenericSrt()
    {
        string videoPath = CreateFakeMediaFile("sermon.mp4", 1024);
        string genericSrt = Path.Combine(_mediaDir, "sermon.srt");
        string italianSrt = Path.Combine(_mediaDir, "sermon.it.srt");

        // Nessun sidecar presente
        Assert.Null(CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "it"));

        // Solo generico presente -> usa sermon.srt
        File.WriteAllText(genericSrt, "1\n00:00:01,000 --> 00:00:03,000\nGenerico\n");
        Assert.Equal(genericSrt, CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "it"));
        Assert.Equal(genericSrt, CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "auto"));

        // Aggiunge sermon.it.srt -> priorità assoluta a .it.srt quando preferredLanguage = "it" / "it-IT"
        File.WriteAllText(italianSrt, "1\n00:00:01,000 --> 00:00:03,000\nItaliano\n");
        Assert.Equal(italianSrt, CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "it"));
        Assert.Equal(italianSrt, CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "it-IT"));

        // Per lingua diversa ("en") senza sermon.en.srt ricade su sermon.srt
        Assert.Equal(genericSrt, CaptionTrackDiskCache.TryFindSidecarSrtPath(videoPath, "en"));

        // Verifica anche caricamento diretto come TimedCaptionTrack
        TimedCaptionTrack? loaded = CaptionTrackDiskCache.TryLoadSidecarTrack(videoPath, "it", out string? foundPath);
        Assert.NotNull(loaded);
        Assert.Equal(italianSrt, foundPath);
        Assert.Equal(TimedCaptionSourceKind.SidecarSrt, loaded!.SourceKind);
        Assert.True(loaded.IsComplete);
        Assert.Equal("Italiano", loaded.GetActiveEntryAt(TimeSpan.FromSeconds(2))?.Text);
    }

    [Fact]
    public void FingerprintInvalidation_ChangesOnFileSizeTimestampLanguageModelOrTranslate()
    {
        string videoPath = CreateFakeMediaFile("clip.mp4", 2048);
        var cache = new CaptionTrackDiskCache(_cacheDir);
        var baseSettings = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.BaseQ51Id,
            SourceLanguage = "it",
            TranslateToEnglish = false
        };

        TimedCaptionEntry[] entries =
        [
            new(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(3.0), "Ciao dalla cache")
        ];

        string savedPath = cache.SaveTrackAtomic(videoPath, baseSettings, entries);
        Assert.True(File.Exists(savedPath));
        Assert.Empty(Directory.GetFiles(_cacheDir, "*.tmp"));

        // Caricamento valido con stessi metadati e impostazioni
        TimedCaptionTrack? loaded = cache.TryLoadCachedTrack(videoPath, baseSettings, out string? loadedPath);
        Assert.NotNull(loaded);
        Assert.Equal(savedPath, loadedPath);
        Assert.Equal(TimedCaptionSourceKind.PreRenderedCache, loaded!.SourceKind);
        Assert.Equal("it", loaded.Language);
        Assert.Equal("Ciao dalla cache", loaded.GetActiveEntryAt(TimeSpan.FromSeconds(1.5))?.Text);

        // 1. Cambio lingua -> cache miss
        CaptionsSettings diffLang = baseSettings.Clone();
        diffLang.SourceLanguage = "en";
        Assert.Null(cache.TryLoadCachedTrack(videoPath, diffLang));

        // 2. Cambio modello -> cache miss
        CaptionsSettings diffModel = baseSettings.Clone();
        diffModel.SelectedModelId = CaptionModelCatalog.SmallQ51Id;
        Assert.Null(cache.TryLoadCachedTrack(videoPath, diffModel));

        // 3. Cambio TranslateToEnglish -> cache miss
        CaptionsSettings diffTranslate = baseSettings.Clone();
        diffTranslate.TranslateToEnglish = true;
        Assert.Null(cache.TryLoadCachedTrack(videoPath, diffTranslate));

        // 4. Cambio timestamp LastWriteTimeUtc -> cache miss
        DateTime originalWriteUtc = File.GetLastWriteTimeUtc(videoPath);
        File.SetLastWriteTimeUtc(videoPath, originalWriteUtc.AddSeconds(10));
        Assert.Null(cache.TryLoadCachedTrack(videoPath, baseSettings));

        // Ripristina timestamp -> torna hit
        File.SetLastWriteTimeUtc(videoPath, originalWriteUtc);
        Assert.NotNull(cache.TryLoadCachedTrack(videoPath, baseSettings));

        // 5. Cambio dimensione file (mantenendo stesso timestamp) -> cache miss
        File.WriteAllBytes(videoPath, new byte[4096]);
        File.SetLastWriteTimeUtc(videoPath, originalWriteUtc);
        Assert.Null(cache.TryLoadCachedTrack(videoPath, baseSettings));
    }

    [Fact]
    public void AutoPruning_EnforcesMaxCachedFilesAndPreservesRecentlyAccessedEntries()
    {
        const int maxFiles = 3;
        var cache = new CaptionTrackDiskCache(_cacheDir, maxCachedFiles: maxFiles);
        var settings = new CaptionsSettings { SourceLanguage = "it" };
        TimedCaptionEntry[] entries = [new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), "Test")];

        string v1 = CreateFakeMediaFile("v1.mp4", 100);
        string v2 = CreateFakeMediaFile("v2.mp4", 200);
        string v3 = CreateFakeMediaFile("v3.mp4", 300);
        string v4 = CreateFakeMediaFile("v4.mp4", 400);

        string p1 = cache.SaveTrackAtomic(v1, settings, entries);
        string p2 = cache.SaveTrackAtomic(v2, settings, entries);
        string p3 = cache.SaveTrackAtomic(v3, settings, entries);

        // Imposta timestamp LRU deterministico: p1 più vecchio, p2 medio, p3 più recente
        DateTime baseTime = DateTime.UtcNow.AddMinutes(-30);
        File.SetLastAccessTimeUtc(p1, baseTime);
        File.SetLastWriteTimeUtc(p1, baseTime);
        File.SetLastAccessTimeUtc(p2, baseTime.AddMinutes(5));
        File.SetLastWriteTimeUtc(p2, baseTime.AddMinutes(5));
        File.SetLastAccessTimeUtc(p3, baseTime.AddMinutes(10));
        File.SetLastWriteTimeUtc(p3, baseTime.AddMinutes(10));

        // Tocca p1 leggendolo -> aggiorna LastAccessTimeUtc rendendo p2 il meno recentemente usato!
        TimedCaptionTrack? hit1 = cache.TryLoadCachedTrack(v1, settings);
        Assert.NotNull(hit1);

        // Salva il 4° file -> pruning elimina p2 (LRU) e mantiene p1, p3, p4
        string p4 = cache.SaveTrackAtomic(v4, settings, entries);

        string[] remaining = Directory.GetFiles(_cacheDir, "*.srt");
        Assert.Equal(maxFiles, remaining.Length);
        Assert.True(File.Exists(p1), "p1 should survive because TryLoadCachedTrack refreshed its LastAccessTimeUtc.");
        Assert.False(File.Exists(p2), "p2 should have been pruned as the least recently used file.");
        Assert.True(File.Exists(p3));
        Assert.True(File.Exists(p4));
    }

    private string CreateFakeMediaFile(string fileName, int sizeBytes)
    {
        string path = Path.Combine(_mediaDir, fileName);
        File.WriteAllBytes(path, new byte[sizeBytes]);
        return path;
    }
}
