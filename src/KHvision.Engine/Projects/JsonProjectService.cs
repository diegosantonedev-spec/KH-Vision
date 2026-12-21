using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;

namespace KHvision.Engine.Projects;

/// <summary>
/// Implementazione nativa (System.Text.Json) per salvare e caricare progetti KHvision (.khv.json).
/// Usa salvataggio atomico tramite file temporaneo per evitare corruzioni in caso di interruzione improvvisa.
/// </summary>
public sealed class JsonProjectService : IProjectService
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IAppLogger _logger;

    public JsonProjectService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public async Task SaveAsync(string filePath, ProjectDocument doc, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(doc);

        string fullPath = Path.GetFullPath(filePath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        doc.SchemaVersion = doc.SchemaVersion <= 0 ? 1 : doc.SchemaVersion;
        doc.SavedAtUtc = DateTime.UtcNow;

        string json = JsonSerializer.Serialize(doc, SerializerOptions);
        string tempPath = $"{fullPath}.tmp";

        try
        {
            await File.WriteAllTextAsync(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct)
                .ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
            _logger.Info("Project", $"Progetto salvato: '{fullPath}' ({doc.Sources.Count} sorgenti utente)");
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
                // Ignora errore pulizia file temporaneo
            }

            _logger.Error("Project", $"Errore salvataggio progetto '{fullPath}'", ex);
            throw;
        }
    }

    public async Task<ProjectDocument> LoadAsync(string filePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"File progetto non trovato: '{fullPath}'", fullPath);
        }

        try
        {
            string json = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, ct).ConfigureAwait(false);
            ProjectDocument? doc = JsonSerializer.Deserialize<ProjectDocument>(json, SerializerOptions);
            if (doc is null)
            {
                throw new InvalidDataException("Il file progetto JSON è vuoto o non valido.");
            }

            if (doc.SchemaVersion <= 0)
            {
                doc.SchemaVersion = 1;
            }

            doc.OutputPreferences ??= new ProjectOutputPreferences();
            doc.AudioPreferences ??= new ProjectAudioPreferences();
            doc.PipConfig = doc.PipConfig?.Normalize();
            doc.Sources ??= [];
            doc.BgmTracks ??= [];
            doc.DskPresets ??= [];

            if (string.IsNullOrWhiteSpace(doc.ProjectName))
            {
                doc.ProjectName = StripProjectExtension(Path.GetFileName(fullPath));
            }

            _logger.Info("Project", $"Progetto letto: '{fullPath}' (schema v{doc.SchemaVersion}, {doc.Sources.Count} sorgenti utente)");
            return doc;
        }
        catch (Exception ex)
        {
            _logger.Error("Project", $"Errore lettura progetto '{fullPath}'", ex);
            throw;
        }
    }

    public string? ResolveMediaPath(string projectFilePath, string? relativePath, string? absolutePath)
    {
        // 1. Priorità al percorso relativo rispetto alla cartella del file .khv.json (massima portabilità)
        if (!string.IsNullOrWhiteSpace(projectFilePath) && !string.IsNullOrWhiteSpace(relativePath))
        {
            try
            {
                string? projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
                if (!string.IsNullOrWhiteSpace(projectDir))
                {
                    string candidate = Path.GetFullPath(Path.Combine(projectDir, relativePath));
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            catch
            {
                // Continua con il percorso assoluto
            }
        }

        // 2. Fallback al percorso assoluto salvato
        if (!string.IsNullOrWhiteSpace(absolutePath))
        {
            try
            {
                string candidate = Path.GetFullPath(absolutePath);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Percorso non valido
            }
        }

        return null;
    }

    public string? ComputeRelativePath(string projectFilePath, string? mediaFilePath)
    {
        if (string.IsNullOrWhiteSpace(projectFilePath) || string.IsNullOrWhiteSpace(mediaFilePath))
        {
            return null;
        }

        try
        {
            string? projectDir = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
            if (string.IsNullOrWhiteSpace(projectDir))
            {
                return null;
            }

            string fullMedia = Path.GetFullPath(mediaFilePath);
            string? projectRoot = Path.GetPathRoot(projectDir);
            string? mediaRoot = Path.GetPathRoot(fullMedia);

            if (!string.Equals(projectRoot, mediaRoot, StringComparison.OrdinalIgnoreCase))
            {
                // Drive diversi: mantieni solo AbsolutePath
                return null;
            }

            return Path.GetRelativePath(projectDir, fullMedia);
        }
        catch
        {
            return null;
        }
    }

    public static string StripProjectExtension(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return "Nuovo Progetto";
        }

        const string legacyExt = ".khv.json";
        if (fileName.EndsWith(legacyExt, StringComparison.OrdinalIgnoreCase))
        {
            return fileName[..^legacyExt.Length];
        }

        const string primaryExt = ".khv";
        if (fileName.EndsWith(primaryExt, StringComparison.OrdinalIgnoreCase))
        {
            return fileName[..^primaryExt.Length];
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }
}
