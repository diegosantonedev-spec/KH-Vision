using KHvision.Core.Enums;

namespace KHvision.Core.Models;

/// <summary>
/// Descrive un file media (immagine o video) non trovato al caricamento di un progetto .khv.json.
/// </summary>
public sealed record MissingMediaItem(
    string SourceId,
    string SourceName,
    ProjectSourceKind Kind,
    string OriginalPath,
    string? RelativePath = null);

/// <summary>
/// Esito completo del caricamento di un progetto .khv.json, inclusi file mancanti e avvisi non bloccanti.
/// </summary>
public sealed record ProjectLoadReport(
    string ProjectFilePath,
    ProjectDocument Document,
    IReadOnlyList<MissingMediaItem> MissingMedia,
    IReadOnlyList<string> Warnings);
