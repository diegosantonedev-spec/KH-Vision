using KHvision.Core.Captions;

namespace KHvision.Core.Cues;

/// <summary>
/// Azione eseguita al termine della riproduzione di un media video in onda.
/// </summary>
public sealed class CueEndOfMediaAction
{
    public const int DefaultPreRollOffsetMs = 400;

    private int _preRollOffsetMs = DefaultPreRollOffsetMs;

    public CueEndOfMediaBehavior Behavior { get; set; } = CueEndOfMediaBehavior.None;

    /// <summary>
    /// Anticipo (in millisecondi, &gt;= 0) rispetto alla fine del media per innescare l'auto-follow
    /// compensando il tempo di transizione/preroll.
    /// </summary>
    public int PreRollOffsetMs
    {
        get => _preRollOffsetMs;
        set => _preRollOffsetMs = Math.Max(0, value);
    }

    public CueEndOfMediaAction Normalize()
    {
        if (!Enum.IsDefined(Behavior))
        {
            Behavior = CueEndOfMediaBehavior.None;
        }

        _preRollOffsetMs = Math.Max(0, _preRollOffsetMs);
        return this;
    }
}

/// <summary>
/// Azione video parziale (tracking) eseguita sul Program/Preview all'attivazione di un Cue.
/// </summary>
public sealed class CueVideoAction
{
    public string? TargetSourceId { get; set; }
    public CueTransitionMode Transition { get; set; } = CueTransitionMode.NoChange;
    public int? TransitionDurationMs { get; set; }
    public CueMediaStartMode MediaStartMode { get; set; } = CueMediaStartMode.NoChange;
    public CueEndOfMediaAction? EndOfMedia { get; set; }

    public CueVideoAction Normalize()
    {
        TargetSourceId = string.IsNullOrWhiteSpace(TargetSourceId) ? null : TargetSourceId.Trim();

        if (!Enum.IsDefined(Transition))
        {
            Transition = CueTransitionMode.NoChange;
        }

        if (TransitionDurationMs.HasValue && TransitionDurationMs.Value < 0)
        {
            TransitionDurationMs = 0;
        }

        if (!Enum.IsDefined(MediaStartMode))
        {
            MediaStartMode = CueMediaStartMode.NoChange;
        }

        EndOfMedia?.Normalize();
        return this;
    }
}

/// <summary>
/// Azione parziale riutilizzabile per layer grafici/video indipendenti (DSK Overlay e PiP/LIS).
/// </summary>
public sealed class CueOverlayAction
{
    public CueOverlayMode Mode { get; set; } = CueOverlayMode.NoChange;
    public string? SlotId { get; set; }

    public CueOverlayAction Normalize()
    {
        if (!Enum.IsDefined(Mode))
        {
            Mode = CueOverlayMode.NoChange;
        }

        SlotId = string.IsNullOrWhiteSpace(SlotId) ? null : SlotId.Trim();
        return this;
    }
}

/// <summary>
/// Azione audio parziale rivolta al bus BGM / Audio Player.
/// </summary>
public sealed class CueAudioAction
{
    public CueBgmMode BgmMode { get; set; } = CueBgmMode.NoChange;
    public int? BgmFadeMs { get; set; }
    public double? TargetDuckDb { get; set; }

    public CueAudioAction Normalize()
    {
        if (!Enum.IsDefined(BgmMode))
        {
            BgmMode = CueBgmMode.NoChange;
        }

        if (BgmFadeMs.HasValue && BgmFadeMs.Value < 0)
        {
            BgmFadeMs = 0;
        }

        if (TargetDuckDb.HasValue && (double.IsNaN(TargetDuckDb.Value) || double.IsInfinity(TargetDuckDb.Value)))
        {
            TargetDuckDb = null;
        }

        return this;
    }
}

/// <summary>
/// Azione parziale rivolta al Monitor di Palco (countdown e messaggio operatore).
/// </summary>
public sealed class CueStageAction
{
    public CueStageTimerCommand TimerCommand { get; set; } = CueStageTimerCommand.NoChange;
    public int? TimerDurationSec { get; set; }
    public string? StageMessage { get; set; }

    public CueStageAction Normalize()
    {
        if (!Enum.IsDefined(TimerCommand))
        {
            TimerCommand = CueStageTimerCommand.NoChange;
        }

        if (TimerDurationSec.HasValue && TimerDurationSec.Value < 0)
        {
            TimerDurationSec = 0;
        }

        StageMessage = string.IsNullOrWhiteSpace(StageMessage) ? null : StageMessage.Trim();
        return this;
    }
}

/// <summary>
/// Configurazione dell'innesco (manuale o temporizzato) associata a un Cue.
/// </summary>
public sealed class CueTriggerAction
{
    private int _autoDelayMs;

    public CueTriggerMode Mode { get; set; } = CueTriggerMode.ManualGo;

    public int AutoDelayMs
    {
        get => _autoDelayMs;
        set => _autoDelayMs = Math.Max(0, value);
    }

    public CueTriggerAction Normalize()
    {
        if (!Enum.IsDefined(Mode))
        {
            Mode = CueTriggerMode.ManualGo;
        }

        _autoDelayMs = Math.Max(0, _autoDelayMs);
        return this;
    }
}

/// <summary>
/// Azione parziale rivolta al modulo Offline Live Captions all'esecuzione di un Cue.
/// </summary>
public sealed class CueCaptionsAction
{
    public CueCaptionsMode Mode { get; set; } = CueCaptionsMode.NoChange;
    public string? SourceLanguageOverride { get; set; }
    public bool? TranslateToEnglishOverride { get; set; }

    public CueCaptionsAction Normalize()
    {
        if (!Enum.IsDefined(Mode))
        {
            Mode = CueCaptionsMode.NoChange;
        }

        SourceLanguageOverride = CaptionLanguageHelper.NormalizeOptionalLanguage(SourceLanguageOverride);
        return this;
    }
}
