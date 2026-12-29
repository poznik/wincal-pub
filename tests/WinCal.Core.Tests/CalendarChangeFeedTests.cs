using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

public sealed class CalendarChangeFeedTests : IAsyncLifetime
{
    private const CalendarSource Work = CalendarSource.Exchange;
    private const CalendarSource Home = CalendarSource.ICloud;
    private static readonly DateTime Day = new(2026, 8, 24, 0, 0, 0, DateTimeKind.Utc);
    private static readonly Accounts Accounts = new(
        new() { Server = "server", UserName = "owner", Email = "mail", Password = "password" },
        new() { UserName = "personal", AppPassword = "secret" });

    private sealed class Clock : TimeProvider
    {
        internal DateTime Now = Day.AddHours(8);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly string _directory = Directory.CreateTempSubdirectory("WinCalChanges").FullName;
    private string FileName => Path.Combine(_directory, "changes.dat");
    private CalendarChangeFeed _feed = null!;
    private CalendarSnapshot _latest = new([], [], Day, []);
    private IReadOnlyList<CalendarChange> Cards => _feed.Read(DateTime.MinValue);

    public Task InitializeAsync()
    {
        _feed = CalendarChangeFeed.Open(Accounts, FileName, _clock);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _feed.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private async Task Reopen(Accounts? accounts = null)
    {
        await _feed.DisposeAsync();
        _clock.Now = _clock.Now.AddMinutes(2);
        _feed = CalendarChangeFeed.Open(accounts ?? Accounts, FileName, _clock);
        _latest = new([], [], _clock.Now, []);
    }

    private static CalendarInfo Calendar(CalendarSource source = Work, string? id = null) => new()
    {
        Source = source, Id = id ?? source.ToString(), Name = "Календарь", Color = "#123456",
    };

    private static CalEvent Event(string id = "e", int hour = 10, CalendarSource source = Work) => new()
    {
        ExternalId = id, Source = source, CalendarId = source.ToString(), Subject = "Встреча",
        StartUtc = Day.AddHours(hour), EndUtc = Day.AddHours(hour + 1),
    };

    private bool Observe(CalEvent[] events, CalendarSource source = Work, bool full = true,
        CalendarInfo[]? calendars = null, CalEvent[]? cancelled = null, DateTime? from = null, DateTime? to = null)
    {
        var start = _clock.Now;
        _clock.Now = start.AddMinutes(1);
        var read = new SyncWindow(start, _clock.Now, from ?? start.AddDays(full ? -7 : -1),
            to ?? start.AddDays(full ? 90 : 2));
        var fresh = new CalendarSnapshot(calendars ?? [Calendar(source)], events, _clock.Now, [])
        {
            Cancellations = cancelled ?? [],
        };
        fresh = fresh with
        {
            LastRead = fresh.LastRead.Add(source, read),
            LastFullRead = full ? fresh.LastFullRead.Add(source, read) : fresh.LastFullRead,
            LastNearRead = full ? fresh.LastNearRead : fresh.LastNearRead.Add(source, read),
        };
        _latest = SnapshotMerge.Apply(_latest, fresh, read.FromUtc, read.ToUtc, full,
            Enum.GetValues<CalendarSource>().Where(kind => kind != source).ToHashSet());
        return _feed.Observe(_latest);
    }

    [Fact]
    public void Первая_база_тихая_повторная_доставка_не_даёт_изменений()
    {
        var e = Event();
        Assert.True(Observe([e]));
        Assert.Equal(_clock.Now, _feed.BaselineUtc);
        Assert.False(_feed.Observe(_latest));
        Observe([e with { Revision = "v2", Body = "новое описание" }]);
        Observe([Event("e", source: Home)], Home);
        Assert.Empty(Cards);
    }

    [Fact]
    public void Ближний_опрос_не_теряет_дальние_встречи_и_не_считает_пропуск_отменой()
    {
        var e = Event() with { SeriesUid = "uid" };
        var far = Event("far", 100);
        Observe([e, far]);
        Observe([], full: false);
        Assert.Empty(Cards);
        var moved = Event("newId", 80) with { SeriesUid = "uid" };
        Observe([moved, far]);
        var change = Assert.Single(Cards);
        Assert.Equal(ChangeKind.Moved, change.Kind);
        Assert.Equal(e.StartUtc, change.Before!.StartUtc);
        Assert.Equal(moved.Key, change.After!.Key);
        Observe([moved, far]);
        Assert.Single(Cards);
    }

    [Fact]
    public void Возврат_с_дальней_даты_виден_уже_в_ближнем_опросе()
    {
        Observe([Event("e", 400)]);
        Observe([Event()], full: false);
        Observe([Event()]);
        Assert.Equal(ChangeKind.Moved, Assert.Single(Cards).Kind);
    }

    [Fact]
    public void Не_склеивает_по_теме_и_не_создаёт_фиктивных_отмен_из_двойника()
    {
        Observe([Event("one"), Event("dup", 12), Event("dup", 14)]);
        Observe([Event("two"), Event("dup", 13)]);
        Assert.Equal(2, Cards.Count);
        Assert.Contains(Cards, c => c.Kind == ChangeKind.Added && c.After!.Key == Event("two").Key);
        Assert.Contains(Cards, c => c.Kind == ChangeKind.Missing && c.Before!.Key == null);
    }

    [Fact]
    public void Перенос_и_явная_отмена_вхождения_с_одним_RecurrenceId()
    {
        var one = Event("uid", 10, Home) with { Recurring = true, SeriesUid = "uid", OriginalStartUtc = Day.AddHours(10) };
        var two = one with { StartUtc = Day.AddHours(35), EndUtc = Day.AddHours(36), OriginalStartUtc = Day.AddHours(35) };
        var moved = one with { StartUtc = Day.AddHours(12), EndUtc = Day.AddHours(13) };
        Observe([one, two], Home);
        Observe([moved, two], Home);
        Assert.Equal(ChangeKind.Moved, Assert.Single(Cards).Kind);
        Observe([two], Home, false, cancelled: [one with { Subject = "", EndUtc = one.StartUtc }]);
        var cancelled = Assert.Single(Cards, c => c.Kind == ChangeKind.Cancelled);
        Assert.Equal(one.Subject, cancelled.Before!.Subject);
        Assert.Equal(moved.StartUtc, cancelled.Before.StartUtc);
        Assert.Null(cancelled.After);
        Assert.All(Cards, c => Assert.Null(c.After?.Key));
        Observe([two], Home);
        Assert.Equal(2, Cards.Count);
    }

    [Fact]
    public void При_ошибке_одного_источника_обрабатывается_свежий_ответ_другого()
    {
        var home = Event("home", 15, Home);
        Observe([Event()]);
        Observe([home], Home);
        _latest = _latest with { Failures = [new(Home, "ошибка", false)] };
        Assert.False(_feed.Observe(_latest));
        Observe([]);
        Assert.Equal(ChangeKind.Missing, Assert.Single(Cards).Kind);
        Observe([home with { Subject = "Новая" }], Home);
        Assert.Contains(Cards, c => c.Kind == ChangeKind.Subject);
        Assert.DoesNotContain(Cards, c => c.Kind == ChangeKind.Cancelled);
    }

    [Fact]
    public void Край_окна_не_даёт_ни_исчезновения_ни_новых_пересечений()
    {
        Observe([Event("left", 10)], from: Day, to: Day.AddDays(1));
        Observe([Event("right", 35), Event("edge", 35)], from: Day.AddDays(1), to: Day.AddDays(2));
        Assert.Empty(Cards);
        Observe([Event("right", 35)], from: Day.AddDays(1), to: Day.AddDays(2));
        Assert.Equal(ChangeKind.Missing, Assert.Single(Cards).Kind);
    }

    [Fact]
    public void Изменение_прав_и_потеря_календаря_заново_задают_базу()
    {
        Observe([]);
        Observe([Event()]);
        Assert.Single(Cards);
        var readOnly = Calendar() with { EffectiveRights = new(false, false, false) };
        Observe([], calendars: [readOnly]);
        Assert.Empty(Cards);
        Observe([Event()], calendars: [readOnly]);
        Assert.Single(Cards);
        Observe([], calendars: []);
        Observe([Event()], calendars: [readOnly]);
        Assert.Empty(Cards);
    }

    [Fact]
    public void Одна_карточка_правок_от_первого_к_последнему_и_защита_новой_версии()
    {
        var first = Event() with { Location = "зал 1" };
        Observe([first]);
        var second = Event(hour: 11) with { Location = "зал 2" };
        Observe([second]);
        var old = Assert.Single(Cards);
        Assert.True(_feed.MarkSeen([old.Id]));
        Assert.True(Assert.Single(Cards).Seen);
        var last = second with { Subject = "Другая", Location = "зал 3", EndUtc = Day.AddHours(13) };
        Observe([last]);
        Assert.False(_feed.MarkSeen([old.Id]));
        var current = Assert.Single(Cards);
        Assert.False(current.Seen);
        Assert.NotEqual(old.Id, current.Id);
        Assert.Equal(ChangeKind.Moved | ChangeKind.Duration | ChangeKind.Subject | ChangeKind.Location, current.Kind);
        Assert.Equal(first.Location, current.Before!.Location);
        Assert.Equal(last.Location, current.After!.Location);
        Assert.Equal(last.Key, current.After.Key);
        Assert.Empty(_feed.Read(current.DetectedUtc.AddTicks(1)));
    }

    [Fact]
    public void Занятость_отказы_стык_и_пересечение_через_полночь()
    {
        var longEvent = Event("night", 23) with { EndUtc = Day.AddHours(25).AddMinutes(20) };
        var shortEvent = Event("after", 25);
        var edge = Event("edge", 22);
        var free = shortEvent with { Free = true };
        Observe([longEvent, free, edge]);
        Observe([longEvent, shortEvent with { MyResponse = ResponseKind.Declined }, edge]);
        Assert.Empty(Cards);
        Observe([longEvent, shortEvent, edge]);
        Observe([longEvent, shortEvent, edge], full: false);
        var conflict = Assert.Single(Cards);
        Assert.Equal(ChangeKind.Conflict, conflict.Kind);
        Assert.Equal(20, conflict.OverlapMinutes);
        Assert.Equal(longEvent.Key, conflict.After!.Key);
        Assert.Equal(shortEvent.Key, conflict.Related!.Key);
    }

    [Fact]
    public async Task Между_источниками_ожидает_оба_чтения_после_перезапуска()
    {
        var a = Event(hour: 9);
        var b = Event("home", 10, Home);
        Observe([a]);
        Observe([b], Home);
        await Reopen();
        Observe([Event(hour: 10)]);
        Assert.DoesNotContain(Cards, c => c.Kind == ChangeKind.Conflict);
        Observe([Event("home", 11, Home)], Home);
        Assert.DoesNotContain(Cards, c => c.Kind == ChangeKind.Conflict);
        Observe([Event(hour: 11)]);
        Assert.DoesNotContain(Cards, c => c.Kind == ChangeKind.Conflict);
        Observe([Event("home", 11, Home)], Home);
        Assert.Single(Cards, c => c.Kind == ChangeKind.Conflict);
        await Reopen();
        Observe([Event("home", 11, Home)], Home);
        Assert.DoesNotContain(Cards, c => c.Kind == ChangeKind.Conflict);
        Observe([Event(hour: 11)]);
        Assert.Single(Cards, c => c.Kind == ChangeKind.Conflict);
    }

    [Fact]
    public void Подтверждение_записи_относится_только_к_своему_ID_и_времени()
    {
        var e = Event();
        Observe([]);
        _feed.ConfirmWrite(e.CalendarId, e.ExternalId, e.StartUtc, confirmedUtc: _clock.Now.AddSeconds(-1));
        Observe([e, Event("other", 12)]);
        Assert.True(Assert.Single(Cards, c => c.After?.Key == e.Key).Mine);
        Assert.False(Assert.Single(Cards, c => c.After?.Key == Event("other", 12).Key).Mine);
        Observe([e with { Subject = "Извне" }, Event("other", 12)]);
        Assert.False(Assert.Single(Cards, c => c.Kind == ChangeKind.Subject).Mine);
        _feed.ConfirmWrite(e.CalendarId, e.ExternalId, e.StartUtc, deleted: true);
        Observe([Event("other", 12)], full: false);
        Observe([Event("other", 12)]);
        Assert.True(Assert.Single(Cards, c => c.Kind == ChangeKind.Missing).Mine);
    }

    [Fact]
    public async Task Кэш_шифруется_и_сохраняет_только_нужные_поля()
    {
        var e = Event() with
        {
            Subject = "TITLE_SENTINEL", Body = "BODY_SENTINEL", Attendees = [new("ATTENDEE", null, 0, false, false)],
            Revision = "REVISION", JoinUrl = "MEETING_LINK", ExternalId = "EXTERNAL_ID",
        };
        Observe([]);
        Observe([e]);
        _feed.MarkSeen([Assert.Single(Cards).Id]);
        await _feed.FlushAsync();
        Assert.False(_feed.StorageWarning);
        Assert.Single(Directory.GetFiles(_directory));
        var bytes = await File.ReadAllBytesAsync(FileName);
        Assert.DoesNotContain(e.Subject, Encoding.UTF8.GetString(bytes));
        var store = new CalendarChangesStore(Accounts, FileName);
        var plain = JsonSerializer.Serialize(Assert.IsType<ChangeFile>(store.Load(_clock.Now)));
        await store.CloseAsync();
        Assert.Contains(e.Subject, plain);
        foreach (var token in new[] { "ATTENDEE", "BODY_SENTINEL", "REVISION", "MEETING_LINK", "EXTERNAL_ID", "password", "secret" })
            Assert.DoesNotContain(token, plain);
        var session = _clock.Now;
        await Reopen(Accounts with { Exchange = Accounts.Exchange! with { Password = "changed" } });
        Assert.Equal(session, _feed.PreviousSessionUtc);
        Assert.Empty(Cards);
        Observe([e]);
        var restored = Assert.Single(Cards);
        Assert.True(restored.Seen);
        Assert.Equal(e.Key, restored.After!.Key);
    }

    [Fact]
    public async Task Смена_аккаунта_и_поздняя_запись_старой_истории()
    {
        Observe([]);
        Observe([Event()]);
        await _feed.FlushAsync();
        var next = Accounts with { ICloud = Accounts.ICloud! with { UserName = "other" } };
        var old = _feed;
        _feed = CalendarChangeFeed.Open(next, FileName, _clock);
        Assert.False(_feed.StorageWarning);
        Assert.Null(_feed.PreviousSessionUtc);
        Observe([Event("new")]);
        Assert.Empty(Cards);
        Observe([]);
        await _feed.FlushAsync();
        await old.DisposeAsync();
        await Reopen(next);
        Observe([]);
        Assert.Equal(ChangeKind.Missing, Assert.Single(Cards).Kind);
    }

    [Fact]
    public async Task Битый_или_слишком_большой_файл_не_ломает_старт()
    {
        foreach (var length in new[] { 1024, CalendarChangesStore.MaxBytes + 1 })
        {
            await _feed.DisposeAsync();
            await File.WriteAllBytesAsync(FileName, new byte[length]);
            _feed = CalendarChangeFeed.Open(Accounts, FileName, _clock);
            Assert.Null(_feed.PreviousSessionUtc);
            Assert.False(_feed.StorageWarning);
            Observe([Event()]);
            Assert.Empty(Cards);
        }
    }

    [Fact]
    public async Task Ошибка_сохранения_не_ломает_сеанс_и_предупреждение_снимается_после_записи()
    {
        Directory.CreateDirectory(FileName);
        Observe([]);
        Observe([Event()]);
        await _feed.FlushAsync();
        Assert.True(_feed.StorageWarning);
        Assert.Single(Cards);
        Directory.Delete(FileName);
        _feed.MarkSeen([Cards[0].Id]);
        await _feed.FlushAsync();
        Assert.False(_feed.StorageWarning);
    }

    [Fact]
    public async Task После_смены_приватности_старые_данные_тоже_замаскированы()
    {
        var e = Event() with { Subject = "TITLE_SENTINEL", Location = "ROOM_SENTINEL" };
        Observe([]);
        Observe([e]);
        Observe([e with { Private = true }]);
        Assert.True(Assert.Single(Cards).After!.Private);
        await _feed.FlushAsync();
        var store = new CalendarChangesStore(Accounts, FileName);
        var plain = JsonSerializer.Serialize(Assert.IsType<ChangeFile>(store.Load(_clock.Now)));
        await store.CloseAsync();
        Assert.DoesNotContain("SENTINEL", plain);
    }

    [Fact]
    public void Изменение_места_и_дополнительный_опрос_не_создают_лишних_версий()
    {
        var old = Event() with { Location = "зал 1" };
        var next = old with { Location = "зал 2" };
        Observe([old]);
        Observe([next]);
        var location = Assert.Single(Cards);
        Assert.Equal(ChangeKind.Location, location.Kind);
        Assert.Equal(old.Location, location.Before!.Location);
        Assert.Equal(next.Location, location.After!.Location);
        Assert.True(_feed.MarkSeen([location.Id]));
        Observe([next with { Revision = "new" }], full: false);
        Observe([next]);
        var latest = Assert.Single(Cards);
        Assert.True(latest.Seen);
        Assert.Equal(location.Id, latest.Id);
        Assert.Equal(location.DetectedUtc, latest.DetectedUtc);
    }

    [Fact]
    public void Переход_из_старой_карточки_указывает_на_новую_дату()
    {
        var original = Event();
        var moved = Event(hour: 840);
        Observe([]);
        Observe([original]);
        Observe([moved]);
        var added = Assert.Single(Cards, c => c.Kind == ChangeKind.Added);
        Assert.Equal(original.StartUtc, added.After!.StartUtc);
        Assert.Equal(moved.StartUtc, added.After.CurrentStartUtc);
        Assert.Equal(moved.Key, added.After.Key);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Диагностика_доступа_скрывает_источник_до_восстановления_прав(bool auth)
    {
        var work = Event();
        var home = Event("home", 10, Home);
        Observe([]);
        Observe([], Home);
        Observe([work]);
        Observe([home], Home);
        Assert.Equal(3, Cards.Count);
        var ids = Cards.Select(c => c.Id).Order().ToArray();
        _feed.MarkSeen(ids);
        await Reopen();
        Observe([work]);
        _latest = _latest with { Failures = [new(Home, "доступ", auth) { Problem = ReadProblem.AccessDenied }] };
        _feed.Observe(_latest);
        Assert.Equal(work.Key, Assert.Single(Cards).After!.Key);
        Observe([home], Home);
        Assert.Equal(ids, Cards.Select(c => c.Id).Order().ToArray());
        Assert.All(Cards, c => Assert.True(c.Seen));
        _latest = _latest with { Failures = [new(Home, "доступ", auth) { Problem = ReadProblem.AccessDenied }] };
        _feed.Observe(_latest);
        Assert.Single(Cards);
        Observe([home], Home, calendars: [Calendar(Home) with { CanEdit = false }]);
        Assert.Equal(work.Key, Assert.Single(Cards).After!.Key);
    }

    [Fact]
    public void При_переполнении_базы_отдельный_календарь_не_порождает_поток_отмен()
    {
        Observe([Event()]);
        var lots = Enumerable.Range(0, CalendarChangesStore.MaxEvents + 1).Select(i => Event(i.ToString())).ToArray();
        Observe(lots);
        Assert.True(_feed.Incomplete);
        Assert.Empty(Cards);
        Observe([Event("fresh"), Event("fresh2")]);
        Assert.False(_feed.Incomplete);
        Assert.Empty(Cards);
    }

    [Fact]
    public async Task Ближний_опрос_без_изменений_не_переписывает_защищённый_кэш()
    {
        var e = Event();
        Observe([e, Event("far", 720)]);
        await _feed.FlushAsync();
        var original = await File.ReadAllBytesAsync(FileName);
        Observe([e], full: false);
        await _feed.FlushAsync();
        Assert.Equal(original, await File.ReadAllBytesAsync(FileName));
        Observe([e with { Location = "зал 2" }], full: false);
        await _feed.FlushAsync();
        Assert.NotEqual(original, await File.ReadAllBytesAsync(FileName));
        Assert.Equal(ChangeKind.Location, Assert.Single(Cards).Kind);
    }

    [Fact]
    public async Task Для_истории_Exchange_и_iCloud_осталась_привязка_1_8()
    {
        Observe([Event()]);
        await _feed.FlushAsync();
        var legacy = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            "WinCal.Changes.v1", "server", "owner", "mail", "https://caldav.icloud.com", "personal",
        }));
        var plain = ProtectedData.Unprotect(await File.ReadAllBytesAsync(FileName), legacy, DataProtectionScope.CurrentUser);
        Assert.Equal(1, JsonSerializer.Deserialize<ChangeFile>(plain)!.Version);
    }

    [Fact]
    public void Лимит_числа_карточек_и_срок_хранения()
    {
        Observe([]);
        var lots = Enumerable.Range(0, CalendarChangesStore.MaxCards + 5)
            .Select(i => Event(i.ToString(), i)).ToArray();
        Observe(lots);
        Assert.Equal(CalendarChangesStore.MaxCards, Cards.Count);
        Assert.Equal(_clock.Now, _feed.BaselineUtc);
        _clock.Now = _clock.Now.AddDays(8);
        Observe([]);
        Assert.Empty(Cards);
        Assert.Equal(_clock.Now, _feed.BaselineUtc);
    }
}
