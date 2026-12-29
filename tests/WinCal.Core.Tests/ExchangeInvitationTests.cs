using WinCal.Core.Model;
using WinCal.Core.Sources;
using static WinCal.Core.Tests.ExchangeRequestTests;

namespace WinCal.Core.Tests;

public class ExchangeInvitationTests
{
    private const string Search = """
        <m:RootFolder TotalItemsInView="1" IncludesLastItemInRange="true">
          <t:Items><t:CalendarItem><t:ItemId Id="event" ChangeKey="v0"/></t:CalendarItem></t:Items>
        </m:RootFolder>
        """;

    private const string Owner = """
        <t:Organizer><t:Mailbox>
          <t:Name>Организатор</t:Name><t:EmailAddress>owner@example.invalid</t:EmailAddress>
        </t:Mailbox></t:Organizer>
        """;

    private static string Invitation(string fields) => FullItem("Описание")
        .Replace(">Organizer<", ">NoResponseReceived<")
        .Replace(">false</t:IsMeeting>", ">true</t:IsMeeting>")
        .Replace("</t:CalendarItem>", $"<t:UID>uid</t:UID>{fields}{Owner}</t:CalendarItem>");

    [Theory]
    [InlineData("Single", "", null)]
    [InlineData("Occurrence", "", 10)]
    [InlineData("Exception", "", null)]
    [InlineData("Exception", "<t:RecurrenceId>2026-12-21T07:00:00Z</t:RecurrenceId>", 7)]
    [InlineData("Exception", "<t:OriginalStart>2026-12-21T08:00:00Z</t:OriginalStart>", 8)]
    public async Task Дата_ряда_и_получатель_приходят_с_остальными_свойствами(
        string type, string anchor, int? hour)
    {
        using var replies = new Replies(Search, Invitation($"<t:CalendarItemType>{type}</t:CalendarItemType>{anchor}"));
        var result = Assert.Single(await replies.Source().GetEventsAsync(Target.StartUtc, Target.EndUtc));
        Assert.Equal("uid", result.SeriesUid);
        Assert.Equal("owner@example.invalid", result.OrganizerEmail);
        Assert.Equal("Организатор", result.OrganizerName);
        Assert.Equal(type != "Single", result.Recurring);
        Assert.Equal(hour.HasValue ? Target.StartUtc.Date.AddHours(hour.Value) : null, result.OriginalStartUtc);
        Assert.Equal(["FindItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
        var properties = replies.Requests[1].Descendants().Select(e => (string?)e.Attribute("FieldURI"));
        foreach (var name in new[] { "UID", "RecurrenceId", "CalendarItemType", "OriginalStart" })
            Assert.Contains("calendar:" + name, properties);
    }

    [Fact]
    public async Task У_двух_дат_один_запрос_свойств_и_два_идентификатора_вхождений()
    {
        var search = Search.Replace("TotalItemsInView=\"1\"", "TotalItemsInView=\"2\"")
            .Replace("</t:Items>", """<t:CalendarItem><t:ItemId Id="second" ChangeKey="v0"/></t:CalendarItem></t:Items>""");
        var first = Invitation("<t:CalendarItemType>Occurrence</t:CalendarItemType>");
        var second = first.Replace("Id=\"event\"", "Id=\"second\"").Replace("2026-12-21T", "2026-12-22T");
        using var replies = new Replies(search, first + """
            </m:GetItemResponseMessage><m:GetItemResponseMessage ResponseClass="Success">
            <m:ResponseCode>NoError</m:ResponseCode>
            """ + second);
        var rows = await replies.Source().GetEventsAsync(Target.StartUtc, Target.EndUtc.AddDays(1));
        Assert.Equal(2, rows.Count);
        Assert.Equal(rows[0].SeriesUid, rows[1].SeriesUid);
        Assert.NotEqual(rows[0].OriginalStartUtc, rows[1].OriginalStartUtc);
        Assert.NotEqual(rows[0].Key, rows[1].Key);
        Assert.Equal(["FindItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Fact]
    public async Task Отменённое_вхождение_отдельно_от_сетки_без_описания_и_контактов()
    {
        using var replies = new Replies(Search, Invitation("""
            <t:CalendarItemType>Exception</t:CalendarItemType>
            <t:OriginalStart>2026-12-20T08:00:00Z</t:OriginalStart>
            """).Replace(">false</t:IsCancelled>", ">true</t:IsCancelled>"));
        ICalendarSource source = replies.Source();
        var cancelled = new List<CalEvent>();
        Assert.Empty(await source.ReadEventsAsync(Target.StartUtc, Target.EndUtc, _ => { }, cancelled.Add, default));
        var marker = Assert.Single(cancelled);
        Assert.True(marker.Recurring);
        Assert.Equal("uid", marker.SeriesUid);
        Assert.Equal(Target.StartUtc.AddHours(-26), marker.OriginalStartUtc);
        Assert.Empty(marker.Subject);
        Assert.Null(marker.Body);
        Assert.Null(marker.OrganizerEmail);
        Assert.Empty(marker.Attendees);
        Assert.Equal(2, replies.Requests.Count);
    }

    [Fact]
    public async Task Отмена_без_описания_и_конца_не_прерывает_опрос()
    {
        using var replies = new Replies(Search, Item("event", "v2", """
            <t:IsCancelled>true</t:IsCancelled><t:UID>uid</t:UID>
            <t:CalendarItemType>Exception</t:CalendarItemType>
            <t:RecurrenceId>2026-12-21T10:00:00Z</t:RecurrenceId>
            """));
        ICalendarSource source = replies.Source();
        var cancelled = new List<CalEvent>();
        Assert.Empty(await source.ReadEventsAsync(Target.StartUtc, Target.EndUtc, _ => { }, cancelled.Add, default));
        var marker = Assert.Single(cancelled);
        Assert.Equal("uid", marker.SeriesUid);
        Assert.Equal(Target.StartUtc, marker.OriginalStartUtc);
    }

    private static CalEvent Pending => Target with
    {
        MyResponse = ResponseKind.NoResponse, OrganizerEmail = "owner@example.invalid", SeriesUid = "uid"
    };

    [Fact]
    public async Task Ответ_с_письмом_проверяет_организатора_мастера_перед_отправкой()
    {
        using var replies = new Replies(Item("event", "v1"), Item("master", "v2", Owner + "<t:UID>uid</t:UID>"),
            Item("event", "v3"));
        await replies.Source().RespondAsync(Pending with { Recurring = true }, ResponseKind.Accepted, true, true);
        Assert.Equal(["GetItem", "GetItem", "CreateItem"], replies.Requests.Select(r => r.Name.LocalName));
        var request = replies.Requests.Last();
        Assert.Equal("SendAndSaveCopy", request.Attribute("MessageDisposition")?.Value);
        var reference = request.Descendants().Single(e => e.Name.LocalName == "ReferenceItemId");
        Assert.Equal("master", reference.Attribute("Id")?.Value);
        Assert.Equal("v2", reference.Attribute("ChangeKey")?.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<t:IsCancelled>true</t:IsCancelled>")]
    [InlineData("<t:UID>someone-else</t:UID>")]
    public async Task Нет_письма_при_отмене_смене_UID_или_неподтверждённом_адресе(string fields)
    {
        using var replies = new Replies(Item("event", "v1", fields.Length == 0 ? "" : fields + Owner));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            replies.Source().RespondAsync(Pending, ResponseKind.Accepted, notifyOrganizer: true));
        Assert.Equal("GetItem", Assert.Single(replies.Requests).Name.LocalName);
    }

    [Fact]
    public async Task Новый_адрес_организатора_мастера_отменяет_отправку_всему_ряду()
    {
        var changed = Owner.Replace("owner@", "changed@");
        using var replies = new Replies(Item("event", "v1"), Item("master", "v2", changed));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            replies.Source().RespondAsync(Pending with { Recurring = true }, ResponseKind.Accepted, true, true));
        Assert.Equal(["GetItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Fact]
    public async Task Адрес_Exchange_без_SMTP_не_подставляется_в_получателя()
    {
        using var replies = new Replies(Search, Invitation("").Replace("owner@example.invalid", "/O=work/OU=people/CN=owner"));
        var source = replies.Source();
        var e = Assert.Single(await source.GetEventsAsync(Target.StartUtc, Target.EndUtc));
        Assert.Null(e.OrganizerEmail);
        Assert.True(e.CanRespond);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.RespondAsync(e, ResponseKind.Accepted, notifyOrganizer: true));
        Assert.Equal(2, replies.Requests.Count);
    }
}
