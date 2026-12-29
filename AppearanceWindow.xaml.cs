using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using SoundDock.Controls;
using SoundDock.Services;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using TextBlock = System.Windows.Controls.TextBlock;
using Slider = System.Windows.Controls.Slider;

using Brushes = System.Windows.Media.Brushes;
using MessageBox = System.Windows.MessageBox;
using Grid = System.Windows.Controls.Grid;
using ColumnDefinition = System.Windows.Controls.ColumnDefinition;

namespace SoundDock;

public partial class AppearanceWindow : Window
{
    private readonly AppSettings _settings;
    private readonly SpectrumBar _player;
    private readonly List<SpectrumStyle> _custom;
    private readonly Button[] _swatches = new Button[5];
    private readonly TextBox[] _hex = new TextBox[5];
    private readonly List<Slider> _sliders = [];
    private SpectrumStyle _draft;
    private bool _loading;
    private readonly Action<int, SpectrumPriority>? _changeRate;
    private int _rate;
    private SpectrumPriority _priority;
    private ProcessPriorityClass _windowsPriority;
    private readonly float[] _sample;


    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;

        const int captionColor = 35, textColor = 36;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var color = ((SolidColorBrush)Background).Color;
        int caption = color.R | (color.G << 8) | (color.B << 16);
        int text = 0xFFECEF;
        DwmSetWindowAttribute(hwnd, captionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, textColor, ref text, sizeof(int));
    }

    public AppearanceWindow(AppSettings settings, SpectrumBar player, Action<int, SpectrumPriority>? changeRate = null)
    {
        InitializeComponent();
        Loaded += PlaceBesidePlayer;
        _settings = settings;
        _changeRate = changeRate;
        _rate = settings.SpectrumFps;
        _priority = settings.VisualizerPriority;
        _windowsPriority = settings.WindowsPriority;
        using var process = Process.GetCurrentProcess();
        if (process.PriorityClass != _windowsPriority)
            Error.Text = $"Сейчас в Windows — {process.PriorityClass}. Нажмите «Применить», чтобы вернуть выбранный приоритет.";
        WindowsPriorities.SelectedValuePath = PriorityOptions.SelectedValuePath = "Tag";
        FrameRates.SelectedValuePath = "Content";
        WindowsPriorities.SelectedValue = _windowsPriority.ToString();
        PriorityOptions.SelectedValue = _priority.ToString();
        FrameRates.SelectedValue = _rate.ToString();
        _player = player;
        _draft = settings.Appearance;
        _custom = [.. settings.CustomStyles];
        foreach (var style in SpectrumStyle.Presets.Concat(_custom)) AddPreset(style);
        for (int i = 0; i < 5; i++) AddColor(i);
        AddSlider("Яркость линий", 0, 200, "Меняет яркость самих столбиков. При высоких значениях светлые оттенки могут стать белыми и потерять различия. Если на пиках сливаются цвета, вернитесь ближе к 100%.");
        AddSlider("Блик на верхушках", 0, 100, "Осветляет верхний край каждой линии. При 0% блик исчезает, при 100% верхушки стремятся к белому. Уменьшите, если на коротких линиях блик перекрывает основной цвет.");
        AddSlider("Ближнее свечение", 0, 200, "Управляет светом у краёв столбиков. При 0% ближний ореол исчезает. Если линии сливаются в одну полосу, сначала уменьшите это значение, затем радиус ореола.");
        AddSlider("Радиус ореола", 10, 200, "Определяет ширину размытия вокруг столбиков. Большой радиус смешивает соседние цвета и увеличивает объём вычислений. Если свечение теряет форму или движение дёргается, попробуйте уменьшить радиус.");
        AddSlider("Фоновое свечение", 0, 200, "Регулирует рассеянный свет за спектром. При 0% остаются линии и их ближний ореол. Если на насыщенных фрагментах название трека плохо читается, уменьшите яркость фона.");
        AddSlider("Высота подсветки", 10, 200, "Определяет, насколько высоко свет поднимается к обложке и названию трека. Если подсветка мешает читать текст, уменьшите высоту. При нулевом фоновом свечении эффект незаметен.");
        AddSlider("Насыщенность", 0, 200, "При 0% палитра становится серой, при 100% видны исходные цвета. Выше 100% оттенки становятся интенсивнее и могут потерять плавные переходы. Если видны резкие цветовые полосы, снизьте значение.");
        AddSlider("Чувствительность", 0, 200, "Меняет высоту столбиков при той же громкости музыки. При 0% спектр затихает, при 200% входные значения удваиваются. Если на громких фрагментах все линии одинаково высокие, уменьшите значение. Громкость воспроизведения и уровень микрофона сохраняются.");

        _sample = Enumerable.Range(0, SpectrumBar.Columns).Select(i =>
            (float)(.06 + .65 * Math.Exp(-i / 6.0) + .27 * Math.Exp(-Math.Pow((i - 37) / 5.0, 2))
            + .07 * Math.Pow(Math.Sin(i * 1.3), 2))).ToArray();
        SelectStyle(_draft);
    }

    private void PlaceBesidePlayer(object sender, RoutedEventArgs e)
    {
        if (Owner == null) return;

        const double gap = 14;
        var dpi = VisualTreeHelper.GetDpi(Owner);
        var handle = new System.Windows.Interop.WindowInteropHelper(Owner).Handle;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        double left = area.Left / dpi.DpiScaleX;
        double right = area.Right / dpi.DpiScaleX;
        double top = area.Top / dpi.DpiScaleY;
        double bottom = area.Bottom / dpi.DpiScaleY;
        double roomRight = right - Owner.Left - Owner.ActualWidth - gap;
        double roomLeft = Owner.Left - gap - left;
        MaxHeight = bottom - top;

        if (roomRight >= ActualWidth || roomLeft >= ActualWidth)
        {
            Left = roomRight >= ActualWidth ? Owner.Left + Owner.ActualWidth + gap
                                            : Owner.Left - gap - ActualWidth;
            Top = Math.Clamp(Owner.Top, top, Math.Max(top, bottom - ActualHeight));
            return;
        }

        // On narrow screens leave the spectrum visible and scroll the settings.
        var spectrumTop = _player.PointToScreen(new System.Windows.Point(0, 0)).Y / dpi.DpiScaleY;
        double below = spectrumTop + _player.ActualHeight + gap;
        double above = spectrumTop - gap;
        Left = Math.Clamp(Owner.Left, left, Math.Max(left, right - ActualWidth));
        if (bottom - below >= above - top)
        {
            MaxHeight = bottom - below;
            Top = below;
        }
        else
        {
            MaxHeight = above - top;
            Top = above - Math.Min(ActualHeight, MaxHeight);
        }
    }

    private void Schedule_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_player == null) return;
        if (sender == WindowsPriorities)
        {
            _windowsPriority = Enum.Parse<ProcessPriorityClass>((string)WindowsPriorities.SelectedValue);
        }
        else
        {
            _rate = int.Parse((string)FrameRates.SelectedValue);
            _priority = Enum.Parse<SpectrumPriority>((string)PriorityOptions.SelectedValue);
            _changeRate?.Invoke(_rate, _priority);
        }
        UpdateCaption();
    }

    private void UpdateCaption()
    {
        bool modified = _windowsPriority != _settings.WindowsPriority
            || _rate != _settings.SpectrumFps || _priority != _settings.VisualizerPriority
            || !Matches(_draft, _settings.Appearance) || !_custom.SequenceEqual(_settings.CustomStyles);
        ShowCaption(modified ? " • изменено" : "");
    }

    private void ShowCaption(string status)
    {
        Current.Text = _draft.Name + status;
        Current.ToolTip = Current.Text;
    }

    private static bool Matches(SpectrumStyle a, SpectrumStyle b) =>
        a.Colors.SequenceEqual(b.Colors) && a with { Colors = b.Colors } == b;


    private static LinearGradientBrush Strip(SpectrumStyle style)
    {
        var brush = new LinearGradientBrush();
        var palette = style.Palette();
        for (int i = 0; i < palette.Length; i++)
            brush.GradientStops.Add(new GradientStop(style.AdjustSaturation(palette[i]), i / 4.0));
        return brush;
    }

    private void AddPreset(SpectrumStyle style)
    {
        bool custom = _custom.Contains(style);
        var card = new Grid { Margin = new Thickness(3) };
        var content = new System.Windows.Controls.StackPanel { Width = custom ? 144 : 178 };
        content.Children.Add(new TextBlock { Text = style.Name, TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new System.Windows.Controls.Border { Height = 4, Background = Strip(style),
            CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 5, 0, 0) });
        var button = new Button { Content = content, Tag = style, Margin = new Thickness(0, 0, custom ? 34 : 0, 0),
            Padding = new Thickness(6), ToolTip = $"Посмотреть палитру «{style.Name}». Нажмите «Применить», чтобы сохранить выбор." };
        button.Click += (_, _) => SelectStyle(style);
        card.Children.Add(button);
        if (custom)
        {
            var remove = new Button { Content = "\uE74D", ToolTip = "Удалить палитру «" + style.Name + "»",
                FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                Padding = new Thickness(0), Width = 30, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            System.Windows.Automation.AutomationProperties.SetName(remove, "Удалить палитру " + style.Name);
            remove.Click += (_, _) => DeletePreset(style, card);
            card.Children.Add(remove);
        }
        Presets.Children.Add(card);
    }

    private void DeletePreset(SpectrumStyle style, Grid card)
    {
        _custom.Remove(style);
        Presets.Children.Remove(card);
        if (_draft.Name == style.Name) SelectStyle(SpectrumStyle.Presets[0]);
        Error.Text = $"«{style.Name}» будет удалена после нажатия «Применить».";

    }

    private void AddColor(int index)
    {
        var cell = new System.Windows.Controls.StackPanel { Margin = new Thickness(3) };
        var swatch = _swatches[index] = new Button { Height = 26, ToolTip = $"Цвет {index + 1} из 5. Оттенки идут слева направо по спектру. Нажмите для выбора." };
        var hex = _hex[index] = new TextBox { MaxLength = 7, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0), ToolTip = "Введите цвет в формате #RRGGBB, например #B988FF." };
        System.Windows.Automation.AutomationProperties.SetName(swatch, $"Цвет {index + 1}");
        System.Windows.Automation.AutomationProperties.SetName(hex, $"HEX {index + 1}");
        swatch.Click += (_, _) =>
        {
            var c = _draft.Palette()[index];
            using var picker = new System.Windows.Forms.ColorDialog { FullOpen = true,
                Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B) };
            var owner = new System.Windows.Forms.NativeWindow();
            owner.AssignHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
            try
            {
                if (picker.ShowDialog(owner) == System.Windows.Forms.DialogResult.OK)
                    hex.Text = $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}";
            }
            finally { owner.ReleaseHandle(); }
        };
        hex.TextChanged += (_, _) => Edit();
        cell.Children.Add(swatch);
        cell.Children.Add(hex);
        Points.Children.Add(cell);
    }

    private void AddSlider(string title, int minimum, int maximum, string hint)
    {
        var row = new Grid { Height = 32, Background = Brushes.Transparent, ToolTip = hint };
        System.Windows.Controls.ToolTipService.SetShowDuration(row, 45000);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { ToolTip = hint, Minimum = minimum, Maximum = maximum, IsSnapToTickEnabled = true,
            TickFrequency = 1, Style = (Style)FindResource("SlimSlider"), IsMoveToPointEnabled = true };
        System.Windows.Automation.AutomationProperties.SetName(slider, title);
        var value = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right,
            Foreground = (SolidColorBrush)FindResource("Accent") };
        slider.ValueChanged += (_, _) =>
        {
            value.Text = $"{slider.Value:0}%";
            Edit();
        };
        value.Text = $"{minimum}%";
        System.Windows.Controls.ToolTipService.SetShowDuration(slider, 45000);
        _sliders.Add(slider);
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(label);
        row.Children.Add(slider);
        row.Children.Add(value);
        Adjustments.Children.Add(row);
    }

    private void SelectStyle(SpectrumStyle style)
    {
        _loading = true;
        _draft = style;
        for (int i = 0; i < 5; i++) _hex[i].Text = style.Colors[i];
        int[] values = [style.Brightness, style.Highlight, style.Glow, style.Radius, style.Background, style.Height, style.Saturation, style.Sensitivity];
        for (int i = 0; i < values.Length; i++) _sliders[i].Value = values[i];
        _loading = false;
        Edit();
    }

    private void Edit()
    {
        if (_loading) return;
        var colors = _hex.Select(box => box.Text.Trim().ToUpperInvariant()).Select(hex => hex.Length == 6 ? "#" + hex : hex).ToArray();
        bool valid = true;
        for (int i = 0; i < colors.Length; i++)
        {
            bool ok = SpectrumStyle.ValidHex(colors[i]);
            _hex[i].BorderBrush = ok ? Brushes.Transparent : Brushes.Salmon;
            valid &= ok;
        }
        ApplyButton.IsEnabled = SaveAs.IsEnabled = valid;
        Error.Text = valid ? "" : "Укажи шесть цифр HEX, например #9254FF.";
        if (!valid) { ShowCaption(" • проверь цвет"); return; }

        int Level(int i) => (int)_sliders[i].Value;
        _draft = new SpectrumStyle(_draft.Name, colors, Level(0), Level(1), Level(2), Level(3), Level(4), Level(5), _draft.EdgeDim, Level(6), Level(7));
        foreach (Grid card in Presets.Children)
        {
            var button = (Button)card.Children[0];
            var style = (SpectrumStyle)button.Tag;
            bool match = Matches(style, _draft);
            button.BorderBrush = match ? (SolidColorBrush)FindResource("Accent") : Brushes.Transparent;
        }
        UpdateCaption();
        Gradient.Background = Strip(_draft);
        var palette = _draft.Palette();
        for (int i = 0; i < 5; i++) _swatches[i].Background = new SolidColorBrush(palette[i]);
        Preview.ApplyStyle(_draft);
        Preview.Reset();
        for (int i = 0; i < 48; i++) Preview.SetLevels(_sample);
        _player.ApplyStyle(_draft);
    }

    private void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        Naming.Visibility = Visibility.Visible;
        StyleName.Text = "Моя палитра " + (_custom.Count + 1);
        StyleName.Focus();
        StyleName.SelectAll();
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!ApplyButton.IsEnabled) return;
        var name = StyleName.Text.Trim();
        if (name.Length == 0 || SpectrumStyle.Presets.Concat(_custom).Any(s => string.Equals(name, s.Name, StringComparison.OrdinalIgnoreCase)))
        {
            Error.Text = "Выбери уникальное название длиной до 40 символов.";
            return;
        }
        var copy = _draft with { Name = name };
        _custom.Add(copy);
        AddPreset(copy);
        SelectStyle(copy);
        Naming.Visibility = Visibility.Collapsed;
        Error.Text = "Нажми «Применить», чтобы сохранить палитры.";
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (Naming.IsVisible)
        {
            Add_Click(sender, e);
            if (Naming.IsVisible) return;
        }
        if (!ApplyButton.IsEnabled) return;
        if (!SettingsService.TrySetPriority(_windowsPriority, out var previousClass))
        {
            Error.Text = "Windows не применила приоритет. Выберите другой уровень.";
            return;
        }
        var previousWindows = _settings.WindowsPriority;
        _settings.WindowsPriority = _windowsPriority;
        int previousRate = _settings.SpectrumFps;
        var previousPriority = _settings.VisualizerPriority;
        _settings.VisualizerPriority = _priority;
        _settings.SpectrumFps = _rate;
        var previous = _settings.Appearance;
        var previousList = _settings.CustomStyles;
        _settings.Appearance = _draft;
        // The active draft and its named custom preset must survive a re-selection.
        var saved = new List<SpectrumStyle>(_custom);
        int index = saved.FindIndex(p => p.Name == _draft.Name);
        if (index >= 0) saved[index] = _draft;
        _settings.CustomStyles = saved;
        if (!SettingsService.Save(_settings))
        {
            _settings.WindowsPriority = previousWindows;
            _settings.SpectrumFps = previousRate;
            _settings.VisualizerPriority = previousPriority;
            _settings.Appearance = previous;
            _settings.CustomStyles = previousList;
            Error.Text = previousClass == _windowsPriority || SettingsService.TrySetPriority(previousClass, out _)
                ? "Не удалось записать настройки. Проверь доступ к папке SoundDock."
                : "Ошибка записи. Не удалось вернуть приоритет Windows.";
            return;
        }
        if (index >= 0 && !Matches(_custom[index], _draft))
        {
            _custom[index] = _draft;
            Presets.Children.Clear();
            foreach (var style in SpectrumStyle.Presets.Concat(_custom)) AddPreset(style);
            Edit();
        }
        ShowCaption("  ✓ Сохранено");
        Error.Text = "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _changeRate?.Invoke(_settings.SpectrumFps, _settings.VisualizerPriority);
        _player.ApplyStyle(_settings.Appearance);
        base.OnClosed(e);
    }
}
