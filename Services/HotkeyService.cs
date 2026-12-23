using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoundDock.Services;

public sealed class HotkeyService : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModNoRepeat = 0x4000;
    private HwndSource? _source;
    private readonly HashSet<int> _registered = new();
    private int _nextId = 0x2000;

    public event Action<uint>? HotkeyPressed;

    public void Attach(Window window)
    {
        if (_source != null) return;
        _source = HwndSource.FromHwnd(new WindowInteropHelper(window).EnsureHandle());
        _source?.AddHook(WndProc);
    }

    public bool Register(string combo, out int assignedId)
    {
        assignedId = -1;
        if (_source == null || !HotkeyParser.TryParse(combo, out uint modifiers, out uint key))
            return false;

        // IDs в диапазоне, зарезервированном для приложений.
        int id = _nextId++;
        if (_nextId > 0xBFFF) _nextId = 0x2000;
        while (_registered.Contains(id)) id = _nextId++;
        if (!RegisterHotKey(_source.Handle, id, modifiers | ModNoRepeat, key)) return false;
        _registered.Add(id);
        assignedId = id;
        return true;
    }

    public void Unregister(int id)
    {
        if (_source != null && _registered.Remove(id)) UnregisterHotKey(_source.Handle, id);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        int id = unchecked((int)wParam.ToInt64());
        if (msg == WmHotkey && _registered.Contains(id))
        {
            HotkeyPressed?.Invoke((uint)id);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source == null) return;
        foreach (int id in _registered.ToArray()) Unregister(id);
        _source.RemoveHook(WndProc);
        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
