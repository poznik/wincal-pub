using WinCal.Core.Sources;

namespace WinCal.Core.Model;

/// <summary>Запрос мог изменить календарь. Повторять его без перечитывания нельзя.</summary>
public sealed class TransferIncompleteException(string message, string? externalId = null, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    public string? ExternalId { get; } = externalId;
}

/// <summary>
/// Два сервиса не дают общей транзакции. Только подтверждённая копия позволяет
/// удалить неизменённый исходник. О неоднозначном результате сообщаем отдельно.
/// </summary>
internal static class EventTransfer
{
    internal static EventSeries Apply(CalEvent target, EventEdit edit, EventSeries original)
    {
        if (target.Recurring != (original.Rule != null) || string.IsNullOrEmpty(original.Revision))
            throw new InvalidOperationException("Состав или версия события не подтверждены. Обнови календарь.");
        if (target.Source == CalendarSource.ICloud &&
            (original.Reminders.Count > 1 || original.Reminders.Any(m => m < 0)))
            throw new InvalidOperationException("Exchange не сохранит все напоминания. Измени их перед переносом.");

        return original with
        {
            Subject = edit.Subject ?? original.Subject,
            StartUtc = edit.StartUtc ?? original.StartUtc,
            EndUtc = edit.EndUtc ?? original.EndUtc,
            Body = edit.Body ?? original.Body,
        };
    }

    internal static bool Uncertain(Exception ex) =>
        ex is OperationCanceledException or IOException or TimeoutException ||
        ex is HttpRequestException http && (http.StatusCode is null or System.Net.HttpStatusCode.RequestTimeout ||
                                             (int)http.StatusCode >= 500);

    internal static async Task<string> WriteAsync(Func<Task<string>> copy, Func<Task>? remove)
    {
        string id;
        try { id = await copy().ConfigureAwait(false); }
        catch (Exception ex) when (Uncertain(ex))
        {
            throw new TransferIncompleteException(
                "Создание копии не подтверждено. Исходник сохранён. Проверь оба календаря перед повтором.", inner: ex);
        }
        if (string.IsNullOrWhiteSpace(id))
            throw new TransferIncompleteException("Копия не подтверждена. Исходник сохранён. Проверь оба календаря.");
        if (remove is null) return id;
        try { await remove().ConfigureAwait(false); }
        catch (Exception ex)
        {
            throw new TransferIncompleteException(
                "Копия создана. Удаление исходника не подтверждено. Проверь оба календаря и не повторяй перенос.", id, ex);
        }
        return id;
    }
}
