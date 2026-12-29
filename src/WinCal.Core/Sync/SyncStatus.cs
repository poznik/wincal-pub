using WinCal.Core.Model;

namespace WinCal.Core.Sync;

public enum ReadProblem { Other, Incomplete, Timeout, Network, AccessDenied }

/// <summary>Фактические границы успешного чтения. Конец окна не включён.</summary>
public sealed record SyncWindow(DateTime StartedUtc, DateTime SuccessUtc, DateTime FromUtc, DateTime ToUtc)
{
    public bool Covers(DateTime fromUtc, DateTime toUtc) => FromUtc <= fromUtc && ToUtc >= toUtc;
}

public sealed record SyncAttempt(
    DateTime StartedUtc, DateTime FromUtc, DateTime ToUtc, bool Full,
    int CalendarIndex = 0, int CalendarCount = 0);

public sealed record SyncProgress(
    CalendarSource Source, DateTime? LastAttemptUtc, SyncAttempt? Current,
    DateTime? NextAttemptUtc, DateTime? PausedUntilUtc);

public sealed record CalendarStatus(CalendarInfo Calendar, int? Count, int? DayCount, bool Failed);

public sealed record SourceStatus(
    SyncProgress Progress, SourceFailure? Failure, SyncWindow? LastRead, SyncWindow? Full,
    SyncWindow? Near, SyncWindow? Day, bool PartialDay, IReadOnlyList<CalendarStatus> Calendars)
{
    /// <summary>
    /// Считаем по тому же снимку, который виден в календаре. Ноль достоверен
    /// только для прочитанного окна. На границах суток и при первой ошибке
    /// неизвестное число событий остаётся неизвестным.
    /// </summary>
    public static IReadOnlyList<SourceStatus> Describe(
        IReadOnlyList<SyncProgress> progress, CalendarSnapshot? snapshot, DateOnly day)
    {
        var from = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        var to = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
        var counts = new Dictionary<(CalendarSource, string), (int Total, int Day)>();
        if (snapshot is not null)
            foreach (var e in snapshot.Events)
            {
                var key = (e.Source, e.CalendarId);
                var count = counts.GetValueOrDefault(key);
                counts[key] = (count.Total + 1, count.Day + (e.StartUtc < to && e.EndUtc > from ? 1 : 0));
            }

        return progress.Select(p =>
        {
            var source = p.Source;
            var failure = snapshot?.Failures.FirstOrDefault(f => f.Source == source);
            var last = snapshot?.LastRead.GetValueOrDefault(source);
            var full = snapshot?.LastFullRead.GetValueOrDefault(source);
            var near = snapshot?.LastNearRead.GetValueOrDefault(source);
            var covering = last?.Covers(from, to) == true ? last : full?.Covers(from, to) == true ? full : null;
            var partial = covering is null && full is not null && full.FromUtc < to && full.ToUtc > from;
            var calendars = new List<CalendarStatus>();
            foreach (var calendar in snapshot?.Calendars ?? [])
            {
                if (calendar.Source != source) continue;
                var count = counts.GetValueOrDefault((source, calendar.Id));
                calendars.Add(new(calendar, last is null ? null : count.Total, covering is null ? null : count.Day,
                    failure?.Calendar?.Id == calendar.Id));
            }
            // Успешный PROPFIND может предшествовать ошибке самого первого REPORT.
            // В диагностике покажем известные календари без мнимых нулей.
            if (failure is not null)
            {
                var existing = calendars.Select(c => c.Calendar.Id).ToHashSet();
                foreach (var calendar in failure.Catalog)
                    if (existing.Add(calendar.Id))
                        calendars.Add(new(calendar, null, null, failure.Calendar?.Id == calendar.Id));
                if (failure.Calendar is { } failed && existing.Add(failed.Id))
                    calendars.Add(new(failed, null, null, true));
            }

            return new SourceStatus(p, failure, last, full, near, covering, partial, calendars);
        }).ToArray();
    }
}
