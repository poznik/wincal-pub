using System.Collections.Immutable;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class PresentationTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private const string Call = "https://zoom.us/j/123456789?pwd=hidden";
    private const string Document = "https://files.example.org/hidden.pdf";
    private static readonly PresentationSettings Normal = new();
    private static readonly PresentationSettings Personal = new() { Mode = PresentationSettings.Personal };
    private static readonly PresentationSettings Busy = new() { Mode = PresentationSettings.Busy };

    private static CalEvent Item(string id, int minutes = 0) => new()
    {
        Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = id,
        StartUtc = Now.AddMinutes(minutes), EndUtc = Now.AddMinutes(minutes + 30),
        Subject = "hidden-subject", Location = "hidden-location", Body = "hidden-description",
        OrganizerName = "hidden-organizer", Revision = "hidden-revision",
        Attendees = [new("hidden-person", "hidden@example.org", ResponseKind.Accepted, false, false)],
        LinkSources = [Document, Call],
    };

    private static CalendarSnapshot View(params CalEvent[] events) => new([], events, Now, [])
    {
        LastSuccessUtc = ImmutableDictionary<CalendarSource, DateTime>.Empty.Add(CalendarSource.Exchange, Now)
            .Add(CalendarSource.ICloud, Now),
    };

    [Theory]
    [InlineData(PresentationSettings.Personal, CalendarSource.ICloud, false)]
    [InlineData(PresentationSettings.Personal, CalendarSource.Exchange, true)]
    [InlineData(PresentationSettings.Busy, CalendarSource.Exchange, false)]
    [InlineData(PresentationSettings.Maximum, CalendarSource.Exchange, false)]
    public void Детали_скрываются_во_всех_представлениях(string mode, CalendarSource source, bool isPrivate)
    {
        var p = new PresentationSettings { Mode = mode };
        var e = Item("id") with { Source = source, Private = isPrivate };
        var calendar = new CalendarInfo { Id = "work", Name = "hidden-calendar", Source = source, Color = "#010203" };
        var json = JsonSerializer.Serialize(UiMapper.Event(e, calendar, p), Bridge.Json);
        Assert.DoesNotContain("hidden", json);
        Assert.True(JsonDocument.Parse(json).RootElement.GetProperty("masked").GetBoolean());
        Assert.DoesNotContain("hidden", JsonSerializer.Serialize(UiMapper.Compact(e, p)));
        var alert = MeetingAlert.Describe(e, 10, Now.AddMinutes(-10), false, p);
        Assert.False(alert.CanJoin);
        Assert.False(alert.CanRemind);
        Assert.False(alert.CanSnooze);
        Assert.Null(alert.Domain);
        Assert.Equal("Занято", alert.Subject);
        Assert.DoesNotContain("hidden", MeetingAlert.Xml(e, 0, Now, false, p));
        var display = JsonSerializer.Serialize(UiMapper.Calendar(calendar, 0, p, 0));
        if (p.Masks(calendar)) Assert.DoesNotContain("hidden", display);
        if (mode == PresentationSettings.Maximum)
        {
            Assert.DoesNotContain("Exchange", display);
            Assert.DoesNotContain("#010203", display);
        }
        Assert.Contains("hidden-subject", JsonSerializer.Serialize(UiMapper.Event(e, calendar, Normal)));
    }

    [Fact]
    public void Недельная_сводка_передаёт_только_интервалы_источников_без_деталей()
    {
        var report = CompactWeek.Describe(new(2026, 12, 21), View(
            Item("work"), Item("home", 60) with { Source = CalendarSource.ICloud, CalendarId = "home" }),
            [], null, Now, TimeZoneInfo.Utc);
        var response = JsonSerializer.SerializeToElement(MainWindow.WeekResponse("q", report), Bridge.Json);
        Assert.True(response.GetProperty("ok").GetBoolean());
        Assert.Equal("q", response.GetProperty("requestId").GetString());
        Assert.DoesNotContain("hidden", response.GetRawText());
        var first = response.GetProperty("days")[0];
        Assert.Equal("2026-12-21", first.GetProperty("date").GetString());
        Assert.Equal(30, first.GetProperty("exchange")[0].GetProperty("minutes").GetInt32());
        Assert.Equal(30, first.GetProperty("iCloud")[0].GetProperty("minutes").GetInt32());
    }

    [Fact]
    public void Свободное_время_одинаково_на_втором_мониторе_и_в_сетке()
    {
        var e = Item("id") with { Free = true };
        foreach (var item in new[] { UiMapper.Compact(e, Busy), UiMapper.Event(e, null, Busy) })
            Assert.False(JsonSerializer.SerializeToElement(item, Bridge.Json).GetProperty("busy").GetBoolean());
    }

    [Fact]
    public void Уведомление_различает_документы_и_созвоны()
    {
        var e = Item("id");
        var alert = MeetingAlert.Describe(e, 0, Now, false, Personal);
        Assert.Equal("zoom.us", alert.Domain);
        Assert.Contains("Zoom", alert.JoinLabel);
        Assert.Contains("zoom.us", MeetingAlert.Xml(e, 0, Now, false, Personal));
        var both = e with { LinkSources = [Call, "https://video.example.org/room"] };
        var custom = Personal with { MeetingDomains = ["video.example.org"] };
        Assert.Contains("Выбрать", MeetingAlert.Describe(both, 0, Now, false, custom).JoinLabel);
        Assert.False(MeetingAlert.Describe(e with { LinkSources = [Document] }, 0, Now, false, Normal).CanJoin);
    }

    [Fact]
    public void Старое_уведомление_не_подменяет_ссылку()
    {
        var e = Item("id");
        var content = MeetingAlert.Describe(e, 0, Now, false, Normal);
        Assert.True(MeetingActions.CanJoinAlert(e, content, Normal, Now));
        Assert.False(MeetingActions.CanJoinAlert(e, content, Busy, Now));
        Assert.False(MeetingActions.CanJoinAlert(e, content, Normal, e.EndUtc));
        Assert.False(MeetingActions.CanJoinAlert(e with { Revision = "new" }, content, Normal, Now));
        Assert.False(MeetingActions.CanJoinAlert(e with { LinkSources = ["https://zoom.us/j/987654321"] },
            content, Normal, Now));
        Assert.False(MeetingActions.CanJoinAlert(e with { Private = true }, content, Normal, Now));
        Assert.DoesNotContain("pwd", MeetingAlert.Xml(e, 0, Now, false, Normal));
    }

    [Fact]
    public void Для_перехода_нужна_актуальная_ссылка_и_версия()
    {
        var e = Item("id");
        var request = new LinkRequest(e.Key, e.Revision, Call);
        var view = View(e);
        Assert.Equal(Call, MeetingActions.VerifiedUrl(view, Personal, request));
        Assert.Equal(Document, MeetingActions.VerifiedUrl(view, Normal, request with { Url = Document }));
        Assert.Null(MeetingActions.VerifiedUrl(view, Busy, request));
        Assert.Null(MeetingActions.VerifiedUrl(view, Normal, request with { Id = "missing" }));
        Assert.Null(MeetingActions.VerifiedUrl(view, Normal, request with { Revision = "old" }));
        Assert.Null(MeetingActions.VerifiedUrl(view, Normal, request with { Url = "https://other.example.org/" }));
        Assert.Null(MeetingActions.VerifiedUrl(View(e, e), Normal, request));
        Assert.Null(MeetingActions.VerifiedUrl(View(e with { LinkSources = [Document] }), Normal, request));
        Assert.Null(MeetingActions.VerifiedUrl(View(e with { Private = true }), Personal, request));
    }

    [Fact]
    public void Ближайшая_встреча_уступает_идущим_и_при_совпадении_нужен_выбор()
    {
        var first = Item("1", -10);
        var second = Item("2");
        var next = Item("3", 9);
        var other = Item("4", 9);
        Assert.Equal([first, second], MeetingActions.Candidates(View(next, second, first), Normal, new(), Now));
        Assert.Equal([next, other], MeetingActions.Candidates(View(next, other, Item("5", 10)), Normal, new(), Now));
        Assert.Single(MeetingActions.Candidates(View(Item("5", 10)), Normal, new(), Now));
    }

    [Fact]
    public void Горячая_клавиша_пропускает_невидимые_встречи_и_старые_данные()
    {
        var e = Item("id");
        var view = View(e);
        Assert.Empty(MeetingActions.Candidates(View(Item("1", -30), Item("2", 11), Item("3") with { AllDay = true },
            Item("4") with { MyResponse = ResponseKind.Declined }, Item("5") with { LinkSources = [Document] },
            Item("6") with { Source = CalendarSource.ICloud }, Item("7") with { Private = true }), Personal, new(), Now));
        Assert.Empty(MeetingActions.Candidates(view, Busy, new(), Now));
        Assert.Empty(MeetingActions.Candidates(view, Normal, new() { Hidden = ["work"] }, Now));
        Assert.Empty(MeetingActions.Candidates(view, Normal, new() { SecondMonitor = true, FilterMonitorCalendars = true }, Now));
        Assert.Empty(MeetingActions.Candidates(view, Normal, new(), Now.AddMinutes(4)));
        var failed = view with { Failures = [new(CalendarSource.Exchange, "Перерыв", false)] };
        Assert.Empty(MeetingActions.Candidates(failed, Normal, new(), Now));
    }
}
