using FFmpeg.AutoGen;

namespace KHvision.Engine.Video;

/// <summary>
/// Individua e inizializza in sicurezza le DLL runtime LGPL di FFmpeg 8.1 (ABI avcodec-62 / avformat-62 / avutil-60 / swscale-9 / swresample-6).
/// Non lancia eccezioni fatali se le DLL mancano: consente alle immagini e alle sorgenti di sistema
/// di continuare a funzionare normalmente.
/// </summary>
public static class FFmpegBootstrap
{
    public const string MissingDllMessage = "FFmpeg DLL mancanti: esegui scripts/setup-ffmpeg.ps1";

    private static readonly string[] RequiredDlls =
    [
        "avcodec-62.dll",
        "avformat-62.dll",
        "avutil-60.dll",
        "swscale-9.dll",
        "swresample-6.dll"
    ];

    private static readonly object InitLock = new();
    private static bool _initialized;
    private static bool _isAvailable;
    private static string? _resolvedPath;
    private static string? _lastError;

    public static bool IsAvailable => EnsureInitialized(out _);
    public static string? ResolvedPath => _resolvedPath;

    public static bool EnsureInitialized(out string? errorMessage)
    {
        lock (InitLock)
        {
            if (_initialized && _isAvailable)
            {
                errorMessage = null;
                return true;
            }

            string? dir = FindFFmpegDirectory();
            if (dir is null)
            {
                _initialized = true;
                _isAvailable = false;
                _lastError = MissingDllMessage;
                errorMessage = _lastError;
                return false;
            }

            try
            {
                ffmpeg.RootPath = dir;
                uint ver = ffmpeg.avutil_version();
                if (ver == 0)
                {
                    throw new InvalidOperationException("avutil_version ha restituito 0.");
                }

                // Riduce il rumore di log FFmpeg su stderr in produzione
                ffmpeg.av_log_set_level(ffmpeg.AV_LOG_ERROR);

                _resolvedPath = dir;
                _initialized = true;
                _isAvailable = true;
                _lastError = null;
                errorMessage = null;
                return true;
            }
            catch (Exception ex)
            {
                _initialized = true;
                _isAvailable = false;
                _lastError = $"{MissingDllMessage} ({ex.Message})";
                errorMessage = _lastError;
                return false;
            }
        }
    }

    private static string? FindFFmpegDirectory()
    {
        // 1. Accanto all'eseguibile (distribuzione) e risalendo fino alla root della repository (sviluppo)
        string? current = AppContext.BaseDirectory;
        for (int depth = 0; depth < 7 && !string.IsNullOrEmpty(current); depth++)
        {
            string candidate = Path.Combine(current, "native", "ffmpeg");
            if (HasAllRequiredDlls(candidate))
            {
                return candidate;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        // 2. Working directory corrente
        string cwdCandidate = Path.Combine(Directory.GetCurrentDirectory(), "native", "ffmpeg");
        if (HasAllRequiredDlls(cwdCandidate))
        {
            return cwdCandidate;
        }

        return null;
    }

    private static bool HasAllRequiredDlls(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return false;
        }

        foreach (string dllName in RequiredDlls)
        {
            if (!File.Exists(Path.Combine(directory, dllName)))
            {
                return false;
            }
        }

        return true;
    }
}
