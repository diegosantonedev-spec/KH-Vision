namespace KHvision.Core.Interfaces;

/// <summary>
/// Contratto leggero di logging diagnostico strutturato per categoria (zero dipendenze esterne).
/// </summary>
public interface IAppLogger : IDisposable
{
    string LogDirectoryPath { get; }
    string CurrentLogFilePath { get; }

    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? exception = null);
}

/// <summary>
/// Implementazione no-op di fallback usata quando non è configurato un logger su file.
/// </summary>
public sealed class NullAppLogger : IAppLogger
{
    public static NullAppLogger Instance { get; } = new();

    private NullAppLogger()
    {
    }

    public string LogDirectoryPath => string.Empty;
    public string CurrentLogFilePath => string.Empty;

    public void Info(string category, string message) { }
    public void Warn(string category, string message) { }
    public void Error(string category, string message, Exception? exception = null) { }
    public void Dispose() { }
}
