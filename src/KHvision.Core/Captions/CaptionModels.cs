namespace KHvision.Core.Captions;

/// <summary>
/// Helper puro per la normalizzazione sicura dei codici lingua ISO-639-1 (o "auto") usati dal trascrittore.
/// </summary>
public static class CaptionLanguageHelper
{
    public const string AutoLanguage = "auto";

    /// <summary>
    /// Normalizza un codice lingua (es. "IT", "it-IT", "en_US", "auto") in minuscolo ISO-639-1 o "auto".
    /// </summary>
    public static string NormalizeSourceLanguage(string? language)
    {
        return NormalizeOptionalLanguage(language) ?? AutoLanguage;
    }

    /// <summary>
    /// Normalizza un override lingua opzionale: restituisce null se vuoto o non valido, altrimenti "auto" o codice ISO-639-1 minuscolo.
    /// </summary>
    public static string? NormalizeOptionalLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return null;
        }

        string trimmed = language.Trim().ToLowerInvariant();
        if (string.Equals(trimmed, AutoLanguage, StringComparison.Ordinal))
        {
            return AutoLanguage;
        }

        int sepIndex = trimmed.IndexOfAny(['-', '_']);
        string primary = sepIndex >= 0 ? trimmed[..sepIndex] : trimmed;

        if (primary.Length == 2 && char.IsAsciiLetterLower(primary[0]) && char.IsAsciiLetterLower(primary[1]))
        {
            return primary;
        }

        return null;
    }

    internal static List<string> NormalizeStringList(IEnumerable<string>? items, int maxItems = 200)
    {
        if (items is null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string? raw in items)
        {
            string trimmed = (raw ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                result.Add(trimmed);
                if (result.Count >= maxItems)
                {
                    break;
                }
            }
        }

        return result;
    }
}

/// <summary>
/// Descrittore immutabile di un modello GGML scaricabile on-demand per Offline Live Captions.
/// </summary>
public sealed record CaptionModelDescriptor(
    string Id,
    string DisplayName,
    string FileName,
    int ApproximateSizeMb,
    string Sha256,
    string DownloadUrl,
    bool IsMultilingual,
    string RecommendedProfile);

/// <summary>
/// Catalogo statico iniziale dei modelli Whisper GGML supportati da KHvision.
/// </summary>
public static class CaptionModelCatalog
{
    public const string BaseQ51Id = "ggml-base-q5_1";
    public const string SmallQ51Id = "ggml-small-q5_1";
    public const string DefaultModelId = BaseQ51Id;

    public static CaptionModelDescriptor BaseQ51 { get; } = new(
        Id: BaseQ51Id,
        DisplayName: "Whisper Base (q5_1)",
        FileName: "ggml-base-q5_1.bin",
        ApproximateSizeMb: 60,
        Sha256: "422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898",
        DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base-q5_1.bin",
        IsMultilingual: true,
        RecommendedProfile: "Lightweight CPU");

    public static CaptionModelDescriptor SmallQ51 { get; } = new(
        Id: SmallQ51Id,
        DisplayName: "Whisper Small (q5_1)",
        FileName: "ggml-small-q5_1.bin",
        ApproximateSizeMb: 190,
        // Verified from official HuggingFace LFS pointer (ggerganov/whisper.cpp -> ggml-small-q5_1.bin, 190,085,487 bytes).
        Sha256: "ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb",
        DownloadUrl: "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin",
        IsMultilingual: true,
        RecommendedProfile: "High Accuracy Multilingual");

    public static IReadOnlyList<CaptionModelDescriptor> All { get; } =
    [
        BaseQ51,
        SmallQ51
    ];

    public static CaptionModelDescriptor? FindById(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        string trimmed = modelId.Trim();
        for (int i = 0; i < All.Count; i++)
        {
            if (string.Equals(All[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return All[i];
            }
        }

        return null;
    }

    public static CaptionModelDescriptor ResolveOrDefault(string? modelId) =>
        FindById(modelId) ?? BaseQ51;
}

/// <summary>
/// Impostazioni persistenti di macchina per Offline Live Captions salvate in settings.json.
/// </summary>
public sealed class CaptionsSettings
{
    public const int MinCpuThreads = 0;
    public const int MaxCpuThreads = 64;
    public const double DefaultAutoClearSilenceSec = 6.0;
    public const double MinAutoClearSilenceSec = 1.0;
    public const double MaxAutoClearSilenceSec = 30.0;
    public const int DefaultMaxCharsPerLine = 42;
    public const int MinMaxCharsPerLine = 24;
    public const int MaxMaxCharsPerLine = 64;
    public const int DefaultMaxLines = 2;
    public const int MinMaxLines = 1;
    public const int MaxMaxLines = 3;
    public const double DefaultFontScale = 1.0;
    public const double MinFontScale = 0.7;
    public const double MaxFontScale = 1.8;
    public const double DefaultBackgroundOpacity = 0.72;
    public const double MinBackgroundOpacity = 0.0;
    public const double MaxBackgroundOpacity = 1.0;

    public string SelectedModelId { get; set; } = CaptionModelCatalog.DefaultModelId;
    public string SourceLanguage { get; set; } = CaptionLanguageHelper.AutoLanguage;
    public bool TranslateToEnglish { get; set; }
    public CaptionOperatingMode OperatingMode { get; set; } = CaptionOperatingMode.LiveAndVideos;
    public CaptionAudioSourceMode AudioSourceMode { get; set; } = CaptionAudioSourceMode.DedicatedInputDevice;
    public string? DedicatedInputDeviceId { get; set; }
    public CaptionInferenceMode InferenceMode { get; set; } = CaptionInferenceMode.AutoGpuFallbackCpu;
    public int CpuThreads { get; set; }
    public double AutoClearSilenceSec { get; set; } = DefaultAutoClearSilenceSec;
    public int MaxCharsPerLine { get; set; } = DefaultMaxCharsPerLine;
    public int MaxLines { get; set; } = DefaultMaxLines;
    public CaptionPositionPreset PositionPreset { get; set; } = CaptionPositionPreset.AutoAvoidLowerThird;
    public double FontScale { get; set; } = DefaultFontScale;
    public double BackgroundOpacity { get; set; } = DefaultBackgroundOpacity;
    public bool ShowOnStageMonitor { get; set; } = true;
    public List<string> CustomHallucinationPhrases { get; set; } = [];

    /// <summary>
    /// Normalizza in modo idempotente tutti i valori e applica i clamp di sicurezza broadcast.
    /// </summary>
    public CaptionsSettings Normalize()
    {
        SelectedModelId = string.IsNullOrWhiteSpace(SelectedModelId)
            ? CaptionModelCatalog.DefaultModelId
            : SelectedModelId.Trim();

        SourceLanguage = CaptionLanguageHelper.NormalizeSourceLanguage(SourceLanguage);

        if (!Enum.IsDefined(OperatingMode))
        {
            OperatingMode = CaptionOperatingMode.LiveAndVideos;
        }

        if (!Enum.IsDefined(AudioSourceMode))
        {
            AudioSourceMode = CaptionAudioSourceMode.DedicatedInputDevice;
        }

        DedicatedInputDeviceId = string.IsNullOrWhiteSpace(DedicatedInputDeviceId)
            ? null
            : DedicatedInputDeviceId.Trim();

        if (!Enum.IsDefined(InferenceMode))
        {
            InferenceMode = CaptionInferenceMode.AutoGpuFallbackCpu;
        }

        CpuThreads = Math.Clamp(CpuThreads, MinCpuThreads, MaxCpuThreads);

        AutoClearSilenceSec = double.IsNaN(AutoClearSilenceSec) || double.IsInfinity(AutoClearSilenceSec)
            ? DefaultAutoClearSilenceSec
            : Math.Clamp(AutoClearSilenceSec, MinAutoClearSilenceSec, MaxAutoClearSilenceSec);

        MaxCharsPerLine = Math.Clamp(MaxCharsPerLine, MinMaxCharsPerLine, MaxMaxCharsPerLine);
        MaxLines = Math.Clamp(MaxLines, MinMaxLines, MaxMaxLines);

        if (!Enum.IsDefined(PositionPreset))
        {
            PositionPreset = CaptionPositionPreset.AutoAvoidLowerThird;
        }

        FontScale = double.IsNaN(FontScale) || double.IsInfinity(FontScale)
            ? DefaultFontScale
            : Math.Clamp(FontScale, MinFontScale, MaxFontScale);

        BackgroundOpacity = double.IsNaN(BackgroundOpacity) || double.IsInfinity(BackgroundOpacity)
            ? DefaultBackgroundOpacity
            : Math.Clamp(BackgroundOpacity, MinBackgroundOpacity, MaxBackgroundOpacity);

        CustomHallucinationPhrases = CaptionLanguageHelper.NormalizeStringList(CustomHallucinationPhrases);

        return this;
    }

    public CaptionsSettings Clone() => new()
    {
        SelectedModelId = SelectedModelId,
        SourceLanguage = SourceLanguage,
        TranslateToEnglish = TranslateToEnglish,
        OperatingMode = OperatingMode,
        AudioSourceMode = AudioSourceMode,
        DedicatedInputDeviceId = DedicatedInputDeviceId,
        InferenceMode = InferenceMode,
        CpuThreads = CpuThreads,
        AutoClearSilenceSec = AutoClearSilenceSec,
        MaxCharsPerLine = MaxCharsPerLine,
        MaxLines = MaxLines,
        PositionPreset = PositionPreset,
        FontScale = FontScale,
        BackgroundOpacity = BackgroundOpacity,
        ShowOnStageMonitor = ShowOnStageMonitor,
        CustomHallucinationPhrases = CustomHallucinationPhrases is null
            ? []
            : new List<string>(CustomHallucinationPhrases)
    };
}

/// <summary>
/// Override opzionali per singolo progetto evento (.khv) per Offline Live Captions.
/// </summary>
public sealed class ProjectCaptionsOverrides
{
    public string? SourceLanguage { get; set; }
    public bool? TranslateToEnglish { get; set; }
    public CaptionPositionPreset? PositionPreset { get; set; }

    /// <summary>
    /// Nomi di relatori o termini tecnici passati come prompt hint al trascrittore (Step 8B).
    /// </summary>
    public List<string>? CustomGlossary { get; set; }

    public ProjectCaptionsOverrides Normalize()
    {
        SourceLanguage = CaptionLanguageHelper.NormalizeOptionalLanguage(SourceLanguage);

        if (PositionPreset.HasValue && !Enum.IsDefined(PositionPreset.Value))
        {
            PositionPreset = null;
        }

        if (CustomGlossary is not null)
        {
            CustomGlossary = CaptionLanguageHelper.NormalizeStringList(CustomGlossary);
        }

        return this;
    }
}

/// <summary>
/// Segmento testuale immutabile emesso dal trascrittore locale.
/// </summary>
public sealed record CaptionSegment(
    Guid Id,
    string Text,
    string? TranslatedText,
    string? DetectedLanguage,
    bool IsFinal,
    float Confidence,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Snapshot immutabile pronto per il rendering D3D11, UI operatore e Stage Monitor.
/// </summary>
public sealed record CaptionDisplayState(
    bool IsOnAir,
    bool IsPanicMuted,
    CaptionPipelineStatus Status,
    string Line1,
    string Line2,
    string? DetectedLanguage,
    bool IsTranslated,
    long SequenceNumber,
    DateTimeOffset UpdatedAtUtc,
    DateTimeOffset? ExpiresAtUtc,
    string? LastError,
    string Line3 = "")
{
    public bool HasVisibleText =>
        !string.IsNullOrWhiteSpace(Line1) ||
        !string.IsNullOrWhiteSpace(Line2) ||
        !string.IsNullOrWhiteSpace(Line3);

    public static CaptionDisplayState CreateInitial(DateTimeOffset updatedAtUtc) => new(
        IsOnAir: false,
        IsPanicMuted: false,
        Status: CaptionPipelineStatus.Disabled,
        Line1: string.Empty,
        Line2: string.Empty,
        DetectedLanguage: null,
        IsTranslated: false,
        SequenceNumber: 0,
        UpdatedAtUtc: updatedAtUtc,
        ExpiresAtUtc: null,
        LastError: null,
        Line3: string.Empty);
}

/// <summary>
/// Evento immutabile leggero destinato ai sink di distribuzione live (Step 8D QR / LAN).
/// </summary>
public sealed record CaptionBroadcastEvent(
    long SequenceNumber,
    DateTimeOffset TimestampUtc,
    string? SourceLanguage,
    string Text,
    string? TranslatedText,
    bool IsFinal,
    bool IsCleared);

/// <summary>
/// Snapshot leggero e zero-allocazione della telemetria runtime della pipeline Offline Live Captions,
/// letto dal timer UI (~250 ms) senza eventi ad alta frequenza.
/// </summary>
public readonly record struct CaptionRuntimeTelemetry(
    double InputLevelDb,
    bool IsSpeechActive,
    int LastInferenceMs,
    long DroppedAudioSamples,
    long DroppedWorkerChunks,
    string ActiveBackend = "",
    CaptionPlaybackMode PlaybackMode = CaptionPlaybackMode.Live,
    string? ActiveSyncSourceName = null,
    string? ActivePreRenderSummary = null,
    double? ActivePreRenderProgress01 = null,
    CaptionOperatingMode OperatingMode = CaptionOperatingMode.LiveAndVideos,
    bool IsWorkerRunning = false)
{
    public const double SilenceFloorDb = -96.0;

    public static CaptionRuntimeTelemetry Empty { get; } = new(
        InputLevelDb: SilenceFloorDb,
        IsSpeechActive: false,
        LastInferenceMs: 0,
        DroppedAudioSamples: 0,
        DroppedWorkerChunks: 0,
        ActiveBackend: string.Empty,
        PlaybackMode: CaptionPlaybackMode.Live,
        ActiveSyncSourceName: null,
        ActivePreRenderSummary: null,
        ActivePreRenderProgress01: null,
        OperatingMode: CaptionOperatingMode.LiveAndVideos,
        IsWorkerRunning: false);
}
