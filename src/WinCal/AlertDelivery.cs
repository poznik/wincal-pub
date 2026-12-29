namespace WinCal;

/// <summary>Общая квитанция для серверного и локального напоминаний об одной дате.</summary>
internal sealed class AlertDelivery(List<string> shown)
{
    private readonly HashSet<string> _seen = [.. shown];
    private readonly Dictionary<string, (DateTime Last, int Attempts)> _failed = [];

    public void Expire(DateTime now, TimeSpan freshness)
    {
        if (_failed.Count == 0) return;
        foreach (var key in _failed.Where(pair => now - pair.Value.Last > freshness).Select(p => p.Key).ToList())
            _failed.Remove(key);
    }

    public bool TryShow(string key, DateTime now, Func<bool> show, Action save)
    {
        if (_seen.Contains(key)) return true;
        if (_failed.TryGetValue(key, out var failed) &&
            (failed.Attempts >= 3 || now - failed.Last < TimeSpan.FromSeconds(10))) return false;
        if (!show())
        {
            _failed[key] = (now, failed.Attempts + 1);
            return false;
        }
        _failed.Remove(key);
        _seen.Add(key);
        shown.Add(key);
        if (shown.Count > 1000)
        {
            shown.RemoveRange(0, shown.Count - 500);
            _seen.Clear();
            _seen.UnionWith(shown);
        }
        save();
        return true;
    }
}
