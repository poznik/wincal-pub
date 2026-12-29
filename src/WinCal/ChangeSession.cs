using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal;

internal sealed record ReadChanges(string Session, string[] Ids);

internal sealed record ChangeDisplayItem(string CalendarId, string Subject, string StartLocal, string EndLocal,
    bool AllDay, string? Location, bool Private, string? Id, string? CurrentStartLocal)
{
    internal static ChangeDisplayItem? Map(ChangeItem? item) => item == null ? null :
        new(item.CalendarId, item.Private ? "Занято" : item.Subject, item.StartUtc.ToLocalTime().ToString("s"),
            item.EndUtc.ToLocalTime().ToString("s"), item.AllDay, item.Private ? null : item.Location,
            item.Private, item.Private ? null : item.Key,
            item.Private ? null : item.CurrentStartUtc?.ToLocalTime().ToString("s"));
}

internal sealed record ChangeDisplay(string Id, string[] Kinds, DateTime DetectedUtc, ChangeDisplayItem? Before,
    ChangeDisplayItem? After, ChangeDisplayItem? Related, int OverlapMinutes, bool Mine, bool Seen)
{
    private static readonly ChangeKind[] KindsToShow = Enum.GetValues<ChangeKind>().Except([ChangeKind.None]).ToArray();

    internal static ChangeDisplay Map(CalendarChange entry) => new(entry.Id,
        KindsToShow.Where(kind => (entry.Kind & kind) != 0).Select(kind => kind.ToString().ToLowerInvariant()).ToArray(),
        entry.DetectedUtc, ChangeDisplayItem.Map(entry.Before), ChangeDisplayItem.Map(entry.After),
        ChangeDisplayItem.Map(entry.Related), entry.OverlapMinutes, entry.Mine, entry.Seen);
}

internal sealed record ChangeView(string Session, DateTime? BaselineUtc, DateTime? AwayUtc, bool Partial,
    bool StorageWarning, bool Unavailable, ChangeDisplay[] Entries);

// Операции ставит в очередь только диспетчер окна. Сравнение снимков, открытие
// защищённого файла и ожидание записи не удерживают ни окно, ни блокировку SyncService.
internal sealed class ChangeSession
{
    private readonly string _session = Guid.NewGuid().ToString("D");
    private readonly Action<ChangeView> _publish;
    private readonly int _sourceCount;
    private CalendarChangeFeed? _history;
    private bool _partial;
    private Task _tail;

    public ChangeSession(Accounts accounts, int sourceCount, Task previous, Action<ChangeView> publish,
        string? path = null)
    {
        _sourceCount = sourceCount;
        _publish = publish;
        _tail = previous;
        Enqueue(() => _history = CalendarChangeFeed.Open(accounts, path));
    }

    private void Enqueue(Action action)
    {
        _tail = _tail.ContinueWith(_ =>
        {
            try { action(); }
            catch (Exception error)
            {
                Log.Warn($"Не удалось обновить историю календаря ({error.GetType().Name})");
                _publish(new(_session, null, null, false, false, true, []));
            }
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Publish()
    {
        if (_history == null) return;
        var rows = _history.Read(DateTime.MinValue).Select(ChangeDisplay.Map).ToArray();
        _publish(new(_session, _history.BaselineUtc, _history.PreviousSessionUtc,
            _partial || _history.Incomplete, _history.StorageWarning, false, rows));
    }

    public void Observe(CalendarSnapshot snapshot) => Enqueue(() =>
    {
        if (_history == null) return;
        _partial = snapshot.Partial || snapshot.LastRead.Count < _sourceCount;
        _history.Observe(snapshot);
        Publish();
    });

    public void Reformat() => Enqueue(Publish);

    public void MarkSeen(ReadChanges seen)
    {
        if (seen.Session != _session || seen.Ids is not { Length: > 0 and <= 500 }) return;
        Enqueue(() =>
        {
            _history?.MarkSeen(seen.Ids);
            Publish();
        });
    }

    public void ConfirmWrite(string type, WriteResult result, CalEvent? original, bool transfer)
    {
        if (type is not ("createEvent" or "updateEvent" or "copyEvent" or "moveEvent" or "deleteEvent")) return;
        var at = DateTime.UtcNow;
        Enqueue(() =>
        {
            if (result.CalendarId is { } calendar && result.ExternalId is { Length: > 0 } id &&
                result.Start is { } start)
                _history?.ConfirmWrite(calendar, id, start, confirmedUtc: at);
            if ((type == "deleteEvent" || transfer && type != "copyEvent") && original != null)
                _history?.ConfirmWrite(original.CalendarId, original.ExternalId, original.StartUtc, deleted: true, confirmedUtc: at);
        });
    }

    public Task CloseAsync() => _tail = _tail.ContinueWith(async _ =>
    {
        if (_history != null) await _history.DisposeAsync().ConfigureAwait(false);
    }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
}
