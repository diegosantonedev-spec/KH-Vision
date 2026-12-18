using System.Globalization;
using System.Text;
using System.Threading.Channels;
using KHvision.Core.Interfaces;

namespace KHvision.Engine.Diagnostics;

/// <summary>
/// Logger diagnostico su file rotanti a zero dipendenze esterne:
/// - Cartella prevedibile: %LocalAppData%\KHvision\logs (o percorso personalizzato)
/// - File giornalieri khvision-YYYYMMDD.log con rotazione automatica oltre 5 MB
/// - Pulizia automatica dei file più vecchi di 7 giorni
/// - Scrittura completamente non bloccante tramite Channel&lt;string&gt; in background
///   (nessun I/O sincrono su thread video 60fps o audio WASAPI).
/// </summary>
public sealed class RotatingFileLogger : IAppLogger
{
    public const long DefaultMaxFileBytes = 5L * 1024L * 1024L;
    public const int DefaultRetentionDays = 7;

    private readonly long _maxFileBytes;
    private readonly int _retentionDays;
    private readonly Channel<string> _channel;
    private readonly Task _writerTask;
    private readonly CancellationTokenSource _cts = new();

    private volatile string _currentLogFilePath;
    private string _activeDateStamp = string.Empty;
    private StreamWriter? _writer;
    private long _currentFileBytes;
    private volatile bool _disposed;

    public RotatingFileLogger(
        string? logDirectoryPath = null,
        long maxFileBytes = DefaultMaxFileBytes,
        int retentionDays = DefaultRetentionDays)
    {
        _maxFileBytes = Math.Max(64 * 1024, maxFileBytes);
        _retentionDays = Math.Max(1, retentionDays);

        LogDirectoryPath = string.IsNullOrWhiteSpace(logDirectoryPath)
            ? GetDefaultLogDirectory()
            : logDirectoryPath;

        try
        {
            Directory.CreateDirectory(LogDirectoryPath);
        }
        catch
        {
            // Fallback silenzioso nella cartella base dell'applicazione
            LogDirectoryPath = Path.Combine(AppContext.BaseDirectory, "logs");
            try
            {
                Directory.CreateDirectory(LogDirectoryPath);
            }
            catch
            {
                // Ignora se filesystem in sola lettura
            }
        }

        string today = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        _currentLogFilePath = Path.Combine(LogDirectoryPath, $"khvision-{today}.log");

        // Canale limitato con DropOldest: i thread real-time 60fps / WASAPI non si bloccano mai
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(4096)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _writerTask = Task.Factory.StartNew(
            WriterLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public string LogDirectoryPath { get; }
    public string CurrentLogFilePath => _currentLogFilePath;

    public static string GetDefaultLogDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "KHvision", "logs");
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    public void Info(string category, string message) => Enqueue("INFO ", category, message, null);
    public void Warn(string category, string message) => Enqueue("WARN ", category, message, null);
    public void Error(string category, string message, Exception? exception = null) => Enqueue("ERROR", category, message, exception);

    private void Enqueue(string level, string category, string message, Exception? exception)
    {
        if (_disposed)
        {
            return;
        }

        string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        string safeCategory = string.IsNullOrWhiteSpace(category) ? "App" : category.Trim();
        string safeMessage = message ?? string.Empty;

        string line = exception is null
            ? $"{timestamp} [{level}] [{safeCategory}] {safeMessage}"
            : $"{timestamp} [{level}] [{safeCategory}] {safeMessage}{Environment.NewLine}{exception}";

        _channel.Writer.TryWrite(line);
    }

    private async Task WriterLoopAsync()
    {
        try
        {
            CleanupOldLogs();

            while (await _channel.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                bool wroteAny = false;
                while (_channel.Reader.TryRead(out string? line))
                {
                    WriteLineSafe(line);
                    wroteAny = true;
                }

                if (wroteAny)
                {
                    FlushWriterSafe();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Chiusura normale
        }
        catch
        {
            // Il logger non deve mai far terminare il processo
        }
        finally
        {
            // Drena eventuali ultimi messaggi accodati prima della chiusura
            while (_channel.Reader.TryRead(out string? remaining))
            {
                WriteLineSafe(remaining);
            }

            FlushWriterSafe();
            CloseWriterSafe();
        }
    }

    private void WriteLineSafe(string line)
    {
        try
        {
            EnsureActiveWriter();
            if (_writer is null)
            {
                return;
            }

            _writer.WriteLine(line);
            _currentFileBytes += Encoding.UTF8.GetByteCount(line) + Environment.NewLine.Length;

            if (_currentFileBytes >= _maxFileBytes)
            {
                RotateCurrentFile();
            }
        }
        catch
        {
            // Nessuna eccezione I/O deve propagarsi dal logger
            CloseWriterSafe();
        }
    }

    private void EnsureActiveWriter()
    {
        string today = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if (_writer is not null && string.Equals(_activeDateStamp, today, StringComparison.Ordinal))
        {
            return;
        }

        CloseWriterSafe();
        Directory.CreateDirectory(LogDirectoryPath);

        if (!string.Equals(_activeDateStamp, today, StringComparison.Ordinal))
        {
            CleanupOldLogs();
        }

        _activeDateStamp = today;
        string path = Path.Combine(LogDirectoryPath, $"khvision-{today}.log");
        _currentLogFilePath = path;

        var stream = new FileStream(
            path,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 16384,
            useAsync: false);

        _currentFileBytes = stream.Length;
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false
        };

        if (_currentFileBytes >= _maxFileBytes)
        {
            RotateCurrentFile();
        }
    }

    private void RotateCurrentFile()
    {
        CloseWriterSafe();

        string activePath = _currentLogFilePath;
        if (File.Exists(activePath))
        {
            string stamp = _activeDateStamp;
            for (int index = 1; index <= 999; index++)
            {
                string archived = Path.Combine(LogDirectoryPath, $"khvision-{stamp}-{index:D3}.log");
                if (!File.Exists(archived))
                {
                    try
                    {
                        File.Move(activePath, archived);
                    }
                    catch
                    {
                        // Se il file è temporaneamente bloccato da un lettore esterno, riprova al ciclo successivo
                    }

                    break;
                }
            }
        }

        _currentFileBytes = 0;
        var stream = new FileStream(
            activePath,
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite,
            bufferSize: 16384,
            useAsync: false);

        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = false
        };
    }

    private void CleanupOldLogs()
    {
        try
        {
            if (!Directory.Exists(LogDirectoryPath))
            {
                return;
            }

            DateTime cutoffUtc = DateTime.UtcNow.AddDays(-_retentionDays);
            foreach (string file in Directory.EnumerateFiles(LogDirectoryPath, "khvision-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                    {
                        File.Delete(file);
                    }
                }
                catch
                {
                    // Ignora file temporaneamente bloccati
                }
            }
        }
        catch
        {
            // Ignora errori enumerazione cartella
        }
    }

    private void FlushWriterSafe()
    {
        try
        {
            _writer?.Flush();
        }
        catch
        {
            // Ignora
        }
    }

    private void CloseWriterSafe()
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // Ignora
        }
        finally
        {
            _writer = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _channel.Writer.TryComplete();

        try
        {
            if (!_writerTask.Wait(1000))
            {
                _cts.Cancel();
                _writerTask.Wait(300);
            }
        }
        catch
        {
            // Ignora errori durante chiusura
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
