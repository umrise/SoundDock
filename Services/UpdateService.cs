using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoundDock.Services;

public sealed record UpdateInfo(Version Version, Uri DownloadUrl, string Sha256, long? Size);

public enum UpdatePhase { Downloading, Verifying, Extracting, Installing }

public sealed record UpdateProgress(UpdatePhase Phase, long Received, long? Total);

public static class UpdateService
{
    private const long MaxDownload = 512L * 1024 * 1024;
    private const long MaxExpanded = 1024L * 1024 * 1024;
    private const int MaxManifest = 65536;
    private const string StagePrefix = "SoundDock-Update-";
    private const string Executable = "SoundDock.exe";
    internal const string UpdateMutexName = "SoundDock_Update";
    public const string DefaultManifestUrl =
        "https://github.com/xaomi5p-bit/SoundDock/releases/latest/download/update.json";
    private static readonly string[] RequiredFiles =
    {
        Executable, "SoundDock.dll", "SoundDock.deps.json", "SoundDock.runtimeconfig.json",
        "coreclr.dll", "PresentationFramework.dll", "NAudio.Wasapi.dll"
    };
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    private sealed record ApplyState(int ParentId, long ParentStartTicks, string Target, string Version);

    public static async Task<UpdateInfo?> CheckAsync(string? manifestUrl, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var uri = ParseHttps(manifestUrl);
        using var response = await GetAsync(uri, timeout.Token);
        using var memory = new MemoryStream();
        await CopyLimitedAsync(response, memory, MaxManifest, timeout.Token);
        var update = ParseManifest(memory.ToArray());
        return Normalize(update.Version) > CurrentVersion ? update : null;
    }

    private static Version CurrentVersion => Normalize(typeof(UpdateService).Assembly.GetName().Version!);
    private static Version Normalize(Version value) =>
        new(value.Major, value.Minor, Math.Max(0, value.Build), Math.Max(0, value.Revision));

    internal static UpdateInfo ParseManifest(byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (!Version.TryParse(root.GetProperty("version").GetString(), out var version) ||
            version.Major <= 0 || version.Build < 0)
            throw new InvalidDataException("Некорректная версия обновления.");
        var url = ParseHttps(root.GetProperty("url").GetString());
        var sha = root.GetProperty("sha256").GetString() ?? "";
        long? size = root.TryGetProperty("size", out var item) ? item.GetInt64() : null;
        var info = new UpdateInfo(version, url, sha, size);
        ValidateInfo(info);
        return info;
    }

    private static Uri ParseHttps(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Адрес обновления должен использовать HTTPS.");
        return uri;
    }

    private static void ValidateInfo(UpdateInfo update)
    {
        ParseHttps(update.DownloadUrl.AbsoluteUri);
        if (update.Sha256.Length != 64 || !update.Sha256.All(Uri.IsHexDigit) ||
            update.Size is <= 0 or > MaxDownload)
            throw new InvalidDataException("Некорректная контрольная сумма или размер обновления.");
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
    {
        // Follow only HTTPS redirects and cap the number of hops.
        for (int hop = 0; hop < 6; hop++)
        {
            var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location == null) throw new InvalidDataException("Сервер не указал адрес перенаправления.");
                uri = ParseHttps(new Uri(uri, location).AbsoluteUri);
                continue;
            }

            try { response.EnsureSuccessStatusCode(); return response; }
            catch { response.Dispose(); throw; }
        }
        throw new InvalidDataException("Слишком много перенаправлений.");
    }

    private static async Task CopyLimitedAsync(HttpResponseMessage response, Stream output, long limit,
        CancellationToken token, Action<long, long?>? report = null)
    {
        long? total = response.Content.Headers.ContentLength;
        if (total > limit)
            throw new InvalidDataException("Превышен допустимый размер обновления.");
        await using var input = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[81920];
        long received = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, token)) != 0)
        {
            received += read;
            if (received > limit) throw new InvalidDataException("Превышен допустимый размер обновления.");
            await output.WriteAsync(buffer.AsMemory(0, read), token);
            report?.Invoke(received, total);
        }
    }

    public static async Task InstallAsync(UpdateInfo update, IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ValidateInfo(update);
        if (Normalize(update.Version) <= CurrentVersion)
            throw new InvalidDataException("Эта версия уже установлена.");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Не найден путь SoundDock.");
        var target = Path.GetDirectoryName(executable)!;
        if (!string.Equals(Path.GetFileName(executable), Executable, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Обновление доступно для Portable-версии.");
        VerifyInstallation(target, CurrentVersion);
        string stage = Path.Combine(Path.GetTempPath(), StagePrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        Process? helper = null;
        try
        {
            string zip = Path.Combine(stage, "package.zip");
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                using var response = await GetAsync(update.DownloadUrl, timeout.Token);
                await using var output = File.Create(zip);
                await CopyLimitedAsync(response, output, update.Size ?? MaxDownload, timeout.Token,
                    (received, total) => progress?.Report(new UpdateProgress(UpdatePhase.Downloading, received, total)));
                if (update.Size.HasValue && output.Length != update.Size.Value)
                    throw new InvalidDataException("Размер скачанного архива не совпадает.");
            }
            progress?.Report(new UpdateProgress(UpdatePhase.Verifying, 0, null));
            await using (var input = File.OpenRead(zip))
            {
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(input, cancellationToken));
                if (!string.Equals(hash, update.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма архива не совпадает.");
            }
            progress?.Report(new UpdateProgress(UpdatePhase.Extracting, 0, null));
            string payload = Path.Combine(stage, "payload");
            await Task.Run(() => ExtractPackage(zip, payload, cancellationToken), cancellationToken);
            VerifyInstallation(payload, Normalize(update.Version));
            File.Delete(zip);

            progress?.Report(new UpdateProgress(UpdatePhase.Installing, 0, null));
            using var parent = Process.GetCurrentProcess();
            var state = new ApplyState(parent.Id, parent.StartTime.ToUniversalTime().Ticks, target, update.Version.ToString());
            string statePath = Path.Combine(stage, "state.json");
            File.WriteAllText(statePath, JsonSerializer.Serialize(state));
            helper = Start(Path.Combine(payload, Executable), "--apply-update", statePath);

            string ready = Path.Combine(stage, "ready");
            var watch = Stopwatch.StartNew();
            while (!File.Exists(ready))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (helper.HasExited || watch.Elapsed > TimeSpan.FromSeconds(20))
                    throw new InvalidOperationException("Не удалось запустить установщик обновления.");
                await Task.Delay(100, cancellationToken);
            }
        }
        catch
        {
            // The helper may be waiting for this process; stop it before cleaning its files.
            if (helper != null && !helper.HasExited)
            {
                try { helper.Kill(); helper.WaitForExit(3000); }
                catch { }
            }
            TryDeleteStage(stage);
            throw;
        }
        finally { helper?.Dispose(); }
    }

    internal static void ExtractPackage(string zip, string payload, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zip);
        if (archive.Entries.Count is 0 or > 4096)
            throw new InvalidDataException("Некорректное количество файлов архива.");
        bool wrapped = archive.Entries.All(entry =>
            entry.FullName.Replace('\\', '/').StartsWith("SoundDock/", StringComparison.OrdinalIgnoreCase));
        Directory.CreateDirectory(payload);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string name = entry.FullName.Replace('\\', '/');
            if (wrapped) name = name["SoundDock/".Length..];
            bool directory = name.EndsWith('/');
            int unixType = (entry.ExternalAttributes >> 16) & 0xF000;
            if (unixType is not (0 or 0x4000 or 0x8000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Архив содержит ссылку или специальный файл.");
            if (wrapped && name.Length == 0) continue;
            string relative = name.TrimEnd('/');
            string[] parts = relative.Split('/');
            if (parts.Any(part => !ValidPart(part)) || !seen.Add(relative))
                throw new InvalidDataException("Архив содержит недопустимый или повторяющийся путь.");
            string output = Path.GetFullPath(Path.Combine(payload, Path.Combine(parts)));
            if (!output.StartsWith(Path.GetFullPath(payload) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Файл находится вне каталога обновления.");
            if (directory)
            {
                Directory.CreateDirectory(output);
                continue;
            }
            total += entry.Length;
            if (total > MaxExpanded) throw new InvalidDataException("Распакованный архив слишком большой.");
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using var source = entry.Open();
            using var destination = new FileStream(output, FileMode.CreateNew);
            byte[] buffer = new byte[81920];
            long written = 0;
            int read;
            while ((read = source.Read(buffer)) != 0)
            {
                token.ThrowIfCancellationRequested();
                written += read;
                if (written > entry.Length) throw new InvalidDataException("Некорректный архив.");
                destination.Write(buffer, 0, read);
            }
            if (written != entry.Length) throw new InvalidDataException("Архив поврежден.");
        }
    }

    private static bool ValidPart(string part)
    {
        if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;
        string stem = part.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                 "123456789¹²³".Contains(stem[3]));
    }

    private static void EnsureNoReparse(string path)
    {
        for (string? current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Недопустимая ссылка в пути обновления.");
        }
    }

    private static void VerifyInstallation(string directory, Version version)
    {
        EnsureNoReparse(directory);
        foreach (string file in RequiredFiles)
        {
            string full = Path.Combine(directory, file);
            EnsureNoReparse(full);
            if (!File.Exists(full)) throw new InvalidDataException($"В пакете отсутствует {file}.");
        }
        var assembly = AssemblyName.GetAssemblyName(Path.Combine(directory, "SoundDock.dll"));
        if (assembly.Name != "SoundDock" || Normalize(assembly.Version!) != version)
            throw new InvalidDataException("Версия файлов не соответствует обновлению.");
    }

    internal static bool TryApplyUpdate(string[] args)
    {
        if (args.Length == 0 || args[0] != "--apply-update") return false;
        try
        {
            if (args.Length != 2) throw new InvalidDataException("Некорректный запуск установщика.");
            using var guard = new Mutex(false, UpdateMutexName);
            bool acquired;
            try { acquired = guard.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new InvalidOperationException("Обновление уже выполняется.");
            void ReleaseGuard()
            {
                guard.ReleaseMutex();
                acquired = false;
            }
            try { Apply(args[1], ReleaseGuard); }
            finally { if (acquired) ReleaseGuard(); }
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("Не удалось установить обновление SoundDock.\n" + ex.Message,
                "SoundDock", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
        return true;
    }

    private static void Apply(string statePath, Action releaseGuard)
    {
        statePath = Path.GetFullPath(statePath);
        string stage = Path.GetDirectoryName(statePath)!;
        string stageName = Path.GetFileName(stage);
        if (!stageName.StartsWith(StagePrefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(stageName[StagePrefix.Length..], "N", out _) ||
            !string.Equals(Path.GetDirectoryName(stage), Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(statePath) != "state.json")
            throw new InvalidDataException("Недопустимый каталог обновления.");
        EnsureNoReparse(statePath);
        string payload = Path.Combine(stage, "payload");
        if (!string.Equals(Environment.ProcessPath, Path.Combine(payload, Executable), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Недопустимый путь установщика.");
        var state = JsonSerializer.Deserialize<ApplyState>(File.ReadAllText(statePath))
            ?? throw new InvalidDataException("Не найдены параметры обновления.");
        if (!Version.TryParse(state.Version, out var version) || Normalize(version) != CurrentVersion)
            throw new InvalidDataException("Некорректная версия установщика.");
        VerifyInstallation(payload, CurrentVersion);
        string target = Path.GetFullPath(state.Target);
        string targetExe = Path.Combine(target, Executable);
        if (string.Equals(target, Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Недопустимый каталог установки.");
        using var parent = Process.GetProcessById(state.ParentId);
        if (parent.StartTime.ToUniversalTime().Ticks != state.ParentStartTicks ||
            !string.Equals(parent.MainModule?.FileName, targetExe, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Не удалось подтвердить каталог запущенного SoundDock.");
        var oldVersion = Normalize(AssemblyName.GetAssemblyName(Path.Combine(target, "SoundDock.dll")).Version!);
        if (oldVersion >= CurrentVersion) throw new InvalidDataException("Обновление не требуется.");
        VerifyInstallation(target, oldVersion);
        File.WriteAllText(Path.Combine(stage, "ready"), "");
        if (!parent.WaitForExit(60000)) throw new TimeoutException("Закройте SoundDock перед обновлением.");

        var changes = new List<(string Target, string? Backup)>();
        var newDirectories = new List<string>();
        var backupRoot = Path.Combine(stage, "backup");
        bool installed = false;
        try
        {
            foreach (string from in Directory.EnumerateFiles(payload, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(payload, from);
                string to = Path.Combine(target, relative);
                EnsureNoReparse(from);
                EnsureNoReparse(to);
                EnsureDirectory(Path.GetDirectoryName(to)!, newDirectories);
                string? backup = null;
                if (File.Exists(to))
                {
                    backup = Path.Combine(backupRoot, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                    File.Copy(to, backup);
                }
                string temporary = to + ".sounddock-new-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(from, temporary);
                    File.Move(temporary, to, true);
                    changes.Add((to, backup));
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            VerifyInstallation(target, CurrentVersion);
            using var restarted = Start(targetExe, "--updated", stage);
            var startupTimer = Stopwatch.StartNew();
            string started = Path.Combine(stage, "started");
            while (!File.Exists(started))
            {
                if (restarted.HasExited)
                    throw new InvalidOperationException("Новая версия SoundDock завершилась при запуске.");
                if (startupTimer.Elapsed > TimeSpan.FromSeconds(30))
                {
                    restarted.Kill();
                    restarted.WaitForExit(5000);
                    throw new TimeoutException("Новая версия SoundDock не подтвердила запуск.");
                }
                Thread.Sleep(100);
            }
            installed = true;
        }
        catch
        {
            var failures = new List<Exception>();
            foreach (var change in changes.AsEnumerable().Reverse())
            {
                try
                {
                    EnsureNoReparse(change.Target);
                    if (change.Backup == null) File.Delete(change.Target);
                    else File.Copy(change.Backup, change.Target, true);
                }
                catch (Exception ex) { failures.Add(ex); }
            }
            foreach (string directory in newDirectories.AsEnumerable().Reverse())
            {
                try { Directory.Delete(directory); } catch { }
            }
            if (failures.Count == 0)
            {
                try { VerifyInstallation(target, oldVersion); releaseGuard(); using var restarted = Start(targetExe); }
                catch { }
            }
            else throw new IOException("Не удалось полностью восстановить файлы. Резервная копия: " + backupRoot);
            throw;
        }
        finally
        {
            if (installed)
            {
                // Running helper files cannot be removed until it exits; remove them on the next launch.
                File.WriteAllText(Path.Combine(stage, "complete"), "");
            }
        }
    }

    private static void EnsureDirectory(string directory, List<string> created)
    {
        if (Directory.Exists(directory)) return;
        EnsureDirectory(Path.GetDirectoryName(directory)!, created);
        Directory.CreateDirectory(directory);
        created.Add(directory);
    }

    private static Process Start(string executable, params string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить SoundDock.");
    }

    internal static bool IsUpdateRestart(string[] args)
    {
        if (args.Length != 2 || args[0] != "--updated") return false;
        try
        {
            string stage = Path.GetFullPath(args[1]);
            string name = Path.GetFileName(stage);
            if (!name.StartsWith(StagePrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(name[StagePrefix.Length..], "N", out _) ||
                !string.Equals(Path.GetDirectoryName(stage), Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                return false;
            string statePath = Path.Combine(stage, "state.json");
            EnsureNoReparse(statePath);
            var state = JsonSerializer.Deserialize<ApplyState>(File.ReadAllText(statePath));
            if (state == null || !Version.TryParse(state.Version, out var version) ||
                Normalize(version) != CurrentVersion ||
                !string.Equals(Path.Combine(state.Target, Executable), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return false;
            return File.Exists(Path.Combine(stage, "ready")) && !File.Exists(Path.Combine(stage, "complete"));
        }
        catch { return false; }
    }

    internal static void ConfirmStarted(string[] args)
    {
        if (!IsUpdateRestart(args)) return;
        try
        {
            using var marker = new FileStream(Path.Combine(args[1], "started"), FileMode.CreateNew);
        }
        catch { }
    }

    internal static void CleanupCompleted()
    {
        try
        {
            foreach (string stage in Directory.EnumerateDirectories(Path.GetTempPath(), StagePrefix + "*"))
            {
                string name = Path.GetFileName(stage);
                if (Guid.TryParseExact(name[StagePrefix.Length..], "N", out _) &&
                    File.Exists(Path.Combine(stage, "complete")))
                    TryDeleteStage(stage);
            }
        }
        catch { }
    }

    private static void TryDeleteStage(string stage)
    {
        try
        {
            EnsureNoReparse(stage);
            // Do not traverse reparse points, even if a staging directory was modified externally.
            var pending = new Stack<string>();
            pending.Push(stage);
            while (pending.TryPop(out string? directory))
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) return;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                }
            }
            Directory.Delete(stage, true);
        }
        catch { }
    }
}




