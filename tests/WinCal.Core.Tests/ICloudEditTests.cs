using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Правка события iCloud. Проверяется текст, который уйдёт на сервер: ошибка
/// здесь не роняет приложение, а портит настоящий календарь.
/// </summary>
public class ICloudEditTests
{
    private static readonly DateTime From = new(2026, 7, 20, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 8, 20, 0, 0, 0, DateTimeKind.Utc);

    private static DateTime Utc(int day, int hour, int minute = 0) =>
        new(2026, 7, day, hour, minute, 0, DateTimeKind.Utc);

    private static string Ics(string body) => $"""
        BEGIN:VCALENDAR
        VERSION:2.0
        PRODID:-//Test//RU
        {body}
        END:VCALENDAR
        """;

    private const string Single = """
        BEGIN:VEVENT
        UID:single-1
        DTSTART;TZID=Europe/Moscow:20260729T100000
        DTEND;TZID=Europe/Moscow:20260729T110000
        SUMMARY:Зал
        DESCRIPTION:Взять форму
        END:VEVENT
        """;

    /// <summary>По средам в 07:00 UTC: 22 и 29 июля, 5, 12 и 19 августа.</summary>
    private const string Weekly = """
        BEGIN:VEVENT
        UID:weekly-1
        DTSTART:20260722T070000Z
        DTEND:20260722T080000Z
        RRULE:FREQ=WEEKLY
        SUMMARY:Бассейн
        END:VEVENT
        """;

    private static List<CalEvent> Parsed(string ics) =>
        ICloudSource.Parse(ics, "cal", From, To, null).OrderBy(e => e.StartUtc).ToList();

    [Fact]
    public void Правка_меняет_тему_время_и_описание()
    {
        var edited = ICloudSource.ApplyEdit(Ics(Single), Utc(29, 7), new EventEdit
        {
            Subject = "Зал, ноги",
            StartUtc = Utc(30, 8),
            EndUtc = Utc(30, 9, 30),
            Body = "",
        }, wholeSeries: false);

        var e = Assert.Single(Parsed(edited));
        Assert.Equal("Зал, ноги", e.Subject);
        Assert.Equal(Utc(30, 8), e.StartUtc);
        Assert.Equal(Utc(30, 9, 30), e.EndUtc);
        Assert.Null(e.Body);
    }

    [Fact]
    public void Зона_события_переживает_правку()
    {
        // «10:00 по Москве» не должно превратиться в время по Гринвичу
        var edited = ICloudSource.ApplyEdit(Ics(Single), Utc(29, 7),
            new EventEdit { StartUtc = Utc(29, 9), EndUtc = Utc(29, 10) }, wholeSeries: false);

        Assert.Contains("DTSTART;TZID=Europe/Moscow:20260729T120000", edited);
    }

    [Fact]
    public void Нетронутые_поля_остаются_как_были()
    {
        var edited = ICloudSource.ApplyEdit(Ics(Single), Utc(29, 7),
            new EventEdit { Subject = "Зал, спина" }, wholeSeries: false);

        var e = Assert.Single(Parsed(edited));
        Assert.Equal(Utc(29, 7), e.StartUtc);
        Assert.Equal(Utc(29, 8), e.EndUtc);
        Assert.Equal("Взять форму", e.Body);
    }

    [Fact]
    public void Правка_одного_вхождения_не_трогает_остальные_и_не_двоит_его()
    {
        var edited = ICloudSource.ApplyEdit(Ics(Weekly), Utc(29, 7), new EventEdit
        {
            Subject = "Бассейн, поздно",
            StartUtc = Utc(29, 15),
            EndUtc = Utc(29, 16),
        }, wholeSeries: false);

        var before = Parsed(Ics(Weekly));
        var after = Parsed(edited);

        Assert.Equal(before.Count, after.Count);
        var moved = Assert.Single(after, e => e.Subject == "Бассейн, поздно");
        Assert.Equal(Utc(29, 15), moved.StartUtc);
        Assert.True(moved.Recurring);
        Assert.DoesNotContain(after, e => e.StartUtc == Utc(29, 7));
        Assert.Contains(after, e => e.StartUtc == Utc(22, 7) && e.Subject == "Бассейн");
    }

    [Fact]
    public void Повторная_правка_вхождения_меняет_то_же_исключение()
    {
        var once = ICloudSource.ApplyEdit(Ics(Weekly), Utc(29, 7),
            new EventEdit { StartUtc = Utc(29, 15), EndUtc = Utc(29, 16) }, wholeSeries: false);
        var twice = ICloudSource.ApplyEdit(once, Utc(29, 15),
            new EventEdit { StartUtc = Utc(29, 17), EndUtc = Utc(29, 18) }, wholeSeries: false);

        var after = Parsed(twice);

        Assert.Equal(Parsed(Ics(Weekly)).Count, after.Count);
        Assert.Contains(after, e => e.StartUtc == Utc(29, 17));
        Assert.DoesNotContain(after, e => e.StartUtc == Utc(29, 15) || e.StartUtc == Utc(29, 7));
    }

    [Fact]
    public void Правка_ряда_переносит_время_суток_но_не_дату()
    {
        // В окне открыто вхождение 29 июля, но дата у ряда — его первое вхождение
        var edited = ICloudSource.ApplyEdit(Ics(Weekly), Utc(29, 7), new EventEdit
        {
            Subject = "Бассейн, утро",
            StartUtc = Utc(29, 5),
            EndUtc = Utc(29, 6, 30),
        }, wholeSeries: true);

        var after = Parsed(edited);

        Assert.Equal(Parsed(Ics(Weekly)).Count, after.Count);
        Assert.All(after, e =>
        {
            Assert.Equal("Бассейн, утро", e.Subject);
            Assert.Equal(new TimeSpan(5, 0, 0), e.StartUtc.TimeOfDay);
            Assert.Equal(TimeSpan.FromMinutes(90), e.EndUtc - e.StartUtc);
        });
        Assert.Equal(Utc(22, 5), after[0].StartUtc);
    }

    [Fact]
    public void Время_ряда_с_исключениями_не_меняется()
    {
        // Удалённые вхождения привязаны к прежнему времени и вернулись бы
        var ics = Ics(Weekly.Replace("RRULE:FREQ=WEEKLY", "RRULE:FREQ=WEEKLY\nEXDATE:20260729T070000Z"));

        Assert.Throws<InvalidOperationException>(() => ICloudSource.ApplyEdit(ics, Utc(22, 7),
            new EventEdit { StartUtc = Utc(22, 9), EndUtc = Utc(22, 10) }, wholeSeries: true));

        // Тема времени не касается — её менять можно
        var renamed = ICloudSource.ApplyEdit(ics, Utc(22, 7),
            new EventEdit { Subject = "Плавание" }, wholeSeries: true);
        Assert.All(Parsed(renamed), e => Assert.Equal("Плавание", e.Subject));
        Assert.DoesNotContain(Parsed(renamed), e => e.StartUtc == Utc(29, 7));
    }

    [Fact]
    public void Событие_с_участниками_не_правится()
    {
        // Изменения участникам сервер Apple рассылает сам, не спрашивая
        var ics = Ics(Single.Replace("SUMMARY:Зал",
            "SUMMARY:Зал\nATTENDEE;CN=Гость:mailto:guest@example.com"));

        Assert.Throws<InvalidOperationException>(() => ICloudSource.ApplyEdit(ics, Utc(29, 7),
            new EventEdit { Subject = "Другое" }, wholeSeries: false));
        Assert.False(Assert.Single(ICloudSource.Parse(ics, "cal", From, To, "https://example.com/1.ics")).CanEdit);
    }
}
