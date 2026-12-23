using System.Globalization;
using System.Text.Json.Serialization;
using KHvision.Core.Localization;

namespace KHvision.Core.Cues;

/// <summary>
/// Singola voce della scaletta evento (modello a stato parziale / tracking).
/// Ogni Cue dichiara solo le azioni che intende modificare; i campi null o NoChange lasciano invariato lo stato corrente.
/// </summary>
public sealed class CueItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Number { get; set; } = string.Empty;
    public CueItemType Type { get; set; } = CueItemType.Standard;
    public string Title { get; set; } = string.Empty;
    public string? OperatorNote { get; set; }
    public string? ColorHex { get; set; }
    public int? EstimatedDurationSec { get; set; }

    public CueVideoAction? Video { get; set; }
    public CueOverlayAction? Dsk { get; set; }
    public CueOverlayAction? Pip { get; set; }
    public CueAudioAction? Audio { get; set; }
    public CueStageAction? Stage { get; set; }
    public CueTriggerAction? Trigger { get; set; }
    public CueCaptionsAction? Captions { get; set; }

    /// <summary>
    /// Indica se il Cue può essere selezionato in Standby ed eseguito con GO (esclude i SectionHeader).
    /// </summary>
    [JsonIgnore]
    public bool IsExecutable => Type != CueItemType.SectionHeader;

    public CueItem Normalize()
    {
        if (Id == Guid.Empty)
        {
            Id = Guid.NewGuid();
        }

        Number = string.IsNullOrWhiteSpace(Number) ? string.Empty : Number.Trim();

        if (!Enum.IsDefined(Type))
        {
            Type = CueItemType.Standard;
        }

        Title ??= string.Empty;
        OperatorNote = string.IsNullOrWhiteSpace(OperatorNote) ? null : OperatorNote.Trim();
        ColorHex = string.IsNullOrWhiteSpace(ColorHex) ? null : ColorHex.Trim();

        if (EstimatedDurationSec.HasValue && EstimatedDurationSec.Value < 0)
        {
            EstimatedDurationSec = 0;
        }

        Video?.Normalize();
        Dsk?.Normalize();
        Pip?.Normalize();
        Audio?.Normalize();
        Stage?.Normalize();
        Trigger?.Normalize();
        Captions?.Normalize();

        return this;
    }
}

/// <summary>
/// Scaletta completa di regia cue-driven persistita all'interno del documento progetto .khv.
/// </summary>
public sealed class ShowCueSheet
{
    public const string DefaultNameEnglish = "Main Cue Sheet";
    public const string DefaultNameItalian = "Scaletta Principale";
    public const string DefaultName = DefaultNameEnglish;
    public const int DefaultGoDebounceMs = 450;
    public const int MinGoDebounceMs = 0;
    public const int MaxGoDebounceMs = 5000;

    private int _goDebounceMs = DefaultGoDebounceMs;

    public string Name { get; set; } = GetDefaultName();
    public bool AutoPreviewNextCue { get; set; } = true;

    public static string GetDefaultName() =>
        LocalizationService.Instance.Get("Cue_DefaultSheetName");

    public static bool IsDefaultName(string? name) =>
        string.IsNullOrWhiteSpace(name) ||
        string.Equals(name.Trim(), DefaultNameEnglish, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name.Trim(), DefaultNameItalian, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finestra di protezione anti-doppio-clic sul comando GO (range di sicurezza 0..5000 ms).
    /// </summary>
    public int GoDebounceMs
    {
        get => _goDebounceMs;
        set => _goDebounceMs = Math.Clamp(value, MinGoDebounceMs, MaxGoDebounceMs);
    }

    public bool AllowStandbyNavigationInSafeLock { get; set; } = true;
    public List<CueItem> Cues { get; set; } = [];

    public ShowCueSheet Normalize()
    {
        Name = string.IsNullOrWhiteSpace(Name) ? GetDefaultName() : Name.Trim();
        _goDebounceMs = Math.Clamp(_goDebounceMs, MinGoDebounceMs, MaxGoDebounceMs);

        if (Cues is null)
        {
            Cues = [];
        }
        else
        {
            Cues.RemoveAll(static cue => cue is null);
            foreach (CueItem cue in Cues)
            {
                cue.Normalize();
            }
        }

        return this;
    }
}

/// <summary>
/// Genera numeri di Cue coerenti in append e in inserimento intermedio senza rinumerare l'intera scaletta.
/// Gestisce senza eccezioni anche numerazioni personalizzate o alfanumeriche (es. "1A").
/// </summary>
public static class CueNumberingHelper
{
    private const string DecimalFormat = "0.############################";

    /// <summary>
    /// Calcola il prossimo numero in append a partire dall'ultimo numero noto (es. "2" -&gt; "3", "1.5" -&gt; "2").
    /// </summary>
    public static string GenerateNext(string? lastNumber)
    {
        if (string.IsNullOrWhiteSpace(lastNumber))
        {
            return "1";
        }

        string trimmed = lastNumber.Trim();
        if (TryParseNonNegativeDecimal(trimmed, out decimal numeric))
        {
            decimal next = Math.Floor(numeric) + 1m;
            return FormatDecimal(next);
        }

        if (TryExtractLeadingInteger(trimmed, out decimal leading))
        {
            return FormatDecimal(leading + 1m);
        }

        return $"{trimmed}.1";
    }

    /// <summary>
    /// Calcola il prossimo numero in append per una scaletta esistente evitando collisioni.
    /// </summary>
    public static string GenerateNext(IEnumerable<CueItem>? existingCues)
    {
        if (existingCues is null)
        {
            return "1";
        }

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        decimal? maxNumeric = null;
        decimal? maxLeadingNumeric = null;
        string? lastNonEmpty = null;

        foreach (CueItem? cue in existingCues)
        {
            if (cue is null || string.IsNullOrWhiteSpace(cue.Number))
            {
                continue;
            }

            string num = cue.Number.Trim();
            used.Add(num);
            lastNonEmpty = num;

            if (TryParseNonNegativeDecimal(num, out decimal parsed))
            {
                if (!maxNumeric.HasValue || parsed > maxNumeric.Value)
                {
                    maxNumeric = parsed;
                }
            }
            else if (TryExtractLeadingInteger(num, out decimal leading))
            {
                if (!maxLeadingNumeric.HasValue || leading > maxLeadingNumeric.Value)
                {
                    maxLeadingNumeric = leading;
                }
            }
        }

        if (maxNumeric.HasValue)
        {
            decimal candidate = Math.Floor(maxNumeric.Value) + 1m;
            while (used.Contains(FormatDecimal(candidate)))
            {
                candidate += 1m;
            }

            return FormatDecimal(candidate);
        }

        if (maxLeadingNumeric.HasValue)
        {
            decimal candidate = maxLeadingNumeric.Value + 1m;
            while (used.Contains(FormatDecimal(candidate)))
            {
                candidate += 1m;
            }

            return FormatDecimal(candidate);
        }

        if (lastNonEmpty is null)
        {
            return "1";
        }

        if (!used.Contains("1"))
        {
            return "1";
        }

        return EnsureUnique($"{lastNonEmpty}.1", used);
    }

    /// <summary>
    /// Calcola un numero intermedio tra <paramref name="previousNumber"/> e <paramref name="nextNumber"/>
    /// (es. "1" e "2" -&gt; "1.5", "1" e "1.5" -&gt; "1.25"), con fallback sicuro per stringhe alfanumeriche.
    /// </summary>
    public static string GenerateBetween(string? previousNumber, string? nextNumber)
    {
        string? prev = string.IsNullOrWhiteSpace(previousNumber) ? null : previousNumber.Trim();
        string? next = string.IsNullOrWhiteSpace(nextNumber) ? null : nextNumber.Trim();

        if (prev is null && next is null)
        {
            return "1";
        }

        if (next is null)
        {
            return GenerateNext(prev);
        }

        if (prev is null)
        {
            if (TryParseNonNegativeDecimal(next, out decimal nextVal))
            {
                if (nextVal > 1m)
                {
                    return "1";
                }

                if (nextVal > 0m)
                {
                    decimal half = nextVal / 2m;
                    if (half > 0m && half < nextVal)
                    {
                        return FormatDecimal(half);
                    }
                }
            }

            return "0.5";
        }

        bool prevIsNum = TryParseNonNegativeDecimal(prev, out decimal prevNum);
        bool nextIsNum = TryParseNonNegativeDecimal(next, out decimal nextNum);

        if (prevIsNum && nextIsNum)
        {
            if (prevNum < nextNum)
            {
                decimal mid = (prevNum + nextNum) / 2m;
                if (mid > prevNum && mid < nextNum)
                {
                    return FormatDecimal(mid);
                }
            }

            // Numeri invertiti, uguali o precisione decimale esaurita: fallback non eccezionale
            string fallback = $"{prev}.5";
            return string.Equals(fallback, next, StringComparison.OrdinalIgnoreCase)
                ? $"{prev}.1"
                : fallback;
        }

        // Gestione sicura per numeri personalizzati / alfanumerici (es. "1A" tra "1" e "2", oppure tra "1A" e "2")
        string candidate = $"{prev}.5";
        if (!string.Equals(candidate, next, StringComparison.OrdinalIgnoreCase))
        {
            return candidate;
        }

        return $"{prev}.25";
    }

    /// <summary>
    /// Calcola il numero coerente per un nuovo Cue da inserire alla posizione <paramref name="insertIndex"/>.
    /// </summary>
    public static string GenerateForInsert(IReadOnlyList<CueItem>? existingCues, int insertIndex)
    {
        if (existingCues is null || existingCues.Count == 0)
        {
            return "1";
        }

        int clampedIndex = Math.Clamp(insertIndex, 0, existingCues.Count);
        if (clampedIndex >= existingCues.Count)
        {
            return GenerateNext(existingCues);
        }

        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        foreach (CueItem? cue in existingCues)
        {
            if (cue is not null && !string.IsNullOrWhiteSpace(cue.Number))
            {
                used.Add(cue.Number.Trim());
            }
        }

        string? prevNumber = FindNearestNumberBefore(existingCues, clampedIndex);
        string? nextNumber = FindNearestNumberFrom(existingCues, clampedIndex);

        string candidate = GenerateBetween(prevNumber, nextNumber);
        return EnsureUnique(candidate, used);
    }

    private static string? FindNearestNumberBefore(IReadOnlyList<CueItem> cues, int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            CueItem? cue = cues[i];
            if (cue is not null && !string.IsNullOrWhiteSpace(cue.Number))
            {
                return cue.Number.Trim();
            }
        }

        return null;
    }

    private static string? FindNearestNumberFrom(IReadOnlyList<CueItem> cues, int index)
    {
        for (int i = index; i < cues.Count; i++)
        {
            CueItem? cue = cues[i];
            if (cue is not null && !string.IsNullOrWhiteSpace(cue.Number))
            {
                return cue.Number.Trim();
            }
        }

        return null;
    }

    private static string EnsureUnique(string candidate, HashSet<string> used)
    {
        if (!used.Contains(candidate))
        {
            return candidate;
        }

        for (int suffix = 1; suffix < 10_000; suffix++)
        {
            string attempt = string.Create(CultureInfo.InvariantCulture, $"{candidate}.{suffix}");
            if (!used.Contains(attempt))
            {
                return attempt;
            }
        }

        return $"{candidate}.{Guid.NewGuid().ToString("N")[..4]}";
    }

    private static bool TryParseNonNegativeDecimal(string text, out decimal value)
    {
        value = 0m;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        return decimal.TryParse(
            text,
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out value) && value >= 0m;
    }

    private static bool TryExtractLeadingInteger(string text, out decimal value)
    {
        value = 0m;
        int digitCount = 0;
        while (digitCount < text.Length && char.IsAsciiDigit(text[digitCount]))
        {
            digitCount++;
        }

        if (digitCount == 0)
        {
            return false;
        }

        return decimal.TryParse(
            text.AsSpan(0, digitCount),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out value);
    }

    private static string FormatDecimal(decimal value) =>
        value.ToString(DecimalFormat, CultureInfo.InvariantCulture);
}
