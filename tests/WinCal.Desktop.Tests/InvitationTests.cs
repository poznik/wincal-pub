using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class InvitationTests
{
    private static readonly DateTime Day = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();
    private static readonly DateTime Now = Day.AddHours(9);
    private static readonly CalendarInfo Work = new()
        { Id = "w", Source = CalendarSource.Exchange, Name = "Работа", Color = "orange" };
    private static readonly CalendarInfo Home = new()
        { Id = "h", Source = CalendarSource.ICloud, Name = "Личное", Color = "blue" };
    private static readonly SyncProgress[] Progress =
        [new(Work.Source, Now, null, null, null), new(Home.Source, Now, null, null, null)];

    private static CalEvent Item(string id, int start, int end, bool personal = false) => new()
    {
        Source = personal ? Home.Source : Work.Source, CalendarId = personal ? Home.Id : Work.Id,
        ExternalId = id, Revision = "v1", Subject = "Одна тема", Body = "Секретное описание",
        StartUtc = Day.AddMinutes(start), EndUtc = Day.AddMinutes(end),
    };

    private static readonly CalEvent Pending = Item("invite", 600, 660) with
    {
        MyResponse = ResponseKind.NoResponse, OrganizerEmail = "owner@example.invalid",
        OrganizerName = "Организатор", SeriesUid = "raw-series-uid"
    };

    private static readonly CalEvent First = Pending with { Recurring = true, OriginalStartUtc = Pending.StartUtc };
    private static readonly CalEvent Second = First with
    {
        ExternalId = "second", StartUtc = First.StartUtc.AddDays(1), EndUtc = First.EndUtc.AddDays(1),
        OriginalStartUtc = First.StartUtc.AddDays(1).AddHours(-1)
    };

    private static CalendarSnapshot View(params CalEvent[] events)
    {
        var full = new SyncWindow(Now.AddSeconds(-10), Now, Day.AddDays(-7), Day.AddDays(90));
        var view = new CalendarSnapshot([Work, Home], events.OrderBy(e => e.StartUtc).ToArray(), Now, []);
        var windows = view.LastRead.Add(Work.Source, full).Add(Home.Source, full);
        return view with { LastRead = windows, LastFullRead = windows };
    }

    private static CalendarCommand Select(CalEvent item, bool whole = false) => new()
    {
        RequestId = Guid.NewGuid().ToString("D"), Id = item.Key, Revision = item.Revision,
        WholeSeries = whole, Response = "accepted"
    };

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Bridge.Json);
    private static InvitationConfirmation Prepare(CalendarSnapshot view, CalendarCommand? cmd = null,
        DateTime? now = null) => InvitationConfirmation.Prepare(cmd ?? Select(Pending), view, Progress, now ?? Now);
    private static CalendarCommand Submit(InvitationConfirmation preview, CalendarCommand? cmd = null) =>
        (cmd ?? Select(Pending)) with { PreviewToken = preview.PreviewToken, OperationId = Guid.NewGuid().ToString("D") };

    [Fact]
    public void Входящие_считают_ряд_один_раз_и_не_склеивают_одноимённые_встречи()
    {
        var other = First with { ExternalId = "other", SeriesUid = "second-uid" };
        var loose1 = First with { ExternalId = "unknown", SeriesUid = null };
        var loose2 = loose1 with { ExternalId = "unknown-2" };
        var single = Pending with { ExternalId = "single" };
        var inbox = new UiMapper.Inbox(View(First, Second, other, loose1, loose2, single));
        Assert.Equal(5, inbox.Pending[Work.Id]);
        var items = inbox.Items.Select(Json).ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal(6, items.Count);
        var id = items[First.Key].GetProperty("seriesId").GetString();
        Assert.Equal(id, items[Second.Key].GetProperty("seriesId").GetString());
        Assert.NotEqual(id, items[other.Key].GetProperty("seriesId").GetString());
        Assert.Equal("v1", items[First.Key].GetProperty("revision").GetString());
        foreach (var e in new[] { loose1, loose2, single }) Assert.False(items[e.Key].TryGetProperty("seriesId", out _));
        var text = Json(inbox.Items).GetRawText();
        Assert.DoesNotContain("raw-series-uid", text);
        Assert.DoesNotContain("Секретное описание", text);
    }

    [Fact]
    public void Несовместимые_идентификаторы_не_объединяют_входящие()
    {
        foreach (var other in new[]
        {
            Second with { OrganizerEmail = "other@example.invalid" },
            Second with { OriginalStartUtc = First.OriginalStartUtc },
            Second with { CalendarId = "another" }
        })
        {
            var inbox = new UiMapper.Inbox(View(First, other));
            Assert.Equal(2, inbox.Pending.Values.Sum());
        }
    }

    [Fact]
    public void Пересечения_суммируются_без_двойного_счёта_и_соседних_границ()
    {
        var home = Item("home", 595, 620, true);
        var work = Item("work", 610, 630);
        var hidden = Item("hidden", 615, 628, true);
        var free = Item("free", 630, 640) with { Free = true };
        var declined = Item("declined", 640, 660) with { MyResponse = ResponseKind.Declined };
        var end = Item("end", 660, 700);
        var view = View(home, work, hidden, free, declined, end, Pending);
        var item = Json(Assert.Single(new UiMapper.Inbox(view).Items));
        Assert.Equal(30, item.GetProperty("conflictMinutes").GetInt32());
        Assert.Equal(3, item.GetProperty("conflictCount").GetInt32());
        Assert.Equal(1, item.GetProperty("workConflicts").GetInt32());
        Assert.Equal(2, item.GetProperty("personalConflicts").GetInt32());
        Assert.False(item.GetProperty("fullConflict").GetBoolean());
        Assert.False(item.GetProperty("incomplete").GetBoolean());

        var full = Json(Prepare(View(home, work, Pending, Item("rest", 630, 700))).Details);
        Assert.Equal(60, full.GetProperty("conflictMinutes").GetInt32());
        Assert.True(full.GetProperty("fullConflict").GetBoolean());
    }

    [Fact]
    public void Подтверждение_ряда_учитывает_все_даты_даже_с_другим_ответом()
    {
        var view = View(First, Second with { MyResponse = ResponseKind.Accepted },
            Item("one", 600, 615), Item("two", 1440 + 625, 1440 + 660, true));
        Assert.Single(new UiMapper.Inbox(view).Items);
        var details = Json(Prepare(view, Select(First, true)).Details);
        Assert.Equal(2, details.GetProperty("count").GetInt32());
        Assert.Equal(2, details.GetProperty("conflictedDates").GetInt32());
        Assert.Equal(50, details.GetProperty("conflictMinutes").GetInt32());
        Assert.Equal(1, details.GetProperty("workConflicts").GetInt32());
        Assert.Equal(1, details.GetProperty("personalConflicts").GetInt32());
        Assert.Equal(2, details.GetProperty("dates").GetArrayLength());
        Assert.Equal(0, details.GetProperty("alternatives").GetArrayLength());
        Assert.Equal("owner@example.invalid", details.GetProperty("organizerEmail").GetString());
        Assert.DoesNotContain("Секретное описание", details.GetRawText());
        Assert.DoesNotContain("raw-series-uid", details.GetRawText());
    }

    [Fact]
    public void Выбор_одной_даты_не_распространяет_проверку_на_весь_ряд()
    {
        var cmd = Select(First);
        var preview = Prepare(View(First, Second), cmd);
        Assert.Equal(1, Json(preview.Details).GetProperty("count").GetInt32());
        preview.Authorize(Submit(preview, cmd), View(First, Second with { Revision = "v2" }), Progress, Now);
    }

    [Fact]
    public void Нет_достоверного_ряда_сохраняет_явный_ответ_на_весь_ряд_с_предупреждением()
    {
        var item = First with { SeriesUid = null };
        var view = View(item, Second);
        var cmd = Select(item, true);
        var preview = Prepare(view, cmd);
        Assert.True(Json(preview.Details).GetProperty("incomplete").GetBoolean());
        Assert.Equal(1, Json(preview.Details).GetProperty("count").GetInt32());
        preview.Authorize(Submit(preview, cmd), view, Progress, Now);
    }

    [Fact]
    public void Варианты_проверяют_все_календари_и_не_пересекаются()
    {
        var home = Item("hidden", 660, 720, true) with { Subject = "Скрытая тема" };
        var work = Item("busy", 780, 840);
        var view = View(Pending, home, work, Item("later", 840, 900) with { Free = true });
        var result = Json(Prepare(view, now: Now.AddMinutes(1)).Details);
        Assert.DoesNotContain("Скрытая тема", result.GetRawText());
        var rows = result.GetProperty("alternatives").EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal(Now.AddMinutes(3), result.GetProperty("freshUntilUtc").GetDateTime());
        DateTime until = Now.AddMinutes(1);
        foreach (var row in rows)
        {
            var start = row.GetProperty("startLocal").GetDateTime().ToUniversalTime();
            var end = row.GetProperty("endLocal").GetDateTime().ToUniversalTime();
            Assert.True(start >= until);
            Assert.NotEqual(Pending.StartUtc, start);
            Assert.False(start < home.EndUtc && end > home.StartUtc);
            Assert.False(start < work.EndUtc && end > work.StartUtc);
            Assert.Equal(TimeSpan.FromHours(1), end - start);
            Assert.StartsWith("UTC", row.GetProperty("zone").GetString());
            until = end;
        }
    }

    [Fact]
    public void Альтернатива_может_занять_свободную_часть_переносимой_встречи()
    {
        var view = View(Pending, Item("before", 540, 615), Item("after", 675, 1080, true));
        var result = Json(Prepare(view).Details);
        var slot = Assert.Single(result.GetProperty("alternatives").EnumerateArray());
        Assert.Equal(Day.AddMinutes(615), slot.GetProperty("startLocal").GetDateTime().ToUniversalTime());
    }

    [Fact]
    public void Накануне_на_весь_день_и_при_давнем_снимке_альтернатив_нет()
    {
        var yesterday = Pending with { StartUtc = Day.AddDays(-1), EndUtc = Day.AddHours(-23) };
        foreach (var item in new[] { yesterday, Pending with { AllDay = true }, Pending })
        {
            var result = Json(Prepare(View(item), Select(item), item == Pending ? Now.AddMinutes(4) : Now).Details);
            Assert.Equal(0, result.GetProperty("alternatives").GetArrayLength());
            Assert.NotEmpty(result.GetProperty("alternativeReason").GetString()!);
        }
    }

    [Fact]
    public void Первый_ответ_одного_календаря_не_означает_свободное_время_у_второго()
    {
        var both = View(Pending);
        var one = both with
        {
            Calendars = [Work],
            LastRead = both.LastRead.Remove(Home.Source),
            LastFullRead = both.LastFullRead.Remove(Home.Source)
        };
        var partial = new UiMapper.Inbox(one, Progress);
        Assert.True(Json(Assert.Single(partial.Items)).GetProperty("incomplete").GetBoolean());
        var onlyWork = new UiMapper.Inbox(one, [Progress[0]]);
        Assert.False(Json(Assert.Single(onlyWork.Items)).GetProperty("incomplete").GetBoolean());
        Assert.Empty(Json(Prepare(one).Details).GetProperty("alternatives").EnumerateArray());
    }

    [Fact]
    public void Проверяется_покрытие_каждой_даты_даже_когда_ряд_и_так_был_неполным()
    {
        var view = View(First, Second);
        var window = view.LastRead[Home.Source] with { ToUtc = Day.AddDays(1) };
        var one = view with
        {
            LastRead = view.LastRead.SetItem(Home.Source, window),
            LastFullRead = view.LastFullRead.SetItem(Home.Source, window)
        };
        var cmd = Select(First, true);
        var preview = Prepare(one, cmd);
        Assert.True(Json(preview.Details).GetProperty("incomplete").GetBoolean());
        var none = one with { Failures = [new(Home.Source, "Сбой", false)] };
        Assert.Throws<InvalidOperationException>(() => preview.Authorize(Submit(preview, cmd), none, Progress, Now));
    }

    [Fact]
    public void Сбой_личного_календаря_запрещает_варианты_но_не_ответ_в_Exchange()
    {
        var view = View(Pending) with { Failures = [new(Home.Source, "Сбой", false)] };
        var preview = Prepare(view);
        var details = Json(preview.Details);
        Assert.True(details.GetProperty("incomplete").GetBoolean());
        Assert.True(Json(Assert.Single(new UiMapper.Inbox(view).Items)).GetProperty("incomplete").GetBoolean());
        Assert.Equal(0, details.GetProperty("alternatives").GetArrayLength());
        preview.Authorize(Submit(preview), view, Progress, Now);
    }

    [Fact]
    public void Изменившееся_покрытие_или_конфликт_требуют_повторного_просмотра()
    {
        var other = Item("block", 620, 640, true);
        var view = View(Pending, other);
        foreach (var changed in new[]
        {
            View(Pending), View(Pending, other with { Revision = "new" }),
            View(Pending, other with { ExternalId = "different" }),
            View(Pending, other with { EndUtc = other.EndUtc.AddMinutes(1) }),
            View(Pending, other, Item("extra", 620, 630)),
            view with { Failures = [new(Home.Source, "Сбой", false)] },
            view with { LastFullRead = view.LastFullRead.Remove(Home.Source), LastRead = view.LastRead.Remove(Home.Source) }
        })
        {
            var preview = Prepare(view);
            var cmd = Submit(preview);
            Assert.Throws<InvalidOperationException>(() => preview.Authorize(cmd, changed, Progress, Now));
            Assert.False(preview.Matches(cmd, Now));
        }
    }

    [Fact]
    public void Обновление_времени_чтения_и_далёкая_правка_не_блокируют_ответ()
    {
        var preview = Prepare(View(Pending), now: Now.AddMinutes(15));
        var view = View(Pending, Item("unrelated", 780, 840));
        var changed = view.LastRead.SetItem(Work.Source, view.LastRead[Work.Source] with { SuccessUtc = Now.AddMinutes(16) });
        preview.Authorize(Submit(preview), view with { LastRead = changed }, Progress, Now.AddMinutes(16));
    }

    [Fact]
    public void Перенос_или_изменение_получателя_в_ряду_делают_решение_неактуальным()
    {
        var cmd = Select(First, true);
        foreach (var changed in new[]
        {
            View(First), View(First, Second with { Revision = "v2" }),
            View(First, Second with { StartUtc = Second.StartUtc.AddMinutes(2) }),
            View(First with { OrganizerEmail = "other@example.invalid" }, Second)
        })
        {
            var preview = Prepare(View(First, Second), cmd);
            Assert.Throws<InvalidOperationException>(() => preview.Authorize(Submit(preview, cmd), changed, Progress, Now));
        }
    }

    [Fact]
    public void Подтверждение_одноразовое_совпадает_по_встрече_версии_ответу_и_области()
    {
        var view = View(Pending);
        var preview = Prepare(view);
        var cmd = Submit(preview);
        Assert.True(preview.Matches(cmd with { Notify = true }, Now));
        foreach (var other in new[]
        {
            cmd with { Id = "wrong" }, cmd with { Revision = null }, cmd with { PreviewToken = null },
            cmd with { WholeSeries = null }, cmd with { WholeSeries = true }, cmd with { Response = "declined" },
        }) Assert.False(preview.Matches(other, Now));
        Assert.False(preview.Matches(cmd, Now.AddMinutes(5)));
        Assert.False(preview.Matches(cmd, Now.AddSeconds(-1)));
        preview.Authorize(cmd, view, Progress, Now);
        Assert.False(preview.Matches(cmd, Now));
        Assert.Throws<InvalidOperationException>(() => preview.Authorize(cmd, view, Progress, Now));
    }

    [Fact]
    public void Просмотр_альтернатив_не_разрешает_запись()
    {
        var view = View(Pending);
        var preview = Prepare(view, Select(Pending) with { Response = null });
        Assert.Null(preview.PreviewToken);
        Assert.False(preview.Matches(Submit(preview), Now));
        foreach (var cmd in new[]
        {
            Select(Pending) with { WholeSeries = true }, Select(Pending) with { Response = "other" },
            Select(Pending) with { Notify = true }, Select(Pending) with { RequestId = null },
            Select(Pending) with { Revision = "v0" }
        }) Assert.Throws<InvalidOperationException>(() => Prepare(view, cmd));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/O=group/CN=hidden")]
    public void При_неизвестном_адресе_ответ_только_без_письма(string? email)
    {
        var view = View(Pending with { OrganizerEmail = email });
        var preview = Prepare(view);
        Assert.False(Json(preview.Details).GetProperty("canNotify").GetBoolean());
        Assert.False(preview.Matches(Submit(preview) with { Notify = true }, Now));
        preview.Authorize(Submit(preview), view, Progress, Now);
    }
}
