using KHvision.Core.Interfaces;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace KHvision.Engine.Audio;

/// <summary>
/// Feed audio live da dispositivo di acquisizione WASAPI (Capture Card HDMI, microfono, interfaccia USB):
/// - Acquisisce via NAudio.Wasapi.WasapiCapture a bassa latenza (~20ms)
/// - Converte automaticamente qualsiasi formato sorgente (mono, stereo, multicanale, 44.1/48/96kHz, PCM/Float)
///   in 48.000 Hz, 32-bit IEEE Float, Stereo
/// - Alimenta un DualBusAudioRingFeed indipendente (PGM + PVW) senza mai bloccare su bus inattivi
/// - Gestisce scollegamento a caldo (RecordingStopped -> silenzio pulito, zero crash) e Reconnect().
/// </summary>
internal sealed class WasapiCaptureAudioFeed : IDualBusAudioSourceFeed, IDisposable
{
    private const int TargetSampleRate = AudioRingBufferFeed.TargetSampleRate; // 48000
    private const double LiveMaxLatencySeconds = 0.180;

    private readonly object _captureLock = new();
    private readonly string _captureDeviceId;
    private readonly DualBusAudioRingFeed _ringFeed;
    private readonly Action<string>? _onAudioAlert;
    private readonly float[] _resampleScratch = new float[8192];

    private MMDeviceEnumerator? _enumerator;
    private MMDevice? _mmDevice;
    private WasapiCapture? _capture;
    private BufferedWaveProvider? _incomingBuffer;
    private ISampleProvider? _conversionPipeline;
    private bool _disposed;

    public WasapiCaptureAudioFeed(
        string sourceId,
        string captureDeviceId,
        Action<string>? onAudioAlert = null)
    {
        SourceId = sourceId;
        _captureDeviceId = captureDeviceId;
        _onAudioAlert = onAudioAlert;
        _ringFeed = new DualBusAudioRingFeed(sourceId);
        _ringFeed.SetPrebuffering(false);
        _ringFeed.SetPlaying(true);

        StartCaptureInternal(notifyOnError: true);
    }

    public string SourceId { get; }
    public string CaptureDeviceId => _captureDeviceId;

    public IAudioSourceFeed ProgramFeed => _ringFeed.ProgramFeed;
    public IAudioSourceFeed PreviewFeed => _ringFeed.PreviewFeed;

    public void ReadSamples(float[] buffer, int offset, int sampleCount, int sampleRate, bool isTestToneEnabled)
    {
        _ringFeed.ReadSamples(buffer, offset, sampleCount, sampleRate, isTestToneEnabled);
    }

    public bool Reconnect()
    {
        lock (_captureLock)
        {
            if (_disposed)
            {
                return false;
            }

            StopCaptureLocked();
            _ringFeed.Clear();
            return StartCaptureLocked(notifyOnError: false);
        }
    }

    private void StartCaptureInternal(bool notifyOnError)
    {
        lock (_captureLock)
        {
            StartCaptureLocked(notifyOnError);
        }
    }

    private bool StartCaptureLocked(bool notifyOnError)
    {
        try
        {
            _enumerator ??= new MMDeviceEnumerator();
            var device = _enumerator.GetDevice(_captureDeviceId);
            if (device.State != DeviceState.Active)
            {
                device.Dispose();
                if (notifyOnError)
                {
                    _onAudioAlert?.Invoke("Audio acquisizione camera non attivo (fallback su silenzio).");
                }

                return false;
            }

            var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 20);
            WaveFormat srcFormat = capture.WaveFormat;

            var incoming = new BufferedWaveProvider(srcFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(250),
                DiscardOnBufferOverflow = true,
                ReadFully = false
            };

            ISampleProvider pipeline = incoming.ToSampleProvider();

            if (pipeline.WaveFormat.Channels == 1)
            {
                pipeline = new MonoToStereoSampleProvider(pipeline);
            }
            else if (pipeline.WaveFormat.Channels > 2)
            {
                pipeline = new MultiChannelToStereoSampleProvider(pipeline);
            }

            if (pipeline.WaveFormat.SampleRate != TargetSampleRate)
            {
                pipeline = new WdlResamplingSampleProvider(pipeline, TargetSampleRate);
            }

            _mmDevice = device;
            _capture = capture;
            _incomingBuffer = incoming;
            _conversionPipeline = pipeline;

            capture.DataAvailable += OnDataAvailable;
            capture.RecordingStopped += OnRecordingStopped;
            capture.StartRecording();
            return true;
        }
        catch (Exception ex)
        {
            StopCaptureLocked();
            if (notifyOnError)
            {
                _onAudioAlert?.Invoke($"Impossibile aprire ingresso audio camera ({ex.Message}) — fallback su silenzio.");
            }

            return false;
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _disposed)
        {
            return;
        }

        lock (_captureLock)
        {
            if (_disposed || _incomingBuffer is null || _conversionPipeline is null)
            {
                return;
            }

            _incomingBuffer.AddSamples(e.Buffer, 0, e.BytesRecorded);

            // Evita deriva di latenza su sessioni lunghe tra cristalli USB/HDMI e scheda PA
            bool dropOldestDrift = _ringFeed.HasAnyActiveBus && _ringFeed.MaxActiveBufferedSeconds > LiveMaxLatencySeconds;

            while (true)
            {
                int read = _conversionPipeline.Read(_resampleScratch, 0, _resampleScratch.Length);
                if (read <= 0)
                {
                    break;
                }

                if (!dropOldestDrift)
                {
                    _ringFeed.WriteSamples(_resampleScratch.AsSpan(0, read), endPtsSeconds: -1.0);
                }
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool hadException = e.Exception is not null;

        lock (_captureLock)
        {
            if (_disposed)
            {
                return;
            }

            if (ReferenceEquals(sender, _capture))
            {
                StopCaptureLocked();
            }

            _ringFeed.Clear();
        }

        if (hadException)
        {
            _onAudioAlert?.Invoke("Ingresso audio camera scollegato — passaggio pulito a silenzio.");
        }
    }

    private void StopCaptureLocked()
    {
        if (_capture is not null)
        {
            var cap = _capture;
            _capture = null;
            cap.DataAvailable -= OnDataAvailable;
            cap.RecordingStopped -= OnRecordingStopped;

            try
            {
                cap.StopRecording();
            }
            catch
            {
                // Ignora eccezioni di stop su dispositivo già scollegato
            }

            try
            {
                cap.Dispose();
            }
            catch
            {
                // Ignora eccezioni di rilascio su handle invalidati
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

        _incomingBuffer = null;
        _conversionPipeline = null;
    }

    public void Dispose()
    {
        lock (_captureLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _ringFeed.SetPlaying(false);
            StopCaptureLocked();
            _ringFeed.Clear();

            _enumerator?.Dispose();
            _enumerator = null;
        }
    }

    /// <summary>
    /// Riduce ingressi multicanale (>2 ch) a stereo prendendo i primi due canali (L/R) senza allocazioni a regime.
    /// </summary>
    private sealed class MultiChannelToStereoSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        private readonly int _srcChannels;
        private float[] _temp = new float[4096];

        public MultiChannelToStereoSampleProvider(ISampleProvider source)
        {
            _source = source;
            _srcChannels = source.WaveFormat.Channels;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
        }

        public WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int framesRequested = count / 2;
            int srcSamplesNeeded = framesRequested * _srcChannels;
            if (srcSamplesNeeded <= 0)
            {
                return 0;
            }

            if (_temp.Length < srcSamplesNeeded)
            {
                _temp = new float[srcSamplesNeeded];
            }

            int srcRead = _source.Read(_temp, 0, srcSamplesNeeded);
            int framesRead = srcRead / _srcChannels;
            for (int i = 0; i < framesRead; i++)
            {
                int srcIdx = i * _srcChannels;
                int dstIdx = offset + i * 2;
                buffer[dstIdx] = _temp[srcIdx];
                buffer[dstIdx + 1] = _temp[srcIdx + 1];
            }

            return framesRead * 2;
        }
    }
}
