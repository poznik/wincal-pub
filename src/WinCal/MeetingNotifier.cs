using System.IO;
using System.Text.Json;

using Microsoft.Win32;

using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;

namespace WinCal;

/// <summary>
/// Уведомления о встречах — по напоминаниям самих событий, как в Календаре
/// Apple и Outlook, а также по локальным просьбам пользователя.
///
/// Для системного варианта нужен ярлык в меню «Пуск» со свойством System.AppUserModel.ID: без
/// него система молча выбрасывает уведомления неупакованного приложения,
/// причём Show() не сообщает об ошибке.
/// </summary>
internal sealed class MeetingNotifier
{
    private const string Aumid = "Poznik.WinCal";

    /// <summary>
    /// Ключи показанных уведомлений в порядке появления. Именно список, а не
    /// множество: при сохранении нужно оставить последние, а у множества
    /// порядок не определён — «свежие» отбирались бы наугад.
    /// </summary>
    private readonly List<string> _shownOrder;
    private readonly ReminderSchedule _schedule;
    private readonly string _statePath = Path.Combine(SettingsStore.Directory, "notified.json");
    private readonly NotificationAction _onAction;
    private readonly NotificationCards _cards;

    private readonly Func<PresentationSettings> _presentation;
    private readonly Func<UiSettings> _settings;

    public MeetingNotifier(NotificationAction onAction, NotificationCards cards,
        Func<PresentationSettings> presentation, Func<UiSettings> settings)
    {
        _onAction = onAction;
        _cards = cards;
        _presentation = presentation;
        _settings = settings;
        _shownOrder = LoadShown();
        _schedule = new(new LocalReminders(Path.Combine(SettingsStore.Directory, "local-reminders.json")),
            _shownOrder, settings, Show, SaveShown);
        Register();
    }

    private readonly Queue<(string CalendarId, ToastNotification Toast)> _active = new();
    public IEnumerable<string> LocalStarts => _schedule.LocalStarts;

    public bool Schedule(CalEvent e, bool atStart, bool enabled = true) =>
        _schedule.Schedule(e, DateTime.UtcNow, atStart, enabled);

    public void SettingsChanged()
    {
        _schedule.SettingsChanged(DateTime.UtcNow);
        var options = _settings();
        for (var i = _active.Count; i > 0; i--)
        {
            var active = _active.Dequeue();
            if (options.NotificationsEnabled(active.CalendarId))
            {
                _active.Enqueue(active);
                continue;
            }
            try { ToastNotificationManager.CreateToastNotifier(Aumid).Hide(active.Toast); }
            catch (Exception ex)
            {
                Log.Warn($"Не удалось скрыть системное уведомление ({ex.GetType().Name})");
            }
        }
    }

    // Таймер проверяет последний снимок независимо от скорости сетевого опроса.
    public void Check(IReadOnlyList<CalEvent> events)
    {
        var now = DateTime.UtcNow;
        _cards.Refresh(events, LocalStarts, now, _presentation());
        _schedule.Check(events, now);
    }

    private bool Show(CalEvent e, int minutes)
    {
        var options = _settings();
        if (!options.NotificationsEnabled(e.CalendarId)) return true;
        var key = e.Key;
        var now = DateTime.UtcNow;
        var hasStart = LocalStarts.Contains(key);
        var privacy = _presentation();
        var content = MeetingAlert.Describe(e, minutes, now, hasStart, privacy);
        bool Card()
        {
            if (!_cards.Show(e, content)) return false;
            Log.Info($"Показана карточка WinCal (за {minutes} мин)");
            return true;
        }

        return Deliver(options, e.CalendarId, Card, () => ShowSystem(e, minutes, now, hasStart, privacy, content));
    }

    internal static bool Deliver(UiSettings options, string calendarId, Func<bool> card, Func<bool> system)
    {
        if (!options.NotificationsEnabled(calendarId)) return true;
        if (options.NotificationMode == "windows") return system();
        if (card()) return true;
        // Если пользователь указал конкретный экран, не выводим содержимое на
        // другом даже при сбое WPF и не догоняем его после подключения монитора.
        return NotificationCards.FixedScreen(options.NotificationMonitor) || system();
    }

    private bool ShowSystem(CalEvent e, int minutes, DateTime now, bool hasStart,
        PresentationSettings privacy, MeetingAlert.Content content)
    {
        if (!_settings().NotificationsEnabled(e.CalendarId)) return true;
        var key = e.Key;
        var calendarId = e.CalendarId;
        var xml = MeetingAlert.Xml(e, minutes, now, hasStart, privacy);
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc);
            toast.Activated += (_, args) =>
            {
                if (!_settings().NotificationsEnabled(calendarId)) return;
                var argument = (args as ToastActivatedEventArgs)?.Arguments ?? "";
                _onAction(argument, key, content);
            };

            var notifier = ToastNotificationManager.CreateToastNotifier(Aumid);
            if (notifier.Setting != NotificationSetting.Enabled)
            {
                Log.Warn("Системные уведомления WinCal отключены");
                return false;
            }
            notifier.Show(toast);

            // Удерживаем обработчики кнопок, даже когда уведомление ушло в центр уведомлений.
            _active.Enqueue((calendarId, toast));
            if (_active.Count > 64) _active.Dequeue();

            // История Windows обновляется асинхронно и может быть отключена.
            Log.Info($"Передано системное уведомление (за {minutes} мин)");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось показать уведомление", ex);
            return false;
        }
    }

    private void Register()
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey($@"SOFTWARE\Classes\AppUserModelId\{Aumid}"))
                key.SetValue("DisplayName", "WinCal");

            var exe = Environment.ProcessPath;
            if (exe is null) return;

            var link = StartMenuShortcut.Path("WinCal");
            if (!File.Exists(link)) StartMenuShortcut.Create("WinCal", Aumid, exe);
        }
        catch (Exception e)
        {
            Log.Error("Не удалось зарегистрировать уведомления", e);
        }
    }

    /// <summary>
    /// AUMID окна — отдельный от процессного, чтобы значок в панели задач брался
    /// с окна. Подробности в StartMenuShortcut.SetWindowAumid.
    /// </summary>
    public const string WindowAumid = Aumid + ".Window";

    private List<string> LoadShown()
    {
        try
        {
            if (File.Exists(_statePath))
            {
                var keys = JsonSerializer.Deserialize<string[]>(File.ReadAllText(_statePath));
                if (keys is not null) return [.. keys];
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // Потеряли список — в худшем случае покажем уведомление второй раз
        }
        return [];
    }

    private void SaveShown()
    {
        try
        {
            Directory.CreateDirectory(SettingsStore.Directory);
            // Храним только свежие ключи, иначе файл растёт без предела.
            // Заодно подрезаем список в памяти — он живёт всё время работы.
            const int keep = 500;
            var recent = _shownOrder.TakeLast(keep).ToArray();
            File.WriteAllText(_statePath + ".tmp", JsonSerializer.Serialize(recent));
            File.Move(_statePath + ".tmp", _statePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

}

/// <summary>Одинаковые правила для обычного напоминания, «в начале» и «через пять минут».
/// Время поступает от вызывающей стороны. Расписание не создаёт окон или тостов.</summary>
internal sealed class ReminderSchedule(LocalReminders local, List<string> shown,
    Func<UiSettings> settings, Func<CalEvent, int, bool> show, Action save)
{
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);
    private readonly AlertDelivery _delivery = new(shown);
    private UiSettings _previous = settings();
    private DateTime _resumedAll;
    private readonly Dictionary<string, DateTime> _resumed = new(StringComparer.Ordinal);

    public IEnumerable<string> LocalStarts => local.Starts;

    public bool Schedule(CalEvent e, DateTime now, bool atStart, bool enabled = true) =>
        (!enabled || settings().NotificationsEnabled(e.CalendarId)) && local.Set(e, now, atStart, enabled);

    public void SettingsChanged(DateTime now)
    {
        var next = settings();
        if (_previous.NotificationMode == "off" && next.NotificationMode != "off")
            _resumedAll = now;
        // Если напоминание пришлось на паузу между тиками либо встреча ещё
        // не пришла от сервера, после включения его не нужно догонять.
        foreach (var id in _previous.MutedCalendarIds ?? [])
            if (next.NotificationsEnabled(id)) _resumed[id] = now;
        _previous = next;
    }

    public void Check(IReadOnlyList<CalEvent> events, DateTime now)
    {
        if (!ReferenceEquals(_previous, settings())) SettingsChanged(now);
        _delivery.Expire(now, Freshness);
        if (now - _resumedAll > Freshness) _resumedAll = default;
        if (_resumed.Count > 0)
            foreach (var id in _resumed.Where(p => now - p.Value > Freshness).Select(p => p.Key).ToArray())
                _resumed.Remove(id);

        var changed = false;
        bool Muted(CalEvent e, DateTime due) => !_previous.NotificationsEnabled(e.CalendarId) ||
            due < _resumedAll || due < _resumed.GetValueOrDefault(e.CalendarId);

        bool Notify(CalEvent e, int minutes, bool muted)
        {
            // Сохраняем квитанцию за пропущенное срабатывание, в том числе
            // перед перезапуском. Остальные напоминания этой встречи остаются.
            var consumed = _delivery.TryShow(MeetingAlert.Key(e, minutes), now,
                () => muted || show(e, minutes), () => changed = true);
            return consumed || muted;
        }

        // Локальный запрос снимается сам. Не подменяем будущую серверную
        // квитанцию округлённым до минуты временем пропущенной отсрочки.
        local.TakeDue(events, now, Freshness, (e, r) => Muted(e, r.DueUtc) ||
            Notify(e, MeetingAlert.Minutes(e, r.DueUtc), muted: false));
        foreach (var e in events)
        {
            if (e.AllDay || e.MyResponse == ResponseKind.Declined || e.EndUtc <= now) continue;
            foreach (var minutes in e.Reminders)
            {
                var elapsed = now - e.StartUtc + TimeSpan.FromMinutes(minutes);
                if (elapsed >= TimeSpan.Zero && elapsed <= Freshness) Notify(e, minutes, Muted(e, now - elapsed));
            }
        }
        if (changed) save();
    }
}
