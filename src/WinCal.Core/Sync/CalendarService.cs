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

    /// <summary>Только явные отмены из последнего успешного ответа, отдельно от активных встреч.</summary>
    public IReadOnlyList<CalEvent> Cancellations { get; init; } = [];

    /// <summary>Время успешного чтения каждого источника. При сбое оно не сдвигается.</summary>
    public ImmutableDictionary<CalendarSource, DateTime> LastSuccessUtc { get; init; }
        = ImmutableDictionary<CalendarSource, DateTime>.Empty;

    /// <summary>Ближний опрос ничего не говорит о состоянии отдалённых дат.</summary>
    public ImmutableDictionary<CalendarSource, DateTime> LastFullSuccessUtc { get; init; }
        = ImmutableDictionary<CalendarSource, DateTime>.Empty;

    public ImmutableDictionary<CalendarSource, SyncWindow> LastRead { get; init; }
        = ImmutableDictionary<CalendarSource, SyncWindow>.Empty;
    public ImmutableDictionary<CalendarSource, SyncWindow> LastFullRead { get; init; }
        = ImmutableDictionary<CalendarSource, SyncWindow>.Empty;
    public ImmutableDictionary<CalendarSource, SyncWindow> LastNearRead { get; init; }
        = ImmutableDictionary<CalendarSource, SyncWindow>.Empty;
}

public sealed record SourceFailure(CalendarSource Source, string Message, bool AuthFailed)
{
    internal TimeSpan? RetryAfter { get; init; }
    internal IReadOnlyList<CalendarInfo> Catalog { get; init; } = [];
    public CalendarInfo? Calendar { get; init; }
    public ReadProblem Problem { get; init; }
}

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

        // Если одиночную встречу перенесли на сегодня с другого устройства,
        // прежний блок может лежать за пределами узкого окна. UID ряда, наоборот,
        // общий для многих дат, убирать по нему соседние вхождения нельзя.
        static (CalendarSource, string, string, DateTime?) Identity(CalEvent e) =>
            (e.Source, e.CalendarId, e.SeriesUid ?? e.ExternalId, e.Recurring ? e.OriginalStartUtc ?? e.StartUtc : null);
        var replaced = full ? null : fresh.Events.Where(e => e.ExternalId.Length != 0).Select(Identity).ToHashSet();
        var keptEvents = previous.Events.Where(e =>
            kept.Contains(e.Source)
            || (!full && (e.EndUtc <= fromUtc || e.StartUtc >= toUtc)
                && !replaced!.Contains(Identity(e))));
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
            Cancellations = fresh.Cancellations,
            LastSuccessUtc = previous.LastSuccessUtc.SetItems(fresh.LastSuccessUtc),
            LastFullSuccessUtc = previous.LastFullSuccessUtc.SetItems(fresh.LastFullSuccessUtc),
            LastRead = previous.LastRead.SetItems(fresh.LastRead),
            LastFullRead = previous.LastFullRead.SetItems(fresh.LastFullRead),
            LastNearRead = previous.LastNearRead.SetItems(fresh.LastNearRead),
        };
    }
}

/// <summary>Ответ одного источника внутри опроса.</summary>
public sealed record SourceResult(CalendarSource Source, CalendarSnapshot Snapshot);

/// <summary>
/// Сводит подключённые календари в один набор. Отказ одного источника не отменяет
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
        var results = await Task.WhenAll(Sources.Select(source => FetchResultAsync(source, fromUtc, toUtc, false, ct)));

        var calendars = results.SelectMany(r => r.Snapshot.Calendars).ToList();
        var events = results.SelectMany(r => r.Snapshot.Events).ToList();
        var failures = results.SelectMany(r => r.Snapshot.Failures).ToList();

        events.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
        return new CalendarSnapshot(calendars, events, DateTime.UtcNow, failures)
        {
            Cancellations = results.SelectMany(r => r.Snapshot.Cancellations).ToArray(),
            LastSuccessUtc = results.SelectMany(r => r.Snapshot.LastSuccessUtc).ToImmutableDictionary(),
            LastRead = results.SelectMany(r => r.Snapshot.LastRead).ToImmutableDictionary(),
            LastNearRead = results.SelectMany(r => r.Snapshot.LastNearRead).ToImmutableDictionary(),
        };
    }

    /// <summary>Какие источники опрашиваются.</summary>
    public IReadOnlyList<CalendarSource> Kinds { get; } = sources.Select(s => s.Kind).ToList();
    internal IReadOnlyList<ICalendarSource> Sources { get; } = sources.ToArray();

    /// <summary>
    /// Тот же опрос, но каждый источник отдаётся, как только ответил. Exchange
    /// отвечает за семь секунд, а зависший iCloud держит опрос до таймаута,
    /// с повторами — под минуту. Ждать его, чтобы показать рабочие встречи,
    /// незачем.
    /// </summary>
    public async IAsyncEnumerable<SourceResult> FetchEachAsync(
        DateTime fromUtc, DateTime toUtc,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        var pending = Sources.Select(source => FetchResultAsync(source, fromUtc, toUtc, false, ct)).ToList();

        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending);
            pending.Remove(done);
            yield return await done;   // отмена опроса всплывёт здесь
        }
    }

    internal static async Task<SourceResult> FetchResultAsync(
        ICalendarSource source, DateTime fromUtc, DateTime toUtc, bool full, CancellationToken ct,
        Action<int, int>? progress = null)
    {
        ct.ThrowIfCancellationRequested();
        var started = DateTime.UtcNow;
        var cancellations = new List<CalEvent>();
        void Cancelled(CalEvent item)
        {
            if (cancellations.Count >= 100_000)
                throw new InvalidDataException("Слишком много отмен за выбранный период.");
            cancellations.Add(item);
        }
        var (calendars, events, failure) = await FetchOneAsync(source, fromUtc, toUtc, full, ct, progress, Cancelled)
            .ConfigureAwait(false);
        var snapshot = new CalendarSnapshot(
            calendars,
            events.OrderBy(e => e.StartUtc).ToList(),
            DateTime.UtcNow,
            failure is null ? [] : [failure]);
        if (failure is null)
        {
            var read = snapshot.LastSuccessUtc.Add(source.Kind, snapshot.TakenUtc);
            var range = snapshot.LastRead.Add(source.Kind, new SyncWindow(started, snapshot.TakenUtc, fromUtc, toUtc));
            snapshot = snapshot with
            {
                Cancellations = cancellations,
                LastSuccessUtc = read,
                LastFullSuccessUtc = full ? read : snapshot.LastFullSuccessUtc,
                LastRead = range,
                LastFullRead = full ? range : snapshot.LastFullRead,
                LastNearRead = full ? snapshot.LastNearRead : range,
            };
        }
        return new SourceResult(source.Kind, snapshot);
    }

    private static async Task<(IReadOnlyList<CalendarInfo> Calendars,
                               IReadOnlyList<CalEvent> Events,
                               SourceFailure? Failure)>
        FetchOneAsync(ICalendarSource source, DateTime fromUtc, DateTime toUtc, bool full, CancellationToken ct,
            Action<int, int>? progress, Action<CalEvent> cancelled)
    {
        var started = Environment.TickCount64;
        CalendarInfo? reading = null;
        IReadOnlyList<CalendarInfo> calendars = [];
        try
        {
            calendars = await source.GetCalendarsAsync(full, ct).ConfigureAwait(false);
            var index = 0;
            void Begin(CalendarInfo calendar)
            {
                if (calendar.Id == reading?.Id) return;
                reading = calendar;
                progress?.Invoke(++index, calendars.Count);
            }
            if (calendars.Count == 1) Begin(calendars[0]);
            var events = await source.ReadEventsAsync(fromUtc, toUtc, Begin, cancelled, ct).ConfigureAwait(false);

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
            return ([], [], new SourceFailure(source.Kind, e.Message, AuthFailed: true)
                { RetryAfter = e.RetryAfter, Calendar = reading, Catalog = calendars });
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
                + $"{(e.InnerException is { } inner ? $", внутреннее {inner.GetType().Name}" : "")}");

            var problem = e switch
            {
                InvalidDataException or System.Xml.XmlException or FormatException => ReadProblem.Incomplete,
                // Переполнение CalendarView и неполная пачка свойств EWS.
                // На этапе чтения папки полнота списка событий ещё неизвестна.
                InvalidOperationException when source.Kind == CalendarSource.Exchange && reading is not null
                    => ReadProblem.Incomplete,
                OperationCanceledException or TimeoutException => ReadProblem.Timeout,
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.Forbidden } => ReadProblem.AccessDenied,
                HttpRequestException => ReadProblem.Network,
                _ => ReadProblem.Other,
            };
            return ([], [], new SourceFailure(source.Kind, e.Message, AuthFailed: false)
                { Calendar = reading, Problem = problem, Catalog = calendars });
        }
    }
}
