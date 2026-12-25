using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using KHvision.Core.Captions;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Captions;

/// <summary>
/// Gestisce il rilevamento dei file .srt affiancati ai media (priorità assoluta, 0% CPU)
/// e la cache leggera su disco (%LocalAppData%\KHvision\cache\captions\) dei sottotitoli pre-renderizzati:
/// - Fingerprint istantaneo SHA-256 sui soli metadati filesystem + parametri lingua/modello (zero lettura del file video)
/// - Scrittura atomica (.tmp + File.Move overwrite) in formato .srt UTF-8 leggibile/modificabile
/// - Aggiornamento LastAccessTimeUtc in lettura + auto-pruning LRU (default max 200 file).
/// </summary>
public sealed class CaptionTrackDiskCache
{
    public const int DefaultMaxCachedFiles = 200;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _cacheDirectory;
    private readonly int _maxCachedFiles;
    private readonly IAppLogger _logger;
    private readonly object _pruneGate = new();

    public CaptionTrackDiskCache(
        string? cacheDirectory = null,
        int maxCachedFiles = DefaultMaxCachedFiles,
        IAppLogger? logger = null)
    {
        _cacheDirectory = string.IsNullOrWhiteSpace(cacheDirectory)
            ? GetDefaultCacheDirectory()
            : Path.GetFullPath(cacheDirectory.Trim());
        _maxCachedFiles = Math.Max(1, maxCachedFiles);
        _logger = logger ?? NullAppLogger.Instance;
    }

    public string CacheDirectory => _cacheDirectory;
    public int MaxCachedFiles => _maxCachedFiles;

    public static string GetDefaultCacheDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "KHvision", "cache", "captions");
    }

    /// <summary>
    /// Cerca un file .srt affiancato al file video con priorità assoluta:
    /// 1) &lt;nome&gt;.&lt;lang&gt;.srt (es. video.it.srt) se preferredLanguage è specificata e diversa da "auto"
    /// 2) &lt;nome&gt;.srt
    /// </summary>
    public static string? TryFindSidecarSrtPath(string mediaFilePath, string? preferredLanguage = null)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath))
        {
            return null;
        }

        string fullMediaPath;
        try
        {
            fullMediaPath = Path.GetFullPath(mediaFilePath.Trim());
        }
        catch
        {
            return null;
        }

        string? directory = Path.GetDirectoryName(fullMediaPath);
        string stem = Path.GetFileNameWithoutExtension(fullMediaPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(stem))
        {
            return null;
        }

        string? normalizedLang = CaptionLanguageHelper.NormalizeOptionalLanguage(preferredLanguage);
        if (!string.IsNullOrEmpty(normalizedLang) &&
            !string.Equals(normalizedLang, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal))
        {
            // Se il chiamante ha passato un tag regionale (es. "it-IT"), prova prima il tag esatto poi il codice ISO-639-1 ("it")
            string rawTrimmed = preferredLanguage!.Trim();
            if (!string.Equals(rawTrimmed, normalizedLang, StringComparison.OrdinalIgnoreCase) &&
                rawTrimmed.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            {
                string regionalCandidate = Path.Combine(directory, $"{stem}.{rawTrimmed}.srt");
                if (File.Exists(regionalCandidate))
                {
                    return regionalCandidate;
                }
            }

            string localizedCandidate = Path.Combine(directory, $"{stem}.{normalizedLang}.srt");
            if (File.Exists(localizedCandidate))
            {
                return localizedCandidate;
            }
        }

        string genericCandidate = Path.Combine(directory, $"{stem}.srt");
        return File.Exists(genericCandidate) ? genericCandidate : null;
    }

    /// <summary>
    /// Rileva e carica un eventuale file .srt affiancato come <see cref="TimedCaptionTrack"/> completo.
    /// </summary>
    public static TimedCaptionTrack? TryLoadSidecarTrack(
        string mediaFilePath,
        string? preferredLanguage,
        out string? sidecarPath)
    {
        sidecarPath = TryFindSidecarSrtPath(mediaFilePath, preferredLanguage);
        if (sidecarPath is null)
        {
            return null;
        }

        try
        {
            string srtText = File.ReadAllText(sidecarPath, Encoding.UTF8);
            IReadOnlyList<TimedCaptionEntry> entries = SrtCaptionCodec.Parse(srtText);
            if (entries.Count == 0 && !string.IsNullOrWhiteSpace(srtText))
            {
                return null;
            }

            string? resolvedLang = CaptionLanguageHelper.NormalizeOptionalLanguage(preferredLanguage);
            if (string.Equals(resolvedLang, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal))
            {
                resolvedLang = null;
            }

            TimeSpan covered = entries.Count > 0 ? entries[^1].End : TimeSpan.Zero;
            return new TimedCaptionTrack(
                sourceKind: TimedCaptionSourceKind.SidecarSrt,
                language: resolvedLang,
                isComplete: true,
                coveredUntil: covered,
                initialEntries: entries);
        }
        catch
        {
            sidecarPath = null;
            return null;
        }
    }

    /// <summary>
    /// Calcola il fingerprint SHA-256 istantaneo (zero lettura del file video) da:
    /// normalizedPath|fileSizeBytes|lastWriteTimeUtcTicks|modelId|language|translateToEnglish
    /// </summary>
    public static bool TryComputeFingerprint(
        string mediaFilePath,
        CaptionsSettings settings,
        out string fingerprint)
    {
        fingerprint = string.Empty;
        if (string.IsNullOrWhiteSpace(mediaFilePath) || settings is null)
        {
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(mediaFilePath.Trim());
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                return false;
            }

            CaptionsSettings normalized = settings.Clone().Normalize();
            string canonical = string.Create(
                CultureInfo.InvariantCulture,
                $"{fullPath.ToLowerInvariant()}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|{normalized.SelectedModelId.ToLowerInvariant()}|{normalized.SourceLanguage.ToLowerInvariant()}|{(normalized.TranslateToEnglish ? "1" : "0")}");

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            fingerprint = Convert.ToHexStringLower(hash);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public string? GetCacheFilePath(string mediaFilePath, CaptionsSettings settings)
    {
        return TryComputeFingerprint(mediaFilePath, settings, out string fingerprint)
            ? Path.Combine(_cacheDirectory, $"{fingerprint}.srt")
            : null;
    }

    /// <summary>
    /// Prova a caricare la traccia pre-renderizzata dalla cache su disco per il file video e le impostazioni correnti.
    /// Aggiorna LastAccessTimeUtc per mantenere la policy LRU.
    /// </summary>
    public TimedCaptionTrack? TryLoadCachedTrack(string mediaFilePath, CaptionsSettings settings)
        => TryLoadCachedTrack(mediaFilePath, settings, out _);

    public TimedCaptionTrack? TryLoadCachedTrack(
        string mediaFilePath,
        CaptionsSettings settings,
        out string? cacheFilePath)
    {
        cacheFilePath = null;
        if (string.IsNullOrWhiteSpace(mediaFilePath) || settings is null)
        {
            return null;
        }

        if (!TryComputeFingerprint(mediaFilePath, settings, out string fingerprint))
        {
            return null;
        }

        string candidatePath = Path.Combine(_cacheDirectory, $"{fingerprint}.srt");
        if (!File.Exists(candidatePath))
        {
            return null;
        }

        try
        {
            string srtContent = File.ReadAllText(candidatePath, Encoding.UTF8);
            IReadOnlyList<TimedCaptionEntry> entries = SrtCaptionCodec.Parse(srtContent);
            if (entries.Count == 0 && !string.IsNullOrWhiteSpace(srtContent))
            {
                _logger.Warn("Captions", $"Ignoring corrupted cached caption file '{candidatePath}'.");
                return null;
            }

            try
            {
                File.SetLastAccessTimeUtc(candidatePath, DateTime.UtcNow);
            }
            catch
            {
                // Best-effort LRU touch
            }

            CaptionsSettings normalized = settings.Clone().Normalize();
            string? resolvedLang = normalized.TranslateToEnglish
                ? "en"
                : string.Equals(normalized.SourceLanguage, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal)
                    ? null
                    : normalized.SourceLanguage;

            TimeSpan covered = entries.Count > 0 ? entries[^1].End : TimeSpan.Zero;
            cacheFilePath = candidatePath;
            return new TimedCaptionTrack(
                sourceKind: TimedCaptionSourceKind.PreRenderedCache,
                language: resolvedLang,
                isComplete: true,
                coveredUntil: covered,
                initialEntries: entries);
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Failed loading cached captions '{candidatePath}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Salva atomicamente la traccia in formato .srt (.tmp -> File.Move overwrite)
    /// e applica l'auto-pruning LRU mantenendo al massimo <see cref="MaxCachedFiles"/> file.
    /// </summary>
    public string SaveTrackAtomic(
        string mediaFilePath,
        CaptionsSettings settings,
        IReadOnlyList<TimedCaptionEntry> entries)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaFilePath);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(entries);

        if (!TryComputeFingerprint(mediaFilePath, settings, out string fingerprint))
        {
            throw new FileNotFoundException($"Media file not found for caption cache fingerprint: '{mediaFilePath}'.", mediaFilePath);
        }

        Directory.CreateDirectory(_cacheDirectory);

        string targetPath = Path.Combine(_cacheDirectory, $"{fingerprint}.srt");
        string tempPath = Path.Combine(_cacheDirectory, $"{fingerprint}.{Guid.NewGuid():N}.tmp");
        string srtPayload = SrtCaptionCodec.Serialize(entries);

        try
        {
            File.WriteAllText(tempPath, srtPayload, Utf8NoBom);
            File.Move(tempPath, targetPath, overwrite: true);

            try
            {
                DateTime nowUtc = DateTime.UtcNow;
                File.SetLastAccessTimeUtc(targetPath, nowUtc);
            }
            catch
            {
                // Best-effort LRU timestamp
            }
        }
        catch
        {
            TryDeleteFileQuietly(tempPath);
            throw;
        }

        PruneOldFiles(targetPath);
        return targetPath;
    }

    private void PruneOldFiles(string protectedPath)
    {
        lock (_pruneGate)
        {
            try
            {
                if (!Directory.Exists(_cacheDirectory))
                {
                    return;
                }

                string[] files = Directory.GetFiles(_cacheDirectory, "*.srt", SearchOption.TopDirectoryOnly);
                if (files.Length <= _maxCachedFiles)
                {
                    return;
                }

                var candidates = new List<(string Path, DateTime LastAccessUtc, DateTime LastWriteUtc)>(files.Length);
                for (int i = 0; i < files.Length; i++)
                {
                    string path = files[i];
                    try
                    {
                        var info = new FileInfo(path);
                        if (info.Exists)
                        {
                            candidates.Add((path, info.LastAccessTimeUtc, info.LastWriteTimeUtc));
                        }
                    }
                    catch
                    {
                        // Ignora file inaccessibili o già rimossi
                    }
                }

                if (candidates.Count <= _maxCachedFiles)
                {
                    return;
                }

                // Ordina dal meno recentemente usato al più recente
                candidates.Sort(static (a, b) =>
                {
                    int cmp = a.LastAccessUtc.CompareTo(b.LastAccessUtc);
                    return cmp != 0 ? cmp : a.LastWriteUtc.CompareTo(b.LastWriteUtc);
                });

                int toRemove = candidates.Count - _maxCachedFiles;
                int removed = 0;

                for (int i = 0; i < candidates.Count && removed < toRemove; i++)
                {
                    string candidate = candidates[i].Path;
                    if (string.Equals(candidate, protectedPath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (TryDeleteFileQuietly(candidate))
                    {
                        removed++;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("Captions", $"Caption disk cache pruning warning: {ex.Message}");
            }
        }
    }

    private static bool TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch
        {
            // Ignora file bloccati o già eliminati
        }

        return false;
    }
}
