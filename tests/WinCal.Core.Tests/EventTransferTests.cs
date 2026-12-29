using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

public class EventTransferTests
{
    private static readonly CalEvent Item = new()
    {
        Source = CalendarSource.ICloud, CalendarId = "a", ResourceUrl = "test.ics", ExternalId = "1",
        Revision = "r", Subject = "Встреча", Body = "Превью", StartUtc = DateTime.UtcNow,
        EndUtc = DateTime.UtcNow.AddHours(1),
    };

    private static readonly EventSeries Original = new()
    {
        Subject = Item.Subject, Body = new string('я', 6000), Private = true, Free = true,
        Reminders = [15], StartUtc = Item.StartUtc, EndUtc = Item.EndUtc, Revision = Item.Revision,
    };

    [Fact]
    public async Task Копия_полная_и_предшествует_удалению()
    {
        EventSeries? copied = null;
        var series = EventTransfer.Apply(Item, new() { Subject = "Новое" }, Original);
        var id = await EventTransfer.WriteAsync(
            () => { copied = series; return Task.FromResult("new"); },
            () =>
            {
                Assert.Equal(Original with { Subject = "Новое" }, copied);
                Assert.Equal("Встреча", Original.Subject);
                return Task.CompletedTask;
            });
        Assert.Equal("new", id);
    }

    [Fact]
    public async Task Неполный_перенос_не_трогает_исходник()
    {
        foreach (var original in new[] { Original with { Revision = null }, Original with { Reminders = [15, 20] } })
            Assert.Throws<InvalidOperationException>(() => EventTransfer.Apply(Item, new(), original));
        var error = await Assert.ThrowsAsync<TransferIncompleteException>(() => EventTransfer.WriteAsync(
            () => throw new IOException(), () => throw new Exception()));
        Assert.Null(error.ExternalId);
        Assert.Contains("Исходник сохранён", error.Message);
    }

    [Fact]
    public async Task Сбой_удаления_сообщает_о_копии_без_автоматического_повтора()
    {
        var attempts = 0;
        var error = await Assert.ThrowsAsync<TransferIncompleteException>(() => EventTransfer.WriteAsync(
            () => Task.FromResult("new"), () => { attempts++; throw new IOException(); }));
        Assert.Contains("Копия создана", error.Message);
        Assert.Equal(1, attempts);
        Assert.Equal("new", error.ExternalId);
    }
}
