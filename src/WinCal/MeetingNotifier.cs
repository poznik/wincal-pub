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

    /// <summary>Показываем напоминание, наступившее не раньше этого срока: при
    /// запуске после долгого перерыва не нужен ворох старых уведомлений.</summary>
    private static readonly TimeSpan Freshness = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Ключи показанных уведомлений в порядке появления. Именно список, а не
    /// множество: при сохранении нужно оставить последние, а у множества
    /// порядок не определён — «свежие» отбирались бы наугад.
    /// </summary>
    private readonly List<string> _shownOrder;
    private readonly HashSet<string> _shown;
    private readonly string _statePath = Path.Combine(SettingsStore.Directory, "notified.json");
    private readonly Action<string, string?> _onAction;
    private readonly NotificationCards _cards;

    public MeetingNotifier(Action<string, string?> onAction, NotificationCards cards)
    {
        _onAction = onAction;
        _cards = cards;
        _shownOrder = LoadShown();
        _shown = [.. _shownOrder];
        Register();
    }

    private readonly LocalReminders _local = new(Path.Combine(SettingsStore.Directory, "local-reminders.json"));
    private readonly Queue<ToastNotification> _active = new();
    public IEnumerable<string> LocalStarts => _local.Starts;

    public bool Schedule(CalEvent e, bool atStart, bool enabled = true) =>
        _local.Set(e, DateTime.UtcNow, atStart, enabled);

    // Таймер проверяет последний снимок независимо от скорости сетевого опроса.
    public void Check(IReadOnlyList<CalEvent> events)
    {
        var now = DateTime.UtcNow;
        _cards.Refresh(events, LocalStarts, now);
        foreach (var (e, reminder) in _local.TakeDue(events, now, Freshness))
            NotifyOnce(e, MeetingAlert.Minutes(e, reminder.DueUtc));

        foreach (var e in events)
        {
            if (e.AllDay || e.MyResponse == ResponseKind.Declined || e.EndUtc <= now) continue;
            foreach (var minutes in e.Reminders)
            {
                var since = now - e.StartUtc.AddMinutes(-minutes);
                if (since >= TimeSpan.Zero && since <= Freshness) NotifyOnce(e, minutes);
            }
        }
    }

    private void NotifyOnce(CalEvent e, int minutes)
    {
        var key = MeetingAlert.Key(e, minutes);
        if (!_shown.Add(key)) return;
        _shownOrder.Add(key);
        Show(e, minutes);
        SaveShown();
    }

    private void Show(CalEvent e, int minutes)
    {
        var key = e.Key;
        var now = DateTime.UtcNow;
        var hasStart = LocalStarts.Contains(key);
        if (_cards.Show(key, MeetingAlert.Describe(e, minutes, now, hasStart), e.EndUtc))
        {
            Log.Info($"Показана карточка WinCal (за {minutes} мин)");
            return;
        }

        // Отдельный выбор в настройках и запасной путь при ошибке окна.
        var xml = MeetingAlert.Xml(e, minutes, now, hasStart);
        try
        {
            var doc = new XmlDocument();
            doc.LoadXml(xml);

            var toast = new ToastNotification(doc);
            toast.Activated += (_, args) =>
            {
                var argument = (args as ToastActivatedEventArgs)?.Arguments ?? "";
                _onAction(argument, key);
            };

            ToastNotificationManager.CreateToastNotifier(Aumid).Show(toast);

            // Удерживаем обработчики кнопок, даже когда уведомление ушло в центр уведомлений.
            _active.Enqueue(toast);
            if (_active.Count > 64) _active.Dequeue();

            // Show() не сообщает, что система уведомление отбросила —
            // достоверный признак только история
            if (ToastNotificationManager.History.GetHistory(Aumid).Count == 0)
                Log.Warn($"Система не приняла уведомление о «{e.Subject}»");
            else
                Log.Info($"Уведомление о встрече «{e.Subject}» (за {minutes} мин)");
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось показать уведомление", ex);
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
        catch (Exception e) when (e is IOException or JsonException)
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
            if (_shownOrder.Count > keep * 2)
            {
                _shownOrder.RemoveRange(0, _shownOrder.Count - keep);
                _shown.Clear();
                foreach (var key in _shownOrder) _shown.Add(key);
            }

            var recent = _shownOrder.TakeLast(keep).ToArray();
            File.WriteAllText(_statePath, JsonSerializer.Serialize(recent));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

}
