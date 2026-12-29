using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

public class ExchangeWindowTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(500, false)]
    [InlineData(100, true)]
    public async Task Переполненное_окно_делится_с_устранением_повтора_на_границе(int count, bool more)
    {
        var calls = 0;
        var result = await ExchangeWindow.ReadAsync<int>(Start, Start.AddDays(2), n => n.ToString(), (from, to) =>
        {
            calls++;
            var split = to - from == TimeSpan.FromDays(2);
            var page = split ? Enumerable.Range(0, count) : Enumerable.Range(from == Start ? 0 : 250, 251);
            return Task.FromResult<(IReadOnlyList<int>, bool)>((page.ToArray(), split && more));
        }, default);
        Assert.Equal(3, calls);
        Assert.Equal(Enumerable.Range(0, 501), result);
    }

    [Fact]
    public async Task Неустранимое_переполнение_прерывается_с_ошибкой()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ExchangeWindow.ReadAsync<int>(Start, Start.AddDays(97), n => n.ToString(), (_, _) =>
            {
                calls++;
                return Task.FromResult<(IReadOnlyList<int>, bool)>(([1], true));
            }, default));
        Assert.InRange(calls, 1, 30);
    }

    [Fact]
    public async Task Отмена_не_даёт_начать_следующий_запрос()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ExchangeWindow.ReadAsync<int>(Start, Start.AddDays(97), n => n.ToString(), (_, _) =>
            {
                calls++;
                cts.Cancel();
                return Task.FromResult<(IReadOnlyList<int>, bool)>(([1], true));
            }, cts.Token));
        Assert.Equal(1, calls);
    }
}
