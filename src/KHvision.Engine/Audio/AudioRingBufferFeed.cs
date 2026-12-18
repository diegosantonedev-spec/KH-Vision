using System.Diagnostics;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Audio;

/// <summary>
/// Ring-buffer stereo 48.000 Hz 32-bit IEEE Float (zero allocazioni sul thread WASAPI) con gestione distinta
/// tra bus attivo (capienza piena 2.0s, zero tagli prematuri, zero corruzione tra writer/reader) e bus inattivo
/// (finestra scorrevole fresca ~300ms per CUT/FADE/CUE istantanei senza mai bloccare il decoder).
/// </summary>
internal sealed class AudioRingBufferFeed : IAudioSourceFeed
{
    public const int TargetSampleRate = 48000;
    public const int TargetChannels = 2;
    public const int FloatsPerSecond = TargetSampleRate * TargetChannels; // 96.000 float/s

    // Capacità fisica: 2.0 secondi stereo a 48kHz (192.000 float, ben oltre il minimo di 1.0s)
    // Assorbe senza overrun anche burst di interleaving MP4/MKV da 0.5–1.0s.
    private const int CapacityFloats = FloatsPerSecond * 2;

    // Finestra fresca predefinita per un bus INATTIVO (~300ms stereo)
    private const int DefaultInactiveFreshWindowFloats = (FloatsPerSecond * 300) / 1000; // 28.800 float
    private const int MinInactiveFreshWindowFloats = (FloatsPerSecond * 200) / 1000;     // 19.200 float
    private const int MaxInactiveFreshWindowFloats = (FloatsPerSecond * 400) / 1000;     // 38.400 float

    // Un bus è considerato attivo se è stato interrogato da WASAPI o dal meter pump negli ultimi 220ms
    private static readonly long ActiveBusTimeoutTicks = (long)(Stopwatch.Frequency * 0.220);

    private readonly object _ringLock = new();
    private readonly float[] _ring = new float[CapacityFloats];

    private int _readPos;
    private int _writePos;
    private int _count;

    // Timestamp PTS (in secondi normalizzati) corrispondente alla fine dell'ultimo campione scritto
    private double _lastWrittenEndPtsSeconds;
    private bool _hasAudioPts;

    // Stato atomico tra produttore (FFmpeg) e consumatore (WASAPI)
    private volatile bool _isPlaying;
    private volatile bool _isPrebuffering;
    private int _bufferedFloatsSnapshot;
    private long _lastPolledTimestamp;
    private long _lastConsumedTimestamp;

    // Diagnostica underrun/overrun (zero allocazioni)
    private long _underrunCount;
    private long _overrunCount;

    // Rampa anti-click (~4ms) solo sul thread consumatore
    private float _envelope;

    public AudioRingBufferFeed(string sourceId, string busLabel)
    {
        SourceId = sourceId;
        BusLabel = busLabel;
    }

    public string SourceId { get; }
    public string BusLabel { get; }

    public int BufferedFloats => Volatile.Read(ref _bufferedFloatsSnapshot);

    public double BufferedSeconds => Volatile.Read(ref _bufferedFloatsSnapshot) / (double)FloatsPerSecond;

    public bool IsActivelyConsumed
    {
        get
        {
            long last = Volatile.Read(ref _lastPolledTimestamp);
            if (last == 0)
            {
                return false;
            }

            return (Stopwatch.GetTimestamp() - last) <= ActiveBusTimeoutTicks;
        }
    }

    public long UnderrunCount => Volatile.Read(ref _underrunCount);
    public long OverrunCount => Volatile.Read(ref _overrunCount);

    public void SetPlaying(bool playing)
    {
        _isPlaying = playing;
    }

    public void SetPrebuffering(bool prebuffering)
    {
        _isPrebuffering = prebuffering;
    }

    public void Clear()
    {
        lock (_ringLock)
        {
            _readPos = 0;
            _writePos = 0;
            _count = 0;
            _hasAudioPts = false;
            _lastWrittenEndPtsSeconds = 0.0;
            Volatile.Write(ref _bufferedFloatsSnapshot, 0);
        }

        Volatile.Write(ref _lastConsumedTimestamp, 0);
    }

    public void ResetDiagnostics()
    {
        Interlocked.Exchange(ref _underrunCount, 0);
        Interlocked.Exchange(ref _overrunCount, 0);
    }

    /// <summary>
    /// Restituisce la posizione temporale esatta (in secondi) del campione attualmente in uscita sul bus attivo,
    /// interpolata tra un callback WASAPI e il successivo per un lip-sync privo di drift.
    /// </summary>
    public bool TryGetPlayheadSeconds(out double playheadSeconds)
    {
        if (!_isPlaying || _isPrebuffering || !IsActivelyConsumed)
        {
            playheadSeconds = 0.0;
            return false;
        }

        double endPts;
        int bufferedFloats;
        bool hasPts;

        lock (_ringLock)
        {
            hasPts = _hasAudioPts;
            endPts = _lastWrittenEndPtsSeconds;
            bufferedFloats = _count;
        }

        if (!hasPts)
        {
            playheadSeconds = 0.0;
            return false;
        }

        double bufferedSec = bufferedFloats / (double)FloatsPerSecond;
        double interpSec = 0.0;
        long lastConsumed = Volatile.Read(ref _lastConsumedTimestamp);
        if (lastConsumed > 0)
        {
            double elapsed = (Stopwatch.GetTimestamp() - lastConsumed) / (double)Stopwatch.Frequency;
            interpSec = Math.Clamp(elapsed, 0.0, 0.040);
        }

        playheadSeconds = Math.Max(0.0, endPts - bufferedSec + interpSec);
        return true;
    }

    /// <summary>
    /// Chiamato esclusivamente dal thread demux/audio FFmpeg.
    /// Non blocca mai il decoder e non sovrascrive mai i campioni durante la lettura del thread WASAPI.
    /// - Se il bus è ATTIVO (o in pre-buffering), usa l'intera capienza da 2.0s (evita overrun su burst MP4).
    /// - Se il bus è INATTIVO, mantiene una finestra scorrevole fresca allineata al bus attivo (~200–400ms).
    /// </summary>
    public void WriteSamples(ReadOnlySpan<float> samples, double endPtsSeconds, int? syncInactiveWindowFloats = null)
    {
        int toWrite = samples.Length & ~1; // allineamento stereo L/R
        if (toWrite <= 0)
        {
            return;
        }

        if (toWrite > CapacityFloats)
        {
            samples = samples.Slice(toWrite - CapacityFloats, CapacityFloats);
            toWrite = CapacityFloats;
        }

        bool isActive = IsActivelyConsumed || _isPrebuffering;
        int maxAllowedFloats = isActive
            ? CapacityFloats
            : Math.Clamp(
                (syncInactiveWindowFloats ?? DefaultInactiveFreshWindowFloats) & ~1,
                MinInactiveFreshWindowFloats,
                MaxInactiveFreshWindowFloats);

        if (toWrite > maxAllowedFloats)
        {
            samples = samples.Slice(toWrite - maxAllowedFloats, maxAllowedFloats);
            toWrite = maxAllowedFloats;
        }

        bool activeOverrun = false;

        lock (_ringLock)
        {
            int overflow = (_count + toWrite) - maxAllowedFloats;
            if (overflow > 0)
            {
                int drop = Math.Min(_count, (overflow + 1) & ~1);
                _readPos = (_readPos + drop) % CapacityFloats;
                _count -= drop;

                // Conta overrun solo se un bus ATTIVO ha davvero superato i 2.0s di capienza
                if (isActive && !_isPrebuffering)
                {
                    activeOverrun = true;
                }
            }

            int firstPart = Math.Min(toWrite, CapacityFloats - _writePos);
            samples.Slice(0, firstPart).CopyTo(_ring.AsSpan(_writePos, firstPart));

            int remaining = toWrite - firstPart;
            if (remaining > 0)
            {
                samples.Slice(firstPart, remaining).CopyTo(_ring.AsSpan(0, remaining));
            }

            _writePos = (_writePos + toWrite) % CapacityFloats;
            _count += toWrite;

            if (endPtsSeconds >= 0.0)
            {
                _lastWrittenEndPtsSeconds = endPtsSeconds;
                _hasAudioPts = true;
            }

            Volatile.Write(ref _bufferedFloatsSnapshot, _count);
        }

        if (activeOverrun)
        {
            Interlocked.Increment(ref _overrunCount);
        }
    }

    /// <summary>
    /// Chiamato dal thread WASAPI (o dal meter pump quando il dispositivo è Off).
    /// Zero allocazioni; protetto da lock leggero sub-microsecondo contro corruzioni concorrenti.
    /// </summary>
    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        Volatile.Write(ref _lastPolledTimestamp, nowTicks);

        int alignedCount = sampleCount & ~1;
        if (alignedCount <= 0)
        {
            return;
        }

        if (!_isPlaying || _isPrebuffering)
        {
            _envelope = 0.0f;
            Array.Clear(buffer, offset, sampleCount);
            return;
        }

        int toRead;
        lock (_ringLock)
        {
            if (_count < 2)
            {
                toRead = 0;
            }
            else
            {
                toRead = Math.Min(alignedCount, _count) & ~1;
                int firstPart = Math.Min(toRead, CapacityFloats - _readPos);
                Array.Copy(_ring, _readPos, buffer, offset, firstPart);

                int remaining = toRead - firstPart;
                if (remaining > 0)
                {
                    Array.Copy(_ring, 0, buffer, offset + firstPart, remaining);
                }

                _readPos = (_readPos + toRead) % CapacityFloats;
                _count -= toRead;
                Volatile.Write(ref _bufferedFloatsSnapshot, _count);
            }
        }

        if (toRead > 0)
        {
            Volatile.Write(ref _lastConsumedTimestamp, nowTicks);
        }

        if (toRead < alignedCount)
        {
            Interlocked.Increment(ref _underrunCount);

            if (toRead == 0)
            {
                _envelope = 0.0f;
                Array.Clear(buffer, offset, sampleCount);
                return;
            }

            Array.Clear(buffer, offset + toRead, sampleCount - toRead);
        }
        else if (alignedCount < sampleCount)
        {
            buffer[offset + alignedCount] = 0.0f;
        }

        // Breve rampa anti-click (~4ms) solo al primo avvio / ripresa da pausa o seek
        if (_envelope < 0.999f)
        {
            float step = 1.0f / Math.Max(1.0f, sampleRate * 0.004f);
            int frames = toRead / 2;
            for (int i = 0; i < frames && _envelope < 1.0f; i++)
            {
                _envelope = Math.Min(1.0f, _envelope + step);
                int idx = offset + i * 2;
                buffer[idx] *= _envelope;
                buffer[idx + 1] *= _envelope;
            }
        }
    }
}

/// <summary>
/// Coppia indipendente di ring-buffer (PGM Master e PVW Cue) per una sorgente media FFmpeg.
/// Garantisce zero furti di campioni durante FADE/Cue e allineamento istantaneo del bus inattivo.
/// </summary>
internal sealed class DualBusAudioRingFeed : IDualBusAudioSourceFeed
{
    private readonly AudioRingBufferFeed _programRing;
    private readonly AudioRingBufferFeed _previewRing;

    public DualBusAudioRingFeed(string sourceId)
    {
        SourceId = sourceId;
        _programRing = new AudioRingBufferFeed(sourceId, "PGM");
        _previewRing = new AudioRingBufferFeed(sourceId, "PVW");
    }

    public string SourceId { get; }

    public IAudioSourceFeed ProgramFeed => _programRing;
    public IAudioSourceFeed PreviewFeed => _previewRing;

    public bool HasAnyActiveBus => _programRing.IsActivelyConsumed || _previewRing.IsActivelyConsumed;

    public double MaxBufferedSeconds => Math.Max(_programRing.BufferedSeconds, _previewRing.BufferedSeconds);

    public double MinActiveBufferedSeconds
    {
        get
        {
            bool pgmActive = _programRing.IsActivelyConsumed;
            bool pvwActive = _previewRing.IsActivelyConsumed;

            if (pgmActive && pvwActive)
            {
                return Math.Min(_programRing.BufferedSeconds, _previewRing.BufferedSeconds);
            }

            if (pgmActive)
            {
                return _programRing.BufferedSeconds;
            }

            if (pvwActive)
            {
                return _previewRing.BufferedSeconds;
            }

            return 0.0;
        }
    }

    public double MaxActiveBufferedSeconds
    {
        get
        {
            bool pgmActive = _programRing.IsActivelyConsumed;
            bool pvwActive = _previewRing.IsActivelyConsumed;

            if (pgmActive && pvwActive)
            {
                return Math.Max(_programRing.BufferedSeconds, _previewRing.BufferedSeconds);
            }

            if (pgmActive)
            {
                return _programRing.BufferedSeconds;
            }

            if (pvwActive)
            {
                return _previewRing.BufferedSeconds;
            }

            return 0.0;
        }
    }

    public void SetPlaying(bool playing)
    {
        _programRing.SetPlaying(playing);
        _previewRing.SetPlaying(playing);
    }

    public void SetPrebuffering(bool prebuffering)
    {
        _programRing.SetPrebuffering(prebuffering);
        _previewRing.SetPrebuffering(prebuffering);
    }

    public void Clear()
    {
        _programRing.Clear();
        _previewRing.Clear();
    }

    public void ResetDiagnostics()
    {
        _programRing.ResetDiagnostics();
        _previewRing.ResetDiagnostics();
    }

    public bool TryGetActivePlayheadSeconds(out double playheadSeconds)
    {
        // Priorità al bus Program (Master PA) quando entrambi i bus sono attivi sulla stessa sorgente
        if (_programRing.TryGetPlayheadSeconds(out playheadSeconds))
        {
            return true;
        }

        return _previewRing.TryGetPlayheadSeconds(out playheadSeconds);
    }

    public void WriteSamples(ReadOnlySpan<float> samples, double endPtsSeconds)
    {
        bool pgmActive = _programRing.IsActivelyConsumed;
        bool pvwActive = _previewRing.IsActivelyConsumed;

        // Se un bus è attivo e l'altro è inattivo, mantiene il bus inattivo allineato allo stesso anticipo
        // così un CUT / FADE / attivazione CUE parte in perfetta sincronia senza buchi né salti.
        int? pgmSyncWindow = !pgmActive && pvwActive ? _previewRing.BufferedFloats : null;
        int? pvwSyncWindow = !pvwActive && pgmActive ? _programRing.BufferedFloats : null;

        _programRing.WriteSamples(samples, endPtsSeconds, pgmSyncWindow);
        _previewRing.WriteSamples(samples, endPtsSeconds, pvwSyncWindow);
    }

    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        _programRing.ReadSamples(buffer, offset, sampleCount, sampleRate, isTestToneEnabled);
    }

    public string FormatDiagnosticSummary()
    {
        return $"PGM(act={(_programRing.IsActivelyConsumed ? 1 : 0)}, buf={_programRing.BufferedSeconds * 1000.0:0}ms, und={_programRing.UnderrunCount}, ovr={_programRing.OverrunCount}) | " +
               $"PVW(act={(_previewRing.IsActivelyConsumed ? 1 : 0)}, buf={_previewRing.BufferedSeconds * 1000.0:0}ms, und={_previewRing.UnderrunCount}, ovr={_previewRing.OverrunCount})";
    }
}
