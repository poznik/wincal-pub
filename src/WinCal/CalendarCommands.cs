using System.Globalization;
using System.Net.Mail;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

namespace WinCal;

/// <summary>Одна команда относится к одной сессии календарей и одной версии встречи.</summary>
internal sealed record CalendarCommand
{
    public string? OperationId { get; init; }
    public string? RequestId { get; init; }
    public string? PreviewToken { get; init; }
    public bool DisclosureConfirmed { get; init; }
    public string? Id { get; init; }
    public string? Revision { get; init; }
    public string? CalendarId { get; init; }
    public string? Subject { get; init; }
    public string? StartLocal { get; init; }
    public string? EndLocal { get; init; }
    public string? Body { get; init; }
    public string[]? Attendees { get; init; }
    public int[]? Reminders { get; init; }
    public string? Response { get; init; }
    public bool? WholeSeries { get; init; }
    public bool Notify { get; init; }
    public bool FromSearch { get; init; }
    public int Before { get; init; }
    public int After { get; init; }
    public string[]? ExcludedCalendarIds { get; init; }

    internal (DateTime Start, DateTime End) Times(int maxDays)
    {
        static DateTime Parse(string? value)
        {
            if (!DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var time) || TimeZoneInfo.Local.IsInvalidTime(time) ||
                    TimeZoneInfo.Local.IsAmbiguousTime(time))
                throw new InvalidOperationException("Проверь дату и время.");
            return time.ToUniversalTime();
        }

        var start = Parse(StartLocal);
        var end = Parse(EndLocal);
        if (end <= start || end - start > TimeSpan.FromDays(maxDays))
            throw new InvalidOperationException("Некорректная длительность встречи.");
        return (start, end);
    }

    internal IReadOnlyList<int>? CheckedReminders(bool multiple)
    {
        if (Reminders == null) return null;
        if (Reminders.Any(m => m is < 0 or > 4 * 7 * 24 * 60))
            throw new InvalidOperationException("Некорректное время напоминания.");
        var minutes = Reminders.Distinct().OrderDescending().ToArray();
        if (!multiple && minutes.Length > 1)
            throw new InvalidOperationException("У встречи Exchange может быть только одно напоминание.");
        return minutes;
    }
}

internal sealed record WriteResult(bool Full, string? CalendarId = null, string? ExternalId = null,
    DateTime? Start = null, bool Notify = false)
{
    // У повторов iCloud общий UID, поэтому дополнительно сверяем начало.
    public string? FindKey(CalendarSnapshot? snapshot, CalendarSnapshot? before = null) =>
        FindEvent(snapshot, before)?.Key;

    internal CalEvent? FindEvent(CalendarSnapshot? snapshot, CalendarSnapshot? before)
    {
        if (string.IsNullOrEmpty(ExternalId) || snapshot is null) return null;
        if (before is not null)
        {
            var calendar = snapshot.Calendars.FirstOrDefault(c => c.Id == CalendarId);
            if (calendar is null || snapshot.Failures.Any(f => f.Source == calendar.Source) ||
                snapshot.LastSuccessUtc.GetValueOrDefault(calendar.Source) <= before.LastSuccessUtc.GetValueOrDefault(calendar.Source))
                return null;
        }
        var found = snapshot.Events.Where(e => e.CalendarId == CalendarId &&
            e.ExternalId == ExternalId && e.StartUtc == Start).Take(2).ToArray();
        return found.Length == 1 ? found[0] : null;
    }

    // У создаваемого ряда Exchange ответ Save содержит ID мастера, а календарь
    // показывает ID вхождений. Одного совпадения времени для выбора недостаточно.
    internal async Task<string?> FindTransferKeyAsync(CalendarSnapshot? snapshot, CalendarSnapshot? before,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<string?>>? match)
    {
        var direct = FindKey(snapshot, before);
        if (direct != null || match == null || snapshot == null || before == null ||
            string.IsNullOrEmpty(ExternalId) ||
            !snapshot.Calendars.Any(c => c.Id == CalendarId && c.Source == CalendarSource.Exchange) ||
            snapshot.Failures.Any(f => f.Source == CalendarSource.Exchange) ||
            snapshot.LastSuccessUtc.GetValueOrDefault(CalendarSource.Exchange) <=
                before.LastSuccessUtc.GetValueOrDefault(CalendarSource.Exchange)) return direct;

        var candidates = snapshot.Events.Where(e => e.CalendarId == CalendarId && e.Recurring &&
            e.StartUtc == Start && e.Source == CalendarSource.Exchange).Select(e => e.ExternalId).Distinct().ToArray();
        if (candidates.Length == 0) return null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            var occurrence = await match(ExternalId, candidates, limit.Token);
            return occurrence != null && candidates.Contains(occurrence)
                ? (this with { ExternalId = occurrence }).FindKey(snapshot, before) : null;
        }
        catch (Exception)
        {
            // Сбой перехода к созданной встрече не меняет подтверждённый результат записи.
            return null;
        }
    }
}

internal sealed class CalendarCommands(SyncService sync, ExchangeSource? exchange, ICloudSource? icloud)
{
    private ExchangeSource Exchange => exchange ?? throw new InvalidOperationException("Exchange не настроен.");
    private ICloudSource Cloud => icloud ?? throw new InvalidOperationException("iCloud не настроен.");
    private CalendarSnapshot Snapshot => sync.Latest ?? throw new InvalidOperationException("Дождись загрузки календарей.");

    internal static CalendarInfo Calendar(CalendarSnapshot snapshot, string? id) =>
        snapshot.Calendars.FirstOrDefault(c => c.Id == id)
        ?? throw new InvalidOperationException("Выбранный календарь недоступен.");

    internal static CalEvent Resolve(CalendarSnapshot snapshot, CalendarCommand cmd)
    {
        var matches = snapshot.Events.Where(e => e.Key == cmd.Id).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrEmpty(cmd.Revision) || matches[0].Revision != cmd.Revision)
            throw new InvalidOperationException("Событие изменилось или недоступно. Обнови календарь и открой встречу заново.");
        return matches[0];
    }

    public async Task<TransferConfirmation> PreviewAsync(CalendarCommand cmd, CancellationToken ct)
    {
        var choice = TransferChoice.Resolve(Snapshot, cmd, out var item);
        if (choice.Edit.TimeChanged) CheckWindow(choice.Edit.StartUtc!.Value, choice.Edit.EndUtc!.Value);
        var prepared = await new CalendarTransfer(exchange, icloud)
            .PrepareAsync(item, choice.Source, choice.Destination, choice.Edit, ct);
        ct.ThrowIfCancellationRequested();
        if (choice != TransferChoice.Resolve(Snapshot, cmd, out _))
            throw new InvalidOperationException("Календари изменились. Открой предпросмотр заново.");
        return new(cmd.RequestId!, new TransferApproval(choice, DateTime.UtcNow), prepared);
    }

    public async Task<WriteResult> ExecuteAsync(string type, CalendarCommand cmd,
        TransferConfirmation? confirmation = null, InvitationConfirmation? invitation = null)
    {
        if (type == "createEvent") return await CreateAsync(cmd);

        var snapshot = Snapshot;
        var target = Resolve(snapshot, cmd);
        var source = Calendar(snapshot, target.CalendarId);
        var isExchange = target.Source == CalendarSource.Exchange;
        if (target.Source != source.Source || target.Source is not (CalendarSource.Exchange or CalendarSource.ICloud))
            throw new InvalidOperationException("Изменить эту встречу нельзя.");
        var whole = target.Recurring && cmd.WholeSeries == true;
        var full = whole || !SyncService.IsNear(target.StartUtc);
        switch (type)
        {
            case "deleteEvent":
                if (!target.CanDelete || !source.CanDelete || target.Scheduled)
                    throw new InvalidOperationException("Удаление встречи недоступно.");
                if (isExchange)
                {
                    if (whole) throw new InvalidOperationException("В Exchange выбери одну встречу.");
                    await Exchange.DeleteEventAsync(target, false);
                }
                else
                {
                    if (target.Recurring && cmd.WholeSeries == null)
                        throw new InvalidOperationException("Укажи, какую часть ряда удалить.");
                    await Cloud.DeleteEventAsync(target, cmd.WholeSeries);
                }
                return new(full || target.Recurring);

            case "respond":
                if (invitation == null)
                    throw new InvalidOperationException("Сначала проверь приглашение и подтверди ответ.");
                invitation.Authorize(cmd, snapshot, sync.Progress, DateTime.UtcNow);
                if (!target.CanRespond || !source.CanEdit) throw new InvalidOperationException("Ответить на приглашение нельзя.");
                var kind = cmd.Response switch
                {
                    "accepted" => ResponseKind.Accepted,
                    "tentative" => ResponseKind.Tentative,
                    "declined" => ResponseKind.Declined,
                    _ => throw new InvalidOperationException("Выбери ответ на приглашение."),
                };
                await Exchange.RespondAsync(target, kind, whole, cmd.Notify);
                return new(full, Notify: cmd.Notify);

            case "setReminders":
                if (!source.CanEdit || !target.CanSetReminders ||
                    cmd.CheckedReminders(target.MultipleReminders) is not { } reminders)
                    throw new InvalidOperationException("Напоминания у этой встречи изменить нельзя.");
                var changed = new EventEdit { Reminders = reminders };
                var id = target.ExternalId;
                if (isExchange) id = await Exchange.UpdateEventAsync(target, changed, whole, false);
                else await Cloud.UpdateEventAsync(target, changed, whole);
                return new(full, target.CalendarId, id, target.StartUtc);

            case "moveEvent":
            case "copyEvent":
            case "updateEvent" when cmd.CalendarId != null && cmd.CalendarId != target.CalendarId:
                if (confirmation == null)
                    throw new InvalidOperationException("Сначала открой предпросмотр и подтверди действие.");
                var choice = TransferChoice.Resolve(snapshot, cmd, out _);
                var mode = type == "copyEvent" ? TransferMode.Copy : TransferMode.Move;
                confirmation.Approval.Authorize(choice, cmd, mode, DateTime.UtcNow);
                if (choice.Edit.TimeChanged) CheckWindow(choice.Edit.StartUtc!.Value, choice.Edit.EndUtc!.Value);
                var created = await new CalendarTransfer(exchange, icloud).ExecuteAsync(confirmation.Prepared, mode);
                return new(true, choice.Destination.Id, created, confirmation.TargetStart);

            case "updateEvent":
                if (cmd.PreviewToken != null || !target.CanEdit || !source.CanEdit)
                    throw new InvalidOperationException("Эту встречу изменить нельзя.");
                var edit = ParseEdit(cmd, isExchange);
                var newStart = edit.StartUtc ?? target.StartUtc;
                if (!whole && edit.TimeChanged) CheckWindow(newStart, edit.EndUtc!.Value);
                var externalId = target.ExternalId;
                if (!edit.IsEmpty)
                {
                    if (isExchange) externalId = await Exchange.UpdateEventAsync(target, edit, whole, cmd.Notify);
                    else await Cloud.UpdateEventAsync(target, edit, whole);
                }
                return new(full || !SyncService.IsNear(newStart), target.CalendarId, externalId, newStart);
            default:
                throw new InvalidOperationException("Неизвестная команда календаря.");
        }
    }

    internal static EventEdit ParseEdit(CalendarCommand cmd, bool allowPeople)
    {
        if (cmd.Subject?.Trim().Length == 0) throw new InvalidOperationException("Тема не может быть пустой.");
        if (cmd.Attendees != null && (!allowPeople ||
            cmd.Attendees.Any(s => string.IsNullOrWhiteSpace(s) || !MailAddress.TryCreate(s, out _))))
            throw new InvalidOperationException("Проверь состав участников.");
        DateTime? start = null, end = null;
        if (cmd.StartLocal != null || cmd.EndLocal != null) (start, end) = cmd.Times(31);
        return new EventEdit
        {
            Subject = cmd.Subject?.Trim(),
            StartUtc = start,
            EndUtc = end,
            Body = cmd.Body?.Replace("\r\n", "\n").Trim(),
            Attendees = cmd.Attendees?.Select(s => s.Trim()).ToArray(),
        };
    }

    private void CheckWindow(DateTime start, DateTime end)
    {
        if (!sync.HasLoadedWindow || start < sync.LoadedFromUtc || start >= sync.LoadedToUtc || end > sync.LoadedToUtc)
            throw new InvalidOperationException("Выбери время в загруженном диапазоне календаря.");
    }

    private async Task<WriteResult> CreateAsync(CalendarCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.Subject)) throw new InvalidOperationException("Заполни тему.");
        var (start, end) = cmd.Times(1);
        if (cmd.FromSearch) Availability.ValidateChoice(cmd);
        if (cmd.FromSearch && !await sync.RefreshNowAsync(full: true))
            throw new InvalidOperationException("Не удалось проверить занятость всех календарей. Повтори после обновления.");

        var snapshot = Snapshot;
        var calendar = Calendar(snapshot, cmd.CalendarId);
        if (!TransferChoice.CanCreate(calendar)) throw new InvalidOperationException("В выбранный календарь нельзя добавлять события.");
        CheckWindow(start, end);
        if (cmd.FromSearch)
        {
            CheckWindow(start.AddMinutes(-cmd.Before), end.AddMinutes(cmd.After));
            Availability.CheckSelection(cmd, snapshot, start, end, DateTime.UtcNow);
        }

        // Создаётся только личный блок без участников и исходящих приглашений.
        var reminders = cmd.CheckedReminders(calendar.Source == CalendarSource.ICloud);
        var created = calendar.Source switch
        {
            CalendarSource.Exchange => await Exchange.CreateAsync(cmd.Subject.Trim(), start, end, reminders: reminders),
            CalendarSource.ICloud => await Cloud.CreateAsync(calendar.Id, cmd.Subject.Trim(), start, end, reminders: reminders),
            _ => throw new InvalidOperationException("Календарь не поддерживает создание событий."),
        };
        return new(!SyncService.IsNear(start), calendar.Id, created, start);
    }
}
