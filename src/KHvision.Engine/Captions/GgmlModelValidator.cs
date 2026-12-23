using System.Buffers.Binary;

namespace KHvision.Engine.Captions;

/// <summary>
/// Esito strutturato della validazione header GGML di un file modello whisper.cpp.
/// </summary>
public sealed record GgmlValidationResult(
    bool IsValid,
    uint MagicNumber,
    long FileSizeBytes,
    string? ErrorMessage);

/// <summary>
/// Validatore deterministico per file modello GGML di whisper.cpp.
/// Controlla leggibilità, dimensione minima di sicurezza e magic number ufficiale GGML.
/// </summary>
public static class GgmlModelValidator
{
    public const long DefaultMinFileSizeBytes = 1024L * 1024L; // 1 MB

    public const uint MagicGgml = 0x67676d6c; // 'ggml' (LE uint32)
    public const uint MagicGgmf = 0x67676d66; // 'ggmf' (LE uint32)
    public const uint MagicGgjt = 0x67676a74; // 'ggjt' (LE uint32)
    public const uint MagicGgla = 0x67676c61; // 'ggla' (LE uint32)

    public static bool IsValidMagic(uint magic) =>
        magic is MagicGgml or MagicGgmf or MagicGgjt or MagicGgla;

    public static GgmlValidationResult ValidateFile(
        string filePath,
        long minFileSizeBytes = DefaultMinFileSizeBytes)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new GgmlValidationResult(false, 0, 0, "Model file path is empty.");
        }

        long effectiveMinSize = Math.Max(4L, minFileSizeBytes);

        try
        {
            if (!File.Exists(filePath))
            {
                return new GgmlValidationResult(false, 0, 0, $"Model file not found: '{filePath}'.");
            }

            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: false);

            long fileSize = stream.Length;
            if (fileSize < effectiveMinSize)
            {
                return new GgmlValidationResult(
                    false,
                    0,
                    fileSize,
                    $"Model file is too small ({fileSize} bytes; minimum expected is {effectiveMinSize} bytes).");
            }

            Span<byte> header = stackalloc byte[4];
            int bytesRead = ReadExactHeader(stream, header);
            if (bytesRead < 4)
            {
                return new GgmlValidationResult(
                    false,
                    0,
                    fileSize,
                    "Unable to read 4-byte GGML magic header.");
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (!IsValidMagic(magic))
            {
                return new GgmlValidationResult(
                    false,
                    magic,
                    fileSize,
                    $"Invalid GGML magic header: 0x{magic:X8}.");
            }

            return new GgmlValidationResult(true, magic, fileSize, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GgmlValidationResult(false, 0, 0, $"Cannot read model file: {ex.Message}");
        }
    }

    private static int ReadExactHeader(Stream stream, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int read = stream.Read(destination[total..]);
            if (read <= 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
