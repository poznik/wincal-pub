using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCal.Core.Settings;

/// <summary>Время и длительности в минутах. Дни недели от понедельника (1).
/// В список исключений попадают только явно отключённые пользователем календари.</summary>
public sealed record TimeSearchProfile(
    int Duration, int Before, int After, int Start, int End, int[] Days, string Preference,
    bool Lunch, int LunchStart, int LunchEnd, string[] ExcludedCalendarIds);

public sealed record TimeSearchProfiles(TimeSearchProfile Work, TimeSearchProfile Personal, TimeSearchProfile Evening);

public sealed record TimeSearchSettings(string Profile, TimeSearchProfiles Profiles)
{
    // У Exchange разные ящики могут иметь один и тот же локальный ID календаря.
    public TimeSearchSettings? ForNewAccounts() =>
        Profiles is { Work: { } work, Personal: { } personal, Evening: { } evening }
            ? this with { Profiles = new(work with { ExcludedCalendarIds = [] },
                personal with { ExcludedCalendarIds = [] }, evening with { ExcludedCalendarIds = [] }) }
            : null;
}

/// <summary>Состояние интерфейса, которое должно пережить перезапуск.</summary>
public sealed record UiSettings
{
    /// <summary>Множитель к высоте часа, подобранной под окно.</summary>
    public double Zoom { get; init; } = 1;

    public bool InspectorPinned { get; init; } = true;
    public bool SidebarCollapsed { get; init; }
    public bool SecondMonitor { get; init; }
    public TimeSearchSettings? TimeSearch { get; init; }
    // С 1.3.7 HideMonitorNight означает фиксированный интервал. Его границы
    // сохраняются и при раскрытии суток, и при возврате к автоподбору.
    public bool HideMonitorNight { get; init; }
    public bool ExpandMonitorHours { get; init; }
    public int MonitorDayStart { get; init; } = 7;
    public int MonitorDayEnd { get; init; } = 22;

    // Порядок колонок не зависит от видимости календарей и выбора для нижней панели.
    public bool OrderByCalendar { get; init; }
    public string[] CalendarOrder { get; init; } = [];

    // Выбор для нижней панели сохраняется и при возврате ко всем видимым календарям.
    public bool FilterMonitorCalendars { get; init; }
    public string[] MonitorCalendarIds { get; init; } = [];

    /// <summary>Идентификаторы календарей, снятых галочкой в сайдбаре.</summary>
    public string[] Hidden { get; init; } = [];

    /// <summary>
    /// Какой календарь подставляется при создании события. Пустое значение —
    /// берём первый доступный: так ведёт себя и свежая установка.
    /// </summary>
    public string? DefaultCalendarId { get; init; }

    /// <summary>
    /// Куда уходит свёрнутое окно: «tray» — в область уведомлений, «taskbar» —
    /// остаётся в панели задач. Закрытие крестиком прячет в трей в любом случае.
    /// </summary>
    public string MinimizeTo { get; init; } = "tray";

    public bool UpdateAuto { get; init; } = true;
    public string UpdateEvery { get; init; } = "day";

    // «wincal», «windows», «off». Выключение не сбрасывает выбор календарей.
    public string NotificationMode { get; init; } = "wincal";
    public string[] MutedCalendarIds { get; init; } = [];
    public bool NotificationsEnabled(string? calendarId) =>
        NotificationMode != "off" && !string.IsNullOrEmpty(calendarId)
        && MutedCalendarIds?.Contains(calendarId, StringComparer.Ordinal) != true;

    public string NotificationCorner { get; init; } = "bottom-left";
    public string NotificationMonitor { get; init; } = "active";
    public int NotificationSeconds { get; init; } = 30; // 0 — до закрытия или конца встречи
    public bool NotificationSound { get; init; } = true;

    /// <summary>
    /// Напоминание, которое предлагается новому событию, в минутах до начала;
    /// −1 — без напоминания. Окно создания запоминает здесь последний выбор.
    /// Пятнадцать минут — как у Outlook по умолчанию.
    /// </summary>
    public int NewEventReminder { get; init; } = 15;
}

public static class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WinCal");

    private static string Path_ => Path.Combine(Directory, "settings.json");

    public static UiSettings Load()
    {
        try
        {
            if (File.Exists(Path_))
                return ReadSettings(File.ReadAllText(Path_));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            // Битые или недоступные настройки — не повод не запускаться
        }
        return new UiSettings();
    }

    // Удаляем ссылки на исключённый в 1.9.1 источник, сохраняя порядок и
    // выбор остальных календарей. Не расширяем видимость на втором экране.
    internal static UiSettings ReadSettings(string json)
    {
        var saved = JsonSerializer.Deserialize<UiSettings>(json, Json) ?? new UiSettings();
        static bool Retired(string? id) => id?.StartsWith("google:", StringComparison.Ordinal) == true;
        static string[] Keep(string[]? ids) => (ids ?? []).Where(id => !Retired(id)).ToArray();
        static TimeSearchProfile Clean(TimeSearchProfile profile) =>
            profile with { ExcludedCalendarIds = Keep(profile.ExcludedCalendarIds) };

        var search = saved.TimeSearch;
        if (search?.Profiles is { Work: { } work, Personal: { } personal, Evening: { } evening })
            search = search with { Profiles = new(Clean(work), Clean(personal), Clean(evening)) };

        return saved with
        {
            CalendarOrder = Keep(saved.CalendarOrder),
            Hidden = Keep(saved.Hidden),
            MonitorCalendarIds = Keep(saved.MonitorCalendarIds),
            MutedCalendarIds = Keep(saved.MutedCalendarIds),
            DefaultCalendarId = Retired(saved.DefaultCalendarId) ? null : saved.DefaultCalendarId,
            TimeSearch = search,
        };
    }

    public static void Save(UiSettings settings)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(Path_ + ".tmp", JsonSerializer.Serialize(settings, Json));
            File.Move(Path_ + ".tmp", Path_, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Не сохранилось — переживём, в следующий раз получится
        }
    }
}
