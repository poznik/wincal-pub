using System.Text.Json;

using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;
using WinCal.Core.Sources;

namespace WinCal;

/// <summary>
/// Обработка окна доступов: что показать, как проверить и как сохранить.
///
/// Пароли наружу не отдаются — вёрстка получает только признак «задан».
/// Пустое поле пароля означает «оставить прежний», иначе стереть сохранённый
/// пароль можно было бы случайно, просто открыв окно и нажав «Сохранить».
/// </summary>
internal static class AccountsDialog
{
    /// <summary>Что показать в полях: адреса и логины, но не пароли.</summary>
    public static object ToUi(Accounts accounts) => new
    {
        exchange = new
        {
            server = accounts.Exchange?.Server ?? "",
            email = accounts.Exchange?.Email ?? "",
            userName = accounts.Exchange?.UserName ?? "",
            hasPassword = !string.IsNullOrEmpty(accounts.Exchange?.Password),
        },
        icloud = new
        {
            userName = accounts.ICloud?.UserName ?? "",
            hasPassword = !string.IsNullOrEmpty(accounts.ICloud?.AppPassword),
        },
    };

    /// <summary>Собрать доступы из формы, подставив прежние пароли там, где поле пустое.</summary>
    public static Accounts FromUi(JsonElement payload, Accounts current)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("exchange", out var exchange) || exchange.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("icloud", out var icloud) || icloud.ValueKind != JsonValueKind.Object ||
            !exchange.TryGetProperty("userName", out var login) || login.ValueKind != JsonValueKind.String ||
            !icloud.TryGetProperty("userName", out var appleId) || appleId.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("Проверь поля обоих источников.");

        var server = Text(exchange, "server");
        var user = Text(exchange, "userName");
        var password = Secret(exchange, "password");
        if (server.Length != 0 || user.Length != 0 || password.Length != 0)
        {
            if (user.Length == 0 || !Uri.TryCreate($"https://{server}/", UriKind.Absolute, out var address)
                || !string.Equals(address.Authority, server, StringComparison.OrdinalIgnoreCase)
                   && !string.Equals(address.Host + ":" + address.Port, server, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Укажи сервер Exchange без схемы и логин.");
            if (password.Length == 0 && current.Exchange is { } saved &&
                Same(server, saved.Server) && Same(user, saved.UserName))
                password = saved.Password;
            if (password.Length == 0)
                throw new InvalidOperationException("Введи пароль для выбранного сервера и логина Exchange.");
        }

        var appleUser = Text(icloud, "userName");
        var applePassword = Secret(icloud, "appPassword");
        if (appleUser.Length == 0 && applePassword.Length != 0)
            throw new InvalidOperationException("Введи Apple ID.");
        if (applePassword.Length == 0 && current.ICloud is { } apple && Same(appleUser, apple.UserName)
            && Same(apple.RootUrl.TrimEnd('/'), "https://caldav.icloud.com"))
            applePassword = apple.AppPassword;
        if (appleUser.Length != 0 && applePassword.Length == 0)
            throw new InvalidOperationException("Введи пароль приложения для выбранного Apple ID.");

        return new Accounts(
            Exchange: server.Length > 0 && user.Length > 0
                ? new ExchangeOptions
                {
                    Server = server,
                    Email = Text(exchange, "email"),
                    UserName = user,
                    Password = password,
                }
                : null,
            ICloud: appleUser.Length > 0
                ? new ICloudOptions { UserName = appleUser, AppPassword = applePassword }
                : null);
    }

    /// <summary>
    /// Проверка подключения — ровно одна попытка на источник. Повторять после
    /// отказа входа нельзя: доменная учётка блокируется.
    /// </summary>
    public static async Task<(bool Ok, string Message)> TestAsync(Accounts accounts)
    {
        var problems = new List<string>();
        var checks = new List<string>();

        if (accounts.Exchange is { } exchange)
        {
            try
            {
                var calendars = await new ExchangeSource(exchange).GetCalendarsAsync();
                checks.Add($"Exchange: {calendars.Count} календарь");
            }
            catch (Exception e)
            {
                Log.Error("Проверка Exchange не прошла", e);
                problems.Add($"Exchange: {e.Message}");
            }
        }

        if (accounts.ICloud is { } icloud)
        {
            try
            {
                using var source = new ICloudSource(icloud);
                var calendars = await source.GetCalendarsAsync();
                checks.Add($"iCloud: {calendars.Count} календарей");
            }
            catch (Exception e)
            {
                Log.Error("Проверка iCloud не прошла", e);
                problems.Add($"iCloud: {e.Message}");
            }
        }

        if (checks.Count == 0 && problems.Count == 0)
            return (false, "Не заполнен ни один источник");

        return problems.Count == 0
            ? (true, string.Join(", ", checks))
            : (false, string.Join("; ", problems));
    }

    // У разных пользователей могут совпадать локальные имена календарей.
    // Смена пароля без смены аккаунта не меняет выбор.
    internal static UiSettings ForAccounts(UiSettings settings, Accounts old, Accounts next)
    {
        var exchange = !Same(old.Exchange?.UserName, next.Exchange?.UserName) ||
                       !Same(old.Exchange?.Server, next.Exchange?.Server) ||
                       !Same(old.Exchange?.Email, next.Exchange?.Email);
        var cloud = !Same(old.ICloud?.UserName, next.ICloud?.UserName) ||
                    !Same(old.ICloud?.RootUrl, next.ICloud?.RootUrl);
        if (!exchange && !cloud) return settings;
        return settings with
        {
            TimeSearch = settings.TimeSearch?.ForNewAccounts(),
            MutedCalendarIds = (settings.MutedCalendarIds ?? []).Where(id => !string.IsNullOrEmpty(id) &&
                !(exchange && id.StartsWith("exchange:", StringComparison.Ordinal)) &&
                !(cloud && id.StartsWith("icloud:", StringComparison.Ordinal))).ToArray()
        };
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Text(JsonElement element, string name) => Secret(element, name).Trim();

    private static string Secret(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.GetString() ?? ""
            : "";
}
