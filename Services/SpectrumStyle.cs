using System.Windows.Media;
using Color = System.Windows.Media.Color;

namespace SoundDock.Services;

public sealed record SpectrumStyle(string Name, string[] Colors, int Brightness = 100, int Highlight = 55,
    int Glow = 100, int Radius = 100, int Background = 100, int Height = 100, int EdgeDim = 0, int Saturation = 100, int Sensitivity = 100)
{
    public static readonly SpectrumStyle[] Presets =
    [
        new("Aligned", ["#E84EFF", "#9254FF", "#4F85FF", "#22CAFF", "#27F8D0"]),
        new("Мягкий неон", ["#E44EFF", "#A15BFF", "#907CFF", "#49C8FF", "#43F6D3"], 108, 80, Background: 80, EdgeDim: 10),
        new("Холодное стекло", ["#B290FF", "#95A5FF", "#79CEFF", "#A2E8FF", "#E1FAFF"], 112, Background: 70),
        new("Закат", ["#FF675C", "#FF498F", "#BA50FF", "#785BFF", "#46BDFF"], Background: 85)
    ];

    public static bool ValidHex(string? value) => value is { Length: 7 } && value[0] == '#' && value.Skip(1).All(Uri.IsHexDigit);

    public bool Valid() => !string.IsNullOrWhiteSpace(Name) && Colors is { Length: 5 } && Colors.All(ValidHex)
        && Sensitivity is >= 0 and <= 200 && Saturation is >= 0 and <= 200 && EdgeDim is >= 0 and <= 100 && Brightness is >= 0 and <= 200 && Highlight is >= 0 and <= 100
        && Glow is >= 0 and <= 200 && Radius is >= 10 and <= 200
        && Background is >= 0 and <= 200 && Height is >= 10 and <= 200;

    // Fade to neutral grey below 100%. Above it, extend chroma toward the fully saturated hue.
    public Color AdjustSaturation(Color color)
    {
        if (Saturation == 100) return color;
        double high = Math.Max(color.R, Math.Max(color.G, color.B));
        double low = Math.Min(color.R, Math.Min(color.G, color.B));
        if (high == low) return color;
        double amount = Math.Abs(Saturation - 100) / 100.0;
        double grey = (high + low) / 2;
        byte Channel(byte value)
        {
            double target = Saturation < 100 ? grey : high * (value - low) / (high - low);
            return (byte)Math.Clamp(Math.Round(value + (target - value) * amount), 0, 255);
        }
        return Color.FromRgb(Channel(color.R), Channel(color.G), Channel(color.B));
    }

    public Color[] Palette() => Colors.Select(hex => (Color)System.Windows.Media.ColorConverter.ConvertFromString(hex)).ToArray();
}
