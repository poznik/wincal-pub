namespace WinCal.Core.Sources;

/// <summary>CalendarView не поддерживает смещение страницы. Переполненные интервалы
/// запрашиваем по частям. У встречи, пересекающей границу, один ItemId.</summary>
internal static class ExchangeWindow
{
    internal const int Limit = 500;
    private const int MaxRequests = 127;

    public static async Task<IReadOnlyList<T>> ReadAsync<T>(
        DateTime fromUtc, DateTime toUtc, Func<T, string?> identity,
        Func<DateTime, DateTime, Task<(IReadOnlyList<T> Items, bool More)>> read,
        CancellationToken ct)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        var remaining = MaxRequests;
        await ReadPart(fromUtc, toUtc).ConfigureAwait(false);
        return result.Values.ToList();

        async Task ReadPart(DateTime from, DateTime to)
        {
            ct.ThrowIfCancellationRequested();
            if (--remaining < 0) throw Incomplete();
            var (items, more) = await read(from, to).ConfigureAwait(false);
            if (more || items.Count >= Limit)
            {
                // Границы передаются в EWS с точностью до секунды.
                // Сотни совпадающих встреч делением уже не разъединить.
                if (to - from <= TimeSpan.FromSeconds(1)) throw Incomplete();
                var middle = from.AddTicks((to - from).Ticks / 2);
                middle = middle.AddTicks(-(middle.Ticks % TimeSpan.TicksPerSecond));
                if (middle <= from) throw Incomplete();
                await ReadPart(from, middle).ConfigureAwait(false);
                await ReadPart(middle, to).ConfigureAwait(false);
                return;
            }
            foreach (var item in items)
            {
                var id = identity(item);
                if (string.IsNullOrEmpty(id)) throw Incomplete();
                result.TryAdd(id, item);
            }
        }
    }

    private static InvalidOperationException Incomplete() =>
        new("Exchange не отдал полный список встреч. Часть календаря недоступна.");
}
