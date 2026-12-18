using KHvision.Core.Models;

namespace KHvision.Core.Interfaces;

/// <summary>
/// Fornisce l'elenco delle sorgenti di input iniziali.
/// </summary>
public interface ISourceProvider
{
    IReadOnlyList<InputSource> GetInitialSources();
}
