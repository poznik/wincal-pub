using System.Net;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Microsoft.Exchange.WebServices.Data;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using Task = System.Threading.Tasks.Task;

namespace WinCal.Core.Tests;

/// <summary>Проверяем реальные запросы библиотеки EWS на ответах в памяти.</summary>
public class ExchangeRequestTests
{
    private static readonly ExchangeOptions Options = new()
    {
        Server = "example.invalid", UserName = "nobody", Email = "", Password = "",
    };

    internal static readonly CalEvent Target = new()
    {
        CalendarId = "exchange:calendar", Source = CalendarSource.Exchange,
        Subject = "Занятие", ExternalId = "event", Revision = "v1",
        StartUtc = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc),
        EndUtc = new DateTime(2026, 12, 21, 11, 0, 0, DateTimeKind.Utc),
    };

    internal sealed class Replies(params string[] replies) : HttpMessageHandler
    {
        public List<XElement> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var soap = XDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var operation = soap.Root!.Elements().Single(e => e.Name.LocalName == "Body").Elements().Single();
            Requests.Add(operation);
            var name = operation.Name.LocalName;
            var reply = replies[Requests.Count - 1];
            if (reply == "401") return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            if (reply == "503") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var body = $"""
                <?xml version="1.0" encoding="utf-8"?>
                <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"
                    xmlns:t="http://schemas.microsoft.com/exchange/services/2006/types"
                    xmlns:m="http://schemas.microsoft.com/exchange/services/2006/messages">
                  <s:Header><t:ServerVersionInfo MajorVersion="15" MinorVersion="2" MajorBuildNumber="1" MinorBuildNumber="1" Version="Exchange2013_SP1"/></s:Header>
                  <s:Body><m:{name}Response><m:ResponseMessages>
                    <m:{name}ResponseMessage ResponseClass="Success">
                      <m:ResponseCode>NoError</m:ResponseCode>{reply}
                    </m:{name}ResponseMessage>
                  </m:ResponseMessages></m:{name}Response></s:Body>
                </s:Envelope>
                """;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };
        }

        public ExchangeSource Source()
        {
            var service = new ExchangeService(ExchangeVersion.Exchange2013_SP1)
            {
                Credentials = new WebCredentials(Options.UserName, Options.Password),
                Url = new Uri("https://example.invalid/EWS/Exchange.asmx"),
            };
            // У используемой версии EWS нет публичного способа подменить транспорт.
            typeof(ExchangeServiceBase).GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, new HttpClient(this));
            return new ExchangeSource(Options, service, CredentialGuard.Isolated());
        }
    }

    internal static string Item(string id, string revision, string fields = "") =>
        $"""<m:Items><t:CalendarItem><t:ItemId Id="{id}" ChangeKey="{revision}"/>{fields}</t:CalendarItem></m:Items>""";

    private static string Search(string items) =>
        $"""<m:RootFolder TotalItemsInView="1" IncludesLastItemInRange="true"><t:Items>{items}</t:Items></m:RootFolder>""";

    internal static string FullItem(string description) => Item("event", "v1", $"""
        <t:Subject>Занятие</t:Subject><t:Sensitivity>Private</t:Sensitivity>
        <t:Body BodyType="Text">{description}</t:Body><t:ReminderIsSet>true</t:ReminderIsSet>
        <t:ReminderMinutesBeforeStart>10</t:ReminderMinutesBeforeStart><t:HasAttachments>false</t:HasAttachments>
        <t:Start>2026-12-21T10:00:00Z</t:Start><t:End>2026-12-21T11:00:00Z</t:End>
        <t:IsAllDayEvent>false</t:IsAllDayEvent><t:LegacyFreeBusyStatus>Free</t:LegacyFreeBusyStatus>
        <t:Location>Комната</t:Location><t:IsMeeting>false</t:IsMeeting><t:IsCancelled>false</t:IsCancelled>
        <t:IsRecurring>false</t:IsRecurring><t:MyResponseType>Organizer</t:MyResponseType>
        """);

    [Fact]
    public async Task Права_папки_приходят_тем_же_запросом_без_запрета_операций_над_событиями()
    {
        using var replies = new Replies("""
            <m:Folders><t:CalendarFolder>
              <t:FolderId Id="test"/><t:DisplayName>Календарь</t:DisplayName>
              <t:EffectiveRights>
                <t:CreateAssociated>false</t:CreateAssociated><t:CreateContents>true</t:CreateContents>
                <t:CreateHierarchy>false</t:CreateHierarchy><t:Delete>false</t:Delete>
                <t:Modify>true</t:Modify><t:Read>true</t:Read>
              </t:EffectiveRights>
            </t:CalendarFolder></m:Folders>
            """);
        var calendar = Assert.Single(await replies.Source().GetCalendarsAsync());
        var request = Assert.Single(replies.Requests);
        Assert.Equal("GetFolder", request.Name.LocalName);
        Assert.Contains(request.Descendants(), e => e.Attribute("FieldURI")?.Value == "folder:EffectiveRights");
        Assert.Equal(new CalendarPermissions(true, true, false), calendar.EffectiveRights);
        Assert.True(calendar.CanDelete);
    }

    [Fact]
    public async Task Сервер_может_не_прислать_права_папки()
    {
        using var replies = new Replies("""
            <m:Folders><t:CalendarFolder>
              <t:FolderId Id="test"/><t:DisplayName>Календарь</t:DisplayName>
            </t:CalendarFolder></m:Folders>
            """);
        var calendar = Assert.Single(await replies.Source().GetCalendarsAsync());
        Assert.Single(replies.Requests);
        Assert.Null(calendar.EffectiveRights);
        Assert.True(calendar.CanCreate && calendar.CanEdit && calendar.CanDelete);
    }

    [Fact]
    public async Task Перенос_использует_исходное_описание_а_не_усечённое_превью()
    {
        var text = new string('я', 6000);
        using var replies = new Replies(
            Search("""<t:CalendarItem><t:ItemId Id="event" ChangeKey="v1"/></t:CalendarItem>"""),
            FullItem(text), FullItem(text));
        var source = replies.Source();
        var target = Assert.Single(await source.GetEventsAsync(Target.StartUtc, Target.EndUtc));
        Assert.Equal(4001, target.Body!.Length);
        Assert.Equal("v1", target.Revision);
        var transfer = await source.ReadTransferAsync(target);
        Assert.Equal(text, transfer.Body);
        Assert.True(transfer.Free);
        Assert.True(transfer.Private);
        Assert.Equal([10], transfer.Reminders);
        Assert.Equal(["FindItem", "GetItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Fact]
    public async Task Приглашение_из_ближнего_опроса_сохраняет_ChangeKey_от_GetItem()
    {
        using var replies = new Replies(
            Search("""<t:CalendarItem><t:ItemId Id="event" ChangeKey="pre"/></t:CalendarItem>"""),
            FullItem("Встреча").Replace(">Organizer<", ">NoResponseReceived<").Replace(">false</t:IsMeeting>", ">true</t:IsMeeting>"),
            Item("event", "v2"));
        var source = replies.Source();
        var target = Assert.Single(await source.GetEventsAsync(Target.StartUtc.AddDays(-1), Target.StartUtc.AddDays(2)));
        Assert.True(target.CanRespond);
        Assert.Equal("v1", target.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.RespondAsync(target, ResponseKind.Accepted));
        Assert.Equal(["FindItem", "GetItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Theory]
    [InlineData("401")]
    [InlineData("503")]
    public async Task При_отказе_на_первом_запросе_продолжения_опроса_нет(string status)
    {
        using var replies = new Replies(status);
        var service = new CalendarService([replies.Source()]);
        var result = await service.FetchAsync(Target.StartUtc.AddDays(-1), Target.StartUtc.AddDays(2));
        var failure = Assert.Single(result.Failures);
        Assert.Equal(status == "401", failure.AuthFailed);
        Assert.Equal("GetFolder", Assert.Single(replies.Requests).Name.LocalName);
    }

    [Fact]
    public async Task Отказ_чтения_блокирует_также_запись()
    {
        using var replies = new Replies("401");
        var source = replies.Source();
        await Assert.ThrowsAsync<SourceAuthException>(() => source.GetCalendarsAsync());
        var paused = await Assert.ThrowsAsync<SourceAuthException>(() => source.DeleteEventAsync(Target, false));
        Assert.InRange(paused.RetryAfter!.Value, TimeSpan.FromMinutes(29), TimeSpan.FromMinutes(30));
        Assert.Single(replies.Requests);
    }

    [Fact]
    public async Task Правка_напоминания_за_границей_28_суток_останавливается_до_сети()
    {
        using var replies = new Replies();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replies.Source().UpdateEventAsync(
            Target, new EventEdit { Reminders = [40321] }));
        Assert.Empty(replies.Requests);
    }

    [Fact]
    public async Task Правка_передаёт_ChangeKey_запрещает_перезапись_и_возвращает_новый_ID()
    {
        using var replies = new Replies(Item("event", "v1"), Item("new", "v2")
            + "<m:ConflictResults><t:Count>0</t:Count></m:ConflictResults>");
        var id = await replies.Source().UpdateEventAsync(Target, new EventEdit { Subject = "Текст" });
        Assert.Equal("new", id);
        var update = replies.Requests[1];
        Assert.Equal("NeverOverwrite", update.Attribute("ConflictResolution")?.Value);
        Assert.Equal("SendToNone", update.Attribute("SendMeetingInvitationsOrCancellations")?.Value);
        Assert.Equal("v1", update.Descendants().Single(e => e.Name.LocalName == "ItemId").Attribute("ChangeKey")?.Value);
    }

    [Fact]
    public async Task Ответ_без_уведомления_подтверждает_версию_и_сохраняет_только_у_себя()
    {
        using var replies = new Replies(Item("event", "v1"), Item("event", "v2"));
        await replies.Source().RespondAsync(Target with { MyResponse = ResponseKind.NoResponse }, ResponseKind.Accepted);
        Assert.Equal(["GetItem", "CreateItem"], replies.Requests.Select(r => r.Name.LocalName));
        var request = replies.Requests[1];
        Assert.Equal("SaveOnly", request.Attribute("MessageDisposition")?.Value);
        Assert.Equal("v1", request.Descendants().Single(e => e.Name.LocalName == "ReferenceItemId").Attribute("ChangeKey")?.Value);
    }

    [Fact]
    public async Task Удаление_проверяет_версию_и_не_рассылает_отмен()
    {
        using var replies = new Replies(Item("event", "v1"), "");
        await replies.Source().DeleteEventAsync(Target, false);
        Assert.Equal(["GetItem", "DeleteItem"], replies.Requests.Select(r => r.Name.LocalName));
        Assert.Equal("SendToNone", replies.Requests[1].Attribute("SendMeetingCancellations")?.Value);
        Assert.Equal("v1", replies.Requests[1].Descendants().Single(e => e.Name.LocalName == "ItemId").Attribute("ChangeKey")?.Value);
    }

    [Fact]
    public async Task Изменение_версии_останавливает_правку_до_записи()
    {
        using var replies = new Replies(Item("event", "v2"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            replies.Source().UpdateEventAsync(Target, new EventEdit { Subject = "Текст" }));
        Assert.Equal("GetItem", Assert.Single(replies.Requests).Name.LocalName);
    }

    [Fact]
    public async Task Перенос_повторно_проверяет_версию_мастера_перед_удалением()
    {
        using var replies = new Replies(Item("event", "v1"), Item("master", "new"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            replies.Source().DeleteEventAsync(Target with { Recurring = true }, true, "old"));
        Assert.Equal(["GetItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Theory]
    [InlineData("another", "copy", "second")]
    [InlineData("copy", "another", "first")]
    [InlineData("copy", "copy", null)]
    [InlineData("another", "original", null)]
    public async Task Поиск_копии_ряда_сверяет_мастер_и_не_пишет(string one, string two, string? expected)
    {
        using var replies = new Replies(Item(one, "v1"), Item(two, "v2"));
        var source = replies.Source();
        Assert.Null(await source.FindTransferredOccurrenceAsync("copy", []));
        Assert.Equal(expected, await source.FindTransferredOccurrenceAsync("copy", ["first", "second"]));
        Assert.Equal(["GetItem", "GetItem"], replies.Requests.Select(r => r.Name.LocalName));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Пропуск_удаляется_строго_в_созданном_ряду(bool found)
    {
        static string Occurrence(string id) => $"""
            <t:CalendarItem>
              <t:ItemId Id="{id}" ChangeKey="v1"/><t:Start>2026-12-22T10:00:00Z</t:Start>
              <t:CalendarItemType>Occurrence</t:CalendarItemType>
            </t:CalendarItem>
            """;
        var series = new EventSeries
        {
            Subject = Target.Subject, StartUtc = Target.StartUtc, EndUtc = Target.EndUtc,
            Rule = new SeriesRule { Frequency = SeriesFrequency.Daily, Count = 3 },
            DeletedUtc = [Target.StartUtc.AddDays(1)],
        };
        using var replies = new Replies(Item("copy", "v1"), Search(Occurrence("someone") + Occurrence("ours")),
            Item("different", "v2"), Item(found ? "copy" : "another", "v3"), "");
        var task = replies.Source().CreateTransferAsync(series);
        if (found)
        {
            Assert.Equal("copy", await task);
            var delete = Assert.Single(replies.Requests, r => r.Name.LocalName == "DeleteItem");
            Assert.Equal("ours", delete.Descendants().Single(e => e.Name.LocalName == "ItemId").Attribute("Id")?.Value);
        }
        else
        {
            var error = await Assert.ThrowsAsync<TransferIncompleteException>(() => task);
            Assert.Equal("copy", error.ExternalId);
            Assert.Contains("Исходное событие сохранено", error.Message);
            Assert.DoesNotContain(replies.Requests, r => r.Name.LocalName == "DeleteItem");
        }
        Assert.Equal("SendToNone", replies.Requests[0].Attribute("SendMeetingInvitations")?.Value);
    }
}
