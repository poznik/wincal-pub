using System.Security.Cryptography;
using System.Text.Json;
using WinCal.Core.Settings;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

public class ProfileUpgradeTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void Профиль_1_9_0_оставляет_только_поддерживаемые_подключения(bool work, bool personal)
    {
        var exchange = work ? new ExchangeOptions
        {
            UserName = "demo", Password = "test", Email = "demo@example.invalid", Server = "ews.example.invalid"
        } : null;
        var cloud = personal ? new ICloudOptions { UserName = "user", AppPassword = "sample" } : null;
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            exchange, iCloud = cloud, google = new { accountId = "old", refreshToken = "obsolete" }
        }, JsonSerializerOptions.Web);
        var directory = Directory.CreateTempSubdirectory("WinCalUpgrade-");
        try
        {
            var path = Path.Combine(directory.FullName, "credentials.dat");
            var encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, encrypted);
            var accounts = Assert.IsType<Accounts>(CredentialStore.Load(path));
            Assert.Equal(work || personal, accounts.Configured);
            Assert.Equal(exchange, accounts.Exchange);
            Assert.Equal(cloud, accounts.ICloud);
            Assert.Equal(encrypted, File.ReadAllBytes(path));

            CredentialStore.Save(accounts, path);
            var saved = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            using var doc = JsonDocument.Parse(saved);
            Assert.False(doc.RootElement.TryGetProperty("google", out _));
            Assert.Equal(accounts, CredentialStore.Load(path));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Старые_настройки_сохраняют_выбор_календарей_и_профили_поиска()
    {
        var profile = new TimeSearchProfile(30, 0, 0, 540, 1080, [1, 2], "early", false, 720, 780,
            ["icloud:2", "google:3"]);
        var original = new UiSettings
        {
            DefaultCalendarId = "google:3", CalendarOrder = ["icloud:2", "google:3", "exchange:1"],
            MutedCalendarIds = ["google:3", "exchange:1"], Hidden = ["icloud:2", "google:3"],
            MonitorCalendarIds = ["google:3"], FilterMonitorCalendars = true, NotificationMode = "off",
            TimeSearch = new("work", new(profile, profile, profile))
        };
        var settings = SettingsStore.ReadSettings(JsonSerializer.Serialize(original, JsonSerializerOptions.Web));
        Assert.Null(settings.DefaultCalendarId);
        Assert.Equal(["icloud:2", "exchange:1"], settings.CalendarOrder);
        Assert.Equal(["exchange:1"], settings.MutedCalendarIds);
        Assert.Equal(["icloud:2"], settings.Hidden);
        Assert.Empty(settings.MonitorCalendarIds);
        Assert.True(settings.FilterMonitorCalendars);
        Assert.Equal("off", settings.NotificationMode);
        var profiles = Assert.IsType<TimeSearchSettings>(settings.TimeSearch).Profiles;
        foreach (var item in new[] { profiles.Work, profiles.Personal, profiles.Evening })
        {
            Assert.Equal(["icloud:2"], item.ExcludedCalendarIds);
            Assert.Equal(profile.Duration, item.Duration);
        }
    }
}
