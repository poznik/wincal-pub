using WinCal.Core.Model;

namespace WinCal;

/// <summary>
/// Перевод модели в то, что понимает вёрстка. Времена отдаём в местной зоне
/// готовой строкой: сетка дня рисуется в зоне машины, и переводить их в
/// JavaScript второй раз незачем.
/// </summary>
internal static class UiMapper
{
    public static object Calendar(CalendarInfo c, int pending) => new
    {
        id = c.Id,
        name = c.Name,
        color = c.Color,
        group = c.Group,
        canCreate = c.CanCreate,
        pending,
    };

    public static object Event(CalEvent e) => new
    {
        id = e.Key,
        calendarId = e.CalendarId,
        subject = e.Subject,
        startLocal = e.StartUtc.ToLocalTime().ToString("s"),
        endLocal = e.EndUtc.ToLocalTime().ToString("s"),
        allDay = e.AllDay,
        busy = e.BlocksTime,
        location = e.Location,
        joinUrl = e.JoinUrl,
        body = e.Body,
        organizer = e.OrganizerName,
        response = Response(e.MyResponse),
        canRespond = e.CanRespond,
        canEdit = e.CanEdit,
        recurring = e.Recurring,
        recurrenceText = e.RecurrenceText,
        reminders = e.Reminders,
        canSetReminders = e.CanSetReminders,
        multipleReminders = e.MultipleReminders,
        attendees = e.Attendees.Select(a => new
        {
            name = a.Name,
            // Адрес нужен правке состава: участника узнают по нему, а не по имени
            email = a.Email,
            response = Response(a.Response),
            optional = a.Optional,
            organizer = a.Organizer,
        }),
    };

    // Нижняя полоса следит за сегодняшним днём, даже когда сетку перелистнули
    // за пределы ±7 дней. Подробности по-прежнему загружаем по выбору даты.
    public static IEnumerable<object> MonitorEvents(IEnumerable<CalEvent> events, DateTime today)
    {
        var until = today.AddDays(2);
        return events.Where(e => !e.AllDay && e.MyResponse != ResponseKind.Declined &&
                e.EndUtc.ToLocalTime() > today && e.StartUtc.ToLocalTime() < until)
            .Select(e => new
            {
                id = e.Key,
                calendarId = e.CalendarId,
                subject = e.Subject,
                startLocal = e.StartUtc.ToLocalTime().ToString("s"),
                endLocal = e.EndUtc.ToLocalTime().ToString("s"),
                response = Response(e.MyResponse),
            });
    }

    // В списке приглашений нужны и дальние даты. Описания и участников передаём
    // только после перехода на день, в обычном снимке.
    public static object Invitation(CalEvent e, IReadOnlyList<CalEvent> events) => new
    {
        id = e.Key,
        calendarId = e.CalendarId,
        subject = e.Subject,
        startLocal = e.StartUtc.ToLocalTime().ToString("s"),
        endLocal = e.EndUtc.ToLocalTime().ToString("s"),
        allDay = e.AllDay,
        organizer = e.OrganizerName,
        conflicts = events.Where(e.ConflictsWith)
            .Select(other => new { calendarId = other.CalendarId, subject = other.Subject }),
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
