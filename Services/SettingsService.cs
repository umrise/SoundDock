using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SoundDock.Services;

// These are UI scheduling profiles, never process or system priorities.
public enum SpectrumPriority { Balanced, High, Maximum }

public sealed class AppSettings
{
    public SpectrumPriority VisualizerPriority { get; set; } = SpectrumPriority.Maximum;
    public ProcessPriorityClass WindowsPriority { get; set; } = ProcessPriorityClass.Normal;
    public int SpectrumFps { get; set; } = 90;
    public SpectrumStyle Appearance { get; set; } = SpectrumStyle.Presets[0];
    public List<SpectrumStyle> CustomStyles { get; set; } = [];
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool HotkeysExpanded { get; set; }
    public bool IsExpanded { get; set; }
    public bool Topmost { get; set; } = true;
    public bool AutoStart { get; set; }
    public string? UpdateManifestUrl { get; set; }
    public string? OutputDeviceId { get; set; }
    public string? MicDeviceId { get; set; }
    public string MicHotkey { get; set; } = "Ctrl+Alt+F11";
    public string MuteHotkey { get; set; } = "Ctrl+Alt+F12";
}

public static class SettingsService
{
    private static readonly string DirectoryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundDock");
    private static readonly string SettingsPath = Path.Combine(DirectoryPath, "settings.json");
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static bool IsSupported(ProcessPriorityClass priority) =>
        priority is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High;

    public static bool TrySetPriority(ProcessPriorityClass priority, out ProcessPriorityClass previous)
    {
        previous = ProcessPriorityClass.Normal;
        if (!IsSupported(priority)) return false;
        try
        {
            using var process = Process.GetCurrentProcess();
            previous = process.PriorityClass;
            if (previous == priority) return true;
            process.PriorityClass = priority;
            process.Refresh();
            return process.PriorityClass == priority;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceWarning("SoundDock priority: {0}", ex.Message);
            return false;
        }
    }

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return new AppSettings();
            var value = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new AppSettings();
            if (!HotkeyParser.TryParse(value.MicHotkey, out _, out _)) value.MicHotkey = "Ctrl+Alt+F11";
            if (!HotkeyParser.TryParse(value.MuteHotkey, out _, out _)) value.MuteHotkey = "Ctrl+Alt+F12";
            if (!IsSupported(value.WindowsPriority)) value.WindowsPriority = ProcessPriorityClass.Normal;
            if (!Enum.IsDefined(value.VisualizerPriority)) value.VisualizerPriority = SpectrumPriority.Maximum;
            if (value.SpectrumFps is not (30 or 60 or 90 or 120 or 144)) value.SpectrumFps = 60;
            if (value.Appearance?.Valid() != true) value.Appearance = SpectrumStyle.Presets[0];
            value.CustomStyles = (value.CustomStyles ?? []).Where(style => style?.Valid() == true).ToList();
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            Trace.TraceWarning("SoundDock settings load: {0}", ex.Message);
            return new AppSettings();
        }
    }

    public static bool Save(AppSettings settings)
    {
        string temporaryPath = Path.Combine(DirectoryPath, $".settings-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, Options));
            File.Move(temporaryPath, SettingsPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("SoundDock settings save: {0}", ex.Message);
            return false;
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

public static class HotkeyParser
{
    public static bool TryParse(string? combination, out uint modifiers, out uint key)
    {
        modifiers = key = 0;
        if (string.IsNullOrWhiteSpace(combination)) return false;
        string[] parts = combination.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return false;

        foreach (string part in parts[..^1])
        {
            uint flag = part.ToUpperInvariant() switch
            {
                "CTRL" or "CONTROL" => 0x0002,
                "ALT" => 0x0001,
                "SHIFT" => 0x0004,
                "WIN" => 0x0008,
                _ => 0
            };
            if (flag == 0 || (modifiers & flag) != 0) return false;
            modifiers |= flag;
        }

        string name = parts[^1].ToUpperInvariant();
        if (name.Length == 1 && (char.IsAsciiLetter(name[0]) || char.IsAsciiDigit(name[0])))
            key = name[0];
        else if (name.StartsWith('F') && int.TryParse(name.AsSpan(1), out int number) && number is >= 1 and <= 24)
            key = (uint)(0x6F + number);
        else
            key = name switch
            {
                "SPACE" => 0x20, "ENTER" => 0x0D, "ESC" => 0x1B,
                "INSERT" => 0x2D, "DELETE" => 0x2E, "HOME" => 0x24,
                "END" => 0x23, "PAGEUP" => 0x21, "PAGEDOWN" => 0x22,
                "UP" => 0x26, "DOWN" => 0x28, "LEFT" => 0x25, "RIGHT" => 0x27,
                "PRINTSCREEN" => 0x2C, "TAB" => 0x09, "BACKSPACE" => 0x08,
                _ => 0
            };

        return modifiers != 0 && key != 0;
    }
}
