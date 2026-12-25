using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KHvision.Core.Captions;
using KHvision.Core.Cues;
using KHvision.Core.Localization;

namespace KHvision.App.ViewModels;

/// <summary>
/// Snapshot live della console corrente utilizzato dal comando rapido "Cattura PGM".
/// </summary>
public sealed record ConsoleLiveCaptureSnapshot(
    string? TargetSourceId,
    string? TargetSourceName,
    bool IsDskOnAir,
    string? SelectedDskPresetId,
    bool IsPipOnAir,
    string? SelectedPipSourceId,
    bool IsBgmPlaying);

/// <summary>
/// ViewModel del Cue Dock (scaletta operativa, authoring, Inspector e barra GO anti-errore).
/// Coordina <see cref="ShowCueEngine"/> sul thread UI tramite <see cref="Dispatcher.UIThread"/>.
/// </summary>
public sealed partial class CueDockViewModel : ObservableObject, IDisposable
{
    private readonly ShowCueEngine _engine;
    private readonly Func<string, string?> _resolveSourceName;
    private readonly Func<string, bool> _isSourceAvailable;
    private readonly Func<ConsoleLiveCaptureSnapshot> _captureLiveSnapshot;
    private readonly Action<string, bool> _reportStatus;
    private readonly Action _markProjectDirty;

    private ShowCueSheet _sheet = new();
    private bool _hasEngineLoadedCurrentSheet;
    private bool _suppressInspectorCallbacks;
    private bool _suppressSheetSettingsCallbacks;
    private bool _disposed;

    public ObservableCollection<CueEnumOption<CueItemType>> CueTypeOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueTransitionMode>> TransitionModeOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueMediaStartMode>> MediaStartModeOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueEndOfMediaBehavior>> EndOfMediaOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueOverlayMode>> OverlayModeOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueBgmMode>> BgmModeOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueStageTimerCommand>> StageTimerCommandOptions { get; } = [];
    public ObservableCollection<CueEnumOption<CueCaptionsMode>> CaptionsModeOptions { get; } = [];

    [ObservableProperty]
    private bool _isCueDockVisible;

    [ObservableProperty]
    private bool _isInspectorVisible = true;

    [ObservableProperty]
    private bool _isSheetSettingsVisible;

    [ObservableProperty]
    private bool _isSafeLocked;

    [ObservableProperty]
    private string _sheetName = ShowCueSheet.GetDefaultName();

    [ObservableProperty]
    private bool _autoPreviewNextCue = true;

    [ObservableProperty]
    private int _goDebounceMs = ShowCueSheet.DefaultGoDebounceMs;

    [ObservableProperty]
    private bool _allowStandbyNavigationInSafeLock = true;

    [ObservableProperty]
    private CueEngineState _engineState = CueEngineState.Idle;

    [ObservableProperty]
    private bool _isAutoFollowArmed;

    [ObservableProperty]
    private bool _isAutoFollowHeld;

    [ObservableProperty]
    private double? _autoFollowRemainingSec;

    [ObservableProperty]
    private string _autoFollowBadgeText = "AUTO";

    [ObservableProperty]
    private CueRemainingSeverity _autoFollowSeverity = CueRemainingSeverity.Neutral;

    [ObservableProperty]
    private string? _lastWarning;

    [ObservableProperty]
    private string _goButtonCaption = LocalizationService.Instance.Get("Cue_Go_NoCues");

    [ObservableProperty]
    private string _goButtonSubCaption = string.Empty;

    [ObservableProperty]
    private CueItemViewModel? _selectedCue;

    [ObservableProperty]
    private bool _canGo;

    [ObservableProperty]
    private bool _canRefire;

    [ObservableProperty]
    private bool _canMoveStandby;

    // Campi Inspector per SelectedCue
    [ObservableProperty]
    private string _inspectorNumber = string.Empty;

    [ObservableProperty]
    private CueEnumOption<CueItemType>? _inspectorTypeOption;

    [ObservableProperty]
    private string _inspectorTitle = string.Empty;

    [ObservableProperty]
    private string _inspectorOperatorNote = string.Empty;

    [ObservableProperty]
    private string? _inspectorColorHex;

    [ObservableProperty]
    private CueSourceOption? _inspectorVideoSource;

    [ObservableProperty]
    private CueEnumOption<CueTransitionMode>? _inspectorTransitionOption;

    [ObservableProperty]
    private decimal? _inspectorTransitionDurationMs;

    [ObservableProperty]
    private CueEnumOption<CueMediaStartMode>? _inspectorMediaStartOption;

    [ObservableProperty]
    private CueEnumOption<CueEndOfMediaBehavior>? _inspectorEndOfMediaOption;

    [ObservableProperty]
    private decimal? _inspectorPreRollOffsetMs = CueEndOfMediaAction.DefaultPreRollOffsetMs;

    [ObservableProperty]
    private CueEnumOption<CueOverlayMode>? _inspectorDskModeOption;

    [ObservableProperty]
    private CueDskPresetOption? _inspectorDskPreset;

    [ObservableProperty]
    private CueEnumOption<CueOverlayMode>? _inspectorPipModeOption;

    [ObservableProperty]
    private CueSourceOption? _inspectorPipSource;

    [ObservableProperty]
    private CueEnumOption<CueBgmMode>? _inspectorBgmModeOption;

    [ObservableProperty]
    private decimal? _inspectorBgmFadeMs;

    [ObservableProperty]
    private decimal? _inspectorBgmTargetDuckDb;

    [ObservableProperty]
    private string _inspectorStageMessage = string.Empty;

    [ObservableProperty]
    private CueEnumOption<CueStageTimerCommand>? _inspectorStageTimerCommandOption;

    [ObservableProperty]
    private decimal? _inspectorStageTimerDurationSec;

    [ObservableProperty]
    private CueEnumOption<CueCaptionsMode>? _inspectorCaptionsModeOption;

    public event Action? SheetContentChanged;

    public CueDockViewModel(
        ShowCueEngine engine,
        Func<string, string?> resolveSourceName,
        Func<string, bool> isSourceAvailable,
        Func<ConsoleLiveCaptureSnapshot> captureLiveSnapshot,
        Action<string, bool> reportStatus,
        Action markProjectDirty)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _resolveSourceName = resolveSourceName ?? throw new ArgumentNullException(nameof(resolveSourceName));
        _isSourceAvailable = isSourceAvailable ?? throw new ArgumentNullException(nameof(isSourceAvailable));
        _captureLiveSnapshot = captureLiveSnapshot ?? throw new ArgumentNullException(nameof(captureLiveSnapshot));
        _reportStatus = reportStatus ?? throw new ArgumentNullException(nameof(reportStatus));
        _markProjectDirty = markProjectDirty ?? throw new ArgumentNullException(nameof(markProjectDirty));

        RebuildLocalizedEnumOptions(preserveSelection: false);
        AvailableSources.Add(CueSourceOption.CreateNoChange());
        AvailablePipSources.Add(CueSourceOption.CreateNoChange());
        AvailableDskPresets.Add(CueDskPresetOption.CreateCurrent());

        _engine.StateChanged += OnEngineStateChanged;
        LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
        ApplySnapshotOnUiThread(_engine.CurrentSnapshot);
    }

    public ObservableCollection<CueItemViewModel> Cues { get; } = [];
    public ObservableCollection<CueSourceOption> AvailableSources { get; } = [];
    public ObservableCollection<CueSourceOption> AvailablePipSources { get; } = [];
    public ObservableCollection<CueDskPresetOption> AvailableDskPresets { get; } = [];

    public bool CanEditSheet => !IsSafeLocked;
    public bool CanEditSelectedCue => !IsSafeLocked && SelectedCue is not null;
    public bool CanEditSelectedStandardCue => CanEditSelectedCue && SelectedCue?.IsStandard == true;
    public bool CanEditSelectedStageFields => CanEditSelectedCue && SelectedCue is { IsSectionHeader: false };
    public bool CanResetEngine => !IsSafeLocked && Cues.Any(c => c.IsExecutable);
    public bool CanMoveSelectedCueUp => CanEditSelectedCue && SelectedCue is not null && Cues.IndexOf(SelectedCue) > 0;
    public bool CanMoveSelectedCueDown => CanEditSelectedCue && SelectedCue is not null && Cues.IndexOf(SelectedCue) is >= 0 and var idx && idx < Cues.Count - 1;
    public bool HasLastWarning => !string.IsNullOrWhiteSpace(LastWarning);
    public bool HasGoButtonSubCaption => !string.IsNullOrWhiteSpace(GoButtonSubCaption);
    public bool HasNoCues => Cues.Count == 0;
    public bool HasAnyCues => Cues.Count > 0;
    public bool ShowAutoFollowStep7CHint => InspectorEndOfMediaOption?.Value == CueEndOfMediaBehavior.AutoFollowNextCue;
    public bool ShowStageTimerDurationField => InspectorStageTimerCommandOption?.Value == CueStageTimerCommand.StartCountdown;
    public bool IsAutoFollowWarning => !IsAutoFollowHeld && AutoFollowSeverity == CueRemainingSeverity.Warning;
    public bool IsAutoFollowCritical => !IsAutoFollowHeld && AutoFollowSeverity == CueRemainingSeverity.Critical;
    public bool ShowBgmDuckField => InspectorBgmModeOption?.Value == CueBgmMode.Duck;
    public bool ShowBgmFadeField => InspectorBgmModeOption?.Value is CueBgmMode.FadeIn or CueBgmMode.FadeOut or CueBgmMode.Duck or CueBgmMode.RestoreVolume;
    public bool ShowFadeDurationField => InspectorTransitionOption?.Value == CueTransitionMode.Fade;

    public string EngineStateBadgeText => EngineState switch
    {
        CueEngineState.Running => "LIVE",
        CueEngineState.AutoFollowArmed => "AUTO",
        CueEngineState.Overridden => "OVERRIDE",
        _ => "IDLE"
    };

    public bool IsEngineIdle => EngineState == CueEngineState.Idle;
    public bool IsEngineLive => EngineState is CueEngineState.Running or CueEngineState.AutoFollowArmed;
    public bool IsEngineOverride => EngineState == CueEngineState.Overridden;

    public string TopBarButtonLabel => Cues.Count > 0
        ? LocalizationService.Instance.Format("Cue_TopBar_LabelCount", Cues.Count)
        : LocalizationService.Instance.Get("Cue_TopBar_Label");

    public bool IsInspectorColorNoneSelected => string.IsNullOrWhiteSpace(InspectorColorHex);
    public bool IsInspectorColorGreenSelected => string.Equals(InspectorColorHex, "#22C55E", StringComparison.OrdinalIgnoreCase);
    public bool IsInspectorColorBlueSelected => string.Equals(InspectorColorHex, "#3B82F6", StringComparison.OrdinalIgnoreCase);
    public bool IsInspectorColorAmberSelected => string.Equals(InspectorColorHex, "#F59E0B", StringComparison.OrdinalIgnoreCase);
    public bool IsInspectorColorPurpleSelected => string.Equals(InspectorColorHex, "#A855F7", StringComparison.OrdinalIgnoreCase);
    public bool IsInspectorColorRedSelected => string.Equals(InspectorColorHex, "#EF4444", StringComparison.OrdinalIgnoreCase);

    public decimal? GoDebounceMsNumeric
    {
        get => GoDebounceMs;
        set
        {
            int clamped = value.HasValue
                ? Math.Clamp((int)Math.Round(value.Value), ShowCueSheet.MinGoDebounceMs, ShowCueSheet.MaxGoDebounceMs)
                : ShowCueSheet.DefaultGoDebounceMs;
            if (GoDebounceMs != clamped)
            {
                GoDebounceMs = clamped;
            }
        }
    }

    // =========================================================================
    // PERSISTENZA PROGETTO .khv & SINCRONIZZAZIONE SORGENTI / PRESET
    // =========================================================================

    public ShowCueSheet? ExportSheetForProject()
    {
        bool isEmptyAndDefault =
            _sheet.Cues.Count == 0 &&
            ShowCueSheet.IsDefaultName(_sheet.Name) &&
            _sheet.AutoPreviewNextCue &&
            _sheet.GoDebounceMs == ShowCueSheet.DefaultGoDebounceMs &&
            _sheet.AllowStandbyNavigationInSafeLock;

        if (isEmptyAndDefault)
        {
            return null;
        }

        return CloneSheet(_sheet);
    }

    public void LoadFromProject(ShowCueSheet? sheet)
    {
        if (sheet is null)
        {
            ResetToEmpty(closeDock: true);
            return;
        }

        ShowCueSheet copy = CloneSheet(sheet).Normalize();
        _sheet = copy;
        SyncSheetSettingsToUi();
        RebuildCueViewModels();

        if (_sheet.Cues.Count > 0)
        {
            _hasEngineLoadedCurrentSheet = true;
            _engine.LoadSheet(_sheet);
            IsCueDockVisible = true;
            SelectedCue = Cues.FirstOrDefault(c => c.IsExecutable) ?? Cues.FirstOrDefault();
        }
        else
        {
            _hasEngineLoadedCurrentSheet = false;
            _engine.LoadSheet(null);
            IsCueDockVisible = false;
            SelectedCue = null;
        }

        RefreshAllSourceAvailability();
        ApplySnapshotOnUiThread(_engine.CurrentSnapshot);
        NotifyCollectionAndCapabilityProperties();
        SheetContentChanged?.Invoke();
    }

    public void ResetToEmpty(bool closeDock = true)
    {
        _sheet = new ShowCueSheet();
        _hasEngineLoadedCurrentSheet = false;
        _engine.LoadSheet(null);

        SyncSheetSettingsToUi();
        Cues.Clear();
        SelectedCue = null;

        if (closeDock)
        {
            IsCueDockVisible = false;
        }

        ApplySnapshotOnUiThread(_engine.CurrentSnapshot);
        NotifyCollectionAndCapabilityProperties();
        SheetContentChanged?.Invoke();
    }

    public void SyncSourcesAndPresets(
        IEnumerable<SourceTileViewModel> sources,
        IEnumerable<DskPresetViewModel> dskPresets)
    {
        string? currentVideoId = InspectorVideoSource?.SourceId;
        string? currentPipId = InspectorPipSource?.SourceId;
        string? currentDskId = InspectorDskPreset?.PresetId;

        _suppressInspectorCallbacks = true;
        try
        {
            AvailableSources.Clear();
            AvailableSources.Add(CueSourceOption.CreateNoChange());
            AvailablePipSources.Clear();
            AvailablePipSources.Add(CueSourceOption.CreateNoChange());

            foreach (SourceTileViewModel tile in sources)
            {
                string label = $"{tile.SlotIndexLabel} {tile.Name} [{tile.ShortTag}]";
                CueSourceOption opt = new(tile.Source.Id, label);
                AvailableSources.Add(opt);
                AvailablePipSources.Add(opt);
            }

            AvailableDskPresets.Clear();
            AvailableDskPresets.Add(CueDskPresetOption.CreateCurrent());
            foreach (DskPresetViewModel preset in dskPresets)
            {
                AvailableDskPresets.Add(new CueDskPresetOption(preset.Id, $"[{preset.KindTag}] {preset.DisplayTitle}"));
            }

            InspectorVideoSource = FindSourceOption(AvailableSources, currentVideoId);
            InspectorPipSource = FindSourceOption(AvailablePipSources, currentPipId);
            InspectorDskPreset = FindDskPresetOption(currentDskId);
        }
        finally
        {
            _suppressInspectorCallbacks = false;
        }

        RefreshAllSourceAvailability();
        UpdateGoCaptionFromSnapshot(_engine.CurrentSnapshot);
    }

    public void RefreshAllSourceAvailability()
    {
        foreach (CueItemViewModel item in Cues)
        {
            item.UpdateSourceAvailability(_resolveSourceName, _isSourceAvailable);
        }

        SheetContentChanged?.Invoke();
    }

    public void UpdateVideoCaptionStatusForSource(VideoCaptionStatusSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(snapshot.SourceId))
        {
            return;
        }

        foreach (CueItemViewModel item in Cues)
        {
            if (item.Model.Type == CueItemType.Standard &&
                !string.IsNullOrWhiteSpace(item.Model.Video?.TargetSourceId) &&
                string.Equals(item.Model.Video.TargetSourceId.Trim(), snapshot.SourceId, StringComparison.Ordinal))
            {
                item.UpdateTargetVideoCaptionStatus(snapshot);
            }
        }
    }

    public void RefreshVideoCaptionStatuses(Func<string, VideoCaptionStatusSnapshot> getStatus)
    {
        ArgumentNullException.ThrowIfNull(getStatus);

        foreach (CueItemViewModel item in Cues)
        {
            if (item.Model.Type == CueItemType.Standard &&
                !string.IsNullOrWhiteSpace(item.Model.Video?.TargetSourceId))
            {
                item.UpdateTargetVideoCaptionStatus(getStatus(item.Model.Video.TargetSourceId.Trim()));
            }
            else
            {
                item.UpdateTargetVideoCaptionStatus(null);
            }
        }
    }

    public void UpdateActiveCueProgress(double? remainingSeconds, double? progressRatio)
    {
        CueRuntimeSnapshot snap = _engine.CurrentSnapshot;
        Guid? activeId = snap.ActiveCueId;

        foreach (CueItemViewModel item in Cues)
        {
            if (activeId.HasValue && item.Id == activeId.Value)
            {
                item.UpdateActiveProgress(remainingSeconds, progressRatio);
            }
            else if (item.HasActiveProgress)
            {
                item.ClearActiveProgress();
            }
        }
    }

    public async Task<CueGoResult> ExecuteRemoteGoAsync(CancellationToken ct = default)
    {
        if (!_hasEngineLoadedCurrentSheet && _sheet.Cues.Count > 0)
        {
            EnsureSheetLoadedInEngine();
        }

        CueGoResult result = await _engine.GoAsync(ct).ConfigureAwait(false);
        return result;
    }

    public CueRuntimeSnapshot ExecuteRemoteToggleAutoFollowHold()
    {
        _engine.ToggleAutoFollowHold();
        return _engine.CurrentSnapshot;
    }

    public async Task ActivateCueAsStandbyAsync(CueItemViewModel? item)
    {
        if (item is null || !item.IsExecutable || !CanMoveStandby)
        {
            return;
        }

        EnsureSheetLoadedInEngine();
        if (_engine.SetStandbyCue(item.Id) && _sheet.AutoPreviewNextCue)
        {
            await _engine.PreloadStandbyPreviewAsync();
        }
    }

    // =========================================================================
    // COMANDI LIVE (GO / RE-FIRE / STANDBY / RESET)
    // =========================================================================

    [RelayCommand(CanExecute = nameof(CanGo))]
    private async Task GoAsync()
    {
        if (!_hasEngineLoadedCurrentSheet && _sheet.Cues.Count > 0)
        {
            EnsureSheetLoadedInEngine();
        }

        CueGoResult result = await _engine.GoAsync();
        if (!result.Executed && result.BlockReason != CueGoBlockReason.Debounced && !string.IsNullOrWhiteSpace(result.Message))
        {
            _reportStatus(result.Message, true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefire))]
    private async Task RefireAsync()
    {
        CueGoResult result = await _engine.RefireActiveCueAsync();
        if (!result.Executed && !string.IsNullOrWhiteSpace(result.Message))
        {
            _reportStatus(result.Message, true);
        }
        else if (result.Executed && result.ExecutedCue is not null)
        {
            _reportStatus(
                LocalizationService.Instance.Format("Cue_Status_Refired", result.ExecutedCue.Number, result.ExecutedCue.Title),
                false);
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveStandby))]
    private async Task StandbyPreviousAsync()
    {
        if (!CanMoveStandby)
        {
            return;
        }

        EnsureSheetLoadedInEngine();
        if (_engine.MoveStandbyPrevious() && _sheet.AutoPreviewNextCue)
        {
            await _engine.PreloadStandbyPreviewAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanMoveStandby))]
    private async Task StandbyNextAsync()
    {
        if (!CanMoveStandby)
        {
            return;
        }

        EnsureSheetLoadedInEngine();
        if (_engine.MoveStandbyNext() && _sheet.AutoPreviewNextCue)
        {
            await _engine.PreloadStandbyPreviewAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanResetEngine))]
    private void StopAndReset()
    {
        if (IsSafeLocked)
        {
            _reportStatus(LocalizationService.Instance.Get("Cue_Status_ResetBlockedSafeLock"), true);
            return;
        }

        _engine.StopAndReset();
        _reportStatus(LocalizationService.Instance.Get("Cue_Status_ResetDone"), false);
    }

    /// <summary>
    /// Congela o riattiva l'Auto-Follow armato: SEMPRE attivo anche in SAFE LOCK.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsAutoFollowArmed))]
    private void ToggleAutoFollowHold()
    {
        _engine.ToggleAutoFollowHold();
        bool held = _engine.CurrentSnapshot.IsAutoFollowHeld;
        _reportStatus(
            held
                ? LocalizationService.Instance.Get("Cue_Status_AutoFollowHeld")
                : LocalizationService.Instance.Get("Cue_Status_AutoFollowResumed"),
            held);
    }

    [RelayCommand]
    private void DismissWarning()
    {
        LastWarning = null;
    }

    [RelayCommand]
    private void ToggleInspector()
    {
        IsInspectorVisible = !IsInspectorVisible;
    }

    [RelayCommand]
    private void ToggleSheetSettings()
    {
        IsSheetSettingsVisible = !IsSheetSettingsVisible;
    }

    // =========================================================================
    // COMANDI AUTHORING (TUTTI BLOCCATI IN SAFE LOCK)
    // =========================================================================

    [RelayCommand(CanExecute = nameof(CanEditSheet))]
    private void AddStandardCue()
    {
        if (IsSafeLocked) return;

        int insertIndex = ResolveInsertIndex();
        string number = CueNumberingHelper.GenerateForInsert(_sheet.Cues, insertIndex);
        CueItem cue = new()
        {
            Number = number,
            Type = CueItemType.Standard,
            Title = $"Cue {number}",
            Video = new CueVideoAction
            {
                Transition = CueTransitionMode.Cut
            }
        };

        InsertCueAt(cue, insertIndex);
    }

    [RelayCommand(CanExecute = nameof(CanEditSheet))]
    private void AddSectionHeader()
    {
        if (IsSafeLocked) return;

        int insertIndex = ResolveInsertIndex();
        CueItem header = new()
        {
            Number = string.Empty,
            Type = CueItemType.SectionHeader,
            Title = LocalizationService.Instance.Get("Cue_New_SectionTitle")
        };

        InsertCueAt(header, insertIndex);
    }

    [RelayCommand(CanExecute = nameof(CanEditSheet))]
    private void AddNoteCue()
    {
        if (IsSafeLocked) return;

        int insertIndex = ResolveInsertIndex();
        string number = CueNumberingHelper.GenerateForInsert(_sheet.Cues, insertIndex);
        CueItem note = new()
        {
            Number = number,
            Type = CueItemType.NoteOnly,
            Title = LocalizationService.Instance.Format("Cue_New_NoteTitle", number),
            OperatorNote = LocalizationService.Instance.Get("Cue_New_OperatorNote")
        };

        InsertCueAt(note, insertIndex);
    }

    [RelayCommand(CanExecute = nameof(CanEditSheet))]
    private void CapturePgmCue()
    {
        if (IsSafeLocked) return;

        ConsoleLiveCaptureSnapshot snap = _captureLiveSnapshot();
        int insertIndex = ResolveInsertIndex();
        string number = CueNumberingHelper.GenerateForInsert(_sheet.Cues, insertIndex);

        string title = !string.IsNullOrWhiteSpace(snap.TargetSourceName)
            ? snap.TargetSourceName.Trim()
            : $"Snapshot {number}";

        CueItem cue = new()
        {
            Number = number,
            Type = CueItemType.Standard,
            Title = title,
            Video = !string.IsNullOrWhiteSpace(snap.TargetSourceId)
                ? new CueVideoAction
                {
                    TargetSourceId = snap.TargetSourceId,
                    Transition = CueTransitionMode.Cut
                }
                : null,
            Dsk = snap.IsDskOnAir
                ? new CueOverlayAction
                {
                    Mode = CueOverlayMode.Show,
                    SlotId = snap.SelectedDskPresetId
                }
                : new CueOverlayAction { Mode = CueOverlayMode.Hide },
            Pip = snap.IsPipOnAir
                ? new CueOverlayAction
                {
                    Mode = CueOverlayMode.Show,
                    SlotId = snap.SelectedPipSourceId
                }
                : new CueOverlayAction { Mode = CueOverlayMode.Hide },
            Audio = snap.IsBgmPlaying
                ? new CueAudioAction { BgmMode = CueBgmMode.Play }
                : null
        };

        InsertCueAt(cue, insertIndex);
        _reportStatus(LocalizationService.Instance.Format("Cue_Status_CapturedPgm", cue.Number, title), false);
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedCue))]
    private void DuplicateSelectedCue()
    {
        if (IsSafeLocked || SelectedCue is null) return;

        int idx = Cues.IndexOf(SelectedCue);
        if (idx < 0) return;

        int insertIndex = idx + 1;
        CueItem copy = CloneCue(SelectedCue.Model, generateNewId: true);
        copy.Number = copy.Type == CueItemType.SectionHeader
            ? string.Empty
            : CueNumberingHelper.GenerateForInsert(_sheet.Cues, insertIndex);
        if (!string.IsNullOrWhiteSpace(copy.Title))
        {
            copy.Title = LocalizationService.Instance.Format("Cue_New_CopySuffix", copy.Title);
        }

        InsertCueAt(copy, insertIndex);
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedCue))]
    private void DeleteSelectedCue()
    {
        if (IsSafeLocked || SelectedCue is null) return;

        int idx = Cues.IndexOf(SelectedCue);
        if (idx < 0) return;

        CueItemViewModel removed = SelectedCue;
        CueRuntimeSnapshot beforeSnap = _engine.CurrentSnapshot;
        bool wasActive = beforeSnap.ActiveCueId == removed.Id;
        bool wasStandby = beforeSnap.StandbyCueId == removed.Id;

        _sheet.Cues.RemoveAt(idx);
        Cues.RemoveAt(idx);

        if (_sheet.Cues.Count == 0)
        {
            _hasEngineLoadedCurrentSheet = false;
            _engine.LoadSheet(null);
            SelectedCue = null;
        }
        else
        {
            int nextSelIdx = Math.Clamp(idx, 0, Cues.Count - 1);
            SelectedCue = Cues[nextSelIdx];

            if (wasActive)
            {
                _engine.StopAndReset();
            }
            else if (wasStandby)
            {
                CueItem? replacement = FindNearestExecutableCue(idx);
                if (replacement is not null)
                {
                    _engine.SetStandbyCue(replacement.Id);
                }
                else
                {
                    _engine.LoadSheet(_sheet);
                }
            }
        }

        ApplySnapshotOnUiThread(_engine.CurrentSnapshot);
        NotifyCollectionAndCapabilityProperties();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedCueUp))]
    private void MoveSelectedCueUp()
    {
        if (IsSafeLocked || SelectedCue is null) return;

        int idx = Cues.IndexOf(SelectedCue);
        if (idx <= 0) return;

        CueItem model = _sheet.Cues[idx];
        _sheet.Cues.RemoveAt(idx);
        _sheet.Cues.Insert(idx - 1, model);
        Cues.Move(idx, idx - 1);

        NotifyCollectionAndCapabilityProperties();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanMoveSelectedCueDown))]
    private void MoveSelectedCueDown()
    {
        if (IsSafeLocked || SelectedCue is null) return;

        int idx = Cues.IndexOf(SelectedCue);
        if (idx < 0 || idx >= Cues.Count - 1) return;

        CueItem model = _sheet.Cues[idx];
        _sheet.Cues.RemoveAt(idx);
        _sheet.Cues.Insert(idx + 1, model);
        Cues.Move(idx, idx + 1);

        NotifyCollectionAndCapabilityProperties();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanEditSelectedCue))]
    private void SetInspectorColor(string? hex)
    {
        if (IsSafeLocked || SelectedCue is null) return;
        InspectorColorHex = string.IsNullOrWhiteSpace(hex) ? null : hex.Trim();
    }

    // =========================================================================
    // SINCRONIZZAZIONE INSPECTOR <-> MODELLO
    // =========================================================================

    partial void OnSelectedCueChanged(CueItemViewModel? value)
    {
        LoadSelectedCueIntoInspector(value);
        NotifySelectionCommands();
    }

    partial void OnIsSafeLockedChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEditSheet));
        OnPropertyChanged(nameof(CanEditSelectedCue));
        OnPropertyChanged(nameof(CanEditSelectedStandardCue));
        OnPropertyChanged(nameof(CanEditSelectedStageFields));
        OnPropertyChanged(nameof(CanResetEngine));
        UpdateCanMoveStandby();
        NotifyAllCommandsCanExecute();
    }

    partial void OnSheetNameChanged(string value)
    {
        if (_suppressSheetSettingsCallbacks) return;
        _sheet.Name = string.IsNullOrWhiteSpace(value) ? ShowCueSheet.GetDefaultName() : value.Trim();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    partial void OnAutoPreviewNextCueChanged(bool value)
    {
        if (_suppressSheetSettingsCallbacks) return;
        _sheet.AutoPreviewNextCue = value;
        _markProjectDirty();
    }

    partial void OnGoDebounceMsChanged(int value)
    {
        OnPropertyChanged(nameof(GoDebounceMsNumeric));
        if (_suppressSheetSettingsCallbacks) return;
        _sheet.GoDebounceMs = Math.Clamp(value, ShowCueSheet.MinGoDebounceMs, ShowCueSheet.MaxGoDebounceMs);
        _markProjectDirty();
    }

    partial void OnAllowStandbyNavigationInSafeLockChanged(bool value)
    {
        UpdateCanMoveStandby();
        if (_suppressSheetSettingsCallbacks) return;
        _sheet.AllowStandbyNavigationInSafeLock = value;
        _markProjectDirty();
    }

    partial void OnLastWarningChanged(string? value) => OnPropertyChanged(nameof(HasLastWarning));
    partial void OnGoButtonSubCaptionChanged(string value) => OnPropertyChanged(nameof(HasGoButtonSubCaption));

    partial void OnEngineStateChanged(CueEngineState value)
    {
        OnPropertyChanged(nameof(EngineStateBadgeText));
        OnPropertyChanged(nameof(IsEngineIdle));
        OnPropertyChanged(nameof(IsEngineLive));
        OnPropertyChanged(nameof(IsEngineOverride));
    }

    partial void OnIsAutoFollowHeldChanged(bool value)
    {
        OnPropertyChanged(nameof(IsAutoFollowWarning));
        OnPropertyChanged(nameof(IsAutoFollowCritical));
    }

    partial void OnAutoFollowSeverityChanged(CueRemainingSeverity value)
    {
        OnPropertyChanged(nameof(IsAutoFollowWarning));
        OnPropertyChanged(nameof(IsAutoFollowCritical));
    }

    partial void OnInspectorStageTimerCommandOptionChanged(CueEnumOption<CueStageTimerCommand>? value)
    {
        OnPropertyChanged(nameof(ShowStageTimerDurationField));
        CommitInspectorEdits();
    }

    partial void OnInspectorStageTimerDurationSecChanged(decimal? value) => CommitInspectorEdits();

    partial void OnInspectorNumberChanged(string value) => CommitInspectorEdits();
    partial void OnInspectorTitleChanged(string value) => CommitInspectorEdits();
    partial void OnInspectorOperatorNoteChanged(string value) => CommitInspectorEdits();
    partial void OnInspectorTransitionDurationMsChanged(decimal? value) => CommitInspectorEdits();
    partial void OnInspectorPreRollOffsetMsChanged(decimal? value) => CommitInspectorEdits();
    partial void OnInspectorBgmFadeMsChanged(decimal? value) => CommitInspectorEdits();
    partial void OnInspectorBgmTargetDuckDbChanged(decimal? value) => CommitInspectorEdits();
    partial void OnInspectorStageMessageChanged(string value) => CommitInspectorEdits();
    partial void OnInspectorVideoSourceChanged(CueSourceOption? value) => CommitInspectorEdits();
    partial void OnInspectorMediaStartOptionChanged(CueEnumOption<CueMediaStartMode>? value) => CommitInspectorEdits();
    partial void OnInspectorDskModeOptionChanged(CueEnumOption<CueOverlayMode>? value) => CommitInspectorEdits();
    partial void OnInspectorDskPresetChanged(CueDskPresetOption? value) => CommitInspectorEdits();
    partial void OnInspectorPipModeOptionChanged(CueEnumOption<CueOverlayMode>? value) => CommitInspectorEdits();
    partial void OnInspectorPipSourceChanged(CueSourceOption? value) => CommitInspectorEdits();
    partial void OnInspectorCaptionsModeOptionChanged(CueEnumOption<CueCaptionsMode>? value) => CommitInspectorEdits();

    partial void OnInspectorColorHexChanged(string? value)
    {
        NotifyColorSwatches();
        CommitInspectorEdits();
    }

    partial void OnInspectorTypeOptionChanged(CueEnumOption<CueItemType>? value)
    {
        CommitInspectorEdits();
        OnPropertyChanged(nameof(CanEditSelectedStandardCue));
        OnPropertyChanged(nameof(CanEditSelectedStageFields));
    }

    partial void OnInspectorTransitionOptionChanged(CueEnumOption<CueTransitionMode>? value)
    {
        OnPropertyChanged(nameof(ShowFadeDurationField));
        CommitInspectorEdits();
    }

    partial void OnInspectorEndOfMediaOptionChanged(CueEnumOption<CueEndOfMediaBehavior>? value)
    {
        OnPropertyChanged(nameof(ShowAutoFollowStep7CHint));
        CommitInspectorEdits();
    }

    partial void OnInspectorBgmModeOptionChanged(CueEnumOption<CueBgmMode>? value)
    {
        OnPropertyChanged(nameof(ShowBgmDuckField));
        OnPropertyChanged(nameof(ShowBgmFadeField));
        CommitInspectorEdits();
    }

    private void LoadSelectedCueIntoInspector(CueItemViewModel? item)
    {
        _suppressInspectorCallbacks = true;
        try
        {
            if (item is null)
            {
                InspectorNumber = string.Empty;
                InspectorTypeOption = CueTypeOptions[0];
                InspectorTitle = string.Empty;
                InspectorOperatorNote = string.Empty;
                InspectorColorHex = null;
                InspectorVideoSource = AvailableSources.FirstOrDefault();
                InspectorTransitionOption = TransitionModeOptions[0];
                InspectorTransitionDurationMs = null;
                InspectorMediaStartOption = MediaStartModeOptions[0];
                InspectorEndOfMediaOption = EndOfMediaOptions[0];
                InspectorPreRollOffsetMs = CueEndOfMediaAction.DefaultPreRollOffsetMs;
                InspectorDskModeOption = OverlayModeOptions[0];
                InspectorDskPreset = AvailableDskPresets.FirstOrDefault();
                InspectorPipModeOption = OverlayModeOptions[0];
                InspectorPipSource = AvailablePipSources.FirstOrDefault();
                InspectorBgmModeOption = BgmModeOptions[0];
                InspectorBgmFadeMs = null;
                InspectorBgmTargetDuckDb = -14m;
                InspectorStageMessage = string.Empty;
                InspectorStageTimerCommandOption = StageTimerCommandOptions[0];
                InspectorStageTimerDurationSec = null;
                InspectorCaptionsModeOption = CaptionsModeOptions[0];
            }
            else
            {
                CueItem m = item.Model;
                InspectorNumber = m.Number ?? string.Empty;
                InspectorTypeOption = FindEnumOption(CueTypeOptions, m.Type);
                InspectorTitle = m.Title ?? string.Empty;
                InspectorOperatorNote = m.OperatorNote ?? string.Empty;
                InspectorColorHex = m.ColorHex;

                InspectorVideoSource = FindSourceOption(AvailableSources, m.Video?.TargetSourceId);
                InspectorTransitionOption = FindEnumOption(TransitionModeOptions, m.Video?.Transition ?? CueTransitionMode.NoChange);
                InspectorTransitionDurationMs = m.Video?.TransitionDurationMs;
                InspectorMediaStartOption = FindEnumOption(MediaStartModeOptions, m.Video?.MediaStartMode ?? CueMediaStartMode.NoChange);
                InspectorEndOfMediaOption = FindEnumOption(EndOfMediaOptions, m.Video?.EndOfMedia?.Behavior ?? CueEndOfMediaBehavior.None);
                InspectorPreRollOffsetMs = m.Video?.EndOfMedia?.PreRollOffsetMs ?? CueEndOfMediaAction.DefaultPreRollOffsetMs;

                InspectorDskModeOption = FindEnumOption(OverlayModeOptions, m.Dsk?.Mode ?? CueOverlayMode.NoChange);
                InspectorDskPreset = FindDskPresetOption(m.Dsk?.SlotId);

                InspectorPipModeOption = FindEnumOption(OverlayModeOptions, m.Pip?.Mode ?? CueOverlayMode.NoChange);
                InspectorPipSource = FindSourceOption(AvailablePipSources, m.Pip?.SlotId);

                InspectorBgmModeOption = FindEnumOption(BgmModeOptions, m.Audio?.BgmMode ?? CueBgmMode.NoChange);
                InspectorBgmFadeMs = m.Audio?.BgmFadeMs;
                InspectorBgmTargetDuckDb = m.Audio?.TargetDuckDb is double duck ? (decimal)Math.Round(duck, 1) : -14m;

                InspectorStageMessage = m.Stage?.StageMessage ?? string.Empty;
                InspectorStageTimerCommandOption = FindEnumOption(StageTimerCommandOptions, m.Stage?.TimerCommand ?? CueStageTimerCommand.NoChange);
                InspectorStageTimerDurationSec = m.Stage?.TimerDurationSec;
                InspectorCaptionsModeOption = FindEnumOption(CaptionsModeOptions, m.Captions?.Mode ?? CueCaptionsMode.NoChange);
            }
        }
        finally
        {
            _suppressInspectorCallbacks = false;
        }

        NotifyColorSwatches();
        OnPropertyChanged(nameof(ShowFadeDurationField));
        OnPropertyChanged(nameof(ShowAutoFollowStep7CHint));
        OnPropertyChanged(nameof(ShowStageTimerDurationField));
        OnPropertyChanged(nameof(ShowBgmDuckField));
        OnPropertyChanged(nameof(ShowBgmFadeField));
    }

    private void CommitInspectorEdits()
    {
        if (_suppressInspectorCallbacks || IsSafeLocked || SelectedCue is null)
        {
            return;
        }

        CueItem m = SelectedCue.Model;
        CueItemType previousType = m.Type;
        CueItemType nextType = InspectorTypeOption?.Value ?? CueItemType.Standard;

        m.Number = InspectorNumber?.Trim() ?? string.Empty;
        m.Type = nextType;
        m.Title = InspectorTitle ?? string.Empty;
        m.OperatorNote = string.IsNullOrWhiteSpace(InspectorOperatorNote) ? null : InspectorOperatorNote.Trim();
        m.ColorHex = string.IsNullOrWhiteSpace(InspectorColorHex) ? null : InspectorColorHex.Trim();

        if (nextType == CueItemType.Standard)
        {
            string? videoSourceId = InspectorVideoSource?.SourceId;
            CueTransitionMode transition = InspectorTransitionOption?.Value ?? CueTransitionMode.NoChange;
            int? transitionMs = transition == CueTransitionMode.Fade && InspectorTransitionDurationMs is > 0
                ? Math.Clamp((int)Math.Round(InspectorTransitionDurationMs.Value), 50, 5000)
                : null;
            CueMediaStartMode startMode = InspectorMediaStartOption?.Value ?? CueMediaStartMode.NoChange;
            CueEndOfMediaBehavior endBehavior = InspectorEndOfMediaOption?.Value ?? CueEndOfMediaBehavior.None;
            int preRollMs = InspectorPreRollOffsetMs.HasValue
                ? Math.Max(0, (int)Math.Round(InspectorPreRollOffsetMs.Value))
                : CueEndOfMediaAction.DefaultPreRollOffsetMs;

            bool hasVideo = !string.IsNullOrWhiteSpace(videoSourceId) ||
                            transition != CueTransitionMode.NoChange ||
                            startMode != CueMediaStartMode.NoChange ||
                            endBehavior != CueEndOfMediaBehavior.None;

            m.Video = hasVideo
                ? new CueVideoAction
                {
                    TargetSourceId = videoSourceId,
                    Transition = transition,
                    TransitionDurationMs = transitionMs,
                    MediaStartMode = startMode,
                    EndOfMedia = endBehavior != CueEndOfMediaBehavior.None
                        ? new CueEndOfMediaAction
                        {
                            Behavior = endBehavior,
                            PreRollOffsetMs = preRollMs
                        }
                        : null
                }
                : null;

            CueOverlayMode dskMode = InspectorDskModeOption?.Value ?? CueOverlayMode.NoChange;
            string? dskPresetId = InspectorDskPreset?.PresetId;
            m.Dsk = dskMode != CueOverlayMode.NoChange || !string.IsNullOrWhiteSpace(dskPresetId)
                ? new CueOverlayAction { Mode = dskMode, SlotId = dskPresetId }
                : null;

            CueOverlayMode pipMode = InspectorPipModeOption?.Value ?? CueOverlayMode.NoChange;
            string? pipSourceId = InspectorPipSource?.SourceId;
            m.Pip = pipMode != CueOverlayMode.NoChange || !string.IsNullOrWhiteSpace(pipSourceId)
                ? new CueOverlayAction { Mode = pipMode, SlotId = pipSourceId }
                : null;

            CueBgmMode bgmMode = InspectorBgmModeOption?.Value ?? CueBgmMode.NoChange;
            int? bgmFadeMs = bgmMode is CueBgmMode.FadeIn or CueBgmMode.FadeOut or CueBgmMode.Duck or CueBgmMode.RestoreVolume &&
                             InspectorBgmFadeMs is >= 0
                ? Math.Clamp((int)Math.Round(InspectorBgmFadeMs.Value), 0, 10_000)
                : null;
            double? duckDb = bgmMode == CueBgmMode.Duck && InspectorBgmTargetDuckDb.HasValue
                ? Math.Clamp((double)InspectorBgmTargetDuckDb.Value, -60.0, 6.0)
                : null;

            m.Audio = bgmMode != CueBgmMode.NoChange
                ? new CueAudioAction
                {
                    BgmMode = bgmMode,
                    BgmFadeMs = bgmFadeMs,
                    TargetDuckDb = duckDb
                }
                : null;

            CueCaptionsMode captionsMode = InspectorCaptionsModeOption?.Value ?? CueCaptionsMode.NoChange;
            string? existingLangOverride = m.Captions?.SourceLanguageOverride;
            bool? existingTranslateOverride = m.Captions?.TranslateToEnglishOverride;
            m.Captions = captionsMode != CueCaptionsMode.NoChange ||
                         existingLangOverride is not null ||
                         existingTranslateOverride.HasValue
                ? new CueCaptionsAction
                {
                    Mode = captionsMode,
                    SourceLanguageOverride = existingLangOverride,
                    TranslateToEnglishOverride = existingTranslateOverride
                }.Normalize()
                : null;
        }
        else
        {
            m.Video = null;
            m.Dsk = null;
            m.Pip = null;
            m.Audio = null;
            m.Captions = null;
        }

        if (nextType != CueItemType.SectionHeader)
        {
            string? stageMsg = string.IsNullOrWhiteSpace(InspectorStageMessage) ? null : InspectorStageMessage.Trim();
            CueStageTimerCommand timerCmd = InspectorStageTimerCommandOption?.Value ?? CueStageTimerCommand.NoChange;
            int? timerDur = timerCmd == CueStageTimerCommand.StartCountdown && InspectorStageTimerDurationSec is >= 0
                ? Math.Clamp((int)Math.Round(InspectorStageTimerDurationSec.Value), 0, 86400)
                : null;

            m.Stage = stageMsg is not null || timerCmd != CueStageTimerCommand.NoChange
                ? new CueStageAction
                {
                    StageMessage = stageMsg,
                    TimerCommand = timerCmd,
                    TimerDurationSec = timerDur
                }
                : null;
        }
        else
        {
            m.Stage = null;
        }

        SelectedCue.RefreshFromModel(_resolveSourceName, _isSourceAvailable);

        // Coerenza Standby/Active se il tipo è diventato o ha smesso di essere SectionHeader
        if (previousType != nextType)
        {
            CueRuntimeSnapshot snap = _engine.CurrentSnapshot;
            if (!m.IsExecutable && (snap.StandbyCueId == m.Id || snap.ActiveCueId == m.Id))
            {
                int idx = _sheet.Cues.IndexOf(m);
                CueItem? replacement = FindNearestExecutableCue(idx);
                if (snap.ActiveCueId == m.Id)
                {
                    _engine.StopAndReset();
                }
                else if (replacement is not null)
                {
                    _engine.SetStandbyCue(replacement.Id);
                }
                else
                {
                    _engine.LoadSheet(_sheet);
                }
            }
            else if (m.IsExecutable && snap.StandbyCueId is null)
            {
                EnsureSheetLoadedInEngine();
                if (_engine.CurrentSnapshot.StandbyCueId is null)
                {
                    _engine.SetStandbyCue(m.Id);
                }
            }
        }

        UpdateGoCaptionFromSnapshot(_engine.CurrentSnapshot);
        NotifyCollectionAndCapabilityProperties();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    // =========================================================================
    // EVENTI MOTORE -> UI THREAD SAFE
    // =========================================================================

    private void OnEngineStateChanged(object? sender, CueRuntimeSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            ApplySnapshotOnUiThread(snapshot);
        }
        else
        {
            Dispatcher.UIThread.Post(() => ApplySnapshotOnUiThread(snapshot), DispatcherPriority.Normal);
        }
    }

    private void ApplySnapshotOnUiThread(CueRuntimeSnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        EngineState = snapshot.State;
        LastWarning = snapshot.LastWarning;

        bool armed = snapshot.State == CueEngineState.AutoFollowArmed;
        IsAutoFollowArmed = armed;
        IsAutoFollowHeld = armed && snapshot.IsAutoFollowHeld;
        AutoFollowRemainingSec = armed ? snapshot.AutoFollowRemainingSec : null;
        AutoFollowBadgeText = armed
            ? CueTelemetryHelper.FormatAutoFollowBadge(snapshot.AutoFollowRemainingSec, snapshot.IsAutoFollowHeld)
            : "AUTO";
        AutoFollowSeverity = armed
            ? CueTelemetryHelper.GetRemainingSeverity(snapshot.AutoFollowRemainingSec)
            : CueRemainingSeverity.Neutral;

        foreach (CueItemViewModel item in Cues)
        {
            item.UpdateRuntimeFlags(snapshot.ActiveCueId, snapshot.StandbyCueId, snapshot.State);
        }

        CanGo = snapshot.StandbyCueId.HasValue && Cues.Any(c => c.Id == snapshot.StandbyCueId.Value && c.IsExecutable);
        CanRefire = snapshot.ActiveCueId.HasValue && Cues.Any(c => c.Id == snapshot.ActiveCueId.Value && c.IsExecutable);
        UpdateCanMoveStandby();
        UpdateGoCaptionFromSnapshot(snapshot);
        NotifyAllCommandsCanExecute();
    }

    private void UpdateGoCaptionFromSnapshot(CueRuntimeSnapshot snapshot)
    {
        if (Cues.Count == 0 || !Cues.Any(c => c.IsExecutable))
        {
            GoButtonCaption = LocalizationService.Instance.Get("Cue_Go_NoCues");
            GoButtonSubCaption = LocalizationService.Instance.Get("Cue_Go_NoCuesSub");
            return;
        }

        if (!snapshot.StandbyCueId.HasValue)
        {
            GoButtonCaption = LocalizationService.Instance.Get("Cue_Go_EndOfSheet");
            GoButtonSubCaption = LocalizationService.Instance.Get("Cue_Go_EndOfSheetSub");
            return;
        }

        CueItemViewModel? standby = Cues.FirstOrDefault(c => c.Id == snapshot.StandbyCueId.Value);
        if (standby is null)
        {
            GoButtonCaption = LocalizationService.Instance.Get("Cue_Go_NoCues");
            GoButtonSubCaption = string.Empty;
            return;
        }

        string numPart = string.IsNullOrWhiteSpace(standby.Number) ? "" : $"[{standby.Number}] ";
        if (standby.HasTargetSourceName &&
            !string.Equals(standby.TargetSourceDisplayName, standby.DisplayTitle, StringComparison.OrdinalIgnoreCase))
        {
            GoButtonCaption = $"GO  →  {numPart}{standby.TargetSourceDisplayName} — {standby.DisplayTitle}";
        }
        else
        {
            GoButtonCaption = $"GO  →  {numPart}{standby.DisplayTitle}";
        }

        var parts = new List<string>(4);
        if (standby.HasVideoBadge) parts.Add(standby.VideoBadgeText);
        if (standby.HasDskBadge) parts.Add(standby.DskBadgeText);
        if (standby.HasPipBadge) parts.Add(standby.PipBadgeText);
        if (standby.HasBgmBadge) parts.Add(standby.BgmBadgeText);
        if (standby.HasCaptionsBadge) parts.Add("CC");
        if (standby.IsNoteOnly) parts.Add(LocalizationService.Instance.Get("Cue_Badge_Note"));

        GoButtonSubCaption = parts.Count > 0 ? string.Join("  ·  ", parts) : string.Empty;
    }

    // =========================================================================
    // HELPER PRIVATI
    // =========================================================================

    private void InsertCueAt(CueItem cue, int insertIndex)
    {
        int clamped = Math.Clamp(insertIndex, 0, _sheet.Cues.Count);
        _sheet.Cues.Insert(clamped, cue);

        CueItemViewModel vm = new(cue);
        vm.RefreshFromModel(_resolveSourceName, _isSourceAvailable);
        Cues.Insert(clamped, vm);

        if (!_hasEngineLoadedCurrentSheet)
        {
            _hasEngineLoadedCurrentSheet = true;
            _engine.LoadSheet(_sheet);
        }
        else if (cue.IsExecutable && _engine.CurrentSnapshot.StandbyCueId is null)
        {
            _engine.SetStandbyCue(cue.Id);
        }

        SelectedCue = vm;
        ApplySnapshotOnUiThread(_engine.CurrentSnapshot);
        NotifyCollectionAndCapabilityProperties();
        _markProjectDirty();
        SheetContentChanged?.Invoke();
    }

    private int ResolveInsertIndex()
    {
        if (SelectedCue is null)
        {
            return _sheet.Cues.Count;
        }

        int idx = Cues.IndexOf(SelectedCue);
        return idx >= 0 ? idx + 1 : _sheet.Cues.Count;
    }

    private void EnsureSheetLoadedInEngine()
    {
        if (!_hasEngineLoadedCurrentSheet && _sheet.Cues.Count > 0)
        {
            _hasEngineLoadedCurrentSheet = true;
            _engine.LoadSheet(_sheet);
        }
    }

    private CueItem? FindNearestExecutableCue(int fromIndex)
    {
        for (int i = Math.Max(0, fromIndex); i < _sheet.Cues.Count; i++)
        {
            if (_sheet.Cues[i].IsExecutable)
            {
                return _sheet.Cues[i];
            }
        }

        for (int i = Math.Min(fromIndex - 1, _sheet.Cues.Count - 1); i >= 0; i--)
        {
            if (_sheet.Cues[i].IsExecutable)
            {
                return _sheet.Cues[i];
            }
        }

        return null;
    }

    private void RebuildCueViewModels()
    {
        Cues.Clear();
        foreach (CueItem cue in _sheet.Cues)
        {
            CueItemViewModel vm = new(cue);
            vm.RefreshFromModel(_resolveSourceName, _isSourceAvailable);
            Cues.Add(vm);
        }
    }

    private void SyncSheetSettingsToUi()
    {
        _suppressSheetSettingsCallbacks = true;
        try
        {
            SheetName = _sheet.Name;
            AutoPreviewNextCue = _sheet.AutoPreviewNextCue;
            GoDebounceMs = _sheet.GoDebounceMs;
            AllowStandbyNavigationInSafeLock = _sheet.AllowStandbyNavigationInSafeLock;
        }
        finally
        {
            _suppressSheetSettingsCallbacks = false;
        }
    }

    private void UpdateCanMoveStandby()
    {
        CanMoveStandby = Cues.Any(c => c.IsExecutable) && (!IsSafeLocked || AllowStandbyNavigationInSafeLock);
    }

    private void NotifyCollectionAndCapabilityProperties()
    {
        OnPropertyChanged(nameof(HasNoCues));
        OnPropertyChanged(nameof(HasAnyCues));
        OnPropertyChanged(nameof(CanResetEngine));
        OnPropertyChanged(nameof(TopBarButtonLabel));
        UpdateCanMoveStandby();
        NotifySelectionCommands();
        NotifyAllCommandsCanExecute();
    }

    private void NotifySelectionCommands()
    {
        OnPropertyChanged(nameof(CanEditSelectedCue));
        OnPropertyChanged(nameof(CanEditSelectedStandardCue));
        OnPropertyChanged(nameof(CanEditSelectedStageFields));
        OnPropertyChanged(nameof(CanMoveSelectedCueUp));
        OnPropertyChanged(nameof(CanMoveSelectedCueDown));
        DuplicateSelectedCueCommand.NotifyCanExecuteChanged();
        DeleteSelectedCueCommand.NotifyCanExecuteChanged();
        MoveSelectedCueUpCommand.NotifyCanExecuteChanged();
        MoveSelectedCueDownCommand.NotifyCanExecuteChanged();
        SetInspectorColorCommand.NotifyCanExecuteChanged();
    }

    private void NotifyAllCommandsCanExecute()
    {
        GoCommand.NotifyCanExecuteChanged();
        RefireCommand.NotifyCanExecuteChanged();
        StandbyPreviousCommand.NotifyCanExecuteChanged();
        StandbyNextCommand.NotifyCanExecuteChanged();
        StopAndResetCommand.NotifyCanExecuteChanged();
        ToggleAutoFollowHoldCommand.NotifyCanExecuteChanged();
        AddStandardCueCommand.NotifyCanExecuteChanged();
        AddSectionHeaderCommand.NotifyCanExecuteChanged();
        AddNoteCueCommand.NotifyCanExecuteChanged();
        CapturePgmCueCommand.NotifyCanExecuteChanged();
        NotifySelectionCommands();
    }

    private void NotifyColorSwatches()
    {
        OnPropertyChanged(nameof(IsInspectorColorNoneSelected));
        OnPropertyChanged(nameof(IsInspectorColorGreenSelected));
        OnPropertyChanged(nameof(IsInspectorColorBlueSelected));
        OnPropertyChanged(nameof(IsInspectorColorAmberSelected));
        OnPropertyChanged(nameof(IsInspectorColorPurpleSelected));
        OnPropertyChanged(nameof(IsInspectorColorRedSelected));
    }

    private CueSourceOption FindSourceOption(ObservableCollection<CueSourceOption> list, string? sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return list.FirstOrDefault() ?? CueSourceOption.CreateNoChange();
        }

        CueSourceOption? found = list.FirstOrDefault(o =>
            string.Equals(o.SourceId, sourceId.Trim(), StringComparison.Ordinal));
        if (found is not null)
        {
            return found;
        }

        // Sorgente salvata nel progetto ma attualmente non nel deck: mostra comunque il suo ID senza perderlo
        CueSourceOption missingPlaceholder = new(
            sourceId.Trim(),
            LocalizationService.Instance.Format("Cue_Source_MissingOption", sourceId.Trim()));
        list.Add(missingPlaceholder);
        return missingPlaceholder;
    }

    private CueDskPresetOption FindDskPresetOption(string? presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId))
        {
            return AvailableDskPresets.FirstOrDefault() ?? CueDskPresetOption.CreateCurrent();
        }

        return AvailableDskPresets.FirstOrDefault(p =>
            string.Equals(p.PresetId, presetId.Trim(), StringComparison.Ordinal))
            ?? AvailableDskPresets.FirstOrDefault()
            ?? CueDskPresetOption.CreateCurrent();
    }

    private void OnLanguageChanged(object? sender, string languageCode)
    {
        if (_disposed)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            RefreshLocalizedTextsOnUiThread();
        }
        else
        {
            Dispatcher.UIThread.Post(RefreshLocalizedTextsOnUiThread, DispatcherPriority.Normal);
        }
    }

    private void RefreshLocalizedTextsOnUiThread()
    {
        if (_disposed)
        {
            return;
        }

        // Se la scaletta è vuota e usa ancora il nome predefinito, allinea il nome alla nuova lingua senza sporcare il progetto
        if (_sheet.Cues.Count == 0 && ShowCueSheet.IsDefaultName(_sheet.Name))
        {
            _suppressSheetSettingsCallbacks = true;
            try
            {
                _sheet.Name = ShowCueSheet.GetDefaultName();
                SheetName = _sheet.Name;
            }
            finally
            {
                _suppressSheetSettingsCallbacks = false;
            }
        }

        RebuildLocalizedEnumOptions(preserveSelection: true);

        // Aggiorna le voci placeholder "(No change)" / "(Current DSK)" mantenendo le selezioni correnti
        _suppressInspectorCallbacks = true;
        try
        {
            string? videoId = InspectorVideoSource?.SourceId;
            string? pipId = InspectorPipSource?.SourceId;
            string? dskId = InspectorDskPreset?.PresetId;

            if (AvailableSources.Count > 0 && AvailableSources[0].SourceId is null)
            {
                AvailableSources[0] = CueSourceOption.CreateNoChange();
            }

            if (AvailablePipSources.Count > 0 && AvailablePipSources[0].SourceId is null)
            {
                AvailablePipSources[0] = CueSourceOption.CreateNoChange();
            }

            if (AvailableDskPresets.Count > 0 && AvailableDskPresets[0].PresetId is null)
            {
                AvailableDskPresets[0] = CueDskPresetOption.CreateCurrent();
            }

            InspectorVideoSource = FindSourceOption(AvailableSources, videoId);
            InspectorPipSource = FindSourceOption(AvailablePipSources, pipId);
            InspectorDskPreset = FindDskPresetOption(dskId);
        }
        finally
        {
            _suppressInspectorCallbacks = false;
        }

        foreach (CueItemViewModel item in Cues)
        {
            item.RefreshLocalizedTexts(_resolveSourceName, _isSourceAvailable);
        }

        OnPropertyChanged(nameof(TopBarButtonLabel));
        UpdateGoCaptionFromSnapshot(_engine.CurrentSnapshot);
    }

    private void RebuildLocalizedEnumOptions(bool preserveSelection)
    {
        var loc = LocalizationService.Instance;

        CueItemType selType = InspectorTypeOption?.Value ?? CueItemType.Standard;
        CueTransitionMode selTrans = InspectorTransitionOption?.Value ?? CueTransitionMode.NoChange;
        CueMediaStartMode selStart = InspectorMediaStartOption?.Value ?? CueMediaStartMode.NoChange;
        CueEndOfMediaBehavior selEnd = InspectorEndOfMediaOption?.Value ?? CueEndOfMediaBehavior.None;
        CueOverlayMode selDsk = InspectorDskModeOption?.Value ?? CueOverlayMode.NoChange;
        CueOverlayMode selPip = InspectorPipModeOption?.Value ?? CueOverlayMode.NoChange;
        CueBgmMode selBgm = InspectorBgmModeOption?.Value ?? CueBgmMode.NoChange;
        CueStageTimerCommand selTimer = InspectorStageTimerCommandOption?.Value ?? CueStageTimerCommand.NoChange;
        CueCaptionsMode selCaptions = InspectorCaptionsModeOption?.Value ?? CueCaptionsMode.NoChange;

        bool prevSuppress = _suppressInspectorCallbacks;
        _suppressInspectorCallbacks = true;
        try
        {
            ReplaceCollection(CueTypeOptions,
            [
                new(CueItemType.Standard, loc.Get("Cue_Opt_TypeStandard")),
                new(CueItemType.SectionHeader, loc.Get("Cue_Opt_TypeSection")),
                new(CueItemType.NoteOnly, loc.Get("Cue_Opt_TypeNote"))
            ]);

            ReplaceCollection(TransitionModeOptions,
            [
                new(CueTransitionMode.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueTransitionMode.Cut, loc.Get("Cue_Opt_TransCut")),
                new(CueTransitionMode.Fade, loc.Get("Cue_Opt_TransFade"))
            ]);

            ReplaceCollection(MediaStartModeOptions,
            [
                new(CueMediaStartMode.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueMediaStartMode.PlayFromStart, loc.Get("Cue_Opt_MediaPlayStart")),
                new(CueMediaStartMode.Resume, loc.Get("Cue_Opt_MediaResume")),
                new(CueMediaStartMode.Pause, loc.Get("Cue_Opt_MediaPause")),
                new(CueMediaStartMode.Stop, loc.Get("Cue_Opt_MediaStop"))
            ]);

            ReplaceCollection(EndOfMediaOptions,
            [
                new(CueEndOfMediaBehavior.None, loc.Get("Cue_Opt_EndNone")),
                new(CueEndOfMediaBehavior.HoldLastFrame, loc.Get("Cue_Opt_EndHold")),
                new(CueEndOfMediaBehavior.AutoFollowNextCue, loc.Get("Cue_Opt_EndAutoFollow"))
            ]);

            ReplaceCollection(OverlayModeOptions,
            [
                new(CueOverlayMode.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueOverlayMode.Show, loc.Get("Cue_Opt_OverlayShow")),
                new(CueOverlayMode.Hide, loc.Get("Cue_Opt_OverlayHide")),
                new(CueOverlayMode.Toggle, loc.Get("Cue_Opt_OverlayToggle"))
            ]);

            ReplaceCollection(BgmModeOptions,
            [
                new(CueBgmMode.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueBgmMode.Play, loc.Get("Cue_Opt_BgmPlay")),
                new(CueBgmMode.FadeIn, loc.Get("Cue_Opt_BgmFadeIn")),
                new(CueBgmMode.FadeOut, loc.Get("Cue_Opt_BgmFadeOut")),
                new(CueBgmMode.Duck, loc.Get("Cue_Opt_BgmDuck")),
                new(CueBgmMode.RestoreVolume, loc.Get("Cue_Opt_BgmRestore")),
                new(CueBgmMode.Stop, loc.Get("Cue_Opt_BgmStop"))
            ]);

            ReplaceCollection(StageTimerCommandOptions,
            [
                new(CueStageTimerCommand.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueStageTimerCommand.StartCountdown, loc.Get("Cue_Opt_TimerStart")),
                new(CueStageTimerCommand.Pause, loc.Get("Cue_Opt_TimerPause")),
                new(CueStageTimerCommand.Reset, loc.Get("Cue_Opt_TimerReset")),
                new(CueStageTimerCommand.SyncKhTimer, loc.Get("Cue_Opt_TimerSyncKh"))
            ]);

            ReplaceCollection(CaptionsModeOptions,
            [
                new(CueCaptionsMode.NoChange, loc.Get("Cue_Opt_NoChange")),
                new(CueCaptionsMode.OnAir, loc.Get("Cue_Opt_CaptionsOnAir")),
                new(CueCaptionsMode.OffAir, loc.Get("Cue_Opt_CaptionsOffAir")),
                new(CueCaptionsMode.PanicClear, loc.Get("Cue_Opt_CaptionsPanicClear"))
            ]);

            if (preserveSelection)
            {
                InspectorTypeOption = FindEnumOption(CueTypeOptions, selType);
                InspectorTransitionOption = FindEnumOption(TransitionModeOptions, selTrans);
                InspectorMediaStartOption = FindEnumOption(MediaStartModeOptions, selStart);
                InspectorEndOfMediaOption = FindEnumOption(EndOfMediaOptions, selEnd);
                InspectorDskModeOption = FindEnumOption(OverlayModeOptions, selDsk);
                InspectorPipModeOption = FindEnumOption(OverlayModeOptions, selPip);
                InspectorBgmModeOption = FindEnumOption(BgmModeOptions, selBgm);
                InspectorStageTimerCommandOption = FindEnumOption(StageTimerCommandOptions, selTimer);
                InspectorCaptionsModeOption = FindEnumOption(CaptionsModeOptions, selCaptions);
            }
        }
        finally
        {
            _suppressInspectorCallbacks = prevSuppress;
        }
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        target.Clear();
        foreach (T item in items)
        {
            target.Add(item);
        }
    }

    private static CueEnumOption<T> FindEnumOption<T>(IReadOnlyList<CueEnumOption<T>> list, T value)
        where T : struct, Enum =>
        list.FirstOrDefault(o => EqualityComparer<T>.Default.Equals(o.Value, value)) ?? list[0];

    private static ShowCueSheet CloneSheet(ShowCueSheet source)
    {
        ShowCueSheet clone = new()
        {
            Name = source.Name,
            AutoPreviewNextCue = source.AutoPreviewNextCue,
            GoDebounceMs = source.GoDebounceMs,
            AllowStandbyNavigationInSafeLock = source.AllowStandbyNavigationInSafeLock,
            Cues = new List<CueItem>(source.Cues.Count)
        };

        foreach (CueItem cue in source.Cues)
        {
            if (cue is not null)
            {
                clone.Cues.Add(CloneCue(cue, generateNewId: false));
            }
        }

        return clone;
    }

    private static CueItem CloneCue(CueItem cue, bool generateNewId) => new()
    {
        Id = generateNewId ? Guid.NewGuid() : cue.Id,
        Number = cue.Number,
        Type = cue.Type,
        Title = cue.Title,
        OperatorNote = cue.OperatorNote,
        ColorHex = cue.ColorHex,
        EstimatedDurationSec = cue.EstimatedDurationSec,
        Video = cue.Video is null
            ? null
            : new CueVideoAction
            {
                TargetSourceId = cue.Video.TargetSourceId,
                Transition = cue.Video.Transition,
                TransitionDurationMs = cue.Video.TransitionDurationMs,
                MediaStartMode = cue.Video.MediaStartMode,
                EndOfMedia = cue.Video.EndOfMedia is null
                    ? null
                    : new CueEndOfMediaAction
                    {
                        Behavior = cue.Video.EndOfMedia.Behavior,
                        PreRollOffsetMs = cue.Video.EndOfMedia.PreRollOffsetMs
                    }
            },
        Dsk = cue.Dsk is null
            ? null
            : new CueOverlayAction
            {
                Mode = cue.Dsk.Mode,
                SlotId = cue.Dsk.SlotId
            },
        Pip = cue.Pip is null
            ? null
            : new CueOverlayAction
            {
                Mode = cue.Pip.Mode,
                SlotId = cue.Pip.SlotId
            },
        Audio = cue.Audio is null
            ? null
            : new CueAudioAction
            {
                BgmMode = cue.Audio.BgmMode,
                BgmFadeMs = cue.Audio.BgmFadeMs,
                TargetDuckDb = cue.Audio.TargetDuckDb
            },
        Stage = cue.Stage is null
            ? null
            : new CueStageAction
            {
                TimerCommand = cue.Stage.TimerCommand,
                TimerDurationSec = cue.Stage.TimerDurationSec,
                StageMessage = cue.Stage.StageMessage
            },
        Trigger = cue.Trigger is null
            ? null
            : new CueTriggerAction
            {
                Mode = cue.Trigger.Mode,
                AutoDelayMs = cue.Trigger.AutoDelayMs
            },
        Captions = cue.Captions is null
            ? null
            : new CueCaptionsAction
            {
                Mode = cue.Captions.Mode,
                SourceLanguageOverride = cue.Captions.SourceLanguageOverride,
                TranslateToEnglishOverride = cue.Captions.TranslateToEnglishOverride
            }
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engine.StateChanged -= OnEngineStateChanged;
        LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
    }
}
