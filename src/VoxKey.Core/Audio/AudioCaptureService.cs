using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoxKey.Core.Logging;

namespace VoxKey.Core.Audio;

/// <summary>
/// WASAPI capture, converted to the 16 kHz mono float32 Parakeet wants (spec §6.6).
///
/// Two things can want the microphone: a dictation (which accumulates samples) and the
/// Settings window's level meter (which does not). They share one capture stream, so holding
/// the hotkey while Settings is open costs no extra device-open latency. When neither wants it
/// the stream is closed, so Windows' "mic in use" indicator goes out.
///
/// Events are raised on NAudio's capture thread; UI callers must marshal.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    public const int TargetSampleRate = 16_000;

    private const int CaptureBufferMilliseconds = 50;

    private readonly IAppLog _log;
    private readonly Lock _gate = new();
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDeviceNotificationClient? _notifications;

    private WasapiRecorder? _recorder;
    private BufferedWaveProvider? _incoming;
    private ISampleProvider? _pipeline;
    private LevelMeter _meter = new(TargetSampleRate);
    private float[] _pump = new float[4096];
    private byte[] _silence = [];

    private List<float>? _recorded;
    private string? _activeDeviceId;
    private bool _monitoring;
    private bool _recording;
    private bool _disposed;

    public AudioCaptureService(IAppLog? log = null)
    {
        _log = log ?? NullLog.Instance;

        try
        {
            _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notifications.DeviceAdded += (_, _) => DevicesChanged?.Invoke();
            _notifications.DeviceRemoved += (_, e) => OnEndpointChanged(e.DeviceId, stillUsable: false);
            _notifications.DeviceStateChanged += (_, e) => OnEndpointChanged(e.DeviceId, e.NewState == DeviceState.Active);
            _notifications.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Flow == DataFlow.Capture)
                {
                    DevicesChanged?.Invoke();
                }
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            _log.Warn($"Could not subscribe to audio device changes: {ex.Message}");
        }
    }

    /// <summary>A capture device was added, removed, enabled or disabled.</summary>
    public event Action? DevicesChanged;

    /// <summary>Smoothed 0–1 microphone level, roughly every 20 ms while capturing.</summary>
    public event Action<double>? LevelChanged;

    /// <summary>The device in use went away. Any in-flight recording is already discarded.</summary>
    public event Action<string>? DeviceLost;

    public bool IsRecording
    {
        get
        {
            lock (_gate)
            {
                return _recording;
            }
        }
    }

    /// <summary>The endpoint ID currently open, or null for the system default.</summary>
    public string? ActiveDeviceId
    {
        get
        {
            lock (_gate)
            {
                return _activeDeviceId;
            }
        }
    }

    /// <summary>"System default" followed by every active capture endpoint (spec §3.6).</summary>
    public IReadOnlyList<AudioDeviceInfo> GetCaptureDevices()
    {
        var devices = new List<AudioDeviceInfo> { AudioDeviceInfo.SystemDefault };

        try
        {
            foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    devices.Add(new AudioDeviceInfo(device.ID, device.FriendlyName));
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException)
        {
            _log.Error("Could not enumerate capture devices.", ex);
        }

        return devices;
    }

    /// <summary>True when the saved device ID still exists and is active.</summary>
    public bool DeviceExists(string? deviceId) =>
        deviceId is null || GetCaptureDevices().Any(d => d.Id == deviceId);

    /// <summary>
    /// Keeps the mic open purely to drive a level meter, for as long as Settings is open.
    /// Reference-counted against recording, so stopping it never cuts a recording short.
    /// </summary>
    public void StartMonitoring(string? deviceId)
    {
        WasapiRecorder? replaced;
        lock (_gate)
        {
            _monitoring = true;
            replaced = DetachIfDifferentDevice(deviceId);
        }

        ShutDown(replaced);

        lock (_gate)
        {
            OpenIfClosed(deviceId);
        }
    }

    public void StopMonitoring()
    {
        WasapiRecorder? finished;
        lock (_gate)
        {
            _monitoring = false;
            finished = _recording ? null : DetachCapture();
        }

        ShutDown(finished);
    }

    /// <summary>
    /// Opens the device (if it isn't already) and starts accumulating samples. Called on hotkey
    /// key-down, before we know whether this will become a real recording (spec §6.1).
    /// </summary>
    public void StartRecording(string? deviceId)
    {
        WasapiRecorder? replaced;
        lock (_gate)
        {
            if (_recording)
            {
                return;
            }

            _recorded = new List<float>(TargetSampleRate * 8);
            _recording = true;
            replaced = DetachIfDifferentDevice(deviceId);
        }

        ShutDown(replaced);

        lock (_gate)
        {
            OpenIfClosed(deviceId);
        }
    }

    /// <summary>
    /// Throws away what has been buffered but keeps the microphone open. Used when a
    /// double-tap turns the second tap's throwaway capture into a hands-free recording, so
    /// there is no second device-open delay at the moment dictation really starts.
    /// </summary>
    public void RestartRecordingBuffer()
    {
        lock (_gate)
        {
            _recorded = new List<float>(TargetSampleRate * 8);
            _recording = true;
        }
    }

    /// <summary>Stops accumulating and hands back what was captured.</summary>
    public float[] StopRecordingAndTake()
    {
        float[] samples;
        WasapiRecorder? finished;

        lock (_gate)
        {
            samples = _recorded?.ToArray() ?? [];
            _recorded = null;
            _recording = false;
            finished = _monitoring ? null : DetachCapture();
        }

        ShutDown(finished);
        return samples;
    }

    /// <summary>Stops accumulating and throws the audio away (a tap, a shortcut or Esc).</summary>
    public void StopRecordingAndDiscard()
    {
        WasapiRecorder? finished;
        lock (_gate)
        {
            _recorded = null;
            _recording = false;
            finished = _monitoring ? null : DetachCapture();
        }

        ShutDown(finished);
    }

    /// <summary>Reopens the stream on a different endpoint, if anything still wants the mic.</summary>
    public void ChangeDevice(string? deviceId)
    {
        WasapiRecorder? replaced;
        bool reopen;

        lock (_gate)
        {
            if (_activeDeviceId == deviceId && _recorder is not null)
            {
                return;
            }

            reopen = _recorder is not null && (_monitoring || _recording);
            replaced = DetachCapture();
        }

        ShutDown(replaced);

        if (!reopen)
        {
            return;
        }

        lock (_gate)
        {
            OpenIfClosed(deviceId);
        }
    }

    public void Dispose()
    {
        WasapiRecorder? finished;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            finished = DetachCapture();
        }

        ShutDown(finished);

        _notifications?.Dispose();
        _enumerator.Dispose();
    }

    /// <summary>
    /// Opens the device if nothing is open. Must hold <see cref="_gate"/>. Callers detach and
    /// shut down any previous recorder first, with the lock released.
    /// </summary>
    private void OpenIfClosed(string? deviceId)
    {
        if (_recorder is not null)
        {
            return;
        }

        MMDevice? device = null;
        try
        {
            device = Resolve(deviceId);

            var recorder = new WasapiRecorderBuilder()
                .WithDevice(device)
                .WithSharedMode()
                .WithEventSync()
                .WithBufferLength(CaptureBufferMilliseconds)
                .WithMmcssThreadPriority("Audio")
                .Build();

            _incoming = new BufferedWaveProvider(recorder.WaveFormat, TimeSpan.FromSeconds(4))
            {
                DiscardOnBufferOverflow = true,

                // Without this, an empty buffer reads as silence forever and the pump never ends.
                ReadFully = false,
            };

            ISampleProvider source = new MonoDownmixSampleProvider(_incoming.ToSampleProvider());
            if (source.WaveFormat.SampleRate != TargetSampleRate)
            {
                source = new WdlResamplingSampleProvider(source, TargetSampleRate);
            }

            _pipeline = source;
            _meter = new LevelMeter(TargetSampleRate);

            recorder.DataAvailable += OnDataAvailable;
            recorder.RecordingStopped += OnRecordingStopped;

            _recorder = recorder;
            _activeDeviceId = deviceId;

            recorder.StartRecording();
            _log.Info($"Capture started on {(deviceId is null ? "system default" : "saved device")} " +
                      $"({recorder.WaveFormat.SampleRate} Hz, {recorder.WaveFormat.Channels} ch, " +
                      $"{recorder.LatencyMilliseconds} ms latency).");
        }
        catch (Exception ex) when (ex is COMException
                                       or InvalidOperationException
                                       or ArgumentException
                                       or NotSupportedException)
        {
            _log.Error("Could not open the microphone.", ex);
            var failed = DetachCapture();
            RaiseDeviceLost("Microphone unavailable");
            ShutDown(failed);
        }
        finally
        {
            device?.Dispose();
        }
    }

    private MMDevice Resolve(string? deviceId)
    {
        if (deviceId is not null)
        {
            try
            {
                return _enumerator.GetDevice(deviceId);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException)
            {
                _log.Warn("The saved microphone is gone; falling back to the system default.");
            }
        }

        return _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        lock (_gate)
        {
            if (_incoming is null || _pipeline is null || buffer.Length == 0)
            {
                return;
            }

            if ((flags & AudioClientBufferFlags.Silent) != 0)
            {
                // WASAPI says "treat this as silence"; the buffer's contents are undefined.
                if (_silence.Length < buffer.Length)
                {
                    _silence = new byte[buffer.Length];
                }

                _incoming.AddSamples(_silence.AsSpan(0, buffer.Length));
            }
            else
            {
                _incoming.AddSamples(buffer);
            }

            var levelChanged = false;
            while (true)
            {
                var read = _pipeline.Read(_pump);
                if (read == 0)
                {
                    break;
                }

                var span = _pump.AsSpan(0, read);
                if (_recorded is not null)
                {
                    _recorded.AddRange(span);
                }

                levelChanged |= _meter.Add(span);
            }

            if (levelChanged)
            {
                LevelChanged?.Invoke(_meter.Level);
            }
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is null)
        {
            return;
        }

        _log.Error("Capture stopped unexpectedly.", e.Exception);

        WasapiRecorder? finished;
        lock (_gate)
        {
            finished = DetachCapture();
            RaiseDeviceLost("Microphone disconnected");
        }

        ShutDown(finished);
    }

    /// <summary>
    /// Unhooks the recorder and clears the capture state. Must hold <see cref="_gate"/>.
    /// Deliberately does not stop it: see <see cref="ShutDown"/>.
    /// </summary>
    private WasapiRecorder? DetachCapture()
    {
        var recorder = _recorder;
        _recorder = null;
        _pipeline = null;
        _incoming = null;
        _activeDeviceId = null;
        _meter.Reset();

        if (recorder is not null)
        {
            recorder.DataAvailable -= OnDataAvailable;
            recorder.RecordingStopped -= OnRecordingStopped;
        }

        return recorder;
    }

    /// <summary>Detaches only when a different endpoint is wanted. Must hold <see cref="_gate"/>.</summary>
    private WasapiRecorder? DetachIfDifferentDevice(string? deviceId) =>
        _recorder is not null && _activeDeviceId != deviceId ? DetachCapture() : null;

    /// <summary>
    /// Stops and disposes a detached recorder, with <see cref="_gate"/> RELEASED. NAudio may
    /// wait for the capture thread to finish its current callback, and that callback wants the
    /// lock — holding it here is a deadlock on every stop.
    /// </summary>
    private void ShutDown(WasapiRecorder? recorder)
    {
        if (recorder is null)
        {
            return;
        }

        try
        {
            recorder.StopRecording();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            _log.Warn($"Microphone did not stop cleanly: {ex.Message}");
        }

        recorder.Dispose();
        LevelChanged?.Invoke(0);
    }

    private void RaiseDeviceLost(string reason)
    {
        var wasRecording = _recording;
        _recorded = null;
        _recording = false;

        if (wasRecording || _monitoring)
        {
            DeviceLost?.Invoke(reason);
        }
    }

    private void OnEndpointChanged(string deviceId, bool stillUsable)
    {
        DevicesChanged?.Invoke();

        WasapiRecorder? finished;
        lock (_gate)
        {
            if (stillUsable || _recorder is null || _activeDeviceId != deviceId)
            {
                return;
            }

            _log.Warn("The microphone in use was removed or disabled.");
            finished = DetachCapture();
            RaiseDeviceLost("Microphone disconnected");
        }

        ShutDown(finished);
    }
}
