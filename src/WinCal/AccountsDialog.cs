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
        var exchange = payload.TryGetProperty("exchange", out var ex) ? ex : default;
        var icloud = payload.TryGetProperty("icloud", out var ic) ? ic : default;

        var server = Text(exchange, "server");
        var user = Text(exchange, "userName");
        var password = Text(exchange, "password");
        if (password.Length == 0) password = current.Exchange?.Password ?? "";

        var appleUser = Text(icloud, "userName");
        var applePassword = Text(icloud, "appPassword");
        if (applePassword.Length == 0) applePassword = current.ICloud?.AppPassword ?? "";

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

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value.GetString()?.Trim() ?? ""
            : "";
}
