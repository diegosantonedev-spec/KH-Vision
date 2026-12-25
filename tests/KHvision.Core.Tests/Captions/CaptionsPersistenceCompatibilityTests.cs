using System.Text.Json;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Models;
using Xunit;

namespace KHvision.Core.Tests.Captions;

public sealed class CaptionsPersistenceCompatibilityTests
{
    [Fact]
    public void LegacySettingsJson_WithoutCaptionsSection_DeserializesWithSafeDefaults()
    {
        const string legacySettingsJson = """
            {
              "Video": {
                "TargetFps": 50,
                "CanvasPreset": "1920x1080",
                "EscClosesOutput": true
              },
              "Audio": {
                "LimiterCeilingDb": -1.0,
                "DefaultAfvEnabled": true
              },
              "UiLanguage": "it"
            }
            """;

        AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(
            legacySettingsJson,
            AppSettings.JsonSerializerOptions);

        Assert.NotNull(loaded);
        loaded!.Normalize();

        Assert.NotNull(loaded.Captions);
        Assert.Equal(CaptionModelCatalog.DefaultModelId, loaded.Captions.SelectedModelId);
        Assert.Equal(CaptionLanguageHelper.AutoLanguage, loaded.Captions.SourceLanguage);
        Assert.False(loaded.Captions.TranslateToEnglish);
        Assert.Equal(CaptionOperatingMode.LiveAndVideos, loaded.Captions.OperatingMode);
        Assert.Equal(CaptionAudioSourceMode.DedicatedInputDevice, loaded.Captions.AudioSourceMode);
        Assert.Null(loaded.Captions.DedicatedInputDeviceId);
        Assert.Equal(CaptionInferenceMode.AutoGpuFallbackCpu, loaded.Captions.InferenceMode);
        Assert.Equal(0, loaded.Captions.CpuThreads);
        Assert.Equal(6.0, loaded.Captions.AutoClearSilenceSec);
        Assert.Equal(42, loaded.Captions.MaxCharsPerLine);
        Assert.Equal(2, loaded.Captions.MaxLines);
        Assert.Equal(CaptionPositionPreset.AutoAvoidLowerThird, loaded.Captions.PositionPreset);
        Assert.Equal(1.0, loaded.Captions.FontScale);
        Assert.Equal(0.72, loaded.Captions.BackgroundOpacity);
        Assert.True(loaded.Captions.ShowOnStageMonitor);
        Assert.Empty(loaded.Captions.CustomHallucinationPhrases);
    }

    [Fact]
    public void LegacyProjectJson_WithoutProjectOrCueCaptions_DeserializesCleanly()
    {
        const string legacyProjectJson = """
            {
              "SchemaVersion": 1,
              "ProjectName": "Evento Legacy",
              "ShowCueSheet": {
                "Name": "Main Cue Sheet",
                "Cues": [
                  {
                    "Number": "1",
                    "Type": "Standard",
                    "Title": "Apertura",
                    "Video": {
                      "TargetSourceId": "cam-1",
                      "Transition": "Cut"
                    }
                  }
                ]
              },
              "Sources": []
            }
            """;

        ProjectDocument? doc = JsonSerializer.Deserialize<ProjectDocument>(
            legacyProjectJson,
            ProjectDocument.JsonSerializerOptions);

        Assert.NotNull(doc);
        Assert.Null(doc!.Captions);
        Assert.NotNull(doc.ShowCueSheet);
        doc.ShowCueSheet!.Normalize();

        CueItem cue = Assert.Single(doc.ShowCueSheet.Cues);
        Assert.Null(cue.Captions);

        // When null, Captions is omitted from serialized JSON
        string reserialized = JsonSerializer.Serialize(doc, ProjectDocument.JsonSerializerOptions);
        Assert.DoesNotContain("\"Captions\"", reserialized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppSettings_Captions_FullRoundTripAndCloneIsolation()
    {
        AppSettings original = AppSettings.CreateDefault();
        original.Captions = new CaptionsSettings
        {
            SelectedModelId = CaptionModelCatalog.SmallQ51Id,
            SourceLanguage = "IT-it",
            TranslateToEnglish = true,
            AudioSourceMode = CaptionAudioSourceMode.ProgramPreBgm,
            DedicatedInputDeviceId = "  wasapi-mic-1  ",
            InferenceMode = CaptionInferenceMode.AutoGpuFallbackCpu,
            CpuThreads = 6,
            AutoClearSilenceSec = 8.5,
            MaxCharsPerLine = 48,
            MaxLines = 3,
            PositionPreset = CaptionPositionPreset.TopSafeArea,
            FontScale = 1.25,
            BackgroundOpacity = 0.85,
            ShowOnStageMonitor = false,
            CustomHallucinationPhrases = ["  prova audio ", "PROVA AUDIO", "sigla"]
        };
        original.Normalize();

        // Clone must be deep-copied (mutating clone list must not mutate original)
        AppSettings cloned = original.Clone();
        cloned.Captions.CustomHallucinationPhrases.Add("extra");
        Assert.Equal(2, original.Captions.CustomHallucinationPhrases.Count);

        string json = JsonSerializer.Serialize(original, AppSettings.JsonSerializerOptions);
        Assert.Contains("\"ProgramPreBgm\"", json, StringComparison.Ordinal);
        Assert.Contains("\"AutoGpuFallbackCpu\"", json, StringComparison.Ordinal);
        Assert.Contains("\"TopSafeArea\"", json, StringComparison.Ordinal);

        AppSettings? restored = JsonSerializer.Deserialize<AppSettings>(json, AppSettings.JsonSerializerOptions);
        Assert.NotNull(restored);
        restored!.Normalize();

        Assert.Equal(CaptionModelCatalog.SmallQ51Id, restored.Captions.SelectedModelId);
        Assert.Equal("it", restored.Captions.SourceLanguage);
        Assert.True(restored.Captions.TranslateToEnglish);
        Assert.Equal(CaptionAudioSourceMode.ProgramPreBgm, restored.Captions.AudioSourceMode);
        Assert.Equal("wasapi-mic-1", restored.Captions.DedicatedInputDeviceId);
        Assert.Equal(CaptionInferenceMode.AutoGpuFallbackCpu, restored.Captions.InferenceMode);
        Assert.Equal(6, restored.Captions.CpuThreads);
        Assert.Equal(8.5, restored.Captions.AutoClearSilenceSec);
        Assert.Equal(48, restored.Captions.MaxCharsPerLine);
        Assert.Equal(3, restored.Captions.MaxLines);
        Assert.Equal(CaptionPositionPreset.TopSafeArea, restored.Captions.PositionPreset);
        Assert.Equal(1.25, restored.Captions.FontScale);
        Assert.Equal(0.85, restored.Captions.BackgroundOpacity);
        Assert.False(restored.Captions.ShowOnStageMonitor);
        Assert.Equal(["prova audio", "sigla"], restored.Captions.CustomHallucinationPhrases);
    }

    [Fact]
    public void ProjectDocument_AndCueItem_Captions_FullRoundTripPreservesGlossaryAndActions()
    {
        var original = new ProjectDocument
        {
            SchemaVersion = 2,
            ProjectName = "Congresso Live Captions",
            Captions = new ProjectCaptionsOverrides
            {
                SourceLanguage = "ES",
                TranslateToEnglish = true,
                PositionPreset = CaptionPositionPreset.BottomSafeArea,
                CustomGlossary = ["  Mario Rossi  ", "KHvision", "mario rossi", "  "]
            },
            ShowCueSheet = new ShowCueSheet
            {
                Name = "Sessione",
                Cues =
                [
                    new CueItem
                    {
                        Number = "1",
                        Title = "Attiva Sottotitoli",
                        Captions = new CueCaptionsAction
                        {
                            Mode = CueCaptionsMode.OnAir,
                            SourceLanguageOverride = "EN-us",
                            TranslateToEnglishOverride = false
                        }
                    },
                    new CueItem
                    {
                        Number = "2",
                        Title = "Panic Clear Sottotitoli",
                        Captions = new CueCaptionsAction
                        {
                            Mode = CueCaptionsMode.PanicClear
                        }
                    }
                ]
            }
        };

        original.Captions.Normalize();
        original.ShowCueSheet.Normalize();

        string json = JsonSerializer.Serialize(original, ProjectDocument.JsonSerializerOptions);
        Assert.Contains("\"BottomSafeArea\"", json, StringComparison.Ordinal);
        Assert.Contains("\"OnAir\"", json, StringComparison.Ordinal);
        Assert.Contains("\"PanicClear\"", json, StringComparison.Ordinal);

        ProjectDocument? restored = JsonSerializer.Deserialize<ProjectDocument>(
            json,
            ProjectDocument.JsonSerializerOptions);

        Assert.NotNull(restored);
        restored!.Captions = restored.Captions?.Normalize();
        restored.ShowCueSheet = restored.ShowCueSheet?.Normalize();

        Assert.NotNull(restored.Captions);
        Assert.Equal("es", restored.Captions!.SourceLanguage);
        Assert.True(restored.Captions.TranslateToEnglish);
        Assert.Equal(CaptionPositionPreset.BottomSafeArea, restored.Captions.PositionPreset);
        Assert.Equal(["Mario Rossi", "KHvision"], restored.Captions.CustomGlossary);

        Assert.NotNull(restored.ShowCueSheet);
        Assert.Equal(2, restored.ShowCueSheet!.Cues.Count);

        CueCaptionsAction? cue1Captions = restored.ShowCueSheet.Cues[0].Captions;
        Assert.NotNull(cue1Captions);
        Assert.Equal(CueCaptionsMode.OnAir, cue1Captions!.Mode);
        Assert.Equal("en", cue1Captions.SourceLanguageOverride);
        Assert.False(cue1Captions.TranslateToEnglishOverride);

        CueCaptionsAction? cue2Captions = restored.ShowCueSheet.Cues[1].Captions;
        Assert.NotNull(cue2Captions);
        Assert.Equal(CueCaptionsMode.PanicClear, cue2Captions!.Mode);
        Assert.Null(cue2Captions.SourceLanguageOverride);
        Assert.Null(cue2Captions.TranslateToEnglishOverride);
    }

    [Fact]
    public void CaptionsSettings_Normalize_ClampsOutOfRangeValuesAndIsIdempotent()
    {
        var low = new CaptionsSettings
        {
            SelectedModelId = "   ",
            SourceLanguage = "INVALID_999",
            AudioSourceMode = (CaptionAudioSourceMode)99,
            DedicatedInputDeviceId = "   ",
            InferenceMode = (CaptionInferenceMode)99,
            CpuThreads = -5,
            AutoClearSilenceSec = 0.2,
            MaxCharsPerLine = 10,
            MaxLines = 0,
            PositionPreset = (CaptionPositionPreset)99,
            FontScale = 0.1,
            BackgroundOpacity = -0.5,
            CustomHallucinationPhrases = null!
        };

        low.Normalize();

        Assert.Equal(CaptionModelCatalog.DefaultModelId, low.SelectedModelId);
        Assert.Equal("auto", low.SourceLanguage);
        Assert.Equal(CaptionAudioSourceMode.DedicatedInputDevice, low.AudioSourceMode);
        Assert.Null(low.DedicatedInputDeviceId);
        Assert.Equal(CaptionInferenceMode.AutoGpuFallbackCpu, low.InferenceMode);
        Assert.Equal(0, low.CpuThreads);
        Assert.Equal(1.0, low.AutoClearSilenceSec);
        Assert.Equal(24, low.MaxCharsPerLine);
        Assert.Equal(1, low.MaxLines);
        Assert.Equal(CaptionPositionPreset.AutoAvoidLowerThird, low.PositionPreset);
        Assert.Equal(0.7, low.FontScale);
        Assert.Equal(0.0, low.BackgroundOpacity);
        Assert.Empty(low.CustomHallucinationPhrases);

        var high = new CaptionsSettings
        {
            SourceLanguage = "  FR-FR ",
            CpuThreads = 256,
            AutoClearSilenceSec = 999.0,
            MaxCharsPerLine = 200,
            MaxLines = 10,
            FontScale = 5.0,
            BackgroundOpacity = 2.5
        };

        high.Normalize();

        Assert.Equal("fr", high.SourceLanguage);
        Assert.Equal(64, high.CpuThreads);
        Assert.Equal(30.0, high.AutoClearSilenceSec);
        Assert.Equal(64, high.MaxCharsPerLine);
        Assert.Equal(3, high.MaxLines);
        Assert.Equal(1.8, high.FontScale);
        Assert.Equal(1.0, high.BackgroundOpacity);

        // NaN / Infinity safety fallback
        var nanSettings = new CaptionsSettings
        {
            AutoClearSilenceSec = double.NaN,
            FontScale = double.PositiveInfinity,
            BackgroundOpacity = double.NegativeInfinity
        };
        nanSettings.Normalize();
        Assert.Equal(CaptionsSettings.DefaultAutoClearSilenceSec, nanSettings.AutoClearSilenceSec);
        Assert.Equal(CaptionsSettings.DefaultFontScale, nanSettings.FontScale);
        Assert.Equal(CaptionsSettings.DefaultBackgroundOpacity, nanSettings.BackgroundOpacity);

        // Idempotency check
        string firstPass = JsonSerializer.Serialize(high, AppSettings.JsonSerializerOptions);
        high.Normalize();
        string secondPass = JsonSerializer.Serialize(high, AppSettings.JsonSerializerOptions);
        Assert.Equal(firstPass, secondPass);
    }

    [Fact]
    public void CaptionModelCatalog_ContainsBaseAndSmallQ51_AndResolvesDefault()
    {
        Assert.True(CaptionModelCatalog.All.Count >= 2);
        Assert.NotNull(CaptionModelCatalog.FindById("ggml-base-q5_1"));
        Assert.NotNull(CaptionModelCatalog.FindById("ggml-small-q5_1"));
        Assert.Equal(CaptionModelCatalog.BaseQ51, CaptionModelCatalog.ResolveOrDefault("unknown-model"));
        Assert.Equal(CaptionModelCatalog.SmallQ51, CaptionModelCatalog.ResolveOrDefault("GGML-SMALL-Q5_1"));
        Assert.True(CaptionModelCatalog.BaseQ51.IsMultilingual);
        Assert.True(CaptionModelCatalog.SmallQ51.IsMultilingual);
    }

    [Fact]
    public void LegacySettingsJson_WithExplicitCpuOnlyInferenceMode_PreservesCpuOnly()
    {
        const string legacyStringEnum = """
            {
              "Captions": {
                "InferenceMode": "CpuOnly"
              }
            }
            """;

        AppSettings? loadedStr = JsonSerializer.Deserialize<AppSettings>(
            legacyStringEnum,
            AppSettings.JsonSerializerOptions);
        Assert.NotNull(loadedStr);
        loadedStr!.Normalize();
        Assert.Equal(CaptionInferenceMode.CpuOnly, loadedStr.Captions.InferenceMode);

        const string legacyNumericEnum = """
            {
              "Captions": {
                "InferenceMode": 0
              }
            }
            """;

        AppSettings? loadedNum = JsonSerializer.Deserialize<AppSettings>(
            legacyNumericEnum,
            AppSettings.JsonSerializerOptions);
        Assert.NotNull(loadedNum);
        loadedNum!.Normalize();
        Assert.Equal(CaptionInferenceMode.CpuOnly, loadedNum.Captions.InferenceMode);
    }

    [Fact]
    public void OperatingMode_LegacyJsonDefaultsToLiveAndVideos_RoundTripsVideosOnly_AndNormalizesInvalid()
    {
        // 1. Legacy JSON without OperatingMode -> LiveAndVideos
        const string legacyWithoutOperatingMode = """
            {
              "Captions": {
                "SelectedModelId": "ggml-base-q5_1",
                "SourceLanguage": "it",
                "AudioSourceMode": "ProgramPreBgm"
              }
            }
            """;

        AppSettings? legacy = JsonSerializer.Deserialize<AppSettings>(
            legacyWithoutOperatingMode,
            AppSettings.JsonSerializerOptions);
        Assert.NotNull(legacy);
        legacy!.Normalize();
        Assert.Equal(CaptionOperatingMode.LiveAndVideos, legacy.Captions.OperatingMode);

        // 2. Round-trip VideosOnly + Clone isolation
        AppSettings original = AppSettings.CreateDefault();
        original.Captions.OperatingMode = CaptionOperatingMode.VideosOnly;
        original.Normalize();

        AppSettings cloned = original.Clone();
        Assert.Equal(CaptionOperatingMode.VideosOnly, cloned.Captions.OperatingMode);

        string json = JsonSerializer.Serialize(original, AppSettings.JsonSerializerOptions);
        Assert.Contains("\"VideosOnly\"", json, StringComparison.Ordinal);

        AppSettings? restored = JsonSerializer.Deserialize<AppSettings>(json, AppSettings.JsonSerializerOptions);
        Assert.NotNull(restored);
        restored!.Normalize();
        Assert.Equal(CaptionOperatingMode.VideosOnly, restored.Captions.OperatingMode);

        // 3. Invalid enum value -> safe fallback to LiveAndVideos
        var invalid = new CaptionsSettings
        {
            OperatingMode = (CaptionOperatingMode)999
        };
        invalid.Normalize();
        Assert.Equal(CaptionOperatingMode.LiveAndVideos, invalid.OperatingMode);
    }
}
