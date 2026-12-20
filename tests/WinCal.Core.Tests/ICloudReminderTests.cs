using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Напоминания iCloud. От них зависит, придёт ли уведомление о встрече, а
/// ошибка в записи портит событие и на телефоне.
/// </summary>
public class ICloudReminderTests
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

    private static string Alarm(string trigger, string action = "DISPLAY") => $"""
        BEGIN:VALARM
        ACTION:{action}
        DESCRIPTION:Reminder
        TRIGGER{trigger}
        UID:{Guid.NewGuid()}
        END:VALARM
        """;

    private static string Single(params string[] alarms) => $"""
        BEGIN:VEVENT
        UID:single-1
        DTSTART:20260729T070000Z
        DTEND:20260729T080000Z
        SUMMARY:Зал
        {string.Join("\n", alarms)}
        END:VEVENT
        """;

    /// <summary>По средам в 07:00 UTC: 22 и 29 июля, 5, 12 и 19 августа.</summary>
    private static string Weekly(params string[] alarms) => $"""
        BEGIN:VEVENT
        UID:weekly-1
        DTSTART:20260722T070000Z
        DTEND:20260722T080000Z
        RRULE:FREQ=WEEKLY
        SUMMARY:Бассейн
        {string.Join("\n", alarms)}
        END:VEVENT
        """;

    private static List<CalEvent> Parsed(string ics) =>
        ICloudSource.Parse(ics, "cal", From, To, "https://example.com/1.ics").OrderBy(e => e.StartUtc).ToList();

    [Fact]
    public void Без_оповещений_напоминаний_нет()
    {
        var e = Assert.Single(Parsed(Ics(Single())));
        Assert.Empty(e.Reminders);
        Assert.True(e.CanSetReminders);
    }

    [Fact]
    public void Оповещения_читаются_в_минутах_до_начала_раньшие_первыми()
    {
        var e = Assert.Single(Parsed(Ics(Single(
            Alarm(":-PT15M"), Alarm(":PT0S"), Alarm(";VALUE=DURATION:-P1D", "AUDIO")))));

        Assert.Equal([1440, 15, 0], e.Reminders);
    }

    [Fact]
    public void Оповещение_от_окончания_и_точный_момент_приводятся_к_началу()
    {
        var e = Assert.Single(Parsed(Ics(Single(
            Alarm(";RELATED=END:-PT70M"), Alarm(";VALUE=DATE-TIME:20260729T064000Z")))));

        // Час встречи плюс десять минут до начала; точный момент — за двадцать
        Assert.Equal([20, 10], e.Reminders);
    }

    [Fact]
    public void Заглушка_Apple_без_действия_не_считается_напоминанием()
    {
        var e = Assert.Single(Parsed(Ics(Single(
            Alarm(";VALUE=DATE-TIME:19760401T005545Z", "NONE")))));
        Assert.Empty(e.Reminders);
    }

    [Fact]
    public void Добавленное_напоминание_не_трогает_прежнее()
    {
        var original = Ics(Single(Alarm(":-PT15M").Replace("DESCRIPTION:Reminder", "DESCRIPTION:Своё")));
        var edited = ICloudSource.ApplyEdit(original, Utc(29, 7),
            new EventEdit { Reminders = [15, 60] }, wholeSeries: false);

        Assert.Equal([60, 15], Assert.Single(Parsed(edited)).Reminders);
        // Совпавшее оповещение осталось тем же — со своим описанием
        Assert.Contains("DESCRIPTION:Своё", edited);
    }

    [Fact]
    public void Пустой_набор_убирает_оповещения_но_не_заглушку()
    {
        var original = Ics(Single(Alarm(":-PT15M"), Alarm(";VALUE=DATE-TIME:19760401T005545Z", "NONE")));
        var edited = ICloudSource.ApplyEdit(original, Utc(29, 7),
            new EventEdit { Reminders = [] }, wholeSeries: false);

        Assert.Empty(Assert.Single(Parsed(edited)).Reminders);
        Assert.Contains("ACTION:NONE", edited);
        Assert.DoesNotContain("ACTION:DISPLAY", edited);
    }

    [Fact]
    public void Напоминание_в_начале_встречи_записывается_и_читается()
    {
        var edited = ICloudSource.ApplyEdit(Ics(Single()), Utc(29, 7),
            new EventEdit { Reminders = [0] }, wholeSeries: false);

        Assert.Equal([0], Assert.Single(Parsed(edited)).Reminders);
    }

    [Fact]
    public void Напоминание_одного_вхождения_не_меняет_остальные()
    {
        var edited = ICloudSource.ApplyEdit(Ics(Weekly(Alarm(":-PT15M"))), Utc(29, 7),
            new EventEdit { Reminders = [5] }, wholeSeries: false);

        var after = Parsed(edited);
        Assert.Equal(5, after.Count);
        Assert.Equal([5], Assert.Single(after, e => e.StartUtc == Utc(29, 7)).Reminders);
        Assert.All(after.Where(e => e.StartUtc != Utc(29, 7)), e => Assert.Equal([15], e.Reminders));
    }

    [Fact]
    public void Напоминание_всего_ряда_меняет_и_изменённые_вхождения()
    {
        var once = ICloudSource.ApplyEdit(Ics(Weekly(Alarm(":-PT15M"))), Utc(29, 7),
            new EventEdit { Subject = "Бассейн, поздно" }, wholeSeries: false);
        var edited = ICloudSource.ApplyEdit(once, Utc(22, 7),
            new EventEdit { Reminders = [30] }, wholeSeries: true);

        var after = Parsed(edited);
        Assert.Equal(5, after.Count);
        Assert.All(after, e => Assert.Equal([30], e.Reminders));
        Assert.Contains(after, e => e.Subject == "Бассейн, поздно");
    }

    [Fact]
    public void У_события_с_участниками_напоминание_не_меняется()
    {
        // Сервер Apple разослал бы изменение участникам сам
        var ics = Ics(Single(Alarm(":-PT15M")).Replace("SUMMARY:Зал",
            "SUMMARY:Зал\nATTENDEE;CN=Гость:mailto:guest@example.com"));

        var e = Assert.Single(Parsed(ics));
        Assert.Equal([15], e.Reminders);
        Assert.False(e.CanSetReminders);
        Assert.Throws<InvalidOperationException>(() => ICloudSource.ApplyEdit(ics, Utc(29, 7),
            new EventEdit { Reminders = [] }, wholeSeries: false));
    }

    [Fact]
    public void Ряд_переносится_со_своими_напоминаниями()
    {
        var series = ICloudSource.ReadSeries(Ics(Weekly(Alarm(":-PT10M"))));
        Assert.Equal([10], series.Reminders);

        var built = ICloudSource.BuildSeries(series, "copy-1", "Europe/Moscow");
        Assert.All(Parsed(built), e => Assert.Equal([10], e.Reminders));
    }
}
