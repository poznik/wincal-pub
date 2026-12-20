using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>Ключ события, право отвечать и разбор тела встречи.</summary>
public class EventModelTests
{
    private static CalEvent Event(string externalId, DateTime start, CalendarSource source = CalendarSource.Exchange) => new()
    {
        Source = source,
        CalendarId = "cal",
        ExternalId = externalId,
        Subject = "Встреча",
        StartUtc = start,
        EndUtc = start.AddMinutes(30),
    };

    [Fact]
    public void Ключ_различает_повторы_одного_события()
    {
        // В iCloud один UID приходится на все повторы — различает время начала
        var first = Event("uid", new DateTime(2026, 7, 29, 8, 0, 0, DateTimeKind.Utc));
        var second = Event("uid", new DateTime(2026, 8, 5, 8, 0, 0, DateTimeKind.Utc));

        Assert.NotEqual(first.Key, second.Key);
    }

    [Fact]
    public void Ключ_меняется_при_переносе_встречи()
    {
        // Перенос считается новым событием, поэтому уведомление придёт заново
        var start = new DateTime(2026, 7, 29, 8, 0, 0, DateTimeKind.Utc);
        Assert.NotEqual(Event("uid", start).Key, Event("uid", start.AddHours(1)).Key);
    }

    [Fact]
    public void Ключ_различает_источники()
    {
        var start = new DateTime(2026, 7, 29, 8, 0, 0, DateTimeKind.Utc);
        Assert.NotEqual(Event("uid", start, CalendarSource.Exchange).Key,
                        Event("uid", start, CalendarSource.ICloud).Key);
    }

    [Theory]
    [InlineData(ResponseKind.NoResponse, true)]
    [InlineData(ResponseKind.Tentative, true)]
    [InlineData(ResponseKind.Accepted, true)]
    [InlineData(ResponseKind.Declined, true)]
    [InlineData(ResponseKind.Organizer, false)]   // своей встрече не отвечают
    [InlineData(ResponseKind.None, false)]        // приглашения нет вовсе
    public void Отвечать_можно_только_на_приглашение(ResponseKind kind, bool expected)
    {
        var e = Event("id", DateTime.UtcNow) with { MyResponse = kind };
        Assert.Equal(expected, e.CanRespond);
    }

    [Fact]
    public void В_iCloud_отвечать_нельзя_даже_с_приглашением()
    {
        // Ответы через CalDAV работают ненадёжно — решение из постановки
        var e = Event("id", DateTime.UtcNow, CalendarSource.ICloud) with { MyResponse = ResponseKind.NoResponse };
        Assert.False(e.CanRespond);
    }

    [Theory]
    [InlineData(ResponseKind.Organizer, true)]
    [InlineData(ResponseKind.None, true)]
    [InlineData(ResponseKind.Accepted, false)]    // чужая встреча — у себя лежит копия
    [InlineData(ResponseKind.NoResponse, false)]
    public void Править_можно_только_своё(ResponseKind kind, bool expected)
    {
        var e = Event("id", DateTime.UtcNow) with { MyResponse = kind };
        Assert.Equal(expected, e.CanEdit);
    }

    [Fact]
    public void Событие_на_весь_день_не_правится()
    {
        var e = Event("id", DateTime.UtcNow) with { MyResponse = ResponseKind.Organizer, AllDay = true };
        Assert.False(e.CanEdit);
    }

    [Fact]
    public void Тело_встречи_очищается_от_пустых_строк()
    {
        var cleaned = ExchangeSource.CleanBody("Первая\r\n\r\n\r\n\r\nВторая\r\n\r\n   ");
        Assert.Equal("Первая\n\nВторая", cleaned);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  \r\n ")]
    public void Пустое_тело_превращается_в_ничего(string? raw)
    {
        Assert.Null(ExchangeSource.CleanBody(raw));
    }

    [Fact]
    public void Длинное_тело_обрезается()
    {
        // Приглашения корпоративных систем тянут служебные простыни
        var cleaned = ExchangeSource.CleanBody(new string('я', 9000));
        Assert.NotNull(cleaned);
        Assert.True(cleaned!.Length <= 4001);      // 4000 плюс многоточие
        Assert.EndsWith("…", cleaned);
    }

    [Theory]
    [InlineData("https://meet.example.com/c/team ", "https://meet.example.com/c/team")]
    [InlineData("Переговорка 3, https://talk.example.com/x", "https://talk.example.com/x")]
    [InlineData("Переговорка 3", null)]
    [InlineData(null, null)]
    public void Ссылка_на_созвон_вынимается_из_текста(string? text, string? expected)
    {
        Assert.Equal(expected, ExchangeSource.ExtractUrl(text));
    }

    [Fact]
    public void Зона_события_отдаётся_без_правил_перехода()
    {
        // Из мёртвых правил перевода времени библиотека EWS собирает битое
        // определение зоны, и сервер отвечает «A referenced period is missing»
        var zone = ExchangeSource.FixedZone(new DateTime(2026, 7, 30, 14, 0, 0, DateTimeKind.Local));
        Assert.Empty(zone.GetAdjustmentRules());
    }

    [Fact]
    public void Смещение_зоны_события_совпадает_с_местным()
    {
        // Плоская зона не должна сдвигать время: смещение берётся на момент события
        var moment = new DateTime(2026, 7, 30, 14, 0, 0, DateTimeKind.Local);
        var zone = ExchangeSource.FixedZone(moment);

        Assert.Equal(TimeZoneInfo.Local.GetUtcOffset(moment), zone.GetUtcOffset(moment));
        Assert.Equal(TimeZoneInfo.Local.Id, zone.Id);
    }

    [Theory]
    [InlineData("DEBUG", LogLevel.Debug)]
    [InlineData("info", LogLevel.Info)]
    [InlineData("WARN", LogLevel.Warning)]
    [InlineData("ERROR", LogLevel.Error)]
    [InlineData("чепуха", LogLevel.Info)]
    [InlineData(null, LogLevel.Info)]
    public void Уровень_журнала_разбирается_из_настройки(string? raw, LogLevel expected)
    {
        Assert.Equal(expected, Log.ParseLevel(raw));
    }
}
