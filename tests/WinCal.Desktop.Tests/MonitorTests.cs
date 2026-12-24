using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using Xunit;

namespace WinCal.Desktop.Tests;

public class MonitorTests
{
    [Fact]
    public void Старые_настройки_открывают_день_а_выбор_режима_не_меняет_масштаб()
    {
        var day = JsonSerializer.Deserialize<UiSettings>(
            """{"zoom":1.25,"sidebarCollapsed":true,"inspectorPinned":false}""", Bridge.Json)!;
        Assert.False(day.SecondMonitor);
        var monitor = day with { SecondMonitor = true };
        var saved = JsonSerializer.Serialize(monitor, Bridge.Json);
        var actual = JsonSerializer.Deserialize<UiSettings>(saved, Bridge.Json)!;
        Assert.True(actual.SecondMonitor);
        Assert.Equal(1.25, actual.Zoom);
        Assert.True(actual.SidebarCollapsed);
        Assert.False(actual.InspectorPinned);
    }

    [Fact]
    public void Границы_дня_на_втором_мониторе_сохраняются_при_показе_ночи()
    {
        var old = JsonSerializer.Deserialize<UiSettings>("""{"secondMonitor":true}""", Bridge.Json)!;
        Assert.False(old.HideMonitorNight);
        Assert.False(old.ExpandMonitorHours);
        Assert.Equal(7, old.MonitorDayStart);
        Assert.Equal(22, old.MonitorDayEnd);

        var saved = old with { HideMonitorNight = true, MonitorDayStart = 6, MonitorDayEnd = 23 };
        foreach (var hide in new[] { true, false })
        foreach (var expand in new[] { true, false })
        {
            var json = JsonSerializer.Serialize(saved with { HideMonitorNight = hide, ExpandMonitorHours = expand }, Bridge.Json);
            var actual = JsonSerializer.Deserialize<UiSettings>(json, Bridge.Json)!;
            Assert.Equal(hide, actual.HideMonitorNight);
            Assert.Equal(expand, actual.ExpandMonitorHours);
            Assert.Equal(6, actual.MonitorDayStart);
            Assert.Equal(23, actual.MonitorDayEnd);
        }
    }

    [Fact]
    public void Фильтр_нижней_панели_хранится_отдельно_от_видимости_календарей()
    {
        var old = JsonSerializer.Deserialize<UiSettings>(
            """{"secondMonitor":true,"hidden":["archive"]}""", Bridge.Json)!;
        Assert.False(old.FilterMonitorCalendars);
        Assert.Empty(old.MonitorCalendarIds);

        var selected = old with { FilterMonitorCalendars = true, MonitorCalendarIds = ["work", "home"] };
        var saved = JsonSerializer.Serialize(selected, Bridge.Json);
        var actual = JsonSerializer.Deserialize<UiSettings>(saved, Bridge.Json)!;
        Assert.True(actual.FilterMonitorCalendars);
        Assert.Equal(["work", "home"], actual.MonitorCalendarIds);
        Assert.Equal(["archive"], actual.Hidden);
    }

    [Fact]
    public void Порядок_календарей_сохраняется_независимо_от_режима_и_фильтра_панели()
    {
        var old = JsonSerializer.Deserialize<UiSettings>(
            """{"secondMonitor":true,"filterMonitorCalendars":true,"monitorCalendarIds":["home"]}""", Bridge.Json)!;
        Assert.False(old.OrderByCalendar);
        Assert.Empty(old.CalendarOrder);

        var updated = old with { OrderByCalendar = true, CalendarOrder = ["work", "home"] };
        var json = JsonSerializer.Serialize(updated, Bridge.Json);
        var actual = JsonSerializer.Deserialize<UiSettings>(json, Bridge.Json)!;
        Assert.True(actual.OrderByCalendar);
        Assert.Equal(["work", "home"], actual.CalendarOrder);
        Assert.True(actual.SecondMonitor);
        Assert.True(actual.FilterMonitorCalendars);
        Assert.Equal(["home"], actual.MonitorCalendarIds);
    }

    [Fact]
    public void Полоса_получает_сегодня_и_завтра_без_описаний_и_отклонённых()
    {
        var day = new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Local);
        CalEvent Item(int start, int end) => new()
        {
            Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = "test",
            Subject = "План", Body = "Описание", StartUtc = day.AddHours(start).ToUniversalTime(),
            EndUtc = day.AddHours(end).ToUniversalTime(),
        };
        var ongoing = Item(-1, 1) with { MyResponse = ResponseKind.NoResponse };
        var tomorrow = Item(47, 49);
        var list = UiMapper.MonitorEvents([
            Item(-1, 0), ongoing, Item(0, 24) with { AllDay = true },
            Item(12, 13) with { MyResponse = ResponseKind.Declined }, tomorrow, Item(48, 50)
        ], day);
        var data = JsonSerializer.SerializeToElement(list, Bridge.Json);
        Assert.Equal(2, data.GetArrayLength());
        Assert.Equal(ongoing.Key, data[0].GetProperty("id").GetString());
        Assert.Equal(tomorrow.Key, data[1].GetProperty("id").GetString());
        Assert.False(data[0].TryGetProperty("body", out _));
        Assert.Equal("noreply", data[0].GetProperty("response").GetString());
        Assert.Equal("2027-01-01T23:00:00", data[1].GetProperty("startLocal").GetString());
    }
}
