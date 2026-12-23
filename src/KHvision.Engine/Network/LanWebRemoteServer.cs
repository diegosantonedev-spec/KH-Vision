using System.Buffers;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.Engine.Network;

/// <summary>
/// Micro-server HTTP/1.1 asincrono leggero su TcpListener (zero privilegi Amministratore / zero netsh urlacl)
/// per Tally Light e telecomando regia in rete locale protetto da PIN a 6 cifre + QR Code (/pair?t=...).
/// Non acquisisce mai lock del compositor D3D11 né del motore audio WASAPI.
/// </summary>
public sealed class LanWebRemoteServer : IWebRemoteServer
{
    private const int SocketIoTimeoutMs = 3000;
    private const int MaxRequestBytes = 8192;
    private const int MaxHeadersCount = 64;
    private const int MaxConcurrentConnections = 64;
    private const int MaxSessions = 32;
    private const long SessionDurationMs = 8L * 60 * 60 * 1000;
    private const long ActiveClientWindowMs = 10_000;
    private const int RateLimitMaxFailures = 5;
    private const long RateLimitWindowMs = 60_000;
    private const int CommandRateLimitMaxRequests = 30;
    private const long CommandRateLimitWindowMs = 10_000;

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.Ordinal)
    {
        "preview",
        "cut",
        "fade",
        "ftb",
        "dsk_toggle",
        "pip_toggle",
        "media_playpause",
        "media_stop",
        "pgm_mute"
    };

    private static readonly string[] VirtualAdapterKeywords =
    [
        "vethernet",
        "hyper-v",
        "virtual",
        "vmware",
        "virtualbox",
        "wsl",
        "loopback",
        "tailscale",
        "zerotier",
        "wireguard",
        "tap-windows",
        "npcap",
        "bluetooth",
        "hamachi",
        "radmin"
    ];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly byte[] HeaderTerminator = "\r\n\r\n"u8.ToArray();

    private readonly IAppLogger _logger;
    private readonly object _stateLock = new();
    private readonly SemaphoreSlim _connectionGate = new(MaxConcurrentConnections, MaxConcurrentConnections);
    private readonly Dictionary<string, RemoteSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<long>> _failedAuthByIp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<long>> _commandHitsByIp = new(StringComparer.Ordinal);

    private SnapshotPayload _snapshotPayload;
    private SnapshotPayload _cuesSnapshotPayload;
    private WebRemoteStatus _status = WebRemoteStatus.Stopped;
    private TcpListener? _listener;
    private CancellationTokenSource? _serverCts;
    private Task? _acceptLoopTask;
    private Timer? _housekeepingTimer;

    private int _port = WebRemoteSettings.DefaultPort;
    private string _lanIp = "127.0.0.1";
    private string _pin = string.Empty;
    private string _bootstrapToken = string.Empty;
    private volatile bool _allowRemoteCommands;
    private bool _disposed;

    public LanWebRemoteServer(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _snapshotPayload = SerializeSnapshot(WebRemoteStateSnapshot.Empty);
        _cuesSnapshotPayload = SerializeCuesSnapshot(0, WebRemoteCuesSnapshot.Empty);
    }

    public WebRemoteStatus Status
    {
        get
        {
            lock (_stateLock)
            {
                return _status;
            }
        }
    }

    public event Action<WebRemoteStatus>? StatusChanged;
    public event Action<string, string?>? CommandReceived;
    public Func<CancellationToken, Task<WebRemoteCueActionResult>>? CueGoHandler { get; set; }
    public Func<CancellationToken, Task<WebRemoteCueActionResult>>? CueToggleHoldAutoHandler { get; set; }

    public async Task StartAsync(WebRemoteSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (_disposed)
        {
            return;
        }

        WebRemoteSettings normalized = settings.Clone().Normalize();
        await StopAsync().ConfigureAwait(false);

        // Esegue socket bind e NetworkInterface.GetAllNetworkInterfaces() su ThreadPool (zero freeze sul thread UI)
        (TcpListener? listener, string lanIp, string? bindError) = await Task.Run(() =>
        {
            TcpListener? created = null;
            try
            {
                created = new TcpListener(IPAddress.Any, normalized.Port);
                created.Start(backlog: 32);
                string detectedIp = DetectBestLanIpv4Address();
                return (created, detectedIp, (string?)null);
            }
            catch (Exception ex)
            {
                try
                {
                    created?.Stop();
                }
                catch
                {
                    // Ignora errori chiusura listener fallito
                }

                string errMsg = ex is SocketException sockEx && sockEx.SocketErrorCode == SocketError.AddressAlreadyInUse
                    ? LocalizationService.Instance.Format("WebRemote_Err_PortInUse", normalized.Port)
                    : LocalizationService.Instance.Format("WebRemote_Err_StartFailed", normalized.Port, ex.Message);
                return ((TcpListener?)null, "127.0.0.1", errMsg);
            }
        }).ConfigureAwait(false);

        if (listener is null)
        {
            string errMsg = bindError ?? LocalizationService.Instance.Format("WebRemote_Err_StartGeneric", normalized.Port);
            _logger.Warn("WebRemote", errMsg);

            WebRemoteStatus errorStatus = new(
                IsRunning: false,
                ListenUrl: string.Empty,
                PairUrl: string.Empty,
                Pin: string.Empty,
                ActiveClientsCount: 0,
                AllowRemoteCommands: normalized.AllowRemoteCommands,
                ErrorMessage: errMsg);

            lock (_stateLock)
            {
                _status = errorStatus;
            }

            RaiseStatusChanged(errorStatus);
            return;
        }

        string pin = GenerateSixDigitPin();
        string bootstrapToken = GenerateUrlSafeToken(24);
        var cts = new CancellationTokenSource();

        WebRemoteStatus runningStatus;
        lock (_stateLock)
        {
            if (_disposed)
            {
                cts.Dispose();
                listener.Stop();
                return;
            }

            _sessions.Clear();
            _failedAuthByIp.Clear();
            _commandHitsByIp.Clear();

            _listener = listener;
            _serverCts = cts;
            _port = normalized.Port;
            _lanIp = lanIp;
            _pin = pin;
            _bootstrapToken = bootstrapToken;
            _allowRemoteCommands = normalized.AllowRemoteCommands;

            runningStatus = BuildRunningStatusLocked(activeClientsCount: 0);
            _status = runningStatus;

            _housekeepingTimer?.Dispose();
            _housekeepingTimer = new Timer(OnHousekeepingTick, null, 4000, 4000);
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, cts.Token));
        }

        _logger.Info(
            "WebRemote",
            $"Server HTTP LAN avviato su {runningStatus.ListenUrl} (Comandi remoti: {(normalized.AllowRemoteCommands ? "ATTIVI" : "SOLO TALLY")})");
        RaiseStatusChanged(runningStatus);
    }

    public async Task StopAsync()
    {
        TcpListener? listener;
        CancellationTokenSource? cts;
        Task? acceptTask;
        Timer? timer;
        bool wasRunning;

        lock (_stateLock)
        {
            wasRunning = _status.IsRunning || _listener is not null;
            listener = _listener;
            _listener = null;
            cts = _serverCts;
            _serverCts = null;
            acceptTask = _acceptLoopTask;
            _acceptLoopTask = null;
            timer = _housekeepingTimer;
            _housekeepingTimer = null;

            _sessions.Clear();
            _failedAuthByIp.Clear();
            _commandHitsByIp.Clear();
            _pin = string.Empty;
            _bootstrapToken = string.Empty;
            _status = WebRemoteStatus.Stopped;
        }

        timer?.Dispose();

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignora errori cancellazione
        }

        try
        {
            listener?.Stop();
        }
        catch
        {
            // Ignora errori chiusura socket
        }

        if (acceptTask is not null)
        {
            try
            {
                await acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
                // Ignora timeout o cancellazione accept loop
            }
        }

        cts?.Dispose();

        if (wasRunning)
        {
            _logger.Info("WebRemote", "Server HTTP LAN arrestato (sessioni e PIN azzerati in RAM)");
            RaiseStatusChanged(WebRemoteStatus.Stopped);
        }
    }

    public void UpdateSnapshot(WebRemoteStateSnapshot snapshot)
    {
        if (snapshot is null || _disposed)
        {
            return;
        }

        SnapshotPayload current = Volatile.Read(ref _snapshotPayload);
        if (current.Version != snapshot.Version || current.JsonBytes.Length == 0)
        {
            SnapshotPayload next = SerializeSnapshot(snapshot);
            Volatile.Write(ref _snapshotPayload, next);
        }

        SnapshotPayload currentCues = Volatile.Read(ref _cuesSnapshotPayload);
        if (currentCues.Version != snapshot.CuesVersion || currentCues.JsonBytes.Length == 0)
        {
            WebRemoteCuesSnapshot cues = snapshot.Cues ?? WebRemoteCuesSnapshot.Empty with
            {
                AllowRemoteCommands = snapshot.AllowRemoteCommands
            };
            SnapshotPayload nextCues = SerializeCuesSnapshot(snapshot.CuesVersion, cues);
            Volatile.Write(ref _cuesSnapshotPayload, nextCues);
        }

        // Aggiorna a caldo anche il flag AllowRemoteCommands sul server se cambiato
        if (_allowRemoteCommands != snapshot.AllowRemoteCommands)
        {
            _allowRemoteCommands = snapshot.AllowRemoteCommands;

            WebRemoteStatus? updatedStatus = null;
            lock (_stateLock)
            {
                if (_status.IsRunning && _status.AllowRemoteCommands != snapshot.AllowRemoteCommands)
                {
                    _status = _status with { AllowRemoteCommands = snapshot.AllowRemoteCommands };
                    updatedStatus = _status;
                }
            }

            if (updatedStatus is not null)
            {
                RaiseStatusChanged(updatedStatus);
            }
        }
    }

    public void RegeneratePin()
    {
        WebRemoteStatus? updatedStatus = null;

        lock (_stateLock)
        {
            if (_disposed || !_status.IsRunning)
            {
                return;
            }

            _pin = GenerateSixDigitPin();
            _bootstrapToken = GenerateUrlSafeToken(24);
            _sessions.Clear();
            _failedAuthByIp.Clear();
            _commandHitsByIp.Clear();
            _status = BuildRunningStatusLocked(activeClientsCount: 0);
            updatedStatus = _status;
        }

        if (updatedStatus is not null)
        {
            _logger.Info("WebRemote", "PIN e token QR Web-Remote rigenerati (sessioni precedenti revocate)");
            RaiseStatusChanged(updatedStatus);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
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

                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex)
            {
                _logger.Warn("WebRemote", $"Errore accept TCP: {ex.Message}");
                continue;
            }

            if (!_connectionGate.Wait(0))
            {
                try
                {
                    client.Close();
                }
                catch
                {
                    // Ignora
                }

                continue;
            }

            _ = Task.Run(() => HandleClientWithGateAsync(client, ct));
        }
    }

    private async Task HandleClientWithGateAsync(TcpClient client, CancellationToken serverCt)
    {
        try
        {
            await HandleClientAsync(client, serverCt).ConfigureAwait(false);
        }
        catch
        {
            // Mai lasciare eccezioni non gestite su socket chiusi o malformati
        }
        finally
        {
            try
            {
                client.Dispose();
            }
            catch
            {
                // Ignora
            }

            try
            {
                _connectionGate.Release();
            }
            catch (ObjectDisposedException)
            {
                // Server già dismesso
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        client.NoDelay = true;
        client.ReceiveTimeout = SocketIoTimeoutMs;
        client.SendTimeout = SocketIoTimeoutMs;

        string remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "unknown";

        using NetworkStream stream = client.GetStream();
        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
        ioCts.CancelAfter(SocketIoTimeoutMs);

        HttpReadResult read = await ReadHttpRequestAsync(stream, ioCts.Token).ConfigureAwait(false);
        if (read.ErrorStatusCode != 0)
        {
            if (read.ErrorStatusCode > 0)
            {
                await WriteTextResponseAsync(
                    stream,
                    read.ErrorStatusCode,
                    read.ErrorReason ?? "Bad Request",
                    "text/plain; charset=utf-8",
                    read.ErrorReason ?? "Bad Request",
                    extraHeaders: null,
                    ioCts.Token).ConfigureAwait(false);
            }

            return;
        }

        HttpRequestData req = read.Request!;
        await RouteRequestAsync(stream, req, remoteIp, ioCts.Token).ConfigureAwait(false);
    }

    private async Task RouteRequestAsync(
        NetworkStream stream,
        HttpRequestData req,
        string remoteIp,
        CancellationToken ct)
    {
        string method = req.Method;
        string path = req.Path;

        if (method == "GET" && path == "/login")
        {
            if (TryGetValidSession(req, touchActivity: false) is not null)
            {
                await WriteRedirectAsync(stream, "/", setCookieHeader: null, ct).ConfigureAwait(false);
                return;
            }

            string html = WebRemoteHtmlAssets.BuildLoginHtml(LocalizationService.Instance.CurrentLanguage);
            await WriteHtmlResponseAsync(stream, 200, "OK", html, extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/login")
        {
            await HandlePostLoginAsync(stream, req, remoteIp, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/pair")
        {
            await HandleGetPairAsync(stream, req, remoteIp, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/logout")
        {
            HandleLogoutSession(req);
            string[] clearCookie =
            [
                "Set-Cookie: khv_sid=; Path=/; Max-Age=0; HttpOnly; SameSite=Lax"
            ];
            await WriteRedirectAsync(stream, "/login", clearCookie, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/")
        {
            RemoteSession? session = TryGetValidSession(req, touchActivity: true);
            if (session is null)
            {
                await WriteRedirectAsync(stream, "/login", setCookieHeader: null, ct).ConfigureAwait(false);
                return;
            }

            string html = WebRemoteHtmlAssets.BuildMainAppHtml(session.CsrfToken, LocalizationService.Instance.CurrentLanguage);
            await WriteHtmlResponseAsync(stream, 200, "OK", html, extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/api/state")
        {
            RemoteSession? session = TryGetValidSession(req, touchActivity: true);
            if (session is null)
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
                return;
            }

            SnapshotPayload payload = Volatile.Read(ref _snapshotPayload);
            req.Headers.TryGetValue("If-None-Match", out string? ifNoneMatch);
            if (MatchesIfNoneMatch(ifNoneMatch, payload.Etag))
            {
                await WriteNotModifiedAsync(stream, payload.Etag, ct).ConfigureAwait(false);
                return;
            }

            string[] etagHeaders =
            [
                $"ETag: {payload.Etag}",
                "Cache-Control: no-cache"
            ];
            await WriteJsonResponseAsync(stream, 200, "OK", payload.JsonBytes, etagHeaders, ct).ConfigureAwait(false);
            return;
        }

        if (method == "GET" && path == "/api/cues/state")
        {
            RemoteSession? session = TryGetValidSession(req, touchActivity: true);
            if (session is null)
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
                return;
            }

            SnapshotPayload cuesPayload = Volatile.Read(ref _cuesSnapshotPayload);
            req.Headers.TryGetValue("If-None-Match", out string? ifNoneMatch);
            if (MatchesIfNoneMatch(ifNoneMatch, cuesPayload.Etag))
            {
                await WriteNotModifiedAsync(stream, cuesPayload.Etag, ct).ConfigureAwait(false);
                return;
            }

            string[] etagHeaders =
            [
                $"ETag: {cuesPayload.Etag}",
                "Cache-Control: no-cache"
            ];
            await WriteJsonResponseAsync(stream, 200, "OK", cuesPayload.JsonBytes, etagHeaders, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/cues/go")
        {
            await HandlePostCueActionAsync(stream, req, remoteIp, isGoCommand: true, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/cues/hold-auto")
        {
            await HandlePostCueActionAsync(stream, req, remoteIp, isGoCommand: false, ct).ConfigureAwait(false);
            return;
        }

        if (method == "POST" && path == "/api/cmd")
        {
            await HandlePostCommandAsync(stream, req, remoteIp, ct).ConfigureAwait(false);
            return;
        }

        await WriteTextResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not Found", extraHeaders: null, ct).ConfigureAwait(false);
    }

    private async Task HandlePostLoginAsync(
        NetworkStream stream,
        HttpRequestData req,
        string remoteIp,
        CancellationToken ct)
    {
        if (IsRateLimited(remoteIp, out int retryAfterSec))
        {
            string html = WebRemoteHtmlAssets.BuildLoginHtml(
                LocalizationService.Instance.CurrentLanguage,
                errorCode: "rate_limited",
                retryAfterSec: retryAfterSec);
            await WriteHtmlResponseAsync(
                stream,
                429,
                "Too Many Requests",
                html,
                [$"Retry-After: {retryAfterSec}"],
                ct).ConfigureAwait(false);
            return;
        }

        string bodyText = Encoding.UTF8.GetString(req.Body);
        string submittedPin = ExtractFormField(bodyText, "pin")?.Trim() ?? string.Empty;

        string expectedPin;
        lock (_stateLock)
        {
            expectedPin = _pin;
        }

        if (string.IsNullOrEmpty(expectedPin) || !FixedTimeEqualsString(submittedPin, expectedPin))
        {
            RecordFailedAuth(remoteIp);
            string html = WebRemoteHtmlAssets.BuildLoginHtml(
                LocalizationService.Instance.CurrentLanguage,
                errorCode: "invalid_pin");
            await WriteHtmlResponseAsync(stream, 401, "Unauthorized", html, extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        ClearFailedAuth(remoteIp);
        RemoteSession session = CreateSession();
        string[] cookieHeaders =
        [
            $"Set-Cookie: khv_sid={session.Sid}; Path=/; HttpOnly; SameSite=Lax"
        ];
        await WriteRedirectAsync(stream, "/", cookieHeaders, ct).ConfigureAwait(false);
    }

    private async Task HandleGetPairAsync(
        NetworkStream stream,
        HttpRequestData req,
        string remoteIp,
        CancellationToken ct)
    {
        if (IsRateLimited(remoteIp, out int retryAfterSec))
        {
            string html = WebRemoteHtmlAssets.BuildLoginHtml(
                LocalizationService.Instance.CurrentLanguage,
                errorCode: "rate_limited",
                retryAfterSec: retryAfterSec);
            await WriteHtmlResponseAsync(
                stream,
                429,
                "Too Many Requests",
                html,
                [$"Retry-After: {retryAfterSec}"],
                ct).ConfigureAwait(false);
            return;
        }

        string token = ExtractQueryParam(req.Query, "t") ?? string.Empty;
        string expectedToken;
        lock (_stateLock)
        {
            expectedToken = _bootstrapToken;
        }

        if (string.IsNullOrEmpty(expectedToken) ||
            string.IsNullOrEmpty(token) ||
            !FixedTimeEqualsString(token, expectedToken))
        {
            RecordFailedAuth(remoteIp);
            string html = WebRemoteHtmlAssets.BuildLoginHtml(
                LocalizationService.Instance.CurrentLanguage,
                errorCode: "invalid_qr");
            await WriteHtmlResponseAsync(stream, 401, "Unauthorized", html, extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        ClearFailedAuth(remoteIp);
        RemoteSession session = CreateSession();
        string[] cookieHeaders =
        [
            $"Set-Cookie: khv_sid={session.Sid}; Path=/; HttpOnly; SameSite=Lax"
        ];
        await WriteRedirectAsync(stream, "/", cookieHeaders, ct).ConfigureAwait(false);
    }

    private async Task HandlePostCommandAsync(NetworkStream stream, HttpRequestData req, string remoteIp, CancellationToken ct)
    {
        if (IsRateLimited(remoteIp, out int authRetryAfter))
        {
            await WriteJsonResponseAsync(
                stream,
                429,
                "Too Many Requests",
                "{\"error\":\"rate_limited\"}"u8.ToArray(),
                [$"Retry-After: {authRetryAfter}"],
                ct).ConfigureAwait(false);
            return;
        }

        RemoteSession? session = TryGetValidSession(req, touchActivity: true);
        if (session is null)
        {
            await WriteJsonResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        req.Headers.TryGetValue("X-KHV-CSRF", out string? csrfHeader);
        if (string.IsNullOrEmpty(csrfHeader) || !FixedTimeEqualsString(csrfHeader.Trim(), session.CsrfToken))
        {
            RecordFailedAuth(remoteIp);
            await WriteJsonResponseAsync(stream, 403, "Forbidden", "{\"error\":\"invalid_csrf\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (!_allowRemoteCommands)
        {
            await WriteJsonResponseAsync(stream, 403, "Forbidden", "{\"error\":\"read_only_mode\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (IsCommandRateLimited(remoteIp, out int cmdRetryAfter))
        {
            await WriteJsonResponseAsync(
                stream,
                429,
                "Too Many Requests",
                "{\"error\":\"rate_limited\"}"u8.ToArray(),
                [$"Retry-After: {cmdRetryAfter}"],
                ct).ConfigureAwait(false);
            return;
        }

        string? cmd = null;
        string? sourceId = null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(req.Body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                await WriteJsonResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_json\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
                return;
            }

            if (doc.RootElement.TryGetProperty("cmd", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
            {
                cmd = cmdEl.GetString()?.Trim().ToLowerInvariant();
            }

            if (doc.RootElement.TryGetProperty("sourceId", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String)
            {
                sourceId = srcEl.GetString()?.Trim();
            }
        }
        catch (JsonException)
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", "{\"error\":\"invalid_json\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrEmpty(cmd) || !AllowedCommands.Contains(cmd))
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", "{\"error\":\"unsupported_command\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (cmd == "preview" && string.IsNullOrEmpty(sourceId))
        {
            await WriteJsonResponseAsync(stream, 400, "Bad Request", "{\"error\":\"missing_source_id\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            CommandReceived?.Invoke(cmd, sourceId);
        }
        catch (Exception ex)
        {
            _logger.Warn("WebRemote", $"Errore gestione comando remoto '{cmd}': {ex.Message}");
        }

        await WriteJsonResponseAsync(stream, 200, "OK", "{\"ok\":true}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
    }

    private async Task HandlePostCueActionAsync(
        NetworkStream stream,
        HttpRequestData req,
        string remoteIp,
        bool isGoCommand,
        CancellationToken ct)
    {
        if (IsRateLimited(remoteIp, out int authRetryAfter))
        {
            await WriteJsonResponseAsync(
                stream,
                429,
                "Too Many Requests",
                "{\"error\":\"rate_limited\"}"u8.ToArray(),
                [$"Retry-After: {authRetryAfter}"],
                ct).ConfigureAwait(false);
            return;
        }

        RemoteSession? session = TryGetValidSession(req, touchActivity: true);
        if (session is null)
        {
            await WriteJsonResponseAsync(stream, 401, "Unauthorized", "{\"error\":\"unauthorized\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        req.Headers.TryGetValue("X-KHV-CSRF", out string? csrfHeader);
        if (string.IsNullOrEmpty(csrfHeader) || !FixedTimeEqualsString(csrfHeader.Trim(), session.CsrfToken))
        {
            RecordFailedAuth(remoteIp);
            await WriteJsonResponseAsync(stream, 403, "Forbidden", "{\"error\":\"invalid_csrf\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (!_allowRemoteCommands)
        {
            await WriteJsonResponseAsync(stream, 403, "Forbidden", "{\"error\":\"read_only_mode\"}"u8.ToArray(), extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        if (IsCommandRateLimited(remoteIp, out int cmdRetryAfter))
        {
            await WriteJsonResponseAsync(
                stream,
                429,
                "Too Many Requests",
                "{\"error\":\"rate_limited\"}"u8.ToArray(),
                [$"Retry-After: {cmdRetryAfter}"],
                ct).ConfigureAwait(false);
            return;
        }

        Func<CancellationToken, Task<WebRemoteCueActionResult>>? handler = isGoCommand
            ? CueGoHandler
            : CueToggleHoldAutoHandler;

        if (handler is null)
        {
            byte[] unavailable = JsonSerializer.SerializeToUtf8Bytes(
                new WebRemoteCueActionResult(
                    Ok: false,
                    Executed: false,
                    Message: LocalizationService.Instance.Get("WebRemote_Err_CueEngineUnavailable")),
                JsonOptions);
            await WriteJsonResponseAsync(stream, 503, "Service Unavailable", unavailable, extraHeaders: null, ct).ConfigureAwait(false);
            return;
        }

        WebRemoteCueActionResult actionResult;
        try
        {
            actionResult = await handler(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.Warn("WebRemote", $"Errore comando scaletta '{(isGoCommand ? "go" : "hold-auto")}': {ex.Message}");
            actionResult = new WebRemoteCueActionResult(Ok: false, Executed: false, Message: ex.Message);
        }

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(actionResult, JsonOptions);
        await WriteJsonResponseAsync(stream, 200, "OK", jsonBytes, extraHeaders: null, ct).ConfigureAwait(false);
    }

    private RemoteSession CreateSession()
    {
        long now = Environment.TickCount64;
        var session = new RemoteSession(
            Sid: GenerateUrlSafeToken(32),
            CsrfToken: GenerateUrlSafeToken(24),
            ExpiresAtMs: now + SessionDurationMs,
            LastSeenAtMs: now);

        WebRemoteStatus? statusToNotify = null;
        lock (_stateLock)
        {
            PruneExpiredSessionsLocked(now);

            while (_sessions.Count >= MaxSessions)
            {
                string? oldestKey = null;
                long oldestSeen = long.MaxValue;
                foreach (var kv in _sessions)
                {
                    if (kv.Value.LastSeenAtMs < oldestSeen)
                    {
                        oldestSeen = kv.Value.LastSeenAtMs;
                        oldestKey = kv.Key;
                    }
                }

                if (oldestKey is null)
                {
                    break;
                }

                _sessions.Remove(oldestKey);
            }

            _sessions[session.Sid] = session;
            statusToNotify = UpdateActiveClientsStatusLocked(now);
        }

        if (statusToNotify is not null)
        {
            RaiseStatusChanged(statusToNotify);
        }

        return session;
    }

    private RemoteSession? TryGetValidSession(HttpRequestData req, bool touchActivity)
    {
        string? sid = ExtractCookie(req.Headers, "khv_sid");
        if (string.IsNullOrWhiteSpace(sid))
        {
            return null;
        }

        long now = Environment.TickCount64;
        RemoteSession? result = null;
        WebRemoteStatus? statusToNotify = null;

        lock (_stateLock)
        {
            if (_sessions.TryGetValue(sid, out RemoteSession? found))
            {
                if (now >= found.ExpiresAtMs)
                {
                    _sessions.Remove(sid);
                    statusToNotify = UpdateActiveClientsStatusLocked(now);
                }
                else
                {
                    result = found;
                    if (touchActivity)
                    {
                        bool wasInactive = (now - found.LastSeenAtMs) > ActiveClientWindowMs;
                        found.LastSeenAtMs = now;
                        if (wasInactive)
                        {
                            statusToNotify = UpdateActiveClientsStatusLocked(now);
                        }
                    }
                }
            }
        }

        if (statusToNotify is not null)
        {
            RaiseStatusChanged(statusToNotify);
        }

        return result;
    }

    private void HandleLogoutSession(HttpRequestData req)
    {
        string? sid = ExtractCookie(req.Headers, "khv_sid");
        if (string.IsNullOrWhiteSpace(sid))
        {
            return;
        }

        long now = Environment.TickCount64;
        WebRemoteStatus? statusToNotify = null;

        lock (_stateLock)
        {
            if (_sessions.Remove(sid))
            {
                statusToNotify = UpdateActiveClientsStatusLocked(now);
            }
        }

        if (statusToNotify is not null)
        {
            RaiseStatusChanged(statusToNotify);
        }
    }

    private void OnHousekeepingTick(object? state)
    {
        long now = Environment.TickCount64;
        WebRemoteStatus? statusToNotify = null;

        lock (_stateLock)
        {
            if (_disposed || !_status.IsRunning)
            {
                return;
            }

            PruneExpiredSessionsLocked(now);
            PruneRateLimitMapLocked(now);
            statusToNotify = UpdateActiveClientsStatusLocked(now);
        }

        if (statusToNotify is not null)
        {
            RaiseStatusChanged(statusToNotify);
        }
    }

    private void PruneExpiredSessionsLocked(long nowMs)
    {
        if (_sessions.Count == 0)
        {
            return;
        }

        List<string>? toRemove = null;
        foreach (var kv in _sessions)
        {
            if (nowMs >= kv.Value.ExpiresAtMs)
            {
                toRemove ??= [];
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (string key in toRemove)
            {
                _sessions.Remove(key);
            }
        }
    }

    private WebRemoteStatus? UpdateActiveClientsStatusLocked(long nowMs)
    {
        if (!_status.IsRunning)
        {
            return null;
        }

        int activeCount = 0;
        foreach (RemoteSession s in _sessions.Values)
        {
            if (nowMs < s.ExpiresAtMs && (nowMs - s.LastSeenAtMs) <= ActiveClientWindowMs)
            {
                activeCount++;
            }
        }

        if (activeCount == _status.ActiveClientsCount)
        {
            return null;
        }

        _status = _status with { ActiveClientsCount = activeCount };
        return _status;
    }

    private bool IsRateLimited(string remoteIp, out int retryAfterSeconds)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (!_failedAuthByIp.TryGetValue(remoteIp, out List<long>? attempts))
            {
                retryAfterSeconds = 0;
                return false;
            }

            long cutoff = now - RateLimitWindowMs;
            attempts.RemoveAll(t => t < cutoff);
            if (attempts.Count == 0)
            {
                _failedAuthByIp.Remove(remoteIp);
                retryAfterSeconds = 0;
                return false;
            }

            if (attempts.Count >= RateLimitMaxFailures)
            {
                long oldest = attempts[0];
                long remainingMs = Math.Max(1000, RateLimitWindowMs - (now - oldest));
                retryAfterSeconds = (int)Math.Ceiling(remainingMs / 1000.0);
                return true;
            }

            retryAfterSeconds = 0;
            return false;
        }
    }

    private void RecordFailedAuth(string remoteIp)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (_failedAuthByIp.Count > 256)
            {
                PruneRateLimitMapLocked(now);
            }

            if (!_failedAuthByIp.TryGetValue(remoteIp, out List<long>? attempts))
            {
                attempts = [];
                _failedAuthByIp[remoteIp] = attempts;
            }

            long cutoff = now - RateLimitWindowMs;
            attempts.RemoveAll(t => t < cutoff);
            attempts.Add(now);
        }
    }

    private void ClearFailedAuth(string remoteIp)
    {
        lock (_stateLock)
        {
            _failedAuthByIp.Remove(remoteIp);
        }
    }

    private bool IsCommandRateLimited(string remoteIp, out int retryAfterSeconds)
    {
        long now = Environment.TickCount64;
        lock (_stateLock)
        {
            if (_commandHitsByIp.Count > 256)
            {
                PruneRateLimitMapLocked(now);
            }

            if (!_commandHitsByIp.TryGetValue(remoteIp, out List<long>? hits))
            {
                hits = [];
                _commandHitsByIp[remoteIp] = hits;
            }

            long cutoff = now - CommandRateLimitWindowMs;
            hits.RemoveAll(t => t < cutoff);

            if (hits.Count >= CommandRateLimitMaxRequests)
            {
                long oldest = hits[0];
                long remainingMs = Math.Max(1000, CommandRateLimitWindowMs - (now - oldest));
                retryAfterSeconds = (int)Math.Ceiling(remainingMs / 1000.0);
                return true;
            }

            hits.Add(now);
            retryAfterSeconds = 0;
            return false;
        }
    }

    private void PruneRateLimitMapLocked(long nowMs)
    {
        if (_failedAuthByIp.Count > 0)
        {
            long cutoff = nowMs - RateLimitWindowMs;
            List<string>? emptyKeys = null;
            foreach (var kv in _failedAuthByIp)
            {
                kv.Value.RemoveAll(t => t < cutoff);
                if (kv.Value.Count == 0)
                {
                    emptyKeys ??= [];
                    emptyKeys.Add(kv.Key);
                }
            }

            if (emptyKeys is not null)
            {
                foreach (string key in emptyKeys)
                {
                    _failedAuthByIp.Remove(key);
                }
            }
        }

        if (_commandHitsByIp.Count > 0)
        {
            long cmdCutoff = nowMs - CommandRateLimitWindowMs;
            List<string>? emptyCmdKeys = null;
            foreach (var kv in _commandHitsByIp)
            {
                kv.Value.RemoveAll(t => t < cmdCutoff);
                if (kv.Value.Count == 0)
                {
                    emptyCmdKeys ??= [];
                    emptyCmdKeys.Add(kv.Key);
                }
            }

            if (emptyCmdKeys is not null)
            {
                foreach (string key in emptyCmdKeys)
                {
                    _commandHitsByIp.Remove(key);
                }
            }
        }
    }

    private WebRemoteStatus BuildRunningStatusLocked(int activeClientsCount)
    {
        string listenUrl = $"http://{_lanIp}:{_port}";
        string pairUrl = $"{listenUrl}/pair?t={_bootstrapToken}";
        return new WebRemoteStatus(
            IsRunning: true,
            ListenUrl: listenUrl,
            PairUrl: pairUrl,
            Pin: _pin,
            ActiveClientsCount: activeClientsCount,
            AllowRemoteCommands: _allowRemoteCommands,
            ErrorMessage: null);
    }

    private void RaiseStatusChanged(WebRemoteStatus status)
    {
        try
        {
            StatusChanged?.Invoke(status);
        }
        catch
        {
            // Isola eventuali eccezioni nei subscriber
        }
    }

    private static SnapshotPayload SerializeSnapshot(WebRemoteStateSnapshot snapshot)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
        return new SnapshotPayload(snapshot.Version, $"\"v-{snapshot.Version}\"", json);
    }

    private static SnapshotPayload SerializeCuesSnapshot(long cuesVersion, WebRemoteCuesSnapshot cues)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(cues, JsonOptions);
        return new SnapshotPayload(cuesVersion, $"\"c-{cuesVersion}\"", json);
    }

    private static async Task<HttpReadResult> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxRequestBytes);
        try
        {
            int totalRead = 0;
            int headerEndIndex = -1;

            while (headerEndIndex < 0)
            {
                if (totalRead >= MaxRequestBytes)
                {
                    return HttpReadResult.Error(431, "Request Header Fields Too Large");
                }

                int bytesRead = await stream.ReadAsync(
                    buffer.AsMemory(totalRead, MaxRequestBytes - totalRead),
                    ct).ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    return HttpReadResult.Closed();
                }

                totalRead += bytesRead;
                headerEndIndex = buffer.AsSpan(0, totalRead).IndexOf(HeaderTerminator);
            }

            string headerText = Encoding.ASCII.GetString(buffer, 0, headerEndIndex);
            string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0)
            {
                return HttpReadResult.Error(400, "Bad Request");
            }

            string[] requestLine = lines[0].Split(' ');
            if (requestLine.Length < 3 ||
                !requestLine[2].StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase))
            {
                return HttpReadResult.Error(400, "Bad Request");
            }

            string method = requestLine[0].ToUpperInvariant();
            string rawTarget = requestLine[1];
            if (string.IsNullOrEmpty(rawTarget) || rawTarget[0] != '/')
            {
                return HttpReadResult.Error(400, "Bad Request");
            }

            string path = rawTarget;
            string query = string.Empty;
            int qIdx = rawTarget.IndexOf('?');
            if (qIdx >= 0)
            {
                path = rawTarget[..qIdx];
                query = rawTarget[(qIdx + 1)..];
            }

            if (lines.Length - 1 > MaxHeadersCount)
            {
                return HttpReadResult.Error(431, "Request Header Fields Too Large");
            }

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0)
                {
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    return HttpReadResult.Error(400, "Bad Request");
                }

                string name = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();

                if (headers.TryGetValue(name, out string? existing))
                {
                    string sep = name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ";
                    headers[name] = existing + sep + value;
                }
                else
                {
                    headers[name] = value;
                }
            }

            if (headers.ContainsKey("Transfer-Encoding"))
            {
                return HttpReadResult.Error(411, "Length Required");
            }

            int contentLength = 0;
            if (headers.TryGetValue("Content-Length", out string? clVal))
            {
                if (!int.TryParse(clVal, out contentLength) || contentLength < 0)
                {
                    return HttpReadResult.Error(400, "Bad Request");
                }

                if (contentLength > MaxRequestBytes ||
                    headerEndIndex + HeaderTerminator.Length + contentLength > MaxRequestBytes)
                {
                    return HttpReadResult.Error(413, "Payload Too Large");
                }
            }

            int bodyOffset = headerEndIndex + HeaderTerminator.Length;
            int alreadyReadBody = totalRead - bodyOffset;
            byte[] body = contentLength == 0 ? Array.Empty<byte>() : new byte[contentLength];

            if (contentLength > 0)
            {
                int copyNow = Math.Min(alreadyReadBody, contentLength);
                if (copyNow > 0)
                {
                    Buffer.BlockCopy(buffer, bodyOffset, body, 0, copyNow);
                }

                int filled = copyNow;
                while (filled < contentLength)
                {
                    int n = await stream.ReadAsync(body.AsMemory(filled, contentLength - filled), ct).ConfigureAwait(false);
                    if (n == 0)
                    {
                        return HttpReadResult.Closed();
                    }

                    filled += n;
                }
            }

            return HttpReadResult.Ok(new HttpRequestData(method, path, query, headers, body));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task WriteRedirectAsync(
        NetworkStream stream,
        string location,
        string[]? setCookieHeader,
        CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 303 See Other\r\n");
        sb.Append("Location: ").Append(location).Append("\r\n");
        sb.Append("Cache-Control: no-store\r\n");
        AppendSecurityHeaders(sb);
        if (setCookieHeader is not null)
        {
            foreach (string h in setCookieHeader)
            {
                sb.Append(h).Append("\r\n");
            }
        }

        sb.Append("Content-Length: 0\r\n");
        sb.Append("Connection: close\r\n\r\n");

        byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static async Task WriteNotModifiedAsync(NetworkStream stream, string etag, CancellationToken ct)
    {
        var sb = new StringBuilder(192);
        sb.Append("HTTP/1.1 304 Not Modified\r\n");
        sb.Append("ETag: ").Append(etag).Append("\r\n");
        sb.Append("Cache-Control: no-cache\r\n");
        AppendSecurityHeaders(sb);
        sb.Append("Connection: close\r\n\r\n");

        byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    private static Task WriteHtmlResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string html,
        string[]? extraHeaders,
        CancellationToken ct) =>
        WriteTextResponseAsync(stream, statusCode, reason, "text/html; charset=utf-8", html, extraHeaders, ct);

    private static Task WriteTextResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string text,
        string[]? extraHeaders,
        CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes(text);
        return WriteRawResponseAsync(stream, statusCode, reason, contentType, body, extraHeaders, cacheNoStore: true, ct);
    }

    private static Task WriteJsonResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        byte[] jsonBytes,
        string[]? extraHeaders,
        CancellationToken ct) =>
        WriteRawResponseAsync(stream, statusCode, reason, "application/json; charset=utf-8", jsonBytes, extraHeaders, cacheNoStore: extraHeaders is null, ct);

    private static async Task WriteRawResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        byte[] body,
        string[]? extraHeaders,
        bool cacheNoStore,
        CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(reason).Append("\r\n");
        sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(body.Length).Append("\r\n");
        if (cacheNoStore)
        {
            sb.Append("Cache-Control: no-store\r\n");
        }

        AppendSecurityHeaders(sb);
        if (extraHeaders is not null)
        {
            foreach (string h in extraHeaders)
            {
                sb.Append(h).Append("\r\n");
            }
        }

        sb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
    }

    private static void AppendSecurityHeaders(StringBuilder sb)
    {
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
    }

    private static string? ExtractCookie(Dictionary<string, string> headers, string name)
    {
        if (!headers.TryGetValue("Cookie", out string? cookieHeader) || string.IsNullOrWhiteSpace(cookieHeader))
        {
            return null;
        }

        foreach (string part in cookieHeader.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
            {
                continue;
            }

            string key = part[..eq].Trim();
            if (key.Equals(name, StringComparison.Ordinal))
            {
                return part[(eq + 1)..].Trim();
            }
        }

        return null;
    }

    private static string? ExtractFormField(string formBody, string fieldName)
    {
        if (string.IsNullOrEmpty(formBody))
        {
            return null;
        }

        foreach (string pair in formBody.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string key = eq >= 0 ? pair[..eq] : pair;
            string decodedKey = DecodeUrlComponent(key);
            if (decodedKey.Equals(fieldName, StringComparison.Ordinal))
            {
                string rawVal = eq >= 0 ? pair[(eq + 1)..] : string.Empty;
                return DecodeUrlComponent(rawVal);
            }
        }

        return null;
    }

    private static string? ExtractQueryParam(string query, string paramName) =>
        ExtractFormField(query, paramName);

    private static string DecodeUrlComponent(string raw)
    {
        try
        {
            return Uri.UnescapeDataString(raw.Replace('+', ' '));
        }
        catch
        {
            return raw;
        }
    }

    private static bool MatchesIfNoneMatch(string? headerValue, string currentEtag)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return false;
        }

        foreach (string rawTag in headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string tag = rawTag.Trim();
            if (tag == "*")
            {
                return true;
            }

            if (tag.StartsWith("W/", StringComparison.Ordinal))
            {
                tag = tag[2..].Trim();
            }

            if (string.Equals(tag, currentEtag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool FixedTimeEqualsString(string a, string b)
    {
        byte[] hashA = SHA256.HashData(Encoding.UTF8.GetBytes(a));
        byte[] hashB = SHA256.HashData(Encoding.UTF8.GetBytes(b));
        return CryptographicOperations.FixedTimeEquals(hashA, hashB);
    }

    private static string GenerateSixDigitPin() =>
        RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

    private static string GenerateUrlSafeToken(int byteCount)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static string DetectBestLanIpv4Address()
    {
        try
        {
            string? bestIp = null;
            int bestScore = int.MinValue;

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Unknown)
                {
                    continue;
                }

                bool isVirtual = IsLikelyVirtualAdapter(nic.Name, nic.Description);
                IPInterfaceProperties ipProps = nic.GetIPProperties();
                bool hasIpv4Gateway = ipProps.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address));

                foreach (UnicastIPAddressInformation uni in ipProps.UnicastAddresses)
                {
                    IPAddress ip = uni.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    byte[] b = ip.GetAddressBytes();
                    // Scarta loopback 127.x.x.x e link-local 169.254.x.x
                    if (b[0] == 127 || (b[0] == 169 && b[1] == 254))
                    {
                        continue;
                    }

                    int score = 0;
                    if (!isVirtual) score += 100;
                    if (hasIpv4Gateway) score += 50;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Ethernet) score += 30;
                    if (IsRfc1918Private(b)) score += 40;
                    if (b[0] == 192 && b[1] == 168) score += 10;

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIp = ip.ToString();
                    }
                }
            }

            return bestIp ?? "127.0.0.1";
        }
        catch
        {
            return "127.0.0.1";
        }
    }

    private static bool IsLikelyVirtualAdapter(string name, string description)
    {
        string combined = $"{name} {description}".ToLowerInvariant();
        foreach (string kw in VirtualAdapterKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRfc1918Private(byte[] b) =>
        b[0] == 10 ||
        (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
        (b[0] == 192 && b[1] == 168);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Ignora errori in chiusura
        }

        _connectionGate.Dispose();
    }

    private sealed record SnapshotPayload(long Version, string Etag, byte[] JsonBytes);

    private sealed class RemoteSession(string Sid, string CsrfToken, long ExpiresAtMs, long LastSeenAtMs)
    {
        public string Sid { get; } = Sid;
        public string CsrfToken { get; } = CsrfToken;
        public long ExpiresAtMs { get; } = ExpiresAtMs;
        public long LastSeenAtMs { get; set; } = LastSeenAtMs;
    }

    private sealed record HttpRequestData(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private readonly record struct HttpReadResult(
        HttpRequestData? Request,
        int ErrorStatusCode,
        string? ErrorReason)
    {
        public static HttpReadResult Ok(HttpRequestData req) => new(req, 0, null);
        public static HttpReadResult Closed() => new(null, -1, null);
        public static HttpReadResult Error(int code, string reason) => new(null, code, reason);
    }
}
