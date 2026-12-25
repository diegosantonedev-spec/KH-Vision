using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Localization;

namespace KHvision.App.ViewModels;

/// <summary>
/// Opzione sorgente video/PiP selezionabile nell'Inspector della scaletta Cue.
/// </summary>
public sealed record CueSourceOption(string? SourceId, string DisplayName)
{
    public static CueSourceOption CreateNoChange() =>
        new(null, LocalizationService.Instance.Get("Cue_Opt_SourceNoChange"));

    public override string ToString() => DisplayName;
}

/// <summary>
/// Opzione preset DSK selezionabile nell'Inspector della scaletta Cue.
/// </summary>
public sealed record CueDskPresetOption(string? PresetId, string DisplayName)
{
    public static CueDskPresetOption CreateCurrent() =>
        new(null, LocalizationService.Instance.Get("Cue_Opt_DskCurrent"));

    public override string ToString() => DisplayName;
}

/// <summary>
/// Opzione tipizzata con etichetta leggibile per i ComboBox dell'Inspector Cue.
/// </summary>
public sealed record CueEnumOption<T>(T Value, string Label) where T : struct, Enum
{
    public override string ToString() => Label;
}

/// <summary>
/// Rappresentazione osservabile di una singola riga nella lista del Cue Dock.
/// </summary>
public sealed partial class CueItemViewModel : ObservableObject
{
    private static readonly IBrush DefaultAccentBrush = new SolidColorBrush(Color.Parse("#3A3F4B"));

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isStandby;

    [ObservableProperty]
    private bool _isOverridden;

    [ObservableProperty]
    private bool _isTargetSourceMissing;

    [ObservableProperty]
    private string _targetSourceMissingTooltip = string.Empty;

    [ObservableProperty]
    private string _targetSourceDisplayName = string.Empty;

    [ObservableProperty]
    private string _number = string.Empty;

    [ObservableProperty]
    private CueItemType _type = CueItemType.Standard;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string? _operatorNote;

    [ObservableProperty]
    private string? _colorHex;

    [ObservableProperty]
    private IBrush _colorAccentBrush = DefaultAccentBrush;

    [ObservableProperty]
    private string _videoBadgeText = string.Empty;

    [ObservableProperty]
    private string _dskBadgeText = string.Empty;

    [ObservableProperty]
    private string _pipBadgeText = string.Empty;

    [ObservableProperty]
    private string _bgmBadgeText = string.Empty;

    [ObservableProperty]
    private bool _hasAutoFollowBadge;

    [ObservableProperty]
    private bool _hasStageBadge;

    [ObservableProperty]
    private bool _hasCaptionsBadge;

    [ObservableProperty]
    private string _captionsBadgeTooltip = string.Empty;

    [ObservableProperty]
    private VideoCaptionStatusSnapshot _targetVideoCaptionStatus = VideoCaptionStatusSnapshot.CreateEmpty(string.Empty);

    [ObservableProperty]
    private bool _hasActiveProgress;

    [ObservableProperty]
    private double _activeProgressPercent;

    [ObservableProperty]
    private string _activeRemainingText = string.Empty;

    [ObservableProperty]
    private CueRemainingSeverity _activeRemainingSeverity = CueRemainingSeverity.Neutral;

    public CueItemViewModel(CueItem model)
    {
        Model = model ?? throw new ArgumentNullException(nameof(model));
        RefreshFromModel(resolveSourceName: null, isSourceAvailable: null);
    }

    public CueItem Model { get; }
    public Guid Id => Model.Id;

    public bool IsSectionHeader => Type == CueItemType.SectionHeader;
    public bool IsNoteOnly => Type == CueItemType.NoteOnly;
    public bool IsStandard => Type == CueItemType.Standard;
    public bool IsExecutable => Type != CueItemType.SectionHeader;

    public bool HasOperatorNote => !string.IsNullOrWhiteSpace(OperatorNote);
    public bool HasColorAccent => !string.IsNullOrWhiteSpace(ColorHex);
    public bool HasVideoBadge => !string.IsNullOrEmpty(VideoBadgeText);
    public bool HasDskBadge => !string.IsNullOrEmpty(DskBadgeText);
    public bool HasPipBadge => !string.IsNullOrEmpty(PipBadgeText);
    public bool HasBgmBadge => !string.IsNullOrEmpty(BgmBadgeText);
    public bool HasTargetSourceName => !string.IsNullOrWhiteSpace(TargetSourceDisplayName);

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title)
        ? (IsSectionHeader
            ? LocalizationService.Instance.Get("Cue_Fallback_Section")
            : (IsNoteOnly
                ? LocalizationService.Instance.Get("Cue_Fallback_Note")
                : LocalizationService.Instance.Get("Cue_Fallback_Untitled")))
        : Title.Trim();

    public string DisplayNumber => string.IsNullOrWhiteSpace(Number) ? "—" : Number.Trim();

    public string StatusBadgeText => IsOverridden
        ? "OVR"
        : (IsActive ? "ON AIR" : (IsStandby ? "NEXT" : string.Empty));

    public bool HasStatusBadge => IsOverridden || IsActive || IsStandby;

    public bool IsActiveNormal => IsActive && !IsOverridden;
    public bool IsActiveRemainingWarning => ActiveRemainingSeverity == CueRemainingSeverity.Warning;
    public bool IsActiveRemainingCritical => ActiveRemainingSeverity == CueRemainingSeverity.Critical;

    public bool HasVideoCaptionStatusBadge =>
        Model.Type == CueItemType.Standard &&
        !string.IsNullOrWhiteSpace(Model.Video?.TargetSourceId) &&
        TargetVideoCaptionStatus.State is VideoCaptionPreRenderState.SidecarSrt
            or VideoCaptionPreRenderState.Ready
            or VideoCaptionPreRenderState.PreRendering
            or VideoCaptionPreRenderState.Failed;

    public bool IsVideoCaptionSidecar =>
        HasVideoCaptionStatusBadge && TargetVideoCaptionStatus.State == VideoCaptionPreRenderState.SidecarSrt;

    public bool IsVideoCaptionReady =>
        HasVideoCaptionStatusBadge && TargetVideoCaptionStatus.State == VideoCaptionPreRenderState.Ready;

    public bool IsVideoCaptionPreRendering =>
        HasVideoCaptionStatusBadge && TargetVideoCaptionStatus.State == VideoCaptionPreRenderState.PreRendering;

    public bool IsVideoCaptionFailed =>
        HasVideoCaptionStatusBadge && TargetVideoCaptionStatus.State == VideoCaptionPreRenderState.Failed;

    public string VideoCaptionStatusBadgeText => HasVideoCaptionStatusBadge
        ? TargetVideoCaptionStatus.State switch
        {
            VideoCaptionPreRenderState.SidecarSrt => "SRT",
            VideoCaptionPreRenderState.Ready => "CC ✓",
            VideoCaptionPreRenderState.PreRendering => string.Create(
                CultureInfo.InvariantCulture,
                $"CC {Math.Clamp((int)Math.Round(TargetVideoCaptionStatus.Progress01 * 100.0), 0, 99)}%"),
            VideoCaptionPreRenderState.Failed => "CC !",
            _ => string.Empty
        }
        : string.Empty;

    public string VideoCaptionStatusTooltip => HasVideoCaptionStatusBadge
        ? SourceTileViewModel.FormatVideoCaptionTooltip(TargetVideoCaptionStatus)
        : string.Empty;

    public void UpdateTargetVideoCaptionStatus(VideoCaptionStatusSnapshot? snapshot)
    {
        VideoCaptionStatusSnapshot next = snapshot ?? VideoCaptionStatusSnapshot.CreateEmpty(string.Empty);
        if (TargetVideoCaptionStatus == next)
        {
            return;
        }

        TargetVideoCaptionStatus = next;
        NotifyVideoCaptionStatusProperties();
    }

    private void NotifyVideoCaptionStatusProperties()
    {
        OnPropertyChanged(nameof(HasVideoCaptionStatusBadge));
        OnPropertyChanged(nameof(IsVideoCaptionSidecar));
        OnPropertyChanged(nameof(IsVideoCaptionReady));
        OnPropertyChanged(nameof(IsVideoCaptionPreRendering));
        OnPropertyChanged(nameof(IsVideoCaptionFailed));
        OnPropertyChanged(nameof(VideoCaptionStatusBadgeText));
        OnPropertyChanged(nameof(VideoCaptionStatusTooltip));
    }

    public void RefreshFromModel(
        Func<string, string?>? resolveSourceName,
        Func<string, bool>? isSourceAvailable)
    {
        Number = Model.Number ?? string.Empty;
        Type = Model.Type;
        Title = Model.Title ?? string.Empty;
        OperatorNote = Model.OperatorNote;
        ColorHex = Model.ColorHex;
        ColorAccentBrush = TryParseBrush(Model.ColorHex) ?? DefaultAccentBrush;

        if (Model.Type == CueItemType.Standard)
        {
            VideoBadgeText = Model.Video?.Transition switch
            {
                CueTransitionMode.Cut => "CUT",
                CueTransitionMode.Fade => Model.Video.TransitionDurationMs is > 0
                    ? $"FADE {Model.Video.TransitionDurationMs}ms"
                    : "FADE",
                _ => string.Empty
            };

            DskBadgeText = Model.Dsk?.Mode switch
            {
                CueOverlayMode.Show => "DSK ON",
                CueOverlayMode.Hide => "DSK OFF",
                CueOverlayMode.Toggle => "DSK",
                _ => string.Empty
            };

            PipBadgeText = Model.Pip?.Mode switch
            {
                CueOverlayMode.Show => "PiP ON",
                CueOverlayMode.Hide => "PiP OFF",
                CueOverlayMode.Toggle => "PiP",
                _ => string.Empty
            };

            BgmBadgeText = Model.Audio?.BgmMode switch
            {
                CueBgmMode.Play => "BGM PLAY",
                CueBgmMode.FadeIn => "BGM IN",
                CueBgmMode.FadeOut => "BGM OUT",
                CueBgmMode.Duck => "BGM DUCK",
                CueBgmMode.RestoreVolume => "BGM FULL",
                CueBgmMode.Stop => "BGM STOP",
                _ => string.Empty
            };

            HasAutoFollowBadge = Model.Video?.EndOfMedia?.Behavior == CueEndOfMediaBehavior.AutoFollowNextCue;
            HasCaptionsBadge = Model.Captions is { Mode: not CueCaptionsMode.NoChange };
            CaptionsBadgeTooltip = BuildCaptionsBadgeTooltip(Model.Captions?.Mode ?? CueCaptionsMode.NoChange);
        }
        else
        {
            VideoBadgeText = string.Empty;
            DskBadgeText = string.Empty;
            PipBadgeText = string.Empty;
            BgmBadgeText = string.Empty;
            HasAutoFollowBadge = false;
            HasCaptionsBadge = false;
            CaptionsBadgeTooltip = string.Empty;
        }

        HasStageBadge = !string.IsNullOrWhiteSpace(Model.Stage?.StageMessage) ||
                        (Model.Stage?.TimerCommand is not null and not CueStageTimerCommand.NoChange);

        UpdateSourceAvailability(resolveSourceName, isSourceAvailable);
        NotifyDerivedProperties();
    }

    public void UpdateSourceAvailability(
        Func<string, string?>? resolveSourceName,
        Func<string, bool>? isSourceAvailable)
    {
        if (Model.Type != CueItemType.Standard || string.IsNullOrWhiteSpace(Model.Video?.TargetSourceId))
        {
            TargetSourceDisplayName = string.Empty;
            IsTargetSourceMissing = false;
            TargetSourceMissingTooltip = string.Empty;
            OnPropertyChanged(nameof(HasTargetSourceName));
            return;
        }

        string sourceId = Model.Video.TargetSourceId.Trim();
        string? resolvedName = resolveSourceName?.Invoke(sourceId);
        bool available = isSourceAvailable?.Invoke(sourceId) ?? true;

        TargetSourceDisplayName = !string.IsNullOrWhiteSpace(resolvedName) ? resolvedName : sourceId;
        IsTargetSourceMissing = !available;
        TargetSourceMissingTooltip = available
            ? string.Empty
            : (!string.IsNullOrWhiteSpace(resolvedName)
                ? LocalizationService.Instance.Format("Cue_Source_MissingOfflineTooltip", resolvedName)
                : LocalizationService.Instance.Format("Cue_Source_MissingDeckTooltip", sourceId));

        OnPropertyChanged(nameof(HasTargetSourceName));
    }

    public void UpdateRuntimeFlags(Guid? activeCueId, Guid? standbyCueId, CueEngineState engineState)
    {
        bool active = activeCueId.HasValue && activeCueId.Value == Id;
        bool standby = standbyCueId.HasValue && standbyCueId.Value == Id;
        bool overridden = active && engineState == CueEngineState.Overridden;

        IsActive = active;
        IsStandby = standby;
        IsOverridden = overridden;

        if (!active)
        {
            ClearActiveProgress();
        }
    }

    public void UpdateActiveProgress(double? remainingSeconds, double? progressRatio)
    {
        if (!IsActive || !remainingSeconds.HasValue || double.IsNaN(remainingSeconds.Value) || double.IsInfinity(remainingSeconds.Value))
        {
            ClearActiveProgress();
            return;
        }

        double clampedRemaining = Math.Max(0.0, remainingSeconds.Value);
        double pct = progressRatio.HasValue && !double.IsNaN(progressRatio.Value) && !double.IsInfinity(progressRatio.Value)
            ? Math.Clamp(progressRatio.Value * 100.0, 0.0, 100.0)
            : 0.0;

        string formatted = $"-{CueTelemetryHelper.FormatCountdown(clampedRemaining)}";
        CueRemainingSeverity severity = CueTelemetryHelper.GetRemainingSeverity(clampedRemaining);

        if (!HasActiveProgress) HasActiveProgress = true;
        if (Math.Abs(ActiveProgressPercent - pct) >= 0.25) ActiveProgressPercent = pct;
        if (!string.Equals(ActiveRemainingText, formatted, StringComparison.Ordinal)) ActiveRemainingText = formatted;
        if (ActiveRemainingSeverity != severity) ActiveRemainingSeverity = severity;
    }

    public void ClearActiveProgress()
    {
        if (HasActiveProgress) HasActiveProgress = false;
        if (ActiveProgressPercent != 0.0) ActiveProgressPercent = 0.0;
        if (ActiveRemainingText.Length > 0) ActiveRemainingText = string.Empty;
        if (ActiveRemainingSeverity != CueRemainingSeverity.Neutral) ActiveRemainingSeverity = CueRemainingSeverity.Neutral;
    }

    partial void OnActiveRemainingSeverityChanged(CueRemainingSeverity value)
    {
        OnPropertyChanged(nameof(IsActiveRemainingWarning));
        OnPropertyChanged(nameof(IsActiveRemainingCritical));
    }

    partial void OnIsActiveChanged(bool value) => NotifyStatusProperties();
    partial void OnIsStandbyChanged(bool value) => NotifyStatusProperties();
    partial void OnIsOverriddenChanged(bool value) => NotifyStatusProperties();
    partial void OnTypeChanged(CueItemType value) => NotifyDerivedProperties();
    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(DisplayTitle));
    partial void OnNumberChanged(string value) => OnPropertyChanged(nameof(DisplayNumber));
    partial void OnOperatorNoteChanged(string? value) => OnPropertyChanged(nameof(HasOperatorNote));
    partial void OnColorHexChanged(string? value) => OnPropertyChanged(nameof(HasColorAccent));
    partial void OnVideoBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasVideoBadge));
    partial void OnDskBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasDskBadge));
    partial void OnPipBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasPipBadge));
    partial void OnBgmBadgeTextChanged(string value) => OnPropertyChanged(nameof(HasBgmBadge));

    public void RefreshLocalizedTexts(
        Func<string, string?>? resolveSourceName,
        Func<string, bool>? isSourceAvailable)
    {
        UpdateSourceAvailability(resolveSourceName, isSourceAvailable);
        CaptionsBadgeTooltip = Model.Type == CueItemType.Standard
            ? BuildCaptionsBadgeTooltip(Model.Captions?.Mode ?? CueCaptionsMode.NoChange)
            : string.Empty;
        OnPropertyChanged(nameof(VideoCaptionStatusTooltip));
        OnPropertyChanged(nameof(DisplayTitle));
    }

    private static string BuildCaptionsBadgeTooltip(CueCaptionsMode mode) => mode switch
    {
        CueCaptionsMode.OnAir => LocalizationService.Instance.Get("Cue_Opt_CaptionsOnAir"),
        CueCaptionsMode.OffAir => LocalizationService.Instance.Get("Cue_Opt_CaptionsOffAir"),
        CueCaptionsMode.PanicClear => LocalizationService.Instance.Get("Cue_Opt_CaptionsPanicClear"),
        _ => string.Empty
    };

    private void NotifyStatusProperties()
    {
        OnPropertyChanged(nameof(StatusBadgeText));
        OnPropertyChanged(nameof(HasStatusBadge));
        OnPropertyChanged(nameof(IsActiveNormal));
    }

    private void NotifyDerivedProperties()
    {
        OnPropertyChanged(nameof(IsSectionHeader));
        OnPropertyChanged(nameof(IsNoteOnly));
        OnPropertyChanged(nameof(IsStandard));
        OnPropertyChanged(nameof(IsExecutable));
        OnPropertyChanged(nameof(DisplayTitle));
        OnPropertyChanged(nameof(DisplayNumber));
        OnPropertyChanged(nameof(HasOperatorNote));
        OnPropertyChanged(nameof(HasColorAccent));
        OnPropertyChanged(nameof(HasVideoBadge));
        OnPropertyChanged(nameof(HasDskBadge));
        OnPropertyChanged(nameof(HasPipBadge));
        OnPropertyChanged(nameof(HasBgmBadge));
    }

    private static IBrush? TryParseBrush(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        try
        {
            return new SolidColorBrush(Color.Parse(hex.Trim()));
        }
        catch
        {
            return null;
        }
    }
}
