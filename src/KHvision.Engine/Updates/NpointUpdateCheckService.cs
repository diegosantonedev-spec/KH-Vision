using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Updates;

namespace KHvision.Engine.Updates;

/// <summary>
/// Servizio HTTP non bloccante per controllo aggiornamenti e avvisi operativi via npoint.io.
/// Timeout breve (4s), validazione rigorosa URL https://, gestione silenziosa di offline/errori.
/// </summary>
public sealed class NpointUpdateCheckService : IUpdateCheckService
{
    private const string PlaceholderMarker = "REPLACE_WITH_NPOINT_ID";
    private const int MaxPayloadBytes = 512 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

    private readonly IAppLogger _logger;
    private readonly string _manifestUrl;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private bool _disposed;

    public NpointUpdateCheckService(
        IAppLogger? logger = null,
        string? manifestUrl = null,
        HttpClient? httpClient = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _manifestUrl = NormalizeNpointManifestUrl(
            string.IsNullOrWhiteSpace(manifestUrl)
                ? UpdateManifestConfig.DefaultManifestUrl
                : manifestUrl.Trim());

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 3,
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = RequestTimeout
            };

            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = RequestTimeout
            };
            _ownsHttpClient = true;
        }
    }

    public async Task<UpdateCheckResult> CheckAsync(
        string currentVersion,
        bool includeBeta,
        IReadOnlyCollection<string> dismissedNoticeIds,
        CancellationToken ct = default)
    {
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        string normalizedCurrent = NormalizeDisplayVersion(currentVersion);

        if (_disposed)
        {
            return FailureResult(normalizedCurrent, nowUtc, LocalizationService.Instance.Get("Update_Err_ServiceClosed"));
        }

        if (!SemVersion.TryParse(currentVersion, out SemVersion? currentSemVer) || currentSemVer is null)
        {
            _logger.Warn("Updates", $"Versione locale non valida per il controllo aggiornamenti: '{currentVersion}'.");
            return FailureResult(normalizedCurrent, nowUtc, LocalizationService.Instance.Get("Update_Err_InvalidLocalVersion"));
        }

        if (string.IsNullOrWhiteSpace(_manifestUrl) ||
            _manifestUrl.Contains(PlaceholderMarker, StringComparison.OrdinalIgnoreCase))
        {
            _logger.Warn("Updates", "Endpoint manifest aggiornamenti non configurato — controllo saltato.");
            return FailureResult(currentSemVer.ToString(), nowUtc, LocalizationService.Instance.Get("Update_Err_NotConfigured"));
        }

        string? validatedManifestUrl = ValidateHttpsUrl(_manifestUrl);
        if (validatedManifestUrl is null)
        {
            _logger.Warn("Updates", $"Endpoint manifest aggiornamenti scartato (richiesto https://): '{_manifestUrl}'.");
            return FailureResult(currentSemVer.ToString(), nowUtc, LocalizationService.Instance.Get("Update_Err_InvalidManifestUrl"));
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, validatedManifestUrl);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            request.Headers.TryAddWithoutValidation("User-Agent", $"KHvision/{SanitizeUserAgentToken(currentSemVer.ToString())}");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(RequestTimeout);

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger.Warn("Updates", $"Controllo aggiornamenti fallito: HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                return FailureResult(
                    currentSemVer.ToString(),
                    DateTimeOffset.UtcNow,
                    LocalizationService.Instance.Format("Update_Err_ServiceUnavailable", (int)response.StatusCode));
            }

            string? json = await ReadResponseStringWithLimitAsync(response.Content, MaxPayloadBytes, timeoutCts.Token)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(json))
            {
                _logger.Warn("Updates", "Manifest aggiornamenti vuoto o superiore al limite consentito.");
                return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_InvalidManifest"));
            }

            if (!TryParseManifest(json, out RemoteUpdateManifest? manifest) || manifest is null)
            {
                _logger.Warn("Updates", "Manifest aggiornamenti JSON malformato o non interpretabile.");
                return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_UnreadableManifest"));
            }

            UpdateCheckResult evaluated = EvaluateManifest(
                manifest,
                currentSemVer,
                includeBeta,
                dismissedNoticeIds ?? [],
                DateTimeOffset.UtcNow);

            _logger.Info(
                "Updates",
                $"Controllo completato: locale=v{evaluated.CurrentVersion} | disponibile={evaluated.IsUpdateAvailable} | obbligatorio={evaluated.IsMandatoryUpdate} | target={evaluated.TargetVersion ?? "-"} ({evaluated.TargetChannel ?? "-"}) | avvisi={evaluated.ActiveNotices.Count}");

            return evaluated;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _logger.Warn("Updates", "Controllo aggiornamenti annullato.");
            return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Summary_Canceled"));
        }
        catch (OperationCanceledException)
        {
            _logger.Warn("Updates", "Controllo aggiornamenti scaduto per timeout (4s) — proseguo normalmente offline.");
            return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_Timeout"));
        }
        catch (HttpRequestException ex)
        {
            _logger.Warn("Updates", $"Controllo aggiornamenti non riuscito (rete offline o server irraggiungibile): {ex.Message}");
            return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_Offline"));
        }
        catch (JsonException ex)
        {
            _logger.Warn("Updates", $"Manifest aggiornamenti JSON non valido: {ex.Message}");
            return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_InvalidManifest"));
        }
        catch (Exception ex)
        {
            _logger.Warn("Updates", $"Errore imprevisto durante il controllo aggiornamenti: {ex.Message}");
            return FailureResult(currentSemVer.ToString(), DateTimeOffset.UtcNow, LocalizationService.Instance.Get("Update_Err_Generic"));
        }
    }

    /// <summary>
    /// Valuta un manifest già decodificato applicando le regole di priorità min_version,
    /// canali stable/beta, filtraggio avvisi programmati e validazione URL https://.
    /// </summary>
    public UpdateCheckResult EvaluateManifest(
        RemoteUpdateManifest manifest,
        SemVersion currentSemVer,
        bool includeBeta,
        IReadOnlyCollection<string> dismissedNoticeIds,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(currentSemVer);

        SemVersion? minSemVer = TryParseOptionalVersion(manifest.MinVersion);
        (SemVersion Version, RemoteReleaseChannel Channel)? stableEntry = ParseChannelEntry(manifest.Stable);
        (SemVersion Version, RemoteReleaseChannel Channel)? betaEntry = ParseChannelEntry(manifest.Beta);

        bool isMandatory = false;
        bool isAvailable = false;
        string? targetVersion = null;
        string? targetChannel = null;
        string? downloadUrl = null;
        IReadOnlyList<string> changelog = [];
        string? mandatoryReason = null;

        // PRIORITA' 1: min_version (Aggiornamento Obbligatorio)
        // Scatta SEMPRE se CurrentVersion < MinVersion, anche con includeBeta == false e anche se min_version è -beta.
        if (minSemVer is not null && currentSemVer < minSemVer)
        {
            isMandatory = true;
            isAvailable = true;
            targetChannel = "mandatory";
            mandatoryReason = string.IsNullOrWhiteSpace(manifest.MinVersionReason)
                ? LocalizationService.Instance.Format("Update_MandatoryVersionReason", minSemVer)
                : manifest.MinVersionReason.Trim();

            (SemVersion Version, RemoteReleaseChannel Channel)? bestMandatory = SelectHighestQualifyingChannel(
                stableEntry,
                betaEntry,
                minSemVer);

            if (bestMandatory is not null)
            {
                targetVersion = bestMandatory.Value.Version.ToString();
                downloadUrl = ResolveSafeDownloadUrl(bestMandatory.Value.Channel.DownloadUrl);
                changelog = SanitizeChangelog(bestMandatory.Value.Channel.Changelog);
            }
            else
            {
                targetVersion = minSemVer.ToString();
                downloadUrl = ResolveSafeDownloadUrl(null);
                changelog = [];
            }
        }
        // PRIORITA' 2: Aggiornamento Opzionale (stable oppure max(stable, beta))
        else
        {
            (SemVersion Version, RemoteReleaseChannel Channel, string ChannelName)? candidate = null;

            if (!includeBeta)
            {
                if (stableEntry is not null && stableEntry.Value.Version > currentSemVer)
                {
                    candidate = (stableEntry.Value.Version, stableEntry.Value.Channel, "stable");
                }
            }
            else
            {
                (SemVersion Version, RemoteReleaseChannel Channel, string ChannelName)? best = null;

                if (stableEntry is not null)
                {
                    best = (stableEntry.Value.Version, stableEntry.Value.Channel, "stable");
                }

                if (betaEntry is not null &&
                    (best is null || betaEntry.Value.Version > best.Value.Version))
                {
                    best = (betaEntry.Value.Version, betaEntry.Value.Channel, "beta");
                }

                if (best is not null && best.Value.Version > currentSemVer)
                {
                    candidate = best;
                }
            }

            if (candidate is not null)
            {
                isAvailable = true;
                targetVersion = candidate.Value.Version.ToString();
                targetChannel = candidate.Value.ChannelName;
                downloadUrl = ResolveSafeDownloadUrl(candidate.Value.Channel.DownloadUrl);
                changelog = SanitizeChangelog(candidate.Value.Channel.Changelog);
            }
        }

        IReadOnlyList<RemoteNotice> activeNotices = FilterActiveNotices(
            manifest.Notices,
            currentSemVer,
            dismissedNoticeIds,
            nowUtc);

        return new UpdateCheckResult
        {
            Succeeded = true,
            ErrorMessage = null,
            CurrentVersion = currentSemVer.ToString(),
            IsMandatoryUpdate = isMandatory,
            IsUpdateAvailable = isAvailable,
            TargetVersion = targetVersion,
            TargetChannel = targetChannel,
            DownloadUrl = downloadUrl,
            Changelog = changelog,
            MandatoryReason = mandatoryReason,
            ActiveNotices = activeNotices,
            CheckedAtUtc = nowUtc
        };
    }

    public static string? ValidateHttpsUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        string trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            return null;
        }

        return uri.AbsoluteUri;
    }

    private static string NormalizeNpointManifestUrl(string url)
    {
        // Converte automaticamente eventuali link dell'editor web (https://www.npoint.io/docs/<id>)
        // nel corrispondente endpoint JSON pubblico (https://api.npoint.io/<id>).
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(uri.Host, "www.npoint.io", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(uri.Host, "npoint.io", StringComparison.OrdinalIgnoreCase)) &&
            uri.AbsolutePath.StartsWith("/docs/", StringComparison.OrdinalIgnoreCase))
        {
            string docId = uri.AbsolutePath["/docs/".Length..].Trim('/');
            if (!string.IsNullOrWhiteSpace(docId))
            {
                return $"https://api.npoint.io/{docId}";
            }
        }

        return url;
    }

    private string ResolveSafeDownloadUrl(string? candidateUrl)
    {
        string? safe = ValidateHttpsUrl(candidateUrl);
        if (safe is not null)
        {
            return safe;
        }

        if (!string.IsNullOrWhiteSpace(candidateUrl))
        {
            _logger.Warn("Updates", $"URL download scartato perché non usa schema https://: '{candidateUrl}'. Uso pagina Releases ufficiale.");
        }

        return ValidateHttpsUrl(UpdateManifestConfig.FallbackReleasesUrl) ?? UpdateManifestConfig.FallbackReleasesUrl;
    }

    private IReadOnlyList<RemoteNotice> FilterActiveNotices(
        IReadOnlyList<RemoteNotice>? notices,
        SemVersion currentSemVer,
        IReadOnlyCollection<string> dismissedNoticeIds,
        DateTimeOffset nowUtc)
    {
        if (notices is null || notices.Count == 0)
        {
            return [];
        }

        var dismissedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (dismissedNoticeIds is not null)
        {
            foreach (string id in dismissedNoticeIds)
            {
                string trimmed = (id ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    dismissedSet.Add(trimmed);
                }
            }
        }

        var active = new List<(RemoteNotice Notice, int SeverityRank, int OriginalIndex)>();
        for (int i = 0; i < notices.Count; i++)
        {
            RemoteNotice raw = notices[i];
            if (!raw.Enabled)
            {
                continue;
            }

            string id = (raw.Id ?? string.Empty).Trim();
            string message = (raw.Message ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(message))
            {
                continue;
            }

            if (raw.StartDate.HasValue && nowUtc < raw.StartDate.Value)
            {
                continue;
            }

            if (raw.EndDate.HasValue && nowUtc > raw.EndDate.Value)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(raw.MinAppVersion))
            {
                if (!SemVersion.TryParse(raw.MinAppVersion, out SemVersion? minApp) ||
                    minApp is null ||
                    currentSemVer < minApp)
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(raw.MaxAppVersion))
            {
                if (!SemVersion.TryParse(raw.MaxAppVersion, out SemVersion? maxApp) ||
                    maxApp is null ||
                    currentSemVer > maxApp)
                {
                    continue;
                }
            }

            if (raw.ShowOnce && dismissedSet.Contains(id))
            {
                continue;
            }

            string normalizedSeverity = NormalizeSeverity(raw.Severity);
            string? safeActionUrl = ValidateHttpsUrl(raw.ActionUrl);
            if (safeActionUrl is null && !string.IsNullOrWhiteSpace(raw.ActionUrl))
            {
                _logger.Warn("Updates", $"ActionUrl non sicura scartata sull'avviso '{id}' (richiesto https://): '{raw.ActionUrl}'.");
            }

            string? cleanActionLabel = safeActionUrl is not null && !string.IsNullOrWhiteSpace(raw.ActionLabel)
                ? raw.ActionLabel.Trim()
                : null;
            if (cleanActionLabel is null)
            {
                safeActionUrl = null;
            }

            string title = string.IsNullOrWhiteSpace(raw.Title)
                ? normalizedSeverity switch
                {
                    "critical" => LocalizationService.Instance.Get("Notices_DefaultTitle_Critical"),
                    "warning" => LocalizationService.Instance.Get("Notices_DefaultTitle_Warning"),
                    _ => LocalizationService.Instance.Get("Notices_DefaultTitle_Info")
                }
                : raw.Title.Trim();

            var cleanNotice = new RemoteNotice
            {
                Id = id,
                Enabled = true,
                Title = title,
                Message = message,
                Severity = normalizedSeverity,
                StartDate = raw.StartDate,
                EndDate = raw.EndDate,
                MinAppVersion = raw.MinAppVersion?.Trim(),
                MaxAppVersion = raw.MaxAppVersion?.Trim(),
                ShowOnce = raw.ShowOnce,
                ActionLabel = cleanActionLabel,
                ActionUrl = safeActionUrl
            };

            int rank = normalizedSeverity switch
            {
                "critical" => 0,
                "warning" => 1,
                _ => 2
            };

            active.Add((cleanNotice, rank, i));
        }

        if (active.Count == 0)
        {
            return [];
        }

        active.Sort((a, b) =>
        {
            int rankCmp = a.SeverityRank.CompareTo(b.SeverityRank);
            return rankCmp != 0 ? rankCmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        });

        var result = new List<RemoteNotice>(active.Count);
        foreach (var entry in active)
        {
            result.Add(entry.Notice);
        }

        return result;
    }

    private static (SemVersion Version, RemoteReleaseChannel Channel)? SelectHighestQualifyingChannel(
        (SemVersion Version, RemoteReleaseChannel Channel)? stableEntry,
        (SemVersion Version, RemoteReleaseChannel Channel)? betaEntry,
        SemVersion minSemVer)
    {
        (SemVersion Version, RemoteReleaseChannel Channel)? best = null;

        if (stableEntry is not null && stableEntry.Value.Version >= minSemVer)
        {
            best = stableEntry;
        }

        if (betaEntry is not null &&
            betaEntry.Value.Version >= minSemVer &&
            (best is null || betaEntry.Value.Version > best.Value.Version))
        {
            best = betaEntry;
        }

        return best;
    }

    private static (SemVersion Version, RemoteReleaseChannel Channel)? ParseChannelEntry(RemoteReleaseChannel? channel)
    {
        if (channel is null || string.IsNullOrWhiteSpace(channel.Version))
        {
            return null;
        }

        return SemVersion.TryParse(channel.Version, out SemVersion? parsed) && parsed is not null
            ? (parsed, channel)
            : null;
    }

    private static SemVersion? TryParseOptionalVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return SemVersion.TryParse(raw, out SemVersion? parsed) ? parsed : null;
    }

    private static IReadOnlyList<string> SanitizeChangelog(IReadOnlyList<string>? items)
    {
        if (items is null || items.Count == 0)
        {
            return [];
        }

        var list = new List<string>(items.Count);
        foreach (string item in items)
        {
            string trimmed = (item ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed))
            {
                list.Add(trimmed);
            }
        }

        return list;
    }

    private static string NormalizeSeverity(string? severity)
    {
        if (string.IsNullOrWhiteSpace(severity))
        {
            return "info";
        }

        return severity.Trim().ToLowerInvariant() switch
        {
            "critical" => "critical",
            "warning" => "warning",
            _ => "info"
        };
    }

    private static UpdateCheckResult FailureResult(string currentVersion, DateTimeOffset checkedAtUtc, string errorMessage) =>
        new()
        {
            Succeeded = false,
            ErrorMessage = errorMessage,
            CurrentVersion = currentVersion,
            IsMandatoryUpdate = false,
            IsUpdateAvailable = false,
            ActiveNotices = [],
            CheckedAtUtc = checkedAtUtc
        };

    private static string NormalizeDisplayVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "0.0.0";
        }

        string trimmed = raw.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? trimmed[1..]
            : trimmed;
    }

    private static string SanitizeUserAgentToken(string version)
    {
        var sb = new StringBuilder(version.Length);
        foreach (char ch in version)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_')
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "0.0.0";
    }

    private static async Task<string?> ReadResponseStringWithLimitAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken ct)
    {
        if (content.Headers.ContentLength.HasValue && content.Headers.ContentLength.Value > maxBytes)
        {
            return null;
        }

        await using Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private bool TryParseManifest(string json, out RemoteUpdateManifest? manifest)
    {
        manifest = null;
        using JsonDocument doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        JsonElement root = doc.RootElement;

        int schemaVersion = GetIntProperty(root, "schema_version", "schemaVersion") ?? 1;
        string? minVersion = GetStringProperty(root, "min_version", "minVersion");
        string? minVersionReason = GetStringProperty(root, "min_version_reason", "minVersionReason");
        RemoteReleaseChannel? stable = ParseChannelObject(root, "stable");
        RemoteReleaseChannel? beta = ParseChannelObject(root, "beta");
        IReadOnlyList<RemoteNotice> notices = ParseNoticesArray(root, "notices");

        manifest = new RemoteUpdateManifest
        {
            SchemaVersion = schemaVersion,
            MinVersion = minVersion,
            MinVersionReason = minVersionReason,
            Stable = stable,
            Beta = beta,
            Notices = notices
        };

        return true;
    }

    private static RemoteReleaseChannel? ParseChannelObject(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, out JsonElement elem, name) || elem.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string version = GetStringProperty(elem, "version") ?? string.Empty;
        string downloadUrl = GetStringProperty(elem, "download_url", "downloadUrl") ?? string.Empty;
        var changelog = new List<string>();

        if (TryGetPropertyIgnoreCase(elem, out JsonElement clElem, "changelog"))
        {
            if (clElem.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in clElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? text = item.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(text))
                        {
                            changelog.Add(text);
                        }
                    }
                }
            }
            else if (clElem.ValueKind == JsonValueKind.String)
            {
                string? text = clElem.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text))
                {
                    changelog.Add(text);
                }
            }
        }

        return new RemoteReleaseChannel
        {
            Version = version,
            DownloadUrl = downloadUrl,
            Changelog = changelog
        };
    }

    private IReadOnlyList<RemoteNotice> ParseNoticesArray(JsonElement root, string name)
    {
        if (!TryGetPropertyIgnoreCase(root, out JsonElement elem, name) || elem.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<RemoteNotice>();
        foreach (JsonElement item in elem.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!TryParseOptionalDateTimeOffset(item, out DateTimeOffset? startDate, "start_date", "startDate"))
            {
                _logger.Warn("Updates", "Avviso scartato: campo start_date non valido.");
                continue;
            }

            if (!TryParseOptionalDateTimeOffset(item, out DateTimeOffset? endDate, "end_date", "endDate"))
            {
                _logger.Warn("Updates", "Avviso scartato: campo end_date non valido.");
                continue;
            }

            list.Add(new RemoteNotice
            {
                Id = GetStringProperty(item, "id") ?? string.Empty,
                Enabled = GetBoolProperty(item, "enabled") ?? true,
                Title = GetStringProperty(item, "title") ?? string.Empty,
                Message = GetStringProperty(item, "message") ?? string.Empty,
                Severity = GetStringProperty(item, "severity") ?? "info",
                StartDate = startDate,
                EndDate = endDate,
                MinAppVersion = GetStringProperty(item, "min_app_version", "minAppVersion"),
                MaxAppVersion = GetStringProperty(item, "max_app_version", "maxAppVersion"),
                ShowOnce = GetBoolProperty(item, "show_once", "showOnce") ?? false,
                ActionLabel = GetStringProperty(item, "action_label", "actionLabel"),
                ActionUrl = GetStringProperty(item, "action_url", "actionUrl")
            });
        }

        return list;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, out JsonElement value, params string[] names)
    {
        foreach (string candidate in names)
        {
            if (obj.TryGetProperty(candidate, out value))
            {
                return true;
            }
        }

        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            foreach (string candidate in names)
            {
                if (string.Equals(prop.Name, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetStringProperty(JsonElement obj, params string[] names)
    {
        if (!TryGetPropertyIgnoreCase(obj, out JsonElement value, names))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static int? GetIntProperty(JsonElement obj, params string[] names)
    {
        if (!TryGetPropertyIgnoreCase(obj, out JsonElement value, names))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int num))
        {
            return num;
        }

        if (value.ValueKind == JsonValueKind.String &&
            int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool? GetBoolProperty(JsonElement obj, params string[] names)
    {
        if (!TryGetPropertyIgnoreCase(obj, out JsonElement value, names))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out bool parsed) => parsed,
            _ => null
        };
    }

    private static bool TryParseOptionalDateTimeOffset(JsonElement obj, out DateTimeOffset? result, params string[] names)
    {
        result = null;
        if (!TryGetPropertyIgnoreCase(obj, out JsonElement value, names) || value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        string? raw = value.GetString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (DateTimeOffset.TryParse(
                raw.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            result = parsed;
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
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
