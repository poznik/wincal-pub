using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class AvailabilityTests
{
    private static readonly DateTime Day = new DateTime(2026, 12, 21, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();
    private static readonly DateTime Now = Day.AddHours(9);
    private static readonly AvailabilityRequest Request = new(Guid.NewGuid().ToString("D"), "2026-12-21", "2026-12-21");
    private static readonly SyncProgress Work = new(CalendarSource.Exchange, Now, null, null, null);
    private static readonly SyncProgress Home = new(CalendarSource.ICloud, Now, null, null, null);
    private static readonly SyncWindow Full = new(Now.AddSeconds(-20), Now.AddSeconds(-10), Day.AddDays(-7), Day.AddDays(90));
    private static readonly SyncWindow Near = new(Now.AddSeconds(-6), Now, Day.AddHours(-1), Day.AddDays(2));

    private static CalendarSnapshot View(params CalEvent[] events)
    {
        CalendarInfo work = new() { Id = "w", Source = Work.Source, Name = "secret", Color = "orange" };
        CalendarInfo home = new() { Id = "h", Source = Home.Source, Name = "secret", Color = "blue" };
        var snapshot = new CalendarSnapshot([work, home], events, Now, []);
        return snapshot with
        {
            LastFullRead = snapshot.LastFullRead.Add(Work.Source, Full).Add(Home.Source, Full),
            LastRead = snapshot.LastRead.Add(Work.Source, Near).Add(Home.Source, Near),
        };
    }

    private static CalEvent Item(int offset, int duration) => new()
    {
        Source = Home.Source, CalendarId = "h", ExternalId = "secret", Subject = "secret",
        StartUtc = Day.AddMinutes(offset), EndUtc = Day.AddMinutes(offset + duration), Private = true,
        Body = "secret", Location = "secret", OrganizerName = "secret", Revision = "secret",
    };

    [Fact]
    public void Расширенный_поиск_получает_только_занятость_и_границы_свежего_окна()
    {
        var snapshot = View(Item(-70, 5), Item(-60, 10), Item(540, 20) with { Free = true },
            Item(600, 30) with { MyResponse = ResponseKind.Declined }, Item(0, 1440) with { AllDay = true },
            Item(1440 + 175, 30), Item(1440 + 180, 90));
        var answer = Availability.Describe(Request, snapshot, [Work, Home], Now);
        Assert.True(answer.Ok);
        Assert.Equal(Request.RequestId, answer.RequestId);
        Assert.Equal(Now.AddMinutes(3), answer.FreshUntilUtc);
        Assert.Equal(Day.AddHours(-1), answer.CoveredFromUtc);
        Assert.Equal(Day.AddHours(27), answer.CoveredToUtc);
        Assert.Equal(3, answer.Intervals!.Count);
        var text = JsonSerializer.Serialize(answer, Bridge.Json);
        Assert.DoesNotContain("secret", text);
        Assert.Contains("calendarId", text);
        Assert.DoesNotContain("subject", text);
    }

    [Fact]
    public void Свежее_ближнее_чтение_не_подтверждает_будущую_неделю()
    {
        var snapshot = View(Item(14 * 1440 + 640, 45));
        var period = Request with { From = "2027-01-03", To = "2027-01-04" };
        var answer = Availability.Describe(period, snapshot, [Work, Home], Now);
        Assert.True(answer.Ok);
        Assert.Single(answer.Intervals!);
        Assert.Equal(Full.SuccessUtc.AddMinutes(3), answer.FreshUntilUtc);
        var old = snapshot with { LastFullRead = snapshot.LastFullRead.SetItem(Home.Source,
            Full with { SuccessUtc = Now.AddMinutes(-3) }) };
        Assert.Equal("stale", Availability.Describe(period, old, [Work, Home], Now).Reason);
        Assert.True(Availability.Describe(Request, old, [Work, Home], Now).Ok);
    }

    [Theory]
    [InlineData("2026-12-20", "2026-12-21")]
    [InlineData("2026-12-22", "2026-12-21")]
    [InlineData("2026-12-21", "2027-03-21")]
    [InlineData("2026-12-21", "2026-12-32")]
    [InlineData("2027-05-01", "2027-05-02")]
    [InlineData("2026-12-21", "9999-12-31")]
    [InlineData("9999-12-30", "9999-12-30")]
    public void Некорректный_или_неполный_диапазон_не_выдаёт_свободные_слоты(string from, string to)
    {
        var answer = Availability.Describe(Request with { From = from, To = to }, View(), [Work], Now);
        Assert.Equal("outside", answer.Reason);
        Assert.Null(answer.Intervals);
    }

    [Fact]
    public void При_ошибке_нет_ложной_пустоты()
    {
        var snapshot = View();
        var partial = snapshot with { Failures = [new(Home.Source, "secret", false)] };
        Assert.Equal("partial", Availability.Describe(Request, partial, [Work, Home], Now).Reason);
        Assert.Equal("auth", Availability.Describe(Request, snapshot,
            [Work, Home with { PausedUntilUtc = Now.AddMinutes(20) }], Now).Reason);
        Assert.Equal("loading", Availability.Describe(Request, null, [Work, Home], Now).Reason);
        Assert.Equal("loading", Availability.Describe(Request,
            snapshot with { LastRead = snapshot.LastRead.Remove(Work.Source) }, [Work, Home], Now).Reason);
    }

    [Fact]
    public void Запас_до_и_после_проверяется_на_границах_и_по_скрытым_календарям()
    {
        var cmd = new CalendarCommand { FromSearch = true, Before = 15, After = 10 };
        var start = Day.AddHours(10);
        void Check(CalendarCommand options, params CalEvent[] events) =>
            Availability.CheckSelection(options, View(events), start, start.AddMinutes(45), Now);
        Check(cmd, Item(555, 30), Item(655, 45));
        Assert.Throws<InvalidOperationException>(() => Check(cmd, Item(556, 30)));
        Assert.Throws<InvalidOperationException>(() => Check(cmd, Item(654, 30)));
        Check(cmd with { ExcludedCalendarIds = ["h"] }, Item(610, 30));
        Check(cmd, Item(600, 30) with { Free = true }, Item(600, 20) with { MyResponse = ResponseKind.Declined });
        Assert.Throws<InvalidOperationException>(() => Check(cmd with { ExcludedCalendarIds = ["h","w"] }));
        Assert.Throws<InvalidOperationException>(() => Check(cmd with { Before = -1 }));
        Assert.Throws<InvalidOperationException>(() => Check(cmd with { After = 181 }));
    }

    [Fact]
    public void Настройки_совместимы_с_прежним_файлом_и_после_смены_аккаунта_исключения_очищаются()
    {
        var old = JsonSerializer.Deserialize<UiSettings>("""{"secondMonitor":true}""", Bridge.Json)!;
        Assert.Null(old.TimeSearch);
        var profile = new TimeSearchProfile(45, 10, 5, 540, 1080, [1,2,3], "morning", true, 780, 840, ["h"]);
        var updated = old with { TimeSearch = new("work", new(profile, profile, profile)) };
        var loaded = JsonSerializer.Deserialize<UiSettings>(JsonSerializer.Serialize(updated, Bridge.Json), Bridge.Json)!;
        Assert.True(loaded.SecondMonitor);
        Assert.Equal("h", Assert.Single(loaded.TimeSearch!.Profiles.Work.ExcludedCalendarIds));
        var clean = loaded.TimeSearch.ForNewAccounts()!;
        Assert.Empty(clean.Profiles.Work.ExcludedCalendarIds);
        Assert.Empty(clean.Profiles.Personal.ExcludedCalendarIds);
        Assert.Empty(clean.Profiles.Evening.ExcludedCalendarIds);
        Assert.Equal(45, clean.Profiles.Work.Duration);
    }
}
