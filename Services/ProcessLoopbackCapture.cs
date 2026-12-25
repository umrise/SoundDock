using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace SoundDock.Services;

/// <summary>
/// Адресный WASAPI захват: ActivateAudioInterfaceAsync с VAD\Process_Loopback.
/// Снимает звук дерева процессов целевого PID вместо общего render-эндпойнта.
/// Активация — в MTA-потоке; этот же поток после активации становится потоком чтения.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string ProcessLoopbackInterface = "VAD\\Process_Loopback";
    private const int ActivationTypeProcessLoopback = 1;
    private const int ProcessLoopbackModeIncludeTree = 0;
    // VT_BLOB = 65 (wtypes.h). 67 — это VT_STORAGE: mmdevapi примет pBlob за IStorage* и упадёт в AV.
    private const ushort VtBlob = 65;
    private const int ActivateTimeoutMs = 15_000;
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    private readonly ManualResetEventSlim _activationDone = new(false);
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly object _lock = new();
    private Thread? _readThread;
    private AutoResetEvent? _dataEvent;
    private AudioClient? _audioClient;
    private AudioCaptureClient? _captureClient;
    private int _activateResult;
    private IAudioClient? _activatedClient;
    private volatile bool _stop;
    private bool _disposed;
    private long _packetsRead;
    private long _silentPackets;
    private long _bytesRead;
    public long PacketsRead => Interlocked.Read(ref _packetsRead);
    public long SilentPackets => Interlocked.Read(ref _silentPackets);
    public long BytesRead => Interlocked.Read(ref _bytesRead);

    public event Action<byte[]>? DataAvailable;
    public WaveFormat? WaveFormat => _waveFormat;
    private volatile string? _lastError;
    public string? LastError { get => _lastError; private set => _lastError = value; }

    private WaveFormat? _waveFormat;

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams
    {
        public int ActivationType;       // 1 = ProcessLoopback
        public uint TargetProcessId;
        public int ProcessLoopbackMode; // 0 = IncludeTargetProcessTree
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public Blob blob;
    }

    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ProcessLoopbackCapture _owner;

        public CompletionHandler(ProcessLoopbackCapture owner) => _owner = owner;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            try
            {
                activateOperation.GetActivateResult(out int result, out object? iface);
                _owner._activateResult = result;
                _owner._activatedClient = iface as IAudioClient;
            }
            catch
            {
                _owner._activateResult = unchecked((int)0x80004005);
            }
            finally
            {
                _owner._activationDone.Set();
            }
        }
    }

    /// <summary>
    /// Активирует per-process loopback для PID. True — захват готов и читает данные;
    /// при неудаче LastError содержит причину.
    /// </summary>
    public bool ActivateProcess(uint processId)
    {
        var thread = new Thread(() => ActivateAndRead(processId), 4 * 1024 * 1024)
        {
            IsBackground = true,
            Name = $"ProcessLoopback-{processId}"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        _readThread = thread;
        thread.Start();

        if (!_ready.Wait(ActivateTimeoutMs))
        {
            LastError = "Активация аудио-интерфейса не завершилась за отведённое время.";
            return false;
        }
        return _audioClient is not null && string.IsNullOrEmpty(LastError);
    }

    private void ActivateAndRead(uint processId)
    {
        // MTA-поток активации: COM должен быть инициализирован явно,
        // иначе ActivateAudioInterfaceAsync падает с AccessViolation.
        CoInitializeEx(IntPtr.Zero, CoInitMultithreaded);
        try
        {
            var handler = new CompletionHandler(this);
            int paramSize = Marshal.SizeOf<ActivationParams>();
            IntPtr blobPtr = Marshal.AllocHGlobal(paramSize);
            try
            {
                Marshal.StructureToPtr(new ActivationParams
                {
                    ActivationType = ActivationTypeProcessLoopback,
                    TargetProcessId = processId,
                    ProcessLoopbackMode = ProcessLoopbackModeIncludeTree
                }, blobPtr, false);

                var variant = new PropVariant
                {
                    vt = VtBlob,
                    blob = new Blob { cbSize = (uint)paramSize, pBlobData = blobPtr }
                };

                Guid iid = IID_IAudioClient;
                int hr = ActivateAudioInterfaceAsync(
                    ProcessLoopbackInterface,
                    ref iid,
                    ref variant,
                    handler,
                    out _);

                if (hr != 0)
                {
                    _activateResult = hr;
                    _activationDone.Set();
                }
            }
            finally
            {
                Marshal.FreeHGlobal(blobPtr);
            }

            if (!_activationDone.Wait(ActivateTimeoutMs))
            {
                LastError = "Колбэк активации не пришёл за отведённое время.";
                return;
            }
            if (_activateResult != 0)
            {
                LastError = $"Активация процесса вернула код 0x{_activateResult:X8}.";
                return;
            }
            if (_activatedClient is null)
            {
                LastError = "Активация вернула пустой аудио-клиент.";
                return;
            }

            _audioClient = new AudioClient(_activatedClient);
            _waveFormat = GetMixFormat(_activatedClient);
            _audioClient.Initialize(
                AudioClientShareMode.Shared,
                AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm,
                0,
                0,
                _waveFormat,
                Guid.Empty);
            _captureClient = _audioClient.AudioCaptureClient;
            _dataEvent = new AutoResetEvent(false);
            _audioClient.SetEventHandle(_dataEvent.SafeWaitHandle.DangerousGetHandle());
            _audioClient.Start();
            _ready.Set();
            ReadLoop();
        }
        catch (Exception ex)
        {
            LastError = $"Не удалось открыть per-process loopback: {ex.Message}";
            _activationDone.Set();
        }
        finally
        {
            _ready.Set();
        }
    }

    private void ReadLoop()
    {
        var client = _captureClient;
        var format = _waveFormat;
        if (client is null || format is null) return;
        int blockAlign = format.Channels * format.BitsPerSample / 8;

        while (!_stop)
        {
            // Событие может не приходить (тишина, event-driven loopback);
            // короткий таймаут + принудительный проход чтения — надёжный polling.
            _dataEvent!.WaitOne(50);

            try
            {
                while (client.GetNextPacketSize() > 0)
                {
                    IntPtr ptr = client.GetBuffer(out int frames, out AudioClientBufferFlags flags, out _, out _);
                    if (frames > 0)
                    {
                        Interlocked.Increment(ref _packetsRead);
                        if ((flags & AudioClientBufferFlags.Silent) == 0)
                        {
                            var buffer = new byte[frames * blockAlign];
                            Marshal.Copy(ptr, buffer, 0, buffer.Length);
                            Interlocked.Add(ref _bytesRead, buffer.Length);
                            DataAvailable?.Invoke(buffer);
                        }
                        else
                        {
                            Interlocked.Increment(ref _silentPackets);
                        }
                        client.ReleaseBuffer(frames);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                LastError = $"Перехват звука Process loopback: {ex.Message}";
                break;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _stop = true;
        try { _dataEvent?.Set(); } catch { }
        if (_readThread is { IsAlive: true })
        {
            try { _readThread.Join(2000); } catch { }
        }
        try { _captureClient?.Dispose(); } catch { }
        try { _audioClient?.Stop(); } catch { }
        try { _audioClient?.Dispose(); } catch { }
        _dataEvent?.Dispose();
        _activationDone.Dispose();
        _ready.Dispose();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetMixFormatDel(IntPtr thiz, out IntPtr ppFormat);

    /// <summary>
    /// Mix format активированного клиента. NAudio AudioClient.MixFormat не годится:
    /// IAudioClient.GetMixFormat — default-метод без реализации (кидает исключение),
    /// а process-loopback клиент на Windows 11 24H2/26300 может ответить E_NOTIMPL.
    /// Поэтому: прямой vtable-вызов слота 8, при неудаче — mix format дефолтного
    /// render-эндпойнта (он совпадает с mix процесса).
    /// Vtable IAudioClient: 0 QI, 1 AddRef, 2 Release, 3 Initialize, 4 GetBufferSize,
    /// 5 GetStreamLatency, 6 GetCurrentPadding, 7 IsFormatSupported, 8 GetMixFormat...
    /// </summary>
    private WaveFormat GetMixFormat(IAudioClient client)
    {
        try
        {
            IntPtr ifacePtr = Marshal.GetComInterfaceForObject(client, typeof(IAudioClient));
            if (ifacePtr != IntPtr.Zero)
            {
                IntPtr vt = Marshal.ReadIntPtr(ifacePtr);
                IntPtr fn = Marshal.ReadIntPtr(vt, 8 * IntPtr.Size);
                var getMix = Marshal.GetDelegateForFunctionPointer<GetMixFormatDel>(fn);
                int hr = getMix(ifacePtr, out IntPtr fmtPtr);
                if (hr == 0 && fmtPtr != IntPtr.Zero)
                    return WaveFormat.MarshalFromPtr(fmtPtr);
            }
        }
        catch
        {
            // Niже — фолбэк на эндпойнт.
        }
        using var en = new MMDeviceEnumerator();
        using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return dev.AudioClient.MixFormat;
    }

    [DllImport("MMDevAPI.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        string deviceInterfacePath,
        ref Guid riid,
        ref PropVariant activationParams,
        IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    private const uint CoInitMultithreaded = 0x0;

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
}