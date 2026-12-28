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


    public AppearanceWindow(AppSettings settings, SpectrumBar player)
    {
        InitializeComponent();
        MaxHeight = SystemParameters.WorkArea.Height;
        _settings = settings;
        _player = player;
        _draft = settings.Appearance;
        _custom = [.. settings.CustomStyles];
        foreach (var style in SpectrumStyle.Presets.Concat(_custom)) AddPreset(style);
        for (int i = 0; i < 5; i++) AddColor(i);
        AddSlider("Яркость линий", 0, 200);
        AddSlider("Блик на верхушках", 0, 100);
        AddSlider("Ближнее свечение", 0, 200);
        AddSlider("Радиус ореола", 10, 200);
        AddSlider("Фоновое свечение", 0, 200);
        AddSlider("Высота подсветки", 10, 200);
        AddSlider("Насыщенность", 0, 200);
        SelectStyle(_draft);

        var sample = Enumerable.Range(0, SpectrumBar.Columns).Select(i =>
            (float)(.06 + .65 * Math.Exp(-i / 6.0) + .27 * Math.Exp(-Math.Pow((i - 37) / 5.0, 2))
            + .07 * Math.Pow(Math.Sin(i * 1.3), 2))).ToArray();
        for (int i = 0; i < 64; i++) Preview.SetLevels(sample);
    }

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
            Padding = new Thickness(6), ToolTip = style.Name };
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
        var swatch = _swatches[index] = new Button { Height = 26, ToolTip = "Выбрать цвет" };
        var hex = _hex[index] = new TextBox { MaxLength = 7, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0), ToolTip = "HEX: #RRGGBB" };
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

    private void AddSlider(string title, int minimum, int maximum)
    {
        var row = new Grid { Height = 32 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        var label = new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = minimum, Maximum = maximum, IsSnapToTickEnabled = true,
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
        int[] values = [style.Brightness, style.Highlight, style.Glow, style.Radius, style.Background, style.Height, style.Saturation];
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
        if (!valid) return;

        int Level(int i) => (int)_sliders[i].Value;
        _draft = new SpectrumStyle(_draft.Name, colors, Level(0), Level(1), Level(2), Level(3), Level(4), Level(5), _draft.EdgeDim, Level(6));
        bool modified = true;
        foreach (Grid card in Presets.Children)
        {
            var button = (Button)card.Children[0];
            var style = (SpectrumStyle)button.Tag;
            bool match = style.Name == _draft.Name && style.Colors.SequenceEqual(colors)
                && style with { Colors = colors } == _draft;
            button.BorderBrush = match ? (SolidColorBrush)FindResource("Accent") : Brushes.Transparent;
            modified &= !match;
        }
        Current.Text = _draft.Name + (modified ? " • изменено" : "");
        Gradient.Background = Strip(_draft);
        var palette = _draft.Palette();
        for (int i = 0; i < 5; i++) _swatches[i].Background = new SolidColorBrush(palette[i]);
        Preview.ApplyStyle(_draft);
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
        var previous = _settings.Appearance;
        var previousList = _settings.CustomStyles;
        _settings.Appearance = _draft;
        _settings.CustomStyles = [.. _custom];
        if (!SettingsService.Save(_settings))
        {
            _settings.Appearance = previous;
            _settings.CustomStyles = previousList;
            Error.Text = "Не удалось записать настройки. Проверь доступ к папке SoundDock.";
            return;
        }
        Current.Text = _draft.Name + "  ✓ Сохранено";
        Error.Text = "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        _player.ApplyStyle(_settings.Appearance);
        base.OnClosed(e);
    }
}
