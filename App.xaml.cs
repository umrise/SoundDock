using System.Threading;
using System.Windows;
using SoundDock.Services;
using WinForms = System.Windows.Forms;

namespace SoundDock;

public partial class App : System.Windows.Application
{
    private Mutex? _mutex;
    private WinForms.NotifyIcon? _tray;
    private MainWindow? _main;

    protected override void OnStartup(StartupEventArgs e)
    {
        _mutex = new Mutex(true, "SoundDock_SingleInstance", out bool isNew);
        if (!isNew)
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);

        _main = new MainWindow();
        _main.Show();
        _main.HideToTrayRequested += OnHideToTray;

        _tray = new WinForms.NotifyIcon
        {
            Icon = MakeTrayIcon(),
            Visible = true,
            Text = "SoundDock — центр управления звуком"
        };
        _tray.DoubleClick += (_, _) => RestoreFromTray();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("Открыть SoundDock", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
    }

    private void OnHideToTray()
    {
        _main?.Hide();
        if (_tray != null)
            _tray.ShowBalloonTip(1500, "SoundDock", "Виджет свёрнут в трей. Двойной клик — открыть.", WinForms.ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        if (_main == null) return;
        _main.Show();
        _main.Activate();
    }

    private void ExitApp()
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        Shutdown();
    }

    /// <summary>Рисуем иконку-динамик 32×32 для трея (в .NET нет SystemIcons.Volume).</summary>
    private static System.Drawing.Icon MakeTrayIcon()
    {
        using var bmp = new System.Drawing.Bitmap(32, 32);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(System.Drawing.Color.Transparent);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            var body = new[]
            {
                new System.Drawing.Point(5, 12), new System.Drawing.Point(11, 12),
                new System.Drawing.Point(17, 6), new System.Drawing.Point(17, 26),
                new System.Drawing.Point(11, 20), new System.Drawing.Point(5, 20)
            };
            g.FillPolygon(brush, body);
            using var pen = new System.Drawing.Pen(System.Drawing.Color.White, 2);
            g.DrawArc(pen, 19, 9, 8, 14, -60, 120);
            g.DrawArc(pen, 23, 5, 12, 22, -60, 120);
        }
        return System.Drawing.Icon.FromHandle(bmp.GetHicon());
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _tray?.Dispose();
        _mutex?.Dispose();
        base.OnExit(e);
    }
}