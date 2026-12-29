using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundDock.Services;
using Windows.Storage.Streams;
using MediaColor = System.Windows.Media.Color;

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
    private readonly DispatcherTimer _seekTimer;
    private readonly DispatcherTimer _scrubTimer;
    private readonly SpectrumService _spectrumService;
    private bool _spectrumSystemWide;
    private readonly SpectrumClock _spectrumTimer;
    private readonly SpectrumTiming _timing = new();
    private readonly DispatcherTimer _updateTimer;
    private readonly CancellationTokenSource _updateCancellation = new();
    private UpdateInfo? _availableUpdate;
    private bool _updateBusy;
    private readonly float[] _bandBuffer = new float[SpectrumService.BandCount];
    private double _micVisualLevel;
    private long _diagnosticsCopiedUntil;

    // Обновление контролов не должно вызывать команду в аудиоустройстве;
    // глубина защищает также вложенные обновления.
    private int _updateDepth = 1;
    private bool Updating => _updateDepth != 0 || _disposed;
    private bool _allowClose;
    private bool _disposed;
    private bool _expanded;
    private bool _seekDragging;
    private bool _seekGestureInvalidated;
    private bool _seekPending;
    private bool _seeking;
    private long _seekMediaVersion;
    private string? _seekSessionId;
    private double _scrubLastValue;
    private int _coverVersion;
    private byte[]? _lastCoverBytes;
    private int _audioRefreshQueued;
    private int _devicesRefreshQueued;
    private int _mediaRefreshQueued;
    private int _micHotkeyId = -1;
    private int _muteHotkeyId = -1;

    public event Action? HideToTrayRequested;

    public MainWindow()
    {
        InitializeComponent();
        _settings = SettingsService.Load();
        SettingsService.TrySetPriority(_settings.WindowsPriority, out _);
        Spectrum.ApplyStyle(_settings.Appearance);
        _output = new OutputService(null);
        _mic = new MicService(null);
        _media = new MediaService();
        _hotkeys = new HotkeyService();

        _micTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
        _micTimer.Tick += (_, _) => UpdateMicLevel();
        _mediaTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(250) };
        _mediaTimer.Tick += (_, _) => UpdateMediaPosition();
        _seekTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(180) };
        _seekTimer.Tick += async (_, _) => await CommitSeekAsync();
        _scrubTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(350) };
        _scrubTimer.Tick += (_, _) => ScrubTick();
        _spectrumService = new SpectrumService(_output);
        Spectrum.Timing = _timing;
        _spectrumTimer = new SpectrumClock(Dispatcher, _settings.SpectrumFps, _settings.VisualizerPriority, () =>
        {
            _spectrumService.GetBands(_bandBuffer);
            _timing.Tick(_spectrumService.FrameTimestamp);
            Spectrum.SetLevels(_bandBuffer, _spectrumService.RawBass);
            UpdateSpectrumStatus();
        });

        _output.StateChanged += QueueAudioRefresh;
        _mic.StateChanged += QueueAudioRefresh;
        _output.DeviceListChanged += _ => QueueDevicesRefresh();
        _mic.DeviceListChanged += _ => QueueDevicesRefresh();
        _media.StateChanged += QueueMediaRefresh;
        _media.ThumbnailChanged += QueueCover;
        _hotkeys.HotkeyPressed += OnHotkey;

        FillDevices();
        UpdateOutputUi();
        UpdateMicUi();
        UpdateMediaUi();
        Topmost = _settings.Topmost;
        TopmostCheck.IsChecked = Topmost;
        AutoStartCheck.IsChecked = ReadAutoStart();
        var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version
            ?? System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        // Показываем все 4 части, если есть ревизия (1.2.9.1), иначе 3 (1.2.9).
        VersionText.Text = version is null
            ? "SoundDock"
            : version.Revision > 0
                ? $"SoundDock {version.Major}.{version.Minor}.{version.Build}.{version.Revision}"
                : $"SoundDock {version.Major}.{version.Minor}.{version.Build}";
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        _updateTimer.Tick += async (_, _) => await CheckUpdatesAsync();
        Loaded += async (_, _) =>
        {
            _updateTimer.Start();
            await CheckUpdatesAsync();
        };
        HotkeyToggle.IsChecked = _settings.HotkeysExpanded;
        HotkeyFields.Visibility = _settings.HotkeysExpanded ? Visibility.Visible : Visibility.Collapsed;
        MicHotkeyBox.Text = _settings.MicHotkey;
        MuteHotkeyBox.Text = _settings.MuteHotkey;
        SetExpanded(_settings.IsExpanded, animate: false, save: false);

        if (_settings.WindowLeft is double left && _settings.WindowTop is double top
            && double.IsFinite(left) && double.IsFinite(top))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _updateDepth--;
        SourceInitialized += (_, _) =>
        {
            _hotkeys.Attach(this);
            RegisterSavedHotkeys();
        };
        Loaded += (_, _) => MakePositionVisible();
        IsVisibleChanged += (_, _) =>
        {
            if (_disposed) return;
            if (IsVisible)
            {
                _micTimer.Start();
                _mediaTimer.Start();
                UpdateSpectrumActivity();
                UpdateOutputUi();
                UpdateMicUi();
                UpdateMediaUi();
            }
            else
            {
                _appearance?.Close();
                _micTimer.Stop();
                _mediaTimer.Stop();
                UpdateSpectrumActivity();
            }
        };
        Closing += OnClosing;
        _media.Init();
    }

    private void UpdateUi(Action update)
    {
        _updateDepth++;
        try { update(); }
        finally { _updateDepth--; }
    }

    private void QueueAudioRefresh()
    {
        if (Interlocked.Exchange(ref _audioRefreshQueued, 1) != 0) return;
        PostUi(() =>
        {
            Interlocked.Exchange(ref _audioRefreshQueued, 0);
            UpdateOutputUi();
            UpdateMicUi();
        });
    }

    private void QueueDevicesRefresh()
    {
        if (Interlocked.Exchange(ref _devicesRefreshQueued, 1) != 0) return;
        PostUi(() =>
        {
            Interlocked.Exchange(ref _devicesRefreshQueued, 0);
            FillDevices();
            UpdateOutputUi();
            UpdateMicUi();
            UpdateSpectrumActivity();
        });
    }

    private void QueueMediaRefresh()
    {
        if (Interlocked.Exchange(ref _mediaRefreshQueued, 1) != 0) return;
        PostUi(() =>
        {
            Interlocked.Exchange(ref _mediaRefreshQueued, 0);
            UpdateMediaUi();
        });
    }

    private void PostUi(Action action)
    {
        if (_disposed || Dispatcher.HasShutdownStarted) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (!_disposed) action();
        }));
    }

    private void FillDevices() => UpdateUi(() =>
    {
        var outputs = _output.GetDevices();
        var microphones = _mic.GetDevices();
        FillAudioCombo(OutDevCombo, outputs, _output.DeviceId);
        FillAudioCombo(MicDevCombo, microphones, _mic.DeviceId);
    });

    private void FillAudioCombo(System.Windows.Controls.ComboBox combo,
        List<AudioDeviceItem> devices, string currentId)
    {
        var items = devices.Select(d => new SelectionItem(d.Id, d.Name)).ToList();
        SetComboSelection(combo, items, currentId);
        combo.IsEnabled = items.Count > 0;
        var current = devices.FirstOrDefault(d => d.Id == currentId)?.Name ?? "Нет активного устройства";
        combo.ToolTip = combo == OutDevCombo
            ? $"Выберите устройство воспроизведения по умолчанию в Windows. Сейчас — {current}"
            : $"Выберите микрофон по умолчанию в Windows. Сейчас — {current}";
    }

    private static void SetComboSelection(System.Windows.Controls.ComboBox combo,
        List<SelectionItem> items, string selectedId)
    {
        if (combo.ItemsSource is not List<SelectionItem> previous || !previous.SequenceEqual(items))
            combo.ItemsSource = items;
        if ((combo.SelectedItem as SelectionItem)?.Id != selectedId)
            combo.SelectedItem = ((IEnumerable<SelectionItem>)combo.ItemsSource)
                .FirstOrDefault(item => item.Id == selectedId);
    }

    private void OutDevCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Updating || OutDevCombo.SelectedItem is not SelectionItem item) return;
        _output.TrySetDefaultDevice(item.Id, out string error);
        DeviceStatus.Text = error;
        SettingsService.Save(_settings);
        QueueDevicesRefresh();
    }

    private void MicDevCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Updating || MicDevCombo.SelectedItem is not SelectionItem item) return;
        _mic.TrySetDefaultDevice(item.Id, out string error);
        DeviceStatus.Text = error;
        SettingsService.Save(_settings);
        QueueDevicesRefresh();
    }

    private void UpdateOutputUi() => UpdateUi(() =>
    {
        bool available = _output.IsAvailable;
        MuteBtn.IsEnabled = VolumeSlider.IsEnabled = available;
        double percentage = Math.Clamp(_output.Volume * 100, 0, 100);
        if (!VolumeSlider.IsMouseCaptureWithin) VolumeSlider.Value = percentage;
        VolText.Text = available ? $"{VolumeSlider.Value:0}%" : "—";
        bool muted = _output.IsMuted;
        SpeakerWave1.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        SpeakerWave2.Visibility = muted ? Visibility.Collapsed : Visibility.Visible;
        SpeakerSlash.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        MuteBtn.ToolTip = available
            ? (muted ? "Включить звук" : "Выключить звук") + $" · {_output.DeviceName}"
            : "Нет устройства вывода";
        MuteBtn.Foreground = BrushResource(muted ? "Danger" : "Text");
        OutputDeviceText.Text = available ? "Выход" : "Нет выхода";
    });

    private void MuteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!Updating && _output.IsAvailable) _output.ToggleMute();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Updating || VolText == null || !_output.IsAvailable) return;
        VolText.Text = $"{e.NewValue:0}%";
        _output.SetVolume((float)(e.NewValue / 100));
    }

    private void UpdateMicUi() => UpdateUi(() =>
    {
        bool available = _mic.IsAvailable;
        bool muted = _mic.IsMuted;
        MicBtn.IsEnabled = SensSlider.IsEnabled = available;
        MicBtn.IsChecked = available && muted;
        MicSlash.Visibility = muted ? Visibility.Visible : Visibility.Collapsed;
        MicBtn.ToolTip = available
            ? (muted ? "Включить микрофон" : "Выключить микрофон") + $" · {_mic.DeviceName}"
            : "Микрофон не найден";
        if (!available || muted)
        {
            _micVisualLevel = 0;
            MicLevelBar.BeginAnimation(WidthProperty, null);
            MicLevelBar.Width = 0;
        }
        MicDeviceText.Text = available ? "Микрофон" : "Нет микрофона";
        if (!SensSlider.IsMouseCaptureWithin)
            SensSlider.Value = Math.Clamp(_mic.Sensitivity * 100, 0, 100);
        SensText.Text = available ? $"{SensSlider.Value:0}%" : "—";
    });

    private void MicBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!Updating && _mic.IsAvailable) _mic.ToggleMicrophone();
    }

    private void SensSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Updating || SensText == null || !_mic.IsAvailable) return;
        SensText.Text = $"{e.NewValue:0}%";
        _mic.SetSensitivity((float)(e.NewValue / 100));
    }

    private void UpdateMicLevel()
    {
        if (!IsVisible || _disposed) return;
        bool live = _mic.IsAvailable && !_mic.IsMuted;
        double peak = live ? Math.Clamp(_mic.Level, 0, 1) : 0;
        // A logarithmic scale exposes quiet speech while retaining headroom for peaks.
        double target = peak > 0.001 ? Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1) : 0;
        _micVisualLevel = live
            ? _micVisualLevel + (target - _micVisualLevel) * (target > _micVisualLevel ? 0.8 : 0.4)
            : 0;
        if (_micVisualLevel < 0.005) _micVisualLevel = 0;
        double width = (MicLevelBar.Parent as FrameworkElement)?.ActualWidth ?? 0;
        double targetWidth = width * _micVisualLevel;
        if (live && SystemParameters.ClientAreaAnimation && Math.Abs(targetWidth - MicLevelBar.Width) > .1)
            MicLevelBar.BeginAnimation(WidthProperty, new DoubleAnimation(targetWidth, TimeSpan.FromMilliseconds(90)));
        else
        {
            MicLevelBar.BeginAnimation(WidthProperty, null);
            MicLevelBar.Width = targetWidth;
        }

    }

    private void UpdateSpectrumActivity()
    {
        if (_disposed) return;
        if (IsVisible)
        {
            _spectrumService.Rebind();
            _spectrumTimer.Start();
        }
        else
        {
            _spectrumTimer.Stop();
            _timing.Pause();
            _spectrumService.Stop();
            Array.Clear(_bandBuffer);
            Spectrum.Reset();
            SpectrumStatusRow.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSpectrumStatus()
    {
        string status = _spectrumService.StatusText;
        bool copied = Environment.TickCount64 < _diagnosticsCopiedUntil;
        if (copied && string.IsNullOrEmpty(status)) status = "Сведения скопированы";
        if (SpectrumStatusText.Text != status)
        {
            SpectrumStatusText.Text = status;
            SpectrumStatusText.ToolTip = status;
        }
        var visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
        if (SpectrumStatusRow.Visibility != visibility)
        {
            SpectrumStatusRow.Visibility = visibility;
            if (visibility == Visibility.Visible)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(MakePositionVisible));
        }
        string label = copied ? "Скопировано" : "Диагностика";
        if (SpectrumDiagnosticsLabel.Text != label) SpectrumDiagnosticsLabel.Text = label;
    }

    private void CopySpectrumDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(_spectrumService.GetDiagnostics() + Environment.NewLine + _timing.Report(_spectrumTimer.Fps, _spectrumTimer.Priority));
            _diagnosticsCopiedUntil = Environment.TickCount64 + 2200;
            SpectrumDiagnosticsLabel.Text = "Скопировано";
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Не удалось скопировать диагностику: {ex.Message}",
                "SoundDock", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private System.Windows.Media.Brush BrushResource(string name) =>
        (System.Windows.Media.Brush)FindResource(name);

    private void UpdateMediaUi()
    {
        if ((_seekPending || _seekDragging || _seeking) && !SeekTargetStillCurrent()) CancelPendingSeek("update-ui");
        bool available = _media.HasSession;
        TitleText.Text = available ? (_media.Title is { Length: > 0 } title ? title : "Без названия")
                                   : "Нет активного плеера";
        ArtistText.Text = available ? _media.Artist ?? "" : "Запустите музыку или видео";
        TitleText.ToolTip = TitleText.Text;
        ArtistText.ToolTip = ArtistText.Text;
        PlayGlyph.Visibility = _media.IsPlaying ? Visibility.Collapsed : Visibility.Visible;
        PauseGlyph.Visibility = _media.IsPlaying ? Visibility.Visible : Visibility.Collapsed;
        PlayPauseBtn.IsEnabled = available && _media.CanPlayPause;
        PrevBtn.IsEnabled = available && _media.CanPrev;
        NextBtn.IsEnabled = available && _media.CanNext;
        if (!available) ResetCover();
        bool fullTimeline = available && _media.HasTimeline;
        bool elapsedOnly = available && !fullTimeline && _media.HasElapsed;
        TimelineRow.Visibility = available && (fullTimeline || _media.HasElapsed) ? Visibility.Visible : Visibility.Collapsed;
        SeekSlider.Visibility = fullTimeline ? Visibility.Visible : Visibility.Collapsed;
        DurText.Visibility = fullTimeline ? Visibility.Visible : Visibility.Collapsed;
        ElapsedLabel.Visibility = elapsedOnly ? Visibility.Visible : Visibility.Collapsed;
        SeekSlider.IsEnabled = _media.CanSeek;

        UpdateUi(() =>
        {
            var items = new List<SelectionItem> { new("", "Автоматически"), new("__system__", "Весь системный звук") };
            items.AddRange(_media.Sessions.Select(s => new SelectionItem(s.Id, s.Name)));
            string? preference = _media.SelectedSessionId ?? (_spectrumSystemWide ? "__system__" : null);
            SetComboSelection(MediaSessionCombo, items, preference ?? "");
        });

        // Автоматический режим: спектр привязан к приложению текущей медиасессии.
        if (!_spectrumSystemWide)
            _spectrumService.ProcessAumid = _media.CurrentSourceAppUserModelId;
        UpdateMediaPosition();
    }

    private void MediaSessionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Updating || MediaSessionCombo.SelectedItem is not SelectionItem item) return;
        CancelPendingSeek("combo-change");
        if (item.Id == "__system__")
        {
            // Весь системный звук: спектр уходит с медиасессии на эндпойнт.
            _spectrumSystemWide = true;
            _spectrumService.ProcessAumid = null;
            _media.SelectSession(null);
            return;
        }
        _spectrumSystemWide = false;
        _media.SelectSession(NullIfEmpty(item.Id));
        // Идентификаторы с суффиксом "#N" — различение дубликатов одного AUMID.
        int hash = item.Id.LastIndexOf('#');
        _spectrumService.ProcessAumid = item.Id.Length == 0 ? null : hash > 0 ? item.Id[..hash] : item.Id;
    }

    private void UpdateMediaPosition()
    {
        if (!IsVisible || !_media.HasSession) return;
        if (!_media.HasTimeline)
        {
            // Плеер не отдаёт длительность (стримы, голосовые Telegram, Яндекс): показываем только отсчёт.
            if (_media.Elapsed is { } elapsed)
                UpdateUi(() => PosText.Text = FormatTime(elapsed));
            return;
        }
        if (_media.Position is not { } position || _media.EndTime is not { } end) return;
        TimeSpan start = _media.StartTime ?? TimeSpan.Zero;
        TimeSpan min = _media.CanSeek ? _media.MinSeekTime ?? start : start;
        TimeSpan max = _media.CanSeek ? _media.MaxSeekTime ?? end : end;
        if (max <= min || end < start)
        {
            TimelineRow.Visibility = Visibility.Collapsed;
            return;
        }
        TimelineRow.Visibility = Visibility.Visible;
        if ((_seekPending || _seekDragging || _seeking) && !SeekTargetStillCurrent())
            CancelPendingSeek("position-stale");

        UpdateUi(() =>
        {
            DurText.Text = FormatTime(end - start);
            double span = (max - min).TotalSeconds;
            if (_seekPending || _seekDragging || _seeking)
            {
                PosText.Text = FormatTime(TimeSpan.FromSeconds(SeekSlider.Value) - start);
                return;
            }

            // Изменяем границы в безопасном порядке; Slider может склампить Value.
            SeekSlider.Minimum = Math.Min(SeekSlider.Minimum, min.TotalSeconds);
            SeekSlider.Maximum = max.TotalSeconds;
            SeekSlider.Minimum = min.TotalSeconds;
            SeekSlider.Value = Math.Clamp(position.TotalSeconds, min.TotalSeconds, max.TotalSeconds);
            PosText.Text = FormatTime(position - start);
        });
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}"
                                    : $"{time.Minutes}:{time.Seconds:D2}";
    }

    private async void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => await RunMediaCommand(_media.PlayPauseToggle);
    private async void PrevBtn_Click(object sender, RoutedEventArgs e) => await RunMediaCommand(_media.Prev);
    private async void NextBtn_Click(object sender, RoutedEventArgs e) => await RunMediaCommand(_media.Next);

    private async Task RunMediaCommand(Func<Task> command)
    {
        if (_disposed) return;
        try { await command(); }
        catch (Exception ex) { Trace.TraceWarning("SoundDock media command: {0}", ex.Message); }
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (Updating || !_media.CanSeek || _seekGestureInvalidated) return;
        if (_seekDragging && !SeekTargetStillCurrent())
        {
            CancelPendingSeek("drag-stale");
            return;
        }
        if (!_seekPending && !_seeking)
        {
            _seekSessionId = _media.CurrentSessionId;
            _seekMediaVersion = _media.MediaVersion;
        }
        _seekPending = true;
        PosText.Text = FormatTime(TimeSpan.FromSeconds(e.NewValue) - (_media.StartTime ?? TimeSpan.Zero));
        _seekTimer.Stop();
        if (!_seekDragging && !_seeking) _seekTimer.Start();
    }

    private void SeekSlider_DragStarted(object sender, RoutedEventArgs e)
    {
        if (Updating || !_media.CanSeek) return;
        Trace.WriteLine($"[GESTURE] drag-start value={SeekSlider.Value:F2} ver={_media.MediaVersion} sess={_media.CurrentSessionId}");
        _seekGestureInvalidated = false;
        _seekDragging = true;
        _seekTimer.Stop();
        _seekSessionId = _media.CurrentSessionId;
        _seekMediaVersion = _media.MediaVersion;
        // Живая перемотка: звук следует за слайдером, пока палец/курсор зажат.
        _scrubLastValue = SeekSlider.Value;
        _scrubTimer.Start();
    }

    private void SeekSlider_Dragged(object sender, RoutedEventArgs e)
    {
        Trace.WriteLine($"[GESTURE] drag-complete value={SeekSlider.Value:F2} invalidated={_seekGestureInvalidated} pending={_seekPending}");
        _seekDragging = false;
        _scrubTimer.Stop();
        if (_seekGestureInvalidated)
        {
            _seekGestureInvalidated = false;
            _seekPending = false;
            UpdateMediaPosition();
            return;
        }
        if (_seekPending && !_seeking) _seekTimer.Start();
    }

    // Периодический seek во время перетаскивания: плеер flush-ит буфер на
    // каждый вызов, звук «скребётся» за слайдером. Порог 0.75 с — чтобы не
    // дёргать плеер на микро-смещениях.
    private void ScrubTick()
    {
        if (!_seekDragging || !SeekTargetStillCurrent()) return;
        var value = SeekSlider.Value;
        if (Math.Abs(value - _scrubLastValue) < 0.75) return;
        _scrubLastValue = value;
        _ = _media.SeekScrub(value);
    }

    private bool SeekTargetStillCurrent() =>
        _seekSessionId == _media.CurrentSessionId && _seekMediaVersion == _media.MediaVersion;

    private void CancelPendingSeek(string reason = "")
    {
        Trace.WriteLine($"[GESTURE] cancel reason={reason} pending={_seekPending} dragging={_seekDragging} " +
                        $"seeking={_seeking} invalidated={_seekGestureInvalidated} slider={SeekSlider.Value:F2}");
        _seekTimer.Stop();
        _scrubTimer.Stop();
        _seekPending = false;
        if (_seekDragging) _seekGestureInvalidated = true;
    }

    private async Task CommitSeekAsync()
    {
        _seekTimer.Stop();
        if (_seeking || !_seekPending || _seekDragging) return;
        if (!_media.CanSeek || !SeekTargetStillCurrent())
        {
            CancelPendingSeek("commit-stale");
            return;
        }
        _seekPending = false;
        _seeking = true;
        Trace.WriteLine($"[GESTURE] commit value={SeekSlider.Value:F2}");
        try { await _media.Seek(SeekSlider.Value); }
        catch (Exception ex) { Trace.TraceWarning("SoundDock seek: {0}", ex.Message); }
        finally
        {
            _seeking = false;
            if (!_disposed)
            {
                if (_seekPending && !_seekDragging) _seekTimer.Start();
                else UpdateMediaPosition();
            }
        }
    }

    private void QueueCover(IRandomAccessStreamReference? thumb)
    {
        int version = Interlocked.Increment(ref _coverVersion);
        PostUi(() => _ = LoadCoverAsync(thumb, version));
    }

    private async Task LoadCoverAsync(IRandomAccessStreamReference? thumb, int version)
    {
        if (_disposed || version != _coverVersion) return;
        if (thumb == null) { ResetCover(); return; }
        try
        {
            using var stream = await thumb.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 16 * 1024 * 1024)
                throw new InvalidDataException("Недопустимый размер обложки.");
            using var input = stream.AsStreamForRead();
            using var memory = new MemoryStream();
            await input.CopyToAsync(memory);
            var bytes = memory.ToArray();
            // Идентичные байты обложки — не декодируем и не перезапускаем fade.
            if (_lastCoverBytes != null && _lastCoverBytes.AsSpan().SequenceEqual(bytes)) return;
            _lastCoverBytes = bytes;
            memory.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = memory;
            bitmap.DecodePixelWidth = 128;
            bitmap.EndInit();
            bitmap.Freeze();

            if (_disposed || version != _coverVersion) return;
            CoverImage.Source = bitmap;
            CoverImage.Visibility = Visibility.Visible;
            NoCoverIcon.Visibility = Visibility.Collapsed;
            ApplyAccentFromCover(bitmap);
            if (SystemParameters.ClientAreaAnimation)
            {
                var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
                { FillBehavior = FillBehavior.Stop };
                CoverImage.BeginAnimation(OpacityProperty, fade);
            }
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("SoundDock cover: {0}", ex.Message);
            if (!_disposed && version == _coverVersion) ResetCover();
        }
    }

    private void ResetCover()
    {
        _lastCoverBytes = null;
        CoverImage.BeginAnimation(OpacityProperty, null);
        CoverImage.Source = null;
        CoverImage.Visibility = Visibility.Collapsed;
        NoCoverIcon.Visibility = Visibility.Visible;
        ResetAccent();
    }

    private static readonly MediaColor DefaultAccent = MediaColor.FromRgb(0xBA, 0x81, 0xFF);

    private void ResetAccent() => SetAccentResources(DefaultAccent);

    /// <summary>Заменяет ресурсы акцента целиком: кисть в ресурсах может быть frozen, мутируем только через новый экземпляр.</summary>
    private void SetAccentResources(MediaColor accent)
    {
        // Keep the cover tint subtle so that controls stay readable on dark artwork.
        Resources["RingBrush"] = new SolidColorBrush(MediaColor.FromRgb(
            (byte)((3 * DefaultAccent.R + accent.R) / 4),
            (byte)((3 * DefaultAccent.G + accent.G) / 4),
            (byte)((3 * DefaultAccent.B + accent.B) / 4)));
    }

    /// <summary>Оттенок → HSL, светлота сдвинута на dl; насыщенность сохранена.</summary>
    private static MediaColor ShiftLightness(MediaColor c, double dl)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, d = max - min;
        double s = d <= 0.0001 ? 0 : d / (1 - Math.Abs(2 * l - 1));
        double h;
        if (d <= 0.0001) h = 0;
        else if (max == r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
        else if (max == g) h = ((b - r) / d + 2) / 6;
        else h = ((r - g) / d + 4) / 6;
        l = Math.Clamp(l + dl, 0.1, 0.92);
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        double Channel(double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6;
            return p;
        }
        return MediaColor.FromRgb(
            (byte)Math.Round(Channel(h + 1.0 / 3.0) * 255),
            (byte)Math.Round(Channel(h) * 255),
            (byte)Math.Round(Channel(h - 1.0 / 3.0) * 255));
    }

    /// <summary>
    /// Живой акцент из обложки: доминирующий насыщенный оттенок → HSL-подсветка до живого цвета.
    /// Серые/тёмные обложки оставляют цвет по умолчанию.
    /// </summary>
    private void ApplyAccentFromCover(BitmapSource bitmap)
    {
        try
        {
            int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
            int stride = width * 4;
            var pixels = new byte[stride * height];
            bitmap.CopyPixels(pixels, stride, 0);
            var counts = new int[12];
            var sums = new long[12, 3];
            for (int y = 0; y < height; y += 2)
            {
                int row = y * stride;
                for (int x = 0; x < width; x += 2)
                {
                    int i = row + x * 4;
                    byte b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                    if (pixels[i + 3] < 128) continue;
                    int max = Math.Max(r, Math.Max(g, b));
                    int min = Math.Min(r, Math.Min(g, b));
                    if (max < 36 || max - min < 32) continue; // серые — не акцент; тёмные берём, они тоже красятся
                    int d = max - min;
                    int h = max == r ? ((g - b) * 60 / d + 360) % 360
                          : max == g ? ((b - r) * 60 / d + 120) % 360
                                     : ((r - g) * 60 / d + 240) % 360;
                    int bucket = h / 30;
                    counts[bucket]++;
                    sums[bucket, 0] += r; sums[bucket, 1] += g; sums[bucket, 2] += b;
                }
            }
            int best = -1;
            for (int k = 0; k < 12; k++)
                if (counts[k] > 0 && (best < 0 || counts[k] > counts[best])) best = k;
            MediaColor accent = best < 0
                ? MediaColor.FromRgb(0xBA, 0x81, 0xFF)
                : ToVividAccent(MediaColor.FromRgb(
                    (byte)(sums[best, 0] / counts[best]),
                    (byte)(sums[best, 1] / counts[best]),
                    (byte)(sums[best, 2] / counts[best])));
            SetAccentResources(accent);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("SoundDock accent: {0}", ex.Message);
        }
    }

    /// <summary>Средний цвет оттенка → HSL с насыщенностью 0.55–0.85 и светлотой 0.55–0.68: видно на тёмном фоне.</summary>
    private static MediaColor ToVividAccent(MediaColor c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, d = max - min;
        double s = d <= 0.0001 ? 0 : d / (1 - Math.Abs(2 * l - 1));
        double h;
        if (d <= 0.0001) h = 0;
        else if (max == r) h = ((g - b) / d + (g < b ? 6 : 0)) / 6;
        else if (max == g) h = ((b - r) / d + 2) / 6;
        else h = ((r - g) / d + 4) / 6;
        s = Math.Clamp(s, 0.55, 0.85);
        l = Math.Clamp(l, 0.55, 0.68);
        if (Math.Abs(s) < 0.0001)
            return MediaColor.FromRgb((byte)(l * 255), (byte)(l * 255), (byte)(l * 255));
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s;
        double p = 2 * l - q;
        double Channel(double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1.0 / 6.0) return p + (q - p) * 6 * t;
            if (t < 0.5) return q;
            if (t < 2.0 / 3.0) return p + (q - p) * (2.0 / 3.0 - t) * 6;
            return p;
        }
        return MediaColor.FromRgb(
            (byte)Math.Round(Channel(h + 1.0 / 3.0) * 255),
            (byte)Math.Round(Channel(h) * 255),
            (byte)Math.Round(Channel(h - 1.0 / 3.0) * 255));
    }

    private AppearanceWindow? _appearance;

    private void Appearance_Click(object sender, RoutedEventArgs e)
    {
        if (_appearance == null)
        {
            _appearance = new AppearanceWindow(_settings, Spectrum, _spectrumTimer.Configure) { Owner = this, Left = Left, Top = Top };
            _appearance.Closed += (_, _) => _appearance = null;
            _appearance.Show();
        }
        else _appearance.Activate();
    }

    private void HeaderBar_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        if (e.OriginalSource is DependencyObject source)
        {
            while (source != HeaderBar)
            {
                if (source is System.Windows.Controls.Primitives.ButtonBase) return;
                source = System.Windows.Media.VisualTreeHelper.GetParent(source);
                if (source == null) break;
            }
        }
        try { DragMove(); }
        catch (InvalidOperationException) { return; }
        SavePosition();
        SettingsService.Save(_settings);
    }

    private void ExpandBtn_Click(object sender, RoutedEventArgs e) => SetExpanded(!_expanded, animate: true, save: true);

    private void SetExpanded(bool expanded, bool animate, bool save)
    {
        _expanded = expanded;
        ExpandedPanel.BeginAnimation(OpacityProperty, null);
        ExpandedPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ExpandBtn.Content = expanded ? "\uE70E" : "\uE70D";
        ExpandBtn.ToolTip = expanded ? "Компактный режим" : "Расширенный режим";
        UpdateSpectrumActivity();
        if (expanded && animate && SystemParameters.ClientAreaAnimation)
            ExpandedPanel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { FillBehavior = FillBehavior.Stop });
        if (save)
        {
            _settings.IsExpanded = expanded;
            SettingsService.Save(_settings);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(MakePositionVisible));
        }
    }

    private void MakePositionVisible()
    {
        if (!IsVisible || _disposed || !double.IsFinite(Left) || !double.IsFinite(Top)) return;
        double minLeft = SystemParameters.VirtualScreenLeft;
        double minTop = SystemParameters.VirtualScreenTop;
        double maxLeft = minLeft + SystemParameters.VirtualScreenWidth - ActualWidth;
        double maxTop = minTop + SystemParameters.VirtualScreenHeight - ActualHeight;
        Left = Math.Clamp(Left, minLeft, Math.Max(minLeft, maxLeft));
        Top = Math.Clamp(Top, minTop, Math.Max(minTop, maxTop));
    }

    private void TrayBtn_Click(object sender, RoutedEventArgs e)
    {
        SavePosition();
        SettingsService.Save(_settings);
        HideToTrayRequested?.Invoke();
    }

    private void TopmostCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (Updating) return;
        Topmost = _settings.Topmost = TopmostCheck.IsChecked == true;
        SettingsService.Save(_settings);
    }

    private const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private bool ReadAutoStart()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunPath);
            return key?.GetValue("SoundDock") is string value && !string.IsNullOrWhiteSpace(value);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("SoundDock autostart read: {0}", ex.Message);
            return _settings.AutoStart;
        }
    }

    private void AutoStartCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (Updating) return;
        bool enable = AutoStartCheck.IsChecked == true;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunPath);
            if (enable)
            {
                string path = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден путь программы.");
                key.SetValue("SoundDock", $"\"{path}\"", RegistryValueKind.String);
            }
            else key.DeleteValue("SoundDock", throwOnMissingValue: false);
            _settings.AutoStart = enable;
            SettingsService.Save(_settings);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("SoundDock autostart: {0}", ex.Message);
            UpdateUi(() => AutoStartCheck.IsChecked = ReadAutoStart());
            System.Windows.MessageBox.Show("Не удалось изменить автозапуск.", "SoundDock",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RegisterSavedHotkeys()
    {
        bool mic = _hotkeys.Register(_settings.MicHotkey, out _micHotkeyId);
        bool mute = _hotkeys.Register(_settings.MuteHotkey, out _muteHotkeyId);
        HotkeyStatus.Text = mic && mute ? "" : "Одна из клавиш недоступна.";
    }

    private void HotkeyToggle_Click(object sender, RoutedEventArgs e)
    {
        bool expanded = HotkeyToggle.IsChecked == true;
        HotkeyFields.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        _settings.HotkeysExpanded = expanded;
        SettingsService.Save(_settings);
        if (expanded) Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(MakePositionVisible));
    }

    private void ApplyHotkeys_Click(object sender, RoutedEventArgs e)
    {
        string mic = MicHotkeyBox.Text.Trim();
        string mute = MuteHotkeyBox.Text.Trim();
        if (!HotkeyParser.TryParse(mic, out uint micMods, out uint micKey)
            || !HotkeyParser.TryParse(mute, out uint muteMods, out uint muteKey)
            || (micMods == muteMods && micKey == muteKey))
        {
            HotkeyStatus.Text = "Укажите две разные комбинации (например Ctrl+Alt+F11).";
            return;
        }

        _hotkeys.Unregister(_micHotkeyId);
        _hotkeys.Unregister(_muteHotkeyId);
        bool micOk = _hotkeys.Register(mic, out _micHotkeyId);
        bool muteOk = _hotkeys.Register(mute, out _muteHotkeyId);
        if (!micOk || !muteOk)
        {
            _hotkeys.Unregister(_micHotkeyId);
            _hotkeys.Unregister(_muteHotkeyId);
            RegisterSavedHotkeys();
            HotkeyStatus.Text = "Комбинация занята. Проверьте прежние клавиши.";
            return;
        }

        _settings.MicHotkey = mic;
        _settings.MuteHotkey = mute;
        SettingsService.Save(_settings);
        HotkeyStatus.Text = "Горячие клавиши сохранены.";
    }

    private void OnHotkey(uint id)
    {
        if (_disposed) return;
        if ((int)id == _micHotkeyId && _mic.IsAvailable) _mic.ToggleMicrophone();
        else if ((int)id == _muteHotkeyId && _output.IsAvailable) _output.ToggleMute();
    }

    private void SavePosition()
    {
        if (double.IsFinite(Left) && double.IsFinite(Top))
        {
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
        }
    }

    private async void CheckUpdatesMenu_Click(object sender, RoutedEventArgs e)
    {
        await CheckUpdatesAsync();
    }

    private async Task CheckUpdatesAsync()
    {
        if (_updateBusy || _disposed) return;
        _availableUpdate = null;
        HeaderUpdateLink.Visibility = Visibility.Collapsed;
        string manifestUrl = string.IsNullOrWhiteSpace(_settings.UpdateManifestUrl)
            ? UpdateService.DefaultManifestUrl : _settings.UpdateManifestUrl;
        System.Diagnostics.Trace.WriteLine($"[update] check start url={manifestUrl}");
        _updateBusy = true;
        try
        {
            _availableUpdate = await UpdateService.CheckAsync(manifestUrl, _updateCancellation.Token);
            System.Diagnostics.Trace.WriteLine($"[update] check result={_availableUpdate?.Version.ToString() ?? "нет обновления"}");
            if (_disposed) return;
            if (_availableUpdate is not null)
            {
                HeaderUpdateLink.Content = $"Обновление {_availableUpdate.Version}";
                HeaderUpdateLink.ToolTip = $"Доступна версия {_availableUpdate.Version} — нажмите для установки";
                HeaderUpdateLink.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[update] check FAIL: {ex}");
            if (!_disposed) HeaderUpdateLink.ToolTip = $"Проверка не удалась: {ex.Message}";
        }
        finally
        {
            _updateBusy = false;
        }
    }

    private async void UpdateInstall_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is null || _disposed) return;
        _updateBusy = true;
        System.Diagnostics.Trace.WriteLine($"[update] install start {_availableUpdate.Version} url={_availableUpdate.DownloadUrl}");
        HeaderUpdateLink.Visibility = Visibility.Collapsed;
        ShowUpdateHud(true);
        var progress = new Progress<UpdateProgress>(OnUpdateProgress);
        try
        {
            await UpdateService.InstallAsync(_availableUpdate, progress, _updateCancellation.Token);
            if (_disposed) return;
            PrepareForExit();
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"[update] install FAIL: {ex}");
            if (!_disposed)
            {
                HeaderUpdateLink.ToolTip = $"Обновление не установлено: {ex.Message}";
                HeaderUpdateLink.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            ShowUpdateHud(false);
            _updateBusy = false;
        }
    }

    private bool _hudIndeterminate;
    private Storyboard? _hudSweep;

    private void ShowUpdateHud(bool visible)
    {
        HudOverlay.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            _hudIndeterminate = true;
            HudFill.BeginAnimation(Border.WidthProperty, null);
            HudFill.Width = 0;
            HudText.Text = "Подготовка обновления…";
            UpdateHudSweep();
        }
        else
        {
            _hudSweep?.Stop();
        }
    }

    // Плавный sweep-градиент для фаз без известного прогресса
    private void UpdateHudSweep()
    {
        _hudSweep?.Stop();
        double track = HudTrack.ActualWidth;
        if (!_hudIndeterminate || track <= 0)
        {
            HudSweep.Visibility = Visibility.Collapsed;
            return;
        }
        double sweep = Math.Max(60, track * 0.3);
        HudSweep.Width = sweep;
        HudSweep.Visibility = Visibility.Visible;
        Canvas.SetLeft(HudSweep, -sweep);
        var move = new DoubleAnimation(-sweep, track + sweep, TimeSpan.FromMilliseconds(1500))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        Storyboard.SetTarget(move, HudSweep);
        Storyboard.SetTargetProperty(move, new PropertyPath("(Canvas.Left)"));
        _hudSweep = new Storyboard();
        _hudSweep.Children.Add(move);
        _hudSweep.Begin(HudCanvas);
    }

    // Доводка determinate-полосы с плавной анимацией
    private void SetHudProgress(double percent)
    {
        double track = HudTrack.ActualWidth;
        if (track <= 0) return;
        if (_hudIndeterminate)
        {
            _hudIndeterminate = false;
            HudSweep.Visibility = Visibility.Collapsed;
            _hudSweep?.Stop();
        }
        double target = track * Math.Clamp(percent / 100.0, 0, 1);
        var fill = new DoubleAnimation(target, new Duration(TimeSpan.FromMilliseconds(300)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        HudFill.BeginAnimation(Border.WidthProperty, fill);
    }

    private void HudTrack_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_hudIndeterminate) UpdateHudSweep();
    }

    private void OnUpdateProgress(UpdateProgress progress)
    {
        if (_disposed) return;
        switch (progress.Phase)
        {
            case UpdatePhase.Downloading:
                long total = progress.Total ?? 0;
                if (total > 0)
                    SetHudProgress(Math.Min(100, progress.Received * 100.0 / total));
                else if (!_hudIndeterminate)
                {
                    _hudIndeterminate = true;
                    HudFill.BeginAnimation(Border.WidthProperty, null);
                    UpdateHudSweep();
                }
                HudText.Text = _availableUpdate is null
                    ? $"Загрузка… {FormatBytes(progress.Received)}"
                    : total > 0
                        ? $"Загрузка {_availableUpdate.Version}… {FormatBytes(progress.Received)} из {FormatBytes(total)}"
                        : $"Загрузка {_availableUpdate.Version}… {FormatBytes(progress.Received)}";
                break;
            case UpdatePhase.Verifying:
            case UpdatePhase.Extracting:
            case UpdatePhase.Installing:
                if (!_hudIndeterminate)
                {
                    _hudIndeterminate = true;
                    HudFill.BeginAnimation(Border.WidthProperty, null);
                    UpdateHudSweep();
                }
                HudText.Text = progress.Phase switch
                {
                    UpdatePhase.Verifying => "Проверка архива…",
                    UpdatePhase.Extracting => "Распаковка…",
                    _ => "Установка и перезапуск…",
                };
                break;
        }
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.#} МБ"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.#} КБ"
        : $"{bytes} Б";

    public void PrepareForExit() => _allowClose = true;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            SavePosition();
            SettingsService.Save(_settings);
            HideToTrayRequested?.Invoke();
            return;
        }
        if (_disposed) return;
        SavePosition();
        SettingsService.Save(_settings);
        _disposed = true;
        Interlocked.Increment(ref _coverVersion);
        _micTimer.Stop();
        _mediaTimer.Stop();
        _seekTimer.Stop();
        _scrubTimer.Stop();
        _spectrumTimer.Dispose();
        _updateTimer.Stop();
        _updateCancellation.Cancel();
        _hotkeys.Dispose();
        _media.Dispose();
        _spectrumService.Dispose();
        _output.Dispose();
        _mic.Dispose();
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;
    public sealed record SelectionItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }
}
