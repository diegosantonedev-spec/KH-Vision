using System.Diagnostics;
using KHvision.Core.Enums;
using KHvision.Core.Interfaces;
using KHvision.Core.Models;
using KHvision.Engine.Captions;
using KHvision.Engine.Video;
using NAudio.CoreAudioApi;

namespace KHvision.Engine.Audio;

/// <summary>
/// Motore audio broadcast reale basato su NAudio WASAPI Shared (32-bit IEEE Float, 48.000 Hz, Stereo).
/// Gestisce bus indipendenti PGM Master (con Safety Limiter -1.0 dBFS) e PVW Cue (default Off),
/// tono di calibrazione 1 kHz a -20 dBFS su TEST BARS e metering reale dBFS a zero allocazioni.
/// </summary>
public sealed class WasapiAudioEngine : IAudioEngine, ICaptionAudioTapSource
{
    private const int IdlePumpFrames = 960; // 20ms a 48kHz

    private readonly IAppLogger _logger;
    private readonly object _stateLock = new();
    private readonly object _bgmLock = new();
    private readonly Dictionary<string, double> _sourceInputGainsDb = new(StringComparer.Ordinal);
    private readonly List<FFmpegAudioOnlySource> _bgmTracks = [];
    private readonly SemaphoreSlim _masterSwitchGate = new(1, 1);
    private readonly SemaphoreSlim _cueSwitchGate = new(1, 1);
    private long _masterSwitchSeq;
    private long _cueSwitchSeq;

    private readonly AudioBusMeter _previewMeter = new();
    private readonly AudioBusMeter _programMeter = new();
    private readonly MasterSafetyLimiter _masterLimiter = new();

    private readonly BroadcastBusSampleProvider _previewBusProvider;
    private readonly BroadcastBusSampleProvider _programBusProvider;

    private readonly WasapiOutputChannel _masterOutput;
    private readonly WasapiOutputChannel _cueOutput;

    private readonly float[] _idlePvwScratch = new float[IdlePumpFrames * 2];
    private readonly float[] _idlePgmScratch = new float[IdlePumpFrames * 2];

    private List<AudioDeviceInfo> _cachedDevices = [];
    private List<AudioCaptureDeviceInfo> _cachedCaptureDevices = [AudioCaptureDeviceInfo.None];

    private AudioChannelState _previewChannel = new()
    {
        Bus = AudioBusType.Preview,
        Volume = 0.75,
        IsMuted = false,
        AudioFollowsVideo = true
    };

    private AudioChannelState _programChannel = new()
    {
        Bus = AudioBusType.Program,
        Volume = 0.75,
        IsMuted = false,
        AudioFollowsVideo = true
    };

    private bool _isTestToneEnabled; // Tassativamente false all'avvio per sicurezza operatore
    private bool _bgmFollowsFtb = true; // Default ON: FTB sfuma anche la musica di sottofondo
    private Thread? _idleMeterPumpThread;
    private volatile bool _running;
    private bool _disposed;

    public WasapiAudioEngine(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;

        // Feed indipendenti per PVW e PGM così le fasi del generatore sinusoidale restano continue su entrambi i bus
        var pvwFeeds = CreateSystemFeeds();
        var pgmFeeds = CreateSystemFeeds();

        _previewBusProvider = new BroadcastBusSampleProvider(
            AudioBusType.Preview,
            pvwFeeds,
            safetyLimiter: null,
            _previewMeter);

        _programBusProvider = new BroadcastBusSampleProvider(
            AudioBusType.Program,
            pgmFeeds,
            safetyLimiter: _masterLimiter,
            _programMeter);

        _masterOutput = new WasapiOutputChannel("PGM Master", _programBusProvider);
        _cueOutput = new WasapiOutputChannel("PVW Cue", _previewBusProvider);

        _masterOutput.DeviceFaulted += msg =>
        {
            _logger.Warn("WASAPI", msg);
            AudioAlert?.Invoke(msg);
        };
        _cueOutput.DeviceFaulted += msg =>
        {
            _logger.Warn("WASAPI", msg);
            AudioAlert?.Invoke(msg);
        };

        RefreshDevices();
    }

    public event Action<string>? AudioAlert;

    public AudioMeterLevels PreviewLevels => _previewMeter.Snapshot;
    public AudioMeterLevels ProgramLevels => _programMeter.Snapshot;

    public AudioDeviceInfo? ActiveMasterDevice =>
        _masterOutput.ActiveDevice.IsDisabled ? null : _masterOutput.ActiveDevice;

    public AudioDeviceInfo ActiveCueDevice => _cueOutput.ActiveDevice;

    public bool IsTestToneEnabled
    {
        get
        {
            lock (_stateLock) return _isTestToneEnabled;
        }
        set
        {
            lock (_stateLock)
            {
                _isTestToneEnabled = value;
            }

            _previewBusProvider.SetTestToneEnabled(value);
            _programBusProvider.SetTestToneEnabled(value);
        }
    }

    public double LimiterCeilingDb => _masterLimiter.CeilingDb;

    public int ProgramSampleRate => BroadcastBusSampleProvider.EngineSampleRate;
    public int ProgramChannels => BroadcastBusSampleProvider.EngineChannels;

    /// <summary>
    /// Collega o scollega un tap lock-free sul bus PGM subito prima della somma del bus BGM.
    /// Zero allocazioni e zero lock nel callback WASAPI.
    /// </summary>
    public void AttachCaptionAudioTap(SpscAudioRingBuffer? ringBuffer)
    {
        _programBusProvider.AttachCaptionAudioTap(ringBuffer);
    }

    public void SetLimiterCeilingDb(double ceilingDb)
    {
        _masterLimiter.SetCeilingDb(ceilingDb);
        _logger.Info("WASAPI", $"Master Safety Limiter aggiornato a {_masterLimiter.CeilingDb:0.0} dBFS");
    }

    public AudioEngineTelemetry Telemetry
    {
        get
        {
            var master = _masterOutput.ActiveDevice;
            var cue = _cueOutput.ActiveDevice;
            return new AudioEngineTelemetry(
                MasterDeviceName: master.Name,
                CueDeviceName: cue.Name,
                SampleRate: master.IsDisabled ? BroadcastBusSampleProvider.EngineSampleRate : master.SampleRate,
                IsMasterActive: _masterOutput.IsActive,
                IsCueActive: _cueOutput.IsActive,
                IsLimiting: _masterLimiter.IsLimiting);
        }
    }

    public IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        lock (_stateLock)
        {
            return _cachedDevices.ToList();
        }
    }

    public IReadOnlyList<AudioCaptureDeviceInfo> GetCachedCaptureDevices()
    {
        lock (_stateLock)
        {
            return _cachedCaptureDevices.ToList();
        }
    }

    public Task<IReadOnlyList<AudioDeviceInfo>> RefreshDevicesAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return Task.FromResult<IReadOnlyList<AudioDeviceInfo>>([]);
        }

        return Task.Run<IReadOnlyList<AudioDeviceInfo>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            return RefreshDevices();
        }, ct);
    }

    public Task<IReadOnlyList<AudioCaptureDeviceInfo>> GetCaptureDevicesAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return Task.FromResult<IReadOnlyList<AudioCaptureDeviceInfo>>([AudioCaptureDeviceInfo.None]);
        }

        return Task.Run<IReadOnlyList<AudioCaptureDeviceInfo>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            return GetCaptureDevices();
        }, ct);
    }

    public IReadOnlyList<AudioDeviceInfo> RefreshDevices()
    {
        var list = new List<AudioDeviceInfo>();

        try
        {
            // Istanzia MMDeviceEnumerator sul thread corrente (MTA quando chiamato via Task.Run)
            // per evitare marshaling COM verso il thread UI STA.
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def.ID;
            }
            catch
            {
                // Sistema senza dispositivo audio predefinito
            }

            var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var endpoint in endpoints)
            {
                using (endpoint)
                {
                    int sampleRate = BroadcastBusSampleProvider.EngineSampleRate;
                    int channels = BroadcastBusSampleProvider.EngineChannels;

                    try
                    {
                        var mix = endpoint.AudioClient.MixFormat;
                        sampleRate = mix.SampleRate;
                        channels = mix.Channels;
                    }
                    catch
                    {
                        // Usa fallback 48kHz stereo se il mix format non è leggibile
                    }

                    list.Add(new AudioDeviceInfo
                    {
                        Id = endpoint.ID,
                        Name = endpoint.FriendlyName,
                        IsDefault = string.Equals(endpoint.ID, defaultId, StringComparison.OrdinalIgnoreCase),
                        SampleRate = sampleRate,
                        Channels = channels
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("WASAPI", "Errore enumerazione dispositivi di uscita WASAPI", ex);
            AudioAlert?.Invoke($"Audio: errore enumerazione dispositivi WASAPI ({ex.Message})");
        }

        // Ordina mettendo prima il dispositivo predefinito Windows
        list.Sort((a, b) =>
        {
            if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
            return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
        });

        lock (_stateLock)
        {
            _cachedDevices = list;
        }

        return list;
    }

    public IReadOnlyList<AudioCaptureDeviceInfo> GetCaptureDevices()
    {
        var results = new List<AudioCaptureDeviceInfo>
        {
            AudioCaptureDeviceInfo.None
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                defaultId = def.ID;
            }
            catch
            {
                // Sistema senza microfono predefinito
            }

            var captured = new List<(AudioCaptureDeviceInfo Info, bool IsDefault)>();
            var endpoints = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active);
            foreach (var endpoint in endpoints)
            {
                using (endpoint)
                {
                    bool isDefault = string.Equals(endpoint.ID, defaultId, StringComparison.OrdinalIgnoreCase);
                    captured.Add((
                        new AudioCaptureDeviceInfo(endpoint.ID, endpoint.FriendlyName, IsNone: false),
                        isDefault));
                }
            }

            captured.Sort((a, b) =>
            {
                if (a.IsDefault != b.IsDefault) return a.IsDefault ? -1 : 1;
                return string.Compare(a.Info.Name, b.Info.Name, StringComparison.CurrentCultureIgnoreCase);
            });

            foreach (var item in captured)
            {
                results.Add(item.Info);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("WASAPI", "Errore enumerazione dispositivi di ingresso WASAPI", ex);
            AudioAlert?.Invoke($"Audio: errore enumerazione ingressi WASAPI ({ex.Message})");
        }

        lock (_stateLock)
        {
            _cachedCaptureDevices = results;
        }

        return results;
    }

    public async Task<bool> SetMasterOutputDeviceAsync(string? deviceId, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        long mySeq = Interlocked.Increment(ref _masterSwitchSeq);
        return await Task.Run(async () =>
        {
            await _masterSwitchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed || mySeq != Volatile.Read(ref _masterSwitchSeq))
                {
                    return false;
                }

                return SetMasterOutputDevice(deviceId);
            }
            finally
            {
                _masterSwitchGate.Release();
            }
        }, ct).ConfigureAwait(false);
    }

    public async Task<bool> SetCueOutputDeviceAsync(string? deviceId, CancellationToken ct = default)
    {
        if (_disposed)
        {
            return false;
        }

        long mySeq = Interlocked.Increment(ref _cueSwitchSeq);
        return await Task.Run(async () =>
        {
            await _cueSwitchGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_disposed || mySeq != Volatile.Read(ref _cueSwitchSeq))
                {
                    return false;
                }

                return SetCueOutputDevice(deviceId);
            }
            finally
            {
                _cueSwitchGate.Release();
            }
        }, ct).ConfigureAwait(false);
    }

    public bool SetMasterOutputDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId == AudioDeviceInfo.DisabledDeviceId)
        {
            _masterOutput.Close();
            return true;
        }

        var target = FindDeviceById(deviceId);
        if (target is null)
        {
            RefreshDevices();
            target = FindDeviceById(deviceId);
        }

        if (target is null)
        {
            _masterOutput.Close();
            AudioAlert?.Invoke("PGM Master: dispositivo audio selezionato non più disponibile");
            return false;
        }

        using var enumerator = new MMDeviceEnumerator();
        if (!_masterOutput.Open(enumerator, target, out string? error))
        {
            if (!string.IsNullOrEmpty(error))
            {
                _logger.Warn("WASAPI", error);
                AudioAlert?.Invoke(error);
            }

            return false;
        }

        _logger.Info("WASAPI", $"PGM Master attivo su '{target.Name}' ({target.SampleRate}Hz)");
        return true;
    }

    public bool SetCueOutputDevice(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId == AudioDeviceInfo.DisabledDeviceId)
        {
            _cueOutput.Close();
            return true;
        }

        var target = FindDeviceById(deviceId);
        if (target is null)
        {
            RefreshDevices();
            target = FindDeviceById(deviceId);
        }

        if (target is null)
        {
            _cueOutput.Close();
            AudioAlert?.Invoke("PVW Cue: dispositivo audio selezionato non più disponibile");
            return false;
        }

        using var enumerator = new MMDeviceEnumerator();
        if (!_cueOutput.Open(enumerator, target, out string? error))
        {
            if (!string.IsNullOrEmpty(error))
            {
                _logger.Warn("WASAPI", error);
                AudioAlert?.Invoke(error);
            }

            return false;
        }

        _logger.Info("WASAPI", $"PVW Cue attivo su '{target.Name}' ({target.SampleRate}Hz)");
        return true;
    }

    public AudioChannelState GetChannelState(AudioBusType bus)
    {
        lock (_stateLock)
        {
            return bus == AudioBusType.Preview ? _previewChannel : _programChannel;
        }
    }

    public void SetVolume(AudioBusType bus, double volume)
    {
        double clamped = Math.Clamp(volume, 0.0, 1.0);
        AudioChannelState updated;
        lock (_stateLock)
        {
            if (bus == AudioBusType.Preview)
            {
                _previewChannel = _previewChannel with { Volume = clamped };
                updated = _previewChannel;
            }
            else
            {
                _programChannel = _programChannel with { Volume = clamped };
                updated = _programChannel;
            }
        }

        ApplyChannelControls(updated);
    }

    public void SetMute(AudioBusType bus, bool isMuted)
    {
        AudioChannelState updated;
        lock (_stateLock)
        {
            if (bus == AudioBusType.Preview)
            {
                _previewChannel = _previewChannel with { IsMuted = isMuted };
                updated = _previewChannel;
            }
            else
            {
                _programChannel = _programChannel with { IsMuted = isMuted };
                updated = _programChannel;
            }
        }

        ApplyChannelControls(updated);
    }

    public void SetAudioFollowsVideo(AudioBusType bus, bool enabled)
    {
        AudioChannelState updated;
        lock (_stateLock)
        {
            if (bus == AudioBusType.Preview)
            {
                _previewChannel = _previewChannel with { AudioFollowsVideo = enabled };
                updated = _previewChannel;
            }
            else
            {
                _programChannel = _programChannel with { AudioFollowsVideo = enabled };
                updated = _programChannel;
            }
        }

        ApplyChannelControls(updated);
    }

    public double NormalizedToGainDb(double normalized) =>
        AudioGainCurve.NormalizedToGainDb(normalized);

    public void RegisterSourceFeed(string sourceId, IAudioSourceFeed feed)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        if (feed is IDualBusAudioSourceFeed dual)
        {
            _programBusProvider.RegisterFeed(sourceId, dual.ProgramFeed);
            _previewBusProvider.RegisterFeed(sourceId, dual.PreviewFeed);
        }
        else
        {
            _programBusProvider.RegisterFeed(sourceId, feed);
            _previewBusProvider.RegisterFeed(sourceId, feed);
        }
    }

    public void UnregisterSourceFeed(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        lock (_stateLock)
        {
            _sourceInputGainsDb.Remove(sourceId);
        }

        _programBusProvider.UnregisterFeed(sourceId);
        _previewBusProvider.UnregisterFeed(sourceId);
    }

    public void SetSourceInputGainDb(string sourceId, double gainDb)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return;
        }

        double clamped = Math.Clamp(gainDb, -24.0, 12.0);
        lock (_stateLock)
        {
            _sourceInputGainsDb[sourceId] = clamped;
        }

        _programBusProvider.SetSourceInputGainDb(sourceId, clamped);
        _previewBusProvider.SetSourceInputGainDb(sourceId, clamped);
    }

    public double GetSourceInputGainDb(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return 0.0;
        }

        lock (_stateLock)
        {
            return _sourceInputGainsDb.TryGetValue(sourceId, out double db) ? db : 0.0;
        }
    }

    // =========================================================================
    // BUS DEDICATO BGM / AUDIO PLAYER (MP3 / WAV / AAC / FLAC)
    // =========================================================================

    public bool BgmFollowsFtb
    {
        get { lock (_stateLock) return _bgmFollowsFtb; }
        set
        {
            lock (_stateLock)
            {
                _bgmFollowsFtb = value;
            }

            _programBusProvider.SetBgmFollowsFtb(value);
        }
    }

    public bool AddBgmTrack(
        string filePath,
        out BgmTrackInfo? track,
        out string? errorMessage,
        string? customName = null,
        string? preferredId = null,
        double volumeDb = 0.0,
        bool loop = false)
    {
        track = null;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            errorMessage = "File audio non trovato.";
            return false;
        }

        string trackId;
        lock (_bgmLock)
        {
            trackId = !string.IsNullOrWhiteSpace(preferredId) && _bgmTracks.All(t => !string.Equals(t.TrackId, preferredId, StringComparison.Ordinal))
                ? preferredId.Trim()
                : $"bgm-{Guid.NewGuid():N}"[..12];
        }

        string displayName = string.IsNullOrWhiteSpace(customName)
            ? Path.GetFileNameWithoutExtension(filePath)
            : customName.Trim();

        FFmpegAudioOnlySource? src = null;
        try
        {
            src = new FFmpegAudioOnlySource(
                trackId,
                displayName,
                filePath,
                initialVolumeDb: volumeDb,
                initialLoop: loop,
                onError: (_, msg) =>
                {
                    _logger.Warn("BGM", msg);
                    AudioAlert?.Invoke(msg);
                });

            FFmpegAudioOnlySource[] snapshot;
            lock (_bgmLock)
            {
                if (_disposed)
                {
                    src.Dispose();
                    errorMessage = "Motore audio già chiuso.";
                    return false;
                }

                _bgmTracks.Add(src);
                snapshot = _bgmTracks.ToArray();
            }

            PublishBgmSnapshot(snapshot);
            track = src.ToTrackInfo();
            _logger.Info("BGM", $"Traccia audio caricata [{trackId}]: '{displayName}' ({track.Duration:mm\\:ss})");
            return true;
        }
        catch (Exception ex)
        {
            src?.Dispose();
            errorMessage = ex.Message;
            _logger.Error("BGM", $"Errore apertura traccia audio '{filePath}'", ex);
            return false;
        }
    }

    public bool RemoveBgmTrack(string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return false;
        }

        FFmpegAudioOnlySource? removed = null;
        FFmpegAudioOnlySource[] snapshot;

        lock (_bgmLock)
        {
            int idx = _bgmTracks.FindIndex(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
            if (idx < 0)
            {
                return false;
            }

            removed = _bgmTracks[idx];
            _bgmTracks.RemoveAt(idx);
            snapshot = _bgmTracks.ToArray();
        }

        PublishBgmSnapshot(snapshot);
        WaitBgmAudioBarriers();
        removed.Dispose();
        _logger.Info("BGM", $"Traccia audio rimossa [{trackId}]: '{removed.Name}'");
        return true;
    }

    public void ClearBgmTracks()
    {
        List<FFmpegAudioOnlySource> toDispose;
        lock (_bgmLock)
        {
            if (_bgmTracks.Count == 0)
            {
                return;
            }

            toDispose = [.. _bgmTracks];
            _bgmTracks.Clear();
        }

        PublishBgmSnapshot([]);
        WaitBgmAudioBarriers();

        foreach (var track in toDispose)
        {
            track.Dispose();
        }

        _logger.Info("BGM", $"Tutte le tracce BGM rimosse ({toDispose.Count})");
    }

    public IReadOnlyList<BgmTrackInfo> GetBgmTracks()
    {
        lock (_bgmLock)
        {
            return _bgmTracks.Select(t => t.ToTrackInfo()).ToList();
        }
    }

    public BgmTrackTransportState? GetBgmTrackState(string trackId)
    {
        var track = FindBgmTrack(trackId);
        return track?.GetTransportState();
    }

    public void BgmPlay(string trackId) => FindBgmTrack(trackId)?.Play();
    public void BgmPause(string trackId) => FindBgmTrack(trackId)?.Pause();
    public void BgmStop(string trackId) => FindBgmTrack(trackId)?.Stop();
    public void BgmSeek(string trackId, TimeSpan position) => FindBgmTrack(trackId)?.Seek(position);
    public void BgmFadeIn(string trackId, int durationMs = 1500) => FindBgmTrack(trackId)?.FadeIn(durationMs);
    public void BgmFadeOut(string trackId, int durationMs = 1500) => FindBgmTrack(trackId)?.FadeOut(durationMs);

    public void BgmSetLoop(string trackId, bool loop)
    {
        var track = FindBgmTrack(trackId);
        if (track is not null)
        {
            track.Loop = loop;
        }
    }

    public void BgmSetVolumeDb(string trackId, double volumeDb)
    {
        var track = FindBgmTrack(trackId);
        if (track is not null)
        {
            track.VolumeDb = volumeDb;
        }
    }

    public void BgmSetCue(string trackId, bool enabled)
    {
        var track = FindBgmTrack(trackId);
        if (track is not null)
        {
            track.IsCueEnabled = enabled;
        }
    }

    private FFmpegAudioOnlySource? FindBgmTrack(string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId))
        {
            return null;
        }

        lock (_bgmLock)
        {
            return _bgmTracks.FirstOrDefault(t => string.Equals(t.TrackId, trackId, StringComparison.Ordinal));
        }
    }

    private void PublishBgmSnapshot(FFmpegAudioOnlySource[] snapshot)
    {
        _programBusProvider.SetBgmTracksSnapshot(snapshot);
        _previewBusProvider.SetBgmTracksSnapshot(snapshot);
    }

    private void WaitBgmAudioBarriers()
    {
        _programBusProvider.WaitAudioCallbackBarrier();
        _previewBusProvider.WaitAudioCallbackBarrier();
    }

    public void UpdateSwitcherState(in AudioSwitcherSyncState state)
    {
        AudioSwitcherSyncState normalized;
        if (!state.IsTransitioning ||
            string.IsNullOrEmpty(state.OutgoingProgramSourceId) ||
            string.Equals(state.OutgoingProgramSourceId, state.ProgramSourceId, StringComparison.Ordinal))
        {
            normalized = state with
            {
                OutgoingProgramSourceId = null,
                TransitionProgress = 1.0,
                IsTransitioning = false
            };
        }
        else
        {
            normalized = state with
            {
                TransitionProgress = Math.Clamp(state.TransitionProgress, 0.0, 1.0)
            };
        }

        _previewBusProvider.UpdateSwitcherState(in normalized);
        _programBusProvider.UpdateSwitcherState(in normalized);
    }

    public void Start()
    {
        if (_disposed || _running)
        {
            return;
        }

        _running = true;

        // Apre automaticamente il dispositivo predefinito Windows per PGM Master (Cue resta Off di default)
        var devices = GetOutputDevices();
        var defaultDevice = devices.FirstOrDefault(d => d.IsDefault) ?? devices.FirstOrDefault();
        if (defaultDevice is not null)
        {
            SetMasterOutputDevice(defaultDevice.Id);
        }

        // Thread leggero per alimentare i VU meter reali quando un bus (es. Cue = Off) non ha una scheda aperta
        _idleMeterPumpThread = new Thread(IdleMeterPumpLoop)
        {
            Name = "KHvision.Audio.MeterPump",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _idleMeterPumpThread.Start();
    }

    public void Stop()
    {
        if (!_running)
        {
            return;
        }

        _running = false;
        if (_idleMeterPumpThread is not null && _idleMeterPumpThread.IsAlive)
        {
            _idleMeterPumpThread.Join(500);
        }

        _idleMeterPumpThread = null;
        _cueOutput.Close();
        _masterOutput.Close();
        _previewMeter.Reset();
        _programMeter.Reset();
        _masterLimiter.Reset();
    }

    private void IdleMeterPumpLoop()
    {
        // Pacing preciso su Stopwatch a 20.0ms esatti (960 frame @ 48kHz = 1.000x real-time)
        // così quando CUE OUT = Off il bus PVW drena alla velocità esatta 48kHz senza drift.
        double freq = Stopwatch.Frequency;
        long stepTicks = (long)(0.020 * freq);
        long nextTick = Stopwatch.GetTimestamp();

        while (_running)
        {
            if (!_cueOutput.IsActive)
            {
                _previewBusProvider.Read(_idlePvwScratch, 0, _idlePvwScratch.Length);
            }

            if (!_masterOutput.IsActive)
            {
                _programBusProvider.Read(_idlePgmScratch, 0, _idlePgmScratch.Length);
            }

            nextTick += stepTicks;
            long now = Stopwatch.GetTimestamp();
            if (nextTick < now - stepTicks * 4)
            {
                nextTick = now;
            }

            while (_running)
            {
                now = Stopwatch.GetTimestamp();
                double remainingMs = ((nextTick - now) / freq) * 1000.0;
                if (remainingMs <= 0.5)
                {
                    break;
                }

                Thread.Sleep(remainingMs > 4.0 ? 2 : 1);
            }
        }
    }

    private void ApplyChannelControls(AudioChannelState state)
    {
        if (state.Bus == AudioBusType.Preview)
        {
            _previewBusProvider.UpdateBusControls(state.Volume, state.IsMuted, state.AudioFollowsVideo);
        }
        else
        {
            _programBusProvider.UpdateBusControls(state.Volume, state.IsMuted, state.AudioFollowsVideo);
        }
    }

    private AudioDeviceInfo? FindDeviceById(string deviceId)
    {
        lock (_stateLock)
        {
            return _cachedDevices.FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static Dictionary<string, IAudioSourceFeed> CreateSystemFeeds() => new(StringComparer.Ordinal)
    {
        [SystemSourceProvider.SafeSlateId] = new SilenceSourceFeed(SystemSourceProvider.SafeSlateId),
        [SystemSourceProvider.TestBarsId] = new SineTestToneSourceFeed(SystemSourceProvider.TestBarsId)
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _programBusProvider.AttachCaptionAudioTap(null);
        Stop();
        ClearBgmTracks();
        _cueOutput.Dispose();
        _masterOutput.Dispose();
        _masterSwitchGate.Dispose();
        _cueSwitchGate.Dispose();
    }
}
