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
    private readonly CredentialGuard _guard = CredentialGuard.For(options);

    internal ExchangeSource(ExchangeOptions options, ExchangeService service, CredentialGuard guard) : this(options) =>
        (_service, _guard) = (service, guard);

    public CalendarSource Kind => CalendarSource.Exchange;
    CredentialGuard? ICalendarSource.AuthGuard => _guard;

    private ExchangeService Service => _service ??= new ExchangeService(ExchangeVersion.Exchange2013_SP1)
    {
        Credentials = new WebCredentials(options.UserName, options.Password),
        UseDefaultCredentials = false,
        Url = new Uri($"https://{options.Server}/EWS/Exchange.asmx"),
        Timeout = 30_000,
    };

    /// <summary>
    /// У папки просим имя и права. Набор по умолчанию — «все свойства первого
    /// класса», а их состав определяет сервер, и присланное сверх нашей схемы
    /// роняет разбор ответа (подробности — у поиска событий ниже).
    /// </summary>
    private static readonly PropertySet FolderProperties =
        new(BasePropertySet.IdOnly, FolderSchema.DisplayName, FolderSchema.EffectiveRights);

    /// <summary>Поиску нужны только идентификаторы: свойства грузим следом пачками.</summary>
    private static readonly PropertySet IdsOnly = new(BasePropertySet.IdOnly);

    public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default)
    {
        var folder = await Guarded(() => CalendarFolder.Bind(Service, WellKnownFolderName.Calendar, FolderProperties, ct), ct);
        // Если свойства нет, EWS возвращает null. Чтение прямо в enum
        // привело бы к исключению при распаковке отсутствующего значения.
        var permissions = folder.TryGetProperty(FolderSchema.EffectiveRights, out object? value)
            && value is EffectiveRights rights
            ? new CalendarPermissions(rights.HasFlag(EffectiveRights.CreateContents),
                rights.HasFlag(EffectiveRights.Modify), rights.HasFlag(EffectiveRights.Delete))
            : null;
        return
        [
            new CalendarInfo
            {
                Id = CalendarId,
                Source = CalendarSource.Exchange,
                Name = folder.DisplayName ?? "Calendar",
                Color = CalendarColor,
                EffectiveRights = permissions,
            }
        ];
    }

    public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        ReadEventsAsync(fromUtc, toUtc, null, ct);

    Task<IReadOnlyList<CalEvent>> ICalendarSource.ReadEventsAsync(
        DateTime fromUtc, DateTime toUtc, Action<CalendarInfo> reading, Action<CalEvent> cancelled,
        CancellationToken ct) => ReadEventsAsync(fromUtc, toUtc, cancelled, ct);

    private async Task<IReadOnlyList<CalEvent>> ReadEventsAsync(
        DateTime fromUtc, DateTime toUtc, Action<CalEvent>? onCancelled, CancellationToken ct)
    {
        // CalendarView сам разворачивает повторы — отдельной работы не требует.
        //
        // PropertySet обязателен. Без него поиск просит «все свойства первого
        // класса», и сервер отдаёт их по своей схеме: Exchange 2019 кладёт в
        // ответ Mentions, которого нет в схеме Exchange2013_SP1, и клиент
        // не может разобрать ответ.
        var items = await FindAsync(fromUtc, toUtc, IdsOnly, ct).ConfigureAwait(false);

        var props = new PropertySet(
            BasePropertySet.IdOnly,
            AppointmentSchema.Subject, AppointmentSchema.Start, AppointmentSchema.End,
            AppointmentSchema.IsAllDayEvent, AppointmentSchema.IsCancelled,
            AppointmentSchema.LegacyFreeBusyStatus,
            AppointmentSchema.Location, AppointmentSchema.Organizer,
            AppointmentSchema.MyResponseType, AppointmentSchema.IsRecurring,
            AppointmentSchema.ICalUid, AppointmentSchema.ICalRecurrenceId,
            AppointmentSchema.AppointmentType, AppointmentSchema.OriginalStart,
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
        const int batchSize = 100;

        var result = new List<CalEvent>();
        // Exchange возвращает один и тот же текст для каждой даты ряда.
        // Держим одну копию на опрос, без глобального интернирования строк.
        var descriptions = new HashSet<string>(StringComparer.Ordinal);
        var cancelled = 0;

        for (var offset = 0; offset < items.Count; offset += batchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = items.Skip(offset).Take(batchSize).ToList();
            await Guarded(() => Service.LoadPropertiesForItems(batch, props, ct), ct, batch.Count)
                .ConfigureAwait(false);

            foreach (var item in batch)
            {
                if (item.IsCancelled)
                {
                    // Для истории достаточно идентификаторов и времени. Содержимое
                    // отменённой встречи может отсутствовать в ответе сервера.
                    onCancelled?.Invoke(Cancellation(item));
                    cancelled++;
                    continue;
                }
                result.Add(Convert(item, descriptions));
            }
        }

        Log.Debug($"Exchange: найдено {items.Count} за {(items.Count + batchSize - 1) / batchSize} "
                  + $"пачек свойств, отменённых {cancelled}, отдано {result.Count}");
        return result;
    }

    private Task<IReadOnlyList<Appointment>> FindAsync(DateTime fromUtc, DateTime toUtc,
        PropertySet properties, CancellationToken ct) =>
        ExchangeWindow.ReadAsync<Appointment>(fromUtc, toUtc, a => a.Id?.UniqueId, async (from, to) =>
        {
            var view = new CalendarView(from.ToLocalTime(), to.ToLocalTime())
            {
                MaxItemsReturned = ExchangeWindow.Limit,
                PropertySet = properties,
            };
            try
            {
                var result = await Guarded(() =>
                    Service.FindAppointments(WellKnownFolderName.Calendar, view, ct), ct).ConfigureAwait(false);
                return (result.ToList(), result.MoreAvailable);
            }
            catch (ServiceResponseException e) when (e.ErrorCode is
                ServiceError.ErrorExceededFindCountLimit or ServiceError.ErrorCalendarViewRangeTooBig)
            {
                return ([], true);
            }
        }, ct);

    /// <summary>
    /// Создать событие в своём календаре.
    ///
    /// Участников здесь нет: поля для них не существует, а сохранение идёт с
    /// SendToNone — создаётся только личный блок времени. Позвать людей можно
    /// лишь правкой уже созданного события (UpdateEventAsync), где письмо уходит
    /// по отдельному «да».
    /// </summary>
    /// <param name="reminders">Напоминания переносимого события; null —
    /// оставить то, что сервер ставит новому событию сам.</param>
    public async Task<string> CreateAsync(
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

        await Guarded(() => appointment.Save(SendInvitationsMode.SendToNone, ct), ct);
        return appointment.Id?.UniqueId ?? "";
    }

    /// <summary>
    /// Напоминание у встречи Exchange одно и не позже начала.
    /// </summary>
    private static void CheckReminder(IReadOnlyList<int> reminders)
    {
        if (reminders.Count > 1 || reminders is [< 0])
            throw new InvalidOperationException("В Exchange возможно одно напоминание не позже начала встречи");
        if (reminders is [> 28 * 24 * 60])
            throw new InvalidOperationException("Напоминание можно задать не раньше чем за 28 дней до встречи");
    }

    private static void SetReminder(Appointment appointment, IReadOnlyList<int> reminders)
    {
        CheckReminder(reminders);
        appointment.IsReminderSet = reminders.Count == 1;
        if (appointment.IsReminderSet) appointment.ReminderMinutesBeforeStart = reminders[0];
    }

    // Полный текст, а не очищенное и усечённое описание из календарной сетки.
    private static readonly PropertySet TransferProps = new(
        BasePropertySet.IdOnly,
        AppointmentSchema.Subject, AppointmentSchema.Start, AppointmentSchema.End,
        AppointmentSchema.Location, AppointmentSchema.Body, AppointmentSchema.Recurrence,
        AppointmentSchema.ModifiedOccurrences, AppointmentSchema.DeletedOccurrences,
        AppointmentSchema.RequiredAttendees, AppointmentSchema.OptionalAttendees, AppointmentSchema.Resources,
        AppointmentSchema.IsAllDayEvent, AppointmentSchema.IsMeeting, AppointmentSchema.IsCancelled,
        AppointmentSchema.IsReminderSet, AppointmentSchema.ReminderMinutesBeforeStart,
        AppointmentSchema.Sensitivity, AppointmentSchema.LegacyFreeBusyStatus,
        AppointmentSchema.HasAttachments, AppointmentSchema.Categories, AppointmentSchema.StartTimeZone)
    {
        RequestedBodyType = BodyType.Text,
    };

    private static readonly PropertySet OccurrenceProps =
        new(BasePropertySet.IdOnly, AppointmentSchema.Start, AppointmentSchema.AppointmentType);

    public async Task<EventSeries> ReadTransferAsync(CalEvent target, CancellationToken ct = default)
    {
        if (!target.CanEdit || target.Attendees.Count != 0)
            throw new InvalidOperationException("В другой календарь можно перенести только своё событие без участников");

        var item = await ReadCurrentAsync(target, target.Recurring, TransferProps, ct);
        if (item.IsMeeting || item.RequiredAttendees.Count + item.OptionalAttendees.Count + item.Resources.Count > 0)
            throw new InvalidOperationException("Встречу с участниками или ресурсами в другой календарь не перенести");
        if (item.IsAllDayEvent || item.IsCancelled || item.HasAttachments || item.Categories.Count > 0)
            throw new InvalidOperationException(
                "Перенос отменённого, целодневного события или события с вложениями либо категориями не поддерживается");
        if (item.LegacyFreeBusyStatus is not (LegacyFreeBusyStatus.Free or LegacyFreeBusyStatus.Busy)
            || item.Sensitivity is not (Sensitivity.Normal or Sensitivity.Private))
            throw new InvalidOperationException("Уровень приватности или тип занятости не удастся сохранить в iCloud");
        if (item.ModifiedOccurrences is { Count: > 0 })
            throw new InvalidOperationException("В ряду есть изменённые вхождения — такой ряд в iCloud не переносится");
        item.TryGetProperty(AppointmentSchema.StartTimeZone, out TimeZoneInfo? zone);
        if (target.Recurring && zone is not null && zone.Id != TimeZoneInfo.Local.Id && !zone.HasSameRules(TimeZoneInfo.Local))
            throw new InvalidOperationException("Часовой пояс этого ряда при переносе сохранить не удастся");
        if (string.IsNullOrEmpty(item.Id?.ChangeKey)) throw VersionConflict();

        return new EventSeries
        {
            Revision = item.Id.ChangeKey,
            SourceZone = zone?.DisplayName,
            Subject = item.Subject ?? "",
            StartUtc = item.Start.ToUniversalTime(),
            EndUtc = item.End.ToUniversalTime(),
            Location = item.Location,
            Body = item.Body?.Text,
            Private = item.Sensitivity == Sensitivity.Private,
            Free = item.LegacyFreeBusyStatus == LegacyFreeBusyStatus.Free,
            Rule = target.Recurring ? FromRecurrence(item.Recurrence) : null,
            DeletedUtc = item.DeletedOccurrences?.Select(o => o.OriginalStart.ToUniversalTime()).ToList() ?? [],
            Reminders = item.IsReminderSet ? [item.ReminderMinutesBeforeStart] : [],
        };
    }

    /// <summary>
    /// Сначала сохраняем новый элемент. Удаления отдельных вхождений выполняем
    /// только после привязки каждого кандидата к созданному мастеру.
    /// </summary>
    internal async Task<string> CreateTransferAsync(EventSeries series, CancellationToken ct = default)
    {
        var appointment = BuildTransfer(Service, series);
        try { await Guarded(() => appointment.Save(SendInvitationsMode.SendToNone, ct), ct); }
        catch (ServiceRequestException e)
        {
            throw new TransferIncompleteException(
                "Создание копии в Exchange не подтверждено. Исходник сохранён. Проверь оба календаря перед повтором.", inner: e);
        }
        try
        {
            if (appointment.Id?.UniqueId is not { Length: > 0 } id)
                throw new InvalidOperationException("Exchange не вернул идентификатор копии");
            foreach (var deleted in series.DeletedUtc.Distinct())
            {
                ct.ThrowIfCancellationRequested();
                var candidates = await FindAsync(deleted, deleted.AddMinutes(1), OccurrenceProps, ct);
                var match = await SelectOccurrenceAsync(candidates.Where(a =>
                        a.AppointmentType == AppointmentType.Occurrence && a.Start.ToUniversalTime() == deleted),
                    id, async a =>
                    {
                        var master = await ReadMasterAsync(a.Id.UniqueId ?? throw VersionConflict(), IdsOnly, ct);
                        return master.Id?.UniqueId ?? throw VersionConflict();
                    });
                await DeleteCheckedAsync(match, ct);
            }
            return id;
        }
        catch (Exception e)
        {
            throw new TransferIncompleteException(
                "Копия в Exchange создана, но её полнота не подтверждена. Исходное событие сохранено. Проверь оба календаря.",
                appointment.Id?.UniqueId, e);
        }
    }

    internal static Appointment BuildTransfer(ExchangeService service, EventSeries series)
    {
        ValidateTransfer(series);
        var startLocal = series.StartUtc.ToLocalTime();
        var endLocal = series.EndUtc.ToLocalTime();
        var item = new Appointment(service)
        {
            Subject = series.Subject,
            Start = startLocal,
            End = endLocal,
            Location = series.Location ?? "",
            StartTimeZone = FixedZone(startLocal),
            EndTimeZone = FixedZone(endLocal),
            Sensitivity = series.Private ? Sensitivity.Private : Sensitivity.Normal,
            LegacyFreeBusyStatus = series.Free ? LegacyFreeBusyStatus.Free : LegacyFreeBusyStatus.Busy,
        };
        if (series.Rule is { } rule)
            item.Recurrence = ToRecurrence(rule.Checked(), startLocal);
        if (!string.IsNullOrEmpty(series.Body))
            item.Body = new MessageBody(BodyType.Text, series.Body);
        SetReminder(item, series.Reminders);
        return item;
    }

    internal static void ValidateTransfer(EventSeries series)
    {
        if (series.Rule is null && series.DeletedUtc.Count != 0)
            throw new InvalidOperationException("У одиночного события не может быть исключений повтора");
        if (series.DeletedUtc.Count > 256)
            throw new InvalidOperationException("В ряду слишком много пропусков для переноса в Exchange");
        TransferZone.Check(series, TimeZoneInfo.Local);
        CheckReminder(series.Reminders);
    }

    /// <summary>
    /// После создания ряда EWS возвращает ID мастера, а в сетке видны ID вхождений.
    /// Кандидаты — только повторы с нужным началом из свежего снимка. Ничего не меняем.
    /// </summary>
    public async Task<string?> FindTransferredOccurrenceAsync(string masterId, IReadOnlyList<string> occurrenceIds,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(masterId) || occurrenceIds.Count == 0) return null;
        var candidates = occurrenceIds.Distinct(StringComparer.Ordinal);
        return await MatchOccurrenceAsync(candidates, masterId, async id =>
        {
            ct.ThrowIfCancellationRequested();
            var master = await ReadMasterAsync(id, IdsOnly, ct).ConfigureAwait(false);
            return master.Id?.UniqueId ?? throw VersionConflict();
        }).ConfigureAwait(false);
    }

    internal static async Task<T> SelectOccurrenceAsync<T>(IEnumerable<T> candidates, string masterId,
        Func<T, Task<string>> readMasterId) where T : class =>
        await MatchOccurrenceAsync(candidates, masterId, readMasterId).ConfigureAwait(false)
        ?? throw new InvalidOperationException("Не удалось однозначно определить вхождение нового ряда");

    private static async Task<T?> MatchOccurrenceAsync<T>(IEnumerable<T> candidates, string masterId,
        Func<T, Task<string>> readMasterId) where T : class
    {
        T? found = null;
        foreach (var candidate in candidates)
        {
            if (await readMasterId(candidate).ConfigureAwait(false) != masterId) continue;
            if (found is not null) return null;
            found = candidate;
        }
        return found;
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
                WeekStart = p.FirstDayOfWeek,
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
            SeriesFrequency.Weekly => new Recurrence.WeeklyPattern(date, rule.Interval, days)
                { FirstDayOfWeek = rule.WeekStart },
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
    public async Task<string> UpdateEventAsync(
        CalEvent target, EventEdit edit, bool wholeSeries = false,
        bool notifyAttendees = false, CancellationToken ct = default)
    {
        var onlyReminders = edit.Reminders is not null && (edit with { Reminders = null }).IsEmpty;
        if (onlyReminders ? !target.CanSetReminders || notifyAttendees : !target.CanEdit)
            throw new InvalidOperationException("Правка этой встречи недоступна");
        if (edit.Reminders is { } reminder) CheckReminder(reminder);
        var appointment = await ReadCurrentAsync(target, wholeSeries, EditProps, ct);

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

        var saved = await Guarded(() => appointment.Update(
            ConflictResolutionMode.NeverOverwrite,
            notifyAttendees
                ? SendInvitationsOrCancellationsMode.SendToAllAndSaveCopy
                : SendInvitationsOrCancellationsMode.SendToNone, ct), ct);
        // Мастер не является видимым вхождением и не подходит для выбора в сетке.
        return wholeSeries ? "" : saved?.Id?.UniqueId ?? appointment.Id?.UniqueId ?? "";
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
    public async Task DeleteEventAsync(CalEvent target, bool wholeSeries, string? transferRevision = null,
        CancellationToken ct = default)
    {
        if (!target.CanDelete) throw new InvalidOperationException("Удаление встречи недоступно");
        var item = await ReadCurrentAsync(target, wholeSeries, IdsOnly, ct);
        if (transferRevision is not null) RequireVersion(transferRevision, item.Id?.ChangeKey);
        await DeleteCheckedAsync(item, ct);
    }

    private Task DeleteCheckedAsync(Appointment item, CancellationToken ct) =>
        Guarded(() => item.Delete(DeleteMode.MoveToDeletedItems, SendCancellationsMode.SendToNone, ct), ct, 1);

    private Task<Appointment> ReadMasterAsync(string occurrenceId, PropertySet props, CancellationToken ct) =>
        Guarded(() => Appointment.Bind(Service, new RecurringAppointmentMasterId(occurrenceId), props, ct), ct);

    private async Task<Appointment> ReadCurrentAsync(CalEvent target, bool wholeSeries, PropertySet props,
        CancellationToken ct)
    {
        if (target.Source != Kind || string.IsNullOrEmpty(target.ExternalId) || wholeSeries && !target.Recurring)
            throw new InvalidOperationException("Встреча не найдена в календаре Exchange");
        var item = await Guarded(() => Appointment.Bind(Service, new ItemId(target.ExternalId),
            wholeSeries ? IdsOnly : props, ct), ct);
        RequireVersion(target.Revision, item.Id?.ChangeKey);
        return wholeSeries ? await ReadMasterAsync(target.ExternalId, props, ct) : item;
    }

    internal static void RequireVersion(string? expected, string? current)
    {
        if (string.IsNullOrEmpty(expected) || current != expected) throw VersionConflict();
    }

    private static InvalidOperationException VersionConflict() =>
        new("Версия события Exchange изменилась или недоступна. Обнови календарь и проверь встречу.");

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
        CalEvent target, ResponseKind response, bool wholeSeries = false,
        bool notifyOrganizer = false, CancellationToken ct = default)
    {
        // Ответ на весь ряд идёт не по экземпляру, а по мастер-событию
        // повторения: иначе Exchange запишет ответ только на одну встречу
        if (!target.CanRespond) throw new InvalidOperationException("Ответ на это приглашение недоступен");
        // Для всего ряда получатель берётся с мастера. Не отправляем письмо,
        // если Exchange не подтвердил адрес из окна подтверждения.
        if (notifyOrganizer && string.IsNullOrWhiteSpace(target.OrganizerEmail))
            throw new InvalidOperationException("Адрес организатора неизвестен. Выбери ответ без письма.");
        var properties = new PropertySet(BasePropertySet.IdOnly,
            AppointmentSchema.Organizer, AppointmentSchema.IsCancelled, AppointmentSchema.ICalUid);
        var appointment = await ReadCurrentAsync(target, wholeSeries, properties, ct);
        appointment.TryGetProperty(AppointmentSchema.IsCancelled, out object? cancelled);
        appointment.TryGetProperty(AppointmentSchema.ICalUid, out string? uid);
        if (cancelled is true || (target.SeriesUid != null && !string.IsNullOrEmpty(uid) && uid != target.SeriesUid) ||
            (notifyOrganizer && !string.Equals(OrganizerEmail(appointment), target.OrganizerEmail,
                StringComparison.OrdinalIgnoreCase)))
            throw VersionConflict();

        await Guarded(() => response switch
        {
            ResponseKind.Accepted => appointment.Accept(sendResponse: notifyOrganizer),
            ResponseKind.Tentative => appointment.AcceptTentatively(sendResponse: notifyOrganizer),
            ResponseKind.Declined => appointment.Decline(sendResponse: notifyOrganizer),
            _ => throw new ArgumentOutOfRangeException(nameof(response), response,
                     "Ответить можно только «принято», «возможно» или «отклонено»"),
        }, ct);
    }

    private static DateTime? OptionalTime(Appointment a, PropertyDefinition property) =>
        a.TryGetProperty(property, out object? value) && value is DateTime time
            ? time.ToUniversalTime() : null;

    // У исключения в ряду Start уже изменён. При отсутствии обеих
    // исходных дат нельзя считать новое время исходным слотом.
    private static (string? Uid, bool Recurring, DateTime? Original) Identity(Appointment a, DateTime? start)
    {
        a.TryGetProperty(AppointmentSchema.AppointmentType, out object? type);
        var recurrenceId = OptionalTime(a, AppointmentSchema.ICalRecurrenceId);
        var recurring = recurrenceId != null || type is AppointmentType.Occurrence or AppointmentType.Exception ||
            a.TryGetProperty(AppointmentSchema.IsRecurring, out object? repeats) && repeats is true;
        var original = recurring ? OptionalTime(a, AppointmentSchema.OriginalStart)
            ?? recurrenceId ?? (type is AppointmentType.Exception ? null : start) : null;
        a.TryGetProperty(AppointmentSchema.ICalUid, out string? uid);
        return (string.IsNullOrWhiteSpace(uid) ? null : uid, recurring, original);
    }

    private static CalEvent Cancellation(Appointment a)
    {
        var start = OptionalTime(a, AppointmentSchema.Start);
        var identity = Identity(a, start);
        a.TryGetProperty(AppointmentSchema.Sensitivity, out object? sensitivity);
        return new CalEvent
        {
            Private = sensitivity is Sensitivity.Private or Sensitivity.Confidential,
            Source = CalendarSource.Exchange,
            CalendarId = CalendarId,
            ExternalId = a.Id?.UniqueId ?? "",
            SeriesUid = identity.Uid,
            OriginalStartUtc = identity.Original,
            Recurring = identity.Recurring,
            Subject = "",
            StartUtc = start ?? identity.Original ?? default,
            EndUtc = OptionalTime(a, AppointmentSchema.End) ?? start ?? identity.Original ?? default,
        };
    }

    private static string? OrganizerEmail(Appointment a)
    {
        var address = a.Organizer?.Address?.Trim();
        return System.Net.Mail.MailAddress.TryCreate(address, out var email) &&
            email.Address == address && !address.Any(char.IsControl) ? address : null;
    }

    private const int BodyPreviewLimit = 4000;

    private static CalEvent Convert(Appointment a, HashSet<string> descriptions)
    {
        string? Share(string? text)
        {
            if (text == null) return null;
            if (descriptions.TryGetValue(text, out var saved)) return saved;
            descriptions.Add(text);
            return text;
        }

        var start = a.Start.ToUniversalTime();
        var identity = Identity(a, start);
        var location = a.Location?.Trim();
        var fullBody = a.Body?.Text;
        var (body, links) = ReadDetails(location, fullBody);

        return new CalEvent
        {
            Source = CalendarSource.Exchange,
            CalendarId = CalendarId,
            ExternalId = a.Id?.UniqueId ?? "",
            Revision = a.Id?.ChangeKey,
            SeriesUid = identity.Uid,
            OriginalStartUtc = identity.Original,
            Recurring = identity.Recurring,
            Subject = string.IsNullOrWhiteSpace(a.Subject) ? "(без темы)" : a.Subject!,
            StartUtc = start,
            EndUtc = a.End.ToUniversalTime(),
            AllDay = a.IsAllDayEvent,
            Free = a.TryGetProperty(AppointmentSchema.LegacyFreeBusyStatus, out LegacyFreeBusyStatus status)
                && status == LegacyFreeBusyStatus.Free,
            Location = string.IsNullOrEmpty(location) ? null : location,
            LinkSources = links,
            JoinUrl = links.JoinUrl,
            Body = Share(body),
            SearchBody = body?.Length > BodyPreviewLimit ? Share(fullBody) : null,
            OrganizerName = a.Organizer?.Name ?? a.Organizer?.Address,
            OrganizerEmail = OrganizerEmail(a),
            Attendees = ReadAttendees(a),
            MyResponse = MapResponse(a.MyResponseType),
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

        return cleaned.Length <= BodyPreviewLimit ? cleaned : cleaned[..BodyPreviewLimit] + "…";
    }

    internal static string? ExtractUrl(string? text) => MeetingLinks.Collect([text]).FirstOrDefault();

    // Превью ограничено 4000 символами. Адрес встречи бывает в конце длинного приглашения.
    internal static (string? Body, MeetingLinks.Sources Links) ReadDetails(string? location, string? fullBody) =>
        (CleanBody(fullBody), MeetingLinks.Collect([location, fullBody]));

    /// <summary>
    /// Ошибки входа переводим в SourceAuthException. Повторять запрос нельзя:
    /// несколько неудачных попыток блокируют доменную учётную запись.
    /// </summary>
    private Task<T> Guarded<T>(Func<Task<T>> action, CancellationToken ct, int? expectedCount = null) =>
        _guard.RunAsync(async () =>
        {
            try
            {
                var result = await action().ConfigureAwait(false);
                // В пакетных операциях EWS может вернуть HTTP 200 и отказ
                // для отдельного элемента. Такой снимок не считается полным.
                if (expectedCount is { } count)
                {
                    if (result is not ServiceResponseCollection<ServiceResponse> responses)
                        throw new InvalidOperationException("Exchange не подтвердил операцию");
                    if (responses.Any(r => IsAuthError(r.ErrorCode)))
                        throw new SourceAuthException("Exchange не принял учётные данные");
                    if (responses.Count != count || responses.OverallResult != ServiceResult.Success)
                        throw new InvalidOperationException("Exchange не подтвердил все операции со встречами");
                }
                return result;
            }
            catch (Exception e) when (IsAuthFailure(e))
            {
                throw new SourceAuthException("Exchange не принял учётные данные", e);
            }
            catch (ServiceResponseException e) when (e.ErrorCode is ServiceError.ErrorInvalidChangeKey
                or ServiceError.ErrorStaleObject or ServiceError.ErrorIrresolvableConflict)
            {
                throw VersionConflict();
            }
        }, ct);

    private Task Guarded(Func<Task> action, CancellationToken ct) =>
        Guarded(async () => { await action().ConfigureAwait(false); return true; }, ct);

    private static bool IsAuthError(ServiceError error) =>
        error is ServiceError.ErrorAccessDenied or ServiceError.ErrorMailboxLogonFailed
            or ServiceError.ErrorNonExistentMailbox or ServiceError.ErrorAccountDisabled;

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

            if (current is ServiceResponseException response && IsAuthError(response.ErrorCode))
                return true;
        }
        return false;
    }
}
