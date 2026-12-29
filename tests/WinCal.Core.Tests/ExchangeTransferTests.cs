using Microsoft.Exchange.WebServices.Data;
using WinCal.Core.Sources;
using Task = System.Threading.Tasks.Task;

namespace WinCal.Core.Tests;

public class ExchangeTransferTests
{
    private static ExchangeService Service() =>
        new(ExchangeVersion.Exchange2013_SP1) { Url = new Uri("https://example.invalid/EWS/Exchange.asmx") };

    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly EventSeries Item = new()
    {
        Subject = "Занятие", Body = new string('я', 6000), StartUtc = Start, EndUtc = Start.AddHours(1),
        Free = true, Private = true, Reminders = [15],
    };

    [Fact]
    public void Новый_элемент_содержит_полное_описание_занятость_приватность_и_напоминание()
    {
        var item = ExchangeSource.BuildTransfer(Service(), Item);
        Assert.Equal(Item.Body, item.Body.Text);
        Assert.Equal(Sensitivity.Private, item.Sensitivity);
        Assert.Equal(LegacyFreeBusyStatus.Free, item.LegacyFreeBusyStatus);
        Assert.True(item.IsReminderSet);
        Assert.Equal(15, item.ReminderMinutesBeforeStart);
    }

    [Fact]
    public void Непредставимые_напоминания_отклоняются_до_записи()
    {
        var service = Service();
        Assert.Throws<InvalidOperationException>(() => ExchangeSource.BuildTransfer(service, Item with { Reminders = [-5] }));
        Assert.Throws<InvalidOperationException>(() => ExchangeSource.BuildTransfer(service, Item with { Reminders = [5, 15] }));
        Assert.Throws<InvalidOperationException>(() => ExchangeSource.BuildTransfer(service, Item with { Reminders = [40321] }));
        Assert.Equal(40320, ExchangeSource.BuildTransfer(service, Item with { Reminders = [40320] }).ReminderMinutesBeforeStart);
    }

    [Fact]
    public void Постоянное_смещение_безопасно_для_зоны_без_переходов_и_короткого_ряда()
    {
        var winter = Item with { Rule = new SeriesRule { Frequency = SeriesFrequency.Weekly, Count = 2 } };
        var year = winter with { Rule = winter.Rule! with { Count = 52 } };
        var berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var fixedZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
        TransferZone.Check(winter, berlin);
        TransferZone.Check(year, fixedZone);
        Assert.Throws<InvalidOperationException>(() => TransferZone.Check(year, berlin));
        Assert.Throws<InvalidOperationException>(() => TransferZone.Check(
            year with { Rule = year.Rule! with { Count = null } }, berlin));
    }

    [Fact]
    public void Начало_недели_сохраняется_для_ряда_с_пропуском_недель()
    {
        var rule = SeriesRule.Parse("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,SU;WKST=SU", Start);
        Assert.Equal(DayOfWeek.Sunday, ExchangeSource.FromRecurrence(
            ExchangeSource.ToRecurrence(rule, Start.ToLocalTime())).WeekStart);
    }

    [Fact]
    public async Task На_одинаковое_время_берётся_только_вхождение_нового_мастера()
    {
        var result = await ExchangeSource.SelectOccurrenceAsync(
            new[] { "other", "copy" }, "created", id => Task.FromResult(id == "copy" ? "created" : "old"));
        Assert.Equal("copy", result);
    }

    [Fact]
    public async Task Отсутствие_или_неоднозначность_вхождения_запрещают_удаление()
    {
        var candidates = new[] { "first", "second" };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExchangeSource.SelectOccurrenceAsync(candidates, "created", _ => Task.FromResult("old")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExchangeSource.SelectOccurrenceAsync(candidates, "created", _ => Task.FromResult("created")));
    }
}
