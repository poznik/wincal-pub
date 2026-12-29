using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class MeetingSearchTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 31, 23, 45, 0, DateTimeKind.Local).ToUniversalTime();
    private static readonly CalendarInfo Work = new()
        { Id = "w", Source = CalendarSource.Exchange, Name = "Общий график", Color = "orange" };
    private static readonly CalendarInfo Home = new()
        { Id = "h", Source = CalendarSource.ICloud, Name = "Домашние дела", Color = "green" };
    private static readonly SyncProgress[] Progress =
        [new(Work.Source, Now, null, null, null), new(Home.Source, Now, null, null, null)];

    private static readonly SyncWindow Full = new(Now.AddSeconds(-10), Now, Now.AddDays(-7), Now.AddDays(90));
    private static readonly SyncWindow Later = Full with
        { FromUtc = Full.FromUtc.AddMinutes(2), ToUtc = Full.ToUtc.AddMinutes(2) };
    private static readonly SyncWindow Near = Full with { FromUtc = Now.AddDays(-1), ToUtc = Now.AddDays(2) };
    private static readonly SearchRequest Request = new(Guid.NewGuid().ToString("D"), "поиск", "all", false, 40);

    private static CalEvent Item(string id, int day, bool personal = false) => new()
    {
        Source = personal ? Home.Source : Work.Source, CalendarId = personal ? Home.Id : Work.Id,
        ExternalId = id, Revision = "server-revision", Subject = personal ? "Поиск · личное" : "Поиск · тема",
        StartUtc = Now.AddDays(day), EndUtc = Now.AddDays(day).AddHours(1),
        Body = "Секретное описание", Location = "Место встречи", OrganizerName = "Пётр",
        OrganizerEmail = "owner@example.invalid",
        Attendees = [new("Борис", "guest@example.invalid", ResponseKind.None, false, false)]
    };

    private static CalendarSnapshot View(params CalEvent[] events)
    {
        var view = new CalendarSnapshot([Work, Home], events, Now, []);
        return view with
        {
            LastFullRead = view.LastFullRead.Add(Work.Source, Full).Add(Home.Source, Later),
            LastRead = view.LastRead.Add(Work.Source, Near).Add(Home.Source, Near)
        };
    }

    private static JsonElement Results(CalendarSnapshot snapshot, SearchRequest? request = null,
        IReadOnlyList<SyncProgress>? progress = null, IReadOnlyList<string>? hidden = null) =>
        JsonSerializer.SerializeToElement(new MeetingSearch(snapshot, default)
            .Find(request ?? Request, progress ?? Progress, Now, hidden ?? [], default), Bridge.Json);

    [Fact]
    public void Дальние_даты_и_точные_ключи_без_описания_и_участников_в_ответе()
    {
        var item = Item("far", 83);
        var query = Request with { Query = "ПОИСК петр общий место секретное борис" };
        var answer = Results(View(item), query);
        Assert.True(answer.GetProperty("ok").GetBoolean());
        Assert.Equal(query.RequestId, answer.GetProperty("requestId").GetString());
        var row = Assert.Single(answer.GetProperty("items").EnumerateArray());
        Assert.Equal(item.Key, row.GetProperty("id").GetString());
        Assert.Equal(item.StartUtc.ToLocalTime().ToString("s"), row.GetProperty("startLocal").GetString());
        Assert.Equal(item.EndUtc.ToLocalTime().ToString("s"), row.GetProperty("endLocal").GetString());
        Assert.Equal(Work.Id, row.GetProperty("calendarId").GetString());
        Assert.Equal(item.Subject, row.GetProperty("subject").GetString());
        Assert.Equal("Пётр", row.GetProperty("organizer").GetString());
        Assert.Equal(["Тема", "Организатор", "Участники", "Место", "Описание", "Календарь"],
            row.GetProperty("matchedFields").EnumerateArray().Select(e => e.GetString()));
        foreach (var secret in new[] { "Секретное", "Борис", "example.invalid", "Место встречи",
            "server-revision", query.Query }) Assert.DoesNotContain(secret, answer.GetRawText());
    }

    [Fact]
    public void Предстоящие_на_переходе_года_и_сохранение_полных_границ_после_ближнего_чтения()
    {
        var answer = Results(View(Item("now", 0), Item("old", -1)), Request with { Filter = "upcoming" });
        Assert.False(answer.GetProperty("partial").GetBoolean());
        Assert.Equal(Later.FromUtc.ToLocalTime().ToString("s"), answer.GetProperty("fromLocal").GetString());
        Assert.Equal(Full.ToUtc.ToLocalTime().ToString("s"), answer.GetProperty("toLocal").GetString());
        var coverage = answer.GetProperty("coverage").EnumerateArray().ToArray();
        Assert.Equal(["Exchange", "iCloud"], coverage.Select(c => c.GetProperty("source").GetString()));
        Assert.Equal(Full.FromUtc.ToLocalTime().ToString("s"), coverage[0].GetProperty("fromLocal").GetString());
        Assert.Equal(Later.ToUtc.ToLocalTime().ToString("s"), coverage[1].GetProperty("toLocal").GetString());
        var row = Assert.Single(answer.GetProperty("items").EnumerateArray());
        Assert.Equal("2026-12-31T23:45:00", row.GetProperty("startLocal").GetString());
        Assert.Equal("2027-01-01T00:45:00", row.GetProperty("endLocal").GetString());
    }

    [Fact]
    public void Во_время_загрузки_и_при_отказе_сохраняются_доступные_результаты_с_предупреждением()
    {
        var view = View(Item("id", 1));
        var pending = view with
        {
            Calendars = [Work], LastFullRead = view.LastFullRead.Remove(Home.Source),
            LastRead = view.LastRead.Remove(Home.Source)
        };
        var failure = view with { Failures = [new(Home.Source, "закрытая причина", true)] };
        foreach (var result in new[]
        {
            Results(pending), Results(failure),
            Results(view, progress: [Progress[0], Progress[1] with { PausedUntilUtc = Now.AddMinutes(1) }])
        })
        {
            Assert.True(result.GetProperty("partial").GetBoolean());
            Assert.Equal(1, result.GetProperty("total").GetInt32());
            Assert.True(result.GetProperty("coverage")[1].GetProperty("partial").GetBoolean());
            Assert.DoesNotContain("закрытая причина", result.GetRawText());
        }
        var fresh = Results(pending, progress: [Progress[0]]);
        Assert.False(fresh.GetProperty("partial").GetBoolean());
        Assert.Single(fresh.GetProperty("coverage").EnumerateArray());
    }

    [Fact]
    public void Окна_без_общего_пересечения_или_только_ближняя_загрузка_не_дают_ложных_границ()
    {
        var view = View();
        var later = Full with { FromUtc = Full.ToUtc, ToUtc = Full.ToUtc.AddDays(7) };
        foreach (var snapshot in new[]
        {
            view with { LastFullRead = view.LastFullRead.Clear() },
            view with { LastFullRead = view.LastFullRead.SetItem(Home.Source, later) },
        })
        {
            var answer = Results(snapshot);
            Assert.True(answer.GetProperty("partial").GetBoolean());
            Assert.False(answer.TryGetProperty("fromLocal", out _));
            Assert.False(answer.TryGetProperty("toLocal", out _));
        }
    }

    [Fact]
    public void Скрытые_названия_попадают_в_выдачу_только_при_явном_включении()
    {
        var view = View(Item("work", 1), Item("hidden", 2, true));
        var index = new MeetingSearch(view, default);
        JsonElement Run(bool include) => JsonSerializer.SerializeToElement(index.Find(
            Request with { IncludeHidden = include }, Progress, Now, [Home.Id], default), Bridge.Json);
        var hidden = Run(false);
        Assert.Equal(1, hidden.GetProperty("total").GetInt32());
        Assert.DoesNotContain("личное", hidden.GetRawText());
        var all = Run(true);
        Assert.Equal(2, all.GetProperty("total").GetInt32());
        Assert.True(all.GetProperty("items")[1].GetProperty("hidden").GetBoolean());
        Assert.DoesNotContain("личное", Run(false).GetRawText());
    }

    [Fact]
    public void Пустой_или_некорректный_запрос_не_возвращает_все_встречи()
    {
        var view = View(Item("id", 0));
        var empty = Results(view, Request with { Query = "   " });
        Assert.True(empty.GetProperty("ok").GetBoolean());
        Assert.Equal(0, empty.GetProperty("total").GetInt32());
        Assert.NotEmpty(empty.GetProperty("message").GetString()!);
        foreach (var query in new[]
        {
            Request with { Query = "поиск".PadRight(257) }, Request with { Query = null! },
            Request with { Filter = "broken" }, Request with { Limit = -1 }, Request with { RequestId = "bad-id" }
        })
        {
            var answer = Results(view, query);
            Assert.False(answer.GetProperty("ok").GetBoolean());
            Assert.Equal(0, answer.GetProperty("total").GetInt32());
            Assert.Empty(answer.GetProperty("items").EnumerateArray());
        }
    }

    [Fact]
    public void Страницы_и_новый_снимок_не_смешивают_результаты_аккаунтов()
    {
        var many = View(Enumerable.Range(0, 81).Select(i => Item($"previous-{i}", i)).ToArray());
        foreach (var (limit, expected) in new[] { (40, 40), (80, 80), (120, 81) })
        {
            var answer = Results(many, Request with { Limit = limit });
            Assert.Equal(81, answer.GetProperty("total").GetInt32());
            Assert.Equal(expected, answer.GetProperty("items").GetArrayLength());
        }
        var account = Results(View(Item("new", 1)));
        Assert.DoesNotContain("previous-", account.GetRawText());
        var index = new MeetingSearch(many, default);
        Assert.Throws<OperationCanceledException>(() =>
            index.Find(Request, Progress, Now, [], new CancellationToken(true)));
    }
}
