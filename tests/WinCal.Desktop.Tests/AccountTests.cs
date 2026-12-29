using System.Text.Json;
using WinCal.Core.Settings;
using WinCal.Core.Sources;
using Xunit;

namespace WinCal.Desktop.Tests;

public class AccountTests
{
    private static readonly Accounts Current = new(
        new ExchangeOptions { Server = "mail.test", Email = "", UserName = "demo", Password = "sample" },
        new ICloudOptions { UserName = "sample", AppPassword = "demo" });

    private static Accounts Form(string server = "mail.test", string userName = "demo",
        string password = "", string apple = "sample", string appPassword = "") =>
        AccountsDialog.FromUi(JsonSerializer.SerializeToElement(new
        {
            exchange = new { server, userName, password },
            icloud = new { userName = apple, appPassword }
        }), Current);

    [Fact]
    public void Новый_получатель_не_наследует_пароль()
    {
        Assert.Throws<InvalidOperationException>(() => Form(server: "another.test"));
        Assert.Throws<InvalidOperationException>(() => Form(userName: "another"));
        Assert.Throws<InvalidOperationException>(() => Form(apple: "another"));
        Assert.Throws<InvalidOperationException>(() => Form(server: "mail.test/path", password: "new"));
        Assert.Throws<InvalidOperationException>(() => Form(server: "https://mail.test", password: "new"));
    }

    [Fact]
    public void Пустое_поле_оставляет_пароль_только_прежней_учётке()
    {
        var accounts = Form(server: "MAIL.TEST", userName: "Demo");
        Assert.Equal(Current.Exchange!.Password, accounts.Exchange!.Password);
        Assert.Equal(Current.ICloud!.AppPassword, accounts.ICloud!.AppPassword);
        Assert.Equal(" next ", Form(password: " next ").Exchange!.Password);
        Assert.Null(Form(server: "", userName: "").Exchange);
    }

    [Fact]
    public void Форма_получает_только_Exchange_и_iCloud_без_паролей()
    {
        var saved = Form(password: "secret-work", appPassword: "secret-home");
        var form = JsonSerializer.SerializeToElement(AccountsDialog.ToUi(saved), Bridge.Json);
        Assert.Equal(["exchange", "icloud"], form.EnumerateObject().Select(field => field.Name).Order());
        Assert.True(form.GetProperty("exchange").GetProperty("hasPassword").GetBoolean());
        Assert.True(form.GetProperty("icloud").GetProperty("hasPassword").GetBoolean());
        Assert.DoesNotContain("secret-", form.GetRawText());
    }

    [Fact]
    public void Изменение_паролей_сохраняет_фильтры_а_отключение_сбрасывает_только_свои()
    {
        var settings = new UiSettings { NotificationMode = "off", MutedCalendarIds = ["exchange:calendar", "icloud:a"] };
        var refresh = Form(password: "next", appPassword: "updated");
        Assert.Same(settings, AccountsDialog.ForAccounts(settings, Current, refresh));
        var work = AccountsDialog.ForAccounts(settings, Current, Current with { ICloud = null });
        var home = AccountsDialog.ForAccounts(settings, Current, Current with { Exchange = null });
        Assert.Equal(["exchange:calendar"], work.MutedCalendarIds);
        Assert.Equal(["icloud:a"], home.MutedCalendarIds);
        Assert.Equal("off", work.NotificationMode);
        Assert.Equal("off", home.NotificationMode);
    }
}
