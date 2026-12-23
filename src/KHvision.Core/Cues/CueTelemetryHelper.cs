using System.Globalization;

namespace KHvision.Core.Cues;

/// <summary>
/// Fascia semantica per il tempo residuo di un video o countdown di Cue su regia e Monitor di Palco.
/// </summary>
public enum CueRemainingSeverity
{
    Neutral = 0,
    Warning = 1,
    Critical = 2
}

/// <summary>
/// Helper puri e deterministici per soglie semantiche, formattazione countdown Auto-Follow/Palco
/// e calcolo dell'avanzamento dei Cue temporizzati.
/// </summary>
public static class CueTelemetryHelper
{
    public const double WarningThresholdSeconds = 15.0;
    public const double CriticalThresholdSeconds = 5.0;

    /// <summary>
    /// Classifica il tempo residuo in fascia neutra (&gt; 15s), ambra (&lt;= 15s) o rossa (&lt;= 5s).
    /// </summary>
    public static CueRemainingSeverity GetRemainingSeverity(double? remainingSeconds)
    {
        if (!remainingSeconds.HasValue ||
            double.IsNaN(remainingSeconds.Value) ||
            double.IsInfinity(remainingSeconds.Value))
        {
            return CueRemainingSeverity.Neutral;
        }

        double clamped = Math.Max(0.0, remainingSeconds.Value);
        if (clamped <= CriticalThresholdSeconds)
        {
            return CueRemainingSeverity.Critical;
        }

        if (clamped <= WarningThresholdSeconds)
        {
            return CueRemainingSeverity.Warning;
        }

        return CueRemainingSeverity.Neutral;
    }

    /// <summary>
    /// Formatta un tempo residuo in stile broadcast compatto (<c>MM:SS</c> o <c>H:MM:SS</c>).
    /// Usa arrotondamento per eccesso sopra lo zero così <c>0.2s</c> mostra <c>00:01</c> e <c>0.0s</c> mostra <c>00:00</c>.
    /// </summary>
    public static string FormatCountdown(double remainingSeconds)
    {
        if (double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds) || remainingSeconds <= 0.0)
        {
            return "00:00";
        }

        int totalSeconds = (int)Math.Ceiling(remainingSeconds);
        int hours = totalSeconds / 3600;
        int minutes = (totalSeconds % 3600) / 60;
        int seconds = totalSeconds % 60;

        if (hours > 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{hours}:{minutes:00}:{seconds:00}");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{minutes:00}:{seconds:00}");
    }

    /// <summary>
    /// Compone l'etichetta compatta del badge Auto-Follow (<c>AUTO HOLD</c>, <c>AUTO 00:04</c> oppure <c>AUTO</c>).
    /// </summary>
    public static string FormatAutoFollowBadge(double? remainingSeconds, bool isHeld)
    {
        if (isHeld)
        {
            return "AUTO HOLD";
        }

        if (!remainingSeconds.HasValue ||
            double.IsNaN(remainingSeconds.Value) ||
            double.IsInfinity(remainingSeconds.Value))
        {
            return "AUTO";
        }

        return $"AUTO {FormatCountdown(remainingSeconds.Value)}";
    }

    /// <summary>
    /// Calcola il rapporto di avanzamento trascorso [0.0..1.0] a partire da tempo residuo e durata totale.
    /// </summary>
    public static double ComputeProgressRatio(double? remainingSeconds, double? durationSeconds)
    {
        if (!remainingSeconds.HasValue ||
            !durationSeconds.HasValue ||
            double.IsNaN(remainingSeconds.Value) ||
            double.IsInfinity(remainingSeconds.Value) ||
            double.IsNaN(durationSeconds.Value) ||
            double.IsInfinity(durationSeconds.Value) ||
            durationSeconds.Value <= 0.0)
        {
            return 0.0;
        }

        double clampedRemaining = Math.Clamp(remainingSeconds.Value, 0.0, durationSeconds.Value);
        double elapsed = durationSeconds.Value - clampedRemaining;
        return Math.Clamp(elapsed / durationSeconds.Value, 0.0, 1.0);
    }
}

/// <summary>
/// Guardia pura anti-falso trigger post-seek per Auto-Follow a fine clip.
/// Quando un Cue ha <see cref="CueMediaStartMode.PlayFromStart"/>, impedisce che una lettura iniziale
/// residua a fine corsa (<c>remaining ~= 0s</c> prima che il seek a 0 sia applicato dal decoder)
/// inneschi prematuramente <see cref="ShowCueEngine.ReportActiveMediaProgressAsync"/>.
/// </summary>
public sealed class CueMediaSeekGuard
{
    private const double MaxStartConfirmationPositionSec = 1.5;

    private Guid _trackedRunToken = Guid.Empty;
    private bool _awaitingStartReset;
    private bool _startResetConfirmed;

    public bool IsAwaitingStartReset => _awaitingStartReset && !_startResetConfirmed;

    public void Reset()
    {
        _trackedRunToken = Guid.Empty;
        _awaitingStartReset = false;
        _startResetConfirmed = false;
    }

    public bool ShouldReportProgress(
        Guid runToken,
        CueMediaStartMode startMode,
        bool isPlaying,
        double positionSeconds,
        double durationSeconds)
    {
        if (runToken == Guid.Empty ||
            !isPlaying ||
            double.IsNaN(positionSeconds) ||
            double.IsInfinity(positionSeconds) ||
            double.IsNaN(durationSeconds) ||
            double.IsInfinity(durationSeconds) ||
            durationSeconds <= 0.0)
        {
            return false;
        }

        if (_trackedRunToken != runToken)
        {
            _trackedRunToken = runToken;
            _awaitingStartReset = startMode == CueMediaStartMode.PlayFromStart;
            _startResetConfirmed = !_awaitingStartReset;
        }

        if (!_awaitingStartReset || _startResetConfirmed)
        {
            return true;
        }

        double clampedPos = Math.Max(0.0, positionSeconds);
        double startThreshold = durationSeconds <= 0.2
            ? 0.05
            : Math.Min(MaxStartConfirmationPositionSec, durationSeconds * 0.5);

        bool clearlyAtStart = clampedPos <= startThreshold &&
                              (durationSeconds <= 0.2 || clampedPos < durationSeconds - 0.1);

        if (!clearlyAtStart)
        {
            return false;
        }

        _startResetConfirmed = true;
        return true;
    }
}

/// <summary>
/// Snapshot osservabile dello stato del countdown locale generato da un Cue con
/// <see cref="CueStageTimerCommand.StartCountdown"/>.
/// </summary>
public readonly record struct CueLocalCountdownSnapshot(
    bool IsActive,
    bool IsRunning,
    double TotalDurationSeconds,
    double RemainingSeconds,
    double ProgressRatio)
{
    public static CueLocalCountdownSnapshot Inactive { get; } = new(
        IsActive: false,
        IsRunning: false,
        TotalDurationSeconds: 0.0,
        RemainingSeconds: 0.0,
        ProgressRatio: 0.0);
}

/// <summary>
/// Gestore deterministico e thread-safe del countdown locale di palco per i Cue
/// (indipendente dal connettore esterno KH Timer e sincronizzabile via <see cref="TimeProvider"/>).
/// </summary>
public sealed class CueLocalCountdownTracker
{
    private readonly TimeProvider _timeProvider;
    private readonly object _lock = new();

    private bool _isActive;
    private bool _isRunning;
    private double _totalDurationSeconds;
    private double _remainingAtAnchorSeconds;
    private DateTimeOffset _anchorUtc;

    public CueLocalCountdownTracker(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Start(int durationSeconds)
    {
        double clamped = Math.Max(0, durationSeconds);
        lock (_lock)
        {
            _isActive = true;
            _totalDurationSeconds = clamped;
            _remainingAtAnchorSeconds = clamped;
            _anchorUtc = _timeProvider.GetUtcNow();
            _isRunning = clamped > 0.0;
        }
    }

    public void Pause()
    {
        lock (_lock)
        {
            if (!_isActive || !_isRunning)
            {
                return;
            }

            _remainingAtAnchorSeconds = ComputeRemainingLocked(_timeProvider.GetUtcNow());
            _isRunning = false;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _isActive = false;
            _isRunning = false;
            _totalDurationSeconds = 0.0;
            _remainingAtAnchorSeconds = 0.0;
        }
    }

    /// <summary>
    /// Disattiva il countdown locale restituendo la precedenza al connettore esterno KH Timer.
    /// </summary>
    public void SyncKhTimer() => Reset();

    public CueLocalCountdownSnapshot GetSnapshot()
    {
        lock (_lock)
        {
            if (!_isActive)
            {
                return CueLocalCountdownSnapshot.Inactive;
            }

            double remaining = _isRunning
                ? ComputeRemainingLocked(_timeProvider.GetUtcNow())
                : Math.Max(0.0, _remainingAtAnchorSeconds);

            if (_isRunning && remaining <= 0.0)
            {
                _remainingAtAnchorSeconds = 0.0;
                _isRunning = false;
            }

            double ratio = _totalDurationSeconds > 0.0
                ? CueTelemetryHelper.ComputeProgressRatio(remaining, _totalDurationSeconds)
                : 1.0;

            return new CueLocalCountdownSnapshot(
                IsActive: true,
                IsRunning: _isRunning,
                TotalDurationSeconds: _totalDurationSeconds,
                RemainingSeconds: remaining,
                ProgressRatio: ratio);
        }
    }

    private double ComputeRemainingLocked(DateTimeOffset nowUtc)
    {
        double elapsed = Math.Max(0.0, (nowUtc - _anchorUtc).TotalSeconds);
        return Math.Max(0.0, _remainingAtAnchorSeconds - elapsed);
    }
}
