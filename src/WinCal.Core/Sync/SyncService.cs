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

    // Отдельная очередь на источник. Зависший iCloud не откладывает следующее
    // чтение Exchange, а ручное обновление не обгоняет более ранний запрос.
    private sealed class Reader(ICalendarSource source)
    {
        public ICalendarSource Source { get; } = source;
        public SemaphoreSlim Poll { get; } = new(1, 1);
        public long ResumePollingAtTick;
        public long NextPoll;
        public Action<TimeSpan>? OnPause;
        public DateTime? LastAttemptUtc;
        public SyncAttempt? Current;
        public bool Attempted;
        public DateTime? LastFull;
    }

    private static readonly CalendarSnapshot Empty = new([], [], DateTime.MinValue, []);
    private readonly Reader[] _readers;
    private readonly Lock _publish = new();
    private readonly Lock _summaryLock = new();
    private CalendarSnapshot? _summarySnapshot;
    private DateOnly _summaryDay;
    private IReadOnlyList<SourceStatus>? _summary;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _token;
    private volatile CalendarSnapshot? _latest;
    private Task? _loop;

    public SyncService(CalendarService calendars)
    {
        Sources = calendars.Kinds;
        _readers = calendars.Sources.Select(s => new Reader(s)).ToArray();
        _token = _stop.Token;
        foreach (var reader in _readers)
        {
            if (reader.Source.AuthGuard is not { } guard) continue;
            reader.OnPause = delay =>
            {
                if (_token.IsCancellationRequested) return;
                Pause(reader, delay);
                NotifyStatus();
            };
            guard.Paused += reader.OnPause;
        }
    }

    /// <summary>Пришёл свежий срез данных.</summary>
    public event Action<CalendarSnapshot>? Updated;
    /// <summary>Изменился ход чтения или началась пауза. Сам снимок остался прежним.</summary>
    public event Action? StatusChanged;
    public CalendarSnapshot? Latest => _latest;
    public IReadOnlyList<CalendarSource> Sources { get; }

    /// <summary>Переход между календарями при REPORT меняет только прогресс.
    /// Подсчёт событий выполняем один раз на снимок и выбранный день.</summary>
    public IReadOnlyList<SourceStatus> Describe(CalendarSnapshot? snapshot, DateOnly day)
    {
        var progress = Progress;
        lock (_summaryLock)
        {
            if (_summary is not null && ReferenceEquals(snapshot, _summarySnapshot) && day == _summaryDay)
                return _summary.Select((s, i) => s with { Progress = progress[i] }).ToArray();

            _summary = SourceStatus.Describe(progress, snapshot, day);
            _summarySnapshot = snapshot;
            _summaryDay = day;
            return _summary;
        }
    }

    public IReadOnlyList<SyncProgress> Progress
    {
        get
        {
            lock (_publish)
            {
                var now = DateTime.UtcNow;
                var ticks = Environment.TickCount64;
                DateTime? Deadline(long due) => due > 0 ? now.AddMilliseconds(Math.Max(0, due - ticks)) : null;
                return _readers.Select(reader =>
                {
                    var pause = Interlocked.Read(ref reader.ResumePollingAtTick);
                    var next = reader.Current is null ? Interlocked.Read(ref reader.NextPoll) : 0;
                    return new SyncProgress(reader.Source.Kind, reader.LastAttemptUtc, reader.Current,
                        Deadline(Math.Max(next, pause)), pause > ticks ? Deadline(pause) : null);
                }).ToArray();
            }
        }
    }

    private static void Pause(Reader reader, TimeSpan delay) =>
        Interlocked.Exchange(ref reader.ResumePollingAtTick,
            Environment.TickCount64 + (long)Math.Ceiling(delay.TotalMilliseconds));

    private void NotifyStatus()
    {
        try { StatusChanged?.Invoke(); }
        catch (Exception e) { Diagnostics.Log.Error("Обработчик состояния синхронизации упал", e); }
    }

    /// <summary>Общая часть полных окон. Отсутствующие источники отмечены в Failures.</summary>
    public bool HasLoadedWindow { get; private set; }
    public DateTime LoadedFromUtc { get; private set; } = DateTime.UtcNow;
    public DateTime LoadedToUtc { get; private set; } = DateTime.UtcNow;

    public void Start() =>
        _loop ??= Task.WhenAll(_readers.Select(reader => Task.Run(() => LoopAsync(reader))));

    /// <summary>
    /// True только если каждый источник успешно прочитан именно этим вызовом.
    /// При отказе и паузе Latest может содержать старые данные.
    /// </summary>
    public async Task<bool> RefreshNowAsync(bool full = false)
    {
        var complete = await Task.WhenAll(_readers.Select(reader => FetchOnceAsync(reader, full)))
            .ConfigureAwait(false);
        return complete.Length != 0 && complete.All(success => success) && !_token.IsCancellationRequested;
    }

    /// <summary>Попадает ли момент в дни, которые перечитывает обычный опрос.</summary>
    public static bool IsNear(DateTime utc)
    {
        var now = DateTime.UtcNow;
        return utc > now - NearPast && utc < now + NearFuture;
    }

    private async Task LoopAsync(Reader reader)
    {
        while (!_token.IsCancellationRequested)
        {
            await FetchOnceAsync(reader, false, scheduled: true);
            var due = Math.Max(Interlocked.Read(ref reader.ResumePollingAtTick), Interlocked.Read(ref reader.NextPoll));
            var interval = TimeSpan.FromMilliseconds(Math.Max(0, due - Environment.TickCount64));
            try { await Task.Delay(interval, _token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> FetchOnceAsync(Reader reader, bool forceFull, bool scheduled = false)
    {
        try { await reader.Poll.WaitAsync(_token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
        var kind = reader.Source.Kind;
        try
        {
            if (Interlocked.Read(ref reader.ResumePollingAtTick) > Environment.TickCount64) return false;
            Interlocked.Exchange(ref reader.ResumePollingAtTick, 0);

            var now = DateTime.UtcNow;
            var full = forceFull || reader.LastFull is not { } last || now - last >= FullInterval
                || Latest?.Failures.Any(f => f.Source == kind) == true;
            var from = now - (full ? PastWindow : NearPast);
            var to = now + (full ? FutureWindow : NearFuture);
            var started = Environment.TickCount64;
            lock (_publish)
            {
                reader.LastAttemptUtc = now;
                reader.Current = new(now, from, to, full);
            }
            NotifyStatus();
            void ProgressChanged(int index, int total)
            {
                lock (_publish)
                    reader.Current = reader.Current! with { CalendarIndex = index, CalendarCount = total };
                NotifyStatus();
            }
            var result = await CalendarService.FetchResultAsync(reader.Source, from, to, full, _token, ProgressChanged)
                .ConfigureAwait(false);
            _token.ThrowIfCancellationRequested();

            var fresh = result.Snapshot;
            if (fresh.Failures.FirstOrDefault(f => f.AuthFailed) is { } refusal)
                Pause(reader, refusal.RetryAfter ?? AuthFailureInterval);

            // Читаем параллельно, но применяем каждый ответ к самому свежему
            // снимку. В очередь интерфейса снимки должны попасть в том же порядке.
            lock (_publish)
            {
                _token.ThrowIfCancellationRequested();
                var others = Sources.Where(k => k != kind).ToHashSet();
                var snapshot = SnapshotMerge.Apply(_latest ?? Empty, fresh, from, to, full, others);
                FinishAttempt();
                reader.Attempted = true;
                if (full && !fresh.Partial) reader.LastFull = now;
                if (full && _readers.All(r => r.Attempted))
                {
                    var windows = _readers.Select(r => r.LastFull).OfType<DateTime>().DefaultIfEmpty(now).ToArray();
                    LoadedFromUtc = windows.Max() - PastWindow;
                    LoadedToUtc = windows.Min() + FutureWindow;
                    HasLoadedWindow = true;
                }
                _latest = snapshot;
                try { Updated?.Invoke(snapshot); }
                catch (Exception e) { Diagnostics.Log.Error("Обработчик обновления упал", e); }
            }

            Diagnostics.Log.Info(
                $"Опрос {kind} ({(full ? "полный" : "ближний")}) занял {Environment.TickCount64 - started} мс, "
                + $"событий {fresh.Events.Count}, отказов {fresh.Failures.Count}");
            return !fresh.Partial;
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { return false; }
        catch (Exception e)
        {
            lock (_publish) FinishAttempt();
            NotifyStatus();
            Diagnostics.Log.Error($"Опрос {kind} сорвался", e);
            return false;
        }
        finally { reader.Poll.Release(); }

        void FinishAttempt()
        {
            reader.Current = null;
            // Ручное чтение не переносит уже запланированный фоновый опрос.
            if (scheduled)
                Interlocked.Exchange(ref reader.NextPoll, Interlocked.Read(ref reader.ResumePollingAtTick) > 0
                    ? 0 : Environment.TickCount64 + (long)NormalInterval.TotalMilliseconds);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var reader in _readers)
            if (reader.Source.AuthGuard is { } guard) guard.Paused -= reader.OnPause;
        _stop.Dispose();
    }
}
