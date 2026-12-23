using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SoundDock.Services;

/// <summary>Управление одним активным аудиоустройством на потоке интерфейса.</summary>
public abstract class AudioEndpointService : IDisposable, IMMNotificationClient
{
    private readonly DataFlow _flow;
    private readonly string _unavailableName;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _retryTimer;
    private MMDeviceEnumerator? _enumerator;
    private bool _registered;
    private MMDevice? _device;
    private AudioEndpointVolume? _volume;
    private string? _systemDefaultId;
    private volatile bool _disposed;
    private int _refreshQueued;
    private int _readQueued;
    private MicrophoneCapture? _capture;

    private sealed class MicrophoneCapture(WasapiCapture capture, PcmSampleDecoder decoder)
    {
        public WasapiCapture Capture { get; } = capture;
        public PcmSampleDecoder Decoder { get; } = decoder;
        public EventHandler<WaveInEventArgs>? DataHandler { get; set; }
        public EventHandler<StoppedEventArgs>? StoppedHandler { get; set; }
        public volatile float Peak;
        public long UpdatedAt;
    }

    protected AudioEndpointService(DataFlow flow, string unavailableName, string? preferredId)
    {
        _flow = flow;
        _unavailableName = unavailableName;
        DeviceName = unavailableName;
        _retryTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _retryTimer.Tick += Retry;
        SelectDevice(preferredId);
    }

    public event Action? StateChanged;
    public event Action<string>? DeviceListChanged;

    public bool IsAvailable => _volume != null;
    public bool IsMuted { get; private set; }
    public float Volume { get; private set; }
    public string DeviceId { get; private set; } = "";
    public string DeviceName { get; private set; }
    public string? PreferredDeviceId { get; private set; }
    protected MMDevice? CurrentDevice => _device;

    public void SelectDevice(string? preferredId)
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;

        PreferredDeviceId = string.IsNullOrWhiteSpace(preferredId) ? null : preferredId;
        Rebind();
    }

    public void Refresh(string? preferredId) => SelectDevice(preferredId);

    /// <summary>Меняет системное устройство только после явного выбора пользователя.</summary>
    public bool TrySetDefaultDevice(string? deviceId, out string error)
    {
        _dispatcher.VerifyAccess();
        error = "";
        if (_disposed)
        {
            error = "Управление звуком недоступно.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            SelectDevice(null);
            return true;
        }

        var roles = new[] { Role.Console, Role.Multimedia, Role.Communications };
        AudioPolicy? policy = null;
        var previous = new Dictionary<Role, string?>();
        try
        {
            EnsureEnumerator();
            var candidate = TryGetDevice(deviceId);
            if (candidate == null)
            {
                error = "Выбранное устройство больше недоступно.";
                return false;
            }
            Release(candidate);

            // Сохраняем исходные роли до изменения, чтобы частичный отказ можно было откатить.
            foreach (var role in roles)
                previous[role] = GetSystemDefaultId(role);

            policy = new AudioPolicy();
            foreach (var role in roles)
            {
                if (GetSystemDefaultId(role) != deviceId)
                    policy.SetDefault(deviceId, role);
            }
            foreach (var role in roles)
            {
                if (GetSystemDefaultId(role) != deviceId)
                    throw new InvalidOperationException("Windows не подтвердил переключение устройства.");
            }

            return true;
        }
        catch (Exception ex) when (IsEndpointFailure(ex) || ex is InvalidOperationException or InvalidCastException or ArgumentException)
        {
            Debug.WriteLine(ex);
            error = $"Не удалось переключить системное устройство ({ex.Message}).";
            if (policy != null)
            {
                var rollbackFailed = false;
                foreach (var pair in previous)
                {
                    try
                    {
                        if (GetSystemDefaultId(pair.Key) == pair.Value) continue;
                        if (pair.Value != null) policy.SetDefault(pair.Value, pair.Key);
                        else rollbackFailed = true;
                    }
                    catch (Exception rollbackError) when (IsEndpointFailure(rollbackError) || rollbackError is InvalidOperationException)
                    {
                        Debug.WriteLine(rollbackError);
                        rollbackFailed = true;
                    }
                }
                if (rollbackFailed) error += " Не все исходные роли Windows удалось восстановить.";
            }
            return false;
        }
        finally
        {
            Release(policy);
            // Список и состояние отражают реально выбранный Windows endpoint, даже после отказа.
            PreferredDeviceId = null;
            Rebind();
        }
    }

    public List<AudioDeviceItem> GetDevices()
    {
        _dispatcher.VerifyAccess();
        var devices = new List<AudioDeviceItem>();
        if (_disposed || _enumerator == null) return devices;

        try
        {
            foreach (var device in _enumerator.EnumerateAudioEndPoints(_flow, DeviceState.Active))
            {
                try
                {
                    var id = device.ID;
                    devices.Add(new AudioDeviceItem
                    {
                        Id = id,
                        Name = device.FriendlyName,
                        IsDefault = id == DeviceId,
                        IsSystemDefault = id == _systemDefaultId,
                        Flow = _flow
                    });
                }
                catch (Exception ex) when (IsEndpointFailure(ex))
                {
                    // Устройство исчезло во время чтения списка.
                    Debug.WriteLine(ex);
                }
                finally
                {
                    Release(device);
                }
            }
        }
        catch (Exception ex) when (IsEndpointFailure(ex))
        {
            Debug.WriteLine(ex);
            QueueRefresh();
        }

        return devices;
    }

    public void SetVolume(float level01)
    {
        _dispatcher.VerifyAccess();
        if (float.IsFinite(level01)) ChangeVolume(volume => volume.MasterVolumeLevelScalar = Math.Clamp(level01, 0, 1));
    }

    public void SetMute(bool mute) => ChangeVolume(volume => volume.Mute = mute);

    public void ToggleMute() => ChangeVolume(volume => volume.Mute = !volume.Mute);

    protected float ReadPeak()
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _device == null || IsMuted)
            return 0;

        try
        {
            if (_flow == DataFlow.Capture)
            {
                // Непрерывный WASAPI-поток: пик из буфера. MasterPeakValue на endpoint
                // без активной сессии показывает 0 (особенность Windows), поэтому
                // для capture-потока используем собственную меру из WasapiCapture.
                var capture = _capture;
                if (capture != null)
                {
                    long stamp = Interlocked.Read(ref capture.UpdatedAt);
                    if (stamp != 0 && Environment.TickCount64 - stamp <= 1000)
                        return Math.Clamp(capture.Peak, 0f, 1f);
                }
            }

            var peakRender = _device.AudioMeterInformation.MasterPeakValue;
            return float.IsFinite(peakRender) ? Math.Clamp(peakRender, 0, 1) : 0;
        }
        catch (Exception ex) when (IsEndpointFailure(ex))
        {
            Debug.WriteLine(ex);
            RecoverEndpoint(ex);
            return 0;
        }
    }

    private void ChangeVolume(Action<AudioEndpointVolume> change)
    {
        _dispatcher.VerifyAccess();
        if (_disposed || _volume == null) return;

        try
        {
            change(_volume);
            ReadState();
            StateChanged?.Invoke();
        }
        catch (Exception ex) when (IsEndpointFailure(ex))
        {
            // Не повторяем изменение на другом устройстве при отключении выбранного.
            RecoverEndpoint(ex);
        }
    }

    private void ReadState()
    {
        if (_volume == null) return;
        IsMuted = _volume.Mute;
        Volume = _volume.MasterVolumeLevelScalar;
    }

    private void Rebind()
    {
        if (_disposed) return;
        ReleaseDevice();
        _systemDefaultId = null;
        try
        {
            EnsureEnumerator();
            _systemDefaultId = FindSystemDefault();
            var target = TryGetDevice(PreferredDeviceId) ?? TryGetDevice(_systemDefaultId);
            if (target != null)
            {
                _device = target;
                DeviceId = target.ID;
                DeviceName = target.FriendlyName;
                _volume = target.AudioEndpointVolume;
                ReadState();
                _volume.OnVolumeNotification += OnVolumeNotification;
                if (_flow == DataFlow.Capture) StartCapture();
            }
        }
        catch (Exception ex) when (IsEndpointFailure(ex))
        {
            Debug.WriteLine(ex);
            ReleaseDevice();
            ReleaseEnumerator();
        }

        if (IsAvailable && _registered && (_flow != DataFlow.Capture || _capture != null))
            _retryTimer.Stop();
        else
            _retryTimer.Start();

        DeviceListChanged?.Invoke("");
        StateChanged?.Invoke();
    }

    private void EnsureEnumerator()
    {
        if (_enumerator != null && _registered) return;
        ReleaseEnumerator();
        _enumerator = new MMDeviceEnumerator();
        var status = _enumerator.RegisterEndpointNotificationCallback(this);
        Marshal.ThrowExceptionForHR(status);
        _registered = true;
    }

    private string? GetSystemDefaultId(Role role)
    {
        if (_enumerator == null) throw new InvalidOperationException("Системный звук недоступен.");
        try
        {
            using var device = _enumerator.GetDefaultAudioEndpoint(_flow, role);
            return device.State == DeviceState.Active ? device.ID : null;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0x80070490))
        {
            return null;
        }
    }

    private string? FindSystemDefault()
    {
        try { return GetSystemDefaultId(Role.Multimedia); }
        catch (Exception ex) when (IsEndpointFailure(ex) || ex is InvalidOperationException)
        {
            Debug.WriteLine(ex);
            return null;
        }
    }

    private MMDevice? TryGetDevice(string? id)
    {
        if (id == null || _enumerator == null) return null;
        MMDevice? device = null;
        try
        {
            device = _enumerator.GetDevice(id);
            if (device.DataFlow == _flow && device.State == DeviceState.Active) return device;
        }
        catch (Exception ex) when (IsEndpointFailure(ex) || ex is ArgumentException)
        {
            Debug.WriteLine(ex);
        }

        Release(device);
        return null;
    }

    private void RecoverEndpoint(Exception exception)
    {
        Debug.WriteLine(exception);
        ReleaseDevice();
        ReleaseEnumerator();
        _retryTimer.Start();
        StateChanged?.Invoke();
        QueueRefresh();
    }

    private void Retry(object? sender, EventArgs e)
    {
        if (!IsAvailable) ReleaseEnumerator();
        Rebind();
    }

    // Windows вызывает уведомления из COM-потоков. Все операции с устройствами,
    // включая освобождение COM, выполняются только на диспетчере интерфейса.
    private void QueueRefresh()
    {
        if (_disposed || _dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            Rebind();
        }));
    }

    private void OnVolumeNotification(AudioVolumeNotificationData notification)
    {
        if (_disposed || _dispatcher.HasShutdownStarted || Interlocked.Exchange(ref _readQueued, 1) != 0) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _readQueued, 0);
            if (_disposed || _volume == null) return;
            try
            {
                ReadState();
                StateChanged?.Invoke();
            }
            catch (Exception ex) when (IsEndpointFailure(ex))
            {
                RecoverEndpoint(ex);
            }
        }));
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string deviceId)
    {
        if (flow == _flow && role == Role.Multimedia) QueueRefresh();
    }

    public void OnDeviceAdded(string deviceId) => QueueRefresh();
    public void OnDeviceRemoved(string deviceId) => QueueRefresh();
    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => QueueRefresh();
    public void OnPropertyValueChanged(string deviceId, PropertyKey key) { }

    /// <summary>Непрерывный WASAPI-поток capture-устройства: пик буфера вместо MasterPeakValue.</summary>
    private void StartCapture()
    {
        if (_device == null || _capture != null) return;
        WasapiCapture? capture = null;
        try
        {
            capture = new WasapiCapture(_device, useEventSync: true);
            var state = new MicrophoneCapture(capture, new PcmSampleDecoder(capture.WaveFormat));
            state.DataHandler = (_, args) => ReadMicrophonePacket(state, args);
            state.StoppedHandler = (_, args) => OnMicrophoneStopped(state, args);
            capture.DataAvailable += state.DataHandler;
            capture.RecordingStopped += state.StoppedHandler;
            _capture = state;
            capture.StartRecording();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
            if (_capture != null) StopCapture();
            else if (capture != null)
            {
                try { capture.Dispose(); }
                catch (Exception disposeError) { Debug.WriteLine(disposeError); }
            }
        }
    }

    private void StopCapture()
    {
        var state = _capture;
        if (state == null) return;
        _capture = null;
        try
        {
            state.Capture.DataAvailable -= state.DataHandler;
            state.Capture.RecordingStopped -= state.StoppedHandler;
            state.Capture.StopRecording();
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            try { state.Capture.Dispose(); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
    }

    private void OnMicrophoneStopped(MicrophoneCapture state, StoppedEventArgs args)
    {
        state.Peak = 0;
        Interlocked.Exchange(ref state.UpdatedAt, 0);
        if (args.Exception != null) Debug.WriteLine(args.Exception);
        if (_disposed || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (_disposed || !ReferenceEquals(_capture, state)) return;
            StopCapture();
            _retryTimer.Start();
        }));
    }

    private static void ReadMicrophonePacket(MicrophoneCapture state, WaveInEventArgs args)
    {
        // The format is captured per stream; callbacks from a previous device cannot update a new one.
        var decoder = state.Decoder;
        float peak = 0;
        ReadOnlySpan<byte> bytes = args.Buffer.AsSpan(0, Math.Clamp(args.BytesRecorded, 0, args.Buffer.Length));
        for (int frame = 0; frame + decoder.BlockAlign <= bytes.Length; frame += decoder.BlockAlign)
        {
            for (int channel = 0; channel < decoder.Channels; channel++)
            {
                float sample = decoder.Decode(bytes.Slice(frame + channel * decoder.SampleBytes, decoder.SampleBytes));
                if (float.IsFinite(sample)) peak = Math.Max(peak, Math.Abs(sample));
            }
        }
        state.Peak = Math.Min(peak, 1f);
        Interlocked.Exchange(ref state.UpdatedAt, Environment.TickCount64);
    }

    private void ReleaseDevice()
    {
        StopCapture();
        if (_volume != null) _volume.OnVolumeNotification -= OnVolumeNotification;
        _volume = null;
        var device = _device;
        _device = null;
        DeviceId = "";
        DeviceName = _unavailableName;
        IsMuted = false;
        Volume = 0;
        // MMDevice.Dispose сам освобождает принадлежащий ему AudioEndpointVolume.
        Release(device);
    }

    private void ReleaseEnumerator()
    {
        var enumerator = _enumerator;
        _enumerator = null;
        if (enumerator == null) return;
        try
        {
            if (_registered) enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch (Exception ex) when (IsEndpointFailure(ex))
        {
            Debug.WriteLine(ex);
        }
        finally
        {
            _registered = false;
            Release(enumerator);
        }
    }

    private static void Release(IDisposable? item)
    {
        try { item?.Dispose(); }
        catch (Exception ex) when (IsEndpointFailure(ex)) { Debug.WriteLine(ex); }
    }

    private static bool IsEndpointFailure(Exception exception) =>
        exception is COMException or InvalidComObjectException or ObjectDisposedException or UnauthorizedAccessException;

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _retryTimer.Stop();
        _retryTimer.Tick -= Retry;
        ReleaseDevice();
        ReleaseEnumerator();
    }
}
