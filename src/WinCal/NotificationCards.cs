using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;

namespace WinCal;

/// <summary>У каждой новой встречи свой целевой экран, уже показанные карточки не прыгают вслед за фокусом.</summary>
internal sealed class NotificationCards(Func<UiSettings> settings, Action<string, string?> onAction)
{
    private readonly List<NotificationWindow> _windows = [];
    private long? _lastSound;

    public bool Preview()
    {
        var start = DateTime.Now.AddMinutes(5);
        var sample = new MeetingAlert.Content("Встреча через 5 мин", "Пример · Обсуждение проекта",
            $"{start:HH:mm} — {start.AddMinutes(30):HH:mm}", true, true, true);
        return Show(null, sample, DateTime.UtcNow.AddMinutes(1));
    }

    public bool Show(string? key, MeetingAlert.Content content, DateTime endUtc)
    {
        var options = settings();
        if (options.NotificationMode == "windows") return false;
        NotificationWindow? window = null;
        try
        {
            var screen = NotificationWindow.ActiveScreen(options.NotificationMonitor == "pointer");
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

    public void Refresh(IReadOnlyList<CalEvent> events, IEnumerable<string> starts, DateTime now)
    {
        foreach (var window in _windows.ToArray()) window.Refresh(events, starts, now);
    }

    public void CloseAll()
    {
        foreach (var window in _windows.ToArray()) window.Close();
    }
}
