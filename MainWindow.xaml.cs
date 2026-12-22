using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Microsoft.Win32;
using SoundDock.Services;
using Windows.Storage.Streams;

namespace SoundDock;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly OutputService _output;
    private readonly MicService _mic;
    private readonly MediaService _media;
    private readonly HotkeyService _hotkeys;
    private readonly DispatcherTimer _micTimer;
    private readonly DispatcherTimer _mediaTimer;

    private bool _loading;          // подавляем обратные вызовы при инициализации
    private int _micHotkeyId = -1;
    private int _muteHotkeyId = -1;
    private const double CompactHeight = 196;
    private const double ExpandedHeight = 420;
    private const double WidgetWidth = 340;

    public event Action? HideToTrayRequested;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsService.Load();

        _output = new OutputService(_settings.OutputDeviceId);
        _mic = new MicService(_settings.MicDeviceId);
        _media = new MediaService();
        _hotkeys = new HotkeyService();

        _micTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _micTimer.Tick += (_, _) => UpdateMicLevel();
        _micTimer.Start();

        _mediaTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _mediaTimer.Tick += (_, _) => UpdateMediaPosition();

        // --- подписки на события сервисов ---
        _output.StateChanged += () => Dispatcher.Invoke(UpdateOutputUi);
        _output.DeviceListChanged += devices => Dispatcher.Invoke(() => FillDevices(devices));
        _mic.StateChanged += () => Dispatcher.Invoke(UpdateMicUi);
        _mic.DeviceListChanged += devices => Dispatcher.Invoke(() => FillDevices(devices));
        _media.StateChanged += () => Dispatcher.Invoke(UpdateMediaUi);
        _media.ThumbnailChanged += thumb => Dispatcher.Invoke(() => LoadCoverAsync(thumb));
        _hotkeys.HotkeyPressed += id => Dispatcher.Invoke(() => OnHotkey(id));

        _loading = true;
        FillDevices(_output.DeviceName);
        FillDevices(_mic.DeviceName);
        _output.SelectDevice(_settings.OutputDeviceId);
        _mic.SelectDevice(_settings.MicDeviceId);
        UpdateOutputUi();
        UpdateMicUi();
        UpdateMediaUi();
        ApplyTopmost(_settings.Topmost);
        TopmostCheck.IsChecked = _settings.Topmost;
        AutoStartCheck.IsChecked = _settings.AutoStart;
        RegisterHotkeys();

        // позиция и режим
        if (_settings.WindowLeft.HasValue && _settings.WindowTop.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = _settings.WindowLeft.Value;
            Top = _settings.WindowTop.Value;
        }
        SetExpanded(_settings.IsExpanded, animate: false);
        _loading = false;

        _media.Init();
        _mediaTimer.Start();

        Closed += OnClosing;
    }

    // ---------- устройства ----------
    private void FillDevices(string activeName)
    {
        _loading = true;
        try
        {
            var outs = _output.GetDevices();
            OutDevCombo.ItemsSource = outs;
            OutDevCombo.DisplayMemberPath = nameof(AudioDeviceItem.Name);
            var defOut = outs.FirstOrDefault(d => d.IsDefault) ?? outs.FirstOrDefault();
            OutDevCombo.SelectedItem = outs.FirstOrDefault(d => d.Name == activeName) ?? defOut;

            var mics = _mic.GetDevices();
            MicDevCombo.ItemsSource = mics;
            MicDevCombo.DisplayMemberPath = nameof(AudioDeviceItem.Name);
            var defMic = mics.FirstOrDefault(d => d.IsDefault) ?? mics.FirstOrDefault();
            MicDevCombo.SelectedItem = mics.FirstOrDefault(d => d.Name == activeName) ?? defMic;
        }
        finally { _loading = false; }
    }

    private void OutDevCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || OutDevCombo.SelectedItem is not AudioDeviceItem item) return;
        _output.SelectDevice(item.Id);
        _settings.OutputDeviceId = item.Id;
        SettingsService.Save(_settings);
    }

    private void MicDevCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MicDevCombo.SelectedItem is not AudioDeviceItem item) return;
        _mic.SelectDevice(item.Id);
        _settings.MicDeviceId = item.Id;
        SettingsService.Save(_settings);
    }

    // ---------- вывод ----------
    private void UpdateOutputUi()
    {
        _loading = true;
        try
        {
            VolumeSlider.Value = _output.Volume * 100;
            VolText.Text = $"{(int)Math.Round(_output.Volume * 100)}%";
            var muted = _output.IsMuted;
            MuteBtn.Content = muted ? "\uE74F" : "\uE767"; // звук выкл / звук
            MuteBtn.ToolTip = muted ? "Включить звук" : "Выключить звук";
            MuteBtn.Foreground = muted
                ? new SolidColorBrush(Color.FromRgb(0xF0, 0x6C, 0x7E))
                : new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0xAC));
        }
        finally { _loading = false; }
    }

    private void MuteBtn_Click(object sender, RoutedEventArgs e) => _output.ToggleMute();

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // срабатывает ещё во время загрузки XAML — поля могут быть ещё не созданы
        if (VolText is null || _output is null) return;
        VolText.Text = $"{(int)Math.Round(VolumeSlider.Value)}%";
        if (_loading) return;
        _output.SetVolume((float)(VolumeSlider.Value / 100.0));
    }

    private void VolumeSlider_Dragged(object sender, RoutedEventArgs e)
    {
        _settings.OutputDeviceId = _output.DeviceId;
        SettingsService.Save(_settings);
    }

    // ---------- микрофон ----------
    private void UpdateMicUi()
    {
        _loading = true;
        try
        {
            var muted = _mic.IsMuted;
            MicBtn.IsChecked = muted; // checked = микрофон выключен
            MicBtn.Content = muted ? "\uE74F" : "\uE720"; // микрофон выкл / вкл
            MicLiveDot.Visibility = Visibility.Visible;
            MicLiveDot.Background = muted
                ? new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x66))
                : new SolidColorBrush(Color.FromRgb(0x4C, 0xD9, 0x8B));
            SensSlider.Value = _mic.Sensitivity * 100;
            SensText.Text = $"{(int)Math.Round(_mic.Sensitivity * 100)}%";
        }
        finally { _loading = false; }
    }

    private void MicBtn_Checked(object sender, RoutedEventArgs e) { if (!_loading && _mic is not null && !_mic.IsMuted) _mic.ToggleMute(); }
    private void MicBtn_Unchecked(object sender, RoutedEventArgs e) { if (!_loading && _mic is not null && _mic.IsMuted) _mic.ToggleMute(); }

    private void SensSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        // срабатывает ещё во время загрузки XAML — поля могут быть ещё не созданы
        if (SensText is null || _mic is null) return;
        SensText.Text = $"{(int)Math.Round(SensSlider.Value)}%";
        if (_loading) return;
        _mic.SetSensitivity((float)(SensSlider.Value / 100.0));
    }

    private void SensSlider_Dragged(object sender, RoutedEventArgs e) { }

    private void UpdateMicLevel()
    {
        if (!IsLoaded) return;
        float lvl = _mic.IsMuted ? 0 : _mic.Level;
        double max = MicLevelBar.Parent is FrameworkElement fe ? fe.ActualWidth : 100;
        MicLevelBar.Width = Math.Max(0, Math.Min(max, lvl * max));
        MicLiveDot.Opacity = _mic.IsMuted ? 0.4 : 0.5 + 0.5 * lvl;
    }

    // ---------- медиа ----------
    private void UpdateMediaUi()
    {
        bool has = _media.HasSession;
        MediaPanel.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        if (!has) return;

        TitleText.Text = string.IsNullOrWhiteSpace(_media.Title) ? "Без названия" : _media.Title;
        ArtistText.Text = _media.Artist ?? "";
        PlayPauseBtn.Content = _media.IsPlaying ? "\uE769" : "\uE768"; // пауза / воспроизведение
        PlayPauseBtn.IsEnabled = _media.CanPlayPause;
        PrevBtn.IsEnabled = _media.CanPrev;
        NextBtn.IsEnabled = _media.CanNext;
        TimelineRow.Visibility = _media.HasTimeline ? Visibility.Visible : Visibility.Collapsed;
        UpdateMediaPosition();
    }

    private void UpdateMediaPosition()
    {
        if (!_media.HasSession || !_media.HasTimeline) return;
        if (_media.Position is not { } pos || _media.EndTime is not { } end) return;
        PosText.Text = FormatTime(pos);
        DurText.Text = FormatTime(end);
        _loading = true;
        try
        {
            SeekSlider.Maximum = end.TotalSeconds;
            SeekSlider.Value = Math.Min(pos.TotalSeconds, end.TotalSeconds);
        }
        finally { _loading = false; }
    }

    private static string FormatTime(TimeSpan t) => $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}";

    private async void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => await _media.PlayPauseToggle();
    private async void PrevBtn_Click(object sender, RoutedEventArgs e) => await _media.Prev();
    private async void NextBtn_Click(object sender, RoutedEventArgs e) => await _media.Next();

    private void SeekSlider_Down(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // фиксируем намерение пользователя тянуть слайдер
        e.Handled = false;
    }

    private void SeekSlider_Dragged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _ = _media.Seek(SeekSlider.Value);
    }

    private async void LoadCoverAsync(IRandomAccessStreamReference? thumb)
    {
        if (thumb == null)
        {
            CoverImage.Source = null;
            NoCoverIcon.Visibility = Visibility.Visible;
            return;
        }
        try
        {
            using var stream = await thumb.OpenReadAsync();
            var bytes = new byte[stream.Size];
            await stream.ReadAsync(bytes.AsBuffer(), (uint)stream.Size, Windows.Storage.Streams.InputStreamOptions.None);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.DecodePixelWidth = 96;
            bmp.EndInit();
            bmp.Freeze();
            CoverImage.Source = bmp;
            CoverImage.Visibility = Visibility.Visible; // в XAML стоит Collapsed — без этого обложка не показывается
            NoCoverIcon.Visibility = Visibility.Collapsed;
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200));
            CoverImage.BeginAnimation(OpacityProperty, fade);
        }
        catch
        {
            CoverImage.Source = null;
            NoCoverIcon.Visibility = Visibility.Visible;
        }
    }

    // ---------- шапка / режимы ----------
    private void HeaderBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
            DragMove();
    }

    private void ExpandBtn_Click(object sender, RoutedEventArgs e) => SetExpanded(!IsExpandedMode, animate: true);

    private bool IsExpandedMode => Height > CompactHeight + 1;

    private void SetExpanded(bool expanded, bool animate)
    {
        double target = expanded ? ExpandedHeight : CompactHeight;
        ExpandedPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ExpandBtn.Content = expanded ? "\uE70E" : "\uE740"; // сворачивать / разворачивать
        ExpandBtn.ToolTip = expanded ? "Компактный режим" : "Расширенный режим";
        if (animate)
        {
            var anim = new DoubleAnimation(Height, target, TimeSpan.FromMilliseconds(180))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            BeginAnimation(HeightProperty, anim);
        }
        else Height = target;
        _settings.IsExpanded = expanded;
        SettingsService.Save(_settings);
    }

    private void TrayBtn_Click(object sender, RoutedEventArgs e) => HideToTrayRequested?.Invoke();

    private void TopmostCheck_Checked(object sender, RoutedEventArgs e) => ApplyTopmostSetting(true);
    private void TopmostCheck_Unchecked(object sender, RoutedEventArgs e) => ApplyTopmostSetting(false);

    private void ApplyTopmostSetting(bool top)
    {
        if (_loading) return;
        ApplyTopmost(top);
        _settings.Topmost = top;
        SettingsService.Save(_settings);
    }

    private void ApplyTopmost(bool top) => Topmost = top;

    private void AutoStartCheck_Checked(object sender, RoutedEventArgs e) => ApplyAutoStart(true);
    private void AutoStartCheck_Unchecked(object sender, RoutedEventArgs e) => ApplyAutoStart(false);

    private void ApplyAutoStart(bool on)
    {
        if (_loading) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.SetValue("SoundDock", on ? $"\"{Environment.ProcessPath}\"" : null);
        }
        catch { /* реестр может быть недоступен */ }
        _settings.AutoStart = on;
        SettingsService.Save(_settings);
    }

    // ---------- хоткеи ----------
    private void RegisterHotkeys()
    {
        _hotkeys.Attach(this);
        if (_hotkeys.Register(_settings.MicHotkey, out int micId)) _micHotkeyId = micId;
        if (_hotkeys.Register(_settings.MuteHotkey, out int muteId)) _muteHotkeyId = muteId;
    }

    private void OnHotkey(uint id)
    {
        if ((int)id == _micHotkeyId) _mic.ToggleMute();
        else if ((int)id == _muteHotkeyId) _output.ToggleMute();
    }

    // ---------- закрытие ----------
    private void SavePosition()
    {
        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
    }

    private void OnClosing(object? sender, EventArgs e)
    {
        SavePosition();
        _settings.AutoStart = AutoStartCheck.IsChecked == true;
        _settings.Topmost = TopmostCheck.IsChecked == true;
        SettingsService.Save(_settings);

        _micTimer.Stop();
        _mediaTimer.Stop();
        _media.Dispose();
        _output.Dispose();
        _mic.Dispose();
        _hotkeys.Dispose();
    }
}
