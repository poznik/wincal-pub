using WinCal.Core.Model;
using WinCal.Core.Settings;

namespace WinCal.Core.Sync;

/// <summary>Start и End — показания местных часов в минутах от 0 до 1440.
/// Minutes — фактическая длительность, учитывающая перевод часов.</summary>
public sealed record WeekSpan(int Start, int End, int Minutes);

public sealed record WeekDay(DateOnly Date, int DayMinutes, string? Reason, DateTime? FreshUntilUtc,
    WeekSpan[] Work, WeekSpan[] Busy, WeekSpan[] Exchange, WeekSpan[] ICloud,
    WeekSpan[] Conflicts, WeekSpan[] Dense, WeekSpan[] Outside, WeekSpan[] Free,
    int BusyMinutes, int MeetingCount, int ConflictMinutes, int OutsideMinutes,
    int FreeMinutes, int LongestFreeMinutes);

public sealed record WeekTotals(int BusyMinutes, int MeetingCount, int ConflictMinutes,
    int OutsideMinutes, int FreeMinutes, int LongestFreeMinutes, int CompleteDays, int StaleDays);

/// <summary>Обе даты включительно. В отчёт не попадают названия и идентификаторы встреч.</summary>
public sealed record WeekReport(DateOnly From, DateOnly To, bool Masked, int Before, int After, int Duration,
    WeekDay[] Days, WeekTotals Summary);

/// <summary>Обзор полной недели из снимка. Ничего не запрашивает у поставщиков.</summary>
public static partial class CompactWeek
{
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ShortBreak = TimeSpan.FromMinutes(10);

    public static WeekReport Describe(DateOnly selected, CalendarSnapshot? snapshot,
        IReadOnlyList<SyncProgress> progress, TimeSearchProfile? work, DateTime nowUtc,
        TimeZoneInfo? zone = null, bool masked = false)
    {
        if (selected.Year is < 2 or > 9998) throw new ArgumentOutOfRangeException(nameof(selected));
        zone ??= TimeZoneInfo.Local;
        var monday = selected.AddDays(-(((int)selected.DayOfWeek + 6) % 7));
        var profile = Profile(work);
        var clocks = Enumerable.Range(0, 7).Select(i => new DayClock(monday.AddDays(i), zone)).ToArray();
        var start = clocks[0].Start;
        var end = clocks[^1].End;

        // Берём также соседние встречи, если их заденут запасы. Видимость в
        // сайдбаре и исключения из поиска не меняют фактическую занятость недели.
        var lower = start.AddMinutes(-profile.Before);
        var upper = end.AddMinutes(profile.After);
        var events = (snapshot?.Events ?? []).Where(e => e.BlocksTime && e.StartUtc < e.EndUtc &&
                e.StartUtc < upper && e.EndUtc > lower)
            // Если один ключ попал в снимок дважды, не теряем занятый хвост
            // более длинного экземпляра и не удваиваем число встреч.
            .GroupBy(e => (e.Source, e.CalendarId, e.ExternalId, e.StartUtc))
            .Select(g => g.MaxBy(e => e.EndUtc)!)
            .OrderBy(e => e.StartUtc).ToArray();
        var sources = progress.Select(p => p.Source).Concat(snapshot?.Calendars.Select(c => c.Source) ?? [])
            .Concat(snapshot?.LastRead.Keys ?? []).Concat(snapshot?.LastFullRead.Keys ?? [])
            .Concat(events.Select(e => e.Source)).Distinct().ToArray();
        var unavailable = snapshot?.Failures.Any(f => f.AuthFailed) == true ||
            progress.Any(p => p.PausedUntilUtc > nowUtc) ? "auth"
            : snapshot == null || sources.Length == 0 ? "loading"
            : snapshot.Partial ? "partial" : null;

        var days = new WeekDay[7];
        long busyTicks = 0, conflictTicks = 0, outsideTicks = 0;
        for (var i = 0; i < days.Length; i++)
        {
            var clock = clocks[i];
            var coverage = unavailable == null ? CoverageOf(snapshot!, sources, clock, nowUtc) : new Coverage(unavailable);
            var today = clock.Minutes == 0 ? [] :
                events.Where(e => e.StartUtc < clock.End && e.EndUtc > clock.Start).ToArray();
            var busy = Merge(today.Select(clock.Clip));
            var ticks = Duration(busy);
            busyTicks += ticks;
            if (masked)
            {
                days[i] = new(clock.Date, clock.Minutes, coverage.Reason, coverage.FreshUntilUtc,
                    [], clock.Display(busy), [], [], [], [], [], [], Minutes(ticks), 0, 0, 0, 0, 0);
                continue;
            }

            var hours = profile.Days.Contains(i + 1) ? clock.Hours(profile.Start, profile.End) : [];
            var exchange = Merge(today.Where(e => e.Source == CalendarSource.Exchange).Select(clock.Clip));
            var cloud = Merge(today.Where(e => e.Source == CalendarSource.ICloud).Select(clock.Clip));
            var conflicts = Intersect(exchange, cloud);
            var outside = Subtract(busy, hours);
            var conflict = Duration(conflicts);
            var extra = Duration(outside);
            conflictTicks += conflict;
            outsideTicks += extra;
            var free = hours.Count != 0 && coverage.Reason is null or "stale"
                ? Free(clock, events, hours, profile, coverage, nowUtc) : [];
            days[i] = new(clock.Date, clock.Minutes, coverage.Reason, coverage.FreshUntilUtc,
                clock.Display(hours), clock.Display(busy), clock.Display(exchange), clock.Display(cloud),
                clock.Display(conflicts), clock.Display(Dense(today, clock)), clock.Display(outside), free,
                Minutes(ticks), today.Length, Minutes(conflict), Minutes(extra),
                free.Sum(s => s.Minutes), free.Length == 0 ? 0 : free.Max(s => s.Minutes));
        }

        var count = masked ? 0 : events.Count(e => e.StartUtc < end && e.EndUtc > start);
        var summary = new WeekTotals(Minutes(busyTicks), count, Minutes(conflictTicks), Minutes(outsideTicks),
            days.Sum(d => d.FreeMinutes), days.Max(d => d.LongestFreeMinutes),
            days.Count(d => d.Reason is null or "stale"), days.Count(d => d.Reason == "stale"));
        return new(monday, monday.AddDays(6), masked, masked ? 0 : profile.Before,
            masked ? 0 : profile.After, masked ? 0 : profile.Duration, days, summary);
    }

    // Те же пределы и исходные значения, что у профиля «Работа» в time-search.js.
    private static TimeSearchProfile Profile(TimeSearchProfile? p)
    {
        static int Value(int? n, int min, int max, int fallback) =>
            n is { } v && v >= min && v <= max ? v : fallback;
        var days = p?.Days?.Where(d => d is >= 1 and <= 7).Distinct().ToArray();
        var start = Value(p?.Start, 0, 1439, 540);
        var lunch = Value(p?.LunchStart, 0, 1439, 780);
        return new(Value(p?.Duration, 5, 720, 30), Value(p?.Before, 0, 180, 0), Value(p?.After, 0, 180, 0),
            start, Value(p?.End, start + 1, 1440, Math.Max(start + 1, 1080)),
            days is { Length: > 0 } ? days : [1, 2, 3, 4, 5], "earliest",
            p?.Lunch == true, lunch, Value(p?.LunchEnd, lunch + 1, 1440, Math.Max(lunch + 1, 840)), []);
    }

    private readonly record struct Coverage(string? Reason, DateTime? FreshUntilUtc = null,
        DateTime From = default, DateTime To = default);

    private static Coverage CoverageOf(CalendarSnapshot snapshot, CalendarSource[] sources, DayClock day, DateTime now)
    {
        DateTime from = DateTime.MinValue, to = DateTime.MaxValue, expires = DateTime.MaxValue;
        if (day.Minutes == 0) return new("outside");
        foreach (var source in sources)
        {
            var last = snapshot.LastRead.GetValueOrDefault(source);
            var full = snapshot.LastFullRead.GetValueOrDefault(source);
            if (last == null && full == null) return new("loading");
            // Ближняя синхронизация может обновить только полностью покрытый ею день.
            var read = last?.Covers(day.Start, day.End) == true ? last : full;
            if (read == null || !read.Covers(day.Start, day.End)) return new("outside");
            from = Later(from, read.FromUtc);
            to = Earlier(to, read.ToUtc);
            expires = Earlier(expires, read.SuccessUtc > now.AddSeconds(5) ? now : read.SuccessUtc + Freshness);
        }
        return new(expires <= now ? "stale" : null, expires, from, to);
    }

    private static WeekSpan[] Free(DayClock day, CalEvent[] events, List<Range> work,
        TimeSearchProfile p, Coverage coverage, DateTime now)
    {
        var from = Later(now, coverage.From.AddMinutes(p.Before));
        var to = coverage.To.AddMinutes(-p.After);
        if (from >= day.End || to <= day.Start || from >= to) return [];
        var within = Intersect(work, [new(from, to)]);
        if (p.Lunch) within = Subtract(within, day.Hours(p.LunchStart, p.LunchEnd));
        // Новая встреча с запасами [a − до, b + после) не должна задевать
        // события. Поэтому их начала сдвигаем на «после», окончания — на «до».
        var lower = day.Start.AddMinutes(-p.Before);
        var upper = day.End.AddMinutes(p.After);
        var blocked = Merge(events.Where(e => e.EndUtc > lower && e.StartUtc < upper)
            .Select(e => new Range(Later(e.StartUtc, day.Start).AddMinutes(-p.After),
                Earlier(e.EndUtc, day.End).AddMinutes(p.Before))));
        return day.Slots(Subtract(within, blocked));
    }

    private static List<Range> Dense(CalEvent[] today, DayClock clock)
    {
        var result = new List<Range>();
        Range current = default;
        var count = 0;
        foreach (var e in today)
        {
            if (e.AllDay) continue;
            var meeting = clock.Clip(e);
            if (count != 0 && meeting.Start - current.End < ShortBreak)
            {
                current = new(current.Start, Later(current.End, meeting.End));
                count++;
                continue;
            }
            if (count >= 3) result.Add(current);
            current = meeting;
            count = 1;
        }
        if (count >= 3) result.Add(current);
        return result;
    }

    private readonly record struct Range(DateTime Start, DateTime End);
    private static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
    private static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;
    private static long Duration(List<Range> ranges) => ranges.Sum(r => r.End.Ticks - r.Start.Ticks);
    private static int Minutes(long ticks) => (int)((ticks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute);

    // Входные интервалы полуоткрыты и отсортированы по началу. Пересечение
    // и вычитание работают с уже объединёнными списками за один проход.
    private static List<Range> Merge(IEnumerable<Range> ranges)
    {
        var result = new List<Range>();
        foreach (var item in ranges)
        {
            if (item.End <= item.Start) continue;
            if (result.Count == 0 || item.Start > result[^1].End) result.Add(item);
            else result[^1] = new(result[^1].Start, Later(result[^1].End, item.End));
        }
        return result;
    }

    private static List<Range> Intersect(List<Range> left, List<Range> right)
    {
        var result = new List<Range>();
        int i = 0, j = 0;
        while (i < left.Count && j < right.Count)
        {
            var start = Later(left[i].Start, right[j].Start);
            var end = Earlier(left[i].End, right[j].End);
            if (start < end) result.Add(new(start, end));
            if (left[i].End <= right[j].End) i++;
            else j++;
        }
        return result;
    }

    private static List<Range> Subtract(List<Range> ranges, List<Range> removed)
    {
        var result = new List<Range>();
        var i = 0;
        foreach (var range in ranges)
        {
            var cursor = range.Start;
            while (i < removed.Count && removed[i].End <= cursor) i++;
            while (i < removed.Count && removed[i].Start < range.End)
            {
                if (removed[i].Start > cursor) result.Add(new(cursor, removed[i].Start));
                cursor = Later(cursor, removed[i].End);
                if (cursor >= range.End) break;
                i++;
            }
            if (cursor < range.End) result.Add(new(cursor, range.End));
        }
        return result;
    }
}
