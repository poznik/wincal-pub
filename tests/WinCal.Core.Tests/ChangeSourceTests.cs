using WinCal.Core.Model;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Core.Tests;

public partial class ICloudDavTests
{
    [Fact]
    public async Task Отмена_всего_ряда_распознаётся_и_после_первой_даты()
    {
        var dav = new Dav { Ics = Event(Weekly + "\nSTATUS:CANCELLED") };
        using var source = dav.Client();
        var service = new CalendarService([source]);
        var read = await service.FetchAsync(From.AddDays(10), To);
        Assert.Empty(read.Failures);
        Assert.Empty(read.Events);
        Assert.Equal(new[] { 15, 22 }, read.Cancellations.Select(e => e.OriginalStartUtc!.Value.Day));
    }

    [Fact]
    public async Task Явная_отмена_из_REPORT_не_становится_активной_встречей()
    {
        var dav = new Dav { Ics = Event("STATUS:CANCELLED") };
        using var source = dav.Client();
        var service = new CalendarService([source]);
        var read = await service.FetchAsync(From, To);
        Assert.Empty(read.Failures);
        Assert.Empty(read.Events);
        var item = Assert.Single(read.Cancellations);
        Assert.Equal("a", item.SeriesUid);
        Assert.Equal(Home, item.CalendarId);
        Assert.False(item.Recurring);
        Assert.Null(item.Body);
        Assert.Empty(item.Subject);
        Assert.Empty((await service.FetchAsync(From.AddDays(10), To)).Cancellations);
        Assert.Empty(dav.Writes);
    }

    [Fact]
    public async Task Неполные_данные_второго_календаря_не_дают_даже_явную_отмену()
    {
        var dav = Pair(Event("STATUS:CANCELLED"));
        dav.BrokenCalendar = "/1/calendars/other/";
        using var source = dav.Client();
        var read = await new CalendarService([source]).FetchAsync(From, To);
        Assert.True(read.Partial);
        Assert.Empty(read.Cancellations);
    }

    [Fact]
    public async Task При_переносе_одной_даты_ближнее_чтение_заменяет_её_старое_вхождение()
    {
        var dav = new Dav();
        using var source = dav.Client();
        var service = new CalendarService([source]);
        var before = await service.FetchAsync(From, To);
        Assert.Equal(3, before.Events.Count);
        var original = before.Events[1];
        dav.Ics = Event(Weekly, """
            BEGIN:VEVENT
            UID:a
            RECURRENCE-ID:20260715T070000Z
            DTSTART:20260717T090000Z
            DTEND:20260717T093000Z
            SUMMARY:Новое время
            END:VEVENT
            """);
        var near = From.AddDays(16);
        var read = await service.FetchAsync(near, near.AddDays(1));
        var after = SnapshotMerge.Apply(before, read, near, near.AddDays(1));
        var moved = Assert.Single(read.Events);
        Assert.Equal(original.StartUtc, moved.OriginalStartUtc);
        Assert.Equal(original.SeriesUid, moved.SeriesUid);
        Assert.Equal(3, after.Events.Count);
        Assert.DoesNotContain(original, after.Events);
        Assert.Contains(moved, after.Events);
    }

    [Fact]
    public async Task Отменённая_дата_ряда_сопоставляется_по_исходному_времени()
    {
        var dav = Pair(Event(Weekly, """
            BEGIN:VEVENT
            UID:a
            RECURRENCE-ID:20260715T070000Z
            DTSTART:20260715T093000Z
            DTEND:20260715T100000Z
            STATUS:CANCELLED
            END:VEVENT
            """));
        dav.Directory = Collection("home", Write);
        using var source = dav.Client();
        var read = await new CalendarService([source]).FetchAsync(From, To);
        var item = Assert.Single(read.Cancellations);
        Assert.True(item.Recurring);
        Assert.Equal(From.AddDays(14).AddHours(7), item.OriginalStartUtc);
        Assert.Equal(2, read.Events.Count);
        var newer = new CalendarSnapshot(read.Calendars, read.Events, read.TakenUtc.AddMinutes(1), []);
        Assert.Empty(SnapshotMerge.Apply(read, newer, From, To, true).Cancellations);
    }
}
