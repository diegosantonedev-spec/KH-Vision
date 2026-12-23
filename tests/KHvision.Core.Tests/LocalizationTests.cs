using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.Json;
using System.Text.RegularExpressions;
using KHvision.Core.Cues;
using KHvision.Core.Localization;
using KHvision.Core.Models;
using Xunit;

namespace KHvision.Core.Tests;

public sealed partial class LocalizationTests
{
    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    [Theory]
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData("   ", "en")]
    [InlineData("en", "en")]
    [InlineData("EN", "en")]
    [InlineData("EN-us", "en")]
    [InlineData("it", "it")]
    [InlineData("IT", "it")]
    [InlineData("it-IT", "it")]
    [InlineData(" it-CH ", "it")]
    [InlineData("de", "en")]
    [InlineData("fr-FR", "en")]
    [InlineData("unknown", "en")]
    public void SupportedLanguages_Normalize_ReturnsExpectedCode(string? input, string expected)
    {
        Assert.Equal(expected, SupportedLanguages.Normalize(input));
    }

    [Fact]
    public void ResxResources_EnglishAndItalian_HaveExactKeyValueAndPlaceholderParity()
    {
        var resourceManager = new ResourceManager(
            "KHvision.Core.Localization.Strings",
            typeof(LocalizationService).Assembly);

        ResourceSet? enSet = resourceManager.GetResourceSet(
            CultureInfo.InvariantCulture,
            createIfNotExists: true,
            tryParents: false);
        ResourceSet? itSet = resourceManager.GetResourceSet(
            CultureInfo.GetCultureInfo(SupportedLanguages.Italian),
            createIfNotExists: true,
            tryParents: false);

        Assert.NotNull(enSet);
        Assert.NotNull(itSet);

        Dictionary<string, string?> enEntries = ReadResourceSet(enSet!);
        Dictionary<string, string?> itEntries = ReadResourceSet(itSet!);

        Assert.NotEmpty(enEntries);
        Assert.NotEmpty(itEntries);

        // 1. Stesso insieme esatto di chiavi
        List<string> missingInIt = enEntries.Keys.Except(itEntries.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();
        List<string> extraInIt = itEntries.Keys.Except(enEntries.Keys, StringComparer.Ordinal).OrderBy(k => k).ToList();

        Assert.True(
            missingInIt.Count == 0,
            $"Chiavi presenti in Strings.resx (EN) ma mancanti in Strings.it.resx (IT): {string.Join(", ", missingInIt)}");
        Assert.True(
            extraInIt.Count == 0,
            $"Chiavi presenti in Strings.it.resx (IT) ma mancanti in Strings.resx (EN): {string.Join(", ", extraInIt)}");

        // 2. Nessun valore nullo o vuoto/whitespace + parità esatta dei placeholder {0}, {1}, ...
        foreach ((string key, string? enValue) in enEntries)
        {
            Assert.False(string.IsNullOrWhiteSpace(enValue), $"Valore EN nullo o vuoto per chiave '{key}'.");

            string? itValue = itEntries[key];
            Assert.False(string.IsNullOrWhiteSpace(itValue), $"Valore IT nullo o vuoto per chiave '{key}'.");

            string[] enPlaceholders = ExtractFormatPlaceholders(enValue!);
            string[] itPlaceholders = ExtractFormatPlaceholders(itValue!);

            Assert.True(
                enPlaceholders.SequenceEqual(itPlaceholders),
                $"Placeholder diversi per chiave '{key}': EN=[{string.Join(", ", enPlaceholders)}] vs IT=[{string.Join(", ", itPlaceholders)}]");
        }
    }

    [Fact]
    public void LocalizationService_SetLanguage_SwitchesRuntimeStringsAndEmitsNotifications()
    {
        CultureInfo? originalDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        CultureInfo originalCurrentUi = CultureInfo.CurrentUICulture;
        try
        {
            var service = new LocalizationService();
            var changedProps = new List<string?>();
            var changedLanguages = new List<string>();

            service.PropertyChanged += (_, args) => changedProps.Add(args.PropertyName);
            service.LanguageChanged += (_, lang) => changedLanguages.Add(lang);

            // Default: English
            Assert.Equal("en", service.CurrentLanguage);
            Assert.Equal("SETTINGS", service["Main_SettingsButton"]);
            Assert.Equal("Close", service.Get("Common_Close"));
            Assert.Equal("NEXT: Intro", service.Format("Stage_NextCue", "Intro"));

            // Switch to Italian
            service.SetLanguage("it-IT");

            Assert.Equal("it", service.CurrentLanguage);
            Assert.Equal("it", service.CurrentCulture.TwoLetterISOLanguageName);
            Assert.Equal("IMPOSTAZIONI", service["Main_SettingsButton"]);
            Assert.Equal("Chiudi", service.Get("Common_Close"));
            Assert.Equal("PROSSIMO: Intro", service.Format("Stage_NextCue", "Intro"));
            Assert.Contains("Item[]", changedProps);
            Assert.Contains(nameof(LocalizationService.CurrentLanguage), changedProps);
            Assert.Equal(["it"], changedLanguages);

            // Switch back to English via unknown fallback code
            changedProps.Clear();
            changedLanguages.Clear();
            service.SetLanguage("de-DE");

            Assert.Equal("en", service.CurrentLanguage);
            Assert.Equal("SETTINGS", service["Main_SettingsButton"]);
            Assert.Contains("Item[]", changedProps);
            Assert.Contains(nameof(LocalizationService.CurrentLanguage), changedProps);
            Assert.Equal(["en"], changedLanguages);

            // Missing key fallback: mai eccezioni
            Assert.Equal("NonExistent_Test_Key", service["NonExistent_Test_Key"]);
            Assert.Equal(string.Empty, service[string.Empty]);
        }
        finally
        {
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUi;
            CultureInfo.CurrentUICulture = originalCurrentUi;
        }
    }

    [Fact]
    public void AppSettings_UiLanguage_LegacyJsonDefaultsToEnglish_AndRoundTripsItalian()
    {
        // JSON legacy privo della chiave uiLanguage
        const string legacyJson = """
            {
              "Video": {
                "TargetFps": 50,
                "CanvasPreset": "1920x1080"
              },
              "Audio": {
                "LimiterCeilingDb": -1.0,
                "DefaultAfvEnabled": true
              }
            }
            """;

        AppSettings? legacy = JsonSerializer.Deserialize<AppSettings>(legacyJson, SettingsJsonOptions);
        Assert.NotNull(legacy);
        legacy!.Normalize();
        Assert.Equal(SupportedLanguages.English, legacy.UiLanguage);

        // Round-trip con "it"
        AppSettings italianSettings = AppSettings.CreateDefault();
        italianSettings.UiLanguage = "it-IT";
        italianSettings.Normalize();
        Assert.Equal(SupportedLanguages.Italian, italianSettings.UiLanguage);

        string serialized = JsonSerializer.Serialize(italianSettings, SettingsJsonOptions);
        Assert.Contains("\"UiLanguage\": \"it\"", serialized, StringComparison.Ordinal);

        AppSettings? restored = JsonSerializer.Deserialize<AppSettings>(serialized, SettingsJsonOptions);
        Assert.NotNull(restored);
        restored!.Normalize();
        Assert.Equal(SupportedLanguages.Italian, restored.UiLanguage);

        // Codice non supportato in JSON -> fallback "en"
        const string unsupportedJson = """{ "uiLanguage": "fr-FR" }""";
        AppSettings? fallback = JsonSerializer.Deserialize<AppSettings>(unsupportedJson, SettingsJsonOptions);
        Assert.NotNull(fallback);
        fallback!.Normalize();
        Assert.Equal(SupportedLanguages.English, fallback.UiLanguage);
    }

    [Fact]
    public void ShowCueSheet_DefaultName_FollowsCurrentLanguageForNewSheetsOnly()
    {
        string previousLanguage = LocalizationService.Instance.CurrentLanguage;
        CultureInfo? originalDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        CultureInfo originalCurrentUi = CultureInfo.CurrentUICulture;
        try
        {
            LocalizationService.Instance.SetLanguage("en");
            var englishSheet = new ShowCueSheet();
            Assert.Equal("Main Cue Sheet", englishSheet.Name);
            Assert.True(ShowCueSheet.IsDefaultName(englishSheet.Name));

            LocalizationService.Instance.SetLanguage("it");
            var italianSheet = new ShowCueSheet();
            Assert.Equal("Scaletta Principale", italianSheet.Name);
            Assert.True(ShowCueSheet.IsDefaultName(italianSheet.Name));

            // Una scaletta già esistente mantiene il proprio nome invariato
            Assert.Equal("Main Cue Sheet", englishSheet.Name);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage(previousLanguage);
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUi;
            CultureInfo.CurrentUICulture = originalCurrentUi;
        }
    }

    [Fact]
    public void WebRemoteStateSnapshot_UiLanguage_DefaultsToEnglishAndSerializesCamelCase()
    {
        Assert.Equal(SupportedLanguages.English, WebRemoteStateSnapshot.Empty.UiLanguage);

        string emptyJson = JsonSerializer.Serialize(WebRemoteStateSnapshot.Empty);
        Assert.Contains("\"uiLanguage\":\"en\"", emptyJson, StringComparison.Ordinal);

        WebRemoteStateSnapshot italianSnapshot = WebRemoteStateSnapshot.Empty with
        {
            Version = 42,
            UiLanguage = SupportedLanguages.Italian
        };
        string itJson = JsonSerializer.Serialize(italianSnapshot);
        Assert.Contains("\"uiLanguage\":\"it\"", itJson, StringComparison.Ordinal);

        WebRemoteStateSnapshot? deserialized = JsonSerializer.Deserialize<WebRemoteStateSnapshot>(itJson);
        Assert.NotNull(deserialized);
        Assert.Equal(SupportedLanguages.Italian, deserialized!.UiLanguage);
    }

    [Fact]
    public void CoreDisplayModels_FollowActiveLanguageWithoutRestart()
    {
        string previousLanguage = LocalizationService.Instance.CurrentLanguage;
        CultureInfo? originalDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
        CultureInfo originalCurrentUi = CultureInfo.CurrentUICulture;
        try
        {
            var primaryMonitor = new MonitorInfo
            {
                Index = 1,
                DeviceName = @"\\.\DISPLAY1",
                X = 0,
                Y = 0,
                Width = 1920,
                Height = 1080,
                Scaling = 1.0,
                IsPrimary = true
            };
            var defaultAudio = new AudioDeviceInfo
            {
                Id = "dev-1",
                Name = "Speakers",
                IsDefault = true,
                SampleRate = 48000,
                Channels = 2
            };
            var autoFormat = new CameraFormatOption("__auto__", 0, 0, 0, "AUTO");

            LocalizationService.Instance.SetLanguage("en");
            Assert.Contains("(Primary)", primaryMonitor.DisplayLabel, StringComparison.Ordinal);
            Assert.Contains("(Default)", defaultAudio.DisplayLabel, StringComparison.Ordinal);
            Assert.Equal("Disabled (Off)", AudioDeviceInfo.Disabled.DisplayLabel);
            Assert.Equal("None — Video Only", AudioCaptureDeviceInfo.None.DisplayLabel);
            Assert.Equal("Auto format", autoFormat.DisplayLabel);

            LocalizationService.Instance.SetLanguage("it");
            Assert.Contains("(Principale)", primaryMonitor.DisplayLabel, StringComparison.Ordinal);
            Assert.Contains("(Predefinito)", defaultAudio.DisplayLabel, StringComparison.Ordinal);
            Assert.Equal("Disabilitato (Off)", AudioDeviceInfo.Disabled.DisplayLabel);
            Assert.Equal("Nessuno — Solo Video", AudioCaptureDeviceInfo.None.DisplayLabel);
            Assert.Equal("Formato automatico", autoFormat.DisplayLabel);
        }
        finally
        {
            LocalizationService.Instance.SetLanguage(previousLanguage);
            CultureInfo.DefaultThreadCurrentUICulture = originalDefaultUi;
            CultureInfo.CurrentUICulture = originalCurrentUi;
        }
    }

    private static Dictionary<string, string?> ReadResourceSet(ResourceSet set)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in set)
        {
            if (entry.Key is string key)
            {
                result[key] = entry.Value as string;
            }
        }

        return result;
    }

    private static string[] ExtractFormatPlaceholders(string value)
    {
        // Rimuove eventuali graffe escaped {{ e }} prima di estrarre i segnaposto {0}, {1:0.0}, ecc.
        string stripped = value.Replace("{{", string.Empty, StringComparison.Ordinal)
                               .Replace("}}", string.Empty, StringComparison.Ordinal);

        return PlaceholderRegex()
            .Matches(stripped)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
    }

    [GeneratedRegex(@"\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}")]
    private static partial Regex PlaceholderRegex();
}
