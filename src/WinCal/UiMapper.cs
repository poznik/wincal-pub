using WinCal.Core.Model;
using WinCal.Core.Sync;
using WinCal.Core.Settings;

namespace WinCal;

/// <summary>
/// Перевод модели в то, что понимает вёрстка. Времена отдаём в местной зоне
/// готовой строкой: сетка дня рисуется в зоне машины, и переводить их в
/// JavaScript второй раз незачем.
/// </summary>
internal static class UiMapper
{
    public static object Calendar(CalendarInfo c, int pending, PresentationSettings privacy, int index) => new
    {
        id = c.Id,
        name = privacy.Mode == PresentationSettings.Maximum ? "Календарь" :
            privacy.Masks(c) ? $"Календарь {index + 1}" : c.Name,
        color = privacy.Mode == PresentationSettings.Maximum ? "#818994" : c.Color,
        group = privacy.Mode == PresentationSettings.Maximum ? "Календари" : c.Group,
        canCreate = !privacy.Active && TransferChoice.CanCreate(c),
        canEdit = !privacy.Active && c.CanEdit,
        canDelete = !privacy.Active && c.CanDelete,
        pending,
    };

    // Для закрытой записи передаём только поля, нужные для раскладки и фильтров.
    // Данные участников, материалы и текст не должны попадать даже в подсказки.
    public static object Event(CalEvent e, CalendarInfo? calendar, PresentationSettings privacy)
    {
        if (privacy.Masks(e))
            return new
            {
                id = e.Key, calendarId = e.CalendarId, masked = true, subject = "Занято",
                startLocal = e.StartUtc.ToLocalTime().ToString("s"),
                endLocal = e.EndUtc.ToLocalTime().ToString("s"),
                allDay = e.AllDay, busy = e.BlocksTime,
                response = e.MyResponse == ResponseKind.Declined ? "declined" : "accepted",
                canRespond = false, canEdit = false, canDelete = false, canSetReminders = false,
                canCopy = false, canMove = false,
            };

        var links = MeetingLinks.Resolve(e, privacy.MeetingDomains);
        var editable = !privacy.Active && calendar?.CanEdit == true && !string.IsNullOrEmpty(e.Revision);
        return new
        {
            id = e.Key,
            revision = e.Revision,
            calendarId = e.CalendarId,
            subject = e.Subject,
            startLocal = e.StartUtc.ToLocalTime().ToString("s"),
            endLocal = e.EndUtc.ToLocalTime().ToString("s"),
            allDay = e.AllDay,
            busy = e.BlocksTime,
            location = e.Location,
            links,
            joinUrl = links.FirstOrDefault(l => l.Service != null)?.Url,
            body = e.Body,
            organizer = e.OrganizerName,
            organizerEmail = privacy.Active ? null : e.OrganizerEmail,
            response = Response(e.MyResponse),
            canRespond = !privacy.Active && InvitationIndex.CanRespond(e, calendar),
            canEdit = e.CanEdit && editable,
            canCopy = !privacy.Active && calendar != null && TransferChoice.CanCopy(e),
            canMove = !privacy.Active && TransferChoice.CanMove(e, calendar),
            canDelete = !privacy.Active && e.CanDelete && calendar?.CanDelete == true && !string.IsNullOrEmpty(e.Revision),
            recurring = e.Recurring,
            recurrenceText = e.RecurrenceText,
            reminders = e.Reminders,
            canSetReminders = e.CanSetReminders && editable,
            multipleReminders = e.MultipleReminders,
            attendees = e.Attendees.Select(a => new
            {
                name = a.Name,
                email = a.Email,
                response = Response(a.Response),
                optional = a.Optional,
                organizer = a.Organizer,
            }),
        };
    }

    // Нижняя полоса и выбор по горячей клавише обходятся без описания и участников.
    public static object Compact(CalEvent e, PresentationSettings privacy)
    {
        var masked = privacy.Masks(e);
        MeetingLink[] links = masked ? [] : MeetingLinks.Resolve(e, privacy.MeetingDomains)
            .Where(l => l.Service != null).ToArray();
        return new
        {
            id = e.Key,
            calendarId = e.CalendarId,
            masked,
            busy = e.BlocksTime,
            subject = masked ? "Занято" : e.Subject,
            revision = masked ? null : e.Revision,
            startLocal = e.StartUtc.ToLocalTime().ToString("s"),
            endLocal = e.EndUtc.ToLocalTime().ToString("s"),
            response = masked ? "accepted" : Response(e.MyResponse),
            links,
            joinUrl = links.FirstOrDefault()?.Url,
        };
    }

    public static IEnumerable<object> MonitorEvents(IEnumerable<CalEvent> events, DateTime today,
        PresentationSettings? privacy = null)
    {
        privacy ??= new();
        var until = today.AddDays(2);
        return events.Where(e => !e.AllDay && e.MyResponse != ResponseKind.Declined &&
                e.EndUtc.ToLocalTime() > today && e.StartUtc.ToLocalTime() < until)
            .Select(e => Compact(e, privacy));
    }

    // В списке приглашений нужны и дальние даты. Описания и участников передаём
    // только после перехода на день, в обычном снимке.
    public sealed class Inbox
    {
        public CalendarSnapshot Snapshot { get; }
        public Dictionary<string, int> Pending { get; } = [];
        public List<object> Items { get; } = [];

        public Inbox(CalendarSnapshot snapshot, IReadOnlyList<SyncProgress>? progress = null)
        {
            Snapshot = snapshot;
            var events = snapshot.Events;
            if (!events.Any(e => e.MyResponse == ResponseKind.NoResponse && e.CanRespond)) return;

            var index = new InvitationIndex(snapshot, progress, DateTime.UtcNow);
            var calendars = snapshot.Calendars.ToDictionary(c => c.Id);
            var counted = new HashSet<string>();

            foreach (var e in events)
            {
                if (!e.CanRespond || e.MyResponse != ResponseKind.NoResponse) continue;
                // Для сворачивания ряда достаточно ключа первой видимой в снимке
                // даты. Исходный UID не нужен вёрстке и не разрешает запись.
                var seriesId = index.Dates(e)?[0].Key;
                if (seriesId == null || counted.Add(seriesId))
                    Pending[e.CalendarId] = Pending.GetValueOrDefault(e.CalendarId) + 1;
                Items.Add(Invitation(e, seriesId, calendars.GetValueOrDefault(e.CalendarId), index.Intersections(e)));
            }
        }
    }

    private static object Invitation(CalEvent e, string? seriesId, CalendarInfo? calendar,
        InvitationIndex.Conflicts info) => new
    {
        id = e.Key,
        revision = e.Revision,
        seriesId,
        recurring = e.Recurring,
        canRespond = InvitationIndex.CanRespond(e, calendar),
        calendarId = e.CalendarId,
        subject = e.Subject,
        startLocal = e.StartUtc.ToLocalTime().ToString("s"),
        endLocal = e.EndUtc.ToLocalTime().ToString("s"),
        allDay = e.AllDay,
        organizer = e.OrganizerName,
        organizerEmail = e.OrganizerEmail,
        conflictCount = info.ConflictCount,
        conflictMinutes = info.ConflictMinutes,
        fullConflict = info.FullConflict,
        workConflicts = info.WorkConflicts,
        personalConflicts = info.PersonalConflicts,
        incomplete = info.Incomplete,
        conflicts = info.First.Select(pair => new { calendarId = pair.Key, subject = pair.Value }).ToArray(),
    };

    /// <summary>
    /// Ответ на приглашение задаёт вид события в сетке, поэтому названия
    /// совпадают с классами в стилях.
    /// </summary>
    private static string Response(ResponseKind kind) => kind switch
    {
        ResponseKind.Accepted or ResponseKind.Organizer => "accepted",
        ResponseKind.Tentative => "tentative",
        ResponseKind.Declined => "declined",
        ResponseKind.NoResponse => "noreply",
        ResponseKind.Unknown => "unknown",
        _ => "accepted",
    };
}
