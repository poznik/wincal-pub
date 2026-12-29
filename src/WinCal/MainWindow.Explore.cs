using System.Globalization;
using System.Text.Json;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal;

public partial class MainWindow
{
    // Окно владеет запросами, фоновые задачи читают только захваченные
    // неизменяемые снимки. Поиск и обзор могут быть открыты одновременно.
    private sealed record PendingView(string Id, CancellationTokenSource Stop);
    private PendingView? _search, _week;
    private MeetingSearch? _index;
    private CalendarSnapshot? _indexedSnapshot;

    private void ClearSearchIndex()
    {
        _index = null;
        _indexedSnapshot = null;
    }

    private void ResetExploration()
    {
        _search?.Stop.Cancel();
        _week?.Stop.Cancel();
        _search = _week = null;
        ClearSearchIndex();
    }

    private void Explore(Bridge.Incoming message)
    {
        var payload = message.Payload;
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("requestId", out var id) ||
            id.ValueKind != JsonValueKind.String || id.GetString() is not { } key ||
            !Guid.TryParseExact(key, "D", out _)) return;
        var search = message.Type is "searchMeetings" or "cancelSearch";
        ref var current = ref (search ? ref _search : ref _week);
        if (message.Type is "cancelSearch" or "cancelWeek")
        {
            if (current?.Id == key) current.Stop.Cancel();
            return;
        }
        if (search && _privacy.Active) return;

        SearchRequest? query = null;
        DateOnly day = default;
        if (search)
        {
            try { query = payload.Deserialize<SearchRequest>(Bridge.Json); }
            catch (JsonException) { return; }
            if (query == null || query.RequestId != key) return;
        }
        else if (!payload.TryGetProperty("date", out var date) || date.ValueKind != JsonValueKind.String ||
                 !DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                     DateTimeStyles.None, out day) || day.Year is < 2 or > 9998) return;

        current?.Stop.Cancel();
        current = new(key, new CancellationTokenSource());
        _ = ExploreAsync(current, query, day);
    }

    private async Task ExploreAsync(PendingView job, SearchRequest? query, DateOnly day)
    {
        var sync = _sync;
        var snapshot = sync?.Latest;
        var privacy = _privacy.Mode;
        var masked = _privacy.Active;
        var ct = job.Stop.Token;
        var reply = query == null ? "weekReport" : "searchResults";
        bool Current() => !ct.IsCancellationRequested && _webReady && _sync == sync &&
            ReferenceEquals(snapshot, sync?.Latest) && privacy == _privacy.Mode;

        try
        {
            var progress = sync?.Progress ?? [];
            var now = DateTime.UtcNow;
            if (query == null)
            {
                var work = _settings.TimeSearch?.Profiles?.Work;
                var week = await Task.Run(() =>
                    CompactWeek.Describe(day, snapshot, progress, work, now, masked: masked), ct);
                if (Current()) Post(reply, WeekResponse(job.Id, week));
                return;
            }
            if (snapshot == null)
            {
                if (Current()) Post(reply, new { requestId = job.Id, ok = false, partial = true,
                    message = "Календари ещё загружаются. Поиск обновится автоматически." });
                return;
            }
            var hidden = _settings.Hidden ?? [];
            var index = ReferenceEquals(snapshot, _indexedSnapshot) ? _index : null;
            var results = await Task.Run(() =>
            {
                index ??= new MeetingSearch(snapshot, ct);
                return index.Find(query, progress, now, hidden, ct);
            }, ct);
            if (!Current()) return;
            _indexedSnapshot = snapshot;
            _index = index;
            Post(reply, results);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log.Warn($"Ошибка подготовки {reply} ({error.GetType().Name})");
            if (Current()) Post(reply, new { requestId = job.Id, ok = false,
                message = "Не удалось обработать данные календарей. Повтори попытку." });
        }
        finally
        {
            if (ReferenceEquals(_week, job)) _week = null;
            if (ReferenceEquals(_search, job)) _search = null;
            job.Stop.Dispose();
        }
    }

    internal static object WeekResponse(string requestId, WeekReport week) => new
    {
        requestId, ok = true, week.From, week.To, week.Masked, week.Before, week.After,
        week.Duration, week.Days, week.Summary
    };
}
