using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Servizio di persistenza progetti KHvision (.khv.json) e risoluzione portabile dei percorsi media.
/// </summary>
public interface IProjectService
{
    Task SaveAsync(string filePath, ProjectDocument doc, CancellationToken ct = default);
    Task<ProjectDocument> LoadAsync(string filePath, CancellationToken ct = default);
    string? ResolveMediaPath(string projectFilePath, string? relativePath, string? absolutePath);
    string? ComputeRelativePath(string projectFilePath, string? mediaFilePath);
}
