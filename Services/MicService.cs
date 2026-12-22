using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SoundDock.Services;

/// <summary>Микрофон: mute, уровень (чувствительность), индикатор входящего звука в реальном времени.</summary>
public sealed class MicService : IDisposable, IMMNotificationClient
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _device;
    private AudioEndpointVolume? _endpointVolume;
    private WasapiCapture? _capture;
    private readonly object _levelLock = new();
    private float _level; // 0..1, обновляется из аудио-потока

    public event Action? StateChanged;
    public event Action<string>? DeviceListChanged;

    public bool IsMuted => _endpointVolume?.Mute ?? true;
    public float Level => _level; // пиковый уровень 0..1
    public float Sensitivity => _endpointVolume?.MasterVolumeLevelScalar ?? 1f;
    public string DeviceName => _device?.FriendlyName ?? "Микрофон не найден";

    public MicService(string? preferredId)
    {
        _enumerator.RegisterEndpointNotificationCallback(this);
        SelectDevice(preferredId);
        StartCapture();
    }

    public void SelectDevice(string? preferredId)
    {
        StopCapture();
        _endpointVolume?.Dispose();
        _endpointVolume = null;
        _device = null;

        var all = _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).ToList();
        var target = (preferredId != null ? all.FirstOrDefault(d => d.ID == preferredId) : null)
                     ?? all.FirstOrDefault(d => d.State == DeviceState.Active)
                     ?? all.FirstOrDefault();

        if (target != null)
        {
            _device = target;
            _endpointVolume = _device.AudioEndpointVolume;
        }
        StateChanged?.Invoke();
    }

    public void ToggleMute()
    {
        if (_endpointVolume == null) return;
        _endpointVolume.Mute = !_endpointVolume.Mute;
        StateChanged?.Invoke();
    }

    public void SetSensitivity(float level01)
    {
        if (_endpointVolume != null) _endpointVolume.MasterVolumeLevelScalar = Math.Clamp(level01, 0f, 1f);
        StateChanged?.Invoke();
    }

    public List<AudioDeviceItem> GetDevices() =>
        _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(d => new AudioDeviceItem { Id = d.ID, Name = d.FriendlyName, IsDefault = _device?.ID == d.ID, Flow = d.DataFlow })
            .ToList();

    private void StartCapture()
    {
        if (_device == null) return;
        try
        {
            _capture = new WasapiCapture(_device, useEventSync: true);
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, _) => { /* можно перезапустить при смене устройства */ };
            _capture.StartRecording();
        }
        catch
        {
            _capture = null;
        }
    }

    private void StopCapture()
    {
        if (_capture == null) return;
        try { _capture.DataAvailable -= OnData; _capture.StopRecording(); _capture.Dispose(); } catch { }
        _capture = null;
        lock (_levelLock) _level = 0;
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        // Пиковый уровень с учётом фактического формата WASAPI (float32 в share mode или PCM 16-bit)
        float peak = 0;
        var bytes = e.Buffer;
        int len = Math.Min(bytes.Length, e.BytesRecorded);
        var fmt = _capture?.WaveFormat;

        if (fmt != null && fmt.Encoding == WaveFormatEncoding.IeeeFloat && fmt.BitsPerSample == 32)
        {
            for (int i = 0; i + 3 < len; i += 4)
            {
                float v = Math.Abs(BitConverter.ToSingle(bytes, i));
                if (v > peak) peak = v;
            }
        }
        else if (len >= 2)
        {
            for (int i = 0; i + 1 < len; i += 2)
            {
                short s = (short)(bytes[i] | (bytes[i + 1] << 8));
                float v = Math.Abs(s / 32768f);
                if (v > peak) peak = v;
            }
        }
        lock (_levelLock) _level = Math.Min(peak, 1f);
    }

    public void Refresh(string? preferredId) { SelectDevice(preferredId); StartCapture(); }

    // --- IMMNotificationClient ---
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId)
    {
        if (flow == DataFlow.Capture) { SelectDevice(deviceId); StartCapture(); }
    }
    public void OnDeviceAdded(string pwstrDeviceId) => DeviceListChanged?.Invoke(pwstrDeviceId);
    public void OnDeviceRemoved(string pwstrDeviceId) => DeviceListChanged?.Invoke(pwstrDeviceId);
    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (_device?.ID == deviceId && newState == DeviceState.Active) Refresh(null);
        else if (_device?.ID == deviceId) { StopCapture(); SelectDevice(null); }
        DeviceListChanged?.Invoke(deviceId);
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        StopCapture();
        _endpointVolume?.Dispose();
        _enumerator.UnregisterEndpointNotificationCallback(this);
        _enumerator.Dispose();
    }
}