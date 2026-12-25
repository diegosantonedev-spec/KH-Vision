namespace KHvision.Core.Captions;

/// <summary>
/// Modalità operativa del modulo sottotitoli offline (Step 8C.5):
/// - LiveAndVideos: trascrizione live continua (microfono / PGM pre-BGM) + sync/pre-render video.
/// - VideosOnly: sottotitola solo i video (.srt / cache / pre-render on-demand con auto-spegnimento), zero cattura audio live.
/// </summary>
public enum CaptionOperatingMode
{
    LiveAndVideos = 0,
    VideosOnly = 1
}

/// <summary>
/// Sorgente audio alimentata al motore di trascrizione Offline Live Captions.
/// </summary>
public enum CaptionAudioSourceMode
{
    DedicatedInputDevice = 0,
    ProgramPreBgm = 1
}

/// <summary>
/// Modalità di inferenza per il trascrittore locale.
/// AutoGpuFallbackCpu utilizza Vulkan GPU quando disponibile con fallback automatico e sicuro su CPU.
/// </summary>
public enum CaptionInferenceMode
{
    CpuOnly = 0,
    AutoGpuFallbackCpu = 1
}

/// <summary>
/// Posizionamento dei sottotitoli live sul canvas di uscita.
/// </summary>
public enum CaptionPositionPreset
{
    BottomSafeArea = 0,
    TopSafeArea = 1,
    AutoAvoidLowerThird = 2
}

/// <summary>
/// Stato runtime della pipeline di sottotitolazione offline.
/// </summary>
public enum CaptionPipelineStatus
{
    Disabled = 0,
    ModelMissing = 1,
    Starting = 2,
    Running = 3,
    Paused = 4,
    PanicMuted = 5,
    Restarting = 6,
    Faulted = 7
}

/// <summary>
/// Comando parziale (tracking) applicato al modulo Live Captions da un Cue della scaletta.
/// </summary>
public enum CueCaptionsMode
{
    NoChange = 0,
    OnAir = 1,
    OffAir = 2,
    PanicClear = 3
}

/// <summary>
/// Modalità attiva di generazione/sincronizzazione dei sottotitoli in onda (Step 8C.4).
/// </summary>
public enum CaptionPlaybackMode
{
    Live = 0,
    SyncPreRendered = 1,
    SyncSidecarSrt = 2
}
