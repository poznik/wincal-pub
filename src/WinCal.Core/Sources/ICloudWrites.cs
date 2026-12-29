using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Serialization;

using WinCal.Core.Model;

namespace WinCal.Core.Sources;

public sealed partial class ICloudSource
{
    private sealed record Resource(Uri Url, EntityTagHeaderValue Tag, Calendar Calendar, string Text,
        IReadOnlyDictionary<string, Collection> Collections);

    private static InvalidOperationException Conflict() =>
        new("Событие изменилось или сервер не подтвердил его версию. Обнови календарь и повтори действие");

    private static EntityTagHeaderValue RequireTag(string? revision) =>
        EntityTagHeaderValue.TryParse(revision, out var tag) && !tag.IsWeak && tag.Tag != "*"
            ? tag : throw Conflict();

    private static Collection RequireCollection(IReadOnlyDictionary<string, Collection> collections, string id,
        Func<CalendarInfo, bool> allowed) =>
        collections.TryGetValue(id, out var calendar) && allowed(calendar.Info)
            ? calendar : throw new InvalidOperationException("У календаря iCloud нет прав на это действие");

    // Учитываем изменения до открытия формы, во время редактирования и между
    // GET и записью. Если ETag не был выдан или уже другой, затереть данные нельзя.
    private async Task<Resource> ReadCurrentAsync(CalEvent target, bool edit, bool delete, CancellationToken ct)
    {
        if (target.Source != CalendarSource.ICloud || !target.CanDelete || target.ResourceUrl is null)
            throw new InvalidOperationException("Это событие iCloud нельзя изменять");
        var url = Trusted(new Uri(target.ResourceUrl));
        var tag = RequireTag(target.Revision);
        var collections = await CollectionsAsync(refresh: true, ct).ConfigureAwait(false);
        var source = RequireCollection(collections, target.CalendarId, c => (!edit || c.CanEdit) && (!delete || c.CanDelete));
        if (new Uri(url, ".").AbsolutePath != source.Url.AbsolutePath.TrimEnd('/') + "/" ||
            url.AbsolutePath.EndsWith('/')) throw Conflict();

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.IfMatch.Add(tag);
        using var response = await SendAuthorizedAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound) throw Conflict();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException($"iCloud не отдал событие ({(int)response.StatusCode})");
        if (!tag.Equals(response.Headers.ETag)) throw Conflict();

        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var calendar = LoadResource(text);
        if (calendar.Events.Any(e => e.Attendees.Count > 0))
            throw new InvalidOperationException("Встречу iCloud с участниками можно менять только в Календаре Apple");
        if (calendar.Events.Any(e => e.Uid != target.ExternalId) ||
            calendar.Events.Count(e => e.RecurrenceIdentifier is null) != 1 ||
            calendar.Events.Any(IsSeries) != target.Recurring) throw Conflict();
        return new Resource(url, tag, calendar, text, collections);
    }

    private async Task<EntityTagHeaderValue?> WriteAsync(HttpMethod method, Uri url, EntityTagHeaderValue? expected,
        CancellationToken ct, string? ics = null, Uri? destination = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (expected is not null) request.Headers.IfMatch.Add(expected);
        else request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        if (destination is not null)
        {
            request.Headers.Add("Destination", Trusted(destination).AbsoluteUri);
            request.Headers.Add("Overwrite", "F");
        }
        if (ics is not null) request.Content = new StringContent(ics, Encoding.UTF8, "text/calendar");

        // Не повторяем изменение при таймауте, в том числе если ответ потерялся уже после записи.
        using var response = await SendAuthorizedAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed) throw Conflict();
        if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
            throw new InvalidOperationException($"iCloud отклонил изменение ({(int)response.StatusCode}). Обнови календари.");
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.NoContent))
            throw new HttpRequestException($"iCloud не подтвердил изменение ({(int)response.StatusCode})", null, response.StatusCode);
        return response.Headers.ETag;
    }

    public async Task DeleteEventAsync(CalEvent target, bool? wholeSeries, CancellationToken ct = default)
    {
        if (target.Recurring && wholeSeries is null)
            throw new InvalidOperationException("Укажи, удалить выбранную встречу или весь ряд");
        var one = target.Recurring && wholeSeries == false;
        var current = await ReadCurrentAsync(target, edit: one, delete: true, ct).ConfigureAwait(false);
        if (one)
        {
            var text = ExcludeOccurrence(current.Calendar, target.StartUtc);
            await WriteAsync(HttpMethod.Put, current.Url, current.Tag, ct, text).ConfigureAwait(false);
        }
        else await WriteAsync(HttpMethod.Delete, current.Url, current.Tag, ct).ConfigureAwait(false);
    }

    private static void CheckEdit(CalEvent target, EventEdit edit)
    {
        if (!target.CanEdit || edit.Attendees is not null)
            throw new InvalidOperationException("Это событие iCloud нельзя править в WinCal");
    }

    public async Task UpdateEventAsync(CalEvent target, EventEdit edit, bool wholeSeries, CancellationToken ct = default)
    {
        CheckEdit(target, edit);
        var current = await ReadCurrentAsync(target, edit: true, delete: false, ct).ConfigureAwait(false);
        var text = ApplyEdit(current.Calendar, target.StartUtc, edit, wholeSeries);
        await WriteAsync(HttpMethod.Put, current.Url, current.Tag, ct, text).ConfigureAwait(false);
    }

    private async Task MoveCurrentAsync(Resource current, Collection destination, string? text, CancellationToken ct)
    {
        var to = new Uri(destination.Url, current.Url.Segments[^1]);
        var tag = current.Tag;
        if (text is not null)
            tag = await WriteAsync(HttpMethod.Put, current.Url, current.Tag, ct, text).ConfigureAwait(false);
        try
        {
            await WriteAsync(new HttpMethod("MOVE"), current.Url, RequireTag(tag?.ToString()), ct,
                destination: to).ConfigureAwait(false);
        }
        catch (Exception ex) when (text is not null)
        {
            throw new TransferIncompleteException(
                "Изменения сохранены. Перенос в другой календарь не подтверждён. Обнови календари", inner: ex);
        }
    }

    public Task<string> CreateAsync(string calendarId, string subject, DateTime startUtc, DateTime endUtc,
        string? location = null, string? body = null, IReadOnlyList<int>? reminders = null,
        CancellationToken ct = default) =>
        CreateTransferAsync(calendarId, new EventSeries
        {
            Subject = subject, StartUtc = startUtc, EndUtc = endUtc, Location = location, Body = body,
            Reminders = reminders ?? [],
        }, ct);

    internal async Task<string> CreateTransferAsync(string calendarId, EventSeries series, CancellationToken ct = default)
    {
        var write = await PrepareCreateAsync(calendarId, series, ct).ConfigureAwait(false);
        return await write(ct).ConfigureAwait(false);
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
            Class = series.Private ? "PRIVATE" : "PUBLIC",
            Transparency = series.Free ? "TRANSPARENT" : "OPAQUE",
        };
        if (series.Rule is not null)
            item.RecurrenceRules.Add(new RecurrencePattern(series.Rule.Checked().ToRRule()));
        foreach (var deleted in series.DeletedUtc) item.ExceptionDates.Add(InZone(deleted));
        SetAlarms(item, series.Reminders);

        var calendar = new Calendar();
        calendar.Events.Add(item);
        if (zoneId != "UTC") calendar.AddTimeZone(VTimeZone.FromDateTimeZone(zoneId));

        return new CalendarSerializer().SerializeToString(calendar)
               ?? throw new InvalidOperationException("Не удалось собрать событие в формате iCalendar");
    }

    /// <summary>Часовой пояс системы в формате IANA для iCloud.</summary>
    internal static string LocalZoneId()
    {
        var zone = TimeZoneInfo.Local;
        if (zone.HasIanaId) return zone.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana)
            ? iana
            : throw new InvalidOperationException("Не удалось определить часовой пояс для iCloud");
    }

    public async Task<EventSeries> ReadTransferAsync(CalEvent target, CancellationToken ct = default) =>
        (await ReadForExchangeAsync(target, ct).ConfigureAwait(false)).Series;

    internal static EventSeries ReadSeries(string ics) => ToTransfer(LoadResource(ics));

    private static EventSeries ToTransfer(Calendar calendar)
    {
        if (calendar.Events.Any(e => e.Attendees.Count > 0))
            throw new InvalidOperationException("Встречу с участниками в другой календарь не перенести");
        if (calendar.Events.Count != 1 || calendar.Events.First() is not { RecurrenceIdentifier: null } master)
            throw new InvalidOperationException("Ряд с изменёнными вхождениями в Exchange не переносится");
        if (master.Start is not { HasTime: true } first)
            throw new InvalidOperationException("Событие на весь день между iCloud и Exchange не переносится");
        if (master.RecurrenceRules.Count > 1 || master.Properties.ContainsKey("RDATE") || master.ExceptionRules.Count > 0)
            throw new NotSupportedException("Такое правило повтора между Exchange и iCloud не переносится");
        if (!string.IsNullOrEmpty(master.Class) &&
            !string.Equals(master.Class, "PUBLIC", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(master.Class, "PRIVATE", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("Уровень приватности события не сохранится при переносе");
        if (master.Attachments.Count > 0 || master.Url is not null || master.Categories.Count > 0 ||
            master.GeographicLocation is not null || master.Comments.Count > 0 || master.Organizer is not null ||
            master.Properties.ContainsKey("X-APPLE-STRUCTURED-LOCATION") ||
            master.Properties.ContainsKey("CONFERENCE") || master.Properties.ContainsKey("X-ALT-DESC") ||
            master.Properties.ContainsKey("RELATED-TO") || master.Properties.ContainsKey("CONTACT"))
            throw new NotSupportedException("У события есть дополнительные данные, которые Exchange не сохранит");

        var startUtc = MomentUtc(first);
        var startLocal = startUtc.ToLocalTime();
        SeriesRule? rule = null;
        if (master.RecurrenceRules.Count == 1)
        {
            if (first.Date != DateOnly.FromDateTime(startLocal))
                throw new NotSupportedException("День повтора в исходном часовом поясе отличается от местного");
            rule = SeriesRule.Parse(master.RecurrenceRules[0].ToString() ?? "", startLocal);
        }

        var endUtc = master.End is { } end ? MomentUtc(end)
            : startUtc + (master.Duration?.ToTimeSpan(first) ?? TimeSpan.FromHours(1));
        var reminders = ReadReminders(master, endUtc - startUtc);
        if (master.Alarms.Count(a => !string.Equals(a.Action, "NONE", StringComparison.OrdinalIgnoreCase)) > 1 ||
            reminders.Any(m => m < 0) || master.Alarms.Any(a =>
            !string.Equals(a.Action, "NONE", StringComparison.OrdinalIgnoreCase) &&
            (!string.Equals(a.Action, "DISPLAY", StringComparison.OrdinalIgnoreCase) || a.Repeat != 0 ||
             a.Trigger is not { IsRelative: true, Duration: { } offset } ||
             offset.ToTimeSpanUnspecified().TotalMinutes % 1 != 0 ||
             string.Equals(a.Trigger.Related, "END", StringComparison.OrdinalIgnoreCase))))
            throw new NotSupportedException("Напоминания события нельзя точно перенести в Exchange");

        var series = new EventSeries
        {
            Subject = master.Summary ?? "",
            StartUtc = startUtc,
            EndUtc = endUtc,
            Location = master.Location,
            Body = master.Description,
            Rule = rule,
            DeletedUtc = master.ExceptionDates.GetAllDates().Select(MomentUtc).ToList(),
            Reminders = reminders,
            Private = IsPrivate(master),
            Free = IsFree(master),
            SourceZone = ZoneLabel(first),
        };
        // В Exchange ряд создаётся с фиксированным смещением первого дня.
        if (rule is not null)
            TransferZone.Check(series, first.TzId is null ? TimeZoneInfo.Local : TimeZoneInfo.FindSystemTimeZoneById(first.TzId));
        return series;
    }
}
