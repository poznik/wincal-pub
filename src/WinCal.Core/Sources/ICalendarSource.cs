using WinCal.Core.Model;

namespace WinCal.Core.Sources;

/// <summary>Ошибка входа. Держится отдельно от прочих: после неё синхронизация
/// обязана уйти в долгую паузу, иначе доменная учётка блокируется.</summary>
public sealed class SourceAuthException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Источник календарей — Exchange или iCloud.</summary>
public interface ICalendarSource
{
    CalendarSource Kind { get; }

    /// <summary>Список календарей. Для Exchange это один «Calendar».</summary>
    Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default);

    /// <summary>События в окне времени. Повторы уже развёрнуты.</summary>
    Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default);
}
