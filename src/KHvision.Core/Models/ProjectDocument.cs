using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Documento radice serializzabile in formato JSON (.khv / .khv.json) per salvare e ricaricare una regia KHvision.
/// Contiene preferenze output, stato mixer audio, sorgenti utente (mai SAFE SLATE / TEST BARS) e scaletta Cue opzionale.
/// </summary>
public sealed class ProjectDocument
{
    /// <summary>
    /// Opzioni JSON canoniche per serializzazione e deserializzazione retrocompatibile dei file .khv / .khv.json.
    /// Enum serializzati come stringhe leggibili (case-insensitive in lettura), proprietà null omesse.
    /// </summary>
    public static JsonSerializerOptions JsonSerializerOptions { get; } = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public int SchemaVersion { get; set; } = 1;
    public string ProjectName { get; set; } = "Nuovo Progetto";
    public DateTime SavedAtUtc { get; set; } = DateTime.UtcNow;

    public ProjectOutputPreferences OutputPreferences { get; set; } = new();
    public ProjectAudioPreferences AudioPreferences { get; set; } = new();
    public ProjectDskPreferences? DskPreferences { get; set; }
    public ProjectKhTimerPreferences? KhTimerPreferences { get; set; }
    public PipConfig? PipConfig { get; set; }
    public ShowCueSheet? ShowCueSheet { get; set; }
    public ProjectCaptionsOverrides? Captions { get; set; }
    public List<ProjectSourceEntry> Sources { get; set; } = [];
    public List<ProjectBgmTrackEntry> BgmTracks { get; set; } = [];
    public List<DskPresetItem> DskPresets { get; set; } = [];
}

/// <summary>
/// Preferenze di uscita video (monitor preferito e durata transizione FADE).
/// </summary>
public sealed class ProjectOutputPreferences
{
    public string? PreferredMonitorName { get; set; }
    public int PreferredMonitorWidth { get; set; }
    public int PreferredMonitorHeight { get; set; }
    public int PreferredMonitorX { get; set; }
    public int PreferredMonitorY { get; set; }
    public int TransitionDurationMs { get; set; } = 500;
}

/// <summary>
/// Preferenze dispositivi e livelli del mixer audio WASAPI (PGM Master e PVW Cue).
/// </summary>
public sealed class ProjectAudioPreferences
{
    public string? MasterDeviceId { get; set; }
    public string? MasterDeviceName { get; set; }
    public string? CueDeviceId { get; set; }
    public string? CueDeviceName { get; set; }
    public double PgmVolume { get; set; } = 0.75;
    public bool PgmMuted { get; set; }
    public bool PgmAfv { get; set; } = true;
    public double PvwVolume { get; set; } = 0.75;
    public bool PvwMuted { get; set; }
    public bool PvwAfv { get; set; } = true;
    public bool BgmFollowsFtb { get; set; } = true;
}

/// <summary>
/// Singola sorgente utente salvata in un file progetto .khv.json.
/// </summary>
public sealed class ProjectSourceEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public ProjectSourceKind Kind { get; set; }

    // Media / Immagini
    public string? AbsolutePath { get; set; }
    public string? RelativePath { get; set; }
    public bool AutoStartOnLive { get; set; } = true;
    public MediaEndAction EndAction { get; set; } = MediaEndAction.HoldLastFrame;

    // WindowCapture (WGC)
    public string? WindowProcessName { get; set; }
    public string? WindowTitle { get; set; }
    public bool CaptureCursor { get; set; }

    // Camera / Capture Card HDMI (Media Foundation)
    public string? CameraDeviceId { get; set; }
    public string? CameraDisplayName { get; set; }
    public string? PreferredFormatId { get; set; }
    public string? AudioCaptureDeviceId { get; set; }
    public bool FlipHorizontal { get; set; }

    // Calibrazione live Gain / Trim dB (-24.0 .. +12.0 dB, default 0.0)
    public double InputGainDb { get; set; }
}

/// <summary>
/// Singola traccia solo-audio (BGM / Cantici) salvata nel file progetto .khv.json.
/// </summary>
public sealed class ProjectBgmTrackEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? AbsolutePath { get; set; }
    public string? RelativePath { get; set; }
    public double VolumeDb { get; set; }
    public bool Loop { get; set; }
}

/// <summary>
/// Preferenze opzionali del Downstream Keyer (DSK) salvate nel progetto .khv.json (retrocompatibile con schema v1).
/// </summary>
public sealed class ProjectDskPreferences
{
    public DskOverlayKind ActiveKind { get; set; } = DskOverlayKind.LowerThird;
    public int FadeDurationMs { get; set; } = 350;
    public string LowerThirdTitle { get; set; } = string.Empty;
    public string LowerThirdSubtitle { get; set; } = string.Empty;
    public DskLowerThirdPosition LowerThirdPosition { get; set; } = DskLowerThirdPosition.BottomLeft;
    public string AccentColorHex { get; set; } = "#E6E8EC";
    public string? LogoImageAbsolutePath { get; set; }
    public string? LogoImageRelativePath { get; set; }
    public bool LogoUseOfficialBrand { get; set; }
    public DskLogoCorner LogoCorner { get; set; } = DskLogoCorner.TopRight;
    public double LogoScalePercent { get; set; } = 14.0;
    public double LogoOpacity { get; set; } = 0.90;
    public bool ShowKhTimerOnProgram { get; set; }
}

/// <summary>
/// Preferenze opzionali KH Timer salvate nel progetto .khv.json (retrocompatibile con schema v1).
/// SICUREZZA: NON contiene mai PIN né cookie kht_sid.
/// </summary>
public sealed class ProjectKhTimerPreferences
{
    public string? ServerUrl { get; set; }
    public bool ShowOverlayOnProgram { get; set; }
}
