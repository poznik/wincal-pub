using WinCal.Core.Model;

namespace WinCal.Core.Sources;

/// <summary>Ошибка входа. Держится отдельно от прочих: после неё синхронизация
/// обязана уйти в долгую паузу, иначе доменная учётка блокируется.</summary>
public sealed class SourceAuthException(string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>Остаток уже начатой паузы после пересоздания клиента.</summary>
    internal TimeSpan? RetryAfter { get; set; }
}

/// <summary>Источник календарей — Exchange или iCloud.</summary>
public interface ICalendarSource
{
    CalendarSource Kind { get; }
    internal CredentialGuard? AuthGuard => null;

    /// <summary>Список календарей. Для Exchange это один «Calendar».</summary>
    Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default);

    /// <summary>Полный опрос обновляет также список календарей и права на них.</summary>
    Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(bool refresh, CancellationToken ct) =>
        GetCalendarsAsync(ct);

    /// <summary>События в окне времени. Повторы уже развёрнуты.</summary>
    Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);

    /// <summary>У нескольких коллекций отмечаем календарь до отправки запроса.
    /// Даже в случае ошибки известно, какой календарь не удалось прочитать.</summary>
    internal Task<IReadOnlyList<CalEvent>> ReadEventsAsync(
        DateTime fromUtc, DateTime toUtc, Action<CalendarInfo> reading, CancellationToken ct) =>
        GetEventsAsync(fromUtc, toUtc, ct);

    // Уведомления об отмене не должны попадать в сетку, занятость или напоминания.
    internal Task<IReadOnlyList<CalEvent>> ReadEventsAsync(DateTime fromUtc, DateTime toUtc,
        Action<CalendarInfo> reading, Action<CalEvent> cancelled, CancellationToken ct) =>
        ReadEventsAsync(fromUtc, toUtc, reading, ct);
}
