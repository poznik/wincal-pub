using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal.Core.Sharing;

/// <summary>Что можно рассказать соседней программе в момент вопроса.</summary>
/// <param name="Sources">Подключённые источники, в том числе ещё не ответившие.</param>
/// <param name="Me">Адреса владельца календаря: среди участников он сам.</param>
public sealed record CalendarView(
    CalendarSnapshot Snapshot,
    IReadOnlyList<CalendarSource> Sources,
    IReadOnlyList<string> Me)
{
    public PresentationSettings Presentation { get; init; } = new();
    public bool Maximum => Presentation is { ProtectPipe: true, Mode: PresentationSettings.Maximum };
    public bool Hidden(CalEvent item) => item.Private || Presentation.ProtectPipe && Presentation.Masks(item);
    public string? Link(CalEvent item)
    {
        if (Hidden(item)) return null;
        if (Presentation.MeetingDomains.Length == 0 || item.LinkSources.Count == 0) return item.JoinUrl;
        return MeetingLinks.Resolve(item, Presentation.MeetingDomains).FirstOrDefault(l => l.Service != null)?.Url;
    }
    public string CalendarId(string id) => Maximum ? "busy" : Presentation.ProtectPipe && Presentation.Active &&
        Snapshot.Calendars.Any(c => c.Id == id && Presentation.Masks(c)) ? Opaque(id) : id;

    internal static string Opaque(string key) => "private-" + Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

/// <summary>
/// Отдаёт уже загруженные встречи другим программам этого же пользователя на
/// этом же ПК, чтобы им не нужны были пароли от почты. Только чтение: изменить
/// через канал ничего нельзя, и сам опрос источников он не запускает.
///
/// Строка JSON в каждую сторону. Формат описан в docs/calendar-pipe.md.
/// </summary>
public sealed class CalendarPipe : IDisposable
{
    public const string DefaultName = "WinCal.Calendar";

    /// <summary>Вопрос короткий. Кто прислал больше, говорит не с нами.</summary>
    private const int QuestionBytes = 4096;

    /// <summary>Сколько ждать молчащего клиента.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>Через сколько снова попробовать занять имя канала.</summary>
    private static readonly TimeSpan Retry = TimeSpan.FromMinutes(1);

    private readonly Func<CalendarView?> _view;
    private readonly string _name;
    private readonly CancellationTokenSource _stop = new();

    /// <param name="view">Снимок на сейчас; <c>null</c>, пока календари не прочитаны.</param>
    public CalendarPipe(Func<CalendarView?> view, string name = DefaultName) => (_view, _name) = (view, name);

    public void Start() => _ = Task.Run(() => ListenAsync(_stop.Token));

    public void Dispose() => _stop.Cancel();

    private async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? ready = null;
            try
            {
                ready = Open(first: true);
                Log.Info("Канал календаря открыт");
                while (true)
                {
                    await ready.WaitForConnectionAsync(ct);
                    var guest = ready;
                    ready = null;
                    // Новый конец открываем раньше ответа: иначе на миг канала
                    // нет, и второй клиент решил бы, что WinCal не запущен
                    try { ready = Open(first: false); }
                    finally { _ = ServeAsync(guest, ct); }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Error("Канал календаря не работает, повторю через минуту", e);
            }
            finally
            {
                ready?.Dispose();
            }

            try { await Task.Delay(Retry, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Канал доступен только владельцу процесса и только с этого ПК.</summary>
    private NamedPipeServerStream Open(bool first)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        using var me = WindowsIdentity.GetCurrent();
        security.AddAccessRule(new PipeAccessRule(me.User!, PipeAccessRights.FullControl, AccessControlType.Allow));

        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    private async Task ServeAsync(NamedPipeServerStream guest, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            await using (guest)
            {
                if (await ReadLineAsync(guest, limit.Token) is not { } question) return;
                var answer = Answer(question, _view(), DateTime.Now);
                await guest.WriteAsync(Encoding.UTF8.GetBytes(answer + "\n"), limit.Token);
                // Закрыть канал сразу нельзя: Windows выбросит непрочитанное.
                // Клиент закрывает свой конец, когда прочитал ответ
                _ = await guest.ReadAsync(new byte[1], limit.Token);
            }
        }
        catch (OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) Log.Debug("Канал календаря: клиент молчал слишком долго");
        }
        catch (Exception e)
        {
            Log.Error("Канал календаря: ответ не ушёл", e);
        }
    }

    private static async Task<string?> ReadLineAsync(Stream from, CancellationToken ct)
    {
        var buffer = new byte[QuestionBytes];
        var size = 0;
        while (size < buffer.Length)
        {
            var n = await from.ReadAsync(buffer.AsMemory(size), ct);
            if (n == 0) return null;
            var end = Array.IndexOf(buffer, (byte)'\n', size, n);
            size += n;
            if (end >= 0) return Encoding.UTF8.GetString(buffer, 0, end);
        }
        return null;
    }

    /// <summary>Ответ на один вопрос. <paramref name="now"/> — местное время, от него считается неделя.</summary>
    internal static string Answer(string question, CalendarView? view, DateTime now)
    {
        try
        {
            using var asked = JsonDocument.Parse(question);
            var get = asked.RootElement.GetProperty("get").GetString();
            if (get is not ("events" or "calendars")) return Error("такого вопроса канал не знает");
            if (view is null) return Error("WinCal ещё читает календари");

            if (get == "calendars") return Calendars(view, now);
            return Events(view, asked.RootElement.GetProperty("from").GetInt64(), asked.RootElement.GetProperty("to").GetInt64());
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Error("вопрос не разобран");
        }
    }

    private static string Error(string text) => JsonSerializer.Serialize(new { error = text });

    private static string Calendars(CalendarView view, DateTime now)
    {
        var monday = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7));
        var week = view.Snapshot.Events
            .Where(e => e.StartUtc.ToLocalTime() is var start && start >= monday && start < monday.AddDays(7))
            .GroupBy(e => view.CalendarId(e.CalendarId))
            .ToDictionary(g => g.Key, g => g.Count());
        var read = view.Snapshot.LastSuccessUtc;
        return JsonSerializer.Serialize(new
        {
            calendars = view.Snapshot.Calendars.Take(view.Maximum ? 1 : int.MaxValue).Select(c => new
            {
                id = view.CalendarId(c.Id),
                name = view.Presentation.ProtectPipe && view.Presentation.Masks(c) ? "Занято" : c.Name,
                group = view.Maximum ? "Календари" : c.Group,
                week = week.GetValueOrDefault(view.CalendarId(c.Id)),
            }),
            updated = read.IsEmpty ? (long?)null : Ms(read.Values.Max()),
            missing = Missing(view),
        });
    }

    private static string Events(CalendarView view, long from, long to)
    {
        var events = view.Snapshot.Events.Where(e => Ms(e.EndUtc) > from && Ms(e.StartUtc) < to).ToList();
        Log.Debug($"Канал календаря: отдано событий {events.Count}");
        return JsonSerializer.Serialize(new
        {
            events = events.Select(e => new
            {
                key = view.Hidden(e) ? CalendarView.Opaque(e.Key) : e.Key,
                calendar = view.CalendarId(e.CalendarId),
                title = view.Hidden(e) ? "Занято" : e.Subject,
                start = Ms(e.StartUtc),
                end = Ms(e.EndUtc),
                people = view.Hidden(e) ? [] : People(e, view.Me),
                link = view.Link(e),
                allDay = e.AllDay,
                free = view.Hidden(e) ? !e.BlocksTime : e.Free,
                response = view.Hidden(e) ? "none" : e.MyResponse.ToString().ToLowerInvariant(),
            }),
            missing = Missing(view),
        });
    }

    /// <summary>Источники, от которых с запуска не пришло ничего: их встреч в ответе нет.</summary>
    private static IEnumerable<string> Missing(CalendarView view) =>
        view.Sources.Where(s => !view.Snapshot.LastSuccessUtc.ContainsKey(s))
            .Select(s => view.Maximum ? "Календари" : s.ToString()).Distinct();

    private static IEnumerable<object> People(CalEvent e, IReadOnlyList<string> me)
    {
        if (e.Private) yield break;
        bool Mine(Attendee a) =>
            (a.Organizer && e.MyResponse == ResponseKind.Organizer)
            || (a.Email is { } email && me.Contains(email, StringComparer.OrdinalIgnoreCase));

        // Exchange не всегда повторяет организатора среди участников
        if (e.Attendees.Count > 0 && !string.IsNullOrWhiteSpace(e.OrganizerName) && e.MyResponse != ResponseKind.Organizer
            && !e.Attendees.Any(a => a.Organizer || string.Equals(a.Name, e.OrganizerName, StringComparison.OrdinalIgnoreCase)))
            yield return new { name = e.OrganizerName, email = (string?)null, me = false };

        foreach (var a in e.Attendees)
            yield return new { name = a.Name, email = a.Email, me = Mine(a) };
    }

    private static long Ms(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
}
