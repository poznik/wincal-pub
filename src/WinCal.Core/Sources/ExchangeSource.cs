using System.Text.RegularExpressions;

using Microsoft.Exchange.WebServices.Data;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;

// В namespace EWS есть свои классы Task (задача Outlook) и Attendee —
// без алиасов эти имена становятся неоднозначными.
using Task = System.Threading.Tasks.Task;
using ModelAttendee = WinCal.Core.Model.Attendee;

namespace WinCal.Core.Sources;

/// <summary>
/// Календарь Exchange через EWS. Адрес сервера задаётся в настройках.
/// </summary>
public sealed partial class ExchangeSource(ExchangeOptions options) : ICalendarSource
{
    /// <summary>Exchange не отдаёт цвет календаря — назначаем сами.</summary>
    public const string CalendarColor = "#2b9cf5";

    private const string CalendarId = "exchange:calendar";

    private ExchangeService? _service;

    public CalendarSource Kind => CalendarSource.Exchange;

    private ExchangeService Service => _service ??= new ExchangeService(ExchangeVersion.Exchange2013_SP1)
    {
        Credentials = new WebCredentials(options.UserName, options.Password),
        UseDefaultCredentials = false,
        Url = new Uri($"https://{options.Server}/EWS/Exchange.asmx"),
        Timeout = 30_000,
    };

    /// <summary>
    /// У папки просим только имя. Набор по умолчанию — «все свойства первого
    /// класса», а их состав определяет сервер, и присланное сверх нашей схемы
    /// роняет разбор ответа (подробности — у поиска событий ниже).
    /// </summary>
    private static readonly PropertySet FolderName =
        new(BasePropertySet.IdOnly, FolderSchema.DisplayName);

    /// <summary>Поиску нужны только идентификаторы: свойства грузим следом пачками.</summary>
    private static readonly PropertySet IdsOnly = new(BasePropertySet.IdOnly);

    public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        var folder = await Guarded(() => CalendarFolder.Bind(Service, WellKnownFolderName.Calendar, FolderName));
        return
        [
            new CalendarInfo
            {
                Id = CalendarId,
                Source = CalendarSource.Exchange,
                Name = folder.DisplayName ?? "Calendar",
                Color = CalendarColor,
            }
        ];
    }

    public async Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
    {
        var folder = await Guarded(() => CalendarFolder.Bind(Service, WellKnownFolderName.Calendar, FolderName));

        // CalendarView сам разворачивает повторы — отдельной работы не требует.
        //
        // PropertySet обязателен. Без него поиск просит «все свойства первого
        // класса», и сервер отдаёт их по своей схеме: Exchange 2019 кладёт в
        // ответ Mentions, которого нет в схеме Exchange2013_SP1, и клиент
        // не может разобрать ответ.
        var view = new CalendarView(fromUtc.ToLocalTime(), toUtc.ToLocalTime())
        {
            MaxItemsReturned = 500,
            PropertySet = IdsOnly,
        };
        var found = await Guarded(() => folder.FindAppointments(view));

        var props = new PropertySet(
            BasePropertySet.IdOnly,
            AppointmentSchema.Subject, AppointmentSchema.Start, AppointmentSchema.End,
            AppointmentSchema.IsAllDayEvent, AppointmentSchema.IsCancelled,
            AppointmentSchema.LegacyFreeBusyStatus,
            AppointmentSchema.Location, AppointmentSchema.Organizer,
            AppointmentSchema.MyResponseType, AppointmentSchema.IsRecurring,
            AppointmentSchema.RequiredAttendees, AppointmentSchema.OptionalAttendees,
            AppointmentSchema.Sensitivity, AppointmentSchema.IsReminderSet,
            AppointmentSchema.ReminderMinutesBeforeStart,
            AppointmentSchema.Body)
        {
            // Тело просим текстом: в письмах приглашений лежит вёрстка целыми
            // килобайтами, а показать нужно содержание
            RequestedBodyType = BodyType.Text,
        };

        // Свойства грузим пачками, а не по одному событию: на окне в три месяца
        // поштучная загрузка — это сотни запросов к серверу, и первый снимок
        // не успевает прийти.
        var items = found.Cast<Item>().ToList();
        const int batchSize = 100;

        var result = new List<CalEvent>();
        var cancelled = 0;

        for (var offset = 0; offset < items.Count; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = items.Skip(offset).Take(batchSize).ToList();
            await Guarded(() => Service.LoadPropertiesForItems(batch, props));

            foreach (var item in batch)
            {
                if (item is not Appointment appointment || appointment.IsCancelled)
                {
                    cancelled++;
                    continue;
                }
                result.Add(Convert(appointment));
            }
        }

        Log.Debug($"Exchange: найдено {items.Count} за {(items.Count + batchSize - 1) / batchSize} "
                  + $"пачек свойств, отменённых {cancelled}, отдано {result.Count}");
        return result;
    }

    /// <summary>
    /// Создать событие в своём календаре.
    ///
    /// Участников здесь нет: поля для них не существует, а сохранение идёт с
    /// SendToNone — создаётся только личный блок времени. Позвать людей можно
    /// лишь правкой уже созданного события (UpdateAsync), где письмо уходит
    /// по отдельному «да».
    /// </summary>
    /// <param name="reminders">Напоминания переносимого события; null —
    /// оставить то, что сервер ставит новому событию сам.</param>
    public async Task CreateAsync(
        string subject, DateTime startUtc, DateTime endUtc,
        string? location = null, string? body = null,
        IReadOnlyList<int>? reminders = null, CancellationToken ct = default)
    {
        var startLocal = startUtc.ToLocalTime();
        var endLocal = endUtc.ToLocalTime();

        var appointment = new Appointment(Service)
        {
            Subject = subject,
            Start = startLocal,
            End = endLocal,
            Location = location ?? "",     // поле EWS не принимает null
            // Зону задаём сами — почему именно так, см. FixedZone
            StartTimeZone = FixedZone(startLocal),
            EndTimeZone = FixedZone(endLocal),
        };
        if (!string.IsNullOrEmpty(body))
            appointment.Body = new MessageBody(BodyType.Text, body);
        if (reminders is not null) SetReminder(appointment, reminders);

        await Guarded(() => appointment.Save(SendInvitationsMode.SendToNone));
    }

    /// <summary>
    /// Напоминание у встречи Exchange одно и не позже начала. Из нескольких
    /// берём самое раннее: так предупредят не позже, чем просили.
    /// </summary>
    private static void SetReminder(Appointment appointment, IReadOnlyList<int> reminders)
    {
        var earliest = reminders.Where(m => m >= 0).DefaultIfEmpty(-1).Max();
        appointment.IsReminderSet = earliest >= 0;
        if (earliest >= 0) appointment.ReminderMinutesBeforeStart = earliest;
    }

    /// <summary>Что читаем у ряда перед переносом в другой источник.</summary>
    private static readonly PropertySet SeriesProps = new(
        BasePropertySet.IdOnly,
        AppointmentSchema.Subject, AppointmentSchema.Start, AppointmentSchema.End,
        AppointmentSchema.Location, AppointmentSchema.Body, AppointmentSchema.Recurrence,
        AppointmentSchema.ModifiedOccurrences, AppointmentSchema.DeletedOccurrences,
        AppointmentSchema.RequiredAttendees, AppointmentSchema.OptionalAttendees,
        AppointmentSchema.IsReminderSet, AppointmentSchema.ReminderMinutesBeforeStart)
    {
        RequestedBodyType = BodyType.Text,
    };

    /// <summary>По этим двум полям узнаём вхождение только что созданного ряда.</summary>
    private static readonly PropertySet OccurrenceProps =
        new(BasePropertySet.IdOnly, AppointmentSchema.Subject, AppointmentSchema.Start);

    /// <summary>
    /// Прочитать ряд повторов целиком — для переноса в iCloud. Идентификатор
    /// годится любой: и самого ряда, и одного его вхождения.
    /// </summary>
    public async Task<EventSeries> ReadSeriesAsync(string externalId, CancellationToken ct = default)
    {
        var master = await Guarded(() =>
            Appointment.BindToRecurringMaster(Service, new ItemId(externalId), SeriesProps));

        if (master.RequiredAttendees.Count + master.OptionalAttendees.Count > 0)
            throw new InvalidOperationException("Встречу с участниками в другой календарь не перенести");

        // Изменённое вхождение — отдельная встреча со своими полями; переносить
        // её пришлось бы по частям, и сбой посередине оставил бы ряд разорванным
        if (master.ModifiedOccurrences is { Count: > 0 })
            throw new InvalidOperationException(
                "В ряду есть изменённые вхождения — такой ряд в iCloud не переносится");

        var body = master.Body?.Text?.Replace("\r\n", "\n").Trim();
        var location = master.Location?.Trim();

        return new EventSeries
        {
            Subject = string.IsNullOrWhiteSpace(master.Subject) ? "(без темы)" : master.Subject!,
            StartUtc = master.Start.ToUniversalTime(),
            EndUtc = master.End.ToUniversalTime(),
            Location = string.IsNullOrEmpty(location) ? null : location,
            Body = string.IsNullOrEmpty(body) ? null : body,
            Rule = FromRecurrence(master.Recurrence),
            DeletedUtc = master.DeletedOccurrences?
                .Select(o => o.OriginalStart.ToUniversalTime()).ToList() ?? [],
            Reminders = master.IsReminderSet ? [master.ReminderMinutesBeforeStart] : [],
        };
    }

    /// <summary>
    /// Создать ряд повторов — личный блок времени, как и в CreateAsync: без
    /// участников и без писем. Удалённые вхождения убираются следом, по одному:
    /// создать ряд сразу с пропусками EWS не умеет.
    /// </summary>
    public async Task CreateSeriesAsync(EventSeries series, CancellationToken ct = default)
    {
        var startLocal = series.StartUtc.ToLocalTime();
        var endLocal = series.EndUtc.ToLocalTime();

        var appointment = new Appointment(Service)
        {
            Subject = series.Subject,
            Start = startLocal,
            End = endLocal,
            Location = series.Location ?? "",
            StartTimeZone = FixedZone(startLocal),
            EndTimeZone = FixedZone(endLocal),
            Recurrence = ToRecurrence(series.Rule, startLocal),
        };
        if (!string.IsNullOrEmpty(series.Body))
            appointment.Body = new MessageBody(BodyType.Text, series.Body);
        SetReminder(appointment, series.Reminders);

        await Guarded(() => appointment.Save(SendInvitationsMode.SendToNone));

        if (series.DeletedUtc.Count == 0) return;
        var folder = await Guarded(() => CalendarFolder.Bind(Service, WellKnownFolderName.Calendar, FolderName));

        foreach (var deleted in series.DeletedUtc)
        {
            ct.ThrowIfCancellationRequested();
            var at = deleted.ToLocalTime();
            var view = new CalendarView(at, at.AddMinutes(1)) { PropertySet = OccurrenceProps };
            var found = await Guarded(() => folder.FindAppointments(view));

            var occurrence = found.FirstOrDefault(a =>
                a.Subject == series.Subject && a.Start.ToUniversalTime() == deleted);
            if (occurrence is not null)
                await Guarded(() => occurrence.Delete(
                    DeleteMode.MoveToDeletedItems, SendCancellationsMode.SendToNone));
        }
    }

    /// <summary>Удалить ряд повторов целиком — в корзину и без рассылки отмен.</summary>
    public async Task DeleteSeriesAsync(string externalId, CancellationToken ct = default)
    {
        var master = await Guarded(() =>
            Appointment.BindToRecurringMaster(Service, new ItemId(externalId), IdsOnly));
        await Guarded(() => master.Delete(
            DeleteMode.MoveToDeletedItems, SendCancellationsMode.SendToNone));
    }

    private const string UnsupportedRule =
        "Такое правило повтора между Exchange и iCloud не переносится";

    internal static SeriesRule FromRecurrence(Recurrence? recurrence)
    {
        var rule = recurrence switch
        {
            Recurrence.DailyPattern p => new SeriesRule
                { Frequency = SeriesFrequency.Daily, Interval = p.Interval },
            Recurrence.WeeklyPattern p => new SeriesRule
            {
                Frequency = SeriesFrequency.Weekly,
                Interval = p.Interval,
                Days = p.DaysOfTheWeek.Select(ToDay).ToList(),
            },
            Recurrence.MonthlyPattern p => new SeriesRule
                { Frequency = SeriesFrequency.Monthly, Interval = p.Interval, DayOfMonth = p.DayOfMonth },
            Recurrence.RelativeMonthlyPattern p => new SeriesRule
            {
                Frequency = SeriesFrequency.Monthly,
                Interval = p.Interval,
                Days = [ToDay(p.DayOfTheWeek)],
                WeekIndex = ToWeekIndex(p.DayOfTheWeekIndex),
            },
            Recurrence.YearlyPattern p => new SeriesRule
                { Frequency = SeriesFrequency.Yearly, Month = (int)p.Month, DayOfMonth = p.DayOfMonth },
            Recurrence.RelativeYearlyPattern p => new SeriesRule
            {
                Frequency = SeriesFrequency.Yearly,
                Month = (int)p.Month,
                Days = [ToDay(p.DayOfTheWeek)],
                WeekIndex = ToWeekIndex(p.DayOfTheWeekIndex),
            },
            _ => throw new NotSupportedException(UnsupportedRule),
        };

        return (rule with
        {
            Count = recurrence.NumberOfOccurrences,
            Until = recurrence.EndDate is { } end ? DateOnly.FromDateTime(end) : null,
        }).Checked();
    }

    internal static Recurrence ToRecurrence(SeriesRule rule, DateTime startLocal)
    {
        var date = startLocal.Date;
        var days = rule.Days.Select(d => (DayOfTheWeek)(int)d).ToArray();
        var index = rule.WeekIndex is { } w
            ? (w == -1 ? DayOfTheWeekIndex.Last : (DayOfTheWeekIndex)(w - 1))
            : (DayOfTheWeekIndex?)null;

        Recurrence recurrence = rule.Frequency switch
        {
            SeriesFrequency.Daily => new Recurrence.DailyPattern(date, rule.Interval),
            SeriesFrequency.Weekly => new Recurrence.WeeklyPattern(date, rule.Interval, days),
            SeriesFrequency.Monthly when index is not null =>
                new Recurrence.RelativeMonthlyPattern(date, rule.Interval, days[0], index.Value),
            SeriesFrequency.Monthly => new Recurrence.MonthlyPattern(date, rule.Interval, rule.DayOfMonth!.Value),
            SeriesFrequency.Yearly when index is not null =>
                new Recurrence.RelativeYearlyPattern(date, (Month)rule.Month!.Value, days[0], index.Value),
            _ => new Recurrence.YearlyPattern(date, (Month)rule.Month!.Value, rule.DayOfMonth!.Value),
        };

        if (rule.Count is { } count) recurrence.NumberOfOccurrences = count;
        else if (rule.Until is { } until) recurrence.EndDate = until.ToDateTime(TimeOnly.MinValue);
        return recurrence;
    }

    /// <summary>«Любой день», «будний», «выходной» в RRULE одним словом не выразить.</summary>
    private static DayOfWeek ToDay(DayOfTheWeek day) =>
        day <= DayOfTheWeek.Saturday ? (DayOfWeek)(int)day : throw new NotSupportedException(UnsupportedRule);

    private static int ToWeekIndex(DayOfTheWeekIndex index) =>
        index == DayOfTheWeekIndex.Last ? -1 : (int)index + 1;

    /// <summary>Что читаем у встречи перед правкой — и ничего сверх того.</summary>
    private static readonly PropertySet EditProps = new(
        BasePropertySet.IdOnly,
        AppointmentSchema.Start, AppointmentSchema.End,
        AppointmentSchema.RequiredAttendees, AppointmentSchema.OptionalAttendees);

    /// <summary>
    /// Изменить своё событие — или напоминание у любого: оно личное, и у
    /// чужой встречи меняется так же, без рассылки.
    ///
    /// <paramref name="notifyAttendees"/> решает, узнают ли о правке люди:
    /// при false она остаётся в своём календаре, и добавленный участник
    /// приглашения не получит. Письма уходят только по явному «да» — так же,
    /// как при ответе на приглашение. Переговорки не бронируются: ресурсы
    /// встречи приложение не трогает.
    ///
    /// Для ряда повторов дата не меняется — переносится только время суток:
    /// дата у ряда означает его первое вхождение, а не то, что открыто в окне.
    /// </summary>
    public async Task UpdateAsync(
        string externalId, EventEdit edit, bool wholeSeries = false,
        bool notifyAttendees = false, CancellationToken ct = default)
    {
        var appointment = await Guarded(() => wholeSeries
            ? Appointment.BindToRecurringMaster(Service, new ItemId(externalId), EditProps)
            : Appointment.Bind(Service, new ItemId(externalId), EditProps));

        if (edit.Subject is not null) appointment.Subject = edit.Subject;
        if (edit.Body is not null) appointment.Body = new MessageBody(BodyType.Text, edit.Body);

        if (edit.TimeChanged)
        {
            var startLocal = edit.StartUtc!.Value.ToLocalTime();
            var endLocal = edit.EndUtc!.Value.ToLocalTime();
            if (wholeSeries)
            {
                var length = endLocal - startLocal;
                startLocal = appointment.Start.ToLocalTime().Date + startLocal.TimeOfDay;
                endLocal = startLocal + length;
            }

            appointment.Start = startLocal;
            appointment.End = endLocal;
            // Зону задаём сами — почему именно так, см. FixedZone
            appointment.StartTimeZone = FixedZone(startLocal);
            appointment.EndTimeZone = FixedZone(endLocal);
        }

        if (edit.Attendees is not null) ApplyAttendees(appointment, edit.Attendees);
        if (edit.Reminders is not null) SetReminder(appointment, edit.Reminders);

        await Guarded(() => appointment.Update(
            ConflictResolutionMode.AlwaysOverwrite,
            notifyAttendees
                ? SendInvitationsOrCancellationsMode.SendToAllAndSaveCopy
                : SendInvitationsOrCancellationsMode.SendToNone));
    }

    /// <summary>
    /// Привести состав к новому списку адресов. Оставшиеся сохраняют свою
    /// обязательность, новые добавляются обязательными. Участника без адреса
    /// не трогаем: сопоставить его со списком нечем.
    /// </summary>
    private static void ApplyAttendees(Appointment appointment, IReadOnlyList<string> emails)
    {
        var wanted = new HashSet<string>(emails, StringComparer.OrdinalIgnoreCase);

        foreach (var collection in new[] { appointment.RequiredAttendees, appointment.OptionalAttendees })
        {
            foreach (var gone in collection.Where(a => a.Address is not null && !wanted.Contains(a.Address)).ToList())
                collection.Remove(gone);
            foreach (var kept in collection.Where(a => a.Address is not null))
                wanted.Remove(kept.Address);
        }

        foreach (var added in wanted) appointment.RequiredAttendees.Add(added);
    }

    /// <summary>
    /// Часовой пояс события: одно смещение, без правил перехода.
    ///
    /// Библиотека собирает определение зоны из TimeZoneInfo, и для зон с
    /// отменённым переводом времени делает это неверно: Windows хранит мёртвые
    /// правила перехода, переходы в
    /// определении ссылаются на периоды, которых там нет, и сервер отвечает
    /// «A referenced period is missing» — событие не создаётся. Проверено:
    /// с зоной без правил тот же запрос проходит.
    ///
    /// Берём смещение на момент события, а не базовое: если однажды придётся
    /// заводить событие на дату, когда перевод времени ещё действовал, оно
    /// встанет на своё место.
    /// </summary>
    internal static TimeZoneInfo FixedZone(DateTime local)
    {
        var zone = TimeZoneInfo.Local;
        return TimeZoneInfo.CreateCustomTimeZone(
            zone.Id, zone.GetUtcOffset(local), zone.DisplayName, zone.StandardName);
    }

    /// <summary>
    /// Удалить событие — в корзину, а не насовсем: так ошибочное удаление
    /// поправимо через Outlook.
    ///
    /// Отмена не рассылается. Если организатор удаляет встречу, она
    /// сохраняется в календарях остальных участников.
    /// </summary>
    public async Task DeleteAsync(string externalId, CancellationToken ct = default)
    {
        var appointment = await Guarded(() => Appointment.Bind(Service, new ItemId(externalId)));
        await Guarded(() => appointment.Delete(
            DeleteMode.MoveToDeletedItems, SendCancellationsMode.SendToNone));
    }

    /// <summary>
    /// Ответить на приглашение.
    ///
    /// <paramref name="notifyOrganizer"/> решает, узнает ли о решении живой
    /// человек: при false статус меняется только в своём календаре, письмо
    /// организатору не уходит. Так же устроен Outlook («Не отправлять ответ»).
    /// По умолчанию не оповещаем — единственная исходящая коммуникация
    /// приложения включается отдельным нажатием, а не сама собой.
    /// </summary>
    public async Task RespondAsync(
        string externalId, ResponseKind response, bool wholeSeries = false,
        bool notifyOrganizer = false, CancellationToken ct = default)
    {
        // Ответ на весь ряд идёт не по экземпляру, а по мастер-событию
        // повторения: иначе Exchange запишет ответ только на одну встречу
        var appointment = await Guarded(() => wholeSeries
            ? Appointment.BindToRecurringMaster(Service, new ItemId(externalId))
            : Appointment.Bind(Service, new ItemId(externalId)));

        await Guarded(() => response switch
        {
            ResponseKind.Accepted => appointment.Accept(sendResponse: notifyOrganizer),
            ResponseKind.Tentative => appointment.AcceptTentatively(sendResponse: notifyOrganizer),
            ResponseKind.Declined => appointment.Decline(sendResponse: notifyOrganizer),
            _ => throw new ArgumentOutOfRangeException(nameof(response), response,
                     "Ответить можно только «принято», «возможно» или «отклонено»"),
        });
    }

    private static CalEvent Convert(Appointment a)
    {
        // Ссылка на созвон лежит в поле места и приходит с пробелами по краям
        var location = a.Location?.Trim();
        var body = CleanBody(a.Body?.Text);

        return new CalEvent
        {
            Source = CalendarSource.Exchange,
            CalendarId = CalendarId,
            // Идентификатор у сохранённого элемента есть всегда; пустая строка
            // — страховка, при которой событие видно, но недоступно для правки
            ExternalId = a.Id?.UniqueId ?? "",
            Subject = string.IsNullOrWhiteSpace(a.Subject) ? "(без темы)" : a.Subject!,
            StartUtc = a.Start.ToUniversalTime(),
            EndUtc = a.End.ToUniversalTime(),
            AllDay = a.IsAllDayEvent,
            Free = a.TryGetProperty(AppointmentSchema.LegacyFreeBusyStatus, out LegacyFreeBusyStatus status)
                && status == LegacyFreeBusyStatus.Free,
            Location = string.IsNullOrEmpty(location) ? null : location,
            JoinUrl = ExtractUrl(location) ?? ExtractUrl(body),
            Body = body,
            OrganizerName = a.Organizer?.Name ?? a.Organizer?.Address,
            Attendees = ReadAttendees(a),
            MyResponse = MapResponse(a.MyResponseType),
            Recurring = a.IsRecurring,
            Reminders = a.IsReminderSet ? [a.ReminderMinutesBeforeStart] : [],
            Private = a.Sensitivity is Sensitivity.Private or Sensitivity.Confidential,
        };
    }

    private static IReadOnlyList<ModelAttendee> ReadAttendees(Appointment a)
    {
        var organizer = a.Organizer?.Address;
        var list = new List<ModelAttendee>();

        void Add(AttendeeCollection? source, bool optional)
        {
            if (source is null) return;
            foreach (var x in source)
            {
                var isOrganizer = organizer is not null &&
                    string.Equals(x.Address, organizer, StringComparison.OrdinalIgnoreCase);
                list.Add(new ModelAttendee(
                    Name: x.Name ?? x.Address ?? "",
                    Email: x.Address,
                    // Организатор по определению участвует; чужие ответы Exchange
                    // не раскрывает, и macOS показывает их так же — серым
                    Response: isOrganizer ? ResponseKind.Accepted : MapResponse(x.ResponseType),
                    Optional: optional,
                    Organizer: isOrganizer));
            }
        }

        Add(a.RequiredAttendees, optional: false);
        Add(a.OptionalAttendees, optional: true);
        return list;
    }

    private static ResponseKind MapResponse(MeetingResponseType? type) => type switch
    {
        MeetingResponseType.Accept => ResponseKind.Accepted,
        MeetingResponseType.Tentative => ResponseKind.Tentative,
        MeetingResponseType.Decline => ResponseKind.Declined,
        MeetingResponseType.NoResponseReceived => ResponseKind.NoResponse,
        MeetingResponseType.Organizer => ResponseKind.Organizer,
        MeetingResponseType.Unknown => ResponseKind.Unknown,
        _ => ResponseKind.None,
    };

    /// <summary>
    /// Тело встречи в пригодном для показа виде: без хвостов пустых строк и
    /// не длиннее разумного. Приглашения корпоративных систем тянут за собой
    /// служебные простыни, читать их в панели незачем.
    /// </summary>
    internal static string? CleanBody(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var lines = text.Replace("\r\n", "\n").Split('\n')
                        .Select(line => line.TrimEnd())
                        .ToList();

        // схлопываем подряд идущие пустые строки
        var result = new List<string>();
        foreach (var line in lines)
        {
            if (line.Length == 0 && result.Count > 0 && result[^1].Length == 0) continue;
            result.Add(line);
        }

        var cleaned = string.Join('\n', result).Trim();
        if (cleaned.Length == 0) return null;

        const int limit = 4000;
        return cleaned.Length <= limit ? cleaned : cleaned[..limit] + "…";
    }

    internal static string? ExtractUrl(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var match = UrlPattern().Match(text);
        return match.Success ? match.Value : null;
    }

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();

    /// <summary>
    /// Ошибки входа переводим в SourceAuthException. Повторять запрос нельзя:
    /// несколько неудачных попыток блокируют доменную учётную запись.
    /// </summary>
    private static async Task<T> Guarded<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception e) when (IsAuthFailure(e))
        {
            throw new SourceAuthException("Exchange не принял учётные данные", e);
        }
    }

    private static async Task Guarded(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e) when (IsAuthFailure(e))
        {
            throw new SourceAuthException("Exchange не принял учётные данные", e);
        }
    }

    /// <summary>
    /// Отличаем «пароль не принят» от сетевых сбоев: только на первое нужна
    /// долгая пауза. Тип исключения зависит от слоя, где всё оборвалось,
    /// поэтому просматриваем всю цепочку.
    /// </summary>
    internal static bool IsAuthFailure(Exception e)
    {
        for (Exception? current = e; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized
                                                           or System.Net.HttpStatusCode.Forbidden })
                return true;

            // Так библиотека EWS сообщает о 401 от самого сервера — прежде
            // этот случай не распознавался, и отказ повторялся каждую минуту.
            // Тип в библиотеке внутренний, поэтому ответ достаём по имени свойства
            if (current.GetType().Name == "EwsHttpClientException"
                && current.GetType().GetProperty("Response")?.GetValue(current) is HttpResponseMessage
                   {
                       StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden
                   })
                return true;

            if (current is ServiceResponseException response &&
                response.ErrorCode is ServiceError.ErrorAccessDenied
                                   or ServiceError.ErrorMailboxLogonFailed
                                   or ServiceError.ErrorNonExistentMailbox)
                return true;
        }
        return false;
    }
}
