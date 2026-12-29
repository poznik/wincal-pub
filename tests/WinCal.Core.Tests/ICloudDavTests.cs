using System.Net;
using System.Net.Http.Headers;
using System.Text;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

public partial class ICloudDavTests
{
    private static readonly DateTime From = new(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = From.AddMonths(1);
    private const string Root = "https://caldav.icloud.com/";
    private const string Partition = "https://p26-caldav.icloud.com/";
    private const string Tag = "\"a1\"";
    private const string TagAfterEdit = "\"a2\"";
    private const string Home = "icloud:home";
    private const string CalendarUrl = "/1/calendars/home/";
    private const string EventUrl = CalendarUrl + "server.ics";
    private const string Weekly = "RRULE:FREQ=WEEKLY;COUNT=3";
    private const string Guest = "ATTENDEE;CN=Гость:mailto:guest@example.com";

    private static string Event(string fields = "", string exception = "") => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Test//RU
        BEGIN:VEVENT
        UID:a
        SUMMARY:Бассейн
        DTSTART:20260708T070000Z
        DTEND:20260708T073000Z
        {fields}
        END:VEVENT
        {exception}
        END:VCALENDAR
        """;

    private static string Collection(string name, string? privileges, string owner = "/1/principal/") => $"""
        <response>
          <href>/1/calendars/{name}/</href>
          <propstat>
            <prop>
              <displayname>{name}</displayname>
              <resourcetype><collection/><C:calendar/></resourcetype>
              <owner><href>{owner}</href></owner>
              {(privileges == null ? "" : $"<current-user-privilege-set>{privileges}</current-user-privilege-set>")}
            </prop>
            <status>HTTP/1.1 200 OK</status>
          </propstat>
        </response>
        """;

    private const string Write = "<privilege><write/></privilege>";
    private const string Read = "<privilege><read/></privilege>";

    // Все запросы остаются в процессе. Состояние сервера меняется между действиями клиента.
    private sealed class Dav : HttpMessageHandler
    {
        public string Principal = "/1/principal/";
        public string? Redirect;
        public string Directory = Collection("home", Write);
        public string Ics = Event(Weekly);
        public string? Report;
        public string? BrokenCalendar;
        public string? CurrentTag = Tag;
        public string? UpdatedTag = TagAfterEdit;
        public string? ResourceTag = Tag;
        public HttpStatusCode SaveStatus = HttpStatusCode.NoContent;
        public bool LostReply;
        public List<Uri> Requests { get; } = [];
        public List<(string Method, string? Match, string? Text, string? Destination)> Writes { get; } = [];

        public ICloudSource Client(string root = Root) =>
            new(new ICloudOptions { RootUrl = root, UserName = "test", AppPassword = "test" }, this);

        private static HttpResponseMessage Multi(string body) => new(HttpStatusCode.MultiStatus)
        {
            Content = new StringContent($"""
                <multistatus xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">{body}</multistatus>
                """, Encoding.UTF8, "application/xml"),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            var url = request.RequestUri!;
            Requests.Add(url);
            if (Redirect is not null && Requests.Count == 1)
                return new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Headers = { Location = new Uri(Redirect) } };

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            switch (request.Method.Method)
            {
                case "PROPFIND":
                    if (url.AbsolutePath == "/1/calendars/")
                    {
                        Assert.Contains("current-user-privilege-set", body);
                        Assert.Contains("owner", body);
                        return Multi(Directory);
                    }
                    return Multi($"""
                        <response><propstat><prop>
                          <current-user-principal><href>{Principal}</href></current-user-principal>
                          <C:calendar-home-set><href>/1/calendars/</href></C:calendar-home-set>
                        </prop><status>HTTP/1.1 200 OK</status></propstat></response>
                        """);
                case "REPORT":
                    Assert.Contains("getetag", body);
                    if (url.AbsolutePath == BrokenCalendar)
                        return Multi("<response><status>HTTP/1.1 403 Forbidden</status></response>");
                    return Multi(Report ?? $"""
                        <response>
                          <href>{EventUrl}</href>
                          <propstat><prop>
                            <getetag>{ResourceTag}</getetag>
                            <C:calendar-data><![CDATA[{Ics}]]></C:calendar-data>
                          </prop><status>HTTP/1.1 200 OK</status></propstat>
                        </response>
                        """);
                case "GET":
                    Assert.Equal(Tag, Assert.Single(request.Headers.IfMatch).ToString());
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(Ics),
                        Headers = { ETag = CurrentTag is null ? null : EntityTagHeaderValue.Parse(CurrentTag) },
                    };
                case "DELETE":
                case "PUT":
                case "MOVE":
                    var match = request.Headers.IfMatch.SingleOrDefault()?.ToString();
                    if (match is null) Assert.Equal("*", Assert.Single(request.Headers.IfNoneMatch).Tag);
                    var destination = request.Headers.TryGetValues("Destination", out var targets)
                        ? targets.Single() : null;
                    Writes.Add((request.Method.Method, match, body, destination));
                    if (request.Method.Method == "MOVE")
                        Assert.Equal("F", Assert.Single(request.Headers.GetValues("Overwrite")));
                    if (LostReply) throw new HttpRequestException("Потерян ответ сервера");
                    return new HttpResponseMessage(SaveStatus)
                    {
                        Headers = { ETag = UpdatedTag is null ? null : EntityTagHeaderValue.Parse(UpdatedTag) },
                    };
                default:
                    throw new InvalidOperationException("Неожиданный запрос");
            }
        }
    }

    [Fact]
    public async Task Первая_ошибка_REPORT_сохраняет_список_для_диагностики_без_ложных_нулей()
    {
        var dav = new Dav
        {
            Directory = Collection("home", Write) + Collection("shared", Read) + Collection("other", null),
            BrokenCalendar = "/1/calendars/shared/",
        };
        using var source = dav.Client();
        using var sync = new SyncService(new CalendarService([source]));
        Assert.False(await sync.RefreshNowAsync(true));
        Assert.Empty(sync.Latest!.Calendars);
        var status = Assert.Single(sync.Describe(sync.Latest, DateOnly.FromDateTime(DateTime.Today)));
        Assert.All(status.Calendars, calendar => Assert.Null(calendar.Count));
        Assert.Equal([false, true, false], status.Calendars.Select(c => c.Failed));
        Assert.Equal(new CalendarPermissions(true, true, true), status.Calendars[0].Calendar.EffectiveRights);
        Assert.Equal(new CalendarPermissions(false, false, false), status.Calendars[1].Calendar.EffectiveRights);
        Assert.Null(status.Calendars[2].Calendar.EffectiveRights);
        Assert.Equal(5, dav.Requests.Count);
    }

    [Fact]
    public async Task Частичный_REPORT_показывает_конкретный_календарь_и_не_подменяет_снимок()
    {
        var dav = new Dav { Directory = Collection("home", Write) + Collection("shared", Read) };
        using var source = dav.Client();
        using var sync = new SyncService(new CalendarService([source]));
        var progress = new List<int>();
        sync.StatusChanged += () => progress.Add(sync.Progress.Single().Current!.CalendarIndex);
        Assert.True(await sync.RefreshNowAsync());
        var first = sync.Latest!;
        dav.BrokenCalendar = "/1/calendars/shared/";
        Assert.False(await sync.RefreshNowAsync());
        Assert.Equal([0, 1, 2, 0, 1, 2], progress);
        var failed = sync.Latest!;
        Assert.Equal(first.Calendars, failed.Calendars);
        Assert.Equal(first.LastRead, failed.LastRead);
        Assert.Equal(first.Events, failed.Events);
        var failure = Assert.Single(failed.Failures);
        Assert.Equal("icloud:shared", failure.Calendar!.Id);
        Assert.Equal(ReadProblem.Incomplete, failure.Problem);
        var before = dav.Requests.Count;
        var status = Assert.Single(SourceStatus.Describe(sync.Progress, failed, DateOnly.FromDateTime(DateTime.Today)));
        Assert.False(status.Calendars[0].Failed);
        Assert.True(status.Calendars[1].Failed);
        Assert.False(status.Calendars[1].Calendar.CanEdit);
        Assert.Equal(before, dav.Requests.Count);
        dav.BrokenCalendar = null;
        Assert.True(await sync.RefreshNowAsync());
        Assert.Empty(sync.Latest!.Failures);
        Assert.NotSame(first.LastRead, sync.Latest.LastRead);
    }

    [Fact]
    public async Task Переход_на_сервер_раздела_сохраняет_доверенный_адрес()
    {
        var dav = new Dav { Redirect = Partition };
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[1];
        Assert.Equal(Partition.TrimEnd('/') + EventUrl, e.ResourceUrl);
        Assert.Equal(Tag, e.Revision);
        Assert.All(dav.Requests.Skip(1), url => Assert.Equal("p26-caldav.icloud.com", url.Host));
    }

    [Theory]
    [InlineData("http://caldav.icloud.com/")]
    [InlineData("https://p1-caldav.icloud.com.example.org/")]
    [InlineData("https://p1-caldav.icloud.com:8443/")]
    [InlineData("https://user@caldav.icloud.com/")]
    [InlineData("https://mail.icloud.com/")]
    public async Task Недоверенный_адрес_отклонён_до_авторизации(string url)
    {
        var root = new Dav();
        using var direct = root.Client(url);
        await Assert.ThrowsAsync<InvalidOperationException>(() => direct.GetCalendarsAsync());
        Assert.Empty(root.Requests);

        var redirect = new Dav { Redirect = url };
        using var redirected = redirect.Client();
        await Assert.ThrowsAsync<InvalidOperationException>(() => redirected.GetCalendarsAsync());
        Assert.Single(redirect.Requests);

        var href = new Dav { Principal = url };
        using var linked = href.Client();
        await Assert.ThrowsAsync<InvalidOperationException>(() => linked.GetCalendarsAsync());
        Assert.Single(href.Requests);
    }

    [Fact]
    public async Task Полный_опрос_обновляет_список_и_права_коллекций()
    {
        var dav = new Dav { Directory = Collection("home", null) + Collection("other", null, "/2/principal/") };
        using var source = dav.Client();
        var calendars = await source.GetCalendarsAsync();
        Assert.True(calendars[0].CanCreate);
        Assert.False(calendars[1].CanCreate);

        dav.Directory = Collection("home", Read) + Collection("work", "<privilege><bind/></privilege>");
        Assert.Equal(calendars, await source.GetCalendarsAsync());
        Assert.Equal(3, dav.Requests.Count);
        var fresh = await source.GetCalendarsAsync(true, default);
        Assert.Equal(4, dav.Requests.Count);
        Assert.Equal(["home", "work"], fresh.Select(c => c.Name));
        Assert.False(fresh[0].CanCreate || fresh[0].CanEdit || fresh[0].CanDelete);
        Assert.True(fresh[1].CanCreate);
        Assert.False(fresh[1].CanEdit || fresh[1].CanDelete);
    }

    [Fact]
    public async Task Права_перепроверяются_после_открытия_формы()
    {
        var dav = new Dav();
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[0];
        dav.Directory = Collection("home", Read);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.CreateAsync(Home, "A", From, To));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.UpdateEventAsync(e, new EventEdit { Subject = "B" }, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(e, true));
        Assert.Empty(dav.Writes);
    }

    [Theory]
    [InlineData("<response><status>HTTP/1.1 403 Forbidden</status></response>")]
    [InlineData("<response><propstat><prop><C:calendar-data/></prop><status>HTTP/1.1 404 Not Found</status></propstat></response>")]
    [InlineData("<response><href>/1/calendars/home/a.ics</href><propstat><prop><C:calendar-data>broken</C:calendar-data></prop><status>HTTP/1.1 200 OK</status></propstat></response>")]
    public async Task Неполный_207_не_считается_успешным_чтением(string broken)
    {
        var dav = new Dav { Report = broken };
        using var source = dav.Client();
        await Assert.ThrowsAsync<InvalidDataException>(() => source.GetEventsAsync(From, To));
    }

    [Fact]
    public async Task Одна_дата_удаляется_исключением_с_контролем_версии()
    {
        var dav = new Dav();
        using var source = dav.Client();
        var all = await source.GetEventsAsync(From, To);
        var middle = all[1];
        Assert.True(middle.Recurring);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(middle, null));
        Assert.Empty(dav.Writes);
        await source.DeleteEventAsync(middle, false);
        var saved = Assert.Single(dav.Writes);
        Assert.Equal("PUT", saved.Method);
        Assert.Equal(Tag, saved.Match);
        Assert.Contains("EXDATE:20260715T070000Z", saved.Text);
        Assert.Equal([8, 22], ICloudSource.Parse(saved.Text!, Home, From, To, null).Select(e => e.StartUtc.Day));
        await source.DeleteEventAsync(middle, true);
        Assert.Equal(("DELETE", Tag), (dav.Writes[1].Method, dav.Writes[1].Match));
    }

    [Fact]
    public async Task При_удалении_перенесённой_даты_исключается_исходная()
    {
        var dav = new Dav { Ics = Event(Weekly, """
            BEGIN:VEVENT
            UID:a
            RECURRENCE-ID:20260715T070000Z
            DTSTART:20260716T110000Z
            DTEND:20260716T120000Z
            SUMMARY:Позже
            END:VEVENT
            """) };
        using var source = dav.Client();
        var selected = (await source.GetEventsAsync(From, To)).Single(e => e.StartUtc.Day == 16);
        await source.DeleteEventAsync(selected, false);
        var saved = Assert.Single(dav.Writes).Text!;
        Assert.Contains("EXDATE:20260715T070000Z", saved);
        Assert.Equal([8, 22], ICloudSource.Parse(saved, Home, From, To, null).Select(e => e.StartUtc.Day));
    }

    [Theory]
    [InlineData("DTSTART;VALUE=DATE:20260708", "DTEND;VALUE=DATE:20260709")]
    [InlineData("DTSTART:20260708T090000", "DTEND:20260708T093000")]
    [InlineData("DTSTART;TZID=Europe/Moscow:20260708T090000", "DTEND;TZID=Europe/Moscow:20260708T093000")]
    public async Task Удаление_даты_сохраняет_часы_исходного_ряда(string start, string end)
    {
        var dav = new Dav { Ics = Event(Weekly)
            .Replace("DTSTART:20260708T070000Z", start).Replace("DTEND:20260708T073000Z", end) };
        using var source = dav.Client();
        var events = await source.GetEventsAsync(From, To);
        await source.DeleteEventAsync(events[1], false);
        var saved = Assert.Single(dav.Writes).Text!;
        var after = ICloudSource.Parse(saved, Home, From, To, null);
        Assert.Equal([events[0].Key, events[2].Key], after.Select(e => e.Key));
    }

    [Fact]
    public async Task Участники_в_серверной_копии_блокируют_запись_и_удаление()
    {
        var dav = new Dav();
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[1];
        dav.Ics = Event(Weekly + "\n" + Guest);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(e, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(e, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.UpdateEventAsync(e, new EventEdit { Subject = "B" }, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadTransferAsync(e));
        Assert.Empty(dav.Writes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("\"changed\"")]
    [InlineData("W/\"a1\"")]
    public async Task Несовпадение_версии_исключает_изменение(string? tag)
    {
        var dav = new Dav { CurrentTag = tag };
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[1];
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(e, true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadTransferAsync(e));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CalendarTransfer(null, source).PrepareAsync(e, Personal, Other, new()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.UpdateEventAsync(e, new EventEdit { Subject = "B" }, false));
        Assert.Empty(dav.Writes);
    }

    [Fact]
    public async Task Отказ_записи_не_повторяется()
    {
        var dav = new Dav { SaveStatus = HttpStatusCode.PreconditionFailed };
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[1];
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.UpdateEventAsync(e, new EventEdit { Subject = "B" }, false));
        Assert.Equal(Tag, Assert.Single(dav.Writes).Match);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("W/\"a1\"")]
    [InlineData("*")]
    public async Task Без_подтверждённой_версии_при_открытии_формы_не_пишем(string? tag)
    {
        var dav = new Dav { ResourceTag = tag };
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[0];
        Assert.Null(e.Revision);
        var reads = dav.Requests.Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.DeleteEventAsync(e, true));
        Assert.Equal(reads, dav.Requests.Count);
        Assert.Empty(dav.Writes);
    }

    [Fact]
    public async Task Отказ_входа_при_записи_блокирует_также_опрос()
    {
        var dav = new Dav { SaveStatus = HttpStatusCode.Unauthorized };
        using var source = dav.Client();
        var e = (await source.GetEventsAsync(From, To))[0];
        await Assert.ThrowsAsync<SourceAuthException>(() => source.DeleteEventAsync(e, true));
        var reads = dav.Requests.Count;
        await Assert.ThrowsAsync<SourceAuthException>(() => source.GetEventsAsync(From, To));
        Assert.Equal(reads, dav.Requests.Count);
        Assert.Single(dav.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Перенос_после_правки_требует_свежий_ETag(bool withTag)
    {
        var dav = new Dav { Ics = Event(), UpdatedTag = withTag ? TagAfterEdit : null };
        using var source = dav.Client();
        var e = Assert.Single(await source.GetEventsAsync(From, To));
        dav.Directory += Collection("other", Write);
        var transfer = new CalendarTransfer(null, source);
        var plan = await transfer.PrepareAsync(e, Personal, Other, new EventEdit { Subject = "Позже" });
        Assert.Empty(dav.Writes);
        var move = transfer.ExecuteAsync(plan, TransferMode.Move);
        if (withTag)
        {
            await move;
            Assert.Equal(2, dav.Writes.Count);
            var saved = dav.Writes[1];
            Assert.Equal(("MOVE", TagAfterEdit), (saved.Method, saved.Match));
            Assert.Equal(Root + "1/calendars/other/server.ics", saved.Destination);
        }
        else
        {
            var error = await Assert.ThrowsAsync<TransferIncompleteException>(() => move);
            Assert.Contains("Изменения сохранены", error.Message);
            Assert.Single(dav.Writes);
        }
        Assert.Equal(("PUT", Tag), (dav.Writes[0].Method, dav.Writes[0].Match));
    }

    [Fact]
    public async Task Длинное_описание_и_признаки_сохраняются_в_обе_стороны()
    {
        var text = new string('я', 5700);
        var dav = new Dav { Ics = Event($"DESCRIPTION:{text}\nCLASS:PRIVATE\nTRANSP:TRANSPARENT") };
        using var source = dav.Client();
        var e = Assert.Single(await source.GetEventsAsync(From, To));
        Assert.True(e.Private && e.Free);
        var transfer = await source.ReadTransferAsync(e);
        Assert.Null(transfer.Rule);
        Assert.Equal(text, transfer.Body);
        Assert.Equal(Tag, transfer.Revision);
        var id = await source.CreateTransferAsync(Home, transfer);
        var saved = Assert.Single(dav.Writes);
        var copy = Assert.Single(ICloudSource.Parse(saved.Text!, Home, From, To, null));
        Assert.Equal(id, copy.ExternalId);
        Assert.True(copy.Private && copy.Free);
        Assert.Equal(text, copy.Body);
    }

    [Fact]
    public async Task Ряд_из_RDATE_не_переносится_как_одиночное_событие()
    {
        var dav = new Dav { Ics = Event("RDATE:20260709T070000Z,20260712T100000Z") };
        using var source = dav.Client();
        var dates = await source.GetEventsAsync(From, To);
        Assert.Equal(3, dates.Count);
        Assert.All(dates, e => Assert.True(e.Recurring));
        await Assert.ThrowsAsync<NotSupportedException>(() => source.ReadTransferAsync(dates[0]));
        Assert.Empty(dav.Writes);
        await source.DeleteEventAsync(dates[1], false);
        var saved = Assert.Single(dav.Writes);
        Assert.Equal([8, 12], ICloudSource.Parse(saved.Text!, Home, From, To, null).Select(e => e.StartUtc.Day));
    }

    [Theory]
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=MO,TU;BYSETPOS=1;COUNT=4")]
    [InlineData("CLASS:CONFIDENTIAL")]
    [InlineData("CATEGORIES:Семья")]
    [InlineData("ATTACH:https://example.org/doc.txt")]
    [InlineData("BEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:A\nTRIGGER:-PT15M\nEND:VALARM\nBEGIN:VALARM\nACTION:DISPLAY\nDESCRIPTION:B\nTRIGGER:-PT5M\nEND:VALARM")]
    public void Невоспроизводимые_в_Exchange_поля_отклоняются_до_переноса(string data)
    {
        Assert.Throws<NotSupportedException>(() => ICloudSource.ReadSeries(Event(data)));
    }
}
