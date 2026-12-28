using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using WinForms = System.Windows.Forms;

namespace SoundDock;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private bool _ownsMutex;
    private WinForms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIcon;
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (Services.UpdateService.TryApplyUpdate(e.Args))
        {
            Shutdown();
            return;
        }

        // Restarted after an update: confirm startup so the installer helper can finish.
        Services.UpdateService.ConfirmStarted(e.Args);

        using (var updateGuard = new Mutex(false, Services.UpdateService.UpdateMutexName))
        {
            bool acquired = false;
            try
            {
                if (!Services.UpdateService.IsUpdateRestart(e.Args))
                {
                    try { acquired = updateGuard.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                    if (!acquired)
                    {
                        Shutdown();
                        return;
                    }
                }
                _mutex = new Mutex(true, "SoundDock_SingleInstance_fix", out _ownsMutex);
            }
            finally
            {
                if (acquired) updateGuard.ReleaseMutex();
            }
        }
        if (!_ownsMutex)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SoundDock-trace.log");
        System.Diagnostics.Trace.Listeners.Add(new System.Diagnostics.TextWriterTraceListener(logPath) { Name = "File" });
        System.Diagnostics.Trace.AutoFlush = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Services.PerfLog.Dump("exit");

        Services.UpdateService.CleanupCompleted();
        _main = new MainWindow();
        MainWindow = _main;
        _main.HideToTrayRequested += HideToTray;

        _trayIcon = MakeTrayIcon();
        _tray = new WinForms.NotifyIcon
        {
            Icon = _trayIcon,
            Visible = true,
            Text = "SoundDock — центр управления звуком"
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть SoundDock", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;

        _main.Show();
    }

    private void HideToTray() => _main?.Hide();

    private void RestoreFromTray()
    {
        if (_main == null) return;
        _main.Show();
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    private void ExitApp()
    {
        _main?.PrepareForExit();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        _main?.PrepareForExit();
        base.OnSessionEnding(e);
    }

    private static System.Drawing.Icon MakeTrayIcon()
    {
        // Приоритет — иконка, вшитая в exe (SoundDock.ico через ApplicationIcon).
        try
        {
            string exePath = Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(exePath);
            if (extracted != null) return (System.Drawing.Icon)extracted.Clone();
        }
        catch { /* нет вшитой иконки — рисуем запасной вариант */ }
        using var bitmap = new System.Drawing.Bitmap(32, 32);
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            var body = new[]
            {
                new System.Drawing.Point(5, 12), new System.Drawing.Point(11, 12),
                new System.Drawing.Point(17, 6), new System.Drawing.Point(17, 26),
                new System.Drawing.Point(11, 20), new System.Drawing.Point(5, 20)
            };
            graphics.FillPolygon(brush, body);
            using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 2);
            graphics.DrawArc(pen, 19, 9, 8, 14, -60, 120);
            graphics.DrawArc(pen, 23, 5, 12, 22, -60, 120);
        }
        IntPtr handle = bitmap.GetHicon();
        try { return (System.Drawing.Icon)System.Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
        }
        _trayIcon?.Dispose();
        if (_ownsMutex) _mutex?.ReleaseMutex();
        _mutex?.Dispose();
        base.OnExit(e);
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}



