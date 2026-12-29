using System.Net;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using Ews = WinCal.Core.Tests.ExchangeRequestTests;

namespace WinCal.Core.Tests;

// Один и тот же имитатор CalDAV проверяет условные заголовки старых команд
// и нового двухшагового сценария. EWS использует транспорт из ExchangeRequestTests.
public partial class ICloudDavTests
{
    private static readonly CalendarInfo Personal = new()
        { Id = Home, Name = "Личное", Color = "#f00", Source = CalendarSource.ICloud };
    private static readonly CalendarInfo Other = Personal with { Id = "icloud:other", Name = "Другой" };
    private static readonly CalendarInfo Work = Personal with
        { Id = "exchange:calendar", Name = "Работа", Source = CalendarSource.Exchange };
    private const string Folder = """
        <m:Folders><t:CalendarFolder>
          <t:FolderId Id="test"/><t:DisplayName>Календарь</t:DisplayName>
        </t:CalendarFolder></m:Folders>
        """;

    private static CalEvent Chosen(Dav dav) =>
        ICloudSource.Parse(dav.Ics, Home, From, To, Root.TrimEnd('/') + EventUrl).First() with { Revision = Tag };

    private static Dav Pair(string? text = null) => new()
    {
        Ics = text ?? Event(),
        Directory = Collection("home", Write) + Collection("other", Write),
    };

    [Fact]
    public async Task Предпросмотр_и_копия_ряда_сохраняют_исключения_и_свойства_ресурса()
    {
        var dav = Pair(Event("""
            RRULE:FREQ=WEEKLY;COUNT=4
            EXDATE:20260722T070000Z
            CLASS:PRIVATE
            TRANSP:TRANSPARENT
            DESCRIPTION:Личный текст
            LOCATION:Личный адрес
            URL:https://example.invalid/path
            X-PROPERTY:EXTRA
            BEGIN:VALARM
            UID:alarm-id
            ACTION:DISPLAY
            DESCRIPTION:Напоминание
            TRIGGER:-PT15M
            END:VALARM
            BEGIN:VALARM
            ACTION:DISPLAY
            DESCRIPTION:Напоминание
            TRIGGER:PT5M
            END:VALARM
            """, """
            BEGIN:VEVENT
            UID:a
            RECURRENCE-ID:20260715T070000Z
            DTSTART:20260716T110000Z
            DTEND:20260716T120000Z
            SUMMARY:Позже
            END:VEVENT
            """));
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        Assert.Empty(dav.Writes);
        var preview = plan.Preview;
        Assert.True(preview.CanMove && preview.CanCopy && preview.Recurring);
        Assert.True(preview.Private && preview.Free && preview.HasBody && preview.HasLocation);
        Assert.Equal([15, -5], preview.Reminders);
        Assert.Equal([8, 16, 29], preview.NextUtc.Select(x => x.Day));
        Assert.Equal(22, Assert.Single(preview.DeletedUtc).Day);
        Assert.Equal(16, Assert.Single(preview.ModifiedUtc).Day);
        Assert.Contains("4", preview.RecurrenceText);
        var json = JsonSerializer.Serialize(preview, new JsonSerializerOptions
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.DoesNotContain("Личный", json);
        Assert.DoesNotContain("example.invalid", json);

        var id = await service.ExecuteAsync(plan, TransferMode.Copy);
        Assert.NotEqual("a", id);
        var saved = Assert.Single(dav.Writes);
        Assert.Equal("PUT", saved.Method);
        Assert.Null(saved.Match);
        Assert.EndsWith("/other/" + id + ".ics", dav.Requests.Last().AbsolutePath);
        Assert.Contains("UID:alarm-id", saved.Text);
        Assert.Contains("X-PROPERTY:EXTRA", saved.Text);
        Assert.Contains("URL:https://example.invalid/path", saved.Text);
        var items = ICloudSource.Parse(saved.Text!, Other.Id, From, To, null).ToList();
        Assert.Equal([8, 16, 29], items.Select(e => e.StartUtc.Day));
        Assert.All(items, e => Assert.Equal(id, e.ExternalId));
        Assert.Equal("Позже", items[1].Subject);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Move));
        Assert.Single(dav.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Из_календаря_только_для_чтения_разрешена_лишь_копия(bool copy)
    {
        var dav = Pair();
        dav.Directory = Collection("home", Read) + Collection("other", Write);
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var edit = new EventEdit { Subject = "Утро", Body = "Описание" };
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, edit);
        Assert.True(plan.Preview.CanCopy);
        Assert.False(plan.Preview.CanMove);
        Assert.NotEmpty(plan.Preview.MoveReason!);
        Assert.Equal("Утро", plan.Preview.Subject);
        Assert.True(plan.Preview.HasBody);
        if (!copy)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Move));
            Assert.Empty(dav.Writes);
            return;
        }
        await service.ExecuteAsync(plan, TransferMode.Copy);
        var stored = Assert.Single(dav.Writes);
        Assert.Null(stored.Match);
        var item = Assert.Single(ICloudSource.Parse(stored.Text!, Other.Id, From, To, null));
        Assert.Equal("Утро", item.Subject);
        Assert.Equal("Описание", item.Body);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("destination")]
    [InlineData("source")]
    [InlineData("session")]
    public async Task Подтверждение_проверяет_версию_права_и_сеанс(string reason)
    {
        var dav = Pair();
        using var cloud = dav.Client();
        using var replacement = Pair().Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        if (reason == "revision") dav.CurrentTag = TagAfterEdit;
        if (reason == "destination") dav.Directory = Collection("home", Write) + Collection("other", Read);
        if (reason == "source") dav.Directory = Collection("home", Read) + Collection("other", Write);
        if (reason == "session") service = new CalendarTransfer(null, replacement);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Move));
        Assert.Empty(dav.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Нативный_перенос_использует_MOVE_и_не_создаёт_копию(bool edited)
    {
        var dav = Pair();
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other,
            edited ? new EventEdit { Subject = "Новая" } : new());
        Assert.Empty(dav.Writes);
        Assert.Equal("a", await service.ExecuteAsync(plan, TransferMode.Move));
        Assert.Equal(edited ? 2 : 1, dav.Writes.Count);
        Assert.Equal("MOVE", dav.Writes.Last().Method);
        Assert.Equal(edited ? TagAfterEdit : Tag, dav.Writes.Last().Match);
        Assert.Equal(Root + "1/calendars/other/server.ics", dav.Writes.Last().Destination);
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task Потеря_ответа_не_вызывает_повторной_записи(TransferMode mode)
    {
        var dav = Pair();
        dav.LostReply = true;
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        var error = await Assert.ThrowsAsync<TransferIncompleteException>(() => service.ExecuteAsync(plan, mode));
        Assert.Null(error.ExternalId);
        Assert.Single(dav.Writes);
    }

    [Fact]
    public async Task Отказ_перезаписи_чужого_объекта_не_считается_неизвестным_результатом()
    {
        var dav = Pair();
        dav.SaveStatus = HttpStatusCode.PreconditionFailed;
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Copy));
        Assert.Null(Assert.Single(dav.Writes).Match);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Перенос_в_Exchange_проверяет_удаление_а_копия_не_требует_прав_изменения(bool move)
    {
        using var replies = new Ews.Replies(Folder, Folder, Ews.Item("new-copy", "v2"));
        var dav = new Dav { Ics = Event("CLASS:PRIVATE\nTRANSP:TRANSPARENT\nDESCRIPTION:Полный текст"),
            Directory = Collection("home", move ? Write : Read), SaveStatus = HttpStatusCode.PreconditionFailed };
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Work, new());
        Assert.Equal(move, plan.Preview.CanMove);
        Assert.True(plan.Preview.CanCopy);
        Assert.True(plan.Preview.Private && plan.Preview.Free);
        Assert.Empty(dav.Writes);
        Assert.Equal("GetFolder", Assert.Single(replies.Requests).Name.LocalName);
        if (move)
        {
            var error = await Assert.ThrowsAsync<TransferIncompleteException>(() =>
                service.ExecuteAsync(plan, TransferMode.Move));
            Assert.Equal("new-copy", error.ExternalId);
            Assert.Equal("DELETE", Assert.Single(dav.Writes).Method);
        }
        else
        {
            Assert.Equal("new-copy", await service.ExecuteAsync(plan, TransferMode.Copy));
            Assert.Empty(dav.Writes);
        }
        var copy = Assert.Single(replies.Requests, e => e.Name.LocalName == "CreateItem");
        Assert.Equal("SendToNone", copy.Attribute("SendMeetingInvitations")?.Value);
        Assert.Contains("Полный текст", copy.Value);
    }

    [Fact]
    public async Task При_несовместимых_напоминаниях_перенос_блокируется_в_предпросмотре()
    {
        using var replies = new Ews.Replies(Folder);
        var dav = new Dav { Ics = Event("BEGIN:VALARM\nACTION:DISPLAY\nTRIGGER:PT2M\nEND:VALARM") };
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        await Assert.ThrowsAsync<NotSupportedException>(() => service.PrepareAsync(Chosen(dav), Personal, Work, new()));
        Assert.Empty(dav.Writes);
        Assert.Equal("GetFolder", Assert.Single(replies.Requests).Name.LocalName);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    public async Task Исключения_будущего_ряда_Exchange_проверяются_до_его_создания(int day, bool supported)
    {
        using var replies = new Ews.Replies(Folder);
        var dav = new Dav { Ics = Event(Weekly + $"\nEXDATE:202607{day}T070000Z") };
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        var prepare = service.PrepareAsync(Chosen(dav), Personal, Work, new());
        if (supported)
        {
            var preview = (await prepare).Preview;
            Assert.Equal(15, Assert.Single(preview.DeletedUtc).Day);
            Assert.Equal([8, 22], preview.NextUtc.Select(x => x.Day));
        }
        else await Assert.ThrowsAsync<InvalidOperationException>(() => prepare);
        Assert.Empty(dav.Writes);
        Assert.Equal("GetFolder", Assert.Single(replies.Requests).Name.LocalName);
    }

    [Fact]
    public async Task Предпросмотр_учитывает_абсолютный_будильник_при_правке_времени()
    {
        var dav = Pair(Event("BEGIN:VALARM\nACTION:DISPLAY\nTRIGGER;VALUE=DATE-TIME:20260708T063000Z\nEND:VALARM"));
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var target = Chosen(dav);
        var edit = new EventEdit { StartUtc = target.StartUtc.AddHours(1), EndUtc = target.EndUtc.AddHours(1) };
        var plan = await service.PrepareAsync(target, Personal, Other, edit);
        Assert.Equal([30], plan.Preview.SourceReminders);
        Assert.Equal([90], plan.Preview.Reminders);
        Assert.Equal(edit.StartUtc, plan.Preview.StartUtc);
        Assert.Equal(edit.EndUtc, plan.Preview.EndUtc);
        await service.ExecuteAsync(plan, TransferMode.Copy);
        var copy = Assert.Single(ICloudSource.Parse(Assert.Single(dav.Writes).Text!, Other.Id, From, To, null));
        Assert.Equal([90], copy.Reminders);
    }

    [Fact]
    public async Task Если_пропуски_в_Exchange_нельзя_удалить_мастер_не_создаётся()
    {
        using var replies = new Ews.Replies(Folder);
        var dav = new Dav { Ics = Event(Weekly + "\nEXDATE:20260715T070000Z") };
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        var destination = Work with { EffectiveRights = new CalendarPermissions(true, true, false) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareAsync(Chosen(dav), Personal, destination, new()));
        Assert.Contains("пропущенные даты", error.Message);
        Assert.Equal("GetFolder", Assert.Single(replies.Requests).Name.LocalName);
        Assert.Empty(dav.Writes);
    }

    [Fact]
    public async Task Нативный_перенос_вложения_не_разрешает_создавать_зависимую_копию()
    {
        var dav = Pair(Event("ATTACH:https://files.example.invalid/attachment"));
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        Assert.False(plan.Preview.CanCopy);
        Assert.NotEmpty(plan.Preview.CopyReason!);
        Assert.True(plan.Preview.CanMove);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Copy));
        Assert.Empty(dav.Writes);
    }

    [Theory]
    [InlineData(Guest)]
    [InlineData("ORGANIZER:mailto:owner@example.invalid")]
    [InlineData("BEGIN:VALARM\nACTION:EMAIL\nTRIGGER:-PT15M\nEND:VALARM")]
    public async Task Нельзя_скопировать_событие_с_рассылкой(string fields)
    {
        var dav = Pair(Event(fields));
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PrepareAsync(Chosen(dav), Personal, Other, new()));
        Assert.Empty(dav.Writes);
    }

    [Fact]
    public async Task Внутри_iCloud_видны_особые_даты_и_дата_окончания()
    {
        var dav = Pair(Event("RDATE:20260711T070000Z,20260721T070000Z"));
        using var cloud = dav.Client();
        var service = new CalendarTransfer(null, cloud);
        var plan = await service.PrepareAsync(Chosen(dav), Personal, Other, new());
        Assert.Equal([8, 11, 21], plan.Preview.NextUtc.Select(x => x.Day));
        Assert.Contains("21.07.2026", plan.Preview.RecurrenceText);
        Assert.Empty(dav.Writes);
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task Из_Exchange_переезжает_полный_текст_даже_при_правке_темы(TransferMode mode)
    {
        var longText = new string('я', 6000);
        using var replies = new Ews.Replies(Folder, Ews.FullItem(longText), Folder, Ews.FullItem(longText),
            Ews.Item("event", "v1"), "");
        var dav = new Dav();
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        var plan = await service.PrepareAsync(Ews.Target, Work, Personal, new() { Subject = "Тема" });
        Assert.Equal([10], plan.Preview.Reminders);
        Assert.True(plan.Preview.HasBody && plan.Preview.HasLocation);
        Assert.Empty(dav.Writes);
        Assert.Equal(["GetFolder", "GetItem"], replies.Requests.Select(e => e.Name.LocalName));
        var id = await service.ExecuteAsync(plan, mode);
        var saved = Assert.Single(dav.Writes);
        Assert.Null(saved.Match);
        var item = Assert.Single(ICloudSource.Parse(saved.Text!, Home, Ews.Target.StartUtc, Ews.Target.EndUtc, null));
        Assert.Equal("Тема", item.Subject);
        Assert.Equal(longText, item.Body);
        Assert.Equal(id, item.ExternalId);
        Assert.Equal(mode == TransferMode.Move ? 1 : 0, replies.Requests.Count(e => e.Name.LocalName == "DeleteItem"));
    }

    [Fact]
    public async Task Изменение_версии_мастера_Exchange_после_предпросмотра_отменяет_запись()
    {
        static string Master(string version) => Ews.FullItem("Описание")
            .Replace("Id=\"event\" ChangeKey=\"v1\"", $"Id=\"master\" ChangeKey=\"{version}\"")
            .Replace("<t:IsRecurring>false</t:IsRecurring>", """
                <t:IsRecurring>true</t:IsRecurring>
                <t:Recurrence>
                  <t:DailyRecurrence><t:Interval>1</t:Interval></t:DailyRecurrence>
                  <t:NumberedRecurrence><t:StartDate>2026-12-21</t:StartDate>
                    <t:NumberOfOccurrences>3</t:NumberOfOccurrences></t:NumberedRecurrence>
                </t:Recurrence>
                """);
        using var replies = new Ews.Replies(Folder, Ews.Item("event", "v1"), Master("master-1"),
            Folder, Ews.Item("event", "v1"), Master("master-2"));
        var dav = new Dav();
        using var cloud = dav.Client();
        var service = new CalendarTransfer(replies.Source(), cloud);
        var plan = await service.PrepareAsync(Ews.Target with { Recurring = true }, Work, Personal, new());
        Assert.Equal(3, plan.Preview.NextUtc.Count);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteAsync(plan, TransferMode.Move));
        Assert.Empty(dav.Writes);
        Assert.DoesNotContain(replies.Requests, e => e.Name.LocalName == "DeleteItem");
    }
}
