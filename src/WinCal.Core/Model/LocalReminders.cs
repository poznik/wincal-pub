using System.Text.Json;
using WinCal.Core.Diagnostics;

namespace WinCal.Core.Model;

/// <summary>Личные напоминания WinCal. Ключ включает конкретное вхождение и его начало.</summary>
public sealed class LocalReminders
{
    public sealed record Request(string Key, DateTime DueUtc, bool AtStart);
    private readonly string _path;
    private List<Request> _items = [];

    public LocalReminders(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
                _items = JsonSerializer.Deserialize<List<Request>>(File.ReadAllText(path))?
                    .Where(r => r is not null && !string.IsNullOrEmpty(r.Key)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Warn("Не удалось прочитать локальные напоминания");
        }
    }

    public IEnumerable<string> Starts => _items.Where(r => r.AtStart).Select(r => r.Key);

    public bool Set(CalEvent e, DateTime now, bool atStart, bool enabled = true)
    {
        var due = atStart ? e.StartUtc : now.AddMinutes(5);
        if (enabled && (e.AllDay || e.MyResponse == ResponseKind.Declined || due <= now || due >= e.EndUtc))
            return false;

        var key = e.Key;
        var updated = _items.Where(r => r.Key != key || r.AtStart != atStart).ToList();
        if (enabled) updated.Add(new Request(key, due, atStart));
        return Store(updated);
    }

    // Ждём снимка именно с этой встречей. После переноса, удаления или отказа
    // старое напоминание не должно сработать даже после перезапуска.
    public IReadOnlyList<(CalEvent Event, Request Reminder)> TakeDue(
        IReadOnlyList<CalEvent> events, DateTime now, TimeSpan freshness,
        Func<CalEvent, Request, bool>? deliver = null)
    {
        if (!_items.Any(r => r.DueUtc <= now)) return [];
        var due = new List<(CalEvent, Request)>();
        var keep = new List<Request>();
        foreach (var r in _items)
        {
            if (r.DueUtc > now) { keep.Add(r); continue; }
            if (now - r.DueUtc > freshness) continue;
            var e = events.FirstOrDefault(x => x.Key == r.Key);
            if (e is null) { keep.Add(r); continue; }
            if (!e.AllDay && e.MyResponse != ResponseKind.Declined && e.EndUtc > now)
            {
                if (deliver != null && !deliver(e, r)) keep.Add(r);
                else due.Add((e, r));
            }
        }
        if (keep.Count != _items.Count && !Store(keep)) _items = keep;
        return due;
    }

    private bool Store(List<Request> updated)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(updated));
            File.Move(_path + ".tmp", _path, overwrite: true);
            _items = updated;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Не удалось записать локальные напоминания");
            return false;
        }
    }
}
