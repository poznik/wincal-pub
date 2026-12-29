using System.Text.Json;
using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal;

public partial class MainWindow
{
    private InvitationConfirmation? _invitation;

    private void ShowInvitation(JsonElement payload)
    {
        if (_privacy.Active || payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("requestId", out var id) || id.ValueKind != JsonValueKind.String ||
            id.GetString() is not { } requestId || !Guid.TryParseExact(requestId, "D", out _)) return;
        try
        {
            if (_busy || _sync?.Latest is not { } snapshot)
                throw new InvalidOperationException("Дождись загрузки календаря и завершения текущего действия.");
            var cmd = payload.Deserialize<CalendarCommand>(Bridge.Json) ?? throw new JsonException();
            if (cmd.Response != null)
            {
                _invitation = null;
                CancelTransfer();
            }
            var preview = InvitationConfirmation.Prepare(cmd, snapshot, _sync.Progress, DateTime.UtcNow);
            if (cmd.Response != null) _invitation = preview;
            Post("invitationDetails", preview.Details);
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось проверить приглашение ({ex.GetType().Name})");
            Post("invitationDetails", new
            {
                requestId, ok = false,
                message = ex is InvalidOperationException ? ex.Message : "Не удалось проверить приглашение. Обнови календарь.",
            });
        }
    }

    private async Task<InvitationConfirmation> RecheckInvitationAsync(CalendarCommand cmd, SyncService sync)
    {
        var confirmation = _invitation;
        try
        {
            if (confirmation == null || !confirmation.Matches(cmd, DateTime.UtcNow) || sync.Latest is not { } snapshot)
                throw new InvalidOperationException("Подтверждение устарело. Открой приглашение заново.");
            var item = CalendarCommands.Resolve(snapshot, cmd);
            var full = cmd.WholeSeries == true || !SyncService.IsNear(item.StartUtc) || !SyncService.IsNear(item.EndUtc);
            // Неудача iCloud не лишает возможности ответить в Exchange.
            // Неполные сведения о конфликтах требуют отдельного просмотра.
            var before = snapshot.LastRead.GetValueOrDefault(CalendarSource.Exchange);
            await sync.RefreshNowAsync(full);
            if (_sync != sync || _privacy.Active || confirmation != _invitation ||
                sync.Latest is not { } fresh || fresh.Failures.Any(f => f.Source == CalendarSource.Exchange) ||
                fresh.LastRead.GetValueOrDefault(CalendarSource.Exchange) is not { } read || read == before ||
                !read.Covers(item.StartUtc, item.EndUtc))
                throw new InvalidOperationException("Не удалось подтвердить актуальность приглашения. Проверь синхронизацию.");
            return confirmation;
        }
        finally { _invitation = null; }
    }
}
