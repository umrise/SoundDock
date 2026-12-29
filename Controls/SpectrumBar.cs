using SoundDock.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace SoundDock.Controls;

public class SpectrumBar : System.Windows.Controls.Control
{
    internal SpectrumTiming? Timing { get; set; }
    public const int Columns = 44;
    private const double Floor = .012;
    private const int PaddingX = 16;
    private const int PaddingTop = 64;
    private readonly double[] _shown = new double[Columns];
    private readonly double[] _light = new double[Columns];
    private readonly LinearGradientBrush[] Lines = new LinearGradientBrush[Columns];
    private static readonly double[,] Weights = new double[Columns, Columns];
    private long _stamp;
    private WriteableBitmap? _field;
    private int[] _pixels = [];
    private Color[] _colors = [];
    private double[,] _vertical = new double[0, 0];

    private Color Hue(double t)
    {
        var colors = _palette;
        double position = Math.Clamp(t, 0, 1) * (colors.Length - 1);
        int k = Math.Min((int)position, colors.Length - 2);
        // Monotone cubic interpolation in sRGB keeps the slope continuous at each stop.
        double u = position - k;
        var left = colors[Math.Max(0, k - 1)];
        var right = colors[Math.Min(colors.Length - 1, k + 2)];
        static double Slope(double a, double b) => a * b <= 0 ? 0 : 2 * a * b / (a + b);
        byte Blend(int a, int b, int c, int d)
        {
            double start = Slope(b - a, c - b);
            double end = Slope(c - b, d - c);
            double value = b + (c - b) * u * u * (3 - 2 * u)
                + u * (1 - u) * ((1 - u) * start - u * end);
            return (byte)Math.Round(value);
        }
        var from = colors[k];
        var to = colors[k + 1];
        return Color.FromRgb(Blend(left.R, from.R, to.R, right.R),
            Blend(left.G, from.G, to.G, right.G), Blend(left.B, from.B, to.B, right.B));
    }

    private SpectrumStyle _style = SpectrumStyle.Presets[0];
    private Color[] _palette = [];
    private bool _refreshColors;

    public void ApplyStyle(SpectrumStyle style)
    {
        _style = style;
        // Adjust stops before interpolation so crossing channel values cannot create extra color peaks.
        _palette = style.Palette().Select(style.AdjustSaturation).ToArray();
        for (int i = 0; i < Columns; i++)
        {
            var color = Hue((double)i / (Columns - 1));
            float gain = (style.Brightness - 100) / 100f;
            gain -= style.EdgeDim / 100f * (float)Smooth((i - 32) / 11.0);
            color += (Colors.White - color) * Math.Max(0, gain);
            var tip = color + (Colors.White - color) * (style.Highlight / 100f);
            var brush = new LinearGradientBrush(tip, color, 90);
            if (style.EdgeDim > 0 && style.Highlight > 55)
                brush.GradientStops.Insert(1, new GradientStop(color + (Colors.White - color) * .32f, .20));
            brush.Opacity = Math.Clamp(1 + gain, 0, 1);
            brush.Freeze();
            Lines[i] = brush;
        }
        _refreshColors = true;
        InvalidateVisual();
    }

    static SpectrumBar()
    {
        for (int i = 0; i < Columns; i++)
        {
            // Normalize at the ends too, where there are fewer neighbours.
            double total = 0;
            for (int j = 0; j < Columns; j++)
            {
                double d = (i - j) / 4.5;
                total += Weights[i, j] = Math.Exp(-.5 * d * d);
            }
            for (int j = 0; j < Columns; j++) Weights[i, j] /= total;
        }
    }

    public SpectrumBar()
    {
        ApplyStyle(_style);
        SnapsToDevicePixels = false;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
    }

    public void SetLevels(ReadOnlySpan<float> levels, float bass = 0)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = _stamp == 0 ? .016 : Math.Min(.05, Stopwatch.GetElapsedTime(_stamp, now).TotalSeconds);
        _stamp = now;
        double rise = 1 - Math.Exp(-dt / .018);
        double fall = 1 - Math.Exp(-dt / .135);
        double drift = 1 - Math.Exp(-dt / .16);
        bool changed = false;
        for (int i = 0; i < Columns; i++)
        {
            double target = i < levels.Length && float.IsFinite(levels[i]) ? Math.Clamp(levels[i] * (_style.Sensitivity / 100f), 0, 1) : 0;
            double old = _shown[i];
            double next = old + (target - old) * (target > old ? rise : fall);
            _shown[i] = next < Floor && target < Floor ? 0 : next;
            changed |= old != _shown[i];
        }
        for (int i = 0; i < Columns; i++)
        {
            double power = 0;
            for (int j = 0; j < Columns; j++) power += Weights[i, j] * _shown[j] * _shown[j];
            double old = _light[i];
            double next = old + (Math.Sqrt(power) - old) * drift;
            _light[i] = next < .002 && power == 0 ? 0 : next;
            changed |= old != _light[i];
        }
        // A still spectrum has no visible frame to present. Do not count
        // silence as a stalled renderer when the next transient arrives.
        if (!changed)
        {
            Timing?.Idle();
            return;
        }
        Timing?.Requested();
        InvalidateVisual();
    }

    public void Reset()
    {
        Array.Clear(_shown);
        Array.Clear(_light);
        _stamp = 0;
        InvalidateVisual();
    }

    private static double Smooth(double t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    private static double Sample(double[] values, double position)
    {
        position = Math.Clamp(position, 0, Columns - 1);
        int i = Math.Min((int)position, Columns - 2);
        return values[i] + (values[i + 1] - values[i]) * (position - i);
    }

    // One continuous translucent field. The broad wash and the narrow ribbon
    // share a palette, but only the ribbon follows individual transients.
    private void DrawLight(DrawingContext dc, double pitch, double baseline)
    {
        double width = ActualWidth + 2 * PaddingX;
        double height = ActualHeight + PaddingTop + 12;
        int w = (int)Math.Ceiling(width / 2);
        int h = (int)Math.Ceiling(height / 2);
        if (_field == null || _field.PixelWidth != w || _field.PixelHeight != h)
        {
            _field = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            _pixels = new int[w * h];
            _vertical = new double[Columns, h];
            _colors = new Color[w];
            _refreshColors = true;
        }
        if (_refreshColors)
        {
            _refreshColors = false;
            for (int x = 0; x < w; x++)
                _colors[x] = Hue(((x + .5) * width / w - PaddingX - 4 - pitch / 2) / (pitch * (Columns - 1)));
        }
        // Factor the Gaussian into two axes so each bar profile is evaluated once.
        double radius = _style.Radius / 100.0;
        double variance = 295 * radius * radius;
        int reach = (int)Math.Ceiling(6 * radius);
        Span<double> horizontal = stackalloc double[Columns];
        for (int j = 0; j < Columns; j++)
        {
            double strength = Smooth(_shown[j] / .22);
            double barHeight = _shown[j] * (baseline - 9);
            for (int y = 0; y < h; y++)
            {
                double above = baseline + PaddingTop - (y + .5) * height / h;
                double dy = Math.Max(0, Math.Max(-above, above - barHeight));
                _vertical[j, y] = strength * Math.Exp(-dy * dy / variance);
            }
        }
        for (int x = 0; x < w; x++)
        {
            double u = (x + .5) * width / w;
            double edge = Math.Min(u, width - u);
            double column = (u - PaddingX - 4) / pitch - .5;
            double energy = Sample(_light, column);
            // Keep the ribbon at full strength over the outer bars. Feather the sky separately.
            double margin = PaddingX + 4 + pitch / 2;
            double spread = (35 + 38 * energy) * _style.Height / 100;
            double outside = Smooth(edge / margin);
            double inside = Smooth((edge - margin) / 48);
            double wash = _style.Background / 100.0 * .40 * Math.Sqrt(energy) * outside * (.54 + .46 * inside);
            double ribbon = _style.Glow / 100.0 * .44 * outside;

            int first = Math.Max(0, (int)column - reach);
            int last = Math.Min(Columns - 1, (int)column + reach);
            for (int j = first; j <= last; j++)
            {
                double dx = (column - j) * pitch;
                horizontal[j] = Math.Exp(-dx * dx / variance);
            }
            var c = _colors[x];
            for (int y = 0; y < h; y++)
            {
                double v = (y + .5) * height / h;
                double above = baseline + PaddingTop - v;
                double d = (above - 12 - 34 * energy * _style.Height / 100) / spread;
                double density = 0;
                for (int j = first; j <= last; j++) density += horizontal[j] * _vertical[j, y];
                double glow = wash * Math.Exp(-.5 * d * d);
                double near = ribbon * (1 - Math.Exp(-density * .52));
                double fade = Smooth(v / 43) * Smooth((height - v) / 32);
                int a = (int)Math.Round(255 * fade * (glow + near * (1 - glow)));
                _pixels[y * w + x] = (a << 24) | (a * c.R / 255 << 16) | (a * c.G / 255 << 8) | (a * c.B / 255);
            }
        }
        _field.WritePixels(new Int32Rect(0, 0, w, h), _pixels, w * 4, 0);
        dc.DrawImage(_field, new Rect(-PaddingX, -PaddingTop, width, height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualHeight < 20 || ActualWidth < Columns) return;
        double pitch = (ActualWidth - 8) / Columns;
        double width = pitch * .56;
        double baseline = ActualHeight - 14;
        long started = Stopwatch.GetTimestamp();
        DrawLight(dc, pitch, baseline);
        for (int i = 0; i < Columns; i++)
        {
            double level = _shown[i];
            if (level <= Floor) continue;
            double x = 4 + (i + .5) * pitch - width / 2;
            double height = Math.Max(width, level * (baseline - 9));
            if (level < .09) dc.PushOpacity((level - Floor) / (.09 - Floor));
            dc.DrawRoundedRectangle(Lines[i], null, new Rect(x, baseline - height, width, height), width / 2, width / 2);
            if (level < .09) dc.Pop();
        }
        Timing?.Rendered(started);
    }
}
