using WinCal.Core.Model;
using WinCal.Core.Sync;
using Field = WinCal.Core.Model.CalendarSearchIndex.Field;

namespace WinCal;

internal sealed record SearchRequest(string RequestId, string Query, string Filter, bool IncludeHidden, int Limit);

/// <summary>Фоновая подготовка результатов для окна. Запрос, описание и
/// состав участников не сохраняются и не включаются в ответ.</summary>
internal sealed class MeetingSearch(CalendarSnapshot snapshot, CancellationToken ct)
{
    private readonly CalendarSearchIndex _index = new(snapshot.Calendars, snapshot.Events, ct);

    private static string? Local(DateTime? time) => time?.ToLocalTime().ToString("s");

    private static string[] Fields(Field fields)
    {
        var labels = new List<string>(6);
        if (fields.HasFlag(Field.Subject)) labels.Add("Тема");
        if (fields.HasFlag(Field.Organizer)) labels.Add("Организатор");
        if (fields.HasFlag(Field.Attendees)) labels.Add("Участники");
        if (fields.HasFlag(Field.Location)) labels.Add("Место");
        if (fields.HasFlag(Field.Body)) labels.Add("Описание");
        if (fields.HasFlag(Field.Calendar)) labels.Add("Календарь");
        return [.. labels];
    }

    internal object Find(SearchRequest request, IReadOnlyList<SyncProgress> progress, DateTime nowUtc,
        IReadOnlyList<string> hidden, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Ближняя проверка не расширяет границы полного чтения. Не скрываем
        // неполноту, пока первый результат второго источника ещё в пути.
        var sources = progress.Select(p => p.Source).Concat(snapshot.Calendars.Select(c => c.Source))
            .Concat(snapshot.Failures.Select(f => f.Source)).Concat(snapshot.LastFullRead.Keys)
            .Distinct().Order().ToArray();
        DateTime? from = null, to = null;
        var coverage = sources.Select(source =>
        {
            var window = snapshot.LastFullRead.GetValueOrDefault(source);
            if (window != null && window.FromUtc >= window.ToUtc) window = null;
            if (window != null)
            {
                if (from == null || window.FromUtc > from) from = window.FromUtc;
                if (to == null || window.ToUtc < to) to = window.ToUtc;
            }
            var status = progress.FirstOrDefault(p => p.Source == source);
            return new
            {
                source = source.DisplayName(),
                fromLocal = Local(window?.FromUtc), toLocal = Local(window?.ToUtc),
                partial = window == null || status == null || status.PausedUntilUtc > nowUtc ||
                          snapshot.Failures.Any(f => f.Source == source)
            };
        }).ToArray();
        if (from >= to) from = to = null;
        var partial = from == null || coverage.Any(s => s.partial);

        object Fail(string message) => new
        {
            request.RequestId, ok = false, message, total = 0, partial,
            fromLocal = Local(from), toLocal = Local(to), coverage, items = Array.Empty<object>()
        };
        if (!Guid.TryParseExact(request.RequestId, "D", out _) || request.Limit <= 0 ||
            request.Filter is not ("all" or "upcoming" or "past") || request.Query == null)
            return Fail("Проверь параметры поиска.");
        if (request.Query.Length > CalendarSearchIndex.MaxQueryLength)
            return Fail($"Введи не более {CalendarSearchIndex.MaxQueryLength} символов.");

        var hiddenIds = hidden.ToHashSet(StringComparer.Ordinal);
        var page = _index.Find(request.Query, request.Filter, nowUtc,
            request.IncludeHidden ? null : hiddenIds, request.Limit, ct);
        var items = page.Items.Select(hit =>
        {
            ct.ThrowIfCancellationRequested();
            return new
            {
                hit.Id, hit.CalendarId, hit.Subject, startLocal = Local(hit.StartUtc),
                endLocal = Local(hit.EndUtc), hit.AllDay, hit.Organizer,
                matchedFields = Fields(hit.MatchedFields), hidden = hiddenIds.Contains(hit.CalendarId)
            };
        }).ToArray();
        return new
        {
            request.RequestId, ok = true, page.Total, partial,
            fromLocal = Local(from), toLocal = Local(to), coverage, items,
            message = string.IsNullOrWhiteSpace(request.Query) ? "Введи тему, имя, место или другой текст." : null
        };
    }
}
