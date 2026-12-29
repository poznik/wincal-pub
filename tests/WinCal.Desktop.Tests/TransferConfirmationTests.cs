using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class TransferConfirmationTests
{
    private static readonly DateTime Now = new(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
    private static readonly CalendarInfo Home = new()
        { Id = "home", Name = "Личное", Color = "#123", Source = CalendarSource.ICloud };
    private static readonly CalendarInfo Work = new()
        { Id = "work", Name = "Работа", Color = "#456", Source = CalendarSource.Exchange };
    private static readonly CalEvent Item = new()
    {
        CalendarId = Home.Id, Source = Home.Source, ExternalId = "a", Subject = "Задача",
        StartUtc = Now, EndUtc = Now.AddHours(1), Revision = "v1", ResourceUrl = "private-path", Body = "private-body",
    };
    private static CalendarSnapshot View => new([Home, Work], [Item], Now, []);
    private static CalendarCommand Command => new()
        { Id = Item.Key, Revision = Item.Revision, CalendarId = Work.Id, WholeSeries = false };
    private static TransferChoice Choice => TransferChoice.Resolve(View, Command, out _);

    [Fact]
    public void Из_личного_календаря_нужно_отдельное_разрешение_даже_на_копию()
    {
        var approval = new TransferApproval(Choice, Now);
        Assert.True(approval.RequiresDisclosure);
        var command = Command with { PreviewToken = approval.Token };
        Assert.Throws<InvalidOperationException>(() => approval.Authorize(Choice, command, TransferMode.Copy, Now));
        var reverse = Choice with { Source = Work, Destination = Home };
        Assert.False(new TransferApproval(reverse, Now).RequiresDisclosure);
    }

    [Theory]
    [InlineData(TransferMode.Copy)]
    [InlineData(TransferMode.Move)]
    public void Одно_подтверждение_допускает_одну_запись(TransferMode mode)
    {
        var approval = new TransferApproval(Choice, Now);
        var command = Command with { PreviewToken = approval.Token, DisclosureConfirmed = true };
        approval.Authorize(Choice, command, mode, Now.AddMinutes(4));
        Assert.Throws<InvalidOperationException>(() => approval.Authorize(Choice, command, mode, Now.AddMinutes(4)));
    }

    [Fact]
    public void Подтверждение_привязано_к_версии_правкам_назначению_и_сроку()
    {
        var approval = new TransferApproval(Choice, Now);
        var command = Command with { PreviewToken = approval.Token, DisclosureConfirmed = true };
        void Reject(TransferChoice choice, CalendarCommand cmd, DateTime time) =>
            Assert.Throws<InvalidOperationException>(() => approval.Authorize(choice, cmd, TransferMode.Move, time));
        Reject(Choice, command with { PreviewToken = "other" }, Now);
        Reject(Choice with { Revision = "v2" }, command, Now);
        Reject(Choice with { WholeSeries = true }, command, Now);
        Reject(Choice with { Destination = Work with { Id = "new" } }, command, Now);
        Reject(Choice with { Source = Home with { CanDelete = false } }, command, Now);
        Reject(Choice with { Edit = new() { Body = "другая версия" } }, command, Now);
        Reject(Choice, command, Now.AddMinutes(5));
        Reject(Choice, command, Now.AddSeconds(-1));
    }

    [Fact]
    public void Для_копии_достаточно_права_читать_исходник()
    {
        var readOnly = Home with { CanDelete = false, CanEdit = false };
        var snapshot = View with { Calendars = [readOnly, Work] };
        var choice = TransferChoice.Resolve(snapshot, Command, out _);
        var copy = new TransferApproval(choice, Now);
        var move = new TransferApproval(choice, Now);
        copy.Authorize(choice, Command with { DisclosureConfirmed = true, PreviewToken = copy.Token }, TransferMode.Copy, Now);
        Assert.Throws<InvalidOperationException>(() => move.Authorize(choice,
            Command with { DisclosureConfirmed = true, PreviewToken = move.Token }, TransferMode.Move, Now));

        var mapped = JsonSerializer.SerializeToElement(UiMapper.Event(Item, readOnly, new()), Bridge.Json);
        Assert.True(mapped.GetProperty("canCopy").GetBoolean());
        Assert.False(mapped.GetProperty("canMove").GetBoolean());
        Assert.False(mapped.GetProperty("canEdit").GetBoolean());
        var masked = JsonSerializer.SerializeToElement(UiMapper.Event(Item, Home,
            new() { Mode = PresentationSettings.Personal }), Bridge.Json);
        Assert.False(masked.GetProperty("canCopy").GetBoolean());
        Assert.False(masked.GetProperty("canMove").GetBoolean());
    }

    [Fact]
    public void Предпросмотр_запрещает_рассылки_чужие_встречи_и_частичный_ряд()
    {
        void Reject(CalendarCommand cmd, CalendarSnapshot snapshot) =>
            Assert.Throws<InvalidOperationException>(() => TransferChoice.Resolve(snapshot, cmd, out _));
        Reject(Command with { Attendees = [] }, View);
        Reject(Command with { Notify = true }, View);
        Reject(Command with { Revision = null }, View);
        Reject(Command with { CalendarId = Home.Id }, View);
        Reject(Command with { WholeSeries = true }, View);
        Reject(Command, View with { Events = [Item with { AllDay = true }] });
        Reject(Command, View with { Events = [Item with { Scheduled = true }] });
        Reject(Command, View with { Events = [Item with { Attendees = [new("O", null, ResponseKind.Organizer, false, true)] }] });
        Reject(Command, View with { Failures = [new(Work.Source, "нет сети", false)] });
        Reject(Command, View with { Calendars = [Home, Work with { EffectiveRights = new(false, true, true) }] });
        var series = View with { Events = [Item with { Recurring = true }] };
        Reject(Command, series);
        Reject(Command with { WholeSeries = true, Subject = "Изменение" }, series);
        Assert.True(TransferChoice.Resolve(series, Command with { WholeSeries = true }, out _).WholeSeries);
    }

    [Fact]
    public void Контракт_предпросмотра_содержит_местные_даты_и_никаких_сырых_данных()
    {
        var request = Guid.NewGuid().ToString("D");
        var approval = new TransferApproval(Choice, Now);
        var p = new TransferPreview("Тест", Now, Now.AddHours(1), true, "Каждый день",
            [15], [Now.AddDays(1)], [], [Now, Now.AddDays(2)], true, false, true, false,
            [], "UTC", "UTC", true, true, null, null) { SourceReminders = [30] };
        var preview = TransferConfirmation.ForWindow(request, approval, p, Now, Now);
        var json = JsonSerializer.SerializeToElement(preview, Bridge.Json);
        Assert.Equal(request, json.GetProperty("requestId").GetString());
        Assert.Equal(approval.Token, json.GetProperty("token").GetString());
        Assert.Equal(Now.AddMinutes(5), json.GetProperty("expiresUtc").GetDateTime());
        Assert.True(json.GetProperty("requiresDisclosure").GetBoolean());
        Assert.True(json.GetProperty("private").GetBoolean());
        Assert.Equal(Now.AddDays(2).ToLocalTime().ToString("s"), json.GetProperty("dates")[1].GetString());
        Assert.Empty(json.GetProperty("changed").EnumerateArray());
        Assert.Equal(15, json.GetProperty("targetReminders")[0].GetInt32());
        Assert.Equal(30, json.GetProperty("sourceReminders")[0].GetInt32());
        Assert.DoesNotContain("private-path", json.GetRawText());
        Assert.DoesNotContain("private-body", json.GetRawText());
    }

    [Fact]
    public async Task Для_перехода_нужна_проверенная_связь_экземпляра_с_мастером()
    {
        var first = Item with { Source = Work.Source, CalendarId = Work.Id, Recurring = true, ExternalId = "one" };
        var second = first with { ExternalId = "two" };
        var before = View;
        var after = View with
        {
            Events = [first, second, Item, second with { ExternalId = "other", StartUtc = Now.AddDays(1) }],
            LastSuccessUtc = View.LastSuccessUtc.Add(Work.Source, Now.AddMinutes(1)),
        };
        var result = new WriteResult(true, Work.Id, "master", Now);
        Assert.Null(result.FindKey(after, before));
        var calls = 0;
        var id = await result.FindTransferKeyAsync(after, before, (master, list, _) =>
        {
            calls++;
            Assert.Equal("master", master);
            Assert.Equal(["one", "two"], list);
            return Task.FromResult<string?>("two");
        });
        Assert.Equal(1, calls);
        Assert.Equal(second.Key, id);
        Assert.Null(await result.FindTransferKeyAsync(after, before, (_, _, _) => Task.FromResult<string?>("other")));
        Assert.Null(await result.FindTransferKeyAsync(after, before, (_, _, _) => throw new TimeoutException()));
        Assert.Null(await result.FindTransferKeyAsync(after, after, (_, _, _) =>
        {
            calls++;
            return Task.FromResult<string?>("one");
        }));
        Assert.Equal(1, calls);
    }

    private sealed class LocalCalendars : ICalendarSource
    {
        public CalendarSource Kind => Home.Source;
        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarInfo>>([Home, Home with { Id = "other" }]);
        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(DateTime from, DateTime to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalEvent>>([Item]);
    }

    [Theory]
    [InlineData("moveEvent")]
    [InlineData("copyEvent")]
    [InlineData("updateEvent")]
    public async Task Прямая_смена_календаря_без_предпросмотра_не_доходит_до_сервиса(string type)
    {
        using var sync = new SyncService(new CalendarService([new LocalCalendars()]));
        await sync.RefreshNowAsync(true);
        var commands = new CalendarCommands(sync, null, null);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            commands.ExecuteAsync(type, Command with { CalendarId = "other", PreviewToken = "other" }));
        Assert.Contains("предпросмотр", failure.Message);
    }
}
