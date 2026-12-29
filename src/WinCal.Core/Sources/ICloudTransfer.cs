using System.Text;
using Ical.Net;
using Ical.Net.CalendarComponents;
using Ical.Net.DataTypes;

using WinCal.Core.Model;

namespace WinCal.Core.Sources;

public sealed partial class ICloudSource
{
    internal async Task<(CalendarInfo Calendar, EventSeries Series)> ReadForExchangeAsync(CalEvent target,
        CancellationToken ct)
    {
        var current = await ReadCurrentAsync(target, edit: false, delete: false, ct).ConfigureAwait(false);
        CheckTransfer(current.Calendar);
        var series = ToTransfer(current.Calendar) with { Revision = target.Revision };
        return (current.Collections[target.CalendarId].Info, series);
    }

    private static void CheckTransfer(Calendar calendar)
    {
        if (!string.IsNullOrEmpty(calendar.Method) || calendar.Events.Any(e => e.Organizer != null ||
            e.Attendees.Count != 0 || e.Alarms.Any(a => a.Action?.Equals("EMAIL", StringComparison.OrdinalIgnoreCase) == true)))
            throw new InvalidOperationException("Встречу с организатором, участниками или рассылкой копировать и переносить нельзя.");
        var master = calendar.Events.Single(e => e.RecurrenceIdentifier is null);
        if (master.Start is not { HasTime: true } || Cancelled(master))
            throw new InvalidOperationException("Нужна действующая встреча с указанным временем.");
    }

    private static bool Cancelled(CalendarEvent item) =>
        string.Equals(item.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    // Создание отделено от подготовки. Ошибка чтения ACL до PUT не означает,
    // что копия могла появиться, и отличима от потери ответа на сам PUT.
    internal async Task<Func<CancellationToken, Task<string>>> PrepareCreateAsync(string calendarId,
        EventSeries series, CancellationToken ct)
    {
        if (series.Rule is null && series.DeletedUtc.Count > 0)
            throw new InvalidOperationException("У одиночного события не может быть исключений повтора");
        var calendars = await CollectionsAsync(refresh: true, ct).ConfigureAwait(false);
        var calendar = RequireCollection(calendars, calendarId, c => c.CanCreate);
        var uid = NewUid();
        var text = BuildSeries(series, uid, series.Rule is null ? "UTC" : LocalZoneId());
        return token => CreateResourceAsync(calendar, uid, text, token);
    }

    private static string NewUid() => Guid.NewGuid().ToString("N").ToUpperInvariant();

    private async Task<string> CreateResourceAsync(Collection calendar, string uid, string text, CancellationToken ct)
    {
        await WriteAsync(HttpMethod.Put, new Uri(calendar.Url, uid + ".ics"), null, ct, text).ConfigureAwait(false);
        return uid;
    }

    internal async Task<TransferInspection> InspectNativeAsync(CalEvent target, string destinationId,
        EventEdit edit, bool canMove, CancellationToken ct)
    {
        var current = await ReadCurrentAsync(target, edit: false, delete: false, ct).ConfigureAwait(false);
        var destination = RequireCollection(current.Collections, destinationId, c => c.CanCreate && c.Id != target.CalendarId);
        canMove &= CalendarTransfer.AllowMove(current.Collections[target.CalendarId].Info);
        var calendar = current.Calendar;
        CheckTransfer(calendar);
        var master = calendar.Events.Single(e => e.RecurrenceIdentifier is null);
        if (target.Recurring) FindOccurrence(calendar, target.StartUtc);
        else if (MomentUtc(master.Start!) != target.StartUtc) throw Conflict();

        var warnings = new List<string>();
        var oldReminders = ReadReminders(master, Length(master));
        var text = edit.IsEmpty ? null : ApplyEdit(calendar, target.StartUtc, edit, false);
        if (text is not null && canMove)
            warnings.Add("При переносе iCloud сначала сохранит правки в исходнике. Если перенос не удастся, правки останутся.");

        var overrides = calendar.Events.Where(e => e.RecurrenceIdentifier != null).ToArray();
        var deleted = master.ExceptionDates.GetAllDates().Select(MomentUtc)
            .Concat(overrides.Where(Cancelled).Select(e => MomentUtc(e.RecurrenceIdentifier!.StartTime)))
            .Distinct().Order().ToArray();
        var modified = overrides.Where(e => !Cancelled(e)).Select(e => MomentUtc(e.Start!)).Order().ToArray();
        if (modified.Length != 0)
            warnings.Add("Показаны данные основной встречи. У изменённых дат сохранятся время, описание и напоминания.");
        if (calendar.Events.Any(e => e.Alarms.Any(a => a.Trigger?.IsRelative == false)))
            warnings.Add("Абсолютные напоминания сохранят исходный момент срабатывания.");

        // Ссылки на вложения CalDAV могут быть привязаны к исходному ресурсу.
        // Перемещение остаётся доступным серверу, если сам ресурс не меняется.
        var attachments = calendar.Events.Any(e => e.Attachments.Count > 0);
        if (attachments && (!canMove || !edit.IsEmpty))
            throw new NotSupportedException("Событие с вложениями можно только переместить внутри iCloud без правок.");
        var uid = NewUid();
        var copy = attachments ? null : CopyResource(text ?? current.Text, uid, calendar.Events.Count);
        var zone = ZoneLabel(master.Start!);
        var start = MomentUtc(master.Start!);
        var length = Length(master);
        var end = start + length;
        if (end <= start) throw new InvalidOperationException("У события нет определённой длительности.");
        var preview = new TransferPreview(master.Summary ?? "", start, end, target.Recurring,
            target.Recurring ? DescribeNative(master) : null, [.. ReadReminders(master, length)],
            deleted, modified, target.Recurring ? Upcoming(calendar, target.StartUtc, ct) : [start],
            calendar.Events.Any(IsPrivate), IsFree(master), calendar.Events.Any(e => !string.IsNullOrEmpty(e.Description)),
            calendar.Events.Any(e => !string.IsNullOrEmpty(e.Location)), [.. warnings], zone, zone, canMove,
            copy != null, canMove ? null : CalendarTransfer.NoMove, copy is null ? "Вложение нельзя безопасно скопировать." : null)
        {
            SourceReminders = [.. oldReminders],
        };

        return new TransferInspection(preview, current.Tag.ToString(), async (mode, token) =>
        {
            if (mode == TransferMode.Copy)
                return await EventTransfer.WriteAsync(() => CreateResourceAsync(destination, uid, copy!, token), null)
                    .ConfigureAwait(false);
            try
            {
                await MoveCurrentAsync(current, destination, text, token).ConfigureAwait(false);
                return target.ExternalId;
            }
            catch (Exception ex) when (EventTransfer.Uncertain(ex))
            {
                throw new TransferIncompleteException("iCloud не подтвердил изменение. Проверь оба календаря перед повтором.", inner: ex);
            }
        });
    }

    // Не собираем ряд из видимых дат и не заменяем UID вложенных VALARM.
    // Сохраняем исходные свойства, переносы строк, VTIMEZONE и расширения Apple.
    internal static string CopyResource(string text, string uid, int expected)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var result = new StringBuilder(text.Length);
        int depth = 0, calendars = 0, events = 0, replaced = 0;
        bool inEvent = false, hasUid = false;
        static InvalidOperationException Invalid() =>
            new("Не удалось однозначно определить состав события iCloud. Копия не создана.");
        for (var i = 0; i < lines.Length; i++)
        {
            var first = i;
            var line = lines[i];
            while (i + 1 < lines.Length && lines[i + 1] is [' ' or '\t', ..]) i++;
            // Сложенные строки UID допустимы даже у очень длинных внешних идентификаторов.
            if (line.StartsWith("BEGIN:", StringComparison.OrdinalIgnoreCase))
            {
                if (++depth == 1)
                {
                    if (!line.Equals("BEGIN:VCALENDAR", StringComparison.OrdinalIgnoreCase)) throw Invalid();
                    calendars++;
                }
                else if (depth == 2)
                {
                    inEvent = line.Equals("BEGIN:VEVENT", StringComparison.OrdinalIgnoreCase);
                    if (inEvent) { events++; hasUid = false; }
                    else if (!line.Equals("BEGIN:VTIMEZONE", StringComparison.OrdinalIgnoreCase)) throw Invalid();
                }
            }
            else if (line.StartsWith("END:", StringComparison.OrdinalIgnoreCase))
            {
                if (depth == 2 && inEvent && !hasUid) throw Invalid();
                if (--depth < 0) throw Invalid();
            }
            else if (depth == 2 && inEvent && line.StartsWith("UID:", StringComparison.OrdinalIgnoreCase))
            {
                if (hasUid) throw Invalid();
                hasUid = true;
                replaced++;
                result.Append("UID:").Append(uid).Append("\r\n");
                continue;
            }
            for (var j = first; j <= i; j++)
            {
                result.Append(lines[j]);
                if (j + 1 < lines.Length) result.Append("\r\n");
            }
        }
        if (depth != 0 || calendars != 1 || events != expected || replaced != expected) throw Invalid();
        return result.ToString();
    }

    private static string ZoneLabel(CalDateTime date) =>
        date.IsFloating ? "Местное время без привязки к зоне" : date.TzId ?? "UTC";

    private static string DescribeNative(CalendarEvent master)
    {
        var rules = new List<string>();
        foreach (var rule in master.RecurrenceRules)
        {
            try { rules.Add(SeriesRule.Parse(rule.ToString()!, master.Start!.Value).Description()); }
            catch (NotSupportedException)
            {
                rules.Add("Особое правило iCloud" + (rule.Count is { } count ? $" · всего {count}" :
                    rule.Until is { } last ? $" · по {last.Date:dd.MM.yyyy}" : " · без окончания"));
            }
        }
        var extra = master.RecurrenceDates.GetAllDates().Concat(master.RecurrenceDates.GetAllPeriods().Select(p => p.StartTime));
        if (extra.MaxBy(MomentUtc) is { } lastDate)
            rules.Add($"Отдельные даты iCloud по {lastDate.Date:dd.MM.yyyy}");
        return string.Join(" · ", rules);
    }

    // Строим расписание из переносимого правила, включая даты за границами
    // синхронизации. Первое вхождение в диалоге — то, на котором его открыли.
    internal static IReadOnlyList<DateTime> TransferDates(EventSeries series, DateTime selectedUtc, CancellationToken ct)
    {
        if (series.Rule == null) return [series.StartUtc];
        var datesOnly = series with { DeletedUtc = [], Reminders = [], Location = null, Body = null, Subject = "" };
        var calendar = LoadResource(BuildSeries(datesOnly, "preview", LocalZoneId()));
        return Upcoming(calendar, selectedUtc, ct, series.DeletedUtc);
    }

    private static IReadOnlyList<DateTime> Upcoming(Calendar calendar, DateTime selectedUtc, CancellationToken ct,
        IReadOnlyList<DateTime>? deleted = null)
    {
        // Exchange применяет EXDATE удалением уже после создания мастера.
        // Сначала убеждаемся, что в новом ряду такие даты действительно есть.
        var excluded = new SortedSet<DateTime>(deleted ?? []);
        var dates = new List<DateTime>(5);
        var from = excluded.Count > 0 && excluded.Min < selectedUtc ? excluded.Min : selectedUtc;
        foreach (var e in Expand(calendar, "", from, DateTime.MaxValue.AddDays(-2), null, null, ct))
        {
            if (!excluded.Remove(e.StartUtc) && dates.Count < 5 && e.StartUtc >= selectedUtc)
                dates.Add(e.StartUtc);
            if (excluded.Count == 0 && dates.Count == 5) break;
            if (excluded.Count > 0 && e.StartUtc > excluded.Min) break;
        }
        if (excluded.Count != 0)
            throw new InvalidOperationException("В новом ряду нет исключённой даты. Сохранить все исключения не удастся.");
        if (dates.Count == 0 || dates[0] != selectedUtc)
            throw new InvalidOperationException("Не удалось подтвердить выбранную дату ряда. Обнови календарь.");
        return dates;
    }
}
