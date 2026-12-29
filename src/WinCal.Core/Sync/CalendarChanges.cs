using System.Security.Cryptography;
using System.Text;
using WinCal.Core.Model;

namespace WinCal.Core.Sync;

[Flags]
public enum ChangeKind
{
    None = 0, Added = 1, Moved = 2, Duration = 4, Subject = 8, Location = 16,
    Cancelled = 32, Missing = 64, Conflict = 128,
}

/// <summary>Подтверждённый ключ для перехода есть только у живой встречи в текущем сеансе.</summary>
public sealed record ChangeItem(CalendarSource Source, string CalendarId, string Subject,
    DateTime StartUtc, DateTime EndUtc, bool AllDay, string? Location, bool Private, string? Key = null)
{
    /// <summary>Дата для перехода. После нового переноса отличается от исторической даты карточки.</summary>
    public DateTime? CurrentStartUtc { get; init; }

    internal static ChangeItem From(CalEvent e) => new(e.Source, e.CalendarId,
        e.Private ? "Занято" : Short(e.Subject), e.StartUtc, e.EndUtc, e.AllDay,
        e.Private || string.IsNullOrWhiteSpace(e.Location) ? null : Short(e.Location), e.Private);

    internal ChangeItem Mask() => this with { Private = true, Subject = "Занято", Location = null };

    // В историю не копируем произвольно длинные поля из внешнего календаря.
    private static string Short(string value) => value.Length <= 160 ? value :
        value[..(char.IsHighSurrogate(value[158]) ? 158 : 159)] + "…";

    internal ChangeKind Compare(ChangeItem other)
    {
        var result = ChangeKind.None;
        if (StartUtc != other.StartUtc || AllDay != other.AllDay) result |= ChangeKind.Moved;
        if (EndUtc - StartUtc != other.EndUtc - other.StartUtc) result |= ChangeKind.Duration;
        if (!Private && !other.Private)
        {
            if (Subject != other.Subject) result |= ChangeKind.Subject;
            if (Location != other.Location) result |= ChangeKind.Location;
        }
        return result;
    }
}

/// <summary>Id относится к конкретной версии карточки. У пересечения встречи лежат в After и Related.</summary>
public sealed record CalendarChange(string Id, ChangeKind Kind, DateTime DetectedUtc,
    ChangeItem? Before, ChangeItem? After, ChangeItem? Related, int OverlapMinutes, bool Mine, bool Seen);

// В кэше нет CalEvent, полных сетевых идентификаторов, ссылок для перехода и данных команд.
internal sealed record ChangeCard(string Identity, string? OtherIdentity, CalendarChange Value);

internal sealed record CalendarAccess(bool Create, bool Edit, bool Delete, CalendarPermissions? Effective)
{
    internal static CalendarAccess From(CalendarInfo c) => new(c.CanCreate, c.CanEdit, c.CanDelete, c.EffectiveRights);
}

internal sealed record ChangeBase(CalendarSource Source, string CalendarId, CalendarAccess Access,
    SyncWindow Last, SyncWindow? Full, TrackedEvent[] Items, string[] Ambiguous)
{
    internal bool Covers(ChangeItem e) => Last.Covers(e.StartUtc, e.EndUtc)
        || Full?.Covers(e.StartUtc, e.EndUtc) == true;
}

// При ближнем опросе пропавшая встреча могла переехать на дальнюю дату.
// До полного ответа её сохраняем для сравнения, но не учитываем в пересечениях.
internal sealed record TrackedEvent(string Id, ChangeItem Item, bool Busy, BusySlot? Paired, bool Pending = false)
{
    internal BusySlot Slot => Busy ? new(Item.StartUtc, Item.EndUtc) : default;

    internal static string? Identity(CalEvent e)
    {
        var uid = string.IsNullOrWhiteSpace(e.SeriesUid) ? e.ExternalId : e.SeriesUid;
        if (string.IsNullOrWhiteSpace(uid)) return null;
        // Если EWS не отдал исходный слот изменённого вхождения, новое
        // время не идентифицирует его среди других вхождений того же ряда.
        var anchor = e.Recurring ? e.OriginalStartUtc?.Ticks ?? -2 : -1;
        if (anchor == -2)
        {
            if (string.IsNullOrEmpty(e.ExternalId)) return null;
            uid = e.ExternalId;
            if (e.Source == CalendarSource.ICloud) anchor = e.StartUtc.Ticks;
        }
        var text = FormattableString.Invariant($"{(int)e.Source}:{e.CalendarId.Length}:{e.CalendarId}:{anchor}:{uid}");
        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

// null означает отсутствие достоверной базы, default(BusySlot) — свободное время.
internal readonly record struct BusySlot(DateTime Start, DateTime End)
{
    internal bool Overlaps(BusySlot other) =>
        Start < End && other.Start < other.End && Start < other.End && other.Start < End;
}
