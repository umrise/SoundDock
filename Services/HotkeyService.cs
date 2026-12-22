using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SoundDock.Services;

/// <summary>Глобальные горячие клавиши через RegisterHotKey.</summary>
public sealed class HotkeyService : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private HwndSource? _source;
    private readonly HashSet<int> _registered = new();
    private int _nextId = 0xA000;

    public event Action<uint>? HotkeyPressed; // по ID

    public void Attach(Window window)
    {
        var helper = new WindowInteropHelper(window);
        _source = HwndSource.FromHwnd(helper.EnsureHandle());
        _source?.AddHook(WndProc);
    }

    /// <summary>Регистрирует хоткей; false — уже занят другой программой. assignedId — присвоенный ID (для сопоставления с HotkeyPressed).</summary>
    public bool Register(string combo, out int assignedId)
    {
        assignedId = -1;
        if (_source == null) return false;
        int id = _nextId++;
        assignedId = id;
        bool ok = RegisterHotKey(_source.Handle, id, HotkeyParser.Mods(combo), HotkeyParser.Vk(combo));
        if (ok) _registered.Add(id);
        return ok;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            HotkeyPressed?.Invoke((uint)wParam.ToInt64());
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source != null)
        {
            foreach (var id in _registered) UnregisterHotKey(_source.Handle, id);
            _source.RemoveHook(WndProc);
            _source = null;
        }
    }

    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}