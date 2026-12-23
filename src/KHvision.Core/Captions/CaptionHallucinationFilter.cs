using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace KHvision.Core.Captions;

/// <summary>
/// Risultato deterministico della valutazione anti-allucinazioni su un segmento trascritto.
/// </summary>
public readonly record struct CaptionFilterResult(
    bool IsAccepted,
    string CleanedText,
    string? RejectionReason)
{
    public static CaptionFilterResult Accepted(string cleanedText) =>
        new(true, cleanedText, null);

    public static CaptionFilterResult Rejected(string reason) =>
        new(false, string.Empty, reason);
}

/// <summary>
/// Filtro deterministico anti-allucinazioni per output Whisper (EN/IT):
/// rimuove marcatori puri non-parlato, blocca frasi note di allucinazione in silenzio,
/// frasi personalizzate e loop degeneri di ripetizione.
/// </summary>
public sealed partial class CaptionHallucinationFilter
{
    private static readonly string[] BuiltInHallucinationPhrases =
    [
        // English YouTube / subtitle hallucinations
        "thank you for watching",
        "thanks for watching",
        "thank you for listening",
        "thanks for listening",
        "please subscribe",
        "subscribe to my channel",
        "subscribe to the channel",
        "like and subscribe",
        "don't forget to subscribe",
        "dont forget to subscribe",
        "hit the subscribe button",
        "subtitles by",
        "captioned by",
        "transcribed by",
        "closed captions by",
        "amara.org",
        "www.mooji.org",
        "see you in the next video",
        "see you next time",

        // Italian YouTube / subtitle hallucinations
        "sottotitoli creati dalla comunità",
        "sottotitoli creati dalla comunita",
        "sottotitoli a cura di",
        "sottotitolazione a cura di",
        "grazie per aver guardato",
        "grazie per la visione",
        "grazie per aver visto il video",
        "iscriviti al canale",
        "iscrivetevi al canale",
        "metti like e iscriviti",
        "non dimenticare di iscriverti",
        "ci vediamo al prossimo video",
        "ci vediamo nel prossimo video"
    ];

    private static readonly string[] NormalizedBuiltInPhrases = BuildNormalizedPhraseArray(BuiltInHallucinationPhrases);

    private static readonly string[] NonSpeechParentheticalKeywords =
    [
        "music", "musica", "musicale", "sottofondo",
        "applause", "applausi", "applauso", "clapping",
        "silence", "silenzio",
        "laughter", "laughing", "laughs", "risate", "risata", "ride",
        "blank audio", "blank_audio",
        "inaudible", "inudibile",
        "noise", "rumore", "rumori", "static", "fruscio",
        "sound", "suono", "suoni",
        "cough", "coughing", "coughs", "tosse",
        "sigh", "sighing", "sighs", "sospiro", "sospira",
        "singing", "canto", "canta",
        "cheering", "esultanza",
        "breathing", "respiro",
        "footsteps", "passi",
        "humming", "whistling", "fischio",
        "speaking foreign", "foreign language"
    ];

    private volatile string[] _normalizedCustomPhrases;

    public CaptionHallucinationFilter(IEnumerable<string>? customPhrases = null)
    {
        _normalizedCustomPhrases = BuildNormalizedPhraseArray(customPhrases);
    }

    public void UpdateCustomPhrases(IEnumerable<string>? customPhrases)
    {
        _normalizedCustomPhrases = BuildNormalizedPhraseArray(customPhrases);
    }

    public CaptionFilterResult Evaluate(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return CaptionFilterResult.Rejected("empty");
        }

        string cleaned = StripNonSpeechMarkers(rawText);
        cleaned = NormalizeWhitespace(cleaned);

        if (string.IsNullOrEmpty(cleaned))
        {
            return CaptionFilterResult.Rejected("non_speech_marker");
        }

        if (!ContainsLetterOrDigit(cleaned))
        {
            return CaptionFilterResult.Rejected("punctuation_only");
        }

        string normalizedForMatch = NormalizeForComparison(cleaned);
        if (string.IsNullOrEmpty(normalizedForMatch))
        {
            return CaptionFilterResult.Rejected("punctuation_only");
        }

        string padded = $" {normalizedForMatch} ";

        for (int i = 0; i < NormalizedBuiltInPhrases.Length; i++)
        {
            if (padded.Contains($" {NormalizedBuiltInPhrases[i]} ", StringComparison.Ordinal))
            {
                return CaptionFilterResult.Rejected("known_hallucination");
            }
        }

        string[] customPhrases = _normalizedCustomPhrases;
        for (int i = 0; i < customPhrases.Length; i++)
        {
            if (padded.Contains($" {customPhrases[i]} ", StringComparison.Ordinal))
            {
                return CaptionFilterResult.Rejected("custom_hallucination");
            }
        }

        string[] words = normalizedForMatch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (HasDegenerateRepetitionLoop(words))
        {
            return CaptionFilterResult.Rejected("repetition_loop");
        }

        return CaptionFilterResult.Accepted(cleaned);
    }

    private static string StripNonSpeechMarkers(string text)
    {
        // 1. Remove musical spans ♪ ... ♪ / ♫ ... ♫ and standalone music note symbols.
        string result = MusicalSpanRegex().Replace(text, " ");
        result = StandaloneMusicSymbolRegex().Replace(result, " ");

        // 2. Remove Whisper square-bracket stage annotations like [MUSIC], [APPLAUSE], [SILENCE], [BLANK_AUDIO].
        result = SquareBracketTagRegex().Replace(result, " ");

        // 3. Remove parenthesized or asterisk-wrapped non-speech markers like (musica), (applausi), *music*.
        result = ParentheticalTagRegex().Replace(result, static match =>
        {
            string inner = NormalizeForComparison(match.Groups[1].Value);
            return IsNonSpeechMarkerContent(inner) ? " " : match.Value;
        });

        result = AsteriskTagRegex().Replace(result, static match =>
        {
            string inner = NormalizeForComparison(match.Groups[1].Value);
            return IsNonSpeechMarkerContent(inner) ? " " : match.Value;
        });

        return result;
    }

    private static bool IsNonSpeechMarkerContent(string normalizedInner)
    {
        if (string.IsNullOrEmpty(normalizedInner))
        {
            return true;
        }

        for (int i = 0; i < NonSpeechParentheticalKeywords.Length; i++)
        {
            if (normalizedInner.Contains(NonSpeechParentheticalKeywords[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeWhitespace(string text)
    {
        string collapsed = MultiWhitespaceRegex().Replace(text, " ").Trim();
        return collapsed;
    }

    private static bool ContainsLetterOrDigit(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsLetterOrDigit(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeForComparison(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        bool lastWasSpace = true;

        for (int i = 0; i < decomposed.Length; i++)
        {
            char c = decomposed[i];
            UnicodeCategory cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
                lastWasSpace = false;
            }
            else if (!lastWasSpace)
            {
                sb.Append(' ');
                lastWasSpace = true;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static string[] BuildNormalizedPhraseArray(IEnumerable<string>? phrases)
    {
        if (phrases is null)
        {
            return [];
        }

        var unique = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string? phrase in phrases)
        {
            string normalized = NormalizeForComparison(phrase ?? string.Empty);
            if (!string.IsNullOrEmpty(normalized) && seen.Add(normalized))
            {
                unique.Add(normalized);
            }
        }

        return unique.ToArray();
    }

    private static bool HasDegenerateRepetitionLoop(string[] words)
    {
        // Rule 1: Same single word repeated 4 or more times consecutively.
        if (words.Length >= 4)
        {
            int streak = 1;
            for (int i = 1; i < words.Length; i++)
            {
                if (string.Equals(words[i], words[i - 1], StringComparison.Ordinal))
                {
                    streak++;
                    if (streak >= 4)
                    {
                        return true;
                    }
                }
                else
                {
                    streak = 1;
                }
            }
        }

        // Rule 2: Same 2-word or 3-word sequence repeated 3 or more times consecutively.
        for (int gramSize = 2; gramSize <= 3; gramSize++)
        {
            int minLength = gramSize * 3;
            if (words.Length < minLength)
            {
                continue;
            }

            for (int start = 0; start <= words.Length - minLength; start++)
            {
                if (SequenceEquals(words, start, start + gramSize, gramSize) &&
                    SequenceEquals(words, start, start + (gramSize * 2), gramSize))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool SequenceEquals(string[] words, int startA, int startB, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!string.Equals(words[startA + i], words[startB + i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"[\u266A\u266B][^\u266A\u266B]*[\u266A\u266B]", RegexOptions.Compiled)]
    private static partial Regex MusicalSpanRegex();

    [GeneratedRegex(@"[\u2669-\u266F]+", RegexOptions.Compiled)]
    private static partial Regex StandaloneMusicSymbolRegex();

    [GeneratedRegex(@"\[[^\[\]]{1,64}\]", RegexOptions.Compiled)]
    private static partial Regex SquareBracketTagRegex();

    [GeneratedRegex(@"\(([^()]{1,64})\)", RegexOptions.Compiled)]
    private static partial Regex ParentheticalTagRegex();

    [GeneratedRegex(@"\*([^*]{1,48})\*", RegexOptions.Compiled)]
    private static partial Regex AsteriskTagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();
}
