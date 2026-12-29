using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

public class SyncStatusTests
{
    private sealed class Source : ICalendarSource
    {
        public CalendarSource Kind => CalendarSource.Exchange;
        public CredentialGuard Gate { get; } = CredentialGuard.Isolated();
        CredentialGuard? ICalendarSource.AuthGuard => Gate;
        public int Calls;
        public Exception? Error;
        public TaskCompletionSource? Hold;

        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<CalendarInfo>>(
                [new CalendarInfo { Id = "work", Source = Kind, Name = "Работа", Color = "#123456" }]);
        }

        public async Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
        {
            if (Hold is not null) await Hold.Task.WaitAsync(ct);
            if (Error is not null) throw Error;
            return [];
        }
    }

    [Fact]
    public async Task Переполнение_окна_Exchange_помечает_ответ_неполным()
    {
        var source = new Source();
        using var sync = new SyncService(new CalendarService([source]));
        var start = DateTime.UtcNow;
        source.Error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExchangeWindow.ReadAsync<string>(start, start.AddSeconds(1), id => id,
                (_, _) => Task.FromResult(((IReadOnlyList<string>)Array.Empty<string>(), true)), default));
        Assert.False(await sync.RefreshNowAsync(true));
        var failure = Assert.Single(sync.Latest!.Failures);
        Assert.Equal(ReadProblem.Incomplete, failure.Problem);
        Assert.Equal("work", failure.Calendar!.Id);
        Assert.Empty(sync.Latest.LastRead);
    }

    [Fact]
    public async Task Прогресс_загрузки_и_план_следующего_опроса_не_вызывают_чтения()
    {
        var source = new Source { Hold = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var sync = new SyncService(new CalendarService([source]));
        Assert.Null(sync.Progress.Single().LastAttemptUtc);
        var loading = new TaskCompletionSource<SyncProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<SyncProgress>(TaskCreationOptions.RunContinuationsAsynchronously);
        sync.StatusChanged += () =>
        {
            var status = Assert.Single(sync.Progress);
            if (status.Current?.CalendarIndex == 1) loading.TrySetResult(status);
        };
        sync.Updated += _ => done.TrySetResult(Assert.Single(sync.Progress));
        sync.Start();
        var reading = await loading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reading.Current!.Full);
        Assert.Equal(reading.LastAttemptUtc, reading.Current.StartedUtc);
        Assert.Equal(97, (reading.Current.ToUtc - reading.Current.FromUtc).TotalDays);
        Assert.Null(sync.Latest);
        source.Hold.SetResult();
        var read = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(read.Current);
        var window = sync.Latest!.LastFullRead[source.Kind];
        Assert.Equal(reading.Current.FromUtc, window.FromUtc);
        Assert.True(window.StartedUtc >= reading.LastAttemptUtc);
        Assert.InRange((read.NextAttemptUtc!.Value - window.SuccessUtc).TotalSeconds, 59, 65);
        for (var i = 0; i < 10; i++)
        {
            var status = sync.Describe(sync.Latest, DateOnly.FromDateTime(DateTime.Today));
            Assert.Equal(0, Assert.Single(status).Calendars.Single().DayCount);
        }
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task Отказ_при_записи_сразу_обновляет_статус_и_блокирует_ручную_проверку()
    {
        var source = new Source();
        using var sync = new SyncService(new CalendarService([source]));
        var changes = 0;
        sync.StatusChanged += () => changes++;
        await Assert.ThrowsAsync<SourceAuthException>(() =>
            source.Gate.RunAsync(() => Task.FromException(new SourceAuthException("Отказ"))));
        Assert.Equal(1, changes);
        Assert.False(await sync.RefreshNowAsync(true));
        Assert.Equal(0, source.Calls);
        var progress = Assert.Single(sync.Progress);
        Assert.InRange((progress.PausedUntilUtc!.Value - DateTime.UtcNow).TotalSeconds, 1795, 1801);
        Assert.Equal(progress.PausedUntilUtc, progress.NextAttemptUtc);
    }

    [Fact]
    public async Task Остаток_паузы_не_продлевается_при_ручном_обновлении()
    {
        var source = new Source
        {
            Error = new SourceAuthException("Отказ") { RetryAfter = TimeSpan.FromSeconds(43) },
        };
        using var sync = new SyncService(new CalendarService([source]));
        Assert.False(await sync.RefreshNowAsync());
        var progress = Assert.Single(sync.Progress);
        Assert.InRange((progress.PausedUntilUtc!.Value - DateTime.UtcNow).TotalSeconds, 40, 44);
        Assert.False(await sync.RefreshNowAsync(true));
        Assert.Equal(1, source.Calls);
        Assert.Equal(progress.LastAttemptUtc, sync.Progress.Single().LastAttemptUtc);
        var status = SourceStatus.Describe(sync.Progress, sync.Latest, DateOnly.FromDateTime(DateTime.Today));
        var calendar = Assert.Single(status).Calendars.Single();
        Assert.True(calendar.Failed);
        Assert.Null(calendar.Count);
        Assert.Null(calendar.DayCount);
    }

    [Fact]
    public async Task Смена_дня_выбирает_подходящее_окно_и_считает_по_пересечению()
    {
        var source = new Source();
        using var sync = new SyncService(new CalendarService([source]));
        await sync.RefreshNowAsync();
        await sync.RefreshNowAsync();
        var snapshot = sync.Latest!;
        var today = DateOnly.FromDateTime(DateTime.Today);
        var midnight = DateTime.Today.ToUniversalTime();
        CalEvent Block(string id, int from, int to) => new()
        {
            CalendarId = "work", Source = source.Kind, Subject = "Встреча", ExternalId = id,
            StartUtc = midnight.AddMinutes(from), EndUtc = midnight.AddMinutes(to),
        };
        snapshot = snapshot with { Events = [Block("ends", -60, 0), Block("during", -30, 30)] };
        SourceStatus Day(DateOnly date) => Assert.Single(sync.Describe(snapshot, date));
        Assert.Equal(snapshot.LastNearRead[source.Kind], Day(today).Day);
        Assert.Equal(1, Day(today).Calendars.Single().DayCount);
        Assert.Equal(2, Day(today).Calendars.Single().Count);
        Assert.Equal(snapshot.LastFullRead[source.Kind], Day(today.AddDays(10)).Day);
        Assert.Null(Day(today.AddDays(100)).Calendars.Single().DayCount);
        var edge = DateOnly.FromDateTime(snapshot.LastFullRead[source.Kind].ToUtc.ToLocalTime().AddHours(-1));
        var truncated = snapshot.LastFullRead[source.Kind] with
        {
            ToUtc = edge.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Local).ToUniversalTime(),
        };
        snapshot = snapshot with { LastFullRead = snapshot.LastFullRead.SetItem(source.Kind, truncated) };
        Assert.True(Day(edge).PartialDay);
        Assert.Null(Day(edge).Day);
    }
}
