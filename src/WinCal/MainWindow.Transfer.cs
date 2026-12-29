using System.Text.Json;
using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

namespace WinCal;

public partial class MainWindow
{
    private CancellationTokenSource? _previewRead;
    private string? _previewId;
    private TransferConfirmation? _confirmation;

    // Обработчики выполняются в диспетчере окна. Закрытие старого диалога
    // не должно отменять новый. Отмена чтения никогда не прерывает начатую запись.
    private void CancelTransfer(string? requestId = null)
    {
        if (requestId != null && requestId != _previewId) return;
        var read = _previewRead;
        _previewRead = null;
        _previewId = null;
        _confirmation = null;
        read?.Cancel();
    }

    private async Task PreviewTransferAsync(JsonElement payload)
    {
        if (_privacy.Active || payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("requestId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } requestId || !Guid.TryParseExact(requestId, "D", out _)) return;
        CancelTransfer();
        if (_busy || _sync is not { } sync)
        {
            Post("transferPreview", new { requestId, ok = false, message = "Дождись завершения текущего действия." });
            return;
        }

        using var cts = new CancellationTokenSource();
        _previewRead = cts;
        _previewId = requestId;
        bool Current() => _previewRead == cts && !cts.IsCancellationRequested && _sync == sync && !_privacy.Active;
        try
        {
            var command = payload.Deserialize<CalendarCommand>(Bridge.Json) ?? throw new JsonException();
            var confirmation = await new CalendarCommands(sync, _exchange, _icloud).PreviewAsync(command, cts.Token);
            if (!Current()) return;
            _confirmation = confirmation;
            Post("transferPreview", confirmation.ForWindow());
        }
        catch (Exception ex)
        {
            if (!Current()) return;
            // Журналу не нужны путь ресурса CalDAV и текст из ответа провайдера.
            Log.Warn($"Предпросмотр недоступен ({ex.GetType().Name})");
            _confirmation = null;
            var message = ex switch
            {
                SourceAuthException => "Вход отклонён. Проверь доступы и паузу в «Синхронизации».",
                InvalidOperationException or NotSupportedException => ex.Message,
                JsonException => "Проверь данные встречи.",
                _ => "Не удалось прочитать встречу. Проверь синхронизацию обоих календарей.",
            };
            Post("transferPreview", new { requestId, ok = false, message });
        }
        finally
        {
            if (_previewRead == cts) _previewRead = null;
        }
    }

    // Не выбираем запись только по совпадению темы и времени. Старая версия
    // снимка при сбое не доказывает, что исходник всё ещё существует.
    private static CalEvent? VerifiedSource(TransferConfirmation transfer, CalendarSnapshot? before, CalendarSnapshot? after)
    {
        var item = transfer.Prepared.Target;
        var original = new WriteResult(true, item.CalendarId, item.ExternalId, item.StartUtc);
        // Если PUT iCloud прошёл, а MOVE не подтверждён, в исходном календаре
        // могут остаться уже исправленные часы при прежнем UID.
        return original.FindEvent(after, before) ??
            (item.Source == CalendarSource.ICloud && transfer.Prepared.Destination.Source == CalendarSource.ICloud &&
             transfer.TargetStart != item.StartUtc ? (original with { Start = transfer.TargetStart }).FindEvent(after, before) : null);
    }

    private Task<string?> TargetKeyAsync(TransferConfirmation? transfer, WriteResult result,
        CalendarSnapshot? after, CalendarSnapshot? before) =>
        result.FindTransferKeyAsync(after, before,
            transfer?.Prepared.Target.Recurring == true && _exchange != null ? _exchange.FindTransferredOccurrenceAsync : null);
}
