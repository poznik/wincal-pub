using System.IO;

using WinCal.Core.Diagnostics;
using WinCal.Core.Sources;

namespace WinCal.Core.Settings;

/// <summary>
/// Доступы к календарям. Основное хранилище — зашифрованный DPAPI файл;
/// .env остаётся запасным путём для отладки и для первого переезда на
/// защищённое хранение.
/// </summary>
public static class AccountSettings
{
    /// <summary>
    /// Порог записи в журнал. Живёт в .env рядом с доступами: настройка
    /// отладочная, в интерфейс её выносить незачем.
    /// </summary>
    public static LogLevel LogLevel()
    {
        var env = ReadEnv(FindEnvFile());
        return Log.ParseLevel(env.TryGetValue("LOG_LEVEL", out var value) ? value : null);
    }

    public static Accounts Load()
    {
        // Сохранённые доступы важнее: .env может остаться от отладки
        if (CredentialStore.Load() is { } saved && (saved.Exchange is not null || saved.ICloud is not null))
            return saved;

        var (exchange, icloud) = LoadFromEnv();
        return new Accounts(exchange, icloud);
    }

    public static (ExchangeOptions? Exchange, ICloudOptions? ICloud) LoadFromEnv()
    {
        var env = ReadEnv(FindEnvFile());

        ExchangeOptions? exchange = null;
        if (Get(env, "EWS_SERVER") is { Length: > 0 } server)
        {
            exchange = new ExchangeOptions
            {
                Server = server,
                Email = Get(env, "EWS_EMAIL") ?? "",
                UserName = Get(env, "EWS_USERNAME") ?? "",
                Password = Get(env, "EWS_PASSWORD") ?? "",
                VerifySsl = Get(env, "EWS_VERIFY_SSL") != "false",
            };
        }

        ICloudOptions? icloud = null;
        if (Get(env, "ICLOUD_USER") is { Length: > 0 } user)
        {
            icloud = new ICloudOptions
            {
                UserName = user,
                AppPassword = Get(env, "ICLOUD_APPPASS") ?? "",
                RootUrl = Get(env, "ICLOUD_CALDAV_URL") ?? "https://caldav.icloud.com",
            };
        }

        return (exchange, icloud);
    }

    /// <summary>
    /// Ищем .env вверх от каталога с приложением: при запуске из bin он лежит
    /// на несколько уровней выше, в корне проекта.
    /// </summary>
    private static string? FindEnvFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, ".env");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? Get(Dictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var value) ? value : null;

    private static Dictionary<string, string> ReadEnv(string? path)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (path is null || !File.Exists(path)) return result;

        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var separator = line.IndexOf('=');
            if (separator <= 0) continue;
            result[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return result;
    }
}
