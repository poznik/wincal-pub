using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Разбор данных iCloud. Проверяются ровно те места, где уже были ошибки:
/// длительность через DURATION и время суток у событий на весь день.
/// </summary>
public class ICloudParsingTests
{
    private static readonly DateTime From = new(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);

    private static string Ics(string body) => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Test//RU
        {body}
        END:VCALENDAR
        """;

    [Fact]
    public void Прозрачные_и_отменённые_события_не_занимают_время()
    {
        var ics = Ics("""
            BEGIN:VEVENT
            UID:free
            DTSTART:20260729T060000Z
            DTEND:20260729T070000Z
            TRANSP:TRANSPARENT
            SUMMARY:Заметка
            END:VEVENT
            BEGIN:VEVENT
            UID:cancelled
            DTSTART:20260729T070000Z
            DTEND:20260729T080000Z
            STATUS:CANCELLED
            SUMMARY:Отмена
            END:VEVENT
            """);

        var e = Assert.Single(ICloudSource.Parse(ics, "cal", From, To, null));
        Assert.True(e.Free);
        Assert.False(e.BlocksTime);
    }

    [Fact]
    public void Длительность_берётся_из_DURATION_а_не_становится_часом()
    {
        // Ровно этот случай давал все события часовыми: DTEND нет, есть DURATION
        var ics = Ics("""
            BEGIN:VEVENT
            UID:duration-1
            DTSTART:20260729T060000Z
            DURATION:PT45M
            SUMMARY:Завтрак
            END:VEVENT
            """);

        var e = Assert.Single(ICloudSource.Parse(ics, "cal", From, To, null));

        Assert.Equal(TimeSpan.FromMinutes(45), e.EndUtc - e.StartUtc);
    }

    [Fact]
    public void Длительность_берётся_из_DTEND_когда_он_есть()
    {
        var ics = Ics("""
            BEGIN:VEVENT
            UID:dtend-1
            DTSTART:20260729T060000Z
            DTEND:20260729T063000Z
            SUMMARY:Синк
            END:VEVENT
            """);

        var e = Assert.Single(ICloudSource.Parse(ics, "cal", From, To, null));

        Assert.Equal(TimeSpan.FromMinutes(30), e.EndUtc - e.StartUtc);
    }

    [Fact]
    public void Событие_на_весь_день_начинается_в_местную_полночь()
    {
        // Дата без времени — это дата, а не полночь UTC. Иначе в зоне UTC+4
        // событие приезжало на 04:00, а в западных зонах уехало бы на сутки назад.
        var ics = Ics("""
            BEGIN:VEVENT
            UID:allday-1
            DTSTART;VALUE=DATE:20260728
            DTEND;VALUE=DATE:20260729
            SUMMARY:Тренировка
            END:VEVENT
            """);

        var e = Assert.Single(ICloudSource.Parse(ics, "cal", From, To, null));
        var localStart = e.StartUtc.ToLocalTime();

        Assert.True(e.AllDay);
        Assert.Equal(new DateTime(2026, 7, 28), localStart.Date);
        Assert.Equal(TimeSpan.Zero, localStart.TimeOfDay);
    }

    [Fact]
    public void Длинное_событие_остаётся_при_обновлении_с_середины_срока()
    {
        var ics = Ics("""
            BEGIN:VEVENT
            UID:break
            DTSTART;VALUE=DATE:20260717
            DTEND;VALUE=DATE:20260724
            SUMMARY:Отпуск
            END:VEVENT
            """);

        var e = Assert.Single(ICloudSource.Parse(ics, "cal", From, To, null));
        Assert.Equal(new DateTime(2026, 7, 17), e.StartUtc.ToLocalTime());
        Assert.Equal(new DateTime(2026, 7, 24), e.EndUtc.ToLocalTime());
    }

    [Fact]
    public void Повторы_разворачиваются_и_обрываются_по_границе_окна()
    {
        var ics = Ics("""
            BEGIN:VEVENT
            UID:weekly-1
            DTSTART:20260722T060000Z
            DTEND:20260722T063000Z
            RRULE:FREQ=WEEKLY
            SUMMARY:Еженедельный синк
            END:VEVENT
            """);

        // Правило без даты окончания — бесконечное; выборка обязана оборваться
        var events = ICloudSource.Parse(ics, "cal", From, To, null).ToList();

        Assert.Equal(5, events.Count);                       // 22, 29 июля, 5, 12, 19 августа
        Assert.All(events, e => Assert.True(e.StartUtc < To));
        Assert.All(events, e => Assert.True(e.Recurring));
    }

    [Fact]
    public void Повторы_различаются_ключом_несмотря_на_общий_UID()
    {
        var ics = Ics("""
            BEGIN:VEVENT
            UID:same-uid
            DTSTART:20260722T060000Z
            DTEND:20260722T063000Z
            RRULE:FREQ=WEEKLY;COUNT=3
            SUMMARY:Синк
            END:VEVENT
            """);

        var keys = ICloudSource.Parse(ics, "cal", From, To, null).Select(e => e.Key).ToList();

        Assert.Equal(3, keys.Count);
        Assert.Equal(3, keys.Distinct().Count());
    }

    [Fact]
    public void Битый_календарь_не_роняет_разбор()
    {
        var events = ICloudSource.Parse("это не iCalendar", "cal", From, To, null).ToList();
        Assert.Empty(events);
    }

    [Theory]
    [InlineData("#FF9500FF", "#FF9500")]   // iCloud отдаёт цвет с альфой
    [InlineData("#4724AB", "#4724AB")]
    [InlineData("FF2968FF", "#FF2968")]    // бывает и без решётки
    [InlineData(null, "#8e8e93")]
    [InlineData("", "#8e8e93")]
    public void Цвет_календаря_приводится_к_RRGGBB(string? raw, string expected)
    {
        Assert.Equal(expected, ICloudSource.NormalizeColor(raw));
    }
}
