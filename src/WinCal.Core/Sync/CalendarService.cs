using System.Collections.Immutable;
using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Sync;

/// <summary>Что вернул опрос источников.</summary>
public sealed record CalendarSnapshot(
    IReadOnlyList<CalendarInfo> Calendars,
    IReadOnlyList<CalEvent> Events,
    DateTime TakenUtc,
    IReadOnlyList<SourceFailure> Failures)
{
    /// <summary>Хотя бы один источник не отдал данные.</summary>
    public bool Partial => Failures.Count > 0;

    /// <summary>Время успешного чтения каждого источника. При сбое оно не сдвигается.</summary>
    public ImmutableDictionary<CalendarSource, DateTime> LastSuccessUtc { get; init; }
        = ImmutableDictionary<CalendarSource, DateTime>.Empty;
}

public sealed record SourceFailure(CalendarSource Source, string Message, bool AuthFailed);

public static class SnapshotMerge
{
    /// <summary>
    /// Вложить свежий опрос в прежний снимок.
    ///
    /// Узкий опрос (<paramref name="full"/> = false) заменяет события только
    /// внутри своего окна, остальные остаются от прошлого полного — так частый
    /// опрос трогает ближайшие дни, а не все три месяца. Полный заменяет всё.
    ///
    /// Источник, который не ответил, в любом режиме остаётся таким, каким был:
    /// его календари и события берутся из прежнего снимка. Иначе один ответ
    /// 503 от iCloud стирал все личные календари до следующего удачного
    /// опроса, а после полного — на четверть часа, и выглядело это как
    /// «календари пропали, помогает только перезапуск».
    ///
    /// <paramref name="untouched"/> — источники, которых свежий срез не
    /// касается: опрос отдаёт каждый источник, как только тот ответил, и
    /// остальные в этот момент ещё в пути. Их календари, события и отказы
    /// переходят из прежнего снимка как есть.
    /// </summary>
    public static CalendarSnapshot Apply(
        CalendarSnapshot previous, CalendarSnapshot fresh, DateTime fromUtc, DateTime toUtc,
        bool full = false, IReadOnlySet<CalendarSource>? untouched = null)
    {
        untouched ??= new HashSet<CalendarSource>();
        var kept = fresh.Failures.Select(f => f.Source).Concat(untouched).ToHashSet();

        var keptEvents = previous.Events.Where(e =>
            kept.Contains(e.Source)
            || (!full && (e.EndUtc <= fromUtc || e.StartUtc >= toUtc)));
        var events = keptEvents.Concat(fresh.Events).OrderBy(e => e.StartUtc).ToList();

        // Порядок источников сохраняем: от него зависит порядок в списке календарей
        var calendars = fresh.Calendars
            .Concat(previous.Calendars.Where(c => kept.Contains(c.Source)))
            .OrderBy(c => c.Source)
            .ToList();

        var failures = previous.Failures
            .Where(f => untouched.Contains(f.Source))
            .Concat(fresh.Failures)
            .OrderBy(f => f.Source)
            .ToList();

        return previous with
        {
            Calendars = calendars,
            Events = events,
            TakenUtc = fresh.TakenUtc,
            Failures = failures,
            LastSuccessUtc = previous.LastSuccessUtc.SetItems(fresh.LastSuccessUtc),
        };
    }
}

/// <summary>Ответ одного источника внутри опроса.</summary>
public sealed record SourceResult(CalendarSource Source, CalendarSnapshot Snapshot);

/// <summary>
/// Сводит Exchange и iCloud в один набор. Отказ одного источника не отменяет
/// данные другого: рабочие встречи должны быть видны, даже когда iCloud
/// недоступен, и наоборот.
/// </summary>
public sealed class CalendarService(IReadOnlyList<ICalendarSource> sources)
{
    public async Task<CalendarSnapshot> FetchAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        // Источники опрашиваются одновременно: они независимы, а последовательный
        // обход растягивал ожидание на сумму их времён вместо максимума
        var results = await Task.WhenAll(sources.Select(source => FetchResultAsync(source, fromUtc, toUtc, ct)));

        var calendars = results.SelectMany(r => r.Snapshot.Calendars).ToList();
        var events = results.SelectMany(r => r.Snapshot.Events).ToList();
        var failures = results.SelectMany(r => r.Snapshot.Failures).ToList();

        events.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
        return new CalendarSnapshot(calendars, events, DateTime.UtcNow, failures)
        {
            LastSuccessUtc = results.SelectMany(r => r.Snapshot.LastSuccessUtc).ToImmutableDictionary(),
        };
    }

    /// <summary>Какие источники опрашиваются.</summary>
    public IReadOnlyList<CalendarSource> Kinds { get; } = sources.Select(s => s.Kind).ToList();

    /// <summary>
    /// Тот же опрос, но каждый источник отдаётся, как только ответил. Exchange
    /// отвечает за семь секунд, а зависший iCloud держит опрос до таймаута,
    /// с повторами — под минуту. Ждать его, чтобы показать рабочие встречи,
    /// незачем.
    /// </summary>
    public IAsyncEnumerable<SourceResult> FetchEachAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        FetchEachAsync(_ => (fromUtc, toUtc), ct);

    internal async IAsyncEnumerable<SourceResult> FetchEachAsync(
        Func<CalendarSource, (DateTime From, DateTime To)> window,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var pending = sources.Select(source =>
        {
            var (from, to) = window(source.Kind);
            return FetchResultAsync(source, from, to, ct);
        }).ToList();

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            yield return await done;   // отмена опроса всплывёт здесь
        }
    }

    private static async Task<SourceResult> FetchResultAsync(
        ICalendarSource source, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var (calendars, events, failure) = await FetchOneAsync(source, fromUtc, toUtc, ct);
        var snapshot = new CalendarSnapshot(
            calendars,
            events.OrderBy(e => e.StartUtc).ToList(),
            DateTime.UtcNow,
            failure is null ? [] : [failure]);
        if (failure is null)
            snapshot = snapshot with { LastSuccessUtc = snapshot.LastSuccessUtc.Add(source.Kind, snapshot.TakenUtc) };
        return new SourceResult(source.Kind, snapshot);
    }

    private static async Task<(IReadOnlyList<CalendarInfo> Calendars,
                               IReadOnlyList<CalEvent> Events,
                               SourceFailure? Failure)>
        FetchOneAsync(ICalendarSource source, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        try
        {
            var calendars = await source.GetCalendarsAsync(ct);
            var events = await source.GetEventsAsync(fromUtc, toUtc, ct);

            Diagnostics.Log.Debug(
                $"{source.Kind}: календарей {calendars.Count}, событий {events.Count}, "
                + $"{Environment.TickCount64 - started} мс");

            return (calendars, events, null);
        }
        catch (SourceAuthException e)
        {
            // Отдельный вид отказа: после него синхронизацию нельзя повторять
            // сразу — учётка блокируется
            Diagnostics.Log.Debug($"{source.Kind}: вход отклонён за {Environment.TickCount64 - started} мс");
            return ([], [], new SourceFailure(source.Kind, e.Message, AuthFailed: true));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            // Сюда же попадает таймаут HttpClient: это TaskCanceledException,
            // то есть OperationCanceledException, хотя опрос никто не отменял.
            // Пропусти мы его наверх — Task.WhenAll сорвал бы весь опрос и
            // выбросил готовые данные другого источника.
            // Тип исключения в сообщение отказа не попадает, а для разбора
            // сетевых сбоев он и есть главное
            Diagnostics.Log.Debug(
                $"{source.Kind}: сбой {e.GetType().Name} за {Environment.TickCount64 - started} мс"
                + $"{(e.InnerException is { } inner ? $", внутреннее {inner.GetType().Name}: {inner.Message}" : "")}");

            return ([], [], new SourceFailure(source.Kind, e.Message, AuthFailed: false));
        }
    }
}
