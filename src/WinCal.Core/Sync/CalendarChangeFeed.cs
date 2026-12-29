using WinCal.Core.Model;
using WinCal.Core.Settings;

namespace WinCal.Core.Sync;

/// <summary>
/// Методы вызываются последовательно в порядке публикации SyncService.Updated.
/// В фоне работают только сохранения неизменяемых копий.
/// </summary>
public sealed partial class CalendarChangeFeed : IAsyncDisposable
{
    private readonly TimeProvider _clock;
    private readonly CalendarChangesStore _store;
    private readonly Dictionary<(CalendarSource Source, string Id), ChangeBase> _bases = [];
    private readonly Dictionary<CalendarSource, SyncWindow> _processed = [];
    private readonly HashSet<CalendarSource> _verified = [];
    private readonly List<ChangeCard> _cards = [];
    private readonly Dictionary<string, (string? Key, string ExternalId, DateTime? Start)> _live = [];
    private readonly HashSet<CalendarSource> _incomplete = [];
    private readonly List<Confirmed> _writes = [];
    private bool _closed;
    private bool _dirty;
    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    public DateTime? BaselineUtc { get; private set; }
    public DateTime? PreviousSessionUtc { get; }
    public bool StorageWarning => _store.StorageWarning;
    public bool Incomplete => _incomplete.Count != 0;

    /// <summary>Чтение локальной истории выполняется один раз, до первого опроса.</summary>
    public static CalendarChangeFeed Open(Accounts accounts, string? path = null, TimeProvider? clock = null) =>
        new(new CalendarChangesStore(accounts, path), clock ?? TimeProvider.System);

    private CalendarChangeFeed(CalendarChangesStore store, TimeProvider clock)
    {
        _clock = clock;
        _store = store;
        var now = Now;
        if (store.Load(now) is not { } file) return;
        PreviousSessionUtc = file.SessionUtc;
        BaselineUtc = file.BaselineUtc;
        foreach (var calendar in file.Calendars)
            _bases[(calendar.Source, calendar.CalendarId)] = calendar;
        _cards.AddRange(file.Cards);
        Prune(now);
    }

    private sealed record Confirmed(string CalendarId, string ExternalId, DateTime StartUtc, bool Deleted, DateTime AtUtc);

    /// <summary>Только после успешной записи и при точном ID. Тему и сходство времени не используем.</summary>
    public void ConfirmWrite(string calendarId, string externalId, DateTime startUtc, bool deleted = false,
        DateTime? confirmedUtc = null)
    {
        if (_closed || string.IsNullOrEmpty(calendarId) || string.IsNullOrEmpty(externalId)) return;
        if (_writes.Count >= 128) _writes.RemoveAt(0);
        _writes.Add(new(calendarId, externalId, startUtc, deleted, confirmedUtc ?? Now));
    }

    private bool Own(string calendar, string? external, DateTime start, bool deleted, SyncWindow read) =>
        external != null && _writes.RemoveAll(w => w.Deleted == deleted && w.CalendarId == calendar
            && w.ExternalId == external && w.StartUtc == start && w.AtUtc <= read.StartedUtc) > 0;

    public bool Observe(CalendarSnapshot snapshot)
    {
        if (_closed) return false;
        var now = Now;
        var changed = Prune(now);
        _dirty = changed;
        foreach (var failure in snapshot.Failures)
        {
            ForgetRound(failure.Source);
            if (failure.AuthFailed || failure.Problem == ReadProblem.AccessDenied)
                changed |= _verified.Remove(failure.Source);
        }

        foreach (var (source, read) in snapshot.LastRead)
        {
            if (snapshot.Failures.Any(f => f.Source == source) || read.FromUtc >= read.ToUtc
                || _processed.TryGetValue(source, out var previous) && previous.SuccessUtc >= read.SuccessUtc)
                continue;

            var full = snapshot.LastFullRead.GetValueOrDefault(source) == read;
            // Полный опрос обновляет границы сравнения. Ближний каждую минуту
            // обычно не даёт новых данных, и тогда файл вовсе не трогаем.
            _dirty |= full;
            _processed[source] = read;
            _verified.Add(source);
            ObserveSource(snapshot, source, read, full);
            _round[source] = read;
            if (full) _fullRound[source] = read;
            changed = true;
        }
        CheckCrossSource();
        if (_dirty || StorageWarning && changed) Save(now);
        return changed;
    }

    private void ObserveSource(CalendarSnapshot snapshot, CalendarSource source, SyncWindow read, bool full)
    {
        var sourceCalendars = snapshot.Calendars.Where(c => c.Source == source).ToArray();
        var calendars = sourceCalendars.Where(c => c.Id.Length is > 0 and <= 512)
            .GroupBy(c => c.Id).Where(g => g.Count() == 1).Take(CalendarChangesStore.MaxCalendars)
            .ToDictionary(g => g.Key, g => g.Single());
        if (full) _incomplete.Remove(source);
        if (calendars.Count != sourceCalendars.Length) _incomplete.Add(source);
        foreach (var (kind, id) in _bases.Keys.Where(k => k.Source == source).ToArray())
            if (!calendars.TryGetValue(id, out var current) || CalendarAccess.From(current) != _bases[(kind, id)].Access)
                ForgetCalendar(kind, id);

        var events = snapshot.Events.Where(e => e.Source == source && e.StartUtc < read.ToUtc
            && e.EndUtc > read.FromUtc && e.StartUtc < e.EndUtc).ToLookup(e => e.CalendarId);
        var cancellations = snapshot.Cancellations.Where(e => e.Source == source).ToLookup(e => e.CalendarId);
        var previousSlots = new Dictionary<string, BusySlot>();
        var next = new List<TrackedEvent>();
        foreach (var (id, calendar) in calendars)
        {
            _bases.TryGetValue((source, id), out var prior);
            if (prior == null && _bases.Count >= CalendarChangesStore.MaxCalendars)
            {
                _incomplete.Add(source);
                continue;
            }
            int budget = CalendarChangesStore.MaxEvents -
                _bases.Values.Where(c => c != prior).Sum(c => c.Items.Length + c.Ambiguous.Length);
            var fresh = events[id].Take(budget + 1).ToArray();
            if (fresh.Length > budget)
            {
                _incomplete.Add(source);
                ForgetCalendar(source, id);
                continue;
            }
            var current = CompareCalendar(calendar, prior, fresh, cancellations[id], read, full, previousSlots);
            _bases[(source, id)] = current;
            if (current.Items.Length + current.Ambiguous.Length > budget)
            {
                _incomplete.Add(source);
                ForgetCalendar(source, id);
                continue;
            }
            next.AddRange(current.Items.Where(e => !e.Pending &&
                previousSlots.ContainsKey(e.Id) && e.Item.StartUtc < read.ToUtc && e.Item.EndUtc > read.FromUtc));
            // Подтверждение относится лишь к первому успешному чтению нужного окна
            // после команды. Отсутствие после удаления подтверждает полный опрос.
            _writes.RemoveAll(w => w.CalendarId == id && w.AtUtc <= read.StartedUtc
                && (!w.Deleted || full) && w.StartUtc >= read.FromUtc && w.StartUtc < read.ToUtc);
        }
        CheckConflicts(next, e => previousSlots[e.Id], read.SuccessUtc, cross: false);
        if (_bases.Count == 0) BaselineUtc = null;
        else BaselineUtc ??= read.SuccessUtc;
    }

    private ChangeBase CompareCalendar(CalendarInfo calendar, ChangeBase? prior, CalEvent[] events,
        IEnumerable<CalEvent> cancellations, SyncWindow read, bool full, Dictionary<string, BusySlot> previousSlots)
    {
        var old = prior?.Items.ToDictionary(e => e.Id) ?? [];
        _dirty |= prior == null;
        var skipped = prior?.Ambiguous.ToHashSet() ?? [];
        var ambiguous = full ? [] : new HashSet<string>(skipped);
        var cancelled = cancellations.ToLookup(TrackedEvent.Identity);
        var items = new List<TrackedEvent>();
        foreach (var group in events.GroupBy(TrackedEvent.Identity))
        {
            if (group.Key is not { } id) continue;
            old.Remove(id, out var last);
            if (group.Count() != 1 || cancelled.Contains(id))
            {
                _dirty = true;
                if (group.Any(e => e.Private) || cancelled[id].Any(e => e.Private)) Mask(id);
                ambiguous.Add(id);
                _live.Remove(id);
                continue;
            }
            ambiguous.Remove(id);
            var e = group.Single();
            var current = ChangeItem.From(e);
            if (current.Private && last?.Item.Private != true) Mask(id);
            var added = last == null && prior?.Covers(current) == true && !skipped.Contains(id);
            var kind = last?.Item.Compare(current) ?? (added ? ChangeKind.Added : ChangeKind.None);
            if (kind != ChangeKind.None)
            {
                var mine = Own(e.CalendarId, e.ExternalId, e.StartUtc, deleted: false, read);
                Record(id, kind, read.SuccessUtc, current.Private ? last?.Item.Mask() : last?.Item, current, mine);
            }
            _live[id] = (e.Key, e.ExternalId, e.StartUtc);
            if (last != null || added) previousSlots[id] = last?.Slot ?? default;
            var paired = added ? default(BusySlot) : last?.Paired;
            var entry = new TrackedEvent(id, current, e.BlocksTime, paired);
            _dirty |= last != entry;
            items.Add(entry);
        }
        foreach (var last in old.Values)
        {
            var item = last.Item;
            var explicitCancellation = cancelled.Contains(last.Id);
            if (!full && !explicitCancellation)
            {
                if (item.StartUtc < read.ToUtc && item.EndUtc > read.FromUtc)
                {
                    _dirty |= !last.Pending;
                    items.Add(last with { Pending = true });
                    if (_live.TryGetValue(last.Id, out var current)) _live[last.Id] = (null, current.ExternalId, null);
                }
                else items.Add(last);
                continue;
            }
            _dirty = true;
            _live.Remove(last.Id, out var live);
            if (!explicitCancellation && !(prior!.Covers(item) && read.Covers(item.StartUtc, item.EndUtc))) continue;
            if (cancelled[last.Id].Any(e => e.Private))
            {
                Mask(last.Id);
                item = item.Mask();
            }
            var mine = Own(calendar.Id, live.ExternalId, item.StartUtc, deleted: true, read);
            Record(last.Id, explicitCancellation ? ChangeKind.Cancelled : ChangeKind.Missing,
                read.SuccessUtc, item, null, mine);
        }
        return new(calendar.Source, calendar.Id, CalendarAccess.From(calendar), read, full ? read : prior?.Full,
            items.ToArray(), ambiguous.ToArray());
    }

    private void ForgetCalendar(CalendarSource source, string id)
    {
        _dirty = true;
        if (_bases.Remove((source, id), out var calendar))
            foreach (var e in calendar.Items) _live.Remove(e.Id);
        if (_bases.Count == 0) BaselineUtc = null;
        bool Belongs(ChangeItem? item) => item?.Source == source && item.CalendarId == id;
        _cards.RemoveAll(c => Belongs(c.Value.Before) || Belongs(c.Value.After) || Belongs(c.Value.Related));
        _writes.RemoveAll(w => w.CalendarId == id);
    }

    private void Mask(string id)
    {
        for (var i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            var value = card.Value;
            if (card.Identity == id)
                value = value with { Before = value.Before?.Mask(), After = value.After?.Mask() };
            else if (card.OtherIdentity == id)
                value = value with { Related = value.Related?.Mask() };
            else continue;
            _cards[i] = card with { Value = value };
        }
    }

    private void Record(string identity, ChangeKind kind, DateTime detected, ChangeItem? before, ChangeItem? after,
        bool mine, string? other = null, ChangeItem? related = null, int minutes = 0)
    {
        const ChangeKind edits = ChangeKind.Moved | ChangeKind.Duration | ChangeKind.Subject | ChangeKind.Location;
        if ((kind & edits) != 0)
        {
            // Объединяем только соседние правки той же встречи, не перешагивая
            // через удаление и повторное добавление. ID обновляем и для прочитанной.
            var index = _cards.FindLastIndex(c => c.Identity == identity && c.Value.Kind != ChangeKind.Conflict);
            if (index >= 0 && _cards[index].Value is { Before: { } first } previous
                && (previous.Kind & edits) != 0 && detected - previous.DetectedUtc <= TimeSpan.FromHours(1))
            {
                _cards.RemoveAt(index);
                before = first;
                kind = first.Compare(after!);
                if (kind == ChangeKind.None && !previous.Seen) return;
                if (kind == ChangeKind.None)
                {
                    before = previous.After!;
                    kind = before.Compare(after!);
                }
                mine &= previous.Mine;
            }
        }
        var change = new CalendarChange(Guid.NewGuid().ToString("N"), kind, detected,
            before, after, related, minutes, mine, Seen: false);
        _cards.Add(new(identity, other, change));
        if (_cards.Count <= CalendarChangesStore.MaxCards) return;
        _cards.RemoveAt(0);
        BaselineUtc = _cards[0].Value.DetectedUtc;
    }

    private bool Visible(ChangeCard card) =>
        _verified.Contains((card.Value.After ?? card.Value.Before!).Source)
        && (card.Value.Related == null || _verified.Contains(card.Value.Related.Source));

    private ChangeItem? Current(ChangeItem? item, string? identity)
    {
        if (item == null || identity == null) return null;
        var live = _live.GetValueOrDefault(identity);
        return item with { Key = live.Key, CurrentStartUtc = live.Start };
    }

    public IReadOnlyList<CalendarChange> Read(DateTime sinceUtc)
    {
        if (_closed) return [];
        var cutoff = Now - CalendarChangesStore.Retention;
        return _cards.Where(c => c.Value.DetectedUtc >= sinceUtc && c.Value.DetectedUtc >= cutoff && Visible(c))
            .OrderByDescending(c => c.Value.DetectedUtc).Select(c => c.Value with
            {
                After = Current(c.Value.After, c.Identity),
                Related = Current(c.Value.Related, c.OtherIdentity),
            }).ToArray();
    }

    public bool MarkSeen(IEnumerable<string> ids)
    {
        if (_closed) return false;
        var selected = ids.ToHashSet();
        var changed = false;
        for (var i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            if (card.Value.Seen || !selected.Contains(card.Value.Id) || !Visible(card)) continue;
            _cards[i] = card with { Value = card.Value with { Seen = true } };
            changed = true;
        }
        if (changed) Save(Now);
        return changed;
    }

    private bool Prune(DateTime now)
    {
        var cutoff = now - CalendarChangesStore.Retention;
        _writes.RemoveAll(w => w.AtUtc < now.AddMinutes(-20));
        var changed = _cards.RemoveAll(c => c.Value.DetectedUtc < cutoff) > 0;
        foreach (var old in _bases.Values.Where(c => c.Last.SuccessUtc < cutoff).ToArray())
        {
            ForgetCalendar(old.Source, old.CalendarId);
            changed = true;
        }
        if (_bases.Count == 0) BaselineUtc = null;
        if (BaselineUtc < cutoff) BaselineUtc = cutoff;
        return changed;
    }

    private void Save(DateTime now) =>
        _store.Save(new(CalendarChangesStore.Version, now, BaselineUtc, _bases.Values.ToArray(), _cards.ToArray()));

    public Task FlushAsync() => _store.FlushAsync();

    public ValueTask DisposeAsync()
    {
        if (!_closed)
        {
            _closed = true;
            var now = Now;
            Prune(now);
            Save(now);
        }
        return _store.CloseAsync();
    }
}
