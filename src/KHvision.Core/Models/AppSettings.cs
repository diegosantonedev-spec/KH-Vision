using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Captions;
using KHvision.Core.Localization;

namespace KHvision.Core.Models;

/// <summary>
/// Impostazioni persistenti di macchina salvate in %AppData%\KHvision\settings.json.
/// Separate dai file progetto evento (.khv.json).
/// SICUREZZA: NON contiene mai PIN né cookie di sessione kht_sid (restano solo in RAM).
/// </summary>
public sealed class AppSettings
{
    public const string Canvas1080p = "1920x1080";
    public const string Canvas720p = "1280x720";

    /// <summary>
    /// Opzioni JSON canoniche per serializzazione e deserializzazione retrocompatibile di settings.json.
    /// Enum serializzati come stringhe leggibili (accettano anche valori numerici in lettura).
    /// </summary>
    public static JsonSerializerOptions JsonSerializerOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public VideoAppSettings Video { get; set; } = new();
    public AudioAppSettings Audio { get; set; } = new();
    public KhTimerAppSettings KhTimer { get; set; } = new();
    public GeneralAppSettings General { get; set; } = new();
    public StageMonitorConfig StageMonitor { get; set; } = new();
    public WebRemoteSettings WebRemote { get; set; } = new();
    public CaptionsSettings Captions { get; set; } = new();

    /// <summary>
    /// Lingua dell'interfaccia utente ("en" predefinito, "it" Italiano).
    /// </summary>
    public string UiLanguage { get; set; } = SupportedLanguages.English;

    /// <summary>
    /// Esegue una sola verifica silenziosa in background all'avvio di KHvision (default: true).
    /// </summary>
    public bool CheckUpdatesOnStartup { get; set; } = true;

    /// <summary>
    /// Include gli aggiornamenti del canale Beta opzionale (default: false).
    /// Le versioni Beta imposte da min_version restano comunque obbligatorie.
    /// </summary>
    public bool IncludeBetaUpdates { get; set; }

    /// <summary>
    /// Identificativi degli avvisi operativi con show_once == true già chiusi dall'operatore.
    /// </summary>
    public List<string> DismissedNoticeIds { get; set; } = [];

    public static AppSettings CreateDefault() => new();

    public AppSettings Normalize()
    {
        Video ??= new VideoAppSettings();
        Audio ??= new AudioAppSettings();
        KhTimer ??= new KhTimerAppSettings();
        General ??= new GeneralAppSettings();
        StageMonitor ??= new StageMonitorConfig();
        StageMonitor.Normalize();
        WebRemote ??= new WebRemoteSettings();
        WebRemote.Normalize();
        Captions ??= new CaptionsSettings();
        Captions.Normalize();
        UiLanguage = SupportedLanguages.Normalize(UiLanguage);

        Video.TargetFps = Video.TargetFps == 60 ? 60 : 50;
        Video.CanvasPreset = string.Equals(Video.CanvasPreset, Canvas720p, StringComparison.OrdinalIgnoreCase)
            ? Canvas720p
            : Canvas1080p;
        Video.PreferredMonitorName = string.IsNullOrWhiteSpace(Video.PreferredMonitorName)
            ? null
            : Video.PreferredMonitorName.Trim();

        Audio.DefaultMasterDeviceId = string.IsNullOrWhiteSpace(Audio.DefaultMasterDeviceId)
            ? null
            : Audio.DefaultMasterDeviceId.Trim();
        Audio.DefaultCueDeviceId = string.IsNullOrWhiteSpace(Audio.DefaultCueDeviceId)
            ? null
            : Audio.DefaultCueDeviceId.Trim();
        Audio.LimiterCeilingDb = NormalizeLimiterCeilingDb(Audio.LimiterCeilingDb);

        KhTimer.ServerUrl = string.IsNullOrWhiteSpace(KhTimer.ServerUrl)
            ? string.Empty
            : KhTimer.ServerUrl.Trim();

        General.DefaultProjectsFolder = string.IsNullOrWhiteSpace(General.DefaultProjectsFolder)
            ? null
            : General.DefaultProjectsFolder.Trim();

        DismissedNoticeIds ??= [];
        if (DismissedNoticeIds.Count > 0)
        {
            var unique = new List<string>(Math.Min(DismissedNoticeIds.Count, 200));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string rawId in DismissedNoticeIds)
            {
                string trimmed = (rawId ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    unique.Add(trimmed);
                    if (unique.Count >= 200)
                    {
                        break;
                    }
                }
            }

            DismissedNoticeIds = unique;
        }

        return this;
    }

    public AppSettings Clone() => new()
    {
        Video = new VideoAppSettings
        {
            TargetFps = Video.TargetFps,
            CanvasPreset = Video.CanvasPreset,
            PreferredMonitorName = Video.PreferredMonitorName,
            EscClosesOutput = Video.EscClosesOutput
        },
        Audio = new AudioAppSettings
        {
            DefaultMasterDeviceId = Audio.DefaultMasterDeviceId,
            DefaultCueDeviceId = Audio.DefaultCueDeviceId,
            LimiterCeilingDb = Audio.LimiterCeilingDb,
            DefaultAfvEnabled = Audio.DefaultAfvEnabled
        },
        KhTimer = new KhTimerAppSettings
        {
            ServerUrl = KhTimer.ServerUrl,
            ShowOverlayOnProgram = KhTimer.ShowOverlayOnProgram
        },
        General = new GeneralAppSettings
        {
            ConfirmOnCloseIfDirty = General.ConfirmOnCloseIfDirty,
            DefaultProjectsFolder = General.DefaultProjectsFolder
        },
        StageMonitor = StageMonitor.Clone(),
        WebRemote = WebRemote.Clone(),
        Captions = (Captions ?? new CaptionsSettings()).Clone(),
        UiLanguage = SupportedLanguages.Normalize(UiLanguage),
        CheckUpdatesOnStartup = CheckUpdatesOnStartup,
        IncludeBetaUpdates = IncludeBetaUpdates,
        DismissedNoticeIds = DismissedNoticeIds is null ? [] : new List<string>(DismissedNoticeIds)
    };

    public static (int Width, int Height) ParseCanvasPreset(string? preset) =>
        string.Equals(preset, Canvas720p, StringComparison.OrdinalIgnoreCase)
            ? (1280, 720)
            : (1920, 1080);

    public static double NormalizeLimiterCeilingDb(double value)
    {
        if (Math.Abs(value - (-0.5)) < 0.05) return -0.5;
        if (Math.Abs(value - (-2.0)) < 0.05) return -2.0;
        if (Math.Abs(value - (-3.0)) < 0.05) return -3.0;
        return -1.0;
    }
}

public sealed class VideoAppSettings
{
    /// <summary>
    /// Frequenza del compositor video: 50 (PAL Europa, default) oppure 60 (NTSC).
    /// </summary>
    public int TargetFps { get; set; } = 50;

    /// <summary>
    /// Risoluzione interna canvas GPU: "1920x1080" (default) oppure "1280x720".
    /// </summary>
    public string CanvasPreset { get; set; } = AppSettings.Canvas1080p;

    public string? PreferredMonitorName { get; set; }
    public bool EscClosesOutput { get; set; } = true;
}

public sealed class AudioAppSettings
{
    public string? DefaultMasterDeviceId { get; set; }
    public string? DefaultCueDeviceId { get; set; }
    public double LimiterCeilingDb { get; set; } = -1.0;
    public bool DefaultAfvEnabled { get; set; } = true;
}

public sealed class KhTimerAppSettings
{
    /// <summary>
    /// Indirizzo server locale KH Timer (es. http://192.168.0.20:8080).
    /// PIN e cookie kht_sid NON vengono mai persistiti su disco.
    /// </summary>
    public string ServerUrl { get; set; } = string.Empty;

    public bool ShowOverlayOnProgram { get; set; }
}

public sealed class GeneralAppSettings
{
    public bool ConfirmOnCloseIfDirty { get; set; } = true;
    public string? DefaultProjectsFolder { get; set; }
}
