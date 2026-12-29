using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using Ical.Net.Serialization;

using WinCal.Core.Model;

namespace WinCal.Core.Sources;

public sealed partial class ICloudSource
{
    private static readonly EvaluationOptions Limits = new() { MaxUnmatchedIncrementsLimit = 10_000 };

    private static InvalidDataException TooMany() =>
        new("Слишком много повторов iCloud. Полнота календаря не подтверждена");

    // Время без TZID означает часы компьютера. Для дат VALUE=DATE используем
    // местную полночь каждой границы отдельно, включая дни перехода на летнее время.
    private static DateTime MomentUtc(CalDateTime date) =>
        date.IsFloating || !date.HasTime
            ? DateTime.SpecifyKind(date.Value, DateTimeKind.Local).ToUniversalTime()
            : date.AsUtc;

    private static bool IsSeries(CalendarEvent e) =>
        e.RecurrenceRules.Count > 0 || e.RecurrenceIdentifier is not null || e.Properties.ContainsKey("RDATE");

    private static bool IsPrivate(CalendarEvent e) =>
        string.Equals(e.Class, "PRIVATE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(e.Class, "CONFIDENTIAL", StringComparison.OrdinalIgnoreCase);

    private static bool IsFree(CalendarEvent e) =>
        string.Equals(e.Transparency, "TRANSPARENT", StringComparison.OrdinalIgnoreCase);

    private static Calendar LoadResource(string ics)
    {
        var calendar = TryLoad(ics);
        if (calendar is null || calendar.Events.Count == 0 ||
            calendar.Events.Any(e => string.IsNullOrWhiteSpace(e.Uid) || e.Start is null &&
                !string.Equals(e.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase))) throw Incomplete();
        return calendar;
    }

    internal static IEnumerable<CalEvent> Parse(
        string ics, string calendarId, DateTime fromUtc, DateTime toUtc, string? resourceUrl,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var parsed = TryLoad(ics);
        return parsed is null ? [] : Expand(parsed, calendarId, fromUtc, toUtc, resourceUrl, null, ct);
    }

    private static IEnumerable<CalEvent> Expand(
        Calendar parsed, string calendarId, DateTime fromUtc, DateTime toUtc, string? resourceUrl, string? revision,
        CancellationToken ct, Action<CalEvent>? cancelled = null)
    {
        // Учитываем исключения внутри календаря. Библиотека принимает границы
        // в UTC, её сравнение для плавающего времени смещено относительно нашего.
        var lower = new CalDateTime(fromUtc.AddDays(-1), "UTC");
        var upper = toUtc.AddDays(1);
        var count = 0;
        var scheduled = parsed.Events.Where(e => e.Attendees.Count > 0).Select(e => e.Uid).ToHashSet();
        var hidden = parsed.Events.Where(IsPrivate).Select(e => e.Uid).ToHashSet();
        CalendarEvent? previous = null;
        var links = MeetingLinks.Sources.Empty;
        SearchPeople? people = null;
        foreach (var occurrence in parsed.GetOccurrences<CalendarEvent>(lower, Limits))
        {
            ct.ThrowIfCancellationRequested();
            var period = occurrence.Period;
            if (period.StartTime.AsUtc >= upper) yield break;
            if (++count > 10_000) throw TooMany();
            if (occurrence.Source is not CalendarEvent e) continue;

            var start = MomentUtc(period.StartTime);
            if (Cancelled(e))
            {
                // У отменённого мастера DTSTART часто давно за пределами окна.
                // Берём каждую реально развёрнутую дату с учётом исключений.
                if (cancelled != null && e.RecurrenceIdentifier == null && IsSeries(e)
                    && start >= fromUtc && start < toUtc && !string.IsNullOrEmpty(e.Uid))
                    cancelled(Cancellation(e, calendarId, start, period.StartTime.HasTime));
                continue;
            }
            var end = period.EffectiveEndTime is { } stop ? MomentUtc(stop)
                : start + (period.EffectiveDuration?.ToTimeSpan(period.StartTime) ?? TimeSpan.FromHours(1));
            if (e.Start?.HasTime == false && end <= start)
                end = start.ToLocalTime().AddDays(1).ToUniversalTime();
            if (start >= toUtc || end <= fromUtc) continue;
            // Сотня дат ряда обычно ссылается на один VEVENT. У исключения
            // с другим описанием или местом могут быть собственные ссылки.
            if (!ReferenceEquals(previous, e))
            {
                previous = e;
                links = MeetingLinks.Collect([e.Location, e.Url?.OriginalString, e.Description]);
                people = ReadPeople(e);
            }
            yield return ToEvent(e, calendarId, resourceUrl, start, end, revision,
                scheduled.Contains(e.Uid), hidden.Contains(e.Uid), links, people);
        }
    }

    // У отменённого вхождения может не быть DTSTART. В этом случае достаточно
    // RECURRENCE-ID. Не пытаемся вывести отмену из отсутствия ресурса в REPORT.
    private static void ReadCancellations(Calendar calendar, string calendarId, DateTime fromUtc, DateTime toUtc,
        Action<CalEvent> notify, CancellationToken ct)
    {
        foreach (var e in calendar.Events.Where(Cancelled))
        {
            ct.ThrowIfCancellationRequested();
            if (e.RecurrenceIdentifier == null && IsSeries(e)) continue;
            var date = e.RecurrenceIdentifier?.StartTime ?? e.Start;
            if (date == null || string.IsNullOrEmpty(e.Uid)) continue;
            var start = MomentUtc(date);
            if (start < fromUtc || start >= toUtc) continue;
            notify(Cancellation(e, calendarId, start, date.HasTime));
        }
    }

    private static CalEvent Cancellation(CalendarEvent e, string calendarId, DateTime start, bool timed) => new()
    {
        Source = CalendarSource.ICloud, CalendarId = calendarId, ExternalId = e.Uid!, SeriesUid = e.Uid,
        Recurring = IsSeries(e), OriginalStartUtc = IsSeries(e) ? start : null,
        StartUtc = start, EndUtc = start, Subject = "", AllDay = !timed, Private = IsPrivate(e),
    };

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

    // У Apple адрес бывает параметром EMAIL, а значением — urn:uuid.
    // Не индексируем служебные URI, не разрешаем их и не переходим по ним.
    private static SearchPeople? ReadPeople(CalendarEvent e)
    {
        var host = e.Properties["ORGANIZER"];
        if (host == null && e.Attendees.Count == 0) return null;
        static string? Address(Uri? value, IParameterCollection parameters)
        {
            var address = parameters.Get("EMAIL")?.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(address) && value is { IsAbsoluteUri: true, Scheme: "mailto" })
            {
                var mail = value.OriginalString["mailto:".Length..];
                var end = mail.IndexOfAny(['?', '#']);
                address = Uri.UnescapeDataString(end >= 0 ? mail[..end] : mail);
            }
            return System.Net.Mail.MailAddress.TryCreate(address, out var parsed) ? parsed.Address : null;
        }

        var organizer = e.Organizer;
        var guests = new System.Text.StringBuilder();
        // У ATTENDEE со значением urn:uuid Ical.Net может оставить Value
        // пустым. Параметры CN и EMAIL по-прежнему есть у свойства.
        foreach (var property in e.Properties.AllOf("ATTENDEE"))
        {
            var guest = property.Value as Ical.Net.DataTypes.Attendee;
            var name = guest?.CommonName ?? property.Parameters.Get("CN");
            if (!string.IsNullOrWhiteSpace(name)) guests.AppendLine(name);
            if (Address(guest?.Value, property.Parameters) is { } email) guests.AppendLine(email);
        }
        return new((organizer?.CommonName ?? host?.Parameters.Get("CN"))?.Trim(),
            host == null ? null : Address(organizer?.Value, host.Parameters), guests.ToString());
    }

    private static CalEvent ToEvent(
        CalendarEvent e, string calendarId, string? resourceUrl, DateTime startUtc, DateTime endUtc,
        string? revision, bool scheduled, bool isPrivate, MeetingLinks.Sources links, SearchPeople? people)
    {
        var location = e.Location?.Trim();
        return new CalEvent
        {
            Source = CalendarSource.ICloud,
            CalendarId = calendarId,
            ExternalId = e.Uid ?? throw Incomplete(),
            SeriesUid = e.Uid,
            OriginalStartUtc = e.RecurrenceIdentifier?.StartTime is { } original
                ? MomentUtc(original) : IsSeries(e) ? startUtc : null,
            Revision = revision,
            Scheduled = scheduled,
            Private = isPrivate,
            ResourceUrl = resourceUrl,
            Subject = string.IsNullOrWhiteSpace(e.Summary) ? "(без темы)" : e.Summary,
            StartUtc = startUtc,
            EndUtc = endUtc,
            AllDay = !e.Start?.HasTime ?? false,
            Free = IsFree(e),
            Location = string.IsNullOrEmpty(location) ? null : location,
            LinkSources = links,
            JoinUrl = links.JoinUrl,
            Body = e.Description,
            SearchPeople = people,
            // Изменённое вхождение правил повтора не несёт, но остаётся частью ряда
            Recurring = IsSeries(e),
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
            return (int)Math.Round((MomentUtc(start) - MomentUtc(at)).TotalMinutes);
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
        if (e.End is { } end) return MomentUtc(end) - MomentUtc(start);
        return e.Duration?.ToTimeSpan(start) ?? TimeSpan.Zero;
    }

    /// <summary>
    /// Правка текста события в формате iCalendar. Вынесена из сетевого кода,
    /// чтобы проверяться без сервера: ошибка здесь портит настоящий календарь.
    ///
    /// Одно вхождение ряда правится не в самом ряду, а отдельным VEVENT с
    /// RECURRENCE-ID — так устроены исключения в iCalendar.
    /// </summary>
    internal static string ApplyEdit(string ics, DateTime occurrenceStartUtc, EventEdit edit, bool wholeSeries) =>
        ApplyEdit(LoadResource(ics), occurrenceStartUtc, edit, wholeSeries);

    private static string ApplyEdit(Calendar calendar, DateTime occurrenceStartUtc, EventEdit edit, bool wholeSeries)
    {
        // Участникам сервер Apple разошлёт изменения сам — такое не правим
        if (calendar.Events.Any(e => e.Attendees.Count > 0))
            throw new InvalidOperationException(
                "У события есть участники — в iCloud такое правится только в Календаре Apple");

        var master = calendar.Events.FirstOrDefault(e => e.RecurrenceIdentifier is null)
                     ?? throw new InvalidOperationException("В ресурсе iCloud нет основного события");
        var overrides = calendar.Events.Where(e => e.RecurrenceIdentifier is not null).ToList();
        var recurring = IsSeries(master);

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
                if (overrides.Count > 0 || master.ExceptionDates.GetAllDates().Any() || master.Properties.ContainsKey("RDATE"))
                    throw new InvalidOperationException(
                        "У ряда есть изменённые или удалённые вхождения — время всего ряда меняется только в Календаре Apple");

                // Дата ряда — его первое вхождение, её не трогаем: переносим
                // только время суток, в зоне самого ряда
                var picked = InZone(edit.StartUtc!.Value, master.Start!);
                start = MomentUtc(new CalDateTime(master.Start!.Date, picked.Time, picked.TzId));
                end = start + (edit.EndUtc!.Value - edit.StartUtc.Value);
            }
            Apply(master, edit, start, end);

            // У исключений собственные копии текста и оповещений. Меняем только
            // те поля, для которых явно выбрано действие «Весь ряд».
            foreach (var item in overrides) Apply(item, edit, null, null);
        }
        else
        {
            // Вхождение могли править раньше — тогда исключение уже есть
            var target = overrides.SingleOrDefault(e => e.Start is { } date && MomentUtc(date) == occurrenceStartUtc);
            if (target is null)
            {
                var occurrence = FindOccurrence(calendar, occurrenceStartUtc);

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

    // RECURRENCE-ID у перенесённого вхождения относится к исходному моменту.
    // Если две встречи совпали по новому времени, нельзя угадывать нужную.
    private static Occurrence FindOccurrence(Calendar calendar, DateTime startUtc)
    {
        var lower = new CalDateTime(startUtc.AddDays(-1), "UTC");
        var upper = startUtc.AddDays(1);
        Occurrence? match = null;
        var count = 0;
        foreach (var item in calendar.GetOccurrences<CalendarEvent>(lower, Limits))
        {
            if (item.Period.StartTime.AsUtc > upper) break;
            if (++count > 10_000) throw TooMany();
            if (MomentUtc(item.Period.StartTime) != startUtc) continue;
            if (match is not null) throw Conflict();
            match = item;
        }
        return match ?? throw new InvalidOperationException("Не удалось однозначно определить вхождение ряда. Обнови календарь");
    }

    private static string ExcludeOccurrence(Calendar calendar, DateTime startUtc)
    {
        var master = calendar.Events.Single(e => e.RecurrenceIdentifier is null);
        var occurrence = FindOccurrence(calendar, startUtc);
        var original = occurrence.Period.StartTime;
        if (occurrence.Source is CalendarEvent { RecurrenceIdentifier: { } id } changed)
        {
            if (id.Range != RecurrenceRange.ThisInstance)
                throw new InvalidOperationException("Исключение меняет следующие даты ряда. Удали встречу в Календаре Apple");
            original = id.StartTime;
            // Сравнение VEVENT в Ical.Net идёт по UID. У всего ряда один UID,
            // поэтому Remove(changed) мог бы удалить мастер вместо исключения.
            var index = calendar.Children.ToList().FindIndex(c => ReferenceEquals(c, changed));
            if (index < 0 || calendar.Children is not IList<ICalendarObject> children) throw Conflict();
            children.RemoveAt(index);
        }
        if (!master.ExceptionDates.GetAllDates().Any(d => MomentUtc(d) == MomentUtc(original)))
            master.ExceptionDates.Add(original);
        Apply(master, new EventEdit(), null, null);
        return new CalendarSerializer().SerializeToString(calendar) ?? throw Incomplete();
    }
}
