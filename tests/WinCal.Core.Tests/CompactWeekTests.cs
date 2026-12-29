using System.Text.Json;
using System.Text.Json.Serialization;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

public sealed class CompactWeekTests
{
    private const CalendarSource Exchange = CalendarSource.Exchange;
    private const CalendarSource Cloud = CalendarSource.ICloud;
    private static readonly DateTime Monday = new(2025, 12, 29, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = Monday.AddHours(8);
    private static readonly DateOnly Selected = new(2026, 1, 1);
    private static readonly SyncProgress[] Progress =
        [new(Exchange, null, null, null, null), new(Cloud, null, null, null, null)];
    private static readonly TimeSearchProfile Work = new(45, 0, 0, 540, 1080, [1, 2, 3, 4, 5],
        "morning", false, 780, 840, []);

    private static CalEvent Event(string id, int start, int end, CalendarSource source = Exchange) => new()
    {
        Source = source, CalendarId = "скрытый-" + source, ExternalId = id,
        StartUtc = Monday.AddMinutes(start), EndUtc = Monday.AddMinutes(end),
        Subject = "SUBJECT_SENTINEL", Body = "BODY_SENTINEL", OrganizerEmail = "PERSON_SENTINEL",
    };

    private static SyncWindow Window(DateTime? at = null, DateTime? from = null, DateTime? to = null)
    {
        var now = at ?? Now;
        return new(now.AddSeconds(-1), now, from ?? now.AddDays(-7), to ?? now.AddDays(90));
    }

    private static CalendarSnapshot View(CalEvent[] events, SyncWindow? work = null, SyncWindow? personal = null)
    {
        var snapshot = new CalendarSnapshot([], events, Now, []);
        var windows = snapshot.LastRead.Add(Exchange, work ?? Window()).Add(Cloud, personal ?? Window());
        return snapshot with { LastRead = windows, LastFullRead = windows };
    }

    private static WeekReport Week(CalendarSnapshot? view, TimeSearchProfile? profile = null,
        DateTime? now = null, bool masked = false) =>
        CompactWeek.Describe(Selected, view, Progress, profile, now ?? Now, TimeZoneInfo.Utc, masked);

    [Fact]
    public void Границы_через_новый_год_с_понедельника_по_воскресенье()
    {
        var report = Week(View([]));
        Assert.Equal(new DateOnly(2025, 12, 29), report.From);
        Assert.Equal(new DateOnly(2026, 1, 4), report.To);
        Assert.Equal(7, report.Days.Length);
        Assert.Equal(7, report.Summary.CompleteDays);
        Assert.Equal(30, report.Duration);
        Assert.Equal(5 * 540, report.Summary.FreeMinutes);
        Assert.All(report.Days.Take(5), d =>
        {
            Assert.Null(d.Reason);
            Assert.Equal(new WeekSpan(540, 1080, 540), Assert.Single(d.Work));
            Assert.Equal(d.Work, d.Free);
        });
        Assert.All(report.Days.Skip(5), d => Assert.Empty(d.Free));
    }

    [Fact]
    public void Пересечения_обоих_источников_не_дублируют_минуты()
    {
        var report = Week(View([
            Event("b", 600, 720), Event("a", 480, 660), Event("d", 610, 700, Cloud),
            Event("c", 530, 625, Cloud), Event("edge", 720, 780, Cloud),
            Event("ignored", 690, 810) with { Free = true },
            Event("declined", 0, 1440, Cloud) with { MyResponse = ResponseKind.Declined },
            Event("invalid", 500, 300),
        ]));
        var day = report.Days[0];
        Assert.Equal(new WeekSpan(480, 780, 300), Assert.Single(day.Busy));
        Assert.Equal(new WeekSpan(480, 720, 240), Assert.Single(day.Exchange));
        Assert.Equal(2, day.ICloud.Length);
        Assert.Equal(new WeekSpan(530, 700, 170), Assert.Single(day.Conflicts));
        Assert.Equal(new WeekSpan(480, 540, 60), Assert.Single(day.Outside));
        Assert.Equal(5, report.Summary.MeetingCount);
        Assert.Equal(300, report.Summary.BusyMinutes);
        Assert.Equal(170, report.Summary.ConflictMinutes);
        Assert.Equal(60, report.Summary.OutsideMinutes);
    }

    [Fact]
    public void Каждое_вхождение_считается_в_неделе_один_раз_даже_через_полночь()
    {
        var e = Event("series", -30, 2 * 1440 + 60, Cloud) with { Recurring = true };
        var report = Week(View([
            e, e, Event("series", 6 * 1440, 9 * 1440, Cloud) with { Recurring = true, AllDay = true },
            Event("before", -100, 0), Event("after", 7 * 1440, 7 * 1440 + 15),
        ]));
        Assert.Equal(2, report.Summary.MeetingCount);
        Assert.Equal(3 * 1440 + 60, report.Summary.BusyMinutes);
        Assert.Equal(1, report.Days[0].MeetingCount);
        Assert.Equal(1, report.Days[1].MeetingCount);
        Assert.Equal(1, report.Days[2].MeetingCount);
        Assert.Equal(0, report.Days[3].MeetingCount);
        Assert.Equal(1, report.Days[6].MeetingCount);
        Assert.Empty(report.Days[1].Free);
        Assert.Equal(1440, report.Days[6].OutsideMinutes);
    }

    [Fact]
    public void Плотная_серия_требует_трёх_встреч_и_перерыв_ровно_10_минут_разделяет_серии()
    {
        var day = Week(View([
            Event("a", 540, 570), Event("b", 579, 600, Cloud), Event("c", 600, 620),
            Event("d", 630, 640), Event("e", 645, 700),
            Event("allDay", 0, 1440) with { AllDay = true },
            Event("f", 700, 710) with { MyResponse = ResponseKind.Declined },
        ])).Days[0];
        Assert.Equal(new WeekSpan(540, 620, 80), Assert.Single(day.Dense));
        Assert.Equal(1440, day.BusyMinutes);
        Assert.Equal(6, day.MeetingCount);
    }

    [Fact]
    public void Профиль_учитывает_обед_несимметричные_запасы_и_все_календари_включая_исключённые()
    {
        var e = Event("hidden", 600, 645, Cloud);
        var p = Work with { Before = 20, After = 10, Lunch = true, ExcludedCalendarIds = [e.CalendarId], Days = [1] };
        var view = Week(View([e]), p);
        Assert.Equal(45, view.Duration);
        Assert.Equal(20, view.Before);
        Assert.Equal(10, view.After);
        Assert.Equal([new WeekSpan(540, 590, 50), new(675, 780, 105), new(840, 1080, 240)], view.Days[0].Free);
        Assert.Equal(395, view.Summary.FreeMinutes);
        Assert.Equal(240, view.Summary.LongestFreeMinutes);
        Assert.Empty(view.Days[1].Work);
    }

    [Fact]
    public void Запасы_учитывают_соседние_дни_даже_за_границами_недели()
    {
        var now = Monday.AddHours(-2);
        var p = Work with { Start = 0, End = 1440, Before = 20, After = 30, Days = [1, 7] };
        var report = Week(View([
            Event("before", -60, -5), Event("after", 7 * 1440 + 10, 7 * 1440 + 90),
        ], Window(now), Window(now)), p, now);
        Assert.Equal(0, report.Summary.MeetingCount);
        Assert.Equal(new WeekSpan(15, 1440, 1425), Assert.Single(report.Days[0].Free));
        Assert.Equal(new WeekSpan(0, 1420, 1420), Assert.Single(report.Days[6].Free));
    }

    [Fact]
    public void Граница_фактического_чтения_оставляет_место_для_запаса()
    {
        var now = Monday.AddHours(-2);
        var p = Work with { Start = 0, End = 1440, Before = 20, After = 12 };
        var report = Week(View([], Window(now), Window(now, Monday, Monday.AddDays(1))), p, now);
        Assert.Equal(new WeekSpan(30, 1428, 1398), Assert.Single(report.Days[0].Free));
        Assert.Equal(1, report.Summary.CompleteDays);
        Assert.All(report.Days.Skip(1), d => { Assert.Empty(d.Free); Assert.Equal("outside", d.Reason); });
    }

    [Fact]
    public void Прошлое_и_секунды_до_границы_слота_не_попадают_в_предложения()
    {
        var now = Monday.AddDays(1).AddHours(10).AddMinutes(15).AddSeconds(1);
        var report = Week(View([], Window(now), Window(now)), now: now);
        Assert.Empty(report.Days[0].Free);
        Assert.Equal(630, Assert.Single(report.Days[1].Free).Start);
        Assert.Equal(540, Assert.Single(report.Days[2].Free).Start);
    }

    [Fact]
    public void Узкое_чтение_освежает_лишь_полностью_покрытые_сутки_у_всех_источников()
    {
        var old = Window(Now.AddMinutes(-3));
        var initial = View([Event("work", 600, 620)], old, old);
        var near = Window(Now, Monday.AddDays(-1), Monday.AddDays(2));
        var other = Window(Now.AddMinutes(-1), Monday.AddHours(-1), Monday.AddDays(1).AddHours(15));
        var report = Week(initial with { LastRead = initial.LastRead.SetItem(Exchange, near).SetItem(Cloud, other) });
        Assert.Null(report.Days[0].Reason);
        Assert.Equal(Now.AddMinutes(2), report.Days[0].FreshUntilUtc);
        Assert.Equal(6, report.Summary.StaleDays);
        Assert.Equal("stale", report.Days[1].Reason);
        Assert.NotEmpty(report.Days[1].Free);
        Assert.Equal(7, report.Summary.CompleteDays);
        Assert.Equal(20, report.Summary.BusyMinutes);
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("partial")]
    [InlineData("loading")]
    [InlineData("outside")]
    public void Неполные_данные_оставляют_известную_занятость_но_исключают_свободные_окна(string reason)
    {
        var snapshot = View([Event("work", 600, 660)]);
        snapshot = reason switch
        {
            "loading" => snapshot with
            {
                LastRead = snapshot.LastRead.Remove(Cloud), LastFullRead = snapshot.LastFullRead.Remove(Cloud),
            },
            "outside" => View(snapshot.Events.ToArray(), personal: Window(from: Monday.AddDays(7))),
            _ => snapshot with { Failures = [new(Cloud, "недоступен", reason == "auth")] },
        };
        var report = Week(snapshot);
        Assert.Equal(60, report.Summary.BusyMinutes);
        Assert.Equal(0, report.Summary.CompleteDays);
        Assert.All(report.Days, d =>
        {
            Assert.Equal(reason, d.Reason);
            Assert.Null(d.FreshUntilUtc);
            Assert.Empty(d.Free);
        });
    }

    [Fact]
    public void До_синхронизации_и_при_паузе_входа_слоты_недоступны()
    {
        Assert.All(Week(null).Days, d => Assert.Equal("loading", d.Reason));
        var progress = new[] { Progress[0], Progress[1] with { PausedUntilUtc = Now.AddMinutes(10) } };
        var report = CompactWeek.Describe(Selected, View([]), progress, Work, Now, TimeZoneInfo.Utc);
        Assert.All(report.Days, d => { Assert.Equal("auth", d.Reason); Assert.Empty(d.Free); });
    }

    [Fact]
    public void Скрытие_объединяет_источники_убирает_число_встреч_график_и_все_действия()
    {
        var report = Week(View([Event("e", 500, 700), Event("c", 550, 750, Cloud)]),
            Work with { Before = 60, After = 45 }, masked: true);
        Assert.True(report.Masked);
        Assert.Equal(0, report.Duration + report.Before + report.After);
        Assert.Equal(250, report.Summary.BusyMinutes);
        Assert.Equal(0, report.Summary.MeetingCount + report.Summary.FreeMinutes +
            report.Summary.OutsideMinutes + report.Summary.ConflictMinutes);
        var day = report.Days[0];
        Assert.Equal(new WeekSpan(500, 750, 250), Assert.Single(day.Busy));
        Assert.Empty(day.Exchange);
        Assert.Empty(day.ICloud);
        Assert.Empty(day.Conflicts);
        Assert.Empty(day.Outside);
        Assert.Empty(day.Dense);
        Assert.Empty(day.Free);
        Assert.Empty(day.Work);
        Assert.Equal(0, day.MeetingCount);
    }

    [Fact]
    public void Два_календаря_iCloud_конфликтуют_с_рабочим_временем_только_один_раз()
    {
        var view = View([
            Event("work", 540, 660), Event("home", 600, 720, Cloud),
            Event("other", 570, 690, Cloud) with { CalendarId = "family" },
        ]);
        var report = Week(view);
        Assert.Equal(180, report.Summary.BusyMinutes);
        Assert.Equal(90, report.Summary.ConflictMinutes);
        Assert.Equal(3, report.Summary.MeetingCount);
        Assert.Equal(new WeekSpan(570, 660, 90), Assert.Single(report.Days[0].Conflicts));
        Assert.Equal(new WeekSpan(570, 720, 150), Assert.Single(report.Days[0].ICloud));
        Assert.Equal(new WeekSpan(720, 1080, 360), Assert.Single(report.Days[0].Free));
        var masked = Week(view, masked: true);
        Assert.Empty(masked.Days[0].ICloud);
        Assert.Empty(masked.Days[0].Conflicts);
        Assert.Equal(0, masked.Summary.ConflictMinutes);
        Assert.Equal(new WeekSpan(540, 720, 180), Assert.Single(masked.Days[0].Busy));
    }

    [Fact]
    public void Совпавшие_личные_календари_сами_по_себе_не_конфликт_с_работой()
    {
        var personal = Event("cloud", 600, 720, Cloud);
        var report = Week(View([personal, personal with { CalendarId = "family" }]));
        Assert.Equal(120, report.Summary.BusyMinutes);
        Assert.Equal(2, report.Summary.MeetingCount);
        Assert.Equal(0, report.Summary.ConflictMinutes);
        Assert.Empty(report.Days[0].Conflicts);
        Assert.Equal(new WeekSpan(600, 720, 120), Assert.Single(report.Days[0].ICloud));
    }

    [Fact]
    public void Дубликат_ключа_не_освобождает_время_в_конце_более_длинной_встречи()
    {
        var report = Week(View([Event("one", 540, 600), Event("one", 540, 660)]));
        Assert.Equal(1, report.Summary.MeetingCount);
        Assert.Equal(120, report.Summary.BusyMinutes);
        Assert.Equal(660, Assert.Single(report.Days[0].Free).Start);
    }

    [Fact]
    public void При_осеннем_переходе_заняты_лишь_два_края_повторяющегося_часа()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var now = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        var start = now.AddHours(5).AddMinutes(55);
        var e = Event("meeting", 0, 1) with { StartUtc = start, EndUtc = start.AddMinutes(10) };
        var report = CompactWeek.Describe(DateOnly.FromDateTime(now), View([e], Window(now), Window(now)),
            Progress, Work, now, zone);
        Assert.Equal(10, report.Summary.BusyMinutes);
        Assert.Equal(1, report.Summary.MeetingCount);
        Assert.Equal([new WeekSpan(60, 65, 5), new(115, 120, 5)], report.Days[6].Busy);
    }

    [Fact]
    public void Контракт_JSON_не_передаёт_идентификаторы_и_тексты_встреч()
    {
        var report = Week(View([Event("ID_SENTINEL", 600, 630, Cloud)]));
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        Assert.DoesNotContain("SENTINEL", json);
        Assert.Contains("\"iCloud\":[{\"start\":600,\"end\":630,\"minutes\":30}]", json);
        Assert.Contains("\"from\":\"2025-12-29\"", json);
        Assert.Contains("\"freshUntilUtc\":\"2025-12-29T08:03:00Z\"", json);
    }

    [Theory]
    [InlineData(3, 8, 5, 23)]
    [InlineData(11, 1, 4, 25)]
    public void Переход_часов_меняет_фактическую_длину_суток_а_не_границы_шкалы(
        int month, int date, int offset, int hours)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var sunday = new DateTime(2026, month, date, offset, 0, 0, DateTimeKind.Utc);
        var now = sunday.AddHours(-5);
        var e = Event("allDay", 0, 1) with { StartUtc = sunday, EndUtc = sunday.AddHours(hours), AllDay = true };
        var report = CompactWeek.Describe(DateOnly.FromDateTime(sunday), View([e], Window(now), Window(now)),
            Progress, Work, now, zone);
        var day = report.Days[6];
        Assert.Equal(hours * 60, report.Summary.BusyMinutes);
        Assert.Equal(hours * 60, day.DayMinutes);
        Assert.Equal(new WeekSpan(0, 1440, hours * 60), Assert.Single(day.Busy));
        Assert.Empty(report.Days[5].Busy);
    }

    [Theory]
    [InlineData(3, 8, 180)]
    [InlineData(11, 1, 120)]
    public void Создание_не_предлагается_в_несуществующее_или_двусмысленное_местное_время(
        int month, int date, int nextStart)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var now = new DateTime(2026, month, date, 0, 0, 0, DateTimeKind.Utc);
        var profile = Work with { Days = [7], Start = 0, End = 240 };
        var report = CompactWeek.Describe(DateOnly.FromDateTime(now), View([], Window(now), Window(now)),
            Progress, profile, now, zone);
        var free = report.Days[6].Free;
        Assert.Equal(2, free.Length);
        Assert.Equal(nextStart, free[1].Start);
        Assert.All(free, slot =>
        {
            var midnight = report.To.ToDateTime(TimeOnly.MinValue);
            for (var minute = slot.Start; minute <= slot.End; minute++)
            {
                Assert.False(zone.IsAmbiguousTime(midnight.AddMinutes(minute)));
                Assert.False(zone.IsInvalidTime(midnight.AddMinutes(minute)));
            }
        });
    }
}
