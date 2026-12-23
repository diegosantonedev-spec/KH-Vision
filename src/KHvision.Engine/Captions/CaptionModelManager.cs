using System.Security.Cryptography;
using KHvision.Core.Captions;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Captions;

/// <summary>
/// Stato di avanzamento streaming del download di un modello Whisper GGML.
/// </summary>
public sealed record CaptionModelDownloadProgress(
    string ModelId,
    long BytesDownloaded,
    long? TotalBytes,
    double? ProgressRatio,
    string Phase);

/// <summary>
/// Descrittore di un modello Whisper GGML installato localmente su disco.
/// </summary>
public sealed record InstalledCaptionModel(
    string ModelId,
    string FilePath,
    long FileSizeBytes,
    DateTimeOffset LastModifiedUtc,
    CaptionModelDescriptor? CatalogDescriptor);

/// <summary>
/// Esito strutturato dell'importazione 100% offline di un modello GGML da disco/USB.
/// </summary>
public sealed record CaptionModelImportResult(
    bool Succeeded,
    string? DestinationPath,
    string? ComputedSha256,
    bool Sha256Matched,
    string? WarningMessage,
    string? ErrorMessage);

/// <summary>
/// Gestisce la libreria locale dei modelli GGML per Offline Live Captions:
/// - Cartella predefinita %LocalAppData%\KHvision\models\captions\
/// - Download HTTP streaming con SHA-256 incrementale, validazione GGML e rename atomico
/// - Import 100% offline da file locale / chiavetta USB
/// - Rimozione sicura senza eccezioni bloccanti.
/// </summary>
public sealed class CaptionModelManager : IDisposable
{
    private const int StreamBufferSize = 81920;

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly IAppLogger _logger;
    private readonly long _minValidModelBytes;

    public CaptionModelManager(
        string? modelsDirectory = null,
        HttpClient? httpClient = null,
        IAppLogger? logger = null,
        long minValidModelBytes = GgmlModelValidator.DefaultMinFileSizeBytes)
    {
        ModelsDirectory = string.IsNullOrWhiteSpace(modelsDirectory)
            ? GetDefaultModelsDirectory()
            : Path.GetFullPath(modelsDirectory);

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            _ownsHttpClient = true;
        }

        _logger = logger ?? NullAppLogger.Instance;
        _minValidModelBytes = Math.Max(4L, minValidModelBytes);
    }

    public string ModelsDirectory { get; }

    public static string GetDefaultModelsDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "KHvision", "models", "captions");
        }

        return Path.Combine(AppContext.BaseDirectory, "models", "captions");
    }

    public string GetModelPath(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("Model ID cannot be null or empty.", nameof(modelId));
        }

        CaptionModelDescriptor? catalogEntry = CaptionModelCatalog.FindById(modelId);
        if (catalogEntry is not null)
        {
            return Path.Combine(ModelsDirectory, catalogEntry.FileName);
        }

        string safeName = SanitizeFileName(modelId);
        if (!safeName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            safeName += ".bin";
        }

        return Path.Combine(ModelsDirectory, safeName);
    }

    public string GetModelPath(CaptionModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Path.Combine(ModelsDirectory, SanitizeFileName(model.FileName));
    }

    public bool IsModelInstalled(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        string path = GetModelPath(modelId);
        return GgmlModelValidator.ValidateFile(path, _minValidModelBytes).IsValid;
    }

    public bool IsModelInstalled(CaptionModelDescriptor model)
    {
        ArgumentNullException.ThrowIfNull(model);
        string path = GetModelPath(model);
        return GgmlModelValidator.ValidateFile(path, _minValidModelBytes).IsValid;
    }

    public IReadOnlyList<InstalledCaptionModel> ListInstalledModels()
    {
        if (!Directory.Exists(ModelsDirectory))
        {
            return [];
        }

        var installed = new List<InstalledCaptionModel>();
        try
        {
            foreach (string filePath in Directory.EnumerateFiles(ModelsDirectory, "*.bin", SearchOption.TopDirectoryOnly))
            {
                GgmlValidationResult validation = GgmlModelValidator.ValidateFile(filePath, _minValidModelBytes);
                if (!validation.IsValid)
                {
                    continue;
                }

                string fileName = Path.GetFileName(filePath);
                CaptionModelDescriptor? catalogDescriptor = FindCatalogByFileName(fileName);
                string modelId = catalogDescriptor?.Id ?? Path.GetFileNameWithoutExtension(fileName);
                DateTimeOffset modifiedUtc = new(File.GetLastWriteTimeUtc(filePath), TimeSpan.Zero);

                installed.Add(new InstalledCaptionModel(
                    ModelId: modelId,
                    FilePath: filePath,
                    FileSizeBytes: validation.FileSizeBytes,
                    LastModifiedUtc: modifiedUtc,
                    CatalogDescriptor: catalogDescriptor));
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Unable to enumerate caption models in '{ModelsDirectory}': {ex.Message}");
        }

        installed.Sort((a, b) => string.Compare(a.ModelId, b.ModelId, StringComparison.OrdinalIgnoreCase));
        return installed;
    }

    public async Task<string> DownloadModelAsync(
        CaptionModelDescriptor model,
        IProgress<CaptionModelDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);

        if (string.IsNullOrWhiteSpace(model.DownloadUrl) ||
            !Uri.TryCreate(model.DownloadUrl, UriKind.Absolute, out Uri? downloadUri) ||
            !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Model download URL must be a valid HTTPS URL.", nameof(model));
        }

        Directory.CreateDirectory(ModelsDirectory);
        string finalPath = Path.Combine(ModelsDirectory, SanitizeFileName(model.FileName));
        string tmpPath = finalPath + ".tmp";

        TryDeleteFileQuietly(tmpPath);

        try
        {
            progress?.Report(new CaptionModelDownloadProgress(model.Id, 0, null, 0.0, "Connecting"));

            using var request = new HttpRequestMessage(HttpMethod.Get, downloadUri);
            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            response.EnsureSuccessStatusCode();

            long? totalBytes = response.Content.Headers.ContentLength;
            long downloadedBytes = 0;

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[StreamBufferSize];

            await using (Stream networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: StreamBufferSize,
                useAsync: true))
            {
                while (true)
                {
                    int read = await networkStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    downloadedBytes += read;

                    double? ratio = totalBytes is > 0
                        ? Math.Clamp((double)downloadedBytes / totalBytes.Value, 0.0, 1.0)
                        : null;

                    progress?.Report(new CaptionModelDownloadProgress(
                        model.Id,
                        downloadedBytes,
                        totalBytes,
                        ratio,
                        "Downloading"));
                }

                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            progress?.Report(new CaptionModelDownloadProgress(model.Id, downloadedBytes, totalBytes, 1.0, "Verifying"));

            GgmlValidationResult ggmlCheck = GgmlModelValidator.ValidateFile(tmpPath, _minValidModelBytes);
            if (!ggmlCheck.IsValid)
            {
                throw new InvalidDataException($"Downloaded model failed GGML header validation: {ggmlCheck.ErrorMessage}");
            }

            string computedHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(model.Sha256))
            {
                string expectedHash = model.Sha256.Trim().ToLowerInvariant();
                if (!string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Downloaded model SHA-256 mismatch for '{model.Id}'. Expected {expectedHash}, got {computedHash}.");
                }
            }
            else
            {
                _logger.Warn("Captions", $"Model '{model.Id}' has no pinned SHA-256; verified GGML header only.");
            }

            File.Move(tmpPath, finalPath, overwrite: true);
            _logger.Info("Captions", $"Model '{model.Id}' downloaded and verified ({downloadedBytes} bytes, SHA-256={computedHash[..12]}...).");
            progress?.Report(new CaptionModelDownloadProgress(model.Id, downloadedBytes, totalBytes, 1.0, "Completed"));
            return finalPath;
        }
        catch
        {
            TryDeleteFileQuietly(tmpPath);
            throw;
        }
    }

    public async Task<CaptionModelImportResult> ImportModelFileAsync(
        string sourceFilePath,
        CaptionModelDescriptor targetModel,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(targetModel);

        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return new CaptionModelImportResult(
                Succeeded: false,
                DestinationPath: null,
                ComputedSha256: null,
                Sha256Matched: false,
                WarningMessage: null,
                ErrorMessage: "Source model file does not exist.");
        }

        GgmlValidationResult ggmlCheck = GgmlModelValidator.ValidateFile(sourceFilePath, _minValidModelBytes);
        if (!ggmlCheck.IsValid)
        {
            return new CaptionModelImportResult(
                Succeeded: false,
                DestinationPath: null,
                ComputedSha256: null,
                Sha256Matched: false,
                WarningMessage: null,
                ErrorMessage: ggmlCheck.ErrorMessage ?? "Invalid GGML model file.");
        }

        Directory.CreateDirectory(ModelsDirectory);
        string finalPath = Path.Combine(ModelsDirectory, SanitizeFileName(targetModel.FileName));
        string tmpPath = finalPath + ".tmp";

        TryDeleteFileQuietly(tmpPath);

        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[StreamBufferSize];

            await using (var src = new FileStream(
                sourceFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: StreamBufferSize,
                useAsync: true))
            await using (var dst = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: StreamBufferSize,
                useAsync: true))
            {
                while (true)
                {
                    int read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                }

                await dst.FlushAsync(ct).ConfigureAwait(false);
            }

            string computedHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            bool shaMatched = false;
            string? warning = null;

            if (!string.IsNullOrWhiteSpace(targetModel.Sha256))
            {
                string expectedHash = targetModel.Sha256.Trim().ToLowerInvariant();
                if (string.Equals(computedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    shaMatched = true;
                }
                else
                {
                    warning = $"Imported valid GGML model with custom SHA-256 ({computedHash[..12]}... differs from catalog digest for '{targetModel.Id}').";
                    _logger.Warn("Captions", warning);
                }
            }
            else
            {
                warning = $"Catalog digest not pinned for '{targetModel.Id}'; verified GGML header only.";
            }

            File.Move(tmpPath, finalPath, overwrite: true);
            _logger.Info("Captions", $"Imported offline model '{targetModel.Id}' to '{finalPath}' (SHA-256 matched={shaMatched}).");

            return new CaptionModelImportResult(
                Succeeded: true,
                DestinationPath: finalPath,
                ComputedSha256: computedHash,
                Sha256Matched: shaMatched,
                WarningMessage: warning,
                ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(tmpPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(tmpPath);
            _logger.Warn("Captions", $"Failed importing offline model '{sourceFilePath}': {ex.Message}");
            return new CaptionModelImportResult(
                Succeeded: false,
                DestinationPath: null,
                ComputedSha256: null,
                Sha256Matched: false,
                WarningMessage: null,
                ErrorMessage: ex.Message);
        }
    }

    public bool DeleteModel(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return false;
        }

        try
        {
            string path = GetModelPath(modelId);
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            TryDeleteFileQuietly(path + ".tmp");
            _logger.Info("Captions", $"Deleted caption model '{modelId}' ({path}).");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Captions", $"Unable to delete caption model '{modelId}': {ex.Message}");
            return false;
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private static CaptionModelDescriptor? FindCatalogByFileName(string fileName)
    {
        for (int i = 0; i < CaptionModelCatalog.All.Count; i++)
        {
            if (string.Equals(CaptionModelCatalog.All[i].FileName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return CaptionModelCatalog.All[i];
            }
        }

        return null;
    }

    private static string SanitizeFileName(string raw)
    {
        string fileName = Path.GetFileName(raw.Trim());
        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = fileName.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }

        string sanitized = new(chars);
        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
        {
            throw new ArgumentException($"Invalid model file name: '{raw}'.");
        }

        return sanitized;
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignora file temporaneamente bloccati
        }
    }
}
