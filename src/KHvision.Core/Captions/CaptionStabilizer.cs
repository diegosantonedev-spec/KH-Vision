namespace KHvision.Core.Captions;

/// <summary>
/// Stabilizzatore broadcast thread-safe e deterministico per Offline Live Captions.
/// Gestisce filtraggio anti-allucinazioni, word-wrap anti-saltellamento, rolling su N righe,
/// auto-clear per silenzio (via TimeProvider), stato OnAir e Panic Clear immediato.
/// </summary>
public sealed class CaptionStabilizer
{
    private const int MaxBufferedChars = 480;

    private readonly object _sync = new();
    private readonly TimeProvider _timeProvider;
    private readonly CaptionHallucinationFilter _filter;
    private readonly List<BufferedSegment> _committedSegments = [];

    private CaptionsSettings _settings;
    private BufferedSegment? _interimSegment;
    private CaptionPipelineStatus _statusBeforePanic = CaptionPipelineStatus.Disabled;
    private CaptionDisplayState _currentState;

    public CaptionStabilizer(
        CaptionsSettings? settings = null,
        TimeProvider? timeProvider = null,
        CaptionHallucinationFilter? filter = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _settings = (settings?.Clone() ?? new CaptionsSettings()).Normalize();
        _filter = filter ?? new CaptionHallucinationFilter(_settings.CustomHallucinationPhrases);
        _currentState = CaptionDisplayState.CreateInitial(_timeProvider.GetUtcNow());
    }

    public CaptionDisplayState CurrentState
    {
        get
        {
            lock (_sync)
            {
                return _currentState;
            }
        }
    }

    public event EventHandler<CaptionDisplayState>? DisplayStateChanged;
    public event EventHandler<CaptionBroadcastEvent>? BroadcastEventEmitted;

    public void UpdateSettings(CaptionsSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        CaptionsSettings normalized = settings.Clone().Normalize();
        lock (_sync)
        {
            _settings = normalized;
            _filter.UpdateCustomPhrases(normalized.CustomHallucinationPhrases);
        }
    }

    public void SetPipelineStatus(CaptionPipelineStatus status, string? lastError = null)
    {
        CaptionDisplayState? nextState = null;

        lock (_sync)
        {
            if (!Enum.IsDefined(status))
            {
                return;
            }

            if (_currentState.IsPanicMuted && status != CaptionPipelineStatus.PanicMuted)
            {
                _statusBeforePanic = status;
                if (string.Equals(_currentState.LastError, lastError, StringComparison.Ordinal))
                {
                    return;
                }

                nextState = _currentState with
                {
                    LastError = lastError,
                    SequenceNumber = _currentState.SequenceNumber + 1,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                _currentState = nextState;
            }
            else
            {
                if (_currentState.Status == status &&
                    string.Equals(_currentState.LastError, lastError, StringComparison.Ordinal))
                {
                    return;
                }

                if (status != CaptionPipelineStatus.PanicMuted)
                {
                    _statusBeforePanic = status;
                }

                nextState = _currentState with
                {
                    Status = status,
                    LastError = lastError,
                    SequenceNumber = _currentState.SequenceNumber + 1,
                    UpdatedAtUtc = _timeProvider.GetUtcNow()
                };
                _currentState = nextState;
            }
        }

        if (nextState is not null)
        {
            DisplayStateChanged?.Invoke(this, nextState);
        }
    }

    public void SetOnAir(bool onAir)
    {
        CaptionDisplayState? nextState = null;

        lock (_sync)
        {
            if (_currentState.IsOnAir == onAir)
            {
                return;
            }

            nextState = _currentState with
            {
                IsOnAir = onAir,
                SequenceNumber = _currentState.SequenceNumber + 1,
                UpdatedAtUtc = _timeProvider.GetUtcNow()
            };
            _currentState = nextState;
        }

        if (nextState is not null)
        {
            DisplayStateChanged?.Invoke(this, nextState);
        }
    }

    /// <summary>
    /// Elabora un segmento emesso dal trascrittore. Restituisce true se accettato e applicato allo stato.
    /// </summary>
    public bool ProcessSegment(CaptionSegment segment)
    {
        ArgumentNullException.ThrowIfNull(segment);

        CaptionDisplayState nextState;
        CaptionBroadcastEvent broadcastEvent;

        lock (_sync)
        {
            if (_currentState.IsPanicMuted)
            {
                return false;
            }

            CaptionFilterResult sourceEval = _filter.Evaluate(segment.Text);
            if (!sourceEval.IsAccepted)
            {
                return false;
            }

            string? cleanedTranslation = null;
            bool isTranslated = false;
            if (!string.IsNullOrWhiteSpace(segment.TranslatedText))
            {
                CaptionFilterResult transEval = _filter.Evaluate(segment.TranslatedText);
                if (transEval.IsAccepted)
                {
                    cleanedTranslation = transEval.CleanedText;
                    isTranslated = true;
                }
            }

            string displayText = isTranslated ? cleanedTranslation! : sourceEval.CleanedText;
            string? previousCommittedText = GetPreviousCommittedTextForComparisonLocked(segment.Id, segment.IsFinal);
            string dedupedDisplayText = CaptionOverlapMerger.RemoveOverlappingPrefix(previousCommittedText, displayText);

            if (string.IsNullOrWhiteSpace(dedupedDisplayText))
            {
                // L'intero segmento coincide con la coda del segmento appena confermato:
                // evita duplicati o saltellamenti sul display.
                if (segment.IsFinal)
                {
                    _interimSegment = null;
                }

                return false;
            }

            string broadcastSourceText = isTranslated
                ? sourceEval.CleanedText
                : dedupedDisplayText;
            string? broadcastTranslatedText = isTranslated
                ? dedupedDisplayText
                : cleanedTranslation;

            if (!UpdateRollingBufferLocked(segment.Id, dedupedDisplayText, segment.IsFinal))
            {
                return false;
            }

            string combinedDisplayText = BuildCombinedTextLocked();
            List<string> visibleLines = WrapAndRollLines(
                combinedDisplayText,
                _settings.MaxCharsPerLine,
                _settings.MaxLines);

            string line1 = visibleLines.Count > 0 ? visibleLines[0] : string.Empty;
            string line2 = visibleLines.Count > 1 ? visibleLines[1] : string.Empty;
            string line3 = visibleLines.Count > 2 ? visibleLines[2] : string.Empty;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            DateTimeOffset expiresAt = now.AddSeconds(_settings.AutoClearSilenceSec);
            string? detectedLanguage = CaptionLanguageHelper.NormalizeOptionalLanguage(segment.DetectedLanguage);
            if (string.Equals(detectedLanguage, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal))
            {
                detectedLanguage = null;
            }

            long nextSeq = _currentState.SequenceNumber + 1;
            nextState = _currentState with
            {
                Line1 = line1,
                Line2 = line2,
                Line3 = line3,
                DetectedLanguage = detectedLanguage ?? _currentState.DetectedLanguage,
                IsTranslated = isTranslated,
                SequenceNumber = nextSeq,
                UpdatedAtUtc = now,
                ExpiresAtUtc = expiresAt
            };
            _currentState = nextState;

            broadcastEvent = new CaptionBroadcastEvent(
                SequenceNumber: nextSeq,
                TimestampUtc: now,
                SourceLanguage: detectedLanguage,
                Text: broadcastSourceText,
                TranslatedText: broadcastTranslatedText,
                IsFinal: segment.IsFinal,
                IsCleared: false);
        }

        DisplayStateChanged?.Invoke(this, nextState);
        BroadcastEventEmitted?.Invoke(this, broadcastEvent);
        return true;
    }

    /// <summary>
    /// Applica un sottotitolo temporizzato (.srt affiancato o pre-renderizzato a 0 ms) sostituendo pulitamente
    /// il testo corrente senza accumulare frasi precedenti:
    /// - Rispetta integralmente IsOnAir (invariato) e IsPanicMuted (se attivo, ignora senza mostrare nulla)
    /// - Se <paramref name="text"/> è null/vuoto, svuota subito Line1..Line3 senza attendere AutoClearSilenceSec
    /// - Emette DisplayStateChanged e BroadcastEventEmitted solo se il testo formattato è effettivamente cambiato.
    /// </summary>
    public bool ApplyTimedCaption(string? text, string? detectedLanguage, bool isTranslated)
    {
        CaptionDisplayState? nextState = null;
        CaptionBroadcastEvent? broadcastEvent = null;

        lock (_sync)
        {
            if (_currentState.IsPanicMuted)
            {
                return false;
            }

            _committedSegments.Clear();
            _interimSegment = null;

            DateTimeOffset now = _timeProvider.GetUtcNow();

            if (string.IsNullOrWhiteSpace(text))
            {
                if (!_currentState.HasVisibleText && _currentState.ExpiresAtUtc is null)
                {
                    return false;
                }

                long clearSeq = _currentState.SequenceNumber + 1;
                nextState = _currentState with
                {
                    Line1 = string.Empty,
                    Line2 = string.Empty,
                    Line3 = string.Empty,
                    IsTranslated = false,
                    SequenceNumber = clearSeq,
                    UpdatedAtUtc = now,
                    ExpiresAtUtc = null
                };
                _currentState = nextState;

                broadcastEvent = new CaptionBroadcastEvent(
                    SequenceNumber: clearSeq,
                    TimestampUtc: now,
                    SourceLanguage: null,
                    Text: string.Empty,
                    TranslatedText: null,
                    IsFinal: true,
                    IsCleared: true);
            }
            else
            {
                List<string> visibleLines = WrapTimedLines(
                    text,
                    _settings.MaxCharsPerLine,
                    _settings.MaxLines);

                string line1 = visibleLines.Count > 0 ? visibleLines[0] : string.Empty;
                string line2 = visibleLines.Count > 1 ? visibleLines[1] : string.Empty;
                string line3 = visibleLines.Count > 2 ? visibleLines[2] : string.Empty;

                if (string.IsNullOrEmpty(line1) && string.IsNullOrEmpty(line2) && string.IsNullOrEmpty(line3))
                {
                    if (!_currentState.HasVisibleText && _currentState.ExpiresAtUtc is null)
                    {
                        return false;
                    }

                    long clearSeq = _currentState.SequenceNumber + 1;
                    nextState = _currentState with
                    {
                        Line1 = string.Empty,
                        Line2 = string.Empty,
                        Line3 = string.Empty,
                        IsTranslated = false,
                        SequenceNumber = clearSeq,
                        UpdatedAtUtc = now,
                        ExpiresAtUtc = null
                    };
                    _currentState = nextState;

                    broadcastEvent = new CaptionBroadcastEvent(
                        SequenceNumber: clearSeq,
                        TimestampUtc: now,
                        SourceLanguage: null,
                        Text: string.Empty,
                        TranslatedText: null,
                        IsFinal: true,
                        IsCleared: true);
                }
                else
                {
                    string? normalizedLang = CaptionLanguageHelper.NormalizeOptionalLanguage(detectedLanguage);
                    if (string.Equals(normalizedLang, CaptionLanguageHelper.AutoLanguage, StringComparison.Ordinal))
                    {
                        normalizedLang = null;
                    }

                    if (string.Equals(_currentState.Line1, line1, StringComparison.Ordinal) &&
                        string.Equals(_currentState.Line2, line2, StringComparison.Ordinal) &&
                        string.Equals(_currentState.Line3, line3, StringComparison.Ordinal) &&
                        _currentState.IsTranslated == isTranslated &&
                        _currentState.ExpiresAtUtc is null)
                    {
                        return false;
                    }

                    long nextSeq = _currentState.SequenceNumber + 1;
                    nextState = _currentState with
                    {
                        Line1 = line1,
                        Line2 = line2,
                        Line3 = line3,
                        DetectedLanguage = normalizedLang ?? _currentState.DetectedLanguage,
                        IsTranslated = isTranslated,
                        SequenceNumber = nextSeq,
                        UpdatedAtUtc = now,
                        ExpiresAtUtc = null
                    };
                    _currentState = nextState;

                    string combinedVisible = string.Join(' ', visibleLines);
                    broadcastEvent = new CaptionBroadcastEvent(
                        SequenceNumber: nextSeq,
                        TimestampUtc: now,
                        SourceLanguage: normalizedLang ?? _currentState.DetectedLanguage,
                        Text: combinedVisible,
                        TranslatedText: isTranslated ? combinedVisible : null,
                        IsFinal: true,
                        IsCleared: false);
                }
            }
        }

        if (nextState is not null)
        {
            DisplayStateChanged?.Invoke(this, nextState);
        }

        if (broadcastEvent is not null)
        {
            BroadcastEventEmitted?.Invoke(this, broadcastEvent);
        }

        return nextState is not null;
    }

    private static List<string> WrapTimedLines(string text, int maxCharsPerLine, int maxLines)
    {
        int clampedMaxChars = Math.Clamp(maxCharsPerLine, CaptionsSettings.MinMaxCharsPerLine, CaptionsSettings.MaxMaxCharsPerLine);
        int clampedMaxLines = Math.Clamp(maxLines, CaptionsSettings.MinMaxLines, CaptionsSettings.MaxMaxLines);

        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        if (!normalized.Contains('\n'))
        {
            return WrapAndRollLines(normalized, clampedMaxChars, clampedMaxLines);
        }

        string[] explicitLines = normalized.Split('\n');
        var wrapped = new List<string>(explicitLines.Length + 2);

        for (int i = 0; i < explicitLines.Length; i++)
        {
            string segment = explicitLines[i].Trim();
            if (segment.Length == 0)
            {
                continue;
            }

            List<string> partLines = WrapAndRollLines(segment, clampedMaxChars, CaptionsSettings.MaxMaxLines * 4);
            for (int j = 0; j < partLines.Count; j++)
            {
                wrapped.Add(partLines[j]);
            }
        }

        if (wrapped.Count <= clampedMaxLines)
        {
            return wrapped;
        }

        return wrapped.GetRange(wrapped.Count - clampedMaxLines, clampedMaxLines);
    }

    /// <summary>
    /// Svuota istantaneamente il testo in onda e blocca ogni nuovo segmento finché non viene chiamato ResumeFromPanic().
    /// </summary>
    public void TriggerPanicClear()
    {
        CaptionDisplayState nextState;
        CaptionBroadcastEvent clearEvent;

        lock (_sync)
        {
            if (_currentState.Status != CaptionPipelineStatus.PanicMuted)
            {
                _statusBeforePanic = _currentState.Status;
            }

            _committedSegments.Clear();
            _interimSegment = null;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            long nextSeq = _currentState.SequenceNumber + 1;

            nextState = _currentState with
            {
                IsPanicMuted = true,
                Status = CaptionPipelineStatus.PanicMuted,
                Line1 = string.Empty,
                Line2 = string.Empty,
                Line3 = string.Empty,
                IsTranslated = false,
                SequenceNumber = nextSeq,
                UpdatedAtUtc = now,
                ExpiresAtUtc = null
            };
            _currentState = nextState;

            clearEvent = new CaptionBroadcastEvent(
                SequenceNumber: nextSeq,
                TimestampUtc: now,
                SourceLanguage: null,
                Text: string.Empty,
                TranslatedText: null,
                IsFinal: true,
                IsCleared: true);
        }

        DisplayStateChanged?.Invoke(this, nextState);
        BroadcastEventEmitted?.Invoke(this, clearEvent);
    }

    /// <summary>
    /// Riattiva la ricezione del testo dopo un Panic Clear.
    /// </summary>
    public void ResumeFromPanic()
    {
        CaptionDisplayState? nextState = null;

        lock (_sync)
        {
            if (!_currentState.IsPanicMuted)
            {
                return;
            }

            CaptionPipelineStatus restoredStatus = _statusBeforePanic == CaptionPipelineStatus.PanicMuted
                ? CaptionPipelineStatus.Running
                : _statusBeforePanic;

            DateTimeOffset now = _timeProvider.GetUtcNow();
            nextState = _currentState with
            {
                IsPanicMuted = false,
                Status = restoredStatus,
                SequenceNumber = _currentState.SequenceNumber + 1,
                UpdatedAtUtc = now
            };
            _currentState = nextState;
        }

        if (nextState is not null)
        {
            DisplayStateChanged?.Invoke(this, nextState);
        }
    }

    /// <summary>
    /// Controlla se il timer di auto-clear per silenzio è scaduto e, in tal caso, svuota le righe visibili.
    /// </summary>
    public bool CheckExpiration()
    {
        CaptionDisplayState? nextState = null;
        CaptionBroadcastEvent? clearEvent = null;

        lock (_sync)
        {
            DateTimeOffset? expiresAt = _currentState.ExpiresAtUtc;
            if (!expiresAt.HasValue)
            {
                return false;
            }

            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (now < expiresAt.Value)
            {
                return false;
            }

            _committedSegments.Clear();
            _interimSegment = null;

            long nextSeq = _currentState.SequenceNumber + 1;
            nextState = _currentState with
            {
                Line1 = string.Empty,
                Line2 = string.Empty,
                Line3 = string.Empty,
                IsTranslated = false,
                SequenceNumber = nextSeq,
                UpdatedAtUtc = now,
                ExpiresAtUtc = null
            };
            _currentState = nextState;

            clearEvent = new CaptionBroadcastEvent(
                SequenceNumber: nextSeq,
                TimestampUtc: now,
                SourceLanguage: null,
                Text: string.Empty,
                TranslatedText: null,
                IsFinal: true,
                IsCleared: true);
        }

        DisplayStateChanged?.Invoke(this, nextState);
        BroadcastEventEmitted?.Invoke(this, clearEvent);
        return true;
    }

    /// <summary>
    /// Formatta il testo in righe broadcast con word-wrap sui confini di parola
    /// (spezzando una singola parola solo se supera maxCharsPerLine) e mantiene le ultime maxLines righe.
    /// </summary>
    public static List<string> WrapAndRollLines(string text, int maxCharsPerLine, int maxLines)
    {
        int clampedMaxChars = Math.Clamp(maxCharsPerLine, CaptionsSettings.MinMaxCharsPerLine, CaptionsSettings.MaxMaxCharsPerLine);
        int clampedMaxLines = Math.Clamp(maxLines, CaptionsSettings.MinMaxLines, CaptionsSettings.MaxMaxLines);

        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string[] words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var wrapped = new List<string>(words.Length);
        string currentLine = string.Empty;

        for (int i = 0; i < words.Length; i++)
        {
            string word = words[i];
            if (word.Length > clampedMaxChars)
            {
                if (currentLine.Length > 0)
                {
                    wrapped.Add(currentLine);
                    currentLine = string.Empty;
                }

                int offset = 0;
                while (offset < word.Length)
                {
                    int chunkLen = Math.Min(clampedMaxChars, word.Length - offset);
                    string chunk = word.Substring(offset, chunkLen);
                    offset += chunkLen;

                    if (offset < word.Length)
                    {
                        wrapped.Add(chunk);
                    }
                    else
                    {
                        currentLine = chunk;
                    }
                }

                continue;
            }

            if (currentLine.Length == 0)
            {
                currentLine = word;
            }
            else if (currentLine.Length + 1 + word.Length <= clampedMaxChars)
            {
                currentLine = $"{currentLine} {word}";
            }
            else
            {
                wrapped.Add(currentLine);
                currentLine = word;
            }
        }

        if (currentLine.Length > 0)
        {
            wrapped.Add(currentLine);
        }

        if (wrapped.Count <= clampedMaxLines)
        {
            return wrapped;
        }

        return wrapped.GetRange(wrapped.Count - clampedMaxLines, clampedMaxLines);
    }

    private string? GetPreviousCommittedTextForComparisonLocked(Guid segmentId, bool isFinal)
    {
        if (_committedSegments.Count == 0)
        {
            return null;
        }

        // Se stiamo aggiornando in-place lo stesso segmento finale già confermato, confronta con quello precedente.
        if (isFinal && segmentId != Guid.Empty && _committedSegments[^1].Id == segmentId)
        {
            return _committedSegments.Count >= 2 ? _committedSegments[^2].Text : null;
        }

        return _committedSegments[^1].Text;
    }

    private bool UpdateRollingBufferLocked(Guid segmentId, string displayText, bool isFinal)
    {
        if (!isFinal)
        {
            // Sostituisce sempre la bozza attiva corrente anziché accodare/duplicare intermedi
            _interimSegment = new BufferedSegment(segmentId, displayText);
            return true;
        }

        _interimSegment = null;

        if (segmentId != Guid.Empty &&
            _committedSegments.Count > 0 &&
            _committedSegments[^1].Id == segmentId)
        {
            _committedSegments[^1] = new BufferedSegment(segmentId, displayText);
        }
        else if (_committedSegments.Count > 0 &&
                 string.Equals(_committedSegments[^1].Text, displayText, StringComparison.OrdinalIgnoreCase))
        {
            // Evita duplicati identici consecutivi sullo stesso enunciato.
            return false;
        }
        else
        {
            _committedSegments.Add(new BufferedSegment(segmentId, displayText));
        }

        TrimCommittedBufferLocked();
        return true;
    }

    private void TrimCommittedBufferLocked()
    {
        int totalChars = 0;
        for (int i = _committedSegments.Count - 1; i >= 0; i--)
        {
            totalChars += _committedSegments[i].Text.Length + 1;
            if (totalChars > MaxBufferedChars && i > 0)
            {
                _committedSegments.RemoveRange(0, i);
                break;
            }
        }
    }

    private string BuildCombinedTextLocked()
    {
        if (_committedSegments.Count == 0)
        {
            return _interimSegment?.Text ?? string.Empty;
        }

        if (_interimSegment is null && _committedSegments.Count == 1)
        {
            return _committedSegments[0].Text;
        }

        var parts = new List<string>(_committedSegments.Count + 1);
        for (int i = 0; i < _committedSegments.Count; i++)
        {
            parts.Add(_committedSegments[i].Text);
        }

        if (_interimSegment is { } interim)
        {
            parts.Add(interim.Text);
        }

        return string.Join(' ', parts);
    }

    private readonly record struct BufferedSegment(Guid Id, string Text);
}
