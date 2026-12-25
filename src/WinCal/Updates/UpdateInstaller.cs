using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;

namespace WinCal.Updates;

// Установщик заменяет и сам WinCal.exe. До перезапуска за установкой следит отдельная
// копия текущего exe, без окна, подключения к календарям и захвата мьютекса приложения.
internal static class UpdateInstaller
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{79FBA670-B451-44F0-967A-F62CCCEB127C}_is1";
    internal static readonly string Folder = Path.Combine(SettingsStore.Directory, "updates");
    private static readonly string Worker = Path.Combine(Folder, "WinCal.Update.exe");
    private static string? InstallDir
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") is string dir && Path.IsPathFullyQualified(dir)
                ? Path.TrimEndingDirectorySeparator(dir) : null;
        }
    }

    public static bool Installed
    {
        get
        {
            try
            {
                return InstallDir is { } dir &&
                    Path.Combine(dir, "WinCal.exe").Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(dir, "unins000.exe"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                return false;
            }
        }
    }

    public static void CleanUp()
    {
        try { File.Delete(Worker); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Signal(Guid id) => $@"Local\WinCal.Update.{id:N}";

    public static void SignalReady(string[] args)
    {
        if (args is ["--updated", var key] && Guid.TryParseExact(key, "N", out var id) &&
            EventWaitHandle.TryOpenExisting(Signal(id), out var ready))
            using (ready) ready.Set();
    }

    // Уходим только после того, как помощник проверил файл и сохранил старую версию.
    public static async Task PrepareAsync(Release release)
    {
        if (!Installed) throw new InvalidOperationException();
        await Task.Run(() => File.Copy(Environment.ProcessPath!, Worker, true));
        var id = Guid.NewGuid();
        using var waiting = new EventWaitHandle(false, EventResetMode.AutoReset, Signal(id));
        var start = new ProcessStartInfo(Worker)
        {
            UseShellExecute = false, WorkingDirectory = Folder,
            ArgumentList = { "--apply-update", Environment.ProcessId.ToString(), id.ToString("N"),
                release.Version.ToString(), release.Size.ToString(), release.Sha256 }
        };
        using var worker = Process.Start(start) ?? throw new IOException();
        if (!await Task.Run(() =>
        {
            for (int i = 0; i < 120 && !worker.HasExited; i++)
                if (waiting.WaitOne(250)) return true;
            return false;
        }))
            throw new IOException("Помощник обновления не готов");
    }

    public static void Apply(string[] args)
    {
        if (!Worker.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            args is not [_, var parent, var key, var tag, var length, var hash] ||
            !int.TryParse(parent, out int pid) || !Guid.TryParseExact(key, "N", out var id) ||
            !Version.TryParse(tag, out var version) || !long.TryParse(length, out long size)) return;
        var release = new Release(version, size, hash);
        if (!release.Valid || version <= UpdateService.Running) return;
        try
        {
            if (InstallDir is not { } dir) return;
            using var app = Process.GetProcessById(pid);
            if (!Path.Combine(dir, "WinCal.exe").Equals(app.MainModule?.FileName, StringComparison.OrdinalIgnoreCase)) return;
            using var waiting = EventWaitHandle.OpenExisting(Signal(id));
            var setup = Path.Combine(Folder, release.FileName);
            using var locked = File.OpenRead(setup);
            if (!Task.Run(() => release.Matches(locked, CancellationToken.None)).GetAwaiter().GetResult()) return;
            var previous = Path.Combine(Folder, "previous");
            CopyApplication(dir, previous);
            waiting.Set();
            if (!app.WaitForExit(60000)) return;
            if (!InstallOrRestore(dir, previous, () => RunSetup(setup, dir, version), StartAndCheck))
            {
                Log.Warn("Восстановлена предыдущая версия WinCal");
                Process.Start(new ProcessStartInfo(Path.Combine(dir, "WinCal.exe")) { WorkingDirectory = dir });
                System.Windows.MessageBox.Show("Обновление не удалось. Восстановлена предыдущая версия WinCal.", "WinCal");
                return;
            }
            locked.Dispose();
            File.Delete(setup);
            File.Delete(Path.Combine(previous, "WinCal.exe"));
        }
        catch (Exception ex) { Log.Error("Сбой установки обновления", ex); }
    }

    private static bool RunSetup(string setup, string dir, Version version)
    {
        var start = new ProcessStartInfo(setup)
        {
            UseShellExecute = false, WorkingDirectory = Folder,
            ArgumentList = { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCLOSEAPPLICATIONS",
                "/NORESTARTAPPLICATIONS", "/DIR=" + dir, "/LOG=" + Path.Combine(Folder, "install.log") }
        };
        using var process = Process.Start(start) ?? throw new IOException();
        process.WaitForExit();
        var info = FileVersionInfo.GetVersionInfo(Path.Combine(dir, "WinCal.exe"));
        return process.ExitCode == 0 && new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) == version;
    }

    private static bool StartAndCheck(string dir)
    {
        var id = Guid.NewGuid();
        using var ready = new EventWaitHandle(false, EventResetMode.AutoReset, Signal(id));
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(dir, "WinCal.exe"))
        {
            WorkingDirectory = dir, ArgumentList = { "--updated", id.ToString("N") }
        }) ?? throw new IOException();
        for (int i = 0; i < 120; i++)
        {
            if (process.HasExited) return false;
            if (ready.WaitOne(500)) return !process.WaitForExit(5000);
        }
        // Только что запущенная копия за минуту не успела открыть календарь.
        if (!process.HasExited) process.Kill();
        process.WaitForExit();
        return false;
    }

    internal static bool InstallOrRestore(string dir, string previous, Func<bool> install, Func<string, bool> start)
    {
        try
        {
            if (install() && start(dir)) return true;
        }
        catch (Exception ex) { Log.Error("Новая версия не запустилась", ex); }
        CopyApplication(previous, dir);
        return false;
    }

    // Копируем только файлы приложения. Настройки, календарь и деинсталлятор не трогаем.
    internal static void CopyApplication(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        File.Copy(Path.Combine(source, "WinCal.exe"), Path.Combine(destination, "WinCal.exe"), true);
        var web = Path.Combine(source, "wwwroot");
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false };
        foreach (var file in Directory.EnumerateFiles(web, "*", options))
        {
            var to = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to, true);
        }
    }
}
