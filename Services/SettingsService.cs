using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoundDock.Services;

public class AppSettings
{
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool IsExpanded { get; set; }
    public bool Topmost { get; set; } = true;
    public bool AutoStart { get; set; }
    public string? OutputDeviceId { get; set; }
    public string? MicDeviceId { get; set; }
    public string MicHotkey { get; set; } = "Ctrl+Alt+F11";
    public string MuteHotkey { get; set; } = "Ctrl+Alt+F12";

    // Хэкс ключей RegisterHotKey
    [JsonIgnore] public uint MicMods => HotkeyParser.Mods(MicHotkey);
    [JsonIgnore] public uint MicKey => HotkeyParser.Vk(MicHotkey);
    [JsonIgnore] public uint MuteMods => HotkeyParser.Mods(MuteHotkey);
    [JsonIgnore] public uint MuteKey => HotkeyParser.Vk(MuteHotkey);
}

public static class SettingsService
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundDock");
    private static readonly string File = Path.Combine(Dir, "settings.json");

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (System.IO.File.Exists(File))
                return JsonSerializer.Deserialize<AppSettings>(System.IO.File.ReadAllText(File)) ?? new AppSettings();
        }
        catch { /* повреждённый файл — дефолт */ }
        return new AppSettings();
    }

    public static void Save(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(s, Opts));
        }
        catch { /* не критично */ }
    }
}

/// <summary>Парсит строки вида "Ctrl+Alt+F11" в параметры RegisterHotKey.</summary>
public static class HotkeyParser
{
    public static uint Mods(string s)
    {
        uint m = 0;
        foreach (var part in s.Split('+'))
        {
            switch (part.Trim().ToLowerInvariant())
            {
                case "ctrl": case "control": m |= 0x0002; break; // MOD_CONTROL
                case "alt": m |= 0x0001; break;                  // MOD_ALT
                case "shift": m |= 0x0004; break;                // MOD_SHIFT
                case "win": m |= 0x0008; break;                  // MOD_WIN
            }
        }
        return m;
    }

    public static uint Vk(string s)
    {
        var parts = s.Split('+');
        var key = parts[^1].Trim();
        if (key.Length == 1 && char.IsLetterOrDigit(key[0]))
            return char.ToUpperInvariant(key[0]);
        return ParseKey(key);
    }

    private static uint ParseKey(string name) => name.ToUpperInvariant() switch
    {
        "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
        "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
        "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
        "SPACE" => 0x20, "ENTER" => 0x0D, "ESC" => 0x1B,
        "INSERT" => 0x2D, "DELETE" => 0x2E, "HOME" => 0x24, "END" => 0x23,
        "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
        "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
        "PRINTSCREEN" => 0x2C, "TAB" => 0x09, "BACKSPACE" => 0x08,
        _ => 0x7A
    };
}