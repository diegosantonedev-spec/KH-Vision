using System.Buffers.Binary;
using KHvision.Core.Interfaces;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace KHvision.Engine.Captions;

/// <summary>
/// Acquisizione audio dedicata per Offline Live Captions via NAudio.Wasapi.WasapiCapture (Shared Mode).
/// Scrive PCM float interleaved nel medesimo SpscAudioRingBuffer in modo lock-free e zero-allocazioni a regime,
/// gestendo eventuali disconnessioni del dispositivo senza eccezioni non gestite.
/// </summary>
public sealed class WasapiDedicatedCaptionCapture : ICaptionAudioCapture
{
    private readonly object _lifecycleLock = new();
    private readonly string? _deviceId;
    private readonly SpscAudioRingBuffer _ringBuffer;
    private readonly IAppLogger _logger;

    private float[] _conversionScratch = new float[16384];
    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _device;
    private WasapiCapture? _capture;
    private WaveFormat? _captureFormat;
    private volatile bool _isCapturing;
    private volatile bool _disposed;

    public WasapiDedicatedCaptionCapture(
        string? deviceId,
        SpscAudioRingBuffer ringBuffer,
        IAppLogger? logger = null)
    {
        _deviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _ringBuffer = ringBuffer ?? throw new ArgumentNullException(nameof(ringBuffer));
        _logger = logger ?? NullAppLogger.Instance;
    }

    public int SourceSampleRate { get; private set; } = 48000;
    public int SourceChannels { get; private set; } = 1;
    public bool IsCapturing => _isCapturing;

    public event Action<string>? DeviceFaulted;

    public bool Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_isCapturing)
            {
                return true;
            }

            try
            {
                _enumerator ??= new MMDeviceEnumerator();
                MMDevice? device = ResolveCaptureDevice(_enumerator, _deviceId);
                if (device is null || device.State != DeviceState.Active)
                {
                    device?.Dispose();
                    string message = _deviceId is null
                        ? "No active default WASAPI capture device available for Live Captions."
                        : $"Selected WASAPI capture device '{_deviceId}' is unavailable.";
                    _logger.Warn("Captions", message);
                    DeviceFaulted?.Invoke(message);
                    return false;
                }

                var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 20);
                WaveFormat format = capture.WaveFormat;

                SourceSampleRate = Math.Max(8000, format.SampleRate);
                SourceChannels = Math.Max(1, format.Channels);
                _ringBuffer.UpdateFormatMetadata(SourceSampleRate, SourceChannels);
                _captureFormat = format;
                _device = device;
                _capture = capture;

                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;
                capture.StartRecording();
                _isCapturing = true;

                _logger.Info(
                    "Captions",
                    $"Dedicated WASAPI capture started on '{device.FriendlyName}' ({SourceSampleRate}Hz, {SourceChannels}ch, {format.Encoding}/{format.BitsPerSample}-bit).");
                return true;
            }
            catch (Exception ex)
            {
                StopLocked();
                string message = $"Failed to open WASAPI capture device for Live Captions: {ex.Message}";
                _logger.Warn("Captions", message);
                DeviceFaulted?.Invoke(message);
                return false;
            }
        }
    }

    public void Stop()
    {
        lock (_lifecycleLock)
        {
            StopLocked();
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _disposed || !_isCapturing)
        {
            return;
        }

        WaveFormat? format = _captureFormat;
        if (format is null)
        {
            return;
        }

        int bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        int frameBytes = format.BlockAlign > 0
            ? format.BlockAlign
            : bytesPerSample * Math.Max(1, format.Channels);
        int completeBytes = frameBytes > 0
            ? (e.BytesRecorded / frameBytes) * frameBytes
            : e.BytesRecorded;
        int sampleCount = completeBytes / bytesPerSample;
        if (sampleCount <= 0)
        {
            return;
        }

        // Assicura scratch buffer (solo crescita iniziale se necessario; a regime zero allocazioni)
        if (_conversionScratch.Length < sampleCount)
        {
            _conversionScratch = new float[Math.Max(sampleCount, _conversionScratch.Length * 2)];
        }

        int converted = ConvertBytesToFloat(e.Buffer.AsSpan(0, completeBytes), format, _conversionScratch);
        if (converted > 0)
        {
            _ringBuffer.Write(_conversionScratch.AsSpan(0, converted));
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool hadError = e.Exception is not null;
        string? faultMessage = null;

        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            if (ReferenceEquals(sender, _capture))
            {
                StopLocked();
                if (hadError)
                {
                    faultMessage = $"Dedicated Live Captions capture device stopped unexpectedly: {e.Exception!.Message}";
                }
            }
        }

        if (!string.IsNullOrEmpty(faultMessage))
        {
            _logger.Warn("Captions", faultMessage);
            DeviceFaulted?.Invoke(faultMessage);
        }
    }

    private void StopLocked()
    {
        _isCapturing = false;
        _captureFormat = null;

        if (_capture is not null)
        {
            WasapiCapture cap = _capture;
            _capture = null;
            cap.DataAvailable -= OnDataAvailable;
            cap.RecordingStopped -= OnRecordingStopped;

            try
            {
                cap.StopRecording();
            }
            catch
            {
                // Dispositivo già scollegato
            }

            try
            {
                cap.Dispose();
            }
            catch
            {
                // Handle già invalidato
            }
        }

        if (_device is not null)
        {
            try
            {
                _device.Dispose();
            }
            catch
            {
                // Ignora errori rilascio COM
            }

            _device = null;
        }
    }

    private static MMDevice? ResolveCaptureDevice(MMDeviceEnumerator enumerator, string? deviceId)
    {
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                return enumerator.GetDevice(deviceId);
            }
            catch
            {
                return null;
            }
        }

        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch
        {
            try
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            }
            catch
            {
                return null;
            }
        }
    }

    internal static int ConvertBytesToFloat(ReadOnlySpan<byte> bytes, WaveFormat format, Span<float> destination)
    {
        bool isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (format is WaveFormatExtensible ext && ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT);

        if (isFloat && format.BitsPerSample == 32)
        {
            int count = Math.Min(bytes.Length / 4, destination.Length);
            for (int i = 0; i < count; i++)
            {
                destination[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(i * 4, 4));
            }

            return count;
        }

        if (format.BitsPerSample == 16)
        {
            int count = Math.Min(bytes.Length / 2, destination.Length);
            for (int i = 0; i < count; i++)
            {
                short sample = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(i * 2, 2));
                destination[i] = sample / 32768.0f;
            }

            return count;
        }

        if (format.BitsPerSample == 24)
        {
            int count = Math.Min(bytes.Length / 3, destination.Length);
            for (int i = 0; i < count; i++)
            {
                int offset = i * 3;
                int raw = bytes[offset] | (bytes[offset + 1] << 8) | ((sbyte)bytes[offset + 2] << 16);
                destination[i] = raw / 8388608.0f;
            }

            return count;
        }

        if (format.BitsPerSample == 32)
        {
            int count = Math.Min(bytes.Length / 4, destination.Length);
            for (int i = 0; i < count; i++)
            {
                int sample = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i * 4, 4));
                destination[i] = sample / 2147483648.0f;
            }

            return count;
        }

        return 0;
    }

    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();

            try
            {
                _enumerator?.Dispose();
            }
            catch
            {
                // Ignora
            }

            _enumerator = null;
        }
    }
}
