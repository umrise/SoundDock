using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundDock.Services;

public class AudioDeviceItem
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public bool IsDefault { get; init; }
    public DataFlow Flow { get; init; }
}

/// <summary>Управление устройством вывода: громкость, mute, список устройств, отслеживание смены дефолтного.</summary>
public sealed class OutputService : IDisposable, IMMNotificationClient
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDevice? _device;
    private AudioEndpointVolume? _volume;

    public event Action? StateChanged;
    public event Action<string>? DeviceListChanged;

    public MMDevice? Device => _device;
    public bool IsMuted => _volume?.Mute ?? false;
    public float Volume => _volume?.MasterVolumeLevelScalar ?? 0f;
    public string DeviceId => _device?.ID ?? "";
    public string DeviceName => _device?.FriendlyName ?? "Нет устройства";

    public OutputService(string? preferredId)
    {
        _enumerator.RegisterEndpointNotificationCallback(this);
        SelectDevice(preferredId);
    }

    public void SelectDevice(string? preferredId)
    {
        DisposeVolume();
        _device = null;

        var all = Enumerate();
        MMDevice? target = null;
        if (preferredId != null)
            target = all.FirstOrDefault(d => d.ID == preferredId);
        target ??= all.FirstOrDefault(d => d.DataFlow == DataFlow.Render && d.State == DeviceState.Active);
        target ??= all.FirstOrDefault(d => d.DataFlow == DataFlow.Render);

        if (target != null)
        {
            _device = target;
            _volume = _device.AudioEndpointVolume;
            _volume.OnVolumeNotification += OnVolNotification;
        }
        StateChanged?.Invoke();
        DeviceListChanged?.Invoke("");
    }

    private List<MMDevice> Enumerate()
    {
        var list = new List<MMDevice>();
        foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)) list.Add(d);
        foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Disabled)) list.Add(d);
        return list;
    }

    public List<AudioDeviceItem> GetDevices() =>
        Enumerate().Select(d => new AudioDeviceItem
        {
            Id = d.ID,
            Name = d.FriendlyName,
            IsDefault = _device?.ID == d.ID,
            Flow = d.DataFlow
        }).ToList();

    public void SetVolume(float level01)
    {
        _volume.MasterVolumeLevelScalar = Math.Clamp(level01, 0f, 1f);
        StateChanged?.Invoke();
    }

    public void ToggleMute()
    {
        if (_volume == null) return;
        _volume.Mute = !_volume.Mute;
        StateChanged?.Invoke();
    }

    public void SetMute(bool mute)
    {
        if (_volume != null) _volume.Mute = mute;
        StateChanged?.Invoke();
    }

    /// <summary>Принудительная переоценка устройства (после подключения USB/BT).</summary>
    public void Refresh(string? preferredId) => SelectDevice(preferredId);

    private void DisposeVolume()
    {
        if (_volume != null)
        {
            _volume.OnVolumeNotification -= OnVolNotification;
            _volume.Dispose();
            _volume = null;
        }
    }

    private void OnVolNotification(AudioVolumeNotificationData d) => StateChanged?.Invoke();

    // --- IMMNotificationClient ---
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia)
            SelectDevice(deviceId);
    }
    public void OnDeviceAdded(string pwstrDeviceId) => DeviceListChanged?.Invoke(pwstrDeviceId);
    public void OnDeviceRemoved(string pwstrDeviceId) => DeviceListChanged?.Invoke(pwstrDeviceId);
    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (_device?.ID == deviceId) SelectDevice(null);
        else DeviceListChanged?.Invoke(deviceId);
    }
    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        DisposeVolume();
        _enumerator.UnregisterEndpointNotificationCallback(this);
        _enumerator.Dispose();
    }
}