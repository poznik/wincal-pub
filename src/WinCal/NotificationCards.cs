using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using Screen = System.Windows.Forms.Screen;

namespace WinCal;

internal delegate void NotificationAction(string action, string key, MeetingAlert.Content shown);

/// <summary>У каждой новой встречи свой целевой экран, уже показанные карточки не прыгают вслед за фокусом.</summary>
internal sealed class NotificationCards(Func<UiSettings> settings, NotificationAction onAction,
    Func<string?, Screen?>? resolve = null)
{
    private readonly List<NotificationWindow> _windows = [];
    private long? _lastSound;

    public bool Preview()
    {
        var start = DateTime.Now.AddMinutes(5);
        var sample = new MeetingAlert.Content("Встреча через 5 мин", "Пример · Обсуждение проекта",
            $"{start:HH:mm} — {start.AddMinutes(30):HH:mm}", true, true, true);
        return ShowCore(null, sample, DateTime.UtcNow.AddMinutes(1));
    }

    public bool Show(CalEvent meeting, MeetingAlert.Content content) =>
        ShowCore(meeting, content, meeting.EndUtc);

    internal static bool Allowed(UiSettings options, CalEvent? meeting) =>
        options.NotificationMode is not ("off" or "windows") &&
        (meeting is null || options.NotificationsEnabled(meeting.CalendarId));

    internal static bool FixedScreen(string? choice) =>
        choice?.StartsWith("screen:", StringComparison.Ordinal) == true;

    private bool ShowCore(CalEvent? meeting, MeetingAlert.Content content, DateTime endUtc)
    {
        var options = settings();
        if (!Allowed(options, meeting)) return false;
        var key = meeting?.Key;
        NotificationWindow? window = null;
        try
        {
            var screen = (resolve ?? NotificationScreens.Resolve)(options.NotificationMonitor);
            if (screen == null) return false;
            foreach (var other in _windows.ToArray())
                if (other.MonitorName != screen.DeviceName) other.Remove(key);
            window = _windows.FirstOrDefault(w => w.MonitorName == screen.DeviceName);
            if (window is null)
            {
                window = new NotificationWindow(screen, onAction);
                window.Closed += (_, _) => _windows.Remove(window);
                _windows.Add(window);
            }
            window.Push(key, content, endUtc, options);
        }
        catch (Exception ex)
        {
            window?.Close();
            Log.Error("Не удалось открыть карточку напоминания", ex);
            return false;
        }
        if (options.NotificationSound && (_lastSound is null || Environment.TickCount64 - _lastSound > 1500))
        {
            _lastSound = Environment.TickCount64;
            try { System.Media.SystemSounds.Asterisk.Play(); }
            catch (Exception ex) { Log.Warn($"Не удалось воспроизвести звук напоминания: {ex.Message}"); }
        }
        return true;
    }

    public void Refresh(IReadOnlyList<CalEvent> events, IEnumerable<string> starts, DateTime now,
        PresentationSettings? privacy = null)
    {
        if (_windows.Count == 0) return;
        var options = settings();
        if (options.NotificationMode is "off" or "windows")
        {
            CloseAll();
            return;
        }
        foreach (var window in _windows.ToArray()) window.Refresh(events, starts, now, privacy, options);
    }

    public void CloseAll()
    {
        foreach (var window in _windows.ToArray()) window.Close();
    }
}
