using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sharing;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using Field = WinCal.Core.Model.CalendarSearchIndex.Field;

namespace WinCal.Core.Tests;

public class CalendarSearchTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CalendarInfo Work = new()
        { Id = "w", Source = CalendarSource.Exchange, Name = "Общий график", Color = "orange" };
    private static readonly CalendarInfo Home = new()
        { Id = "h", Source = CalendarSource.ICloud, Name = "Домашние дела", Color = "green" };

    private static CalEvent Item(string id, int minutes) => new()
    {
        Source = Work.Source, CalendarId = Work.Id, ExternalId = id,
        Subject = "Встреча в ОрлЁНКЕ", StartUtc = Now.AddMinutes(minutes), EndUtc = Now.AddMinutes(minutes + 30),
        Body = "Итоги\n Q4 [foo]+", Location = "Офис № 10",
        OrganizerName = "Пётр", OrganizerEmail = "PP@example.invalid",
        Attendees = [new("Елена", "guest@example.invalid", ResponseKind.Unknown, true, false)]
    };

    private static CalendarSearchIndex Index(params CalEvent[] events) => new([Work, Home], events);
    private static CalendarSearchIndex.Page Search(CalendarSearchIndex index, string query,
        string filter = "all", int limit = 40) => index.Find(query, filter, Now, null, limit);

    [Fact]
    public void Все_слова_обязательны_и_могут_совпасть_в_разных_полях()
    {
        var index = Index(Item("test", 0));
        var page = Search(index, "  орлеНКЕ    ОБЩИЙ\tпетр\n guest@ex ОФИС\u00a0Q4   [foo]+ ");
        var row = Assert.Single(page.Items);
        Assert.Equal(Field.Subject | Field.Calendar | Field.Organizer | Field.Attendees | Field.Location | Field.Body,
            row.MatchedFields);
        Assert.Equal("Пётр", row.Organizer);
        Assert.Single(Search(index, "ЕЛЁНА  PP@EXAMPLE.INVALID").Items);
        Assert.Empty(Search(index, "ОРЛЁНКЕ   Q4  декабря").Items);
        Assert.Empty(Search(index, "о.ис").Items);
        Assert.Empty(Search(index, "Q4|office").Items);
        Assert.Empty(Search(index, "   \n\t  ").Items);
    }

    [Fact]
    public void Длинная_строка_не_теряет_последнее_слово()
    {
        var index = Index(Item("test", 0));
        var query = string.Join(' ', Enumerable.Range(1, 60)) + " редкость";
        var many = Index(Item("many", 0) with { Body = query.Replace(" редкость", "") });
        Assert.Empty(Search(many, query).Items);
        Assert.Single(Search(many, query.Replace(" редкость", "")).Items);
        Assert.Single(Search(index, "Петр".PadRight(256)).Items);
        Assert.Throws<ArgumentOutOfRangeException>(() => Search(index, "Петр".PadRight(257)));
    }

    [Fact]
    public void Идущие_и_будущие_впереди_прошедшие_по_убыванию_граница_окончания_строгая()
    {
        var old = Item("old", -90);
        var recent = Item("recent", -30);
        var active = Item("active", -29);
        var next = Item("next", 5);
        var far = Item("future", 60 * 24 * 75);
        var index = Index(next, old, far, active, recent);
        Assert.Equal([active.Key, next.Key, far.Key, recent.Key, old.Key],
            Search(index, "встреча").Items.Select(i => i.Id));
        Assert.Equal([active.Key, next.Key, far.Key], Search(index, "встреча", "upcoming").Items.Select(i => i.Id));
        Assert.Equal([recent.Key, old.Key], Search(index, "встреча", "past").Items.Select(i => i.Id));
    }

    [Fact]
    public void Разные_даты_одного_UID_и_одновременные_встречи_сохраняют_точные_ключи()
    {
        var series = Enumerable.Range(0, 84).Select(i =>
            Item("different-" + i, 1440 * i) with { SeriesUid = "uid", Recurring = true }).ToArray();
        var same = Item("at-the-same-time", 0) with { AllDay = true };
        var index = Index([.. series, same]);
        var first = Search(index, "Общий");
        var second = Search(index, "Общий", limit: 80);
        var full = Search(index, "Общий", limit: 120);
        Assert.Equal(85, first.Total);
        Assert.Equal(40, first.Items.Count);
        Assert.Equal(80, second.Items.Count);
        Assert.Equal(first.Items, second.Items.Take(40));
        Assert.Equal(85, full.Items.Select(h => h.Id).Distinct().Count());
        Assert.Contains(full.Items, h => h.Id == same.Key && h.AllDay);
        Assert.Contains(full.Items, h => h.Id == series.Last().Key);
    }

    [Fact]
    public void Скрытые_календари_не_входят_даже_в_общий_счётчик()
    {
        var index = Index(Item("work", 10), Item("home", 20) with { Source = Home.Source, CalendarId = Home.Id });
        var result = index.Find("Встреча", "all", Now, new HashSet<string> { Home.Id }, int.MaxValue);
        Assert.Equal(1, result.Total);
        Assert.Equal(Work.Id, Assert.Single(result.Items).CalendarId);
        Assert.Equal(Home.Id, Assert.Single(Search(index, "домашние").Items).CalendarId);
    }

    [Fact]
    public void При_смене_снимка_или_запроса_вычисление_можно_прервать()
    {
        var ct = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() => new CalendarSearchIndex([], [], ct));
        Assert.Throws<OperationCanceledException>(() => Index(Item("id", 1)).Find("a", "all", Now, null, 40, ct));
    }

    private static CalEvent[] ICloud(string fields) => ICloudSource.Parse($"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Test//RU
        BEGIN:VEVENT
        UID:series
        DTSTART:20261221T100000Z
        DTEND:20261221T110000Z
        SUMMARY:Занятие
        RRULE:FREQ=DAILY;COUNT=3
        ORGANIZER;CN=Алёна:mailto:owner@example.invalid
        ATTENDEE;CN=Сафронов:mailto:guest%2Btest@example.invalid?subject=privatequery
        ATTENDEE;CN=Нина;EMAIL=nina@example.invalid:urn:uuid:abc
        LOCATION:Спортзал
        DESCRIPTION:Взять форму
        END:VEVENT
        {fields}
        END:VCALENDAR
        """, Home.Id, Now.AddDays(-1), Now.AddDays(5), null).ToArray();

    [Fact]
    public void Контакты_iCloud_общие_для_ряда_и_не_экспортируются_в_календарный_канал()
    {
        var events = ICloud("");
        Assert.Equal(3, events.Length);
        var people = events.First().SearchPeople;
        Assert.NotNull(people);
        Assert.All(events, e =>
        {
            Assert.True(e.Scheduled);
            Assert.Same(people, e.SearchPeople);
            Assert.Empty(e.Attendees);
            Assert.False(e.CanEdit || e.CanRespond);
        });
        var index = Index(events);
        var rows = Search(index, "алена owner@ Сафронов guest+test@example Нина nina@ СПОРТЗАЛ форму");
        Assert.Equal(3, rows.Total);
        Assert.All(rows.Items, h =>
        {
            Assert.Equal("Алёна", h.Organizer);
            Assert.Equal(Field.Organizer | Field.Attendees | Field.Location | Field.Body, h.MatchedFields);
        });
        Assert.Empty(Search(index, "privatequery").Items);
        Assert.Empty(Search(index, "urn:uuid").Items);

        var snapshot = new CalendarSnapshot([Home], events, Now, []);
        var view = new CalendarView(snapshot, [Home.Source], []);
        var from = new DateTimeOffset(Now).ToUnixTimeMilliseconds();
        var reply = CalendarPipe.Answer($$"""{"get":"events","from":{{from}},"to":{{from + 3600000}}}""",
            view, Now.ToLocalTime());
        var first = Assert.Single(JsonDocument.Parse(reply).RootElement.GetProperty("events").EnumerateArray());
        Assert.Empty(first.GetProperty("people").EnumerateArray());
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(events));
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(rows));
    }

    [Fact]
    public void Исключение_iCloud_имеет_собственного_организатора_и_участников()
    {
        var events = ICloud("""
            BEGIN:VEVENT
            UID:series
            RECURRENCE-ID:20261222T100000Z
            DTSTART:20261222T120000Z
            DTEND:20261222T130000Z
            ORGANIZER;EMAIL=alt@example.invalid:urn:uuid:xyz
            ATTENDEE;CN=Борис:mailto:boris@example.invalid
            SUMMARY:Отдельная дата
            END:VEVENT
            """);
        var index = Index(events);
        var item = Assert.Single(Search(index, "Борис alt@example").Items);
        Assert.Equal(Now.AddDays(1).AddHours(2), item.StartUtc);
        Assert.Equal(2, Search(index, "Нина").Total);
    }

    [Fact]
    public async Task Поиск_видит_текст_Exchange_за_границей_превью_без_повторного_чтения()
    {
        const string search = """
            <m:RootFolder TotalItemsInView="2" IncludesLastItemInRange="true">
              <t:Items>
                <t:CalendarItem><t:ItemId Id="event" ChangeKey="v0"/></t:CalendarItem>
                <t:CalendarItem><t:ItemId Id="second" ChangeKey="v0"/></t:CalendarItem>
              </t:Items>
            </m:RootFolder>
            """;
        var first = ExchangeRequestTests.FullItem(new string('x', 5000) + " фрагмент-после-превью")
            .Replace("</t:CalendarItem>", """
                <t:Organizer><t:Mailbox><t:Name>Организатор</t:Name><t:EmailAddress>owner@example.invalid</t:EmailAddress></t:Mailbox></t:Organizer>
                <t:RequiredAttendees><t:Attendee><t:Mailbox><t:Name>Семён</t:Name><t:EmailAddress>person@example.invalid</t:EmailAddress></t:Mailbox></t:Attendee></t:RequiredAttendees>
                <t:OptionalAttendees><t:Attendee><t:Mailbox><t:Name>Анна</t:Name><t:EmailAddress>guest@example.invalid</t:EmailAddress></t:Mailbox></t:Attendee></t:OptionalAttendees>
                </t:CalendarItem>
                """);
        var second = first.Replace("Id=\"event\"", "Id=\"second\"").Replace("2026-12-21T", "2026-12-22T");
        using var replies = new ExchangeRequestTests.Replies(search, first + """
            </m:GetItemResponseMessage><m:GetItemResponseMessage ResponseClass="Success">
            <m:ResponseCode>NoError</m:ResponseCode>
            """ + second);
        var events = await replies.Source().GetEventsAsync(Now, Now.AddDays(2));
        Assert.Equal(2, events.Count);
        Assert.Same(events[0].Body, events[1].Body);
        Assert.Same(events[0].SearchBody, events[1].SearchBody);
        Assert.Equal(4001, events[0].Body!.Length);
        var index = Index(events.ToArray());
        var rows = Search(index, "ОРГАНИЗАТОР owner@ Семен person@ анна guest@ фрагмент-после");
        Assert.Equal(2, rows.Total);
        Assert.All(rows.Items, h => Assert.Equal(Field.Organizer | Field.Attendees | Field.Body, h.MatchedFields));
        Assert.DoesNotContain("фрагмент-после", JsonDocument.Parse(JsonSerializer.Serialize(events)).RootElement.ToString());
        Assert.DoesNotContain("фрагмент-после", JsonDocument.Parse(JsonSerializer.Serialize(rows)).RootElement.ToString());
        Assert.Equal(["FindItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }
}
