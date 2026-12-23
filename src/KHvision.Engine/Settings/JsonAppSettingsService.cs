using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Interfaces;
using KHvision.Core.Localization;
using KHvision.Core.Models;

namespace KHvision.Engine.Settings;

/// <summary>
/// Gestisce la persistenza delle impostazioni macchina in %AppData%\KHvision\settings.json
/// tramite System.Text.Json e salvataggio atomico (file temporaneo + File.Move).
/// </summary>
public sealed class JsonAppSettingsService : IAppSettingsService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private const int SaveDebounceMs = 120;

    private readonly IAppLogger _logger;
    private readonly object _ioLock = new();
    private readonly object _queueLock = new();

    private AppSettings? _pendingSettings;
    private bool _workerScheduled;
    private long _saveGeneration;
    private Task? _activeSaveTask;

    public JsonAppSettingsService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        SettingsDirectoryPath = Path.Combine(appData, "KHvision");
        SettingsFilePath = Path.Combine(SettingsDirectoryPath, "settings.json");
    }

    public string SettingsDirectoryPath { get; }
    public string SettingsFilePath { get; }

    public AppSettings Load()
    {
        lock (_ioLock)
        {
            if (!File.Exists(SettingsFilePath))
            {
                return AppSettings.CreateDefault().Normalize();
            }

            try
            {
                string json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
                if (loaded is null)
                {
                    _logger.Warn("Settings", "File settings.json vuoto: caricati valori predefiniti");
                    return AppSettings.CreateDefault().Normalize();
                }

                loaded.UiLanguage = SupportedLanguages.Normalize(loaded.UiLanguage);
                loaded.Normalize();
                _logger.Info(
                    "Settings",
                    $"Impostazioni caricate: {loaded.Video.CanvasPreset} @ {loaded.Video.TargetFps}Hz | Limiter={loaded.Audio.LimiterCeilingDb:0.0} dBFS | Lang={loaded.UiLanguage}");
                return loaded;
            }
            catch (Exception ex)
            {
                _logger.Warn("Settings", $"Errore lettura settings.json (usati default): {ex.Message}");
                return AppSettings.CreateDefault().Normalize();
            }
        }
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings normalized = settings.Clone().Normalize();
        WriteNormalizedAtomic(normalized);
    }

    public void EnqueueSave(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings snapshot = settings.Clone().Normalize();

        lock (_queueLock)
        {
            _pendingSettings = snapshot;
            _saveGeneration++;
            if (!_workerScheduled)
            {
                _workerScheduled = true;
                _activeSaveTask = Task.Run(ProcessQueuedSavesAsync);
            }
        }
    }

    public Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        AppSettings snapshot = settings.Clone().Normalize();
        return Task.Run(() => WriteNormalizedAtomic(snapshot), ct);
    }

    public void FlushPendingSaves()
    {
        Task? pendingTask;
        AppSettings? remaining;

        lock (_queueLock)
        {
            pendingTask = _activeSaveTask;
            remaining = _pendingSettings;
            _pendingSettings = null;
        }

        if (remaining is not null)
        {
            try
            {
                WriteNormalizedAtomic(remaining);
            }
            catch (Exception ex)
            {
                _logger.Warn("Settings", $"Flush impostazioni in chiusura non riuscito: {ex.Message}");
            }
        }

        if (pendingTask is not null && !pendingTask.IsCompleted)
        {
            try
            {
                pendingTask.Wait(TimeSpan.FromMilliseconds(500));
            }
            catch
            {
                // Ignora eventuali eccezioni già loggate dal worker
            }
        }
    }

    private async Task ProcessQueuedSavesAsync()
    {
        while (true)
        {
            long observedGen;
            lock (_queueLock)
            {
                observedGen = _saveGeneration;
            }

            await Task.Delay(SaveDebounceMs).ConfigureAwait(false);

            AppSettings? toWrite = null;
            lock (_queueLock)
            {
                if (_saveGeneration != observedGen && _pendingSettings is not null)
                {
                    // Nuova modifica arrivata durante il debounce: accorpa nel ciclo successivo
                    continue;
                }

                toWrite = _pendingSettings;
                _pendingSettings = null;
                if (toWrite is null)
                {
                    _workerScheduled = false;
                    _activeSaveTask = null;
                    return;
                }
            }

            try
            {
                WriteNormalizedAtomic(toWrite);
            }
            catch
            {
                // Errore già registrato in WriteNormalizedAtomic
            }

            lock (_queueLock)
            {
                if (_pendingSettings is null)
                {
                    _workerScheduled = false;
                    _activeSaveTask = null;
                    return;
                }
            }
        }
    }

    private void WriteNormalizedAtomic(AppSettings normalized)
    {
        normalized.UiLanguage = SupportedLanguages.Normalize(normalized.UiLanguage);
        lock (_ioLock)
        {
            Directory.CreateDirectory(SettingsDirectoryPath);

            string json = JsonSerializer.Serialize(normalized, SerializerOptions);
            string tempPath = $"{SettingsFilePath}.tmp";

            try
            {
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, SettingsFilePath, overwrite: true);
                _logger.Info(
                    "Settings",
                    $"Impostazioni salvate: {normalized.Video.CanvasPreset} @ {normalized.Video.TargetFps}Hz | Limiter={normalized.Audio.LimiterCeilingDb:0.0} dBFS | Lang={normalized.UiLanguage}");
            }
            catch (Exception ex)
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Ignora pulizia file temporaneo
                }

                _logger.Error("Settings", $"Errore salvataggio settings.json in '{SettingsFilePath}'", ex);
                throw;
            }
        }
    }
}
