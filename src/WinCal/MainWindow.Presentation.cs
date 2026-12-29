using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal;

public partial class MainWindow
{
    // Канал читается в отдельном потоке. Состояние меняем одной ссылкой.
    private volatile PresentationSettings _privacy = PresentationSettings.Load().At(DateTime.UtcNow);
    private CalendarHotkeys? _hotkeys;
    internal PresentationSettings Presentation => _privacy;
    internal bool PrivacyKeyAvailable => _hotkeys?.Privacy == true;
    internal bool JoinKeyAvailable => _hotkeys?.Join == true;

    private void SendPrivacy()
    {
        Post("privacy", new
        {
            _privacy.Mode, _privacy.LastMode, _privacy.UntilUtc, _privacy.ProtectPipe,
            privacyHotkey = PrivacyKeyAvailable, joinHotkey = JoinKeyAvailable,
        });
        if (!_privacy.Active) SendMeetingSettings();
    }

    private void SendMeetingSettings(string? error = null, bool saved = false) =>
        Post("meetingSettings", new
        {
            domains = _privacy.MeetingDomains, joinHotkey = JoinKeyAvailable, privacyHotkey = PrivacyKeyAvailable,
            error, saved,
        });

    private void SaveMeetingDomains(JsonElement value)
    {
        if (_privacy.Active) return;
        try
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("domains", out var raw) ||
                raw.Deserialize<string[]>(Bridge.Json) is not { } domains || domains.Any(d => d == null))
                throw new JsonException();
            var updated = _privacy with { MeetingDomains = MeetingLinks.NormalizeDomains(domains) };
            if (!updated.Save()) { SendMeetingSettings("Не удалось сохранить список на диске."); return; }
            _privacy = updated;
            SendMeetingSettings(saved: true);
            RefreshPresentation();
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or InvalidOperationException or FormatException)
        {
            SendMeetingSettings(ex is InvalidOperationException ? ex.Message : "Укажи домены без схемы, порта и пути.");
        }
    }

    private void SetPrivacy(JsonElement change)
    {
        if (change.ValueKind != JsonValueKind.Object) return;
        var next = _privacy;
        if (change.TryGetProperty("mode", out var mode))
        {
            var minutes = change.TryGetProperty("minutes", out var length) ? length.GetInt32() : 0;
            next = next.Select(mode.GetString() ?? "", minutes, DateTime.UtcNow);
        }
        if (change.TryGetProperty("protectPipe", out var protect))
            next = next with { ProtectPipe = protect.GetBoolean() };
        ApplyPrivacy(next);
    }

    internal void TogglePrivacy() => ApplyPrivacy(_privacy.Toggle());

    internal void ChoosePrivacy(string mode, int minutes) =>
        ApplyPrivacy(_privacy.Select(mode, minutes, DateTime.UtcNow));

    private void CheckExpiry()
    {
        if (_confirmation?.Approval.ExpiresUtc <= DateTime.UtcNow) CancelTransfer();
        var next = _privacy.At(DateTime.UtcNow);
        if (next != _privacy) ApplyPrivacy(next);
    }

    private void ApplyPrivacy(PresentationSettings next)
    {
        var changed = next.Mode != _privacy.Mode;
        if (changed) CancelTransfer();
        _privacy = next;
        if (_webReady) SendPrivacy();
        if (changed)
        {
            ResetExploration();
            _invitation = null;
            _inbox = null;
            RefreshPresentation();
            SendChanges();
            if (_webReady && !_privacy.Active && _sync == null) ShowAccounts();
        }
        if (!next.Save() && _webReady)
            Post("joinUnavailable", new { message = "Режим изменён до перезапуска. Запись настроек недоступна." });
    }

    private void RefreshPresentation()
    {
        if (_sync?.Latest is { } snapshot)
        {
            _cards.Refresh(snapshot.Events, _notifier?.LocalStarts ?? [], DateTime.UtcNow, _privacy);
            if (_webReady) SendSnapshot(snapshot);
        }
        else if (_webReady) SendSyncStatus(null);
    }

    private void JoinMessage(string message)
    {
        RestoreFromTray();
        Post("joinUnavailable", new { message });
    }

    private void OpenMeetingLink(JsonElement payload)
    {
        if (payload.Deserialize<LinkRequest>(Bridge.Json) is { } choice &&
            MeetingActions.VerifiedUrl(_sync?.Latest, _privacy, choice) is { } url)
            OpenExternally(url);
        else JoinMessage("Ссылка изменилась или недоступна. Открой встречу заново.");
    }

    internal void JoinNearest()
    {
        var meetings = MeetingActions.Candidates(_sync?.Latest, _privacy, _settings, DateTime.UtcNow);
        JoinOrChoose(meetings);
    }

    private void JoinOrChoose(IReadOnlyList<CalEvent> meetings)
    {
        if (meetings.Count == 0)
        {
            JoinMessage("Нет доступного созвона сейчас или в ближайшие 10 минут. Проверь видимость и синхронизацию.");
            return;
        }
        if (meetings.Count == 1 && MeetingActions.Calls(meetings[0], _privacy) is [var only])
        {
            OpenExternally(only.Url);
            return;
        }
        RestoreFromTray();
        Post("chooseMeeting", new { events = meetings.Select(e => UiMapper.Compact(e, _privacy)) });
    }

    private static string[] ChangedGroups(CalendarSnapshot? snapshot, CalendarCommand cmd)
    {
        if (snapshot == null) return [];
        var source = cmd.Id == null ? null : snapshot.Events.FirstOrDefault(e => e.Key == cmd.Id)?.CalendarId;
        return snapshot.Calendars.Where(c => c.Id == source || c.Id == cmd.CalendarId)
            .Select(c => c.Group).Distinct().ToArray();
    }
}
