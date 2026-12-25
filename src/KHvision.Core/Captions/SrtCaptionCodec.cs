using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace KHvision.Core.Captions;

/// <summary>
/// Codec puro e tollerante per file sottotitoli SubRip (.srt) in UTF-8:
/// - Parsing resiliente: BOM UTF-8, CRLF/LF/CR, millisecondi con ',' o '.', rimozione sicura di tag HTML basici
///   (&lt;i&gt;, &lt;b&gt;, &lt;u&gt;, &lt;font ...&gt;, &lt;br&gt;), ricomposizione multi-linea e scarto sicuro dei blocchi malformati.
/// - Serializzazione in formato .srt standard leggibile e modificabile dall'utente.
/// </summary>
public static partial class SrtCaptionCodec
{
    private const string ArrowSeparator = "-->";

    /// <summary>
    /// Esegue il parsing di contenuto .srt senza mai lanciare eccezioni su blocchi malformati.
    /// </summary>
    public static IReadOnlyList<TimedCaptionEntry> Parse(string? srtContent)
    {
        if (string.IsNullOrWhiteSpace(srtContent))
        {
            return [];
        }

        string content = srtContent;
        if (content.Length > 0 && content[0] == '\uFEFF')
        {
            content = content[1..];
        }

        string normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        string[] lines = normalized.Split('\n');

        var entries = new List<TimedCaptionEntry>();
        int index = 0;

        while (index < lines.Length)
        {
            // Salta righe vuote tra blocchi
            while (index < lines.Length && string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
            }

            if (index >= lines.Length)
            {
                break;
            }

            // Raccoglie tutte le righe del blocco corrente fino alla prossima riga vuota
            int blockStart = index;
            while (index < lines.Length && !string.IsNullOrWhiteSpace(lines[index]))
            {
                index++;
            }

            int blockEnd = index; // esclusivo
            if (TryParseBlock(lines, blockStart, blockEnd, out TimedCaptionEntry? entry) && entry is not null)
            {
                entries.Add(entry);
            }
        }

        if (entries.Count > 1)
        {
            entries.Sort(static (a, b) =>
            {
                int cmp = a.Start.CompareTo(b.Start);
                return cmp != 0 ? cmp : a.End.CompareTo(b.End);
            });
        }

        return entries;
    }

    /// <summary>
    /// Serializza una sequenza di <see cref="TimedCaptionEntry"/> in formato .srt standard UTF-8.
    /// </summary>
    public static string Serialize(IEnumerable<TimedCaptionEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var sb = new StringBuilder();
        int cueNumber = 0;

        foreach (TimedCaptionEntry? entry in entries)
        {
            if (entry is null)
            {
                continue;
            }

            TimeSpan start = entry.Start < TimeSpan.Zero ? TimeSpan.Zero : entry.Start;
            TimeSpan end = entry.End;
            if (end <= start)
            {
                continue;
            }

            string cleanText = NormalizeTextForSrtOutput(entry.Text);
            if (string.IsNullOrEmpty(cleanText))
            {
                continue;
            }

            cueNumber++;
            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(cueNumber.ToString(CultureInfo.InvariantCulture));
            sb.Append('\n');
            sb.Append(FormatSrtTimestamp(start));
            sb.Append(" --> ");
            sb.Append(FormatSrtTimestamp(end));
            sb.Append('\n');
            sb.Append(cleanText);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    private static bool TryParseBlock(string[] lines, int startIdx, int endIdx, out TimedCaptionEntry? entry)
    {
        entry = null;

        // Cerca la riga dei timestamp nelle prime due righe del blocco (supporta sia blocco con indice sia senza)
        int timingLineIdx = -1;
        TimeSpan start = TimeSpan.Zero;
        TimeSpan end = TimeSpan.Zero;

        int maxSearch = Math.Min(endIdx, startIdx + 2);
        for (int i = startIdx; i < maxSearch; i++)
        {
            if (lines[i].Contains(ArrowSeparator, StringComparison.Ordinal) &&
                TryParseTimingLine(lines[i], out start, out end))
            {
                timingLineIdx = i;
                break;
            }
        }

        if (timingLineIdx < 0 || end <= start)
        {
            return false;
        }

        int textStartIdx = timingLineIdx + 1;
        if (textStartIdx >= endIdx)
        {
            return false;
        }

        var textBuilder = new StringBuilder();
        for (int i = textStartIdx; i < endIdx; i++)
        {
            string cleanedLine = CleanSrtLine(lines[i]);
            if (cleanedLine.Length == 0)
            {
                continue;
            }

            // CleanSrtLine può aver espanso <br> in '\n': gestisci ogni sub-riga pulita
            if (cleanedLine.Contains('\n'))
            {
                string[] subLines = cleanedLine.Split('\n');
                for (int j = 0; j < subLines.Length; j++)
                {
                    string sub = CollapseSpaces(subLines[j]);
                    if (sub.Length == 0)
                    {
                        continue;
                    }

                    if (textBuilder.Length > 0)
                    {
                        textBuilder.Append('\n');
                    }

                    textBuilder.Append(sub);
                }
            }
            else
            {
                if (textBuilder.Length > 0)
                {
                    textBuilder.Append('\n');
                }

                textBuilder.Append(cleanedLine);
            }
        }

        if (textBuilder.Length == 0)
        {
            return false;
        }

        entry = new TimedCaptionEntry(start, end, textBuilder.ToString());
        return true;
    }

    private static bool TryParseTimingLine(string line, out TimeSpan start, out TimeSpan end)
    {
        start = TimeSpan.Zero;
        end = TimeSpan.Zero;

        int arrowIdx = line.IndexOf(ArrowSeparator, StringComparison.Ordinal);
        if (arrowIdx < 0)
        {
            return false;
        }

        ReadOnlySpan<char> left = line.AsSpan(0, arrowIdx).Trim();
        ReadOnlySpan<char> rightFull = line.AsSpan(arrowIdx + ArrowSeparator.Length).Trim();

        // Ignora eventuali coordinate opzionali SRT dopo il timestamp di fine (es. "X1:000 Y1:000")
        int trailingSpace = rightFull.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> right = trailingSpace >= 0 ? rightFull[..trailingSpace] : rightFull;

        return TryParseTimestamp(left, out start) && TryParseTimestamp(right, out end);
    }

    private static bool TryParseTimestamp(ReadOnlySpan<char> token, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (token.IsEmpty)
        {
            return false;
        }

        int sepIdx = token.IndexOfAny(',', '.');
        ReadOnlySpan<char> hmsPart = sepIdx >= 0 ? token[..sepIdx] : token;
        ReadOnlySpan<char> fracPart = sepIdx >= 0 ? token[(sepIdx + 1)..] : ReadOnlySpan<char>.Empty;

        int firstColon = hmsPart.IndexOf(':');
        if (firstColon <= 0)
        {
            return false;
        }

        ReadOnlySpan<char> rest = hmsPart[(firstColon + 1)..];
        int secondColon = rest.IndexOf(':');

        int hours;
        int minutes;
        int seconds;

        if (secondColon >= 0)
        {
            // HH:MM:SS
            if (!int.TryParse(hmsPart[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out hours) ||
                !int.TryParse(rest[..secondColon], NumberStyles.None, CultureInfo.InvariantCulture, out minutes) ||
                !int.TryParse(rest[(secondColon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            {
                return false;
            }
        }
        else
        {
            // Tolleranza opzionale per MM:SS
            hours = 0;
            if (!int.TryParse(hmsPart[..firstColon], NumberStyles.None, CultureInfo.InvariantCulture, out minutes) ||
                !int.TryParse(rest, NumberStyles.None, CultureInfo.InvariantCulture, out seconds))
            {
                return false;
            }
        }

        if (hours < 0 || minutes < 0 || minutes >= 60 || seconds < 0 || seconds >= 60)
        {
            return false;
        }

        int milliseconds = 0;
        if (!fracPart.IsEmpty)
        {
            if (fracPart.Length > 3)
            {
                fracPart = fracPart[..3];
            }

            if (!int.TryParse(fracPart, NumberStyles.None, CultureInfo.InvariantCulture, out int rawFrac))
            {
                return false;
            }

            milliseconds = fracPart.Length switch
            {
                1 => rawFrac * 100,
                2 => rawFrac * 10,
                _ => rawFrac
            };
        }

        long totalMs = ((long)hours * 3600L + minutes * 60L + seconds) * 1000L + milliseconds;
        result = TimeSpan.FromMilliseconds(totalMs);
        return true;
    }

    private static string CleanSrtLine(string rawLine)
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            return string.Empty;
        }

        string line = rawLine.Trim();
        line = BrTagRegex().Replace(line, "\n");
        line = BasicHtmlTagRegex().Replace(line, string.Empty);

        if (line.Contains('&'))
        {
            line = line.Replace("&nbsp;", " ", StringComparison.OrdinalIgnoreCase)
                .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase)
                .Replace("&lt;", "<", StringComparison.OrdinalIgnoreCase)
                .Replace("&gt;", ">", StringComparison.OrdinalIgnoreCase)
                .Replace("&quot;", "\"", StringComparison.OrdinalIgnoreCase)
                .Replace("&#39;", "'", StringComparison.OrdinalIgnoreCase);
        }

        return line.Contains('\n') ? line : CollapseSpaces(line);
    }

    private static string CollapseSpaces(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        bool prevSpace = true;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ' || c == '\t')
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(c);
                prevSpace = false;
            }
        }

        if (sb.Length > 0 && sb[^1] == ' ')
        {
            sb.Length--;
        }

        return sb.ToString();
    }

    private static string NormalizeTextForSrtOutput(string? text)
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
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(trimmed);
        }

        return sb.ToString();
    }

    private static string FormatSrtTimestamp(TimeSpan ts)
    {
        long totalMs = Math.Max(0L, (long)Math.Round(ts.TotalMilliseconds));
        long hours = totalMs / 3_600_000L;
        long rem = totalMs % 3_600_000L;
        long minutes = rem / 60_000L;
        rem %= 60_000L;
        long seconds = rem / 1_000L;
        long ms = rem % 1_000L;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{hours:00}:{minutes:00}:{seconds:00},{ms:000}");
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BrTagRegex();

    [GeneratedRegex(@"</?(?:i|b|u|em|strong|font|span|s|sub|sup)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BasicHtmlTagRegex();
}
