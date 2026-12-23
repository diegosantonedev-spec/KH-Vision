using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.Engine.Timers;

/// <summary>
/// Client HTTP nativo per il server locale KH Timer (solo System.Net.Http + System.Text.Json).
/// Protocollo implementato alla lettera:
/// - POST /login (application/x-www-form-urlencoded via ByteArrayContent con Content-Length esatto, mai chunked)
///   oppure GET /pair?t=... per link QR Code -> estrazione cookie kht_sid da 303 See Other (solo in RAM, mai su disco)
/// - Zero header Origin / Referer / Sec-Fetch-Site
/// - Polling adattivo GET /api/state con If-None-Match (ETag), timeout 2500ms (1500ms RUNNING/INITIAL_COUNTDOWN, 3500ms IDLE/PAUSED)
/// - Stop immediato su 401 (AuthExpired) e 429 (RateLimited) senza retry automatici
/// - Interpolazione locale ogni 250ms su clock monotonico
/// - Sync GET /api/program al login e successivamente solo al cambio di progV (con If-None-Match)
/// - Best-effort POST /logout alla disconnessione
/// </summary>
public sealed class HttpKhTimerConnector : IKhTimerConnector
{
    private static readonly TimeSpan GetRequestTimeout = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan AuthRequestTimeout = TimeSpan.FromMilliseconds(5000);
    private static readonly TimeSpan LogoutRequestTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan ActivePollInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan InterpolationInterval = TimeSpan.FromMilliseconds(250);

    private readonly IAppLogger _logger;
    private readonly HttpClientHandler _httpHandler;
    private readonly HttpClient _httpClient;
    private readonly object _syncLock = new();

    private KhTimerState _currentState = KhTimerState.Disconnected;
    private KhTimerProgramSnapshot _currentProgram = KhTimerProgramSnapshot.Empty;

    // Credenziali di sessione esclusivamente in RAM (mai salvate su disco)
    private string _baseUrl = string.Empty;
    private string? _sessionCookie;
    private string? _lastStateEtag;
    private string? _lastProgramEtag;
    private int _lastFetchedProgramVersion = int.MinValue;

    // Ancora monotonica per interpolazione fluida ogni 250ms
    private double _anchorTimeLeftSeconds;
    private long _anchorStopwatchTick;
    private int _lastEmittedDisplaySecond = int.MinValue;
    private int _consecutiveNetworkErrors;

    private long _sessionGeneration;
    private CancellationTokenSource? _pollCts;
    private Task? _pollTask;
    private Timer? _interpolationTimer;
    private bool _disposed;

    public HttpKhTimerConnector(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _httpHandler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        };
        _httpClient = new HttpClient(_httpHandler, disposeHandler: false)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public KhTimerState CurrentState
    {
        get { lock (_syncLock) return _currentState; }
    }

    public KhTimerProgramSnapshot CurrentProgram
    {
        get { lock (_syncLock) return _currentProgram; }
    }

    public event Action<KhTimerState>? StateChanged;
    public event Action<KhTimerProgramSnapshot>? ProgramChanged;
    public event Action<string>? ConnectorAlert;

    public async Task<KhTimerConnectResult> ConnectAsync(string serverUrlOrPairUrl, string? pin, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, LocalizationService.Instance.Get("KhTimer_Err_Disposed"), null);
        }

        if (!TryParseServerInput(serverUrlOrPairUrl, out string baseUrl, out string? pairAbsoluteUrl, out string? parseError))
        {
            var errState = BuildStatusState(KhTimerConnectionStatus.Error, parseError ?? LocalizationService.Instance.Get("KhTimer_Err_InvalidUrl"), string.Empty);
            SetStateAndNotify(errState);
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, errState.StatusMessage, null);
        }

        // Arresta eventuale sessione precedente senza bloccare
        await StopSessionInternalAsync(sendLogout: true).ConfigureAwait(false);

        long generation;
        lock (_syncLock)
        {
            if (_disposed)
            {
                return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, LocalizationService.Instance.Get("KhTimer_Err_Disposed"), baseUrl);
            }

            generation = ++_sessionGeneration;
            _baseUrl = baseUrl;
            _sessionCookie = null;
            _lastStateEtag = null;
            _lastProgramEtag = null;
            _lastFetchedProgramVersion = int.MinValue;
            _consecutiveNetworkErrors = 0;
            _currentProgram = KhTimerProgramSnapshot.Empty;
            _currentState = BuildStatusState(KhTimerConnectionStatus.Connecting, LocalizationService.Instance.Get("KhTimer_Status_ConnectingDetail"), baseUrl);
        }

        StateChanged?.Invoke(CurrentState);
        ProgramChanged?.Invoke(KhTimerProgramSnapshot.Empty);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(AuthRequestTimeout);

            HttpResponseMessage response;
            if (!string.IsNullOrEmpty(pairAbsoluteUrl))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, pairAbsoluteUrl);
                response = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                string safePin = pin ?? string.Empty;
                if (safePin.Length > 64)
                {
                    safePin = safePin[..64];
                }

                byte[] bodyBytes = Encoding.UTF8.GetBytes($"pwd={Uri.EscapeDataString(safePin)}");
                using var content = new ByteArrayContent(bodyBytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");
                content.Headers.ContentLength = bodyBytes.Length;

                using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/login")
                {
                    Content = content
                };

                response = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.SeeOther)
                {
                    string? sid = ExtractKhtSidCookie(response);
                    if (string.IsNullOrWhiteSpace(sid))
                    {
                        string missingMsg = LocalizationService.Instance.Get("KhTimer_Err_MissingCookie");
                        _logger.Warn("KhTimer", missingMsg);
                        var missingState = BuildStatusState(KhTimerConnectionStatus.Error, missingMsg, baseUrl);
                        SetStateIfCurrentGeneration(generation, missingState);
                        return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, missingMsg, baseUrl);
                    }

                    CancellationTokenSource pollCts;
                    lock (_syncLock)
                    {
                        if (_disposed || generation != _sessionGeneration)
                        {
                            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Disconnected, LocalizationService.Instance.Get("KhTimer_Err_Canceled"), baseUrl);
                        }

                        _sessionCookie = sid;
                        _consecutiveNetworkErrors = 0;
                        _currentState = BuildStatusState(KhTimerConnectionStatus.Connected, LocalizationService.Instance.Get("KhTimer_Status_ConnectedDetail"), baseUrl);
                        pollCts = new CancellationTokenSource();
                        _pollCts = pollCts;
                    }

                    _logger.Info("KhTimer", $"Autenticazione KH Timer riuscita su {baseUrl} ({(!string.IsNullOrEmpty(pairAbsoluteUrl) ? "QR /pair" : "PIN /login")})");
                    StateChanged?.Invoke(CurrentState);

                    // Sync immediato stato + programma, poi avvio polling adattivo e interpolazione 250ms
                    bool initialOk = await FetchStateOnceAsync(generation, pollCts.Token).ConfigureAwait(false);
                    if (initialOk && IsCurrentSessionActive(generation))
                    {
                        await FetchProgramOnceAsync(generation, forceBypassEtag: true, pollCts.Token).ConfigureAwait(false);
                    }

                    if (IsCurrentSessionActive(generation))
                    {
                        lock (_syncLock)
                        {
                            if (!_disposed && generation == _sessionGeneration && _pollCts == pollCts)
                            {
                                _interpolationTimer?.Dispose();
                                _interpolationTimer = new Timer(
                                    OnInterpolationTick,
                                    generation,
                                    InterpolationInterval,
                                    InterpolationInterval);

                                _pollTask = Task.Run(() => PollLoopAsync(generation, pollCts.Token));
                            }
                        }
                    }

                    KhTimerState latest = CurrentState;
                    return new KhTimerConnectResult(
                        latest.IsConnected,
                        latest.ConnectionStatus,
                        latest.StatusMessage,
                        baseUrl);
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    string msg = !string.IsNullOrEmpty(pairAbsoluteUrl)
                        ? LocalizationService.Instance.Get("KhTimer_Err_InvalidQr")
                        : LocalizationService.Instance.Get("KhTimer_Err_InvalidPin");
                    _logger.Warn("KhTimer", $"Autenticazione rifiutata su {baseUrl}: {msg} (HTTP 401)");
                    var errState = BuildStatusState(KhTimerConnectionStatus.Error, msg, baseUrl);
                    SetStateIfCurrentGeneration(generation, errState);
                    return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, msg, baseUrl);
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    int retrySec = ReadRetryAfterSeconds(response);
                    string msg = retrySec > 0
                        ? LocalizationService.Instance.Format("KhTimer_Err_RateLimitedSeconds", retrySec)
                        : LocalizationService.Instance.Get("KhTimer_Err_RateLimitedGeneric");
                    _logger.Warn("KhTimer", $"Rate limit KH Timer su {baseUrl}: {msg} (HTTP 429)");
                    var rateState = BuildStatusState(KhTimerConnectionStatus.RateLimited, msg, baseUrl);
                    SetStateIfCurrentGeneration(generation, rateState);
                    ConnectorAlert?.Invoke($"KH Timer: {msg}");
                    return new KhTimerConnectResult(false, KhTimerConnectionStatus.RateLimited, msg, baseUrl);
                }

                string otherMsg = LocalizationService.Instance.Format("KhTimer_Err_UnexpectedHttp", (int)response.StatusCode);
                _logger.Warn("KhTimer", $"Login fallito su {baseUrl}: {otherMsg}");
                var otherState = BuildStatusState(KhTimerConnectionStatus.Error, otherMsg, baseUrl);
                SetStateIfCurrentGeneration(generation, otherState);
                return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, otherMsg, baseUrl);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            string timeoutMsg = LocalizationService.Instance.Get("KhTimer_Err_Timeout");
            _logger.Warn("KhTimer", $"{timeoutMsg}: {baseUrl}");
            var timeoutState = BuildStatusState(KhTimerConnectionStatus.Error, timeoutMsg, baseUrl);
            SetStateIfCurrentGeneration(generation, timeoutState);
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, timeoutMsg, baseUrl);
        }
        catch (HttpRequestException ex)
        {
            string netMsg = LocalizationService.Instance.Format("KhTimer_Err_Unreachable", ex.Message);
            _logger.Warn("KhTimer", $"Errore HTTP KH Timer su {baseUrl}: {ex.Message}");
            var netState = BuildStatusState(KhTimerConnectionStatus.Error, netMsg, baseUrl);
            SetStateIfCurrentGeneration(generation, netState);
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, netMsg, baseUrl);
        }
        catch (Exception ex)
        {
            string exMsg = LocalizationService.Instance.Format("KhTimer_Err_ConnectionError", ex.Message);
            _logger.Error("KhTimer", exMsg, ex);
            var exState = BuildStatusState(KhTimerConnectionStatus.Error, exMsg, baseUrl);
            SetStateIfCurrentGeneration(generation, exState);
            return new KhTimerConnectResult(false, KhTimerConnectionStatus.Error, exMsg, baseUrl);
        }
    }

    public async Task DisconnectAsync()
    {
        await StopSessionInternalAsync(sendLogout: true).ConfigureAwait(false);

        string preservedUrl;
        KhTimerState disconnected;
        lock (_syncLock)
        {
            preservedUrl = _baseUrl;
            _currentProgram = KhTimerProgramSnapshot.Empty;
            disconnected = BuildStatusState(KhTimerConnectionStatus.Disconnected, LocalizationService.Instance.Get("KhTimer_Status_DisconnectedDetail"), preservedUrl);
            _currentState = disconnected;
        }

        _logger.Info("KhTimer", "Disconnessione pulita da KH Timer completata (cookie azzerato in RAM)");
        StateChanged?.Invoke(disconnected);
        ProgramChanged?.Invoke(KhTimerProgramSnapshot.Empty);
    }

    public async Task<KhTimerProgramSnapshot?> RefreshProgramAsync(CancellationToken ct = default)
    {
        long generation;
        lock (_syncLock)
        {
            if (_disposed || string.IsNullOrEmpty(_sessionCookie) || string.IsNullOrEmpty(_baseUrl))
            {
                return null;
            }

            generation = _sessionGeneration;
        }

        await FetchProgramOnceAsync(generation, forceBypassEtag: false, ct).ConfigureAwait(false);
        return CurrentProgram;
    }

    private async Task StopSessionInternalAsync(bool sendLogout)
    {
        CancellationTokenSource? pollCts;
        Task? pollTask;
        string baseUrl;
        string? cookie;

        lock (_syncLock)
        {
            _sessionGeneration++;
            pollCts = _pollCts;
            _pollCts = null;
            pollTask = _pollTask;
            _pollTask = null;

            _interpolationTimer?.Dispose();
            _interpolationTimer = null;

            baseUrl = _baseUrl;
            cookie = _sessionCookie;

            // Azzera immediatamente il cookie e gli ETag in RAM
            _sessionCookie = null;
            _lastStateEtag = null;
            _lastProgramEtag = null;
            _lastFetchedProgramVersion = int.MinValue;
            _lastEmittedDisplaySecond = int.MinValue;
            _consecutiveNetworkErrors = 0;
        }

        try
        {
            pollCts?.Cancel();
        }
        catch
        {
            // Ignora errori cancellazione
        }

        if (pollTask is not null)
        {
            try
            {
                await pollTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
                // Ignora timeout o cancellazione del loop di polling
            }
        }

        pollCts?.Dispose();

        if (sendLogout && !string.IsNullOrEmpty(baseUrl) && !string.IsNullOrEmpty(cookie))
        {
            await TrySendBestEffortLogoutAsync(baseUrl, cookie).ConfigureAwait(false);
        }
    }

    private async Task TrySendBestEffortLogoutAsync(string baseUrl, string cookie)
    {
        try
        {
            using var cts = new CancellationTokenSource(LogoutRequestTimeout);
            using var content = new ByteArrayContent(Array.Empty<byte>());
            content.Headers.ContentLength = 0;

            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/logout")
            {
                Content = content
            };
            req.Headers.TryAddWithoutValidation("Cookie", $"kht_sid={cookie}");

            using HttpResponseMessage _ = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            // Logout best-effort: ignora eventuali errori di rete/timeout
        }
    }

    private async Task PollLoopAsync(long generation, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && IsCurrentSessionActive(generation))
        {
            TimeSpan delay = GetAdaptivePollDelay();
            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (ct.IsCancellationRequested || !IsCurrentSessionActive(generation))
            {
                break;
            }

            bool ok = await FetchStateOnceAsync(generation, ct).ConfigureAwait(false);
            if (!ok || ct.IsCancellationRequested || !IsCurrentSessionActive(generation))
            {
                continue;
            }

            bool shouldFetchProgram;
            lock (_syncLock)
            {
                shouldFetchProgram =
                    generation == _sessionGeneration &&
                    !string.IsNullOrEmpty(_sessionCookie) &&
                    _currentState.ProgramVersion != _lastFetchedProgramVersion;
            }

            if (shouldFetchProgram)
            {
                await FetchProgramOnceAsync(generation, forceBypassEtag: false, ct).ConfigureAwait(false);
            }
        }
    }

    private TimeSpan GetAdaptivePollDelay()
    {
        lock (_syncLock)
        {
            bool fast = string.Equals(_currentState.TimerState, "RUNNING", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(_currentState.DisplayMode, "INITIAL_COUNTDOWN", StringComparison.OrdinalIgnoreCase) ||
                        _currentState.IsInitialCountdown;
            return fast ? ActivePollInterval : IdlePollInterval;
        }
    }

    private async Task<bool> FetchStateOnceAsync(long generation, CancellationToken ct)
    {
        string baseUrl;
        string? cookie;
        string? etag;

        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration || string.IsNullOrEmpty(_sessionCookie))
            {
                return false;
            }

            baseUrl = _baseUrl;
            cookie = _sessionCookie;
            etag = _lastStateEtag;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GetRequestTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/state");
            req.Headers.TryAddWithoutValidation("Cookie", $"kht_sid={cookie}");
            if (!string.IsNullOrWhiteSpace(etag))
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using HttpResponseMessage response = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                KhTimerState? updated = null;
                lock (_syncLock)
                {
                    if (_disposed || generation != _sessionGeneration)
                    {
                        return false;
                    }

                    bool recovered = _consecutiveNetworkErrors > 0 || _currentState.ConnectionStatus != KhTimerConnectionStatus.Connected;
                    _consecutiveNetworkErrors = 0;
                    _currentState = _currentState with
                    {
                        ConnectionStatus = KhTimerConnectionStatus.Connected,
                        StatusMessage = LocalizationService.Instance.Get("KhTimer_Status_ConnectedDetail"),
                        LastSyncUtc = DateTime.UtcNow
                    };
                    if (recovered)
                    {
                        updated = _currentState;
                    }
                }

                if (updated is not null)
                {
                    StateChanged?.Invoke(updated);
                }

                return true;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                string statusMsg = LocalizationService.Instance.Get("KhTimer_Err_SessionExpiredReenter");
                HandleFatalAuthStop(
                    generation,
                    KhTimerConnectionStatus.AuthExpired,
                    statusMsg,
                    $"KH Timer: {statusMsg}");
                return false;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                int retrySec = ReadRetryAfterSeconds(response);
                string msg = retrySec > 0
                    ? LocalizationService.Instance.Format("KhTimer_Err_RateLimitedSeconds", retrySec)
                    : LocalizationService.Instance.Get("KhTimer_Err_RateLimitServer");
                HandleFatalAuthStop(
                    generation,
                    KhTimerConnectionStatus.RateLimited,
                    msg,
                    $"KH Timer: {msg}");
                return false;
            }

            if (!response.IsSuccessStatusCode)
            {
                HandleTransientPollFailure(generation, LocalizationService.Instance.Format("KhTimer_Err_ServerHttp", (int)response.StatusCode));
                return false;
            }

            string? newEtag = ExtractEtagHeader(response);
            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!TryParseStateJson(json, baseUrl, out KhTimerState? parsed) || parsed is null)
            {
                HandleTransientPollFailure(generation, LocalizationService.Instance.Get("KhTimer_Err_InvalidJson"));
                return false;
            }

            long nowTick = Stopwatch.GetTimestamp();
            lock (_syncLock)
            {
                if (_disposed || generation != _sessionGeneration)
                {
                    return false;
                }

                _consecutiveNetworkErrors = 0;
                if (!string.IsNullOrWhiteSpace(newEtag))
                {
                    _lastStateEtag = newEtag;
                }

                _anchorTimeLeftSeconds = parsed.TimeLeftSeconds;
                _anchorStopwatchTick = nowTick;
                _lastEmittedDisplaySecond = parsed.TimeLeftSeconds;
                _currentState = parsed;
            }

            StateChanged?.Invoke(parsed);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            HandleTransientPollFailure(generation, LocalizationService.Instance.Get("KhTimer_Err_PollTimeout"));
            return false;
        }
        catch (HttpRequestException ex)
        {
            HandleTransientPollFailure(generation, LocalizationService.Instance.Format("KhTimer_Err_PollNetwork", ex.Message));
            return false;
        }
        catch (Exception ex)
        {
            HandleTransientPollFailure(generation, LocalizationService.Instance.Format("KhTimer_Err_PollRead", ex.Message));
            return false;
        }
    }

    private async Task FetchProgramOnceAsync(long generation, bool forceBypassEtag, CancellationToken ct)
    {
        string baseUrl;
        string? cookie;
        string? etag;

        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration || string.IsNullOrEmpty(_sessionCookie))
            {
                return;
            }

            baseUrl = _baseUrl;
            cookie = _sessionCookie;
            etag = forceBypassEtag ? null : _lastProgramEtag;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(GetRequestTimeout);

            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/program");
            req.Headers.TryAddWithoutValidation("Cookie", $"kht_sid={cookie}");
            if (!string.IsNullOrWhiteSpace(etag))
            {
                req.Headers.TryAddWithoutValidation("If-None-Match", etag);
            }

            using HttpResponseMessage response = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                lock (_syncLock)
                {
                    if (_disposed || generation != _sessionGeneration)
                    {
                        return;
                    }

                    _lastFetchedProgramVersion = _currentState.ProgramVersion;
                    _currentProgram = _currentProgram with { LastSyncUtc = DateTime.UtcNow };
                }

                return;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                string statusMsg = LocalizationService.Instance.Get("KhTimer_Err_SessionExpiredReenter");
                HandleFatalAuthStop(
                    generation,
                    KhTimerConnectionStatus.AuthExpired,
                    statusMsg,
                    $"KH Timer: {statusMsg}");
                return;
            }

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                int retrySec = ReadRetryAfterSeconds(response);
                string msg = retrySec > 0
                    ? LocalizationService.Instance.Format("KhTimer_Err_RateLimitedSeconds", retrySec)
                    : LocalizationService.Instance.Get("KhTimer_Err_RateLimitServer");
                HandleFatalAuthStop(
                    generation,
                    KhTimerConnectionStatus.RateLimited,
                    msg,
                    $"KH Timer: {msg}");
                return;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.Warn("KhTimer", $"Sync /api/program fallito: HTTP {(int)response.StatusCode}");
                return;
            }

            string? newEtag = ExtractEtagHeader(response);
            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!TryParseProgramJson(json, out KhTimerProgramSnapshot? snapshot) || snapshot is null)
            {
                _logger.Warn("KhTimer", "Risposta JSON /api/program non valida");
                return;
            }

            lock (_syncLock)
            {
                if (_disposed || generation != _sessionGeneration)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(newEtag))
                {
                    _lastProgramEtag = newEtag;
                }

                int effectiveProgV = snapshot.Version > 0 ? snapshot.Version : _currentState.ProgramVersion;
                _lastFetchedProgramVersion = effectiveProgV;
                _currentProgram = snapshot.Version > 0 ? snapshot : snapshot with { Version = effectiveProgV };
                snapshot = _currentProgram;
            }

            _logger.Info("KhTimer", $"Programma KH Timer sincronizzato: {snapshot.Parts.Count} parti (v{snapshot.Version})");
            ProgramChanged?.Invoke(snapshot);
        }
        catch (OperationCanceledException)
        {
            // Timeout o annullamento: non blocca il polling principale
        }
        catch (Exception ex)
        {
            _logger.Warn("KhTimer", $"Errore sync /api/program: {ex.Message}");
        }
    }

    private void OnInterpolationTick(object? stateObj)
    {
        if (stateObj is not long generation)
        {
            return;
        }

        KhTimerState? nextState = null;

        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration || _currentState.ConnectionStatus != KhTimerConnectionStatus.Connected)
            {
                return;
            }

            bool isActiveCountdown =
                (string.Equals(_currentState.TimerState, "RUNNING", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(_currentState.DisplayMode, "INITIAL_COUNTDOWN", StringComparison.OrdinalIgnoreCase) ||
                 _currentState.IsInitialCountdown) &&
                !_currentState.IsPaused;

            if (!isActiveCountdown)
            {
                return;
            }

            double elapsedSec = (Stopwatch.GetTimestamp() - _anchorStopwatchTick) / (double)Stopwatch.Frequency;
            // Limita la deriva se la rete è temporaneamente caduta
            if (elapsedSec < 0.0 || elapsedSec > 6.0)
            {
                return;
            }

            double interpolatedSec = _anchorTimeLeftSeconds - elapsedSec;
            int displaySec = (int)Math.Ceiling(interpolatedSec);

            bool nextOvertime = _currentState.IsOvertime || interpolatedSec < 0.0;
            bool nextWarning = !nextOvertime &&
                               (_currentState.IsWarning60s || (displaySec > 0 && displaySec <= 60)) &&
                               string.Equals(_currentState.TimerState, "RUNNING", StringComparison.OrdinalIgnoreCase);

            bool changed = displaySec != _lastEmittedDisplaySecond ||
                           nextOvertime != _currentState.IsOvertime ||
                           nextWarning != _currentState.IsWarning60s;

            if (!changed)
            {
                return;
            }

            _lastEmittedDisplaySecond = displaySec;
            _currentState = _currentState with
            {
                InterpolatedTimeLeft = TimeSpan.FromSeconds(interpolatedSec),
                IsOvertime = nextOvertime,
                IsWarning60s = nextWarning
            };
            nextState = _currentState;
        }

        if (nextState is not null)
        {
            StateChanged?.Invoke(nextState);
        }
    }

    private void HandleFatalAuthStop(long generation, KhTimerConnectionStatus status, string statusMsg, string alertMsg)
    {
        CancellationTokenSource? ctsToCancel = null;
        KhTimerState? emitted = null;

        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration)
            {
                return;
            }

            // Ferma immediatamente polling e interpolazione: ZERO retry automatici su 401/429
            _sessionGeneration++;
            ctsToCancel = _pollCts;
            _pollCts = null;
            _pollTask = null;

            _interpolationTimer?.Dispose();
            _interpolationTimer = null;

            _sessionCookie = null;
            _lastStateEtag = null;
            _lastProgramEtag = null;

            _currentState = _currentState with
            {
                ConnectionStatus = status,
                StatusMessage = statusMsg
            };
            emitted = _currentState;
        }

        try
        {
            ctsToCancel?.Cancel();
            ctsToCancel?.Dispose();
        }
        catch
        {
            // Ignora
        }

        _logger.Warn("KhTimer", alertMsg);
        if (emitted is not null)
        {
            StateChanged?.Invoke(emitted);
        }

        ConnectorAlert?.Invoke(alertMsg);
    }

    private void HandleTransientPollFailure(long generation, string reason)
    {
        KhTimerState? emitted = null;
        bool shouldLog = false;

        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration)
            {
                return;
            }

            _consecutiveNetworkErrors++;
            if (_consecutiveNetworkErrors == 1 || _consecutiveNetworkErrors == 3)
            {
                shouldLog = true;
            }

            if (_consecutiveNetworkErrors >= 3)
            {
                _currentState = _currentState with
                {
                    ConnectionStatus = KhTimerConnectionStatus.Error,
                    StatusMessage = LocalizationService.Instance.Format("KhTimer_Err_ConnectionLost", reason)
                };
                emitted = _currentState;
            }
        }

        if (shouldLog)
        {
            _logger.Warn("KhTimer", $"Polling /api/state temporaneamente fallito ({reason})");
        }

        if (emitted is not null)
        {
            StateChanged?.Invoke(emitted);
        }
    }

    private bool IsCurrentSessionActive(long generation)
    {
        lock (_syncLock)
        {
            return !_disposed && generation == _sessionGeneration && !string.IsNullOrEmpty(_sessionCookie);
        }
    }

    private void SetStateAndNotify(KhTimerState next)
    {
        lock (_syncLock)
        {
            _currentState = next;
        }

        StateChanged?.Invoke(next);
    }

    private void SetStateIfCurrentGeneration(long generation, KhTimerState next)
    {
        lock (_syncLock)
        {
            if (_disposed || generation != _sessionGeneration)
            {
                return;
            }

            _currentState = next;
        }

        StateChanged?.Invoke(next);
    }

    private static KhTimerState BuildStatusState(KhTimerConnectionStatus status, string message, string serverUrl) =>
        KhTimerState.Disconnected with
        {
            ConnectionStatus = status,
            StatusMessage = message,
            ServerUrl = serverUrl
        };

    // =========================================================================
    // PARSING URL, HEADER COOKIE / ETAG / RETRY-AFTER & JSON
    // =========================================================================

    internal static bool TryParseServerInput(
        string? rawInput,
        out string normalizedBaseUrl,
        out string? pairAbsoluteUrl,
        out string? errorMessage)
    {
        normalizedBaseUrl = string.Empty;
        pairAbsoluteUrl = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawInput))
        {
            errorMessage = "Inserisci l'indirizzo del server KH Timer (es. http://192.168.0.20:8080).";
            return false;
        }

        string trimmed = rawInput.Trim();
        if (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = $"http://{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            errorMessage = "URL server KH Timer non valido.";
            return false;
        }

        string authority = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        bool isPairUrl = uri.AbsolutePath.Contains("/pair", StringComparison.OrdinalIgnoreCase) &&
                         uri.Query.Contains("t=", StringComparison.OrdinalIgnoreCase);

        if (isPairUrl)
        {
            // Se esiste un path prefisso prima di /pair, preservalo
            int pairIdx = uri.AbsolutePath.IndexOf("/pair", StringComparison.OrdinalIgnoreCase);
            string prefix = pairIdx > 0 ? uri.AbsolutePath[..pairIdx].TrimEnd('/') : string.Empty;
            normalizedBaseUrl = $"{authority}{prefix}";
            pairAbsoluteUrl = uri.AbsoluteUri;
            return true;
        }

        string path = uri.AbsolutePath.TrimEnd('/');
        normalizedBaseUrl = string.IsNullOrEmpty(path) || path == "/" ? authority : $"{authority}{path}";
        return true;
    }

    private static string? ExtractKhtSidCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values))
        {
            return null;
        }

        foreach (string header in values)
        {
            if (string.IsNullOrWhiteSpace(header))
            {
                continue;
            }

            int semicolonIdx = header.IndexOf(';');
            string pair = (semicolonIdx >= 0 ? header[..semicolonIdx] : header).Trim();
            const string prefix = "kht_sid=";
            if (pair.StartsWith(prefix, StringComparison.Ordinal))
            {
                string value = pair[prefix.Length..].Trim();
                if (!string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
        }

        return null;
    }

    private static string? ExtractEtagHeader(HttpResponseMessage response)
    {
        if (response.Headers.ETag is not null)
        {
            return response.Headers.ETag.ToString();
        }

        if (response.Headers.TryGetValues("ETag", out IEnumerable<string>? vals))
        {
            return vals.FirstOrDefault()?.Trim();
        }

        return null;
    }

    private static int ReadRetryAfterSeconds(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not null)
        {
            if (response.Headers.RetryAfter.Delta.HasValue)
            {
                return Math.Max(1, (int)Math.Ceiling(response.Headers.RetryAfter.Delta.Value.TotalSeconds));
            }

            if (response.Headers.RetryAfter.Date.HasValue)
            {
                double secs = (response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds;
                return Math.Max(1, (int)Math.Ceiling(secs));
            }
        }

        if (response.Headers.TryGetValues("Retry-After", out IEnumerable<string>? rawValues))
        {
            string? first = rawValues.FirstOrDefault()?.Trim();
            if (int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
            {
                return parsed;
            }
        }

        return 0;
    }

    internal static bool TryParseStateJson(string json, string serverUrl, out KhTimerState? state)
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

            int v = ReadInt(root, 0, "v", "stateVersion", "version");
            int progV = ReadInt(root, 0, "progV", "programVersion");
            string displayMode = ReadString(root, "displayMode") ?? "CLOCK";
            string timerState = ReadString(root, "timerState") ?? "IDLE";
            int timeLeft = ReadInt(root, 0, "timeLeft", "timeLeftSeconds", "timeLeftSec");
            bool isPaused = ReadBool(root, string.Equals(timerState, "PAUSED", StringComparison.OrdinalIgnoreCase), "isPaused");
            bool isWarning60s = ReadBool(root, false, "isWarning60s", "warning60s");
            bool isOvertime = ReadBool(root, timeLeft < 0, "isOvertime", "overtime");
            bool overtimeBlink = ReadBool(root, false, "overtimeBlink");
            bool isManualTimer = ReadBool(root, false, "isManualTimer");
            bool isInitialCountdown = ReadBool(root, string.Equals(displayMode, "INITIAL_COUNTDOWN", StringComparison.OrdinalIgnoreCase), "isInitialCountdown");
            int currentPartIndex = ReadInt(root, -1, "currentPartIndex");
            string? partTitle = ReadString(root, "partTitle", "partName", "title");
            string? songNumber = ReadStringOrNumber(root, "songNumber");
            string? customMessage = ReadString(root, "customMessage", "message");
            int effectiveTime = ReadInt(root, 0, "effectiveTime", "effectiveTimeSeconds", "effectiveTimeSec");
            bool sessionActive = ReadBool(root, false, "sessionActive");
            string? plannedEndTime = ReadString(root, "plannedEndTime");

            string scheduleState = "IDLE";
            string? scheduleText = null;
            int scheduleDeltaSec = 0;

            if (TryGetPropertyCaseInsensitive(root, "status", out JsonElement statusObj) &&
                statusObj.ValueKind == JsonValueKind.Object)
            {
                scheduleState = ReadString(statusObj, "state") ?? "IDLE";
                scheduleText = ReadString(statusObj, "text");
                scheduleDeltaSec = ReadInt(statusObj, 0, "deltaSec", "delta");
            }
            else
            {
                scheduleState = ReadString(root, "scheduleStatusState") ?? "IDLE";
                scheduleText = ReadString(root, "scheduleStatusText");
                scheduleDeltaSec = ReadInt(root, 0, "scheduleDeltaSec");
            }

            state = new KhTimerState(
                ConnectionStatus: KhTimerConnectionStatus.Connected,
                StatusMessage: LocalizationService.Instance.Get("KhTimer_Status_ConnectedDetail"),
                ServerUrl: serverUrl,
                StateVersion: v,
                ProgramVersion: progV,
                DisplayMode: displayMode.Trim().ToUpperInvariant(),
                TimerState: timerState.Trim().ToUpperInvariant(),
                TimeLeftSeconds: timeLeft,
                InterpolatedTimeLeft: TimeSpan.FromSeconds(timeLeft),
                IsPaused: isPaused,
                IsWarning60s: isWarning60s,
                IsOvertime: isOvertime,
                OvertimeBlink: overtimeBlink,
                IsManualTimer: isManualTimer,
                IsInitialCountdown: isInitialCountdown,
                CurrentPartIndex: currentPartIndex,
                PartTitle: string.IsNullOrWhiteSpace(partTitle) ? null : partTitle.Trim(),
                SongNumber: string.IsNullOrWhiteSpace(songNumber) ? null : songNumber.Trim(),
                CustomMessage: string.IsNullOrWhiteSpace(customMessage) ? null : customMessage.Trim(),
                EffectiveTimeSeconds: effectiveTime,
                ScheduleStatusState: scheduleState.Trim().ToUpperInvariant(),
                ScheduleStatusText: string.IsNullOrWhiteSpace(scheduleText) ? null : scheduleText.Trim(),
                ScheduleDeltaSec: scheduleDeltaSec,
                SessionActive: sessionActive,
                PlannedEndTime: string.IsNullOrWhiteSpace(plannedEndTime) ? null : plannedEndTime.Trim(),
                LastSyncUtc: DateTime.UtcNow);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryParseProgramJson(string json, out KhTimerProgramSnapshot? snapshot)
    {
        snapshot = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            JsonElement root = doc.RootElement;
            int version = ReadInt(root, 0, "v", "version", "progV");
            int currentPartIndex = ReadInt(root, -1, "currentPartIndex");
            var parts = new List<KhTimerProgramPart>();

            if (TryGetPropertyCaseInsensitive(root, "parts", out JsonElement partsArray) &&
                partsArray.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (JsonElement item in partsArray.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        i++;
                        continue;
                    }

                    int index = ReadInt(item, i, "index");
                    string name = ReadString(item, "name", "title") ?? string.Empty;
                    int durationSec = ReadInt(item, 0, "durationSec", "duration");
                    int originalDurationSec = ReadInt(item, durationSec, "originalDurationSec", "originalDuration");
                    bool isIntro = ReadBool(item, false, "isIntro");
                    bool isSectionHeader = ReadBool(item, false, "isSectionHeader");
                    bool isSong = ReadBool(item, false, "isSong");
                    string? songNumber = ReadStringOrNumber(item, "songNumber");
                    bool isInizio = ReadBool(item, false, "isInizio");
                    bool isFine = ReadBool(item, false, "isFine");
                    int? actualTimeSec = ReadNullableInt(item, "actualTimeSec");
                    string? scheduledStart = ReadString(item, "scheduledStart");
                    string? scheduledEnd = ReadString(item, "scheduledEnd");

                    parts.Add(new KhTimerProgramPart(
                        Index: index,
                        Name: name.Trim(),
                        DurationSec: durationSec,
                        OriginalDurationSec: originalDurationSec,
                        IsIntro: isIntro,
                        IsSectionHeader: isSectionHeader,
                        IsSong: isSong,
                        SongNumber: songNumber,
                        IsInizio: isInizio,
                        IsFine: isFine,
                        ActualTimeSec: actualTimeSec,
                        ScheduledStart: scheduledStart,
                        ScheduledEnd: scheduledEnd));
                    i++;
                }
            }

            snapshot = new KhTimerProgramSnapshot(
                Version: version,
                CurrentPartIndex: currentPartIndex,
                Parts: parts,
                LastSyncUtc: DateTime.UtcNow);
            return true;
        }
        catch
        {
            return false;
        }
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

    private static int ReadInt(JsonElement root, int defaultValue, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out int intVal)) return intVal;
                if (prop.TryGetDouble(out double dblVal)) return (int)Math.Round(dblVal);
            }
            else if (prop.ValueKind == JsonValueKind.String &&
                     int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
        }

        return defaultValue;
    }

    private static int? ReadNullableInt(JsonElement root, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out int intVal)) return intVal;
                if (prop.TryGetDouble(out double dblVal)) return (int)Math.Round(dblVal);
            }
            else if (prop.ValueKind == JsonValueKind.String &&
                     int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool ReadBool(JsonElement root, bool defaultValue, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.True) return true;
            if (prop.ValueKind == JsonValueKind.False) return false;
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int num)) return num != 0;
            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out bool parsed)) return parsed;
        }

        return defaultValue;
    }

    private static string? ReadString(JsonElement root, params string[] names)
    {
        foreach (string name in names)
        {
            if (TryGetPropertyCaseInsensitive(root, name, out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }

        return null;
    }

    private static string? ReadStringOrNumber(JsonElement root, params string[] names)
    {
        foreach (string name in names)
        {
            if (!TryGetPropertyCaseInsensitive(root, name, out JsonElement prop))
            {
                continue;
            }

            if (prop.ValueKind == JsonValueKind.String)
            {
                string? s = prop.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
            else if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out int n)) return n.ToString(CultureInfo.InvariantCulture);
                if (prop.TryGetDouble(out double d)) return d.ToString(CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            StopSessionInternalAsync(sendLogout: false).GetAwaiter().GetResult();
        }
        catch
        {
            // Ignora errori durante la chiusura
        }

        _httpClient.Dispose();
        _httpHandler.Dispose();
    }
}
