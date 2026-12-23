namespace KHvision.Core.Cues;

/// <summary>
/// Tipologia di riga all'interno della scaletta operativa (Show Cue Sheet).
/// </summary>
public enum CueItemType
{
    Standard = 0,
    SectionHeader = 1,
    NoteOnly = 2
}

/// <summary>
/// Modalità di transizione video verso Program (PGM) per un singolo Cue.
/// </summary>
public enum CueTransitionMode
{
    NoChange = 0,
    Cut = 1,
    Fade = 2
}

/// <summary>
/// Comportamento di trasporto media applicato alla sorgente video all'esecuzione del Cue.
/// </summary>
public enum CueMediaStartMode
{
    NoChange = 0,
    PlayFromStart = 1,
    Resume = 2,
    Pause = 3,
    Stop = 4
}

/// <summary>
/// Comportamento automatico al termine di una sorgente video temporizzata.
/// </summary>
public enum CueEndOfMediaBehavior
{
    None = 0,
    HoldLastFrame = 1,
    AutoFollowNextCue = 2
}

/// <summary>
/// Comando di stato per un layer overlay indipendente (DSK o PiP/LIS).
/// </summary>
public enum CueOverlayMode
{
    NoChange = 0,
    Show = 1,
    Hide = 2,
    Toggle = 3
}

/// <summary>
/// Comando applicato al bus audio di sottofondo (BGM / Cantici).
/// </summary>
public enum CueBgmMode
{
    NoChange = 0,
    Play = 1,
    FadeIn = 2,
    FadeOut = 3,
    Duck = 4,
    RestoreVolume = 5,
    Stop = 6
}

/// <summary>
/// Comando di controllo del timer/orologio sul Monitor di Palco (Stage Monitor).
/// </summary>
public enum CueStageTimerCommand
{
    NoChange = 0,
    StartCountdown = 1,
    Reset = 2,
    Pause = 3,
    SyncKhTimer = 4
}

/// <summary>
/// Modalità di innesco del Cue successivo nella scaletta.
/// </summary>
public enum CueTriggerMode
{
    ManualGo = 0,
    AutoAfterDelay = 1
}

/// <summary>
/// Stato runtime della macchina a stati deterministica ShowCueEngine.
/// </summary>
public enum CueEngineState
{
    Idle = 0,
    Running = 1,
    AutoFollowArmed = 2,
    Overridden = 3
}
