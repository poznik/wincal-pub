using System.IO;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using Xunit;

namespace WinCal.Desktop.Tests;

/// <summary>Только расписание с подменённой доставкой, без окон, звука, регистрации и системных уведомлений.</summary>
public sealed class MutedNotificationTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CalEvent Work = new()
    {
        Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = "alarm", Subject = "Тема",
        StartUtc = Now.AddMinutes(15), EndUtc = Now.AddMinutes(45), Reminders = [15, 5],
    };
    private static readonly CalEvent Home = Work with { Source = CalendarSource.ICloud, CalendarId = "home" };
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("WinCal-MutedTests-");
    private UiSettings _settings = new();
    private readonly List<string> _history = [];
    private readonly List<(string Calendar, int Minutes)> _sent = [];
    private int _saves;

    private ReminderSchedule Schedule(Func<CalEvent, int, bool>? deliver = null) =>
        new(new LocalReminders(Path.Combine(_dir.FullName, "local.json")), _history, () => _settings,
            deliver ?? ((e, minutes) => { _sent.Add((e.CalendarId, minutes)); return true; }), () => _saves++);

    public void Dispose() => _dir.Delete(recursive: true);

    [Fact]
    public void Старые_настройки_и_явный_null_не_исключают_новые_календари()
    {
        foreach (var raw in new[] { "{}", """{"mutedCalendarIds":null}""" })
        {
            var settings = JsonSerializer.Deserialize<UiSettings>(raw, Bridge.Json)!;
            Assert.Equal("wincal", settings.NotificationMode);
            Assert.True(settings.NotificationsEnabled("new"));
            Assert.False(settings.NotificationsEnabled(null));
            Assert.False(settings.NotificationsEnabled(""));
        }
    }

    [Theory]
    [InlineData("windows")]
    [InlineData("wincal")]
    public void Оба_режима_учитывают_выбор_календарей_независимо_от_видимости(string mode)
    {
        _settings = new() { NotificationMode = mode, MutedCalendarIds = ["work"], Hidden = ["home"] };
        var saved = JsonSerializer.Serialize(_settings with { NotificationMode = "off" }, Bridge.Json);
        _settings = JsonSerializer.Deserialize<UiSettings>(saved, Bridge.Json)!;
        Assert.False(_settings.NotificationsEnabled("home"));
        _settings = _settings with { NotificationMode = mode };
        Assert.False(_settings.NotificationsEnabled("work"));
        Assert.True(_settings.NotificationsEnabled("home"));
        Assert.True(_settings.NotificationsEnabled("new-later"));
        Assert.True(_settings.NotificationsEnabled("Work"));
        var schedule = Schedule();
        schedule.Check([Work, Home], Now);
        schedule.Check([Work, Home], Now.AddSeconds(5));
        Assert.Equal(("home", 15), Assert.Single(_sent));
        Assert.Equal(1, _saves);
    }

    [Fact]
    public void Правила_карточек_закрывают_предпросмотр_и_выключенные_встречи()
    {
        Assert.True(NotificationCards.Allowed(_settings, null));
        Assert.True(NotificationCards.Allowed(_settings, Work));
        var filtered = _settings with { MutedCalendarIds = ["work"] };
        Assert.False(NotificationCards.Allowed(filtered, Work));
        Assert.True(NotificationCards.Allowed(filtered, Home));
        foreach (var mode in new[] { "off", "windows" })
        {
            var disabled = _settings with { NotificationMode = mode };
            Assert.False(NotificationCards.Allowed(disabled, null));
            Assert.False(NotificationCards.Allowed(disabled, Home));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Выключенные_уведомления_не_догоняют_после_запуска_а_следующее_остаётся(bool all)
    {
        _settings = all ? new() { NotificationMode = "off" } : new() { MutedCalendarIds = ["work", "home"] };
        Schedule().Check([Work, Home], Now);
        Assert.Empty(_sent);
        Assert.Equal(2, _history.Count);
        _settings = new();
        var next = Schedule();
        next.Check([Work, Home], Now.AddSeconds(10));
        Assert.Empty(_sent);
        next.Check([Work, Home], Now.AddMinutes(10));
        Assert.Equal([("work", 5), ("home", 5)], _sent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Переключение_между_тиками_и_поздняя_загрузка_встречи(bool all)
    {
        var schedule = Schedule();
        _settings = all ? new() { NotificationMode = "off" } : new() { MutedCalendarIds = ["work"] };
        schedule.SettingsChanged(Now.AddSeconds(-1));
        _settings = new();
        schedule.SettingsChanged(Now.AddSeconds(1));
        schedule.Check([], Now.AddSeconds(3));
        schedule.Check([Work, Home], Now.AddSeconds(30));
        if (all) Assert.Empty(_sent);
        else Assert.Equal(("home", 15), Assert.Single(_sent));
        schedule.Check([Work, Home], Now.AddMinutes(10));
        Assert.Contains(("work", 5), _sent);
        Assert.Contains(("home", 5), _sent);
    }

    [Fact]
    public void Отложенные_срабатывания_пропускаются_а_будущее_локальное_остаётся()
    {
        var e = Work with { Reminders = [] };
        var schedule = Schedule();
        Assert.True(schedule.Schedule(e, Now, atStart: false));
        Assert.True(schedule.Schedule(e, Now, atStart: true));
        _settings = new() { MutedCalendarIds = ["work"] };
        schedule.Check([e], Now.AddMinutes(5));
        Assert.Empty(_sent);
        Assert.Equal(e.Key, Assert.Single(schedule.LocalStarts));
        _settings = new();
        schedule.SettingsChanged(Now.AddMinutes(6));
        var next = Schedule();
        next.Check([e], Now.AddMinutes(6));
        Assert.Empty(_sent);
        next.Check([e], e.StartUtc);
        Assert.Equal(("work", 0), Assert.Single(_sent));
        Assert.Empty(next.LocalStarts);
    }

    [Fact]
    public void Отсрочка_в_тишине_не_отменяет_ближайшее_серверное_напоминание()
    {
        var e = Work with { StartUtc = Now.AddMinutes(5).AddSeconds(20), Reminders = [0] };
        var schedule = Schedule();
        Assert.True(schedule.Schedule(e, Now, atStart: false));
        _settings = new() { NotificationMode = "off" };
        schedule.Check([e], Now.AddMinutes(5));
        Assert.Empty(_sent);
        _settings = new();
        schedule.SettingsChanged(Now.AddMinutes(5).AddSeconds(1));
        schedule.Check([e], e.StartUtc.AddSeconds(2));
        Assert.Equal(("work", 0), Assert.Single(_sent));
    }

    [Fact]
    public void Во_время_отключения_можно_снять_но_нельзя_назначить_локальное()
    {
        var schedule = Schedule();
        Assert.True(schedule.Schedule(Work, Now, atStart: true));
        _settings = new() { NotificationMode = "off" };
        Assert.False(schedule.Schedule(Home, Now, atStart: true));
        Assert.False(schedule.Schedule(Work, Now, atStart: false));
        Assert.True(schedule.Schedule(Work, Now, atStart: true, enabled: false));
        Assert.Empty(schedule.LocalStarts);
        _settings = new() { MutedCalendarIds = ["home"] };
        Assert.False(schedule.Schedule(Home, Now, atStart: true));
        Assert.True(schedule.Schedule(Work, Now, atStart: true));
        Assert.Equal(Work.Key, Assert.Single(schedule.LocalStarts));
    }

    [Fact]
    public void Без_выбранного_монитора_нет_предпросмотра_звука_или_повтора_через_Windows()
    {
        _settings = new() { NotificationMonitor = "screen:unplugged", NotificationSound = true };
        var lookups = 0;
        var cards = new NotificationCards(() => _settings, (_, _, _) => throw new InvalidOperationException(),
            choice =>
            {
                Assert.Equal("screen:unplugged", choice);
                lookups++;
                return null;
            });
        Assert.False(cards.Preview());
        var windows = 0;
        var schedule = Schedule((e, minutes) => MeetingNotifier.Deliver(_settings, e.CalendarId,
            () => cards.Show(e, MeetingAlert.Describe(e, minutes, Now, false)),
            () => { windows++; return true; }));
        schedule.Check([Work], Now);
        _settings = _settings with { NotificationMonitor = "active" };
        schedule.Check([Work], Now.AddSeconds(15));
        Assert.Equal(2, lookups);
        Assert.Equal(0, windows);
        Assert.Single(_history);
    }

    [Theory]
    [InlineData("wincal", "screen:explicit", 1, 0)]
    [InlineData("wincal", "pointer", 1, 1)]
    [InlineData("wincal", "active", 1, 1)]
    [InlineData("windows", "screen:explicit", 0, 1)]
    [InlineData("off", "active", 0, 0)]
    public void Ошибка_окна_допускает_резервную_доставку_только_при_автовыборе(
        string mode, string screen, int cardCalls, int systemCalls)
    {
        int cards = 0, windows = 0;
        var settings = _settings with { NotificationMode = mode, NotificationMonitor = screen };
        var consumed = MeetingNotifier.Deliver(settings, "work",
            () => { cards++; return false; }, () => { windows++; return true; });
        Assert.True(consumed);
        Assert.Equal(cardCalls, cards);
        Assert.Equal(systemCalls, windows);
        Assert.True(MeetingNotifier.Deliver(settings with { MutedCalendarIds = ["work"] }, "work",
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException()));
    }

    [Fact]
    public void Отключение_одного_календаря_iCloud_не_затрагивает_другие_в_той_же_учётной_записи()
    {
        _settings = new() { MutedCalendarIds = ["family"] };
        var family = Home with { CalendarId = "family" };
        var schedule = Schedule();
        schedule.Check([Work, Home, family], Now);
        Assert.Equal([("work", 15), ("home", 15)], _sent);
        Assert.False(schedule.Schedule(family, Now, atStart: true));
    }

    [Fact]
    public void Выключение_во_время_повторной_доставки_останавливает_повтор()
    {
        var attempts = 0;
        var schedule = Schedule((_, _) => { attempts++; return false; });
        schedule.Check([Work], Now);
        Assert.Equal(1, attempts);
        _settings = new() { NotificationMode = "off" };
        schedule.Check([Work], Now.AddSeconds(5));
        _settings = new();
        schedule.SettingsChanged(Now.AddSeconds(7));
        schedule.Check([Work], Now.AddSeconds(10));
        Assert.Equal(1, attempts);
        Assert.Single(_history);
    }
}
