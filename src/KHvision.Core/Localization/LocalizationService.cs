using System.ComponentModel;
using System.Globalization;
using System.Resources;

[assembly: NeutralResourcesLanguage("en")]

namespace KHvision.Core.Localization;

/// <summary>
/// Servizio reattivo di localizzazione senza dipendenze UI basato su risorse .NET <c>.resx</c>.
/// Supporta cambio lingua a caldo con fallback deterministico su Inglese (<c>en</c>) e mai eccezioni a runtime.
/// </summary>
public sealed class LocalizationService : INotifyPropertyChanged
{
    private const string ResourceBaseName = "KHvision.Core.Localization.Strings";

    private static readonly CultureInfo EnglishCulture = CultureInfo.GetCultureInfo(SupportedLanguages.English);
    private static readonly CultureInfo ItalianCulture = CultureInfo.GetCultureInfo(SupportedLanguages.Italian);

    private readonly ResourceManager _resourceManager;
    private readonly object _syncLock = new();

    private string _currentLanguage = SupportedLanguages.English;
    private CultureInfo _currentCulture = EnglishCulture;

    public static LocalizationService Instance { get; } = new();

    public LocalizationService()
    {
        _resourceManager = new ResourceManager(ResourceBaseName, typeof(LocalizationService).Assembly);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<string>? LanguageChanged;

    public string CurrentLanguage
    {
        get
        {
            lock (_syncLock)
            {
                return _currentLanguage;
            }
        }
    }

    public CultureInfo CurrentCulture
    {
        get
        {
            lock (_syncLock)
            {
                return _currentCulture;
            }
        }
    }

    /// <summary>
    /// Indexer reattivo consumato da XAML (<c>{loc:T Key}</c>).
    /// </summary>
    public string this[string key] => Get(key);

    /// <summary>
    /// Restituisce la stringa localizzata per <paramref name="key"/> con fallback automatico su Inglese
    /// e, solo se mancante in tutte le risorse, sulla chiave stessa. Non lancia mai eccezioni.
    /// </summary>
    public string Get(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        CultureInfo culture;
        string lang;
        lock (_syncLock)
        {
            culture = _currentCulture;
            lang = _currentLanguage;
        }

        try
        {
            // Per "en" usa InvariantCulture per leggere direttamente la risorsa neutra Strings.resx
            // indipendentemente dalla cultura UI di Windows.
            CultureInfo lookupCulture = string.Equals(lang, SupportedLanguages.English, StringComparison.Ordinal)
                ? CultureInfo.InvariantCulture
                : culture;

            string? value = _resourceManager.GetString(key, lookupCulture);
            if (!string.IsNullOrEmpty(value))
            {
                return value;
            }

            if (lookupCulture != CultureInfo.InvariantCulture)
            {
                string? fallback = _resourceManager.GetString(key, CultureInfo.InvariantCulture);
                if (!string.IsNullOrEmpty(fallback))
                {
                    return fallback;
                }
            }
        }
        catch
        {
            // Mai eccezioni a runtime in lookup localizzazione
        }

        return key;
    }

    /// <summary>
    /// Formatta la stringa localizzata usando <see cref="CurrentCulture"/> senza lanciare eccezioni in caso di mismatch.
    /// </summary>
    public string Format(string key, params object[] args)
    {
        string template = Get(key);
        if (args is null || args.Length == 0)
        {
            return template;
        }

        CultureInfo culture = CurrentCulture;
        try
        {
            return string.Format(culture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }

    /// <summary>
    /// Imposta la lingua attiva (normalizzata su <c>"en"</c> o <c>"it"</c>), aggiorna le culture UI del thread
    /// e notifica tutti i binding XAML e i ViewModel sottoscritti.
    /// </summary>
    public void SetLanguage(string? languageCode)
    {
        string normalized = SupportedLanguages.Normalize(languageCode);
        CultureInfo nextCulture = string.Equals(normalized, SupportedLanguages.Italian, StringComparison.Ordinal)
            ? ItalianCulture
            : EnglishCulture;

        bool changed;
        lock (_syncLock)
        {
            changed = !string.Equals(_currentLanguage, normalized, StringComparison.Ordinal);
            _currentLanguage = normalized;
            _currentCulture = nextCulture;
        }

        CultureInfo.DefaultThreadCurrentUICulture = nextCulture;
        CultureInfo.CurrentUICulture = nextCulture;

        if (!changed)
        {
            return;
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentCulture)));
        LanguageChanged?.Invoke(this, normalized);
    }
}
