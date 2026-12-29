using System.Collections.Immutable;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sharing;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

/// <summary>Канал, через который встречи читают другие программы этого ПК.</summary>
public class CalendarPipeTests
{
    // среда, полдень по местному времени: неделя в ответе местная
    private static readonly DateTime Noon = new(2026, 7, 29, 12, 0, 0, DateTimeKind.Local);

    private static CalEvent Event(string id, DateTime local, params Attendee[] people) => new()
    {
        Source = CalendarSource.Exchange,
        CalendarId = "work",
        ExternalId = id,
        Subject = id,
        StartUtc = local.ToUniversalTime(),
        EndUtc = local.AddMinutes(30).ToUniversalTime(),
        Attendees = people,
        Body = "служебное описание",
        JoinUrl = "https://meet.example.com/1",
        MyResponse = ResponseKind.Accepted,
        OrganizerName = "Анна Лесная",
    };

    private static CalendarView View(params CalEvent[] events) => new(
        new CalendarSnapshot(
            [new CalendarInfo { Id = "work", Source = CalendarSource.Exchange, Name = "Работа", Color = "#fff" }],
            events, Noon.ToUniversalTime(), [])
        {
            LastSuccessUtc = ImmutableDictionary<CalendarSource, DateTime>.Empty.Add(CalendarSource.Exchange, Noon.ToUniversalTime()),
        },
        [CalendarSource.Exchange], ["me@example.com"]);

    private static JsonElement Ask(string question, CalendarView? view) =>
        JsonDocument.Parse(CalendarPipe.Answer(question, view, Noon)).RootElement;

    private static long Ms(DateTime local) => new DateTimeOffset(local).ToUnixTimeMilliseconds();

    private static string Range(DateTime from, DateTime to) => $$"""{"get":"events","from":{{Ms(from)}},"to":{{Ms(to)}}}""";

    [Fact]
    public void Приватная_встреча_скрыта_в_канале_и_обоих_уведомлениях()
    {
        var e = Event("private-subject", Noon,
            new Attendee("private-person", "p@example.com", ResponseKind.Accepted, false, false)) with { Private = true };
        var range = Range(Noon, Noon.AddHours(1));
        var item = Ask(range, View(e)).GetProperty("events")[0];
        Assert.Equal("Занято", item.GetProperty("title").GetString());
        Assert.DoesNotContain("private-subject", item.ToString());
        Assert.Empty(item.GetProperty("people").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("link").ValueKind);
        Assert.Equal(item.GetProperty("key").GetString(), Ask(range, View(e)).GetProperty("events")[0].GetProperty("key").GetString());
        var content = MeetingAlert.Describe(e, 0, e.StartUtc, false);
        Assert.False(content.CanJoin);
        Assert.Equal("Занято", content.Subject);
        var xml = MeetingAlert.Xml(e, 0, e.StartUtc, false);
        Assert.DoesNotContain(e.Subject, xml);
        Assert.DoesNotContain("join", xml);
    }

    [Fact]
    public void Канал_отдаёт_распознанную_пользовательскую_ссылку_только_для_открытого_события()
    {
        const string url = "https://video.example.org/team";
        var e = Event("meeting", Noon) with { LinkSources = ["https://example.org/plan.pdf", url], JoinUrl = null };
        var range = Range(Noon, Noon.AddHours(1));
        var view = View(e) with { Presentation = new() { MeetingDomains = ["video.example.org"] } };
        Assert.Equal(url, Ask(range, view).GetProperty("events")[0].GetProperty("link").GetString());
        var hidden = view with { Presentation = view.Presentation with { ProtectPipe = true, Mode = PresentationSettings.Busy } };
        Assert.DoesNotContain("video.example.org", Ask(range, hidden).ToString());
    }

    [Fact]
    public void Режим_показа_распространяется_на_канал_только_по_выбору()
    {
        var e = Event("private-meeting", Noon) with { MyResponse = ResponseKind.Declined };
        var range = Range(Noon, Noon.AddHours(1));
        var options = new PresentationSettings { Mode = PresentationSettings.Maximum };
        var screen = View(e) with { Presentation = options };
        var shared = screen with { Presentation = options with { ProtectPipe = true } };
        Assert.Equal("private-meeting", Ask(range, screen).GetProperty("events")[0].GetProperty("title").GetString());
        var item = Ask(range, shared).GetProperty("events")[0];
        Assert.Equal("Занято", item.GetProperty("title").GetString());
        Assert.True(item.GetProperty("free").GetBoolean());
        Assert.Equal("none", item.GetProperty("response").GetString());
        Assert.Empty(item.GetProperty("people").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("link").ValueKind);
        Assert.DoesNotContain("private-meeting", item.ToString());
        Assert.DoesNotContain("work", item.ToString());
        var calendar = Ask("""{"get":"calendars"}""", shared).GetProperty("calendars")[0];
        Assert.Equal("Календари", calendar.GetProperty("group").GetString());
        Assert.Equal("Занято", calendar.GetProperty("name").GetString());
        Assert.Equal(calendar.GetProperty("id").GetString(), item.GetProperty("calendar").GetString());
    }

    [Fact]
    public void События_отдаются_те_что_задевают_промежуток()
    {
        var view = View(Event("раньше", Noon.AddHours(-3)), Event("началось", Noon.AddMinutes(-10)), Event("позже", Noon.AddHours(3)));
        var events = Ask(Range(Noon, Noon.AddHours(1)), view).GetProperty("events").EnumerateArray().ToList();

        var only = Assert.Single(events);
        Assert.Equal("началось", only.GetProperty("title").GetString());
        Assert.Equal(Ms(Noon.AddMinutes(-10)), only.GetProperty("start").GetInt64());
        Assert.Equal(Ms(Noon.AddMinutes(20)), only.GetProperty("end").GetInt64());
        Assert.Equal("accepted", only.GetProperty("response").GetString());
        Assert.Equal("https://meet.example.com/1", only.GetProperty("link").GetString());
    }

    [Fact]
    public void Описание_встречи_наружу_не_уходит()
    {
        var text = CalendarPipe.Answer(Range(Noon, Noon.AddHours(1)), View(Event("встреча", Noon)), Noon);
        Assert.DoesNotContain("body", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("служебное", JsonDocument.Parse(text).RootElement.ToString());
    }

    [Fact]
    public void Себя_среди_участников_видно_а_организатор_добавлен()
    {
        var view = View(Event("встреча", Noon,
            new Attendee("Я Сам", "ME@example.com", ResponseKind.Accepted, false, false),
            new Attendee("Пётр Полевой", "p@example.com", ResponseKind.Unknown, true, false)));
        var people = Ask(Range(Noon, Noon.AddHours(1)), view).GetProperty("events")[0].GetProperty("people").EnumerateArray()
            .Select(p => (p.GetProperty("name").GetString(), p.GetProperty("me").GetBoolean())).ToList();

        Assert.Equal([("Анна Лесная", false), ("Я Сам", true), ("Пётр Полевой", false)], people);
    }

    [Fact]
    public void Организатор_не_повторяется_и_у_своей_встречи_это_я()
    {
        var mine = Event("своя", Noon, new Attendee("Анна Лесная", null, ResponseKind.Accepted, false, true)) with
        {
            MyResponse = ResponseKind.Organizer,
        };
        var people = Ask(Range(Noon, Noon.AddHours(1)), View(mine)).GetProperty("events")[0].GetProperty("people");
        Assert.True(Assert.Single(people.EnumerateArray()).GetProperty("me").GetBoolean());

        // личный блок времени без участников остаётся без людей
        var block = Ask(Range(Noon, Noon.AddHours(1)), View(Event("блок", Noon))).GetProperty("events")[0].GetProperty("people");
        Assert.Empty(block.EnumerateArray());
    }

    [Fact]
    public void Календари_со_счётчиком_недели()
    {
        var monday = Noon.Date.AddDays(-2);
        var view = View(Event("воскресенье", monday.AddMinutes(-60)), Event("понедельник", monday), Event("конец недели", monday.AddDays(7).AddMinutes(-60)),
            Event("следующая", monday.AddDays(7)));
        var answer = Ask("""{"get":"calendars"}""", view);

        var calendar = answer.GetProperty("calendars")[0];
        Assert.Equal(("work", "Работа", "Exchange", 2), (calendar.GetProperty("id").GetString(), calendar.GetProperty("name").GetString(),
            calendar.GetProperty("group").GetString(), calendar.GetProperty("week").GetInt32()));
        Assert.Equal(Ms(Noon), answer.GetProperty("updated").GetInt64());
        Assert.Empty(answer.GetProperty("missing").EnumerateArray());
    }

    [Fact]
    public void Молчащий_источник_назван()
    {
        var view = View(Event("встреча", Noon)) with { Sources = [CalendarSource.Exchange, CalendarSource.ICloud] };
        Assert.Equal("ICloud", Ask(Range(Noon, Noon.AddHours(1)), view).GetProperty("missing")[0].GetString());
    }

    [Theory]
    [InlineData("""{"get":"events","from":0,"to":1}""", "WinCal ещё читает календари")]
    [InlineData("""{"get":"passwords"}""", "такого вопроса канал не знает")]
    [InlineData("""{"get":"events"}""", "WinCal ещё читает календари")]
    [InlineData("""{"get":5}""", "вопрос не разобран")]
    [InlineData("[]", "вопрос не разобран")]
    [InlineData("не json", "вопрос не разобран")]
    public void На_непонятное_отвечает_ошибкой(string question, string error) =>
        Assert.Equal(error, Ask(question, null).GetProperty("error").GetString());

    [Fact]
    public async Task Живой_канал_отвечает_нескольким_и_переживает_молчуна()
    {
        var name = $"WinCal.Test.{Guid.NewGuid():N}";
        using var pipe = new CalendarPipe(() => View(Event("встреча", Noon)), name);
        pipe.Start();

        await using var silent = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await silent.ConnectAsync(5000);

        async Task<string?> Question()
        {
            await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(5000);
            await client.WriteAsync(Encoding.UTF8.GetBytes(Range(Noon, Noon.AddHours(1)) + "\n"));
            using var reader = new StreamReader(client, Encoding.UTF8);
            return await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }

        var answers = await Task.WhenAll(Question(), Question(), Question());
        Assert.All(answers, a => Assert.Contains("events", a));
    }
}
