using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Interfaces;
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

    private readonly IAppLogger _logger;
    private readonly object _ioLock = new();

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

                loaded.Normalize();
                _logger.Info(
                    "Settings",
                    $"Impostazioni caricate: {loaded.Video.CanvasPreset} @ {loaded.Video.TargetFps}Hz | Limiter={loaded.Audio.LimiterCeilingDb:0.0} dBFS");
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

        lock (_ioLock)
        {
            AppSettings normalized = settings.Clone().Normalize();
            Directory.CreateDirectory(SettingsDirectoryPath);

            string json = JsonSerializer.Serialize(normalized, SerializerOptions);
            string tempPath = $"{SettingsFilePath}.tmp";

            try
            {
                File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tempPath, SettingsFilePath, overwrite: true);
                _logger.Info(
                    "Settings",
                    $"Impostazioni salvate: {normalized.Video.CanvasPreset} @ {normalized.Video.TargetFps}Hz | Limiter={normalized.Audio.LimiterCeilingDb:0.0} dBFS");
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
