using KHvision.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace KHvision.Engine.Audio;

/// <summary>
/// Gestisce una singola uscita hardware WASAPI Shared a bassa latenza (~30ms) con resampling automatico
/// e gestione sicura della disconnessione a caldo (cuffie/USB) senza crash.
/// </summary>
internal sealed class WasapiOutputChannel : IDisposable
{
    private const int TargetLatencyMs = 30;

    private readonly string _channelLabel;
    private readonly ISampleProvider _sourceProvider;
    private readonly object _sync = new();

    private MMDevice? _mmDevice;
    private WasapiOut? _wasapiOut;
    private volatile bool _isOutputOwned;
    private bool _disposed;

    public WasapiOutputChannel(string channelLabel, ISampleProvider sourceProvider)
    {
        _channelLabel = channelLabel;
        _sourceProvider = sourceProvider;
    }

    public event Action<string>? DeviceFaulted;

    public bool IsActive => _isOutputOwned;

    public AudioDeviceInfo ActiveDevice { get; private set; } = AudioDeviceInfo.Disabled;

    public bool Open(MMDeviceEnumerator enumerator, AudioDeviceInfo targetDevice, out string? errorMessage)
    {
        errorMessage = null;

        lock (_sync)
        {
            CloseLocked();

            if (_disposed || targetDevice.IsDisabled)
            {
                ActiveDevice = AudioDeviceInfo.Disabled;
                return true;
            }

            try
            {
                var mmDevice = enumerator.GetDevice(targetDevice.Id);
                if (mmDevice.State != DeviceState.Active)
                {
                    mmDevice.Dispose();
                    errorMessage = $"{_channelLabel}: dispositivo '{targetDevice.Name}' non attivo.";
                    ActiveDevice = AudioDeviceInfo.Disabled;
                    return false;
                }

                int deviceSampleRate = mmDevice.AudioClient.MixFormat.SampleRate;
                ISampleProvider pipeline = _sourceProvider;

                // Adatta automaticamente sample rate Windows non-48kHz (es. 44.1 kHz / 96 kHz)
                if (deviceSampleRate > 0 && deviceSampleRate != _sourceProvider.WaveFormat.SampleRate)
                {
                    pipeline = new WdlResamplingSampleProvider(_sourceProvider, deviceSampleRate);
                }

                var wasapiOut = new WasapiOut(
                    mmDevice,
                    AudioClientShareMode.Shared,
                    useEventSync: true,
                    latency: TargetLatencyMs);

                // Segna il canale come posseduto da WASAPI PRIMA di Init/Play per impedire
                // che IdleMeterPumpLoop legga contemporaneamente lo stesso BroadcastBusSampleProvider.
                _isOutputOwned = true;
                _mmDevice = mmDevice;
                _wasapiOut = wasapiOut;

                wasapiOut.PlaybackStopped += OnPlaybackStopped;
                wasapiOut.Init(pipeline);
                wasapiOut.Play();

                ActiveDevice = targetDevice with { SampleRate = deviceSampleRate > 0 ? deviceSampleRate : 48000 };
                return true;
            }
            catch (Exception ex)
            {
                CloseLocked();
                ActiveDevice = AudioDeviceInfo.Disabled;
                errorMessage = $"{_channelLabel}: impossibile aprire '{targetDevice.Name}' ({ex.Message})";
                return false;
            }
        }
    }

    public void Close()
    {
        lock (_sync)
        {
            CloseLocked();
            ActiveDevice = AudioDeviceInfo.Disabled;
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null)
        {
            return;
        }

        string deviceName = ActiveDevice.Name;
        lock (_sync)
        {
            CloseLocked();
            ActiveDevice = AudioDeviceInfo.Disabled;
        }

        DeviceFaulted?.Invoke($"{_channelLabel}: dispositivo '{deviceName}' scollegato o interrotto");
    }

    private void CloseLocked()
    {
        if (_wasapiOut is not null)
        {
            var output = _wasapiOut;
            _wasapiOut = null;
            output.PlaybackStopped -= OnPlaybackStopped;

            try
            {
                output.Stop();
            }
            catch
            {
                // Ignora eccezioni di stop su dispositivi già disconnessi
            }

            try
            {
                output.Dispose();
            }
            catch
            {
                // Ignora eccezioni di dispose su handle WASAPI invalidati
            }
        }

        if (_mmDevice is not null)
        {
            try
            {
                _mmDevice.Dispose();
            }
            catch
            {
                // Ignora eccezioni di rilascio MMDevice
            }

            _mmDevice = null;
        }

        _isOutputOwned = false;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseLocked();
            ActiveDevice = AudioDeviceInfo.Disabled;
        }
    }
}
