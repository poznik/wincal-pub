using System.IO;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class CommandTests
{
    private static readonly DateTime Start = DateTime.UtcNow.Date.AddDays(8).AddHours(10);
    private static CalEvent Item(string id) => new()
    {
        Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = id,
        Subject = "Одна тема", StartUtc = Start, EndUtc = Start.AddHours(1), Revision = "v1",
    };

    [Fact]
    public void Версия_и_однозначный_ключ_обязательны()
    {
        var item = Item("a");
        var snapshot = new CalendarSnapshot([], [item, Item("b")], Start, []);
        var cmd = new CalendarCommand { Id = item.Key, Revision = item.Revision };
        Assert.Same(item, CalendarCommands.Resolve(snapshot, cmd));
        Assert.Throws<InvalidOperationException>(() => CalendarCommands.Resolve(snapshot, cmd with { Revision = null }));
        Assert.Throws<InvalidOperationException>(() => CalendarCommands.Resolve(snapshot, cmd with { Revision = "v0" }));
        var result = new WriteResult(true, "work", "a", Start);
        Assert.Equal(item.Key, result.FindKey(snapshot));
        Assert.Null((result with { ExternalId = "c" }).FindKey(snapshot));
        snapshot = snapshot with { Events = [item, item] };
        Assert.Null(result.FindKey(snapshot));
        Assert.Throws<InvalidOperationException>(() => CalendarCommands.Resolve(snapshot, cmd));
    }

    [Fact]
    public void Успех_одного_календаря_достаточен_для_выбора_его_карточки()
    {
        var item = Item("changed");
        var calendar = new CalendarInfo { Id = "work", Source = CalendarSource.Exchange, Name = "Работа", Color = "#abc" };
        var before = new CalendarSnapshot([calendar], [item], Start, []);
        var result = new WriteResult(true, "work", item.ExternalId, Start);
        Assert.Null(result.FindKey(before, before));
        var after = before with
        {
            LastSuccessUtc = before.LastSuccessUtc.Add(CalendarSource.Exchange, Start.AddSeconds(1)),
            Failures = [new SourceFailure(CalendarSource.ICloud, "Нет связи", false)],
        };
        Assert.Equal(item.Key, result.FindKey(after, before));
    }

    [Fact]
    public void Неполные_и_ошибочные_сообщения_не_запускают_команду()
    {
        Assert.Null(Bridge.Parse("{"));
        Assert.Null(Bridge.Parse("{}"));
        Assert.True(Bridge.IsAppPage("https://wincal.local/index.html"));
        Assert.False(Bridge.IsAppPage("https://wincal.local/other.html"));
        Assert.False(Bridge.IsAppPage("https://wincal.local.example.com/index.html"));
        Assert.False(Bridge.IsAppPage("http://wincal.local/index.html"));
        Assert.Null(Bridge.Parse("""{"type":"createEvent\n"}"""));
        Assert.Throws<InvalidOperationException>(() => AccountsDialog.FromUi(
            JsonSerializer.SerializeToElement(new { exchange = new { } }), new(null, null)));
        var cmd = new CalendarCommand { Subject = "Новая" };
        var edit = CalendarCommands.ParseEdit(cmd, true);
        Assert.False(edit.TimeChanged);
        Assert.Null(edit.Body);
        Assert.Null(edit.Attendees);
        Assert.False(cmd.Notify);
        Assert.Throws<InvalidOperationException>(() => CalendarCommands.ParseEdit(cmd with { EndLocal = "12:00" }, true));
        Assert.Throws<InvalidOperationException>(() => CalendarCommands.ParseEdit(cmd with { Attendees = ["bad"] }, true));
        Assert.Throws<InvalidOperationException>(() => (cmd with { Reminders = [0, 5] }).CheckedReminders(false));
        Assert.Throws<InvalidOperationException>(() => (cmd with { Reminders = [-1] }).CheckedReminders(true));
    }

    private sealed class BusySource : ICalendarSource
    {
        public int Reads;
        public CalendarSource Kind => CalendarSource.Exchange;
        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarInfo>>([new() { Id = "work", Source = Kind, Name = "Работа", Color = "#abc" }]);
        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalEvent>>(++Reads == 1 ? [] : [Item("conflict")]);
    }

    [Fact]
    public async Task Поиск_перепроверяет_следующую_неделю_до_записи()
    {
        var source = new BusySource();
        using var sync = new SyncService(new CalendarService([source]));
        Assert.True(await sync.RefreshNowAsync(true));
        var commands = new CalendarCommands(sync, null, null);
        var create = new CalendarCommand { CalendarId = "work", Subject = "Встреча", FromSearch = true,
            StartLocal = Start.ToLocalTime().ToString("s"), EndLocal = Start.AddMinutes(30).ToLocalTime().ToString("s") };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.ExecuteAsync("createEvent", create));
        Assert.Contains("уже занято", error.Message);
        Assert.Equal(2, source.Reads);
        var outside = create with { FromSearch = false, StartLocal = Start.AddDays(100).ToString("s"),
            EndLocal = Start.AddDays(100).AddMinutes(30).ToString("s") };
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.ExecuteAsync("createEvent", outside));
        Assert.Contains("диапазоне", error.Message);
        var target = Assert.Single(sync.Latest!.Events);
        error = await Assert.ThrowsAsync<InvalidOperationException>(() => commands.ExecuteAsync("updateEvent",
            outside with { Id = target.Key, Revision = target.Revision }));
        Assert.Contains("диапазоне", error.Message);
        Assert.Equal(2, source.Reads);
    }

    [Fact]
    public void Входящие_сохраняют_число_и_первое_пересечение_каждого_календаря()
    {
        var invitation = Item("a") with { MyResponse = ResponseKind.NoResponse };
        var old = Item("long") with { StartUtc = Start.AddDays(-4) };
        var edge = Item("edge") with { EndUtc = Start, StartUtc = Start.AddHours(-2) };
        CalEvent[] events = [old, edge, invitation, Item("same"), Item("home") with { CalendarId = "other" },
            Item("free") with { Free = true }, Item("later") with { StartUtc = Start.AddHours(1) }];
        var inbox = new UiMapper.Inbox(new CalendarSnapshot([], events, Start, []));
        var item = JsonSerializer.SerializeToElement(Assert.Single(inbox.Items), Bridge.Json);
        Assert.Equal(3, item.GetProperty("conflictCount").GetInt32());
        Assert.Equal(2, item.GetProperty("conflicts").GetArrayLength());
        Assert.Equal(1, inbox.Pending["work"]);
    }

    [Fact]
    public void Ошибка_показа_не_теряет_локальное_напоминание_и_повторы_ограничены()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var local = new LocalReminders(Path.Combine(directory.FullName, "local.json"));
            var item = Item("local");
            Assert.True(local.Set(item, Start.AddMinutes(-1), true));
            var shown = new List<string>();
            var delivery = new AlertDelivery(shown);
            var calls = 0;
            void Tick(int seconds)
            {
                var now = Start.AddSeconds(seconds);
                local.TakeDue([item], now, TimeSpan.FromMinutes(2),
                    (e, _) => delivery.TryShow(e.Key, now, () => ++calls >= 2, () => { }));
            }
            Tick(0);
            Tick(5);
            Assert.Empty(shown);
            Assert.Single(local.Starts);
            Tick(10);
            Assert.Empty(local.Starts);
            Assert.Equal(item.Key, Assert.Single(shown));
            Assert.True(delivery.TryShow(item.Key, Start.AddSeconds(15), () => throw new Exception(), () => { }));
            var failures = 0;
            for (int i = 0; i < 9; i++)
                Assert.False(delivery.TryShow("bad", Start.AddSeconds(i * 10), () => ++failures > 3, () => { }));
            Assert.Equal(3, failures);
            Assert.Single(shown);
        }
        finally { directory.Delete(true); }
    }
}
