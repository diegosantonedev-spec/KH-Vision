using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using KHvision.Core.Captions;
using KHvision.Engine.Captions;
using Xunit;

namespace KHvision.Engine.Tests.Captions;

public sealed class CaptionModelManagerTests : IDisposable
{
    private readonly string _tempDir;

    public CaptionModelManagerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"khv-caption-models-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignora cleanup temp
        }
    }

    [Theory]
    [InlineData(GgmlModelValidator.MagicGgml)]
    [InlineData(GgmlModelValidator.MagicGgmf)]
    [InlineData(GgmlModelValidator.MagicGgjt)]
    [InlineData(GgmlModelValidator.MagicGgla)]
    public void GgmlModelValidator_AcceptsValidMagicHeaders(uint magic)
    {
        string path = Path.Combine(_tempDir, $"valid-{magic:X8}.bin");
        byte[] data = CreateFakeGgmlPayload(magic, sizeBytes: 1024 * 1024 + 64);
        File.WriteAllBytes(path, data);

        GgmlValidationResult result = GgmlModelValidator.ValidateFile(path);
        Assert.True(result.IsValid);
        Assert.Equal(magic, result.MagicNumber);
        Assert.Equal(data.Length, result.FileSizeBytes);
        Assert.Null(result.ErrorMessage);
    }

    [Fact]
    public void GgmlModelValidator_RejectsCorruptMagicAndUndersizedFile()
    {
        string corruptPath = Path.Combine(_tempDir, "corrupt.bin");
        byte[] corruptData = CreateFakeGgmlPayload(0xDEADBEEF, sizeBytes: 1024 * 1024 + 16);
        File.WriteAllBytes(corruptPath, corruptData);

        GgmlValidationResult corruptResult = GgmlModelValidator.ValidateFile(corruptPath);
        Assert.False(corruptResult.IsValid);
        Assert.Contains("magic", corruptResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        string tinyPath = Path.Combine(_tempDir, "tiny.bin");
        byte[] tinyData = CreateFakeGgmlPayload(GgmlModelValidator.MagicGgml, sizeBytes: 128);
        File.WriteAllBytes(tinyPath, tinyData);

        GgmlValidationResult tinyResult = GgmlModelValidator.ValidateFile(tinyPath);
        Assert.False(tinyResult.IsValid);
        Assert.Contains("too small", tinyResult.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CaptionModelCatalog_HasPinned64HexSha256ForBaseAndSmallQ51()
    {
        Assert.Equal(64, CaptionModelCatalog.BaseQ51.Sha256.Length);
        Assert.Equal(64, CaptionModelCatalog.SmallQ51.Sha256.Length);
        Assert.All(CaptionModelCatalog.BaseQ51.Sha256, c => Assert.True(Uri.IsHexDigit(c)));
        Assert.All(CaptionModelCatalog.SmallQ51.Sha256, c => Assert.True(Uri.IsHexDigit(c)));
    }

    [Fact]
    public async Task DownloadModelAsync_ValidSha256AndGgml_MovesAtomicallyAndRemovesTmp()
    {
        byte[] payload = CreateFakeGgmlPayload(GgmlModelValidator.MagicGgjt, sizeBytes: 1024 * 1024 + 512);
        string expectedSha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        var descriptor = new CaptionModelDescriptor(
            Id: "ggml-test-ok",
            DisplayName: "Test Model",
            FileName: "ggml-test-ok.bin",
            ApproximateSizeMb: 1,
            Sha256: expectedSha,
            DownloadUrl: "https://models.khvision.local/ggml-test-ok.bin",
            IsMultilingual: true,
            RecommendedProfile: "Test");

        using var httpClient = new HttpClient(new FakeBytesHttpHandler(payload));
        using var manager = new CaptionModelManager(_tempDir, httpClient);

        var reportedPhases = new List<string>();
        var progress = new SyncProgress<CaptionModelDownloadProgress>(p => reportedPhases.Add(p.Phase));

        string installedPath = await manager.DownloadModelAsync(descriptor, progress);

        Assert.True(File.Exists(installedPath));
        Assert.False(File.Exists(installedPath + ".tmp"));
        Assert.True(manager.IsModelInstalled(descriptor.Id));
        Assert.True(manager.IsModelInstalled(descriptor));
        Assert.Contains("Downloading", reportedPhases);
        Assert.Contains("Completed", reportedPhases);

        IReadOnlyList<InstalledCaptionModel> listed = manager.ListInstalledModels();
        Assert.Single(listed);
        Assert.Equal(payload.Length, listed[0].FileSizeBytes);

        // DeleteModel removes cleanly
        Assert.True(manager.DeleteModel(descriptor.Id));
        Assert.False(manager.IsModelInstalled(descriptor.Id));
        Assert.False(manager.DeleteModel(descriptor.Id));
    }

    [Fact]
    public async Task DownloadModelAsync_WrongSha256_ThrowsAndCleansUpTmpFile()
    {
        byte[] payload = CreateFakeGgmlPayload(GgmlModelValidator.MagicGgml, sizeBytes: 1024 * 1024 + 128);
        string wrongSha = new string('0', 64);

        var descriptor = new CaptionModelDescriptor(
            Id: "test-model-bad-sha",
            DisplayName: "Bad SHA",
            FileName: "ggml-bad-sha.bin",
            ApproximateSizeMb: 1,
            Sha256: wrongSha,
            DownloadUrl: "https://models.khvision.local/ggml-bad-sha.bin",
            IsMultilingual: true,
            RecommendedProfile: "Test");

        using var httpClient = new HttpClient(new FakeBytesHttpHandler(payload));
        using var manager = new CaptionModelManager(_tempDir, httpClient);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => manager.DownloadModelAsync(descriptor));

        string expectedFinalPath = Path.Combine(_tempDir, descriptor.FileName);
        Assert.False(File.Exists(expectedFinalPath));
        Assert.False(File.Exists(expectedFinalPath + ".tmp"));
        Assert.False(manager.IsModelInstalled(descriptor.Id));
    }

    [Fact]
    public async Task ImportModelFileAsync_OfflineUsb_ValidatesGgmlHandlesCustomShaWarningAndRejectsCorrupt()
    {
        string usbDir = Path.Combine(_tempDir, "usb");
        string modelsDir = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(usbDir);

        byte[] validPayload = CreateFakeGgmlPayload(GgmlModelValidator.MagicGgml, sizeBytes: 1024 * 1024 + 256);
        string validSha = Convert.ToHexString(SHA256.HashData(validPayload)).ToLowerInvariant();
        string usbValidPath = Path.Combine(usbDir, "usb-model.bin");
        await File.WriteAllBytesAsync(usbValidPath, validPayload);

        var matchingDescriptor = new CaptionModelDescriptor(
            Id: "offline-match",
            DisplayName: "Offline Match",
            FileName: "ggml-offline-match.bin",
            ApproximateSizeMb: 1,
            Sha256: validSha,
            DownloadUrl: "https://models.khvision.local/ggml-offline-match.bin",
            IsMultilingual: true,
            RecommendedProfile: "Test");

        using var manager = new CaptionModelManager(modelsDir);

        // 1. Exact SHA-256 match: succeeds without warning
        CaptionModelImportResult exactResult = await manager.ImportModelFileAsync(usbValidPath, matchingDescriptor);
        Assert.True(exactResult.Succeeded);
        Assert.True(exactResult.Sha256Matched);
        Assert.Null(exactResult.WarningMessage);
        Assert.NotNull(exactResult.DestinationPath);
        Assert.True(File.Exists(exactResult.DestinationPath!));
        Assert.False(File.Exists(exactResult.DestinationPath! + ".tmp"));

        // 2. Valid GGML custom model with different SHA-256: succeeds with structured warning
        var customDescriptor = matchingDescriptor with
        {
            Id = "offline-custom",
            FileName = "ggml-offline-custom.bin",
            Sha256 = new string('a', 64)
        };
        CaptionModelImportResult customResult = await manager.ImportModelFileAsync(usbValidPath, customDescriptor);
        Assert.True(customResult.Succeeded);
        Assert.False(customResult.Sha256Matched);
        Assert.False(string.IsNullOrWhiteSpace(customResult.WarningMessage));
        Assert.True(File.Exists(customResult.DestinationPath!));

        // 3. Corrupt non-GGML file: rejected cleanly
        string usbCorruptPath = Path.Combine(usbDir, "not-a-model.bin");
        await File.WriteAllBytesAsync(usbCorruptPath, CreateFakeGgmlPayload(0x11223344, sizeBytes: 1024 * 1024 + 16));
        CaptionModelImportResult corruptResult = await manager.ImportModelFileAsync(usbCorruptPath, matchingDescriptor);
        Assert.False(corruptResult.Succeeded);
        Assert.False(string.IsNullOrWhiteSpace(corruptResult.ErrorMessage));
    }

    internal static byte[] CreateFakeGgmlPayload(uint magic, int sizeBytes)
    {
        byte[] data = new byte[sizeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), magic);
        for (int i = 4; i < sizeBytes; i += 4096)
        {
            data[i] = (byte)((i / 4096) & 0xFF);
        }

        return data;
    }

    private sealed class FakeBytesHttpHandler : HttpMessageHandler
    {
        private readonly byte[] _data;

        public FakeBytesHttpHandler(byte[] data)
        {
            _data = data;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_data)
            };
            response.Content.Headers.ContentLength = _data.Length;
            return Task.FromResult(response);
        }
    }

    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _callback;
        public SyncProgress(Action<T> callback) => _callback = callback;
        public void Report(T value) => _callback(value);
    }
}
