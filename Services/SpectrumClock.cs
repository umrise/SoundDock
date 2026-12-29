using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;

namespace SoundDock.Services;

// Wait on a private clock instead of changing the system-wide timer resolution.
// Only the UI dispatcher touches audio snapshots or WPF objects.
internal sealed class SpectrumClock : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _tick;
    private DispatcherTimer _fallback;
    private readonly AutoResetEvent _changed = new(false);
    private readonly Thread? _worker;
    private sealed class Pulse : WaitHandle
    {
        public Pulse(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    private readonly Pulse? _pulse;
    private volatile bool _active;
    private volatile bool _disposed;
    private int _queued;
    private volatile int _fps;
    public int Fps => _fps;
    private volatile DispatcherPriority _dispatchPriority;
    public SpectrumPriority Priority { get; private set; }

    private DispatcherTimer MakeFallback()
    {
        var clock = new DispatcherTimer(_dispatchPriority, _dispatcher);
        clock.Tick += (_, _) => _tick();
        return clock;
    }

    private void SelectPriority(SpectrumPriority priority)
    {
        Priority = Enum.IsDefined(priority) ? priority : SpectrumPriority.Maximum;
        _dispatchPriority = Priority switch
        {
            SpectrumPriority.Balanced => DispatcherPriority.Input,
            SpectrumPriority.High => DispatcherPriority.Render,
            _ => DispatcherPriority.Normal
        };
    }

    public void Configure(int fps, SpectrumPriority priority)
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        if (priority != Priority)
        {
            SelectPriority(priority);
            bool running = _fallback.IsEnabled;
            _fallback.Stop();
            _fallback = MakeFallback();
            _fallback.Interval = FallbackInterval(Fps);
            if (running) _fallback.Start();
        }
        SetRate(fps);
    }

    public SpectrumClock(Dispatcher dispatcher, int fps, SpectrumPriority priority, Action tick)
    {
        _dispatcher = dispatcher;
        _tick = tick;
        SelectPriority(priority);
        _fallback = MakeFallback();
        SetRate(fps);
        const uint highResolution = 2, access = 0x00100002; // SYNCHRONIZE | TIMER_MODIFY_STATE
        var handle = CreateWaitableTimerExW(0, null, highResolution, access);
        if (handle.IsInvalid) { handle.Dispose(); return; }
        _pulse = new Pulse(handle);
        _worker = new Thread(Run) { IsBackground = true, Name = "SoundDock spectrum clock" };
        _worker.Start();
    }

    private static TimeSpan FallbackInterval(int fps) =>
        TimeSpan.FromMilliseconds(fps switch { 30 => 30, 60 => 10, 90 => 8, 120 => 7, _ => 6 });

    private void SetRate(int fps)
    {
        int next = fps is 30 or 60 or 90 or 120 or 144 ? fps : 60;
        if (_fps == next) return;
        _fps = next;
        // Old Windows builds without high-resolution timers retain the tested WPF cadence.
        _fallback.Interval = FallbackInterval(next);
        if (_active && !_disposed) _changed.Set();
    }

    public void Start()
    {
        if (_active || _disposed) return;
        _active = true;
        if (_worker == null || !_worker.IsAlive) _fallback.Start();
        else _changed.Set();
    }

    public void Stop()
    {
        if (!_active) return;
        _active = false;
        _fallback.Stop();
        _changed.Set();
    }

    private void Run()
    {
        WaitHandle[] handles = [_changed, _pulse!];
        while (!_disposed)
        {
            if (!_active) { _changed.WaitOne(); continue; }
            int rate = _fps;
            long origin = Stopwatch.GetTimestamp();
            long frame = 1;
            while (_active && !_disposed && _fps == rate)
            {
                double elapsed = Stopwatch.GetElapsedTime(origin).TotalSeconds;
                long due = -Math.Max(1L, (long)((frame / (double)rate - elapsed) * TimeSpan.TicksPerSecond));
                if (!SetWaitableTimer(_pulse!.SafeWaitHandle, ref due, 0, 0, 0, false))
                {
                    _dispatcher.InvokeAsync(() => { if (_active && !_disposed) _fallback.Start(); });
                    return;
                }
                if (WaitHandle.WaitAny(handles) == 0) break;
                // Coalesce late frames. Never enqueue a burst after a blocked UI thread.
                frame = Math.Max(frame + 1, (long)(Stopwatch.GetElapsedTime(origin).TotalSeconds * rate) + 1);
                if (Interlocked.Exchange(ref _queued, 1) == 0)
                    _dispatcher.InvokeAsync(Dispatch, _dispatchPriority);
            }
        }
    }

    private void Dispatch()
    {
        Interlocked.Exchange(ref _queued, 0);
        if (_active && !_disposed) _tick();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Stop();
        _disposed = true;
        _changed.Set();
        _worker?.Join();
        _pulse?.Dispose();
        _changed.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeWaitHandle CreateWaitableTimerExW(nint attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long time, int period, nint callback, nint state, bool resume);
}
