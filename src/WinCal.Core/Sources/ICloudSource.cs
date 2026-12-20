using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;

namespace WinCal.Core.Sources;

/// <summary>
/// Получает календари iCloud и их цвета через CalDAV.
/// </summary>
public sealed class ICloudSource : ICalendarSource, IDisposable
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace Apple = "http://apple.com/ns/ical/";

    private readonly ICloudOptions _options;
    private readonly HttpClient _http;
    private readonly HttpClient _probe;

    /// <summary>
    /// Паузы перед повтором чтения при временных сбоях iCloud.
    /// </summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
    private static readonly TimeSpan QuickReadTimeout = TimeSpan.FromSeconds(8);

    private string? _homeUrl;
    private IReadOnlyList<CalendarInfo>? _calendars;
    private readonly Dictionary<string, string> _calendarUrls = new();

    // Автоматические редиректы не годятся: iCloud уводит на партиционный
    // хост, а HttpClient при смене хоста выбрасывает заголовок Authorization
    // и запрос упирается в 401. Ходим по Location сами.
    public ICloudSource(ICloudOptions options)
        : this(options, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            // Зависшее установление TLS должно закончиться до следующей попытки.
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = new ICloudConnector().ConnectAsync,
        })
    {
    }

    /// <summary>Свой обработчик — для проверки повторов без сервера.</summary>
    internal ICloudSource(ICloudOptions options, HttpMessageHandler handler)
    {
        _options = options;
        // Общий пул соединений, но у пробного клиента нет заголовка Authorization.
        _probe = new HttpClient(handler, disposeHandler: false);

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        var basic = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{options.UserName}:{options.AppPassword}"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WinCal/1.0");
    }

    public CalendarSource Kind => CalendarSource.ICloud;

    public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        if (_calendars is not null) return _calendars;

        var root = new Uri(_options.RootUrl);
        var principal = await PropFindHrefAsync(_options.RootUrl,
            """<?xml version="1.0"?><propfind xmlns="DAV:"><prop><current-user-principal/></prop></propfind>""",
            "0", Dav + "current-user-principal", ct)
            ?? throw new SourceAuthException("iCloud не вернул current-user-principal");

        var home = await PropFindHrefAsync(new Uri(root, principal).ToString(),
            """<?xml version="1.0"?><propfind xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><prop><C:calendar-home-set/></prop></propfind>""",
            "0", CalDav + "calendar-home-set", ct)
            ?? throw new SourceAuthException("iCloud не вернул calendar-home-set");

        _homeUrl = new Uri(root, home).ToString();

        var doc = await PropFindAsync(_homeUrl,
            """<?xml version="1.0"?><propfind xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav" xmlns:I="http://apple.com/ns/ical/"><prop><displayname/><resourcetype/><I:calendar-color/><C:supported-calendar-component-set/></prop></propfind>""",
            "1", ct);

        var list = new List<CalendarInfo>();
        foreach (var response in doc.Descendants(Dav + "response"))
        {
            var types = response.Descendants(Dav + "resourcetype").Elements()
                                .Select(e => e.Name.LocalName).ToList();
            if (!types.Contains("calendar")) continue;

            // Отсекаем коллекции напоминаний: в приложении только события
            var components = response.Descendants(CalDav + "supported-calendar-component-set")
                                     .Elements().Select(e => e.Attribute("name")?.Value).ToList();
            if (components.Count > 0 && !components.Contains("VEVENT")) continue;

            var href = response.Element(Dav + "href")?.Value;
            if (href is null) continue;

            var name = response.Descendants(Dav + "displayname").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(name)) continue;

            var id = "icloud:" + href.Trim('/').Split('/').Last();
            _calendarUrls[id] = new Uri(new Uri(_homeUrl), href).ToString();

            list.Add(new CalendarInfo
            {
                Id = id,
                Source = CalendarSource.ICloud,
                Name = name,
                Color = NormalizeColor(response.Descendants(Apple + "calendar-color").FirstOrDefault()?.Value),
            });
        }

        return _calendars = list;
    }

    public async Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var calendars = await GetCalendarsAsync(ct);
        var result = new List<CalEvent>();

        var body = $"""
            <?xml version="1.0"?>
            <C:calendar-query xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">
              <D:prop><C:calendar-data/></D:prop>
              <C:filter><C:comp-filter name="VCALENDAR"><C:comp-filter name="VEVENT">
                <C:time-range start="{fromUtc:yyyyMMdd'T'HHmmss'Z'}" end="{toUtc:yyyyMMdd'T'HHmmss'Z'}"/>
              </C:comp-filter></C:comp-filter></C:filter>
            </C:calendar-query>
            """;

        foreach (var calendar in calendars)
        {
            ct.ThrowIfCancellationRequested();
            if (!_calendarUrls.TryGetValue(calendar.Id, out var url)) continue;

            var before = result.Count;
            var doc = await SendAsync(url, "REPORT", body, "1", ct);
            var resources = 0;

            foreach (var response in doc.Descendants(Dav + "response"))
            {
                resources++;
                var data = response.Descendants(CalDav + "calendar-data").FirstOrDefault()?.Value;
                if (data is null) continue;

                // Путь к ресурсу запоминаем сразу: он понадобится для удаления,
                // а восстановить его из UID нельзя — имя файла назначает сервер
                var href = response.Element(Dav + "href")?.Value;
                var resourceUrl = href is null ? null : new Uri(new Uri(url), href).ToString();

                result.AddRange(Parse(data, calendar.Id, fromUtc, toUtc, resourceUrl));
            }

            // Ресурсов больше, чем событий, когда повторы отфильтровались окном;
            // меньше — когда один ресурс развернулся в несколько повторов
            Log.Debug($"iCloud «{calendar.Name}»: ресурсов {resources}, событий {result.Count - before}");
        }

        return result;
    }

    /// <summary>
    /// Повторы разворачиваем на своей стороне, а не серверным expand: так
    /// поведение не зависит от особенностей реализации CalDAV у Apple.
    /// </summary>
    internal static IEnumerable<CalEvent> Parse(
        string ics, string calendarId, DateTime fromUtc, DateTime toUtc, string? resourceUrl)
    {
        // Одно битое событие не должно ронять весь календарь
        var parsed = TryLoad(ics);
        if (parsed is null) yield break;

        // Вхождения берём у календаря целиком, а не у каждого события: только
        // так изменённое вхождение ряда (RECURRENCE-ID) заменяет исходное, а не
        // встаёт рядом с ним вторым блоком.
        // Последовательность ленивая и для правил без даты окончания
        // бесконечная — обрываем её сами по верхней границе окна
        var occurrences = parsed
            .GetOccurrences<CalendarEvent>(new CalDateTime(fromUtc, "UTC"))
            .TakeWhile(o => o.Period.StartTime.AsUtc < toUtc);

        foreach (var occurrence in occurrences)
        {
            if (occurrence.Source is not CalendarEvent component) continue;
            if (string.Equals(component.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase)) continue;

            var allDay = !(component.Start?.HasTime ?? true);
            var period = occurrence.Period;
            var start = period.StartTime.AsUtc;

            // У события на весь день время суток не имеет смысла: это дата.
            // Без такой поправки «весь день 28 июля» приезжает как 28 июля
            // 04:00 по местному времени, а в западных зонах уехало бы на
            // предыдущие сутки.
            if (allDay)
            {
                var date = period.StartTime.Date;
                var localMidnight = new DateTime(date.Year, date.Month, date.Day,
                                                 0, 0, 0, DateTimeKind.Local);
                var length = period.EffectiveEndTime is null
                    ? TimeSpan.FromDays(1)
                    : period.EffectiveEndTime.AsUtc - start;

                yield return ToEvent(component, calendarId, resourceUrl,
                    localMidnight.ToUniversalTime(),
                    localMidnight.Add(length <= TimeSpan.Zero ? TimeSpan.FromDays(1) : length)
                                 .ToUniversalTime());
                continue;
            }

            // EndTime заполнено только когда в календаре стоит DTEND.
            // При DURATION оно пустое, и без EffectiveDuration все события
            // становились часовыми.
            // Длительность считается от начала: месяцы и годы в календарном
            // исчислении зависят от того, откуда отсчитывать
            var end = period.EffectiveEndTime?.AsUtc
                      ?? start + (period.EffectiveDuration?.ToTimeSpan(period.StartTime)
                                  ?? TimeSpan.FromHours(1));

            yield return ToEvent(component, calendarId, resourceUrl, start, end);
        }
    }

    private static Calendar? TryLoad(string ics)
    {
        try
        {
            return Calendar.Load(ics);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static CalEvent ToEvent(
        CalendarEvent e, string calendarId, string? resourceUrl, DateTime startUtc, DateTime endUtc)
    {
        var location = e.Location?.Trim();
        return new CalEvent
        {
            Source = CalendarSource.ICloud,
            CalendarId = calendarId,
            ExternalId = e.Uid ?? Guid.NewGuid().ToString(),
            ResourceUrl = resourceUrl,
            Subject = string.IsNullOrWhiteSpace(e.Summary) ? "(без темы)" : e.Summary,
            StartUtc = startUtc,
            EndUtc = endUtc,
            AllDay = !e.Start?.HasTime ?? false,
            Free = string.Equals(e.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase),
            Location = string.IsNullOrEmpty(location) ? null : location,
            Body = e.Description,
            // Изменённое вхождение правил повтора не несёт, но остаётся частью ряда
            Recurring = e.RecurrenceRules.Count > 0 || e.RecurrenceIdentifier is not null,
            Scheduled = e.Attendees.Count > 0,
            Reminders = ReadReminders(e, endUtc - startUtc),
        };
    }

    /// <summary>
    /// Напоминания события в минутах до начала, раньшие первыми. Совпадающие
    /// схлопываются: два оповещения в одну минуту — это одно уведомление.
    /// </summary>
    internal static IReadOnlyList<int> ReadReminders(CalendarEvent e, TimeSpan length) =>
        e.Alarms.Select(a => ReminderMinutes(a, e, length))
                .OfType<int>()
                .Distinct()
                .OrderDescending()
                .ToList();

    /// <summary>
    /// За сколько минут до начала срабатывает VALARM. ACTION:NONE пропускаем:
    /// так Apple отмечает «без оповещения» на месте удалённого по умолчанию,
    /// напоминанием это не является.
    /// </summary>
    private static int? ReminderMinutes(Alarm alarm, CalendarEvent e, TimeSpan length)
    {
        if (string.Equals(alarm.Action, "NONE", StringComparison.OrdinalIgnoreCase)) return null;
        var trigger = alarm.Trigger;
        if (trigger is null) return null;

        if (trigger.IsRelative && trigger.Duration is { } offset)
        {
            var span = offset.ToTimeSpanUnspecified();
            // Отсчёт от окончания приводим к отсчёту от начала
            if (string.Equals(trigger.Related, "END", StringComparison.OrdinalIgnoreCase)) span += length;
            return (int)Math.Round(-span.TotalMinutes);
        }

        // Точный момент имеет смысл только относительно начала самого события
        if (trigger.DateTime is { } at && e.Start is { } start)
            return (int)Math.Round((start.AsUtc - at.AsUtc).TotalMinutes);
        return null;
    }

    /// <summary>
    /// Привести напоминания к новому набору. Совпадающие с ним остаются как
    /// есть — со своими UID и отметками о просмотре на других устройствах;
    /// лишние убираются, недостающие добавляются. ACTION:NONE не трогаем.
    /// </summary>
    internal static void SetAlarms(CalendarEvent e, IReadOnlyList<int> wanted)
    {
        var length = Length(e);
        var missing = wanted.Distinct().ToList();

        foreach (var alarm in e.Alarms.ToList())
        {
            if (ReminderMinutes(alarm, e, length) is not { } minutes) continue;
            if (!missing.Remove(minutes)) e.Alarms.Remove(alarm);
        }

        foreach (var minutes in missing)
        {
            // UID и X-WR-ALARMUID пишет и Календарь Apple: по ним он узнаёт
            // оповещение, когда его отмечают просмотренным на другом устройстве
            var uid = Guid.NewGuid().ToString().ToUpperInvariant();
            var alarm = new Alarm
            {
                Action = "DISPLAY",
                Description = "Напоминание",
                Trigger = new Trigger(TriggerOffset(minutes)),
            };
            alarm.AddProperty("UID", uid);
            alarm.AddProperty("X-WR-ALARMUID", uid);
            e.Alarms.Add(alarm);
        }
    }

    /// <summary>
    /// Сдвиг оповещения целыми днями и часами, как пишет Календарь Apple:
    /// «-P1D», «-PT2H», «-PT15M». Ноль библиотека записывает как «P0D» —
    /// по RFC 5545 это законная запись.
    /// </summary>
    private static Duration TriggerOffset(int minutes) => minutes switch
    {
        0 => Duration.Zero,
        _ when minutes % 1440 == 0 => Duration.FromDays(-minutes / 1440),
        _ when minutes % 60 == 0 => Duration.FromHours(-minutes / 60),
        _ => Duration.FromMinutes(-minutes),
    };

    /// <summary>Длительность события — для оповещений, отсчитанных от окончания.</summary>
    private static TimeSpan Length(CalendarEvent e)
    {
        if (e.Start is not { } start) return TimeSpan.Zero;
        if (e.End is { } end) return end.AsUtc - start.AsUtc;
        return e.Duration?.ToTimeSpan(start) ?? TimeSpan.Zero;
    }

    /// <summary>
    /// Создать событие: собираем VEVENT и кладём его в календарь отдельным
    /// ресурсом. Участников нет — как и в Exchange, приложение создаёт только
    /// личный блок времени.
    /// </summary>
    /// <param name="reminders">Напоминания в минутах до начала. По умолчанию
    /// их нет, как у события, созданного в Календаре Apple без оповещения.</param>
    public async Task CreateAsync(
        string calendarId, string subject, DateTime startUtc, DateTime endUtc,
        string? location = null, string? body = null,
        IReadOnlyList<int>? reminders = null, CancellationToken ct = default)
    {
        await GetCalendarsAsync(ct);
        if (!_calendarUrls.TryGetValue(calendarId, out var calendarUrl))
            throw new InvalidOperationException($"Календарь {calendarId} не найден");

        var uid = Guid.NewGuid().ToString("N").ToUpperInvariant();
        var item = new CalendarEvent
        {
            Uid = uid,
            Summary = subject,
            Start = new CalDateTime(startUtc, "UTC"),
            End = new CalDateTime(endUtc, "UTC"),
            Location = location ?? "",
            Description = string.IsNullOrEmpty(body) ? null : body,
            Created = new CalDateTime(DateTime.UtcNow, "UTC"),
        };
        if (reminders is not null) SetAlarms(item, reminders);

        var calendar = new Calendar();
        calendar.Events.Add(item);

        var ics = new CalendarSerializer().SerializeToString(calendar)
                  ?? throw new InvalidOperationException("Не удалось собрать событие в формате iCalendar");
        await PutNewAsync(calendarUrl, uid, ics, ct);
    }

    /// <summary>
    /// Создать ряд повторов — для переноса из Exchange. Участников нет, как и
    /// у одиночного события.
    /// </summary>
    public async Task CreateSeriesAsync(string calendarId, EventSeries series, CancellationToken ct = default)
    {
        await GetCalendarsAsync(ct);
        if (!_calendarUrls.TryGetValue(calendarId, out var calendarUrl))
            throw new InvalidOperationException($"Календарь {calendarId} не найден");

        var uid = Guid.NewGuid().ToString("N").ToUpperInvariant();
        await PutNewAsync(calendarUrl, uid, BuildSeries(series, uid, LocalZoneId()), ct);
    }

    /// <summary>
    /// Ряд в формате iCalendar. Время пишется в местной зоне, а не в UTC, как
    /// у одиночного события: правило «по понедельникам» считается в зоне ряда,
    /// и ночная встреча в UTC пришлась бы на соседний день недели.
    /// </summary>
    internal static string BuildSeries(EventSeries series, string uid, string zoneId)
    {
        CalDateTime InZone(DateTime utc) => new CalDateTime(utc, "UTC").ToTimeZone(zoneId);

        var item = new CalendarEvent
        {
            Uid = uid,
            Summary = series.Subject,
            Start = InZone(series.StartUtc),
            End = InZone(series.EndUtc),
            Location = series.Location ?? "",
            Description = string.IsNullOrEmpty(series.Body) ? null : series.Body,
            Created = new CalDateTime(DateTime.UtcNow, "UTC"),
        };
        item.RecurrenceRules.Add(new RecurrencePattern(series.Rule.ToRRule()));
        foreach (var deleted in series.DeletedUtc) item.ExceptionDates.Add(InZone(deleted));
        SetAlarms(item, series.Reminders);

        var calendar = new Calendar();
        calendar.Events.Add(item);
        calendar.AddTimeZone(VTimeZone.FromDateTimeZone(zoneId));

        return new CalendarSerializer().SerializeToString(calendar)
               ?? throw new InvalidOperationException("Не удалось собрать событие в формате iCalendar");
    }

    /// <summary>Часовой пояс системы в формате IANA для iCloud.</summary>
    private static string LocalZoneId()
    {
        var zone = TimeZoneInfo.Local;
        if (zone.HasIanaId) return zone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana)
            ? iana
            : throw new InvalidOperationException($"Неизвестно имя часового пояса «{zone.Id}» для iCloud");
    }

    /// <summary>Прочитать ряд повторов целиком — для переноса в Exchange.</summary>
    public async Task<EventSeries> ReadSeriesAsync(string resourceUrl, CancellationToken ct = default)
    {
        using var read = await _http.GetAsync(resourceUrl, ct);
        if (read.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");
        if (!read.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"iCloud не отдал событие: {(int)read.StatusCode} {read.ReasonPhrase}");

        return ReadSeries(await read.Content.ReadAsStringAsync(ct));
    }

    internal static EventSeries ReadSeries(string ics)
    {
        var calendar = Calendar.Load(ics)
                       ?? throw new InvalidOperationException("Не удалось разобрать событие iCloud");

        if (calendar.Events.Any(e => e.Attendees.Count > 0))
            throw new InvalidOperationException("Встречу с участниками в другой календарь не перенести");

        var master = calendar.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null)
                     ?? throw new InvalidOperationException("В ресурсе iCloud нет основного события");
        if (master.Start is not { HasTime: true } first)
            throw new InvalidOperationException("Ряд на весь день между iCloud и Exchange не переносится");

        // Изменённое вхождение — отдельное событие со своими полями; в Exchange
        // его пришлось бы воссоздавать правкой уже созданного ряда
        if (calendar.Events.Any(e => e.RecurrenceIdentifier is not null))
            throw new InvalidOperationException(
                "В ряду есть изменённые вхождения — такой ряд в Exchange не переносится");
        if (master.RecurrenceRules.Count != 1 || master.RecurrenceDates.GetAllDates().Any())
            throw new NotSupportedException("Такое правило повтора между Exchange и iCloud не переносится");

        var startUtc = first.AsUtc;
        var startLocal = startUtc.ToLocalTime();
        // Правило считается в зоне ряда. Если там другой день, «по вторникам»
        // здесь означало бы другой день недели
        if (first.Date != DateOnly.FromDateTime(startLocal))
            throw new NotSupportedException(
                "Ряд заведён в другом часовом поясе и приходится на другой день — в Exchange не переносится");

        var endUtc = master.End?.AsUtc
                     ?? startUtc + (master.Duration?.ToTimeSpan(first) ?? TimeSpan.FromHours(1));
        var location = master.Location?.Trim();

        return new EventSeries
        {
            Subject = string.IsNullOrWhiteSpace(master.Summary) ? "(без темы)" : master.Summary,
            StartUtc = startUtc,
            EndUtc = endUtc,
            Location = string.IsNullOrEmpty(location) ? null : location,
            Body = string.IsNullOrEmpty(master.Description) ? null : master.Description,
            Rule = SeriesRule.Parse(master.RecurrenceRules[0].ToString() ?? "", startLocal),
            DeletedUtc = master.ExceptionDates.GetAllDates().Select(d => d.AsUtc).ToList(),
            Reminders = ReadReminders(master, endUtc - startUtc),
        };
    }

    /// <summary>Положить новый ресурс в календарь.</summary>
    private async Task PutNewAsync(string calendarUrl, string uid, string ics, CancellationToken ct)
    {
        var url = new Uri(new Uri(calendarUrl), uid + ".ics").ToString();

        using var request = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(ics, Encoding.UTF8),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/calendar") { CharSet = "utf-8" };
        // If-None-Match: * — создаём новый ресурс и не затираем чужой,
        // если идентификатор вдруг совпадёт
        request.Headers.Add("If-None-Match", "*");

        using var response = await _http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"iCloud не создал событие: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>
    /// Изменить событие: читаем ресурс, правим нужное и кладём обратно.
    ///
    /// If-Match не даёт затереть правку, сделанную тем временем на телефоне:
    /// сервер откажет, и лучше показать отказ, чем молча потерять чужое.
    /// </summary>
    public async Task UpdateAsync(
        string resourceUrl, DateTime occurrenceStartUtc, EventEdit edit,
        bool wholeSeries = false, CancellationToken ct = default)
    {
        using var read = await _http.GetAsync(resourceUrl, ct);
        if (read.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");
        if (!read.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"iCloud не отдал событие: {(int)read.StatusCode} {read.ReasonPhrase}");

        var ics = ApplyEdit(await read.Content.ReadAsStringAsync(ct), occurrenceStartUtc, edit, wholeSeries);

        using var request = new HttpRequestMessage(HttpMethod.Put, resourceUrl)
        {
            Content = new StringContent(ics, Encoding.UTF8),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/calendar") { CharSet = "utf-8" };
        if (read.Headers.ETag is { } etag) request.Headers.IfMatch.Add(etag);

        using var response = await _http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            throw new InvalidOperationException(
                "Событие успели изменить в другом месте — открой его заново и повтори правку");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"iCloud не сохранил событие: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>
    /// Правка текста события в формате iCalendar. Вынесена из сетевого кода,
    /// чтобы проверяться без сервера: ошибка здесь портит настоящий календарь.
    ///
    /// Одно вхождение ряда правится не в самом ряду, а отдельным VEVENT с
    /// RECURRENCE-ID — так устроены исключения в iCalendar.
    /// </summary>
    internal static string ApplyEdit(string ics, DateTime occurrenceStartUtc, EventEdit edit, bool wholeSeries)
    {
        var calendar = Calendar.Load(ics)
                       ?? throw new InvalidOperationException("Не удалось разобрать событие iCloud");

        // Участникам сервер Apple разошлёт изменения сам — такое не правим
        if (calendar.Events.Any(e => e.Attendees.Count > 0))
            throw new InvalidOperationException(
                "У события есть участники — в iCloud такое правится только в Календаре Apple");

        var master = calendar.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null)
                     ?? throw new InvalidOperationException("В ресурсе iCloud нет основного события");
        var overrides = calendar.Events.Where(e => e.RecurrenceIdentifier is not null).ToList();
        var recurring = master.RecurrenceRules.Count > 0 || master.RecurrenceDates.GetAllDates().Any();

        if (!recurring)
        {
            Apply(master, edit, edit.StartUtc, edit.EndUtc);
        }
        else if (wholeSeries)
        {
            DateTime? start = null, end = null;
            if (edit.TimeChanged)
            {
                // Сдвиг времени ряда оставил бы исключения висеть на прежних
                // часах: удалённые вхождения вернулись бы, изменённые задвоились
                if (overrides.Count > 0 || master.ExceptionDates.GetAllDates().Any())
                    throw new InvalidOperationException(
                        "У ряда есть изменённые или удалённые вхождения — время всего ряда меняется только в Календаре Apple");

                // Дата ряда — его первое вхождение, её не трогаем: переносим
                // только время суток, в зоне самого ряда
                var picked = InZone(edit.StartUtc!.Value, master.Start!);
                start = new CalDateTime(master.Start!.Date, picked.Time, picked.TzId).AsUtc;
                end = start + (edit.EndUtc!.Value - edit.StartUtc.Value);
            }
            Apply(master, edit, start, end);

            // «Весь ряд» для напоминания значит каждое вхождение, и изменённые
            // тоже: у них свои копии оповещений, и без этого они звенели бы
            // по-старому
            if (edit.Reminders is not null)
                foreach (var item in overrides)
                    Apply(item, new EventEdit { Reminders = edit.Reminders }, null, null);
        }
        else
        {
            // Вхождение могли править раньше — тогда исключение уже есть
            var target = overrides.FirstOrDefault(e => e.Start?.AsUtc == occurrenceStartUtc);
            if (target is null)
            {
                var occurrence = master
                    .GetOccurrences(new CalDateTime(occurrenceStartUtc.AddDays(-1), "UTC"))
                    .TakeWhile(o => o.Period.StartTime.AsUtc <= occurrenceStartUtc)
                    .FirstOrDefault(o => o.Period.StartTime.AsUtc == occurrenceStartUtc)
                    ?? throw new InvalidOperationException("Вхождение не найдено в ряду — обнови календарь и повтори");

                // Копия несёт всё, что было у ряда: напоминания, место, служебные поля
                target = master.Copy<CalendarEvent>()
                         ?? throw new InvalidOperationException("Не удалось создать исключение ряда");
                target.RecurrenceRules.Clear();
                target.ExceptionRules.Clear();
                target.Properties.Remove("EXDATE");
                target.Properties.Remove("RDATE");
                target.RecurrenceIdentifier = new RecurrenceIdentifier(occurrence.Period.StartTime, null);

                // Копия унаследовала начало ряда — ставим время самого вхождения
                var length = occurrence.Period.EffectiveDuration?.ToTimeSpan(occurrence.Period.StartTime)
                             ?? TimeSpan.FromHours(1);
                SetTime(target, occurrenceStartUtc, occurrenceStartUtc + length);
                calendar.Events.Add(target);
            }
            Apply(target, edit, edit.StartUtc, edit.EndUtc);
        }

        return new CalendarSerializer().SerializeToString(calendar)
               ?? throw new InvalidOperationException("Не удалось собрать событие в формате iCalendar");
    }

    private static void Apply(CalendarEvent e, EventEdit edit, DateTime? startUtc, DateTime? endUtc)
    {
        if (edit.Subject is not null) e.Summary = edit.Subject;
        if (edit.Body is not null) e.Description = edit.Body.Length == 0 ? null : edit.Body;
        if (startUtc is not null && endUtc is not null) SetTime(e, startUtc.Value, endUtc.Value);
        if (edit.Reminders is not null) SetAlarms(e, edit.Reminders);

        var now = new CalDateTime(DateTime.UtcNow, "UTC");
        e.Sequence++;
        e.LastModified = now;
        e.DtStamp = now;
    }

    /// <summary>
    /// Зону события сохраняем: «10:00 по Москве» должно остаться московским
    /// временем и после правки.
    /// </summary>
    private static void SetTime(CalendarEvent e, DateTime startUtc, DateTime endUtc)
    {
        var like = e.Start!;
        // DTEND и DURATION вместе недопустимы — библиотека бросает исключение
        // даже на присваивании пустого значения, поэтому сначала проверяем
        if (e.Duration is not null) e.Duration = null;
        e.Start = InZone(startUtc, like);
        e.End = InZone(endUtc, like);
    }

    /// <summary>Момент в той же зоне, что и образец; у «плавающего» времени зоны нет.</summary>
    private static CalDateTime InZone(DateTime utc, CalDateTime like)
    {
        if (like.TzId is not null) return new CalDateTime(utc, "UTC").ToTimeZone(like.TzId);

        var local = utc.ToLocalTime();
        return new CalDateTime(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local), null);
    }

    /// <summary>
    /// Перенести событие в другой календарь iCloud. Именно перенос, а не
    /// «создать и удалить»: UID в пределах учётной записи уникален, и вторую
    /// копию сервер не примет. Ряд повторов переезжает целиком.
    /// </summary>
    public async Task MoveAsync(string resourceUrl, string calendarId, CancellationToken ct = default)
    {
        await GetCalendarsAsync(ct);
        if (!_calendarUrls.TryGetValue(calendarId, out var calendarUrl))
            throw new InvalidOperationException($"Календарь {calendarId} не найден");

        var fileName = new Uri(resourceUrl).Segments[^1];
        var destination = new Uri(new Uri(calendarUrl), fileName).ToString();

        using var request = new HttpRequestMessage(new HttpMethod("MOVE"), resourceUrl);
        request.Headers.Add("Destination", destination);
        request.Headers.Add("Overwrite", "F");

        using var response = await _http.SendAsync(request, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"iCloud не перенёс событие: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>
    /// Удалить событие по адресу его ресурса. iCloud кладёт удалённое в
    /// «Недавно удалённые», так что действие тоже поправимо.
    /// </summary>
    public async Task DeleteAsync(string resourceUrl, CancellationToken ct = default)
    {
        using var response = await _http.DeleteAsync(resourceUrl, ct);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new SourceAuthException("iCloud не принял пароль приложения");

        // Уже удалённое считаем успехом: результат тот же
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            throw new HttpRequestException(
                $"iCloud не удалил событие: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>iCloud отдаёт цвет как #RRGGBBAA — альфа нам не нужна.</summary>
    internal static string NormalizeColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "#8e8e93";
        var hex = value.Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        return hex.Length >= 7 ? hex[..7] : "#8e8e93";
    }

    private async Task<string?> PropFindHrefAsync(
        string url, string body, string depth, XName property, CancellationToken ct)
    {
        var doc = await PropFindAsync(url, body, depth, ct);
        return doc.Descendants(property).Descendants(Dav + "href").FirstOrDefault()?.Value;
    }

    private Task<XDocument> PropFindAsync(string url, string body, string depth, CancellationToken ct) =>
        SendAsync(url, "PROPFIND", body, depth, ct);

    /// <summary>
    /// Запрос на чтение с повторами. Повторяются только сбои самого сервера
    /// и сети: отказ входа повтором не лечится, а 4xx означает ошибку запроса.
    /// </summary>
    private async Task<XDocument> SendAsync(
        string url, string method, string body, string depth, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Первые две попытки быстро освобождают зависшее соединение.
            // Последней оставляем все 30 секунд HttpClient для большого REPORT.
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (attempt < RetryDelays.Length) read.CancelAfter(QuickReadTimeout);
            var warmUp = Task.CompletedTask;
            try
            {
                return await SendOnceAsync(url, method, body, depth, read.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < RetryDelays.Length)
            {
                Log.Info($"iCloud: таймаут {method}, повтор {attempt + 1} через {RetryDelays[attempt].TotalSeconds:F0} с");
                warmUp = ICloudConnector.WarmUpAsync(_probe, new Uri(new Uri(url), "/"), RetryDelays[attempt], ct);
            }
            catch (HttpRequestException e) when (attempt < RetryDelays.Length && IsTransient(e))
            {
                Log.Debug($"iCloud: {method} {new Uri(url).Host} сорвался ({e.Message}), "
                          + $"повтор {attempt + 1} через {RetryDelays[attempt].TotalSeconds:F0} с");
            }
            await Task.WhenAll(Task.Delay(RetryDelays[attempt], ct), warmUp);
        }
    }

    /// <summary>Сбой, который проходит сам: 5xx или обрыв соединения без ответа.</summary>
    internal static bool IsTransient(HttpRequestException e) =>
        e.StatusCode is null || (int)e.StatusCode >= 500;

    private async Task<XDocument> SendOnceAsync(
        string url, string method, string body, string depth, CancellationToken ct)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml"),
            };
            request.Headers.Add("Depth", depth);

            using var response = await _http.SendAsync(request, ct);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
            {
                var location = response.Headers.Location;
                url = location.IsAbsoluteUri ? location.ToString() : new Uri(new Uri(url), location).ToString();
                continue;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                // 401 у iCloud бывает и при верном пароле — без подробностей
                // ответа одно от другого не отличить
                var text = await response.Content.ReadAsStringAsync(ct);
                Log.Debug(
                    $"iCloud 401 на {method} {new Uri(url).Host}, шаг {hop}, "
                    + $"WWW-Authenticate: {response.Headers.WwwAuthenticate}, "
                    + $"заголовки: {string.Join("; ", response.Headers.Where(h => h.Key.StartsWith("X-", StringComparison.OrdinalIgnoreCase)).Select(h => $"{h.Key}={string.Join(",", h.Value)}"))}, "
                    + $"тело: {(text.Length > 300 ? text[..300] : text)}");
                throw new SourceAuthException("iCloud не принял пароль приложения");
            }

            if ((int)response.StatusCode != 207)
                throw new HttpRequestException(
                    $"CalDAV ответил {(int)response.StatusCode} на {method} {url}", null, response.StatusCode);

            return XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        // Петля перенаправлений повтором не лечится, поэтому не HttpRequestException
        throw new InvalidOperationException("CalDAV: слишком много перенаправлений");
    }

    public void Dispose()
    {
        _probe.Dispose();
        _http.Dispose();
    }
}
