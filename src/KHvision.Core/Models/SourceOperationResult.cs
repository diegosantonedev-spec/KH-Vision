namespace KHvision.Core.Models;

/// <summary>
/// Risultato di un'operazione di importazione di una sorgente utente (immagine o video).
/// </summary>
public sealed record SourceOperationResult(
    bool Success,
    InputSource? Source,
    string? ErrorMessage);
