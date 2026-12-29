using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

/// <summary>
/// Сведение источников. Отказ одного не должен стоить данных другого —
/// в том числе когда отказ выглядит как отмена.
/// </summary>
public class CalendarServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);

    private sealed class WorkingSource(CalendarSource kind = CalendarSource.Exchange, bool failFirst = false) : ICalendarSource
    {
        public CalendarSource Kind => kind;
        public List<int> Windows { get; } = [];
        public List<bool> CatalogRefresh { get; } = [];
        public bool Fail { get; set; }

        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(bool refresh, CancellationToken ct)
        {
            CatalogRefresh.Add(refresh);
            return GetCalendarsAsync(ct);
        }

        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarInfo>>(
                [new CalendarInfo { Id = "cal", Source = Kind, Name = "Calendar", Color = "#fff" }]);

        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
        {
            Windows.Add((toUtc - fromUtc).Days);
            if (Fail || failFirst && Windows.Count == 1) throw new TimeoutException();
            return Task.FromResult<IReadOnlyList<CalEvent>>(
            [
                new CalEvent
                {
                    Source = Kind, CalendarId = "cal", ExternalId = "1", Subject = "Встреча",
                    StartUtc = Now, EndUtc = Now.AddMinutes(30),
                },
            ]);
        }
    }

    [Fact]
    public async Task После_сбоя_полное_окно_догружается_только_для_отставшего_источника()
    {
        var exchange = new WorkingSource();
        var apple = new WorkingSource(CalendarSource.ICloud, failFirst: true);
        using var sync = new SyncService(new CalendarService([exchange, apple]));
        await sync.RefreshNowAsync();
        Assert.True(sync.Latest!.Partial);
        Assert.True(sync.Latest.LastSuccessUtc.ContainsKey(CalendarSource.Exchange));
        Assert.False(sync.Latest.LastSuccessUtc.ContainsKey(CalendarSource.ICloud));
        await sync.RefreshNowAsync();
        Assert.False(sync.Latest!.Partial);
        Assert.True(sync.Latest.LastSuccessUtc.ContainsKey(CalendarSource.ICloud));
        await sync.RefreshNowAsync();
        Assert.Equal([97, 3, 3], exchange.Windows);
        Assert.Equal([97, 97, 3], apple.Windows);
        Assert.Equal([true, false, false], exchange.CatalogRefresh);
        Assert.Equal([true, true, false], apple.CatalogRefresh);
    }

    [Fact]
    public async Task Ближний_опрос_не_освежает_время_далёких_дней()
    {
        var source = new WorkingSource();
        using var sync = new SyncService(new CalendarService([source]));
        Assert.True(await sync.RefreshNowAsync());
        var full = sync.Latest!.LastFullSuccessUtc[source.Kind];
        Assert.True(await sync.RefreshNowAsync());
        Assert.Equal(full, sync.Latest!.LastFullSuccessUtc[source.Kind]);
        Assert.True(await sync.RefreshNowAsync(full: true));
        Assert.Equal(sync.Latest!.LastSuccessUtc[source.Kind], sync.Latest.LastFullSuccessUtc[source.Kind]);
        Assert.Equal([97, 3, 97], source.Windows);
    }

    [Fact]
    public async Task Неудачное_полное_обновление_не_подтверждает_старые_данные()
    {
        var source = new WorkingSource(failFirst: true);
        using var sync = new SyncService(new CalendarService([source]));
        Assert.False(await sync.RefreshNowAsync(full: true));
        Assert.Empty(sync.Latest!.LastFullSuccessUtc);
        Assert.True(await sync.RefreshNowAsync(full: true));
        Assert.Single(sync.Latest!.LastFullSuccessUtc);
        var latest = sync.Latest;
        source.Fail = true;
        Assert.False(await sync.RefreshNowAsync(full: true));
        Assert.True(sync.Latest!.Partial);
        Assert.Equal(latest.Events, sync.Latest.Events);
        Assert.Equal(latest.LastFullSuccessUtc, sync.Latest.LastFullSuccessUtc);
    }

    /// <summary>Так выглядит истёкший HttpClient.Timeout: отмена, которую никто не просил.</summary>
    private sealed class TimingOutSource : ICalendarSource
    {
        public CalendarSource Kind => CalendarSource.ICloud;

        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
            throw new TaskCanceledException(
                "The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.",
                new TimeoutException());

        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
            throw new InvalidOperationException("не должен вызываться");
    }

    [Fact]
    public async Task Таймаут_одного_источника_не_отменяет_данные_другого()
    {
        var service = new CalendarService([new WorkingSource(), new TimingOutSource()]);

        var snapshot = await service.FetchAsync(Now.AddDays(-1), Now.AddDays(2));

        Assert.Single(snapshot.Events);
        var failure = Assert.Single(snapshot.Failures);
        Assert.Equal(CalendarSource.ICloud, failure.Source);
        Assert.False(failure.AuthFailed);
    }

    /// <summary>Источник, который отвечает, только когда ему разрешат.</summary>
    private sealed class GatedSource(TaskCompletionSource gate) : ICalendarSource
    {
        public CalendarSource Kind => CalendarSource.ICloud;
        public int Attempts { get; private set; }

        public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
        {
            Attempts++;
            await gate.Task.WaitAsync(ct);
            return [new CalendarInfo { Id = "home", Source = Kind, Name = "Дом", Color = "#f00" }];
        }

        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalEvent>>([]);
    }

    [Fact]
    public async Task Время_источника_без_событий_появляется_только_после_ответа()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sync = new SyncService(new CalendarService([new GatedSource(gate), new WorkingSource()]));
        var seen = new List<CalendarSnapshot>();
        sync.Updated += seen.Add;
        var poll = sync.RefreshNowAsync();
        var initial = Assert.Single(seen);
        Assert.Equal(initial.TakenUtc, initial.LastSuccessUtc[CalendarSource.Exchange]);
        Assert.False(initial.LastSuccessUtc.ContainsKey(CalendarSource.ICloud));
        gate.SetResult();
        await poll.WaitAsync(TimeSpan.FromSeconds(5));
        var final = seen.Last();
        Assert.Equal(initial.TakenUtc, final.LastSuccessUtc[CalendarSource.Exchange]);
        Assert.Equal(final.TakenUtc, final.LastSuccessUtc[CalendarSource.ICloud]);
        Assert.False(initial.LastSuccessUtc.ContainsKey(CalendarSource.ICloud));
    }

    [Fact]
    public async Task Новый_опрос_ждёт_только_занятый_источник_и_не_перезаписывает_чужой_снимок()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = new WorkingSource();
        var apple = new GatedSource(gate);
        using var sync = new SyncService(new CalendarService([apple, exchange]));
        var first = sync.RefreshNowAsync();
        var next = sync.RefreshNowAsync();
        Assert.Equal(1, apple.Attempts);
        Assert.Equal([97, 3], exchange.Windows);
        gate.SetResult();
        await Task.WhenAll(first, next).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, apple.Attempts);
        Assert.Equal([97, 3], exchange.Windows);
        Assert.Equal(2, sync.Latest!.LastSuccessUtc.Count);
    }

    [Fact]
    public async Task Отмена_освобождает_ожидающий_опрос()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchange = new WorkingSource();
        var apple = new GatedSource(gate);
        var sync = new SyncService(new CalendarService([apple, exchange]));
        var first = sync.RefreshNowAsync();
        var next = sync.RefreshNowAsync();
        sync.Dispose();
        await Task.WhenAll(first, next).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await first);
        Assert.False(await next);
        Assert.Equal(1, apple.Attempts);
        Assert.Equal([97, 3], exchange.Windows);
    }

    [Fact]
    public async Task Принудительное_обновление_не_обходит_паузу_после_ошибки_входа()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate.SetException(new SourceAuthException("Ошибка входа"));
        var exchange = new WorkingSource();
        var apple = new GatedSource(gate);
        using var sync = new SyncService(new CalendarService([apple, exchange]));
        Assert.False(await sync.RefreshNowAsync());
        Assert.False(await sync.RefreshNowAsync(full: true));
        Assert.Equal(1, apple.Attempts);
        Assert.Equal([97, 97], exchange.Windows);
        Assert.True(Assert.Single(sync.Latest!.Failures).AuthFailed);
        Assert.Equal(TimeSpan.FromMinutes(30), SyncService.AuthFailureInterval);
    }

    [Fact]
    public async Task Ответивший_источник_отдаётся_не_дожидаясь_зависшего()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new CalendarService([new GatedSource(gate), new WorkingSource()]);

        await using var results = service.FetchEachAsync(Now.AddDays(-1), Now.AddDays(2)).GetAsyncEnumerator();

        // iCloud ещё держит ворота, а Exchange уже пришёл
        Assert.True(await results.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(CalendarSource.Exchange, results.Current.Source);
        Assert.Single(results.Current.Snapshot.Events);

        gate.SetResult();
        Assert.True(await results.MoveNextAsync());
        Assert.Equal(CalendarSource.ICloud, results.Current.Source);
        Assert.False(await results.MoveNextAsync());
    }

    [Fact]
    public async Task Отказ_iCloud_пришедший_вторым_не_стирает_Exchange()
    {
        // Так выглядел 1.0.2: Exchange пришёл и показался, через 30 секунд
        // пришёл таймаут iCloud — и полный опрос оставил пустой день
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sync = new SyncService(new CalendarService([new WorkingSource(), new LateFailingSource(gate)]));
        var seen = new List<int>();
        sync.Updated += s =>
        {
            seen.Add(s.Events.Count);
            gate.TrySetResult();   // iCloud отказывает только после того, как Exchange лёг в снимок
        };

        await sync.RefreshNowAsync(full: true);

        Assert.Equal([1, 1], seen);
        Assert.Single(sync.Latest!.Events);
        Assert.Equal(CalendarSource.ICloud, Assert.Single(sync.Latest.Failures).Source);
    }

    private sealed class LateFailingSource(TaskCompletionSource gate) : ICalendarSource
    {
        public CalendarSource Kind => CalendarSource.ICloud;

        public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
        {
            await gate.Task.WaitAsync(ct);
            throw new TaskCanceledException("HttpClient.Timeout", new TimeoutException());
        }

        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
            throw new InvalidOperationException("не должен вызываться");
    }

    [Fact]
    public async Task Настоящая_отмена_опроса_пробрасывается()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var service = new CalendarService([new TimingOutSource()]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.FetchAsync(Now.AddDays(-1), Now.AddDays(2), cts.Token));
    }
}
