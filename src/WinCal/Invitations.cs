using System.Globalization;
using System.Net.Mail;
using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal;

/// <summary>Один индекс на снимок. Входящие и подтверждение ответа
/// одинаково учитывают дальние даты и занятость скрытых календарей.</summary>
internal sealed class InvitationIndex
{
    private readonly CalendarSnapshot _snapshot;
    private readonly CalendarSource[] _sources;
    private readonly DateTime[] _ends;
    private readonly bool _partial;
    private readonly record struct Series(string CalendarId, string Uid, string? Organizer);
    private readonly Dictionary<Series, List<CalEvent>> _series = [];

    public InvitationIndex(CalendarSnapshot snapshot, IReadOnlyList<SyncProgress>? progress, DateTime now)
    {
        _snapshot = snapshot;
        _sources = snapshot.Calendars.Select(c => c.Source)
            .Concat(progress?.Select(p => p.Source) ?? []).Distinct().ToArray();
        _partial = snapshot.Partial || _sources.Length == 0 || progress?.Any(p => p.PausedUntilUtc > now) == true;

        // Снимок отсортирован по началу. Максимум окончаний до позиции i
        // позволяет пропустить прошлые встречи, не потеряв многодневные.
        _ends = new DateTime[snapshot.Events.Count];
        var latest = DateTime.MinValue;
        for (var i = 0; i < snapshot.Events.Count; i++)
        {
            var e = snapshot.Events[i];
            if (e.BlocksTime && e.EndUtc > latest) latest = e.EndUtc;
            _ends[i] = latest;
            if (Group(e) is not { } key) continue;
            if (!_series.TryGetValue(key, out var dates)) _series[key] = dates = [];
            dates.Add(e);
        }

        // Два вхождения в одном исходном слоте не позволяют надёжно
        // отнести встречи к одному ряду, даже при совпадении UID.
        foreach (var (key, dates) in _series)
            if (dates.Count > 1 && dates.DistinctBy(e => e.OriginalStartUtc ?? e.StartUtc).Count() != dates.Count)
                _series.Remove(key);
    }

    private static Series? Group(CalEvent e) =>
        e.Source == CalendarSource.Exchange && e.Recurring && !string.IsNullOrWhiteSpace(e.SeriesUid)
            ? new(e.CalendarId, e.SeriesUid, e.OrganizerEmail?.ToUpperInvariant()) : null;

    internal IReadOnlyList<CalEvent>? Dates(CalEvent e) =>
        Group(e) is { } key ? _series.GetValueOrDefault(key) : null;

    internal static bool CanRespond(CalEvent e, CalendarInfo? calendar) =>
        e.CanRespond && calendar is { Source: CalendarSource.Exchange, CanEdit: true }
        && !string.IsNullOrEmpty(e.Revision) && !string.IsNullOrEmpty(e.ExternalId);

    private bool Incomplete(CalEvent e)
    {
        if (_partial) return true;
        foreach (var source in _sources)
            if (_snapshot.LastRead.GetValueOrDefault(source)?.Covers(e.StartUtc, e.EndUtc) != true &&
                _snapshot.LastFullRead.GetValueOrDefault(source)?.Covers(e.StartUtc, e.EndUtc) != true)
                return true;
        return false;
    }

    internal sealed record Conflicts(int ConflictMinutes, bool FullConflict, int WorkConflicts,
        int PersonalConflicts, bool Incomplete, Dictionary<string, string> First)
    {
        internal int ConflictCount => WorkConflicts + PersonalConflicts;
    }

    internal Conflicts Intersections(CalEvent e, Action<CalEvent>? onConflict = null)
    {
        int left = 0, right = _ends.Length;
        while (left < right)
        {
            var middle = left + (right - left) / 2;
            if (_ends[middle] <= e.StartUtc) left = middle + 1;
            else right = middle;
        }
        var events = _snapshot.Events;
        var first = new Dictionary<string, string>();
        int work = 0, personal = 0;
        var covered = TimeSpan.Zero;
        var until = e.StartUtc;
        for (var i = left; i < events.Count && events[i].StartUtc < e.EndUtc; i++)
        {
            var other = events[i];
            if (!e.ConflictsWith(other) || other.EndUtc <= other.StartUtc || e.EndUtc <= e.StartUtc) continue;
            onConflict?.Invoke(other);
            if (other.Source == CalendarSource.Exchange) work++;
            else personal++;
            first.TryAdd(other.CalendarId, other.Subject);

            // Отсортированные начала позволяют складывать только ещё
            // не учтённую часть пересечения. Округление после объединения.
            var start = other.StartUtc > until ? other.StartUtc : until;
            var end = other.EndUtc < e.EndUtc ? other.EndUtc : e.EndUtc;
            if (end <= start) continue;
            covered += end - start;
            until = end;
        }
        return new((int)Math.Min(int.MaxValue, Math.Ceiling(covered.TotalMinutes)),
            covered > TimeSpan.Zero && covered == e.EndUtc - e.StartUtc, work, personal, Incomplete(e), first);
    }
}

internal sealed record InvitationAlternative(string StartLocal, string EndLocal, string Zone);

/// <summary>Подтверждение относится к одному выбору, всем затрагиваемым
/// вхождениям в окне и точному набору пересечений в момент просмотра.</summary>
internal sealed class InvitationConfirmation
{
    private sealed record Stamp(string Key, string? Revision, DateTime EndUtc, string Subject,
        string? SeriesUid, DateTime? OriginalStartUtc, string? Organizer, string? Email,
        ResponseKind Response, bool Recurring, bool AllDay, bool Free)
    {
        public static Stamp Of(CalEvent e) => new(e.Key, e.Revision, e.EndUtc, e.Subject,
            e.SeriesUid, e.OriginalStartUtc, e.OrganizerName, e.OrganizerEmail, e.MyResponse,
            e.Recurring, e.AllDay, e.Free);
    }

    private sealed record DateImpact(string StartLocal, string EndLocal, int ConflictCount,
        int ConflictMinutes, bool FullConflict, int WorkConflicts, int PersonalConflicts, bool Incomplete);

    private sealed record Impact(CalEvent Target, DateImpact[] Dates, bool Incomplete, Stamp[] Meetings, Stamp[] Conflicts);

    private readonly CalendarCommand _choice;
    private readonly DateTime _createdUtc;
    private readonly Stamp[] _meetings;
    private readonly Stamp[] _conflicts;
    private readonly DateImpact[] _dates;
    private readonly bool _canNotify;
    private int _consumed;
    internal string RequestId => _choice.RequestId!;
    internal string? PreviewToken { get; }
    internal object Details { get; }

    private static string Local(DateTime utc) => utc.ToLocalTime().ToString("s");

    internal static InvitationConfirmation Prepare(CalendarCommand cmd, CalendarSnapshot snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now)
    {
        if (!Guid.TryParseExact(cmd.RequestId, "D", out _) || cmd.WholeSeries == null || cmd.Notify ||
            cmd.Response is not (null or "accepted" or "tentative" or "declined"))
            throw new InvalidOperationException("Проверь выбранный ответ и область действия.");
        var impact = Evaluate(cmd, snapshot, progress, now);
        return new(cmd, impact, snapshot, progress, now);
    }

    private static Impact Evaluate(CalendarCommand cmd, CalendarSnapshot snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now)
    {
        var target = CalendarCommands.Resolve(snapshot, cmd);
        var calendar = CalendarCommands.Calendar(snapshot, target.CalendarId);
        if (!InvitationIndex.CanRespond(target, calendar) || cmd.WholeSeries == true && !target.Recurring)
            throw new InvalidOperationException("Ответить на приглашение нельзя.");

        var index = new InvitationIndex(snapshot, progress, now);
        var series = cmd.WholeSeries == true ? index.Dates(target) : null;
        IReadOnlyList<CalEvent> items = series ?? [target];
        var unknownSeries = cmd.WholeSeries == true && series == null;
        var conflicts = new HashSet<Stamp>();
        var dates = items.OrderBy(e => e.StartUtc).ThenBy(e => e.Key, StringComparer.Ordinal).Select(e =>
        {
            var info = index.Intersections(e, other => conflicts.Add(Stamp.Of(other)));
            return new DateImpact(Local(e.StartUtc), Local(e.EndUtc), info.ConflictCount,
                info.ConflictMinutes, info.FullConflict, info.WorkConflicts, info.PersonalConflicts,
                info.Incomplete || unknownSeries);
        }).ToArray();
        return new(target, dates, dates.Any(d => d.Incomplete),
            items.Select(Stamp.Of).OrderBy(s => s.Key, StringComparer.Ordinal).ToArray(),
            conflicts.OrderBy(s => s.Key, StringComparer.Ordinal).ToArray());
    }

    private InvitationConfirmation(CalendarCommand cmd, Impact impact, CalendarSnapshot snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now)
    {
        _choice = cmd;
        _createdUtc = now;
        _meetings = impact.Meetings;
        _conflicts = impact.Conflicts;
        _dates = impact.Dates;
        var e = impact.Target;
        _canNotify = MailAddress.TryCreate(e.OrganizerEmail, out var address) &&
            address.Address == e.OrganizerEmail && !e.OrganizerEmail.Any(char.IsControl);
        var dates = impact.Dates;
        if (cmd.Response != null) PreviewToken = Guid.NewGuid().ToString("D");
        var options = cmd.WholeSeries == true ? new Options([], null) : Alternatives(e, snapshot, progress, now);

        Details = new
        {
            RequestId, ok = true, cmd.Id, cmd.Revision, cmd.WholeSeries, cmd.Response,
            PreviewToken, expiresUtc = PreviewToken == null ? (DateTime?)null : now.AddMinutes(5),
            e.Subject, organizer = e.OrganizerName, organizerEmail = _canNotify ? e.OrganizerEmail : null,
            canNotify = _canNotify, e.Recurring, e.AllDay, startLocal = Local(e.StartUtc), endLocal = Local(e.EndUtc),
            count = dates.Length, conflictedDates = dates.Count(d => d.ConflictCount > 0),
            conflictCount = dates.Sum(d => d.ConflictCount),
            conflictMinutes = dates.Sum(d => (long)d.ConflictMinutes), fullConflict = dates.All(d => d.FullConflict),
            workConflicts = dates.Sum(d => d.WorkConflicts), personalConflicts = dates.Sum(d => d.PersonalConflicts),
            incomplete = impact.Incomplete, dates, alternatives = options.Items,
            alternativeReason = options.Reason, options.FreshUntilUtc
        };
    }

    internal bool Matches(CalendarCommand cmd, DateTime now) =>
        _consumed == 0 && now >= _createdUtc && now < _createdUtc.AddMinutes(5) &&
        PreviewToken != null && PreviewToken == cmd.PreviewToken &&
        _choice.Id == cmd.Id && _choice.Revision == cmd.Revision &&
        _choice.Response == cmd.Response && _choice.WholeSeries == cmd.WholeSeries &&
        (!cmd.Notify || _canNotify);

    internal void Authorize(CalendarCommand cmd, CalendarSnapshot snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now)
    {
        if (!Matches(cmd, now) || Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new InvalidOperationException("Подтверждение устарело. Открой приглашение заново.");
        var latest = Evaluate(cmd, snapshot, progress, now);
        if (!_dates.SequenceEqual(latest.Dates) || !_meetings.SequenceEqual(latest.Meetings) ||
            !_conflicts.SequenceEqual(latest.Conflicts))
            throw new InvalidOperationException("Приглашение или пересечения изменились. Проверь даты и подтверди ответ заново.");
    }

    private sealed record Options(InvitationAlternative[] Items, string? Reason, DateTime? FreshUntilUtc = null);

    private static Options Alternatives(CalEvent target, CalendarSnapshot snapshot,
        IReadOnlyList<SyncProgress> progress, DateTime now)
    {
        var day = target.StartUtc.ToLocalTime().Date;
        var length = target.EndUtc - target.StartUtc;
        if (target.AllDay || length <= TimeSpan.Zero || length > TimeSpan.FromHours(9))
            return new([], "Для такой длительности нет вариантов в пределах рабочего дня.");
        if (day < now.ToLocalTime().Date) return new([], "Дата уже прошла.");
        var date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var availability = Availability.Describe(new(Guid.NewGuid().ToString("D"), date, date),
            snapshot, progress, now, target.Key);
        if (!availability.Ok || snapshot.Calendars.Any(c => !progress.Any(p => p.Source == c.Source)))
            return new([], "Обнови календари, чтобы проверить свободное время.");

        var possible = new List<DateTime>();
        var until = day.AddHours(18);
        for (var local = day.AddHours(9); local + length <= until; local = local.AddMinutes(15))
        {
            if (TimeZoneInfo.Local.IsInvalidTime(local) || TimeZoneInfo.Local.IsAmbiguousTime(local)) continue;
            var start = local.ToUniversalTime();
            var end = start + length;
            if (start < now || start == target.StartUtc || end.ToLocalTime() != local + length ||
                availability.Intervals!.Any(b => b.StartUtc < end && b.EndUtc > start)) continue;
            possible.Add(start);
        }

        var chosen = new List<DateTime>();
        foreach (var start in possible.OrderBy(t => (t - target.StartUtc).Duration()).ThenByDescending(t => t))
        {
            if (chosen.Any(t => t < start + length && start < t + length)) continue;
            chosen.Add(start);
            if (chosen.Count == 3) break;
        }
        var items = chosen.Order().Select(start => new InvitationAlternative(Local(start), Local(start + length),
            start.ToLocalTime().ToString("'UTC'zzz", CultureInfo.InvariantCulture))).ToArray();
        return new(items, items.Length == 0 ? "Свободных вариантов в этот день нет." : null, availability.FreshUntilUtc);
    }
}
