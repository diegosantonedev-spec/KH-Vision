namespace KHvision.Core.Captions;

/// <summary>
/// Funzione pura di cucitura per rimuovere prefissi sovrapposti tra segmenti vocali consecutivi
/// generati dall'overlap audio (~300 ms) sui tagli forzati del VAD.
/// Confronta le ultime 1..4 parole del segmento precedente con le prime 1..4 parole del segmento
/// in arrivo in modo case-insensitive e ignorando punteggiatura iniziale/finale.
/// </summary>
public static class CaptionOverlapMerger
{
    public const int DefaultMinOverlapWords = 1;
    public const int DefaultMaxOverlapWords = 4;

    /// <summary>
    /// Rimuove da <paramref name="incomingText"/> il prefisso più lungo (tra <paramref name="minWords"/>
    /// e <paramref name="maxWords"/> parole) che coincide con il suffisso di <paramref name="previousCommittedText"/>.
    /// Restituisce stringa vuota se l'intero testo in arrivo è già coperto dal suffisso precedente.
    /// </summary>
    public static string RemoveOverlappingPrefix(
        string? previousCommittedText,
        string? incomingText,
        int minWords = DefaultMinOverlapWords,
        int maxWords = DefaultMaxOverlapWords)
    {
        if (string.IsNullOrWhiteSpace(incomingText))
        {
            return string.Empty;
        }

        string trimmedIncoming = incomingText.Trim();
        if (string.IsNullOrWhiteSpace(previousCommittedText))
        {
            return trimmedIncoming;
        }

        int clampedMin = Math.Max(1, minWords);
        int clampedMax = Math.Max(clampedMin, maxWords);

        string[] prevTokens = previousCommittedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] incomingTokens = trimmedIncoming.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (prevTokens.Length == 0 || incomingTokens.Length == 0)
        {
            return trimmedIncoming;
        }

        int maxCandidate = Math.Min(clampedMax, Math.Min(prevTokens.Length, incomingTokens.Length));
        if (maxCandidate < clampedMin)
        {
            return trimmedIncoming;
        }

        // Pre-normalizza solo la finestra rilevante (al massimo maxCandidate parole per lato)
        string[] prevNorm = new string[maxCandidate];
        int prevStart = prevTokens.Length - maxCandidate;
        for (int i = 0; i < maxCandidate; i++)
        {
            prevNorm[i] = NormalizeToken(prevTokens[prevStart + i]);
        }

        string[] incomingNorm = new string[maxCandidate];
        for (int i = 0; i < maxCandidate; i++)
        {
            incomingNorm[i] = NormalizeToken(incomingTokens[i]);
        }

        int matchedCount = 0;
        for (int len = maxCandidate; len >= clampedMin; len--)
        {
            int prevOffset = maxCandidate - len;
            bool allMatch = true;
            for (int i = 0; i < len; i++)
            {
                string a = prevNorm[prevOffset + i];
                string b = incomingNorm[i];
                if (string.IsNullOrEmpty(a) || !string.Equals(a, b, StringComparison.Ordinal))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                matchedCount = len;
                break;
            }
        }

        if (matchedCount == 0)
        {
            return trimmedIncoming;
        }

        if (matchedCount >= incomingTokens.Length)
        {
            return string.Empty;
        }

        return string.Join(' ', incomingTokens, matchedCount, incomingTokens.Length - matchedCount);
    }

    internal static string NormalizeToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return string.Empty;
        }

        int start = 0;
        int end = token.Length - 1;

        while (start <= end && IsTrimmableEdgeChar(token[start]))
        {
            start++;
        }

        while (end >= start && IsTrimmableEdgeChar(token[end]))
        {
            end--;
        }

        if (start > end)
        {
            return string.Empty;
        }

        return token.Substring(start, end - start + 1).ToLowerInvariant();
    }

    private static bool IsTrimmableEdgeChar(char c) =>
        char.IsPunctuation(c) || char.IsSymbol(c) || char.IsWhiteSpace(c);
}
