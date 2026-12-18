using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.Engine.Timers;

/// <summary>
/// Connettore nativo di rete locale per KH Timer (UDP JSON + testo MM:SS, zero dipendenze esterne).
/// Include watchdog di timeout (>5s -> stato 'In attesa') e simulatore locale di test (01:15 -> Overtime).
/// </summary>
public sealed class UdpKhTimerConnector : IKhTimerConnector
{
    private static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(5);

    private readonly IAppLogger _logger;
    private readonly object _syncLock = new();

    private KhTimerSettings _settings = KhTimerSettings.Default;
    private KhTimerState _currentState = KhTimerState.Disconnected;

    private CancellationTokenSource? _listenerCts;
    private UdpClient? _udpClient;
    private Task? _listenerTask;
    private Timer? _watchdogTimer;

    // Stato simulatore locale
    private Timer? _simTimer;
    private bool _isSimulating;
    private int _simRemainingSeconds;
    private int _simElapsedSeconds;
    private string? _simTitle;

    private bool _started;
    private bool _disposed;

    public UdpKhTimerConnector(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public KhTimerState CurrentState
    {
        get { lock (_syncLock) return _currentState; }
    }

    public KhTimerSettings Settings
    {
        get { lock (_syncLock) return _settings; }
    }

    public bool IsSimulating
    {
        get { lock (_syncLock) return _isSimulating; }
    }

    public event Action<KhTimerState>? StateChanged;
    public event Action<string>? ConnectorAlert;

    public void Start()
    {
        lock (_syncLock)
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            _watchdogTimer = new Timer(OnWatchdogTick, null, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500));

            if (_settings.Enabled)
            {
                StartUdpListenerLocked(_settings.UdpPort);
            }
            else
            {
                UpdateStateLocked(BuildDisconnectedState("Disattivato"));
            }
        }
    }

    public void Stop()
    {
        lock (_syncLock)
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            StopSimulationLocked(emitState: false);
            StopUdpListenerLocked();
            _watchdogTimer?.Dispose();
            _watchdogTimer = null;
        }
    }

    public void UpdateSettings(KhTimerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        int safePort = Math.Clamp(settings.UdpPort, 1024, 65535);
        int safeWarn = Math.Clamp(settings.WarningThresholdSeconds, 5, 3600);
        KhTimerSettings normalized = settings with
        {
            UdpPort = safePort,
            WarningThresholdSeconds = safeWarn
        };

        KhTimerState? stateToEmit = null;

        lock (_syncLock)
        {
            bool listenerNeedsRestart = _started &&
                (_settings.Enabled != normalized.Enabled || _settings.UdpPort != normalized.UdpPort);

            _settings = normalized;

            // Aggiorna la soglia warning anche sullo stato corrente
            if (_currentState.WarningThresholdSeconds != normalized.WarningThresholdSeconds)
            {
                _currentState = _currentState with { WarningThresholdSeconds = normalized.WarningThresholdSeconds };
                stateToEmit = _currentState;
            }

            if (listenerNeedsRestart)
            {
                StopUdpListenerLocked();

                if (normalized.Enabled)
                {
                    StartUdpListenerLocked(normalized.UdpPort);
                    if (!_isSimulating)
                    {
                        _currentState = BuildDisconnectedState($"In attesa UDP :{normalized.UdpPort}");
                        stateToEmit = _currentState;
                    }
                }
                else if (!_isSimulating)
                {
                    _currentState = BuildDisconnectedState("Disattivato");
                    stateToEmit = _currentState;
                }
            }
        }

        if (stateToEmit is not null)
        {
            StateChanged?.Invoke(stateToEmit);
        }
    }

    public void StartSimulation(int initialSeconds = 75, string? partTitle = "Discorso Principale (Test)")
    {
        KhTimerState snapshot;

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            _simTimer?.Dispose();
            _isSimulating = true;
            _simRemainingSeconds = initialSeconds;
            _simElapsedSeconds = 0;
            _simTitle = string.IsNullOrWhiteSpace(partTitle) ? "Simulazione KH Timer" : partTitle.Trim();

            snapshot = BuildSimulationStateLocked();
            _currentState = snapshot;
            _simTimer = new Timer(OnSimulationTick, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        }

        _logger.Info("KhTimer", $"Simulatore KH Timer avviato ({initialSeconds}s -> Overtime)");
        StateChanged?.Invoke(snapshot);
    }

    public void StopSimulation()
    {
        KhTimerState? snapshot = null;

        lock (_syncLock)
        {
            if (!_isSimulating)
            {
                return;
            }

            StopSimulationLocked(emitState: false);
            string proto = _settings.Enabled ? $"In attesa UDP :{_settings.UdpPort}" : "Disattivato";
            _currentState = BuildDisconnectedState(proto);
            snapshot = _currentState;
        }

        _logger.Info("KhTimer", "Simulatore KH Timer fermato");
        if (snapshot is not null)
        {
            StateChanged?.Invoke(snapshot);
        }
    }

    private void StopSimulationLocked(bool emitState)
    {
        _simTimer?.Dispose();
        _simTimer = null;
        _isSimulating = false;

        if (emitState)
        {
            string proto = _settings.Enabled ? $"In attesa UDP :{_settings.UdpPort}" : "Disattivato";
            _currentState = BuildDisconnectedState(proto);
        }
    }

    private void OnSimulationTick(object? state)
    {
        KhTimerState? snapshot = null;

        lock (_syncLock)
        {
            if (_disposed || !_isSimulating)
            {
                return;
            }

            _simRemainingSeconds--;
            _simElapsedSeconds++;
            snapshot = BuildSimulationStateLocked();
            _currentState = snapshot;
        }

        StateChanged?.Invoke(snapshot);
    }

    private KhTimerState BuildSimulationStateLocked()
    {
        bool overtime = _simRemainingSeconds < 0;
        TimeSpan remaining = TimeSpan.FromSeconds(_simRemainingSeconds);
        TimeSpan elapsed = TimeSpan.FromSeconds(_simElapsedSeconds);

        return new KhTimerState(
            IsConnected: true,
            IsRunning: true,
            IsOvertime: overtime,
            Remaining: remaining,
            Elapsed: elapsed,
            SpeakerOrPartTitle: _simTitle,
            WarningThresholdSeconds: _settings.WarningThresholdSeconds,
            LastPacketUtc: DateTime.UtcNow,
            ProtocolInfo: "Simulatore locale (test)",
            IsSimulating: true);
    }

    private void StartUdpListenerLocked(int port)
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.Client.Bind(new IPEndPoint(IPAddress.Any, port));

            var cts = new CancellationTokenSource();
            _udpClient = client;
            _listenerCts = cts;
            _listenerTask = Task.Run(() => ReceiveLoopAsync(client, port, cts.Token));

            if (!_isSimulating)
            {
                _currentState = BuildDisconnectedState($"In attesa UDP :{port}");
            }

            _logger.Info("KhTimer", $"Listener UDP KH Timer attivo sulla porta {port}");
        }
        catch (Exception ex)
        {
            _logger.Warn("KhTimer", $"Impossibile aprire porta UDP {port} per KH Timer: {ex.Message}");
            if (!_isSimulating)
            {
                _currentState = BuildDisconnectedState($"Porta UDP :{port} occupata");
            }

            ConnectorAlert?.Invoke($"KH Timer: porta UDP {port} non disponibile ({ex.Message})");
        }
    }

    private void StopUdpListenerLocked()
    {
        try
        {
            _listenerCts?.Cancel();
        }
        catch
        {
            // Ignora errori durante la cancellazione
        }

        try
        {
            _udpClient?.Close();
            _udpClient?.Dispose();
        }
        catch
        {
            // Ignora errori chiusura socket
        }

        _udpClient = null;
        _listenerCts?.Dispose();
        _listenerCts = null;
        _listenerTask = null;
    }

    private async Task ReceiveLoopAsync(UdpClient client, int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                UdpReceiveResult result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                if (result.Buffer.Length == 0)
                {
                    continue;
                }

                string payload = Encoding.UTF8.GetString(result.Buffer).Trim();
                if (string.IsNullOrEmpty(payload))
                {
                    continue;
                }

                int warningSec;
                lock (_syncLock)
                {
                    // Se il simulatore è attivo, mantiene priorità fino a StopSimulation()
                    if (_isSimulating)
                    {
                        continue;
                    }

                    warningSec = _settings.WarningThresholdSeconds;
                }

                if (TryParsePayload(payload, result.RemoteEndPoint, port, warningSec, out KhTimerState? parsed) && parsed is not null)
                {
                    lock (_syncLock)
                    {
                        if (_isSimulating || _disposed)
                        {
                            continue;
                        }

                        _currentState = parsed;
                    }

                    StateChanged?.Invoke(parsed);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("KhTimer", $"Pacchetto UDP non gestito su porta {port}: {ex.Message}");
            }
        }
    }

    private void OnWatchdogTick(object? state)
    {
        KhTimerState? disconnectedState = null;

        lock (_syncLock)
        {
            if (_disposed || !_started || _isSimulating || !_currentState.IsConnected)
            {
                return;
            }

            if (_currentState.LastPacketUtc.HasValue &&
                DateTime.UtcNow - _currentState.LastPacketUtc.Value > WatchdogTimeout)
            {
                string proto = _settings.Enabled ? $"In attesa UDP :{_settings.UdpPort}" : "Disattivato";
                _currentState = BuildDisconnectedState(proto);
                disconnectedState = _currentState;
            }
        }

        if (disconnectedState is not null)
        {
            _logger.Info("KhTimer", "Watchdog timeout (>5s): KH Timer passato in stato 'In attesa'");
            StateChanged?.Invoke(disconnectedState);
        }
    }

    private KhTimerState BuildDisconnectedState(string protocolInfo) =>
        new(
            IsConnected: false,
            IsRunning: false,
            IsOvertime: false,
            Remaining: TimeSpan.Zero,
            Elapsed: TimeSpan.Zero,
            SpeakerOrPartTitle: null,
            WarningThresholdSeconds: _settings.WarningThresholdSeconds,
            LastPacketUtc: null,
            ProtocolInfo: protocolInfo,
            IsSimulating: false);

    private void UpdateStateLocked(KhTimerState next)
    {
        _currentState = next;
    }

    /// <summary>
    /// Parser tollerante per pacchetti UDP KH Timer:
    /// 1) JSON (chiavi camelCase o snake_case: remainingSeconds / remaining_seconds / remaining,
    ///    elapsedSeconds / elapsed_seconds / elapsed, isRunning / is_running / running,
    ///    isOvertime / is_overtime / overtime, title / label / speaker / partTitle / part_title).
    /// 2) Testo semplice "MM:SS", "-MM:SS", "HH:MM:SS" o "-MM:SS|Titolo parte".
    /// </summary>
    internal static bool TryParsePayload(
        string payload,
        IPEndPoint? remoteEndPoint,
        int listeningPort,
        int defaultWarningThresholdSeconds,
        out KhTimerState? state)
    {
        state = null;
        string sourceTag = remoteEndPoint is not null
            ? $"UDP :{listeningPort} ({remoteEndPoint.Address})"
            : $"UDP :{listeningPort}";

        if (payload.StartsWith('{'))
        {
            return TryParseJson(payload, sourceTag, defaultWarningThresholdSeconds, out state);
        }

        return TryParsePlainText(payload, sourceTag, defaultWarningThresholdSeconds, out state);
    }

    private static bool TryParseJson(
        string json,
        string sourceTag,
        int defaultWarningThresholdSeconds,
        out KhTimerState? state)
    {
        state = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = doc.RootElement;

            bool hasRemaining = TryReadTimeSpanField(
                root,
                out TimeSpan remaining,
                out bool remainingNegative,
                "remainingSeconds", "remaining_seconds", "remainingSec", "remaining_sec", "remaining", "timeLeft", "time_left");

            TryReadTimeSpanField(
                root,
                out TimeSpan elapsed,
                out _,
                "elapsedSeconds", "elapsed_seconds", "elapsedSec", "elapsed_sec", "elapsed");

            if (!hasRemaining && elapsed == TimeSpan.Zero)
            {
                return false;
            }

            bool isRunning = TryReadBoolField(root, defaultValue: true, "isRunning", "is_running", "running", "active");
            bool explicitOvertime = TryReadBoolField(root, defaultValue: false, "isOvertime", "is_overtime", "overtime", "expired");
            bool isOvertime = explicitOvertime || remainingNegative || remaining < TimeSpan.Zero;

            if (isOvertime && remaining > TimeSpan.Zero)
            {
                remaining = -remaining;
            }

            string? title = TryReadStringField(root, "title", "speaker", "partTitle", "part_title", "label", "part", "name");
            int warnSec = TryReadIntField(root, defaultWarningThresholdSeconds, "warningThresholdSeconds", "warning_threshold_seconds", "warningSeconds", "warning_seconds");
            warnSec = Math.Clamp(warnSec, 5, 3600);

            state = new KhTimerState(
                IsConnected: true,
                IsRunning: isRunning,
                IsOvertime: isOvertime,
                Remaining: remaining,
                Elapsed: elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed,
                SpeakerOrPartTitle: string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
                WarningThresholdSeconds: warnSec,
                LastPacketUtc: DateTime.UtcNow,
                ProtocolInfo: $"{sourceTag} · JSON",
                IsSimulating: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParsePlainText(
        string text,
        string sourceTag,
        int defaultWarningThresholdSeconds,
        out KhTimerState? state)
    {
        state = null;
        string timePart = text;
        string? title = null;

        int pipeIdx = text.IndexOf('|');
        if (pipeIdx >= 0)
        {
            timePart = text[..pipeIdx].Trim();
            string after = text[(pipeIdx + 1)..].Trim();
            if (!string.IsNullOrEmpty(after))
            {
                title = after;
            }
        }

        if (!TryParseClockText(timePart, out TimeSpan remaining, out bool negative))
        {
            return false;
        }

        state = new KhTimerState(
            IsConnected: true,
            IsRunning: true,
            IsOvertime: negative || remaining < TimeSpan.Zero,
            Remaining: remaining,
            Elapsed: TimeSpan.Zero,
            SpeakerOrPartTitle: title,
            WarningThresholdSeconds: defaultWarningThresholdSeconds,
            LastPacketUtc: DateTime.UtcNow,
            ProtocolInfo: $"{sourceTag} · TEXT",
            IsSimulating: false);
        return true;
    }

    private static bool TryReadTimeSpanField(
        JsonElement root,
        out TimeSpan value,
        out bool isNegative,
        params string[] names)
    {
        value = TimeSpan.Zero;
        isNegative = false;

        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double secs))
            {
                isNegative = secs < 0.0;
                value = TimeSpan.FromSeconds(secs);
                return true;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                string? raw = prop.GetString();
                if (!string.IsNullOrWhiteSpace(raw) && TryParseClockText(raw.Trim(), out value, out isNegative))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryReadBoolField(JsonElement root, bool defaultValue, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.True)
            {
                return true;
            }

            if (prop.ValueKind == JsonValueKind.False)
            {
                return false;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num))
            {
                return num != 0;
            }

            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out bool parsed))
            {
                return parsed;
            }
        }

        return defaultValue;
    }

    private static int TryReadIntField(JsonElement root, int defaultValue, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int val))
            {
                return val;
            }
        }

        return defaultValue;
    }

    private static string? TryReadStringField(JsonElement root, params string[] names)
    {
        foreach (string name in names)
        {
            if (TryGetPropertyCaseInsensitive(root, name, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                string? val = prop.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                {
                    return val;
                }
            }
        }

        return null;
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement root, string targetName, out JsonElement value)
    {
        if (root.TryGetProperty(targetName, out value))
        {
            return true;
        }

        foreach (JsonProperty p in root.EnumerateObject())
        {
            if (string.Equals(p.Name, targetName, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryParseClockText(string raw, out TimeSpan result, out bool isNegative)
    {
        result = TimeSpan.Zero;
        isNegative = false;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string s = raw.Trim();
        if (s.StartsWith('-'))
        {
            isNegative = true;
            s = s[1..].Trim();
        }
        else if (s.StartsWith('+'))
        {
            s = s[1..].Trim();
        }

        string[] parts = s.Split(':');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec) &&
            m >= 0 && sec >= 0 && sec < 60)
        {
            TimeSpan ts = TimeSpan.FromSeconds(m * 60L + sec);
            result = isNegative ? -ts : ts;
            return true;
        }

        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m3) &&
            int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int s3) &&
            h >= 0 && m3 >= 0 && m3 < 60 && s3 >= 0 && s3 < 60)
        {
            TimeSpan ts = TimeSpan.FromSeconds(h * 3600L + m3 * 60L + s3);
            result = isNegative ? -ts : ts;
            return true;
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}
