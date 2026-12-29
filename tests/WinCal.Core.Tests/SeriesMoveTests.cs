using Microsoft.Exchange.WebServices.Data;

using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Перенос ряда повторов между Exchange и iCloud. Правило проходит через
/// общий вид и обязано выйти тем же рядом — иначе в новом календаре встречи
/// молча встанут на другие дни.
/// </summary>
public class SeriesMoveTests
{
    /// <summary>Среда, 22 июля 2026, 10:00 по местному времени.</summary>
    private static readonly DateTime Start = new(2026, 7, 22, 10, 0, 0, DateTimeKind.Local);

    private static string Zone =>
        TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";

    private static EventSeries Series(SeriesRule rule, params DateTime[] deleted) => new()
    {
        Subject = "Бассейн",
        StartUtc = Start.ToUniversalTime(),
        EndUtc = Start.AddHours(1).ToUniversalTime(),
        Rule = rule,
        DeletedUtc = deleted.Select(d => d.ToUniversalTime()).ToList(),
    };

    private static List<DateTime> Occurrences(string ics, int days = 40) =>
        ICloudSource.Parse(ics, "cal", Start.ToUniversalTime().AddDays(-1), Start.ToUniversalTime().AddDays(days), null)
            .Select(e => e.StartUtc.ToLocalTime()).Order().ToList();

    [Theory]
    [InlineData("FREQ=DAILY;INTERVAL=3")]
    [InlineData("FREQ=WEEKLY;BYDAY=MO,WE,FR")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;BYDAY=WE;COUNT=5")]
    [InlineData("FREQ=WEEKLY;INTERVAL=2;WKST=SU;BYDAY=WE,SU;COUNT=5")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=22")]
    [InlineData("FREQ=MONTHLY;INTERVAL=2;BYDAY=4WE")]
    [InlineData("FREQ=MONTHLY;BYDAY=-1FR")]
    [InlineData("FREQ=YEARLY;BYMONTH=7;BYMONTHDAY=22")]
    [InlineData("FREQ=YEARLY;BYMONTH=7;BYDAY=4WE")]
    public void Правило_проходит_через_Exchange_и_возвращается_тем_же(string rrule)
    {
        var rule = SeriesRule.Parse(rrule, Start);
        var back = ExchangeSource.FromRecurrence(ExchangeSource.ToRecurrence(rule, Start));

        Assert.Equal(rrule, back.ToRRule());
    }

    [Fact]
    public void Правило_без_дня_берёт_его_из_начала_ряда()
    {
        Assert.Equal("FREQ=WEEKLY;BYDAY=WE", SeriesRule.Parse("FREQ=WEEKLY", Start).ToRRule());
        Assert.Equal("FREQ=MONTHLY;BYMONTHDAY=22", SeriesRule.Parse("FREQ=MONTHLY", Start).ToRRule());
        Assert.Equal("FREQ=YEARLY;BYMONTH=7;BYMONTHDAY=22", SeriesRule.Parse("FREQ=YEARLY", Start).ToRRule());
    }

    [Fact]
    public void Запись_Apple_через_BYSETPOS_понимается_как_номер_недели()
    {
        Assert.Equal("FREQ=MONTHLY;BYDAY=2TU",
            SeriesRule.Parse("FREQ=MONTHLY;BYDAY=TU;BYSETPOS=2;WKST=MO", Start).ToRRule());
    }

    [Fact]
    public void Будни_каждый_день_становятся_недельным_рядом()
    {
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR",
            SeriesRule.Parse("FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR", Start).ToRRule());
    }

    [Fact]
    public void Граница_ряда_остаётся_тем_же_местным_днём()
    {
        var rule = SeriesRule.Parse("FREQ=DAILY;UNTIL=20260725", Start);
        Assert.Equal(new DateOnly(2026, 7, 25), rule.Until);

        var viaExchange = ExchangeSource.FromRecurrence(ExchangeSource.ToRecurrence(rule, Start));
        Assert.Equal(new DateOnly(2026, 7, 25), viaExchange.Until);
        Assert.Equal(new DateOnly(2026, 7, 25), SeriesRule.Parse(viaExchange.ToRRule(), Start).Until);
    }

    [Theory]
    [InlineData("FREQ=HOURLY")]
    [InlineData("FREQ=WEEKLY;BYDAY=MO,TU;BYSETPOS=1;COUNT=4")]
    [InlineData("FREQ=MONTHLY;BYDAY=2TU;BYSETPOS=2")]
    [InlineData("FREQ=WEEKLY;WKST=XX")]
    [InlineData("FREQ=MONTHLY;COUNT=2;UNTIL=20260726")]
    [InlineData("FREQ=DAILY;UNTIL=20260726invalid")]
    [InlineData("FREQ=DAILY;COUNT=2;COUNT=3")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=31")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=-1")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO,TU")]
    [InlineData("FREQ=YEARLY;INTERVAL=2")]
    [InlineData("FREQ=WEEKLY;BYHOUR=10")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=1")]
    public void Правило_которое_источники_понимают_по_разному_не_переносится(string rrule)
    {
        Assert.Throws<NotSupportedException>(() => SeriesRule.Parse(rrule, Start));
    }

    [Fact]
    public void Exchange_будний_день_месяца_не_переносится()
    {
        var pattern = new Recurrence.RelativeMonthlyPattern(
            Start.Date, 1, DayOfTheWeek.Weekday, DayOfTheWeekIndex.First);

        Assert.Throws<NotSupportedException>(() => ExchangeSource.FromRecurrence(pattern));
    }

    [Fact]
    public void Ряд_для_iCloud_разворачивается_в_те_же_дни_без_удалённых()
    {
        var rule = SeriesRule.Parse("FREQ=WEEKLY;BYDAY=MO,WE;COUNT=6", Start);
        var ics = ICloudSource.BuildSeries(Series(rule, Start.AddDays(7)), "UID-1", Zone);

        // Среда 22, понедельник 27, (среда 29 удалена), понедельник 3, среда 5, понедельник 10
        Assert.Equal(
            [Start, Start.AddDays(5), Start.AddDays(12), Start.AddDays(14), Start.AddDays(19)],
            Occurrences(ics));
    }

    [Fact]
    public void Ряд_из_iCloud_читается_обратно_без_потерь()
    {
        var rule = SeriesRule.Parse("FREQ=WEEKLY;INTERVAL=2;BYDAY=WE", Start);
        var original = Series(rule, Start.AddDays(14)) with { Location = "Дорожка 3", Body = "Взять шапочку" };

        var read = ICloudSource.ReadSeries(ICloudSource.BuildSeries(original, "UID-2", Zone));

        Assert.Equal(original.Subject, read.Subject);
        Assert.Equal(original.StartUtc, read.StartUtc);
        Assert.Equal(original.EndUtc, read.EndUtc);
        Assert.Equal(original.Location, read.Location);
        Assert.Equal(original.Body, read.Body);
        Assert.Equal(rule.ToRRule(), read.Rule!.ToRRule());
        Assert.Equal(original.DeletedUtc, read.DeletedUtc);
    }

    [Fact]
    public void Ряд_с_изменённым_вхождением_в_Exchange_не_переносится()
    {
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Test//RU
            BEGIN:VEVENT
            UID:weekly-1
            DTSTART:20260722T070000Z
            DTEND:20260722T080000Z
            RRULE:FREQ=WEEKLY
            SUMMARY:Бассейн
            END:VEVENT
            BEGIN:VEVENT
            UID:weekly-1
            RECURRENCE-ID:20260729T070000Z
            DTSTART:20260729T090000Z
            DTEND:20260729T100000Z
            SUMMARY:Бассейн, позже
            END:VEVENT
            END:VCALENDAR
            """;

        Assert.Throws<InvalidOperationException>(() => ICloudSource.ReadSeries(ics));
    }
}
