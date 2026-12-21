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

    /// <summary>
    /// Accoda il salvataggio atomico di settings.json in background con debounce/coalescenza leggera,
    /// restituendo immediatamente il controllo al thread chiamante senza I/O sincrono su disco.
    /// </summary>
    void EnqueueSave(AppSettings settings);

    /// <summary>
    /// Esegue il salvataggio atomico di settings.json su un thread di background.
    /// </summary>
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);

    /// <summary>
    /// Forza la scrittura deterministica di eventuali salvataggi accodati prima della chiusura dell'app.
    /// </summary>
    void FlushPendingSaves();
}
