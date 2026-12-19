using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto per il caricamento e salvataggio atomico delle impostazioni macchina (%AppData%\KHvision\settings.json).
/// </summary>
public interface IAppSettingsService
{
    string SettingsDirectoryPath { get; }
    string SettingsFilePath { get; }

    AppSettings Load();
    void Save(AppSettings settings);
}
