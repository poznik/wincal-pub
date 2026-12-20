using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Sync;

/// <summary>
/// Периодический опрос источников. Два интервала, и это принципиально:
/// обычный — раз в минуту, но после отказа входа пауза становится длинной,
/// потому что несколько неудачных попыток блокируют доменную учётную запись.
/// </summary>
public sealed class SyncService : IDisposable
{
    public static readonly TimeSpan NormalInterval = TimeSpan.FromSeconds(60);

    /// <summary>Пауза после отказа входа. Уменьшать нельзя — учётка блокируется.</summary>
    public static readonly TimeSpan AuthFailureInterval = TimeSpan.FromSeconds(1800);

    /// <summary>Окно, которое держим загруженным: листание дней должно быть мгновенным.</summary>
    private static readonly TimeSpan PastWindow = TimeSpan.FromDays(7);
    private static readonly TimeSpan FutureWindow = TimeSpan.FromDays(90);

    /// <summary>
    /// Ближние дни перечитываются каждую минуту. Полное окно обновляется реже.
    /// </summary>
    private static readonly TimeSpan NearPast = TimeSpan.FromDays(1);
    private static readonly TimeSpan NearFuture = TimeSpan.FromDays(2);

    /// <summary>Как часто перечитывается всё окно целиком.</summary>
    private static readonly TimeSpan FullInterval = TimeSpan.FromMinutes(15);

    private DateTime _lastFullUtc = DateTime.MinValue;

    private static readonly CalendarSnapshot Empty = new([], [], DateTime.MinValue, []);

    private readonly CalendarService _calendars;
    private readonly SemaphoreSlim _poll = new(1, 1);
    private long _resumePollingAtTick;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public SyncService(CalendarService calendars) => _calendars = calendars;

    /// <summary>Пришёл свежий срез данных.</summary>
    public event Action<CalendarSnapshot>? Updated;

    public CalendarSnapshot? Latest { get; private set; }
    public IReadOnlyList<CalendarSource> Sources => _calendars.Kinds;

    /// <summary>Границы загруженного окна — за ними данных просто нет.</summary>
    public bool HasLoadedWindow => _lastFullUtc != DateTime.MinValue;
    public DateTime LoadedFromUtc { get; private set; } = DateTime.UtcNow;
    public DateTime LoadedToUtc { get; private set; } = DateTime.UtcNow;

    public void Start()
    {
        _loop ??= Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>
    /// Опросить источники немедленно, не дожидаясь таймера.
    /// <paramref name="full"/> нужен после правки вдали от сегодняшнего дня:
    /// обычный опрос читает только ближние дни и перенос на следующую неделю
    /// не заметил бы до четверти часа.
    /// </summary>
    public Task RefreshNowAsync(bool full = false) => FetchOnceAsync(_stop.Token, full);

    /// <summary>Попадает ли момент в дни, которые перечитывает обычный опрос.</summary>
    public static bool IsNear(DateTime utc)
    {
        var now = DateTime.UtcNow;
        return utc > now - NearPast && utc < now + NearFuture;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var interval = await FetchOnceAsync(ct);
            try
            {
                await Task.Delay(interval, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<TimeSpan> FetchOnceAsync(CancellationToken ct, bool forceFull = false)
    {
        // Обновление после правки не должно затирать более свежие данные и время
        // соседнего источника снимком, взятым до завершения фонового опроса.
        try { await _poll.WaitAsync(ct); }
        catch (OperationCanceledException) { return NormalInterval; }
        try
        {
            // В том числе для запроса, уже стоявшего в очереди в момент отказа.
            var remaining = _resumePollingAtTick - Environment.TickCount64;
            if (remaining > 0) return TimeSpan.FromMilliseconds(remaining);
            var interval = await PollAsync(ct, forceFull);
            if (interval == AuthFailureInterval)
                _resumePollingAtTick = Environment.TickCount64 + (long)interval.TotalMilliseconds;
            return interval;
        }
        finally { _poll.Release(); }
    }

    private async Task<TimeSpan> PollAsync(CancellationToken ct, bool forceFull)
    {
        var now = DateTime.UtcNow;
        var started = Environment.TickCount64;
        try
        {
            // Полное окно перечитываем изредка, ближние дни — каждый раз
            var full = forceFull || Latest is null || now - _lastFullUtc >= FullInterval;
            var from = full ? now - PastWindow : now - NearPast;
            var to = full ? now + FutureWindow : now + NearFuture;

            Diagnostics.Log.Debug(
                $"Опрос: режим {(full ? "полный" : "ближний")}, окно "
                + $"{from.ToLocalTime():dd.MM HH:mm} — {to.ToLocalTime():dd.MM HH:mm}, "
                + $"прошлый полный {(Latest is null ? "не было" : $"{(now - _lastFullUtc).TotalMinutes:F1} мин назад")}");

            // Каждый источник вкладывается в снимок и уходит в окно, как только
            // ответил: зависший iCloud не задерживает рабочие встречи. Пока
            // источник в пути, его данные остаются от прошлого снимка.
            var waiting = _calendars.Kinds.ToHashSet();
            var received = 0;
            var snapshot = Latest ?? Empty;

            // После сбоя у источника может не быть ни одного события за пределами
            // ближних дней. Догружаем его целиком, не утяжеляя опрос соседей.
            var failed = snapshot.Failures.Select(f => f.Source).ToHashSet();
            (DateTime From, DateTime To) Window(CalendarSource kind) =>
                failed.Contains(kind) ? (now - PastWindow, now + FutureWindow) : (from, to);

            await foreach (var (source, fresh) in _calendars.FetchEachAsync(Window, ct))
            {
                waiting.Remove(source);
                received += fresh.Events.Count;

                // Нетронутыми остаются все остальные источники, а не только те,
                // что ещё в пути: ответившие раньше уже лежат в снимке свежими.
                // 1.0.2 передавала только ждущих, и отказ iCloud, пришедший
                // вторым, стирал полным опросом только что полученный Exchange
                var others = _calendars.Kinds.Where(k => k != source).ToHashSet();
                var previousCount = snapshot.Events.Count;
                var (sourceFrom, sourceTo) = Window(source);
                snapshot = SnapshotMerge.Apply(snapshot, fresh, sourceFrom, sourceTo,
                    full || failed.Contains(source), others);

                // Окно считается загруженным, только когда ответили все:
                // до этого за ближними днями лежат данные прошлого полного опроса
                if (full && waiting.Count == 0)
                {
                    _lastFullUtc = now;
                    LoadedFromUtc = from;
                    LoadedToUtc = to;
                }
                Latest = snapshot;

                Diagnostics.Log.Debug(
                    $"Слияние {source}: было {previousCount}, в окне пришло {fresh.Events.Count}, "
                    + $"стало {snapshot.Events.Count}, ждём ещё {waiting.Count}");

                foreach (var failure in fresh.Failures)
                    Diagnostics.Log.Debug(
                        $"Отказ источника {failure.Source}"
                        + $"{(failure.AuthFailed ? " (не принял учётные данные)" : "")}: {failure.Message}");

                // Обработчик — чужой код, и его падение не должно останавливать
                // синхронизацию: иначе календарь тихо застынет до перезапуска
                try
                {
                    Updated?.Invoke(snapshot);
                }
                catch (Exception e)
                {
                    Diagnostics.Log.Error("Обработчик обновления упал", e);
                }
            }

            Diagnostics.Log.Info(
                $"Опрос {(full ? "полный" : "ближних дней")} занял {Environment.TickCount64 - started} мс, "
                + $"событий {received}");

            // Пароль домена мог протухнуть — следующая попытка не раньше чем
            // через полчаса, иначе учётка уйдёт в блокировку
            var next = snapshot.Failures.Any(f => f.AuthFailed) ? AuthFailureInterval : NormalInterval;
            Diagnostics.Log.Debug($"Следующий опрос через {next.TotalSeconds:F0} с");
            return next;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return NormalInterval;
        }
        catch (SourceAuthException)
        {
            return AuthFailureInterval;
        }
        catch (Exception e)
        {
            // Ни одно исключение не имеет права убить цикл: следующая попытка
            // будет через минуту, а причина останется в журнале
            Diagnostics.Log.Error("Опрос источников сорвался", e);
            return NormalInterval;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
