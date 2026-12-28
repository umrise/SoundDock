using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace SoundDock.Services;

/// <summary>Целевой процесс для per-process loopback по AUMID медиасессии.</summary>
public sealed record AudioProcessTarget(uint Pid, string Aumid, string Label, bool IsBrowser);

/// <summary>
/// Определяет реальный звук-процесс по AUMID медиасессии:
/// 1) аудиосессии дефолтного render-эндпойнта (identifier == AUMID, семейство, путь exe);
/// 2) связка AUMID -> окно процесса (SHGetPropertyStoreForWindow) ->exe-путь -> аудиосессия;
/// 3) фолбэк-перебор процессов. Имя окна не используется.
/// </summary>
public static class AudioProcessResolver
{
    private static readonly string[] BrowserMarkers =
    {
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "yandexbrowser", @"yandex\browser"
    };

    // PKEY_AppUserModel_ID
    private static readonly Guid PKeyAppUserModelIdFmt = new("9F4C2855-0F7F-42E0-836C-5632F1827860");
    private const uint PKeyAppUserModelIdPid = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPERTYKEY
    {
        public Guid FmtId;
        public uint Pid;
    }

    [ComImport, Guid("886D8EEC-1C2B-42E0-A594-AE4EA443E913")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out object value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref object value);
        [PreserveSig] int Commit();
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IntPtr store);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    public static AudioProcessTarget? Resolve(string aumid) =>
        ResolveCandidates(aumid).FirstOrDefault();

    /// <summary>
    /// Кандидаты процесса-источника для AUMID по убыванию вероятности:
    /// процессы с Active-аудиосессиями (звук сейчас рендерится), затем
    /// остальные сматченные сессии, в конце — перебор процессов. Дедуп по PID.
    /// Для мультипроцессного плеера (Chromium: main/renderer/gpu/audio-service)
    /// рендерит звук только один процесс; владелец подтверждает выбор пробой.
    /// </summary>
    public static IReadOnlyList<AudioProcessTarget> ResolveCandidates(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return Array.Empty<AudioProcessTarget>();

        // 0. Окна процессов с этим AUMID -> нормализованные exe-пути (связка AUMID<->процесс).
        var windowPaths = WindowAumidPaths(aumid);

        // 1. Аудиосессии дефолтного render-эндпойнта.
        var byPid = new Dictionary<uint, AudioSessionControl>();
        var sequence = new List<(uint Pid, bool Active)>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var sessions = device.AudioSessionManager.Sessions;
            device.AudioSessionManager.RefreshSessions();

            for (int i = 0; i < sessions.Count; i++)
            {
                AudioSessionControl session;
                try { session = sessions[i]; } catch { continue; }
                uint pid = session.GetProcessID;
                if (pid == 0) continue;

                if (!SessionMatches(session, aumid, windowPaths)) continue;
                bool active = session.State == AudioSessionState.AudioSessionStateActive;
                sequence.Add((pid, active));
                if (!byPid.ContainsKey(pid)) byPid[pid] = session;
            }
        }
        catch
        {
            // Эндпойнт/сессии недоступны — фолбэк по процессам ниже.
        }

        var result = new List<AudioProcessTarget>();
        var seen = new HashSet<uint>();
        foreach (uint pid in OrderCandidatePids(sequence))
        {
            if (!byPid.TryGetValue(pid, out AudioSessionControl? session)) continue;
            if (!seen.Add(pid)) continue;
            result.Add(BuildTarget(pid, aumid, session));
        }

        // 2. Фолбэк: перебор процессов по пути/AUMID-семейству/окнам (хвост списка).
        if (ResolveByProcessScan(aumid, windowPaths) is AudioProcessTarget scan && seen.Add(scan.Pid))
            result.Add(scan);

        return result;
    }

    /// <summary>
    /// Порядок кандидатов: Active-сессии первыми (звук рендерится именно ими),
    /// затем остальные; внутри группы — порядок перечисления; дедуп по PID.
    /// </summary>
    public static IReadOnlyList<uint> OrderCandidatePids(IEnumerable<(uint Pid, bool Active)> sessions)
    {
        var seen = new HashSet<uint>();
        var result = new List<uint>();
        foreach (var (pid, active) in sessions)
        {
            if (!active || !seen.Add(pid)) continue;
            result.Add(pid);
        }
        foreach (var (pid, active) in sessions)
        {
            if (active || !seen.Add(pid)) continue;
            result.Add(pid);
        }
        return result;
    }

    /// <summary>Нормализованные exe-пути видимых окон, чей AUMID окна равен заданному.</summary>
    private static HashSet<string> WindowAumidPaths(string aumid)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            EnumWindows((hWnd, _) =>
            {
                try
                {
                    if (!IsWindowVisible(hWnd)) return true;
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (pid == 0) return true;

                    string? path = ProcessPathOf(pid);
                    if (string.IsNullOrEmpty(path)) return true;

                    string? windowAumid = WindowAumidOf(hWnd);
                    if (string.Equals(windowAumid, aumid, StringComparison.OrdinalIgnoreCase))
                        result.Add(NormalizeExePath(path));
                }
                catch
                {
                    // Отдельное окно не критично.
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // EnumWindows недоступен — пусто.
        }
        return result;
    }

    private static string? WindowAumidOf(IntPtr hWnd)
    {
        Guid riid = typeof(IPropertyStore).GUID;
        int hr = SHGetPropertyStoreForWindow(hWnd, ref riid, out IntPtr store);
        if (hr != 0 || store == IntPtr.Zero) return null;
        try
        {
            var propertyStore = (IPropertyStore)Marshal.GetObjectForIUnknown(store);
            uint count;
            propertyStore.GetCount(out count);
            var target = new PROPERTYKEY { FmtId = PKeyAppUserModelIdFmt, Pid = PKeyAppUserModelIdPid };
            for (uint i = 0; i < count; i++)
            {
                PROPERTYKEY key;
                if (propertyStore.GetAt(i, out key) != 0) continue;
                if (key.FmtId != target.FmtId || key.Pid != target.Pid) continue;
                object value;
                if (propertyStore.GetValue(ref key, out value) != 0) continue;
                return value as string;
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.Release(store);
        }
    }

    private static bool SessionMatches(AudioSessionControl session, string aumid, HashSet<string> windowPaths)
    {
        string? identifier = null;
        try { identifier = session.GetSessionIdentifier; } catch { }

        if (!string.IsNullOrEmpty(identifier) &&
            string.Equals(identifier, aumid, StringComparison.OrdinalIgnoreCase))
            return true;

        uint pid = session.GetProcessID;

        // Связка через окна: exe-путь сессии или процесса входит в пути окон с этим AUMID.
        if (windowPaths.Count > 0)
        {
            string? sessionExe = ExePathFromIdentifier(identifier);
            if (sessionExe is not null && windowPaths.Contains(NormalizeExePath(sessionExe)))
                return true;

            string? processPath = ProcessPathOf(pid);
            if (processPath is not null && windowPaths.Contains(NormalizeExePath(processPath)))
                return true;
        }

        if (FamilyOf(aumid) is string family && PathContainsFamily(pid, family))
            return true;

        // AUMID без "!" (например ru.yandex.desktop.music): family недоступна,
        // единственная связь — токены AUMID с путём exe сессии/процесса.
        string? sessExe = ExePathFromIdentifier(identifier);
        string? procPath = ProcessPathOf(pid);
        foreach (var token in TokensOf(aumid))
        {
            if (sessExe is not null &&
                sessExe.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
            if (procPath is not null &&
                procPath.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return IsPathAumid(aumid) && ProcessPathOf(pid) is string path &&
               string.Equals(path, aumid, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Токены AUMID для матчинга с путями: сегменты длиной >= 4 символа,
    /// уникальные, по убыванию длины. Для "ru.yandex.desktop.music" — desktop/yandex/music.
    /// </summary>
    private static string[] TokensOf(string aumid)
    {
        return aumid
            .Split(new[] { '.', '_', '-', '!' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length >= 4)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(t => t.Length)
            .ToArray();
    }

    /// <summary>Путь exe из session identifier: {guid}|{путь}%b{guid} -> путь.</summary>
    private static string? ExePathFromIdentifier(string? identifier)
    {
        if (string.IsNullOrEmpty(identifier)) return null;
        string s = identifier;
        int bar = s.IndexOf('|');
        if (bar >= 0) s = s[(bar + 1)..];
        int blob = s.IndexOf("%b", StringComparison.Ordinal);
        if (blob >= 0) s = s[..blob];
        s = s.Trim();
        return s.Contains('\\') ? s : null;
    }

    /// <summary>C:\Users\... и \Device\HarddiskVolumeN\Users\... -> Users\... для сравнения.</summary>
    private static string NormalizeExePath(string path)
    {
        if (path.Length >= 3 && path[1] == ':' && path[2] == '\\')
            return path[3..];

        int vol = path.IndexOf("HarddiskVolume", StringComparison.OrdinalIgnoreCase);
        if (vol >= 0)
        {
            int slash = path.IndexOf('\\', vol);
            if (slash >= 0 && slash + 1 < path.Length)
                return path[(slash + 1)..];
        }
        return path;
    }

    private static AudioProcessTarget? ResolveByProcessScan(string aumid, HashSet<string> windowPaths)
    {
        string? family = FamilyOf(aumid);
        bool pathMode = IsPathAumid(aumid);
        string[] tokens = TokensOf(aumid);

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.HasExited) continue;
                string path = process.MainModule?.FileName ?? "";
                if (path.Length == 0) continue;

                bool match = pathMode && string.Equals(path, aumid, StringComparison.OrdinalIgnoreCase);
                if (!match && family is not null)
                    match = path.Contains(family, StringComparison.OrdinalIgnoreCase);
                if (!match && windowPaths.Count > 0)
                    match = windowPaths.Contains(NormalizeExePath(path));
                if (!match && tokens.Length > 0)
                    match = Array.Exists(tokens, t => path.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (!match) continue;

                return new AudioProcessTarget(
                    (uint)process.Id,
                    aumid,
                    LabelFromPath(path, aumid),
                    IsBrowserPath(path));
            }
            catch
            {
                // Системные/защищённые процессы — пропускаем.
            }
        }
        return null;
    }

    private static AudioProcessTarget BuildTarget(uint pid, string aumid, AudioSessionControl session)
    {
        string label = "";
        try { label = session.DisplayName ?? ""; } catch { }
        string path = ProcessPathOf(pid) ?? "";
        if (string.IsNullOrWhiteSpace(label))
            label = LabelFromPath(path, aumid);

        return new AudioProcessTarget(pid, aumid, label, IsBrowserPath(path));
    }

    private static string LabelFromPath(string path, string aumid)
    {
        if (!string.IsNullOrEmpty(path))
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrWhiteSpace(name)) return name;
        }
        int bang = aumid.IndexOf('!');
        return bang > 0 ? aumid[..bang] : aumid;
    }

    private static string? FamilyOf(string aumid)
    {
        int bang = aumid.IndexOf('!');
        if (bang <= 0) return null;
        string family = aumid[..bang];
        return family.Contains('.') || family.Contains('_') ? family : null;
    }

    private static bool IsPathAumid(string aumid) =>
        aumid.Contains('\\') || aumid.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsBrowserPath(string path)
    {
        string lower = path.ToLowerInvariant();
        return Array.Exists(BrowserMarkers, marker => lower.Contains(marker, StringComparison.Ordinal));
    }

    private static string? ProcessPathOf(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById(unchecked((int)pid));
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static bool PathContainsFamily(uint pid, string family)
    {
        string? path = ProcessPathOf(pid);
        return path is not null && path.Contains(family, StringComparison.OrdinalIgnoreCase);
    }
}