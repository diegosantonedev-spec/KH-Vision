using System.Text;

namespace KHvision.Core.Captions;

/// <summary>
/// Provenienza di una traccia sottotitoli temporizzati associata a una sorgente video.
/// </summary>
public enum TimedCaptionSourceKind
{
    None = 0,
    SidecarSrt = 1,
    PreRenderedCache = 2,
    PreRenderingInProgress = 3
}

/// <summary>
/// Stato del pre-render o caricamento sottotitoli temporizzati per una sorgente video.
/// </summary>
public enum VideoCaptionPreRenderState
{
    None = 0,
    SidecarSrt = 1,
    PreRendering = 2,
    Ready = 3,
    Failed = 4
}

/// <summary>
/// Ruolo di priorità di una sorgente video attiva nel coordinatore look-ahead (PGM &gt; PVW &gt; STANDBY).
/// </summary>
public enum VideoCaptionTargetRole
{
    Pgm = 0,
    Pvw = 1,
    Standby = 2
}

/// <summary>
/// Descrittore leggero di una sorgente video attualmente assegnata a PGM, PVW o STANDBY (NEXT).
/// </summary>
public sealed record VideoCaptionTarget(
    string SourceId,
    string MediaFilePath,
    string DisplayName,
    VideoCaptionTargetRole Role,
    bool HasAudio = true);

/// <summary>
/// Singolo sottotitolo temporizzato con intervallo [Start, End) e testo normalizzato.
/// </summary>
public sealed record TimedCaptionEntry(
    TimeSpan Start,
    TimeSpan End,
    string Text);

/// <summary>
/// Snapshot immutabile dello stato sottotitoli temporizzati per una sorgente video (UI/telemetria Step 8C.4).
/// </summary>
public sealed record VideoCaptionStatusSnapshot(
    string SourceId,
    VideoCaptionPreRenderState State,
    TimedCaptionSourceKind SourceKind,
    double Progress01,
    TimeSpan CoveredDuration,
    TimeSpan TotalDuration,
    int EntryCount,
    string? Language,
    string? CacheOrSrtPath,
    string? ErrorMessage,
    string? DisplayName = null,
    VideoCaptionTargetRole? ActiveRole = null)
{
    public static VideoCaptionStatusSnapshot CreateEmpty(string sourceId) => new(
        SourceId: sourceId ?? string.Empty,
        State: VideoCaptionPreRenderState.None,
        SourceKind: TimedCaptionSourceKind.None,
        Progress01: 0.0,
        CoveredDuration: TimeSpan.Zero,
        TotalDuration: TimeSpan.Zero,
        EntryCount: 0,
        Language: null,
        CacheOrSrtPath: null,
        ErrorMessage: null,
        DisplayName: null,
        ActiveRole: null);
}

/// <summary>
/// Traccia thread-safe di sottotitoli temporizzati progettata per:
/// - Lettura lock-free e zero-allocazione O(log N) sul tick di sincronia video (<see cref="GetActiveEntryAt"/>).
/// - Append progressivo thread-safe durante il pre-render look-ahead (<see cref="AppendWindow"/>),
///   con ordinamento per <see cref="TimedCaptionEntry.Start"/> e risoluzione pulita di duplicati/sovrapposizioni sui bordi finestra.
/// </summary>
public sealed class TimedCaptionTrack
{
    private static readonly TimeSpan BoundaryDuplicateTolerance = TimeSpan.FromMilliseconds(500);

    private readonly object _writeLock = new();
    private TimedCaptionEntry[] _entries;
    private long _coveredUntilTicks;
    private int _isComplete;
    private int _sourceKind;
    private volatile string? _language;

    public TimedCaptionTrack(
        TimedCaptionSourceKind sourceKind = TimedCaptionSourceKind.None,
        string? language = null,
        bool isComplete = false,
        TimeSpan? coveredUntil = null,
        IEnumerable<TimedCaptionEntry>? initialEntries = null)
    {
        _sourceKind = (int)(Enum.IsDefined(sourceKind) ? sourceKind : TimedCaptionSourceKind.None);
        _language = NormalizeLanguage(language);
        _isComplete = isComplete ? 1 : 0;

        TimedCaptionEntry[] normalized = initialEntries is null
            ? []
            : BuildNormalizedEntries([], initialEntries);

        _entries = normalized;

        long initialCoveredTicks = coveredUntil.HasValue && coveredUntil.Value > TimeSpan.Zero
            ? coveredUntil.Value.Ticks
            : 0L;
        if (normalized.Length > 0 && normalized[^1].End.Ticks > initialCoveredTicks)
        {
            initialCoveredTicks = normalized[^1].End.Ticks;
        }

        _coveredUntilTicks = initialCoveredTicks;
    }

    public TimeSpan CoveredUntil => TimeSpan.FromTicks(Volatile.Read(ref _coveredUntilTicks));
    public bool IsComplete => Volatile.Read(ref _isComplete) != 0;
    public TimedCaptionSourceKind SourceKind => (TimedCaptionSourceKind)Volatile.Read(ref _sourceKind);
    public string? Language => _language;
    public int Count => Volatile.Read(ref _entries).Length;

    /// <summary>
    /// Snapshot immutabile corrente delle entry ordinate (lock-free, zero copie).
    /// </summary>
    public IReadOnlyList<TimedCaptionEntry> Entries => Volatile.Read(ref _entries);

    /// <summary>
    /// Ricerca binaria O(log N) lock-free e a zero allocazioni del sottotitolo attivo alla posizione <paramref name="position"/>.
    /// Convenzione intervallo semi-aperto [Start, End).
    /// </summary>
    public TimedCaptionEntry? GetActiveEntryAt(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
        {
            return null;
        }

        TimedCaptionEntry[] snapshot = Volatile.Read(ref _entries);
        int count = snapshot.Length;
        if (count == 0)
        {
            return null;
        }

        // Ricerca binaria dell'indice più grande con Start <= position
        int low = 0;
        int high = count - 1;
        int candidate = -1;

        while (low <= high)
        {
            int mid = low + ((high - low) >> 1);
            if (snapshot[mid].Start <= position)
            {
                candidate = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (candidate < 0)
        {
            return null;
        }

        TimedCaptionEntry entry = snapshot[candidate];
        return position < entry.End ? entry : null;
    }

    /// <summary>
    /// Aggiunge progressivamente le entry di una nuova finestra temporale (look-ahead),
    /// mantenendo l'array ordinato, privo di duplicati/sovrapposizioni sui bordi e pubblicandolo atomicamente.
    /// </summary>
    public void AppendWindow(
        IEnumerable<TimedCaptionEntry>? windowEntries,
        TimeSpan coveredUntil,
        bool markComplete = false)
    {
        lock (_writeLock)
        {
            TimedCaptionEntry[] current = _entries;
            TimedCaptionEntry[] merged = windowEntries is null
                ? current
                : BuildNormalizedEntries(current, windowEntries);

            Volatile.Write(ref _entries, merged);

            long nextCoveredTicks = Math.Max(Volatile.Read(ref _coveredUntilTicks), Math.Max(0L, coveredUntil.Ticks));
            if (merged.Length > 0 && merged[^1].End.Ticks > nextCoveredTicks)
            {
                nextCoveredTicks = merged[^1].End.Ticks;
            }

            Volatile.Write(ref _coveredUntilTicks, nextCoveredTicks);

            if (markComplete)
            {
                Volatile.Write(ref _isComplete, 1);
            }
        }
    }

    /// <summary>
    /// Marca la traccia come completa aggiornando opzionalmente la durata coperta e la provenienza finale.
    /// </summary>
    public void MarkComplete(
        TimeSpan? totalDuration = null,
        TimedCaptionSourceKind? finalSourceKind = null)
    {
        lock (_writeLock)
        {
            if (totalDuration.HasValue && totalDuration.Value > TimeSpan.Zero)
            {
                long nextTicks = Math.Max(Volatile.Read(ref _coveredUntilTicks), totalDuration.Value.Ticks);
                Volatile.Write(ref _coveredUntilTicks, nextTicks);
            }

            if (finalSourceKind.HasValue && Enum.IsDefined(finalSourceKind.Value))
            {
                Volatile.Write(ref _sourceKind, (int)finalSourceKind.Value);
            }

            Volatile.Write(ref _isComplete, 1);
        }
    }

    /// <summary>
    /// Aggiorna metadati di provenienza/lingua in modo thread-safe.
    /// </summary>
    public void UpdateMetadata(TimedCaptionSourceKind? sourceKind = null, string? language = null)
    {
        lock (_writeLock)
        {
            if (sourceKind.HasValue && Enum.IsDefined(sourceKind.Value))
            {
                Volatile.Write(ref _sourceKind, (int)sourceKind.Value);
            }

            if (language is not null)
            {
                _language = NormalizeLanguage(language);
            }
        }
    }

    private static TimedCaptionEntry[] BuildNormalizedEntries(
        TimedCaptionEntry[] existing,
        IEnumerable<TimedCaptionEntry> incoming)
    {
        var combined = new List<TimedCaptionEntry>(existing.Length + 8);
        for (int i = 0; i < existing.Length; i++)
        {
            combined.Add(existing[i]);
        }

        foreach (TimedCaptionEntry? raw in incoming)
        {
            if (raw is null)
            {
                continue;
            }

            string cleanedText = NormalizeEntryText(raw.Text);
            if (string.IsNullOrEmpty(cleanedText))
            {
                continue;
            }

            TimeSpan start = raw.Start < TimeSpan.Zero ? TimeSpan.Zero : raw.Start;
            TimeSpan end = raw.End;
            if (end <= start)
            {
                continue;
            }

            combined.Add(new TimedCaptionEntry(start, end, cleanedText));
        }

        if (combined.Count == 0)
        {
            return [];
        }

        combined.Sort(static (a, b) =>
        {
            int cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        var resolved = new List<TimedCaptionEntry>(combined.Count);
        for (int i = 0; i < combined.Count; i++)
        {
            TimedCaptionEntry next = combined[i];
            if (resolved.Count == 0)
            {
                resolved.Add(next);
                continue;
            }

            TimedCaptionEntry prev = resolved[^1];

            // 1. Deduplicazione di testi equivalenti sovrapposti o adiacenti sui bordi finestra
            if (next.Start <= prev.End + BoundaryDuplicateTolerance &&
                AreTextsEquivalent(prev.Text, next.Text))
            {
                TimeSpan mergedEnd = next.End > prev.End ? next.End : prev.End;
                string preferredText = next.Text.Length > prev.Text.Length ? next.Text : prev.Text;
                resolved[^1] = prev with { End = mergedEnd, Text = preferredText };
                continue;
            }

            // 2. Risoluzione sovrapposizioni temporali mantenendo l'invariante non-overlapping per la ricerca binaria
            if (next.Start < prev.End)
            {
                if (next.Start == prev.Start)
                {
                    // Stesso timestamp di inizio con testi diversi (es. doppio parlante SRT): combina in multi-linea
                    TimeSpan mergedEnd = next.End > prev.End ? next.End : prev.End;
                    string mergedText = prev.Text.Contains(next.Text, StringComparison.OrdinalIgnoreCase)
                        ? prev.Text
                        : $"{prev.Text}\n{next.Text}";
                    resolved[^1] = prev with { End = mergedEnd, Text = mergedText };
                    continue;
                }

                // Tronca la fine dell'entry precedente all'inizio della nuova entry
                resolved[^1] = prev with { End = next.Start };
            }

            resolved.Add(next);
        }

        return [.. resolved];
    }

    private static string NormalizeEntryText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        var sb = new StringBuilder(normalized.Length);

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
        }

        return sb.ToString();
    }

    private static bool AreTextsEquivalent(string a, string b)
    {
        return string.Equals(CanonicalizeForComparison(a), CanonicalizeForComparison(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string CanonicalizeForComparison(string text)
    {
        var sb = new StringBuilder(text.Length);
        bool prevWasSpace = true;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                if (!prevWasSpace)
                {
                    sb.Append(' ');
                    prevWasSpace = true;
                }
            }
            else if (!char.IsPunctuation(c))
            {
                sb.Append(c);
                prevWasSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static string? NormalizeLanguage(string? language)
    {
        string? normalized = CaptionLanguageHelper.NormalizeOptionalLanguage(language);
        return string.Equals(normalized, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal)
            ? null
            : normalized;
    }
}
