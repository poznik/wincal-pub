using System.Globalization;
using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal;

/// <summary>Запрос содержит обе даты включительно в часовом поясе окна.</summary>
internal sealed record AvailabilityRequest(string RequestId, string From, string To)
{
    internal bool TryRange(DateTime now, out DateTime start, out DateTime end)
    {
        start = end = default;
        if (!Guid.TryParseExact(RequestId, "D", out _) ||
            !DateOnly.TryParseExact(From, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from) ||
            !DateOnly.TryParseExact(To, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var to) ||
            from < DateOnly.FromDateTime(now.ToLocalTime()) || from > to || to.DayNumber - from.DayNumber >= 90 ||
            to.DayNumber >= DateOnly.MaxValue.DayNumber - 1) return false;
        start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        return end > start;
    }
}

internal sealed record BusySpan(DateTime StartUtc, DateTime EndUtc, string CalendarId);

internal sealed record BusyIntervals(string RequestId, string From, string To, bool Ok, string? Reason,
    DateTime? FreshUntilUtc = null, DateTime? CoveredFromUtc = null, DateTime? CoveredToUtc = null,
    IReadOnlyList<BusySpan>? Intervals = null);

/// <summary>Расширенный поиск не зависит от того, какой день сейчас открыт.
/// Вместо второго кэша используется тот же снимок, что и для диагностики.</summary>
internal static class Availability
{
    internal const int MaxBuffer = 180;
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(3);

    internal static BusyIntervals Describe(AvailabilityRequest request, CalendarSnapshot? snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now, string? excludeEventKey = null)
    {
        BusyIntervals Fail(string reason) => new(request.RequestId, request.From, request.To, false, reason);
        if (!request.TryRange(now, out var start, out var end)) return Fail("outside");
        if (progress.Any(s => s.PausedUntilUtc > now) || snapshot?.Failures.Any(f => f.AuthFailed) == true)
            return Fail("auth");
        if (snapshot == null || progress.Count == 0) return Fail("loading");
        if (snapshot.Partial) return Fail("partial");

        var from = start.AddMinutes(-MaxBuffer);
        var to = end.AddMinutes(MaxBuffer);
        var expires = DateTime.MaxValue;
        foreach (var source in progress)
        {
            // Выбираем самое свежее чтение, покрывающее целиком запрошенные даты.
            // Нельзя «освежить» следующую неделю сегодняшним ближним опросом.
            var full = snapshot.LastFullRead.GetValueOrDefault(source.Source);
            var last = snapshot.LastRead.GetValueOrDefault(source.Source);
            if (last == null || full == null) return Fail("loading");
            var window = last.Covers(start, end) ? last : full;
            if (!window.Covers(start, end)) return Fail("outside");
            if (now - window.SuccessUtc >= Freshness || window.SuccessUtc > now.AddSeconds(5))
                return Fail("stale");
            if (window.SuccessUtc + Freshness < expires) expires = window.SuccessUtc + Freshness;
            if (from < window.FromUtc) from = window.FromUtc;
            if (to > window.ToUtc) to = window.ToUtc;
        }

        // Окно включает соседние сутки в пределах возможных запасов.
        // Отправляем только время и календарь, включая скрытые строки сайдбара.
        var intervals = snapshot.Events.Where(e => e.BlocksTime && e.StartUtc < to && e.EndUtc > from &&
                (excludeEventKey == null || e.Key != excludeEventKey))
            .Select(e => new BusySpan(e.StartUtc, e.EndUtc, e.CalendarId)).ToArray();
        return new(request.RequestId, request.From, request.To, true, null, expires, from, to, intervals);
    }

    internal static void ValidateChoice(CalendarCommand cmd)
    {
        if (cmd.Before is < 0 or > MaxBuffer || cmd.After is < 0 or > MaxBuffer ||
            cmd.ExcludedCalendarIds is { } ids && ids.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("Проверь запас времени и выбранные календари.");
    }

    internal static void CheckSelection(CalendarCommand cmd, CalendarSnapshot snapshot,
        DateTime start, DateTime end, DateTime now)
    {
        ValidateChoice(cmd);
        var excluded = new HashSet<string>(cmd.ExcludedCalendarIds ?? [], StringComparer.Ordinal);
        if (!snapshot.Calendars.Any(c => !excluded.Contains(c.Id)))
            throw new InvalidOperationException("Выбери хотя бы один календарь для проверки занятости.");

        var from = start.AddMinutes(-cmd.Before);
        var until = end.AddMinutes(cmd.After);
        if (snapshot.Partial || start < now || snapshot.Events.Any(e =>
            e.BlocksTime && !excluded.Contains(e.CalendarId) && e.StartUtc < until && e.EndUtc > from))
            throw new InvalidOperationException("Время уже занято или недоступно с выбранным запасом. Выбери другой промежуток.");
    }
}
