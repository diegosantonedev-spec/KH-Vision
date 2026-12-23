namespace KHvision.Core.Localization;

/// <summary>
/// Descrittore immutabile di una lingua UI supportata da KH-Vision.
/// </summary>
public sealed record LanguageOption(string Code, string DisplayName)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Elenco e normalizzazione delle lingue UI supportate da KH-Vision.
/// Inglese (<c>"en"</c>) è la lingua predefinita e di fallback assoluto.
/// </summary>
public static class SupportedLanguages
{
    public const string English = "en";
    public const string Italian = "it";

    public static IReadOnlyList<LanguageOption> All { get; } =
    [
        new(English, "English"),
        new(Italian, "Italiano")
    ];

    /// <summary>
    /// Normalizza un codice lingua: ritorna <c>"it"</c> se inizia con <c>"it"</c> (case-insensitive),
    /// altrimenti <c>"en"</c> (default assoluto per <c>null</c>, vuoto o codici sconosciuti).
    /// </summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return English;
        }

        string trimmed = code.Trim();
        return trimmed.StartsWith(Italian, StringComparison.OrdinalIgnoreCase)
            ? Italian
            : English;
    }

    public static LanguageOption GetOption(string? code)
    {
        string normalized = Normalize(code);
        return string.Equals(normalized, Italian, StringComparison.Ordinal)
            ? All[1]
            : All[0];
    }
}
