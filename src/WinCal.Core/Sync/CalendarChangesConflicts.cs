using WinCal.Core.Model;

namespace WinCal.Core.Sync;

public sealed partial class CalendarChangeFeed
{
    // У источников независимые часы опроса. Для сравнения между ними нужен
    // следующий успешный ответ каждого, включая первый опрос после запуска.
    private readonly Dictionary<CalendarSource, SyncWindow> _round = [];
    private readonly Dictionary<CalendarSource, SyncWindow> _fullRound = [];

    private void ForgetRound(CalendarSource source)
    {
        _round.Remove(source);
        _fullRound.Remove(source);
    }

    private void CheckCrossSource()
    {
        var windows = _fullRound.Count == 2 ? _fullRound : _round;
        if (windows.Count < 2) return;
        var from = windows.Values.Max(r => r.FromUtc);
        var to = windows.Values.Min(r => r.ToUtc);
        var detected = windows.Values.Max(r => r.SuccessUtc);
        var distance = detected - windows.Values.Min(r => r.SuccessUtc);
        var limit = windows == _fullRound ? TimeSpan.FromMinutes(20) : TimeSpan.FromMinutes(3);
        if (from >= to || distance > limit)
        {
            windows.Remove(windows.MinBy(p => p.Value.SuccessUtc).Key);
            return;
        }
        windows.Clear();
        _round.Clear();
        var items = new List<TrackedEvent>();
        foreach (var calendar in _bases.Values.ToArray())
        {
            TrackedEvent[]? updated = null;
            for (var i = 0; i < calendar.Items.Length; i++)
            {
                var e = calendar.Items[i];
                if (e.Pending || e.Item.StartUtc < from || e.Item.EndUtc > to) continue;
                if (e.Paired.HasValue) items.Add(e);
                if (e.Paired == e.Slot) continue;
                updated ??= (TrackedEvent[])calendar.Items.Clone();
                updated[i] = e with { Paired = e.Slot };
            }
            if (updated != null)
            {
                _dirty = true;
                _bases[(calendar.Source, calendar.CalendarId)] = calendar with { Items = updated };
            }
        }
        CheckConflicts(items, e => e.Paired!.Value, detected, cross: true);
    }

    private void CheckConflicts(List<TrackedEvent> items, Func<TrackedEvent, BusySlot> previous,
        DateTime detected, bool cross)
    {
        // Если менялись только темы и места, обход пар не нужен. При больших
        // календарях перебираем только реально пересекающиеся отрезки.
        if (!items.Any(e => e.Busy && previous(e) != e.Slot)) return;
        var sorted = items.Where(e => e.Busy).OrderBy(e => e.Item.StartUtc).ToArray();
        var count = 0;
        for (var i = 0; i < sorted.Length; i++)
        {
            var a = sorted[i];
            for (var j = i + 1; j < sorted.Length && sorted[j].Item.StartUtc < a.Item.EndUtc; j++)
            {
                var b = sorted[j];
                if (cross != (a.Item.Source != b.Item.Source) || previous(a).Overlaps(previous(b))) continue;
                var end = a.Item.EndUtc < b.Item.EndUtc ? a.Item.EndUtc : b.Item.EndUtc;
                int minutes = (int)Math.Min(int.MaxValue, Math.Ceiling((end - b.Item.StartUtc).TotalMinutes));
                Record(a.Id, ChangeKind.Conflict, detected, null, a.Item, false, b.Id, b.Item, minutes);
                if (++count >= CalendarChangesStore.MaxCards) return;
            }
        }
    }
}
