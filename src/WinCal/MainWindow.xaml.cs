using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

using Microsoft.Web.WebView2.Core;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sharing;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using WinCal.Updates;

namespace WinCal;

public partial class MainWindow : Window
{

    private UiSettings _settings = SettingsStore.Load();
    private bool _micaEnabled;
    private TrayIcon? _tray;
    private UpdateService? _updates;
    private MaxButtonHitTest? _maxButton;

    private SyncService? _sync;
    private CalendarPipe? _pipe;
    private string? _myAddress;

    /// <summary>Нужен отдельно от списка источников: отвечать на приглашения
    /// умеет только Exchange.</summary>
    private ExchangeSource? _exchange;

    /// <summary>Нужен отдельно: создавать события умеют оба источника,
    /// но каждый своим способом.</summary>
    private ICloudSource? _icloud;
    private MeetingNotifier? _notifier;
    private readonly NotificationCards _cards;

    /// <summary>Какой день открыт в окне — вокруг него отдаём события.</summary>
    private DateTime _shownDate = DateTime.Today;

    /// <summary>
    /// Держать загруженными три месяца, но отдавать вёрстке только окрестность
    /// показанного дня: пересылать пару тысяч событий каждую минуту незачем.
    /// </summary>
    private static readonly TimeSpan SentWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Вымышленный хост для локальной вёрстки. Файлы лежат рядом с exe, так что
    /// правка CSS видна по перезагрузке страницы, без пересборки проекта.
    /// </summary>
    private const string AppHost = "wincal.local";
    private const string StartUrl = $"https://{AppHost}/index.html";

    public MainWindow()
    {
        InitializeComponent();
        _cards = new NotificationCards(() => _settings, OnToastAction);

        // Значок ставим до показа окна: панель задач берёт его в момент
        // появления окна. Из Loaded было бы поздно — там осталось бы число,
        // вкомпилированное в exe
        UpdateDayIcon();

        SourceInitialized += (_, _) =>
        {
            // Прозрачный фон окна оправдан только если система нарисует под ним
            // Mica. Не приняла — возвращаем сплошной фон, иначе в окне будет
            // дыра на рабочий стол.
            _micaEnabled = NativeWindowStyle.Apply(this, SystemTheme.IsDark);
            if (_micaEnabled)
                Background = System.Windows.Media.Brushes.Transparent;

            _maxButton = new MaxButtonHitTest(this, ToggleMaximize, hover => Post("maxButtonHover", hover));
            _maxButton.Attach();

            if (PresentationSource.FromVisual(this) is HwndSource source)
                source.AddHook(ExternalShowHook);

            // Свой AUMID у окна — чтобы панель задач взяла значок окна, а не
            // ярлыка: значок окна мы меняем в полночь, значок ярлыка — нет
            StartMenuShortcut.SetWindowAumid(
                new WindowInteropHelper(this).Handle, MeetingNotifier.WindowAumid);
        };

        // Сетка рисуется в зоне машины, а времена приходят готовыми строками
        // местного времени. При смене зоны их нужно пересобрать — иначе день
        // остался бы нарисованным по старой зоне до перезапуска.
        Microsoft.Win32.SystemEvents.TimeChanged += OnSystemTimeChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.TimeChanged -= OnSystemTimeChanged;
        Closed += (_, _) => _pipe?.Dispose();
        Closed += (_, _) => _updates?.Dispose();
        Loaded += async (_, _) =>
        {
            Log.MinLevel = AccountSettings.LogLevel();
            Log.Info($"Запуск WinCal, уровень журнала {Log.MinLevel}");
            _tray ??= new TrayIcon(this);
            _updates = new UpdateService(() => _settings, status =>
            {
                _tray.ShowUpdate(status);
                Post("updateStatus", status);
            }, _tray.Exit);
            StartDayClock();
            await InitWebViewAsync();
            StartSync();
            _pipe = new CalendarPipe(Shared);
            _pipe.Start();
        };
    }

    private async Task InitWebViewAsync()
    {
        // Профиль WebView2 держим в данных приложения, а не рядом с exe
        var userData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinCal", "WebView2");
        Directory.CreateDirectory(userData);

        var env = await CoreWebView2Environment.CreateAsync(null, userData);
        await Web.EnsureCoreWebView2Async(env);

        Web.DefaultBackgroundColor = _micaEnabled
            ? System.Drawing.Color.Transparent
            : (SystemTheme.IsDark ? System.Drawing.Color.FromArgb(28, 28, 31) : System.Drawing.Color.White);

        var core = Web.CoreWebView2;
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        core.SetVirtualHostNameToFolderMapping(AppHost, wwwroot, CoreWebView2HostResourceAccessKind.Allow);

        var s = core.Settings;
        s.AreDefaultContextMenusEnabled = false;   // календарь, а не браузер
        s.IsStatusBarEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        s.IsSwipeNavigationEnabled = false;

        // Разрешаем вёрстке объявлять неклиентские области через
        // -webkit-app-region. Без этого перетаскивание пришлось бы делать
        // вручную, а система не понимала бы, что окно тащат, — и не работали
        // бы ни прилипание к краям, ни раскладки окон Windows 11.
        s.IsNonClientRegionSupportEnabled = true;

        core.WebMessageReceived += OnWebMessage;
        core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternally(e.Uri); };
        core.NavigationStarting += OnNavigationStarting;

        core.Navigate(StartUrl);
    }

    /// <summary>
    /// Внутри окна живёт только наша страница. Любой переход наружу отменяется
    /// и уходит в системный браузер — иначе календарь однажды станет браузером
    /// с корпоративной страницей внутри.
    /// </summary>
    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (e.Uri.StartsWith($"https://{AppHost}/", StringComparison.OrdinalIgnoreCase)) return;

        e.Cancel = true;
        OpenExternally(e.Uri);
    }

    private static void OpenExternally(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return;

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = parsed.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        var message = Bridge.Parse(e.WebMessageAsJson);
        if (message is null) return;

        // Тип команды, без содержимого: по нему видно, что делал в окне —
        // листал дни, отвечал, создавал. Полей не пишем, чтобы журнал не
        // превратился в копию календаря.
        Log.Debug($"Из окна: {message.Type}");

        switch (message.Type)
        {
            case "ready":
                SendState();
                Post("updateStatus", _updates?.Status);
                UpdateInstaller.SignalReady(Environment.GetCommandLineArgs()[1..]);
                break;

            case "checkUpdate":
                if (_updates != null) _ = _updates.RunAsync(manual: true);
                break;

            case "installUpdate":
                if (_updates?.Status is { State: "ready" or "offer" or "failed", Version: { } version } &&
                    System.Windows.MessageBox.Show(this, $"Установить WinCal {version}? Календарь закроется и откроется снова.",
                        "Обновление WinCal", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                        == MessageBoxResult.Yes)
                    _ = InstallUpdateAsync();
                break;

            case "saveSettings":
                var updated = message.Payload.Deserialize<UiSettings>(Bridge.Json);
                if (updated is not null)
                {
                    if (updated.NotificationMode == "windows" && _settings.NotificationMode != "windows")
                        _cards.CloseAll();
                    SettingsStore.Save(_settings = updated);
                }
                break;

            case "previewNotification":
                if (!_cards.Preview()) Post("previewFailed");
                break;


            case "minimizeWindow":
                WindowState = WindowState.Minimized;
                break;

            case "toggleMaximizeWindow":
                ToggleMaximize();
                break;

            case "maxButtonBounds":
                if (message.Payload.ValueKind == JsonValueKind.Object)
                    _maxButton?.SetBounds(
                        message.Payload.GetProperty("x").GetDouble(),
                        message.Payload.GetProperty("y").GetDouble(),
                        message.Payload.GetProperty("w").GetDouble(),
                        message.Payload.GetProperty("h").GetDouble());
                break;

            case "closeWindow":
                Hide();          // приложение живёт в трее, а не завершается
                break;

            case "selectDay":
                // Вёрстка перешла на другой день — сдвигаем окно отдаваемых
                // событий, чтобы соседние дни листались без запроса к серверу
                if (message.Payload.ValueKind == JsonValueKind.Object &&
                    message.Payload.TryGetProperty("date", out var date) &&
                    DateTime.TryParse(date.GetString(), out var picked) &&
                    picked.Date != _shownDate)
                {
                    _shownDate = picked.Date;
                    if (_sync?.Latest is { } current) SendSnapshot(current);
                }
                break;

            case "respond":
                _ = RespondAsync(message.Payload);
                break;

            case "localReminder":
                if (message.Payload.ValueKind == JsonValueKind.Object &&
                    message.Payload.TryGetProperty("id", out var reminderId) && reminderId.ValueKind == JsonValueKind.String &&
                    message.Payload.TryGetProperty("enabled", out var enabled) &&
                    enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    ScheduleLocal(reminderId.GetString(), atStart: true, enabled.GetBoolean());
                break;

            case "refresh":
                if (_sync is { } active) _ = RefreshAsync(active);
                else Post("refreshDone", new { ok = false });
                break;

            case "createEvent":
                _ = CreateEventAsync(message.Payload);
                break;

            case "deleteEvent":
                _ = DeleteEventAsync(message.Payload);
                break;

            case "updateEvent":
                _ = UpdateEventAsync(message.Payload);
                break;

            case "moveEvent":
                _ = MoveEventAsync(message.Payload);
                break;

            case "setReminders":
                _ = SetRemindersAsync(message.Payload);
                break;

            case "openAccounts":
                Post("accounts", AccountsDialog.ToUi(AccountSettings.Load()));
                break;

            case "testAccounts":
                _ = TestAccountsAsync(message.Payload);
                break;

            case "saveAccounts":
                _ = SaveAccountsAsync(message.Payload);
                break;

            case "openLink":
                if (message.Payload.ValueKind == JsonValueKind.String)
                    OpenExternally(message.Payload.GetString()!);
                break;
        }
    }

    private async Task InstallUpdateAsync()
    {
        // Пока загружается подтверждённая версия, не даём начать новую правку встречи.
        Web.IsEnabled = false;
        try { await _updates!.RunAsync(manual: true, install: true); }
        finally { Web.IsEnabled = true; }
    }

    private void StartSync()
    {
        try
        {
            var accounts = AccountSettings.Load();
            var (exchange, icloud) = (accounts.Exchange, accounts.ICloud);
            _myAddress = exchange?.Email;
            var sources = new List<ICalendarSource>();

            if (exchange is not null) sources.Add(_exchange = new ExchangeSource(exchange));
            if (icloud is not null) sources.Add(_icloud = new ICloudSource(icloud));

            Log.Info($"Источников настроено: {sources.Count}"
                     + $" (Exchange: {exchange is not null}, iCloud: {icloud is not null})");
            if (sources.Count == 0)
            {
                // Первый запуск: показываем окно доступов, иначе приложение
                // просто стояло бы с пустым календарём без объяснений
                Log.Warn("Ни один источник не настроен — открываю окно доступов");
                Dispatcher.BeginInvoke(ShowAccounts);
                return;
            }

            _cards.CloseAll();
            _notifier = new MeetingNotifier(OnToastAction, _cards);
            var sync = _sync = new SyncService(new CalendarService(sources));
            SendSyncStatus(null);
            // Опрос идёт в фоне, а трогать WebView2 можно только из потока окна
            sync.Updated += snapshot => Dispatcher.BeginInvoke(() =>
            {
                if (_sync != sync) return; // доступы уже поменяли
                Log.Info($"Снимок: календарей {snapshot.Calendars.Count},"
                         + $" событий {snapshot.Events.Count}, отказов {snapshot.Failures.Count}");
                foreach (var failure in snapshot.Failures)
                    Log.Warn($"{failure.Source}: {failure.Message}");
                SendSnapshot(snapshot);
                _notifier?.Check(snapshot.Events);
            });
            sync.Start();
        }
        catch (Exception e)
        {
            Log.Error("Не удалось запустить синхронизацию", e);
        }
    }

    /// <summary>
    /// Что видят другие программы через канал. Пока не ответили все источники,
    /// ничего: по половине календаря сосед решил бы, что встречи нет.
    /// </summary>
    private CalendarView? Shared() =>
        _sync is { HasLoadedWindow: true, Latest: { } snapshot } sync
            ? new CalendarView(snapshot, sync.Sources, _myAddress is { Length: > 0 } me ? [me] : [])
            : null;

    private void SendState()
    {
        Post("theme", new { dark = SystemTheme.IsDark, mica = _micaEnabled });
        Post("settings", _settings);
        if (_sync?.Latest is { } snapshot) SendSnapshot(snapshot);
        else SendSyncStatus(null);
    }

    private void SendSnapshot(CalendarSnapshot snapshot)
    {
        var from = _shownDate - SentWindow;
        var to = _shownDate + SentWindow + TimeSpan.FromDays(1);

        var events = snapshot.Events
            .Where(e => e.EndUtc.ToLocalTime() >= from && e.StartUtc.ToLocalTime() < to)
            .ToList();

        Log.Info($"Отдано вёрстке: {events.Count} событий вокруг {_shownDate:dd.MM}");

        // Счётчик у календаря — сколько приглашений ждут ответа. Считаем по
        // всему загруженному окну, а не по видимому дню: это про «разгрести»,
        // а не про «что сегодня».
        var invitations = snapshot.Events
            .Where(e => e.CanRespond && e.MyResponse == ResponseKind.NoResponse).ToList();
        var pending = invitations
            .GroupBy(e => e.CalendarId)
            .ToDictionary(g => g.Key, g => g.Count());

        Post("state", new
        {
            calendars = snapshot.Calendars.Select(c =>
                UiMapper.Calendar(c, pending.GetValueOrDefault(c.Id))),
            events = events.Select(UiMapper.Event),
            monitorEvents = UiMapper.MonitorEvents(snapshot.Events, DateTime.Today),
            shownDate = _shownDate.ToString("yyyy-MM-dd"),
            inbox = invitations.Select(e => UiMapper.Invitation(e, snapshot.Events)),
            localStarts = _notifier?.LocalStarts,

            // Границы загруженного окна: за ними день пуст не потому, что
            // встреч нет, а потому что данные не запрашивались
            loadedFrom = _sync?.HasLoadedWindow == true ? _sync.LoadedFromUtc.ToLocalTime().ToString("s") : null,
            loadedTo = _sync?.HasLoadedWindow == true ? _sync.LoadedToUtc.ToLocalTime().ToString("s") : null,
        });

        SendSyncStatus(snapshot);
    }

    private void SendSyncStatus(CalendarSnapshot? snapshot)
    {
        if (_sync is null) return;
        var sources = _sync.Sources.Select(kind =>
        {
            var failure = snapshot?.Failures.FirstOrDefault(f => f.Source == kind);
            return new
            {
                group = kind == CalendarSource.ICloud ? "iCloud" : "Exchange",
                lastSuccessUtc = snapshot?.LastSuccessUtc.TryGetValue(kind, out var time) == true
                    ? time : (DateTime?)null,
                failed = failure is not null,
                authFailed = failure?.AuthFailed ?? false,
            };
        });
        Post("syncStatus", new { sources });
    }

    /// <summary>Показать окно доступов — из меню значка или при первом запуске.</summary>
    public void ShowAccounts()
    {
        Show();
        Activate();
        Post("accounts", AccountsDialog.ToUi(AccountSettings.Load()));
    }

    public void ShowUpdates()
    {
        RestoreFromTray();
        Post("showUpdates", AccountsDialog.ToUi(AccountSettings.Load()));
    }

    private async Task TestAccountsAsync(JsonElement payload)
    {
        var accounts = AccountsDialog.FromUi(payload, AccountSettings.Load());
        var (ok, message) = await AccountsDialog.TestAsync(accounts);
        Post("accountsResult", new { ok, message, close = false });
    }

    private async Task SaveAccountsAsync(JsonElement payload)
    {
        try
        {
            var accounts = AccountsDialog.FromUi(payload, AccountSettings.Load());
            if (accounts.Exchange is null && accounts.ICloud is null)
            {
                Post("accountsResult", new { ok = false, message = "Заполни хотя бы один источник" });
                return;
            }

            CredentialStore.Save(accounts);
            Post("accountsResult", new { ok = true, close = true });

            // Пересобираем источники: пароли могли смениться. Старый клиент
            // iCloud держит HttpClient, и без Dispose каждое сохранение
            // настроек оставляло бы за собой ещё одно живое соединение.
            _sync?.Dispose();
            _sync = null;
            _exchange = null;
            _icloud?.Dispose();
            _icloud = null;
            StartSync();
        }
        catch (Exception e)
        {
            Log.Error("Не удалось сохранить доступы", e);
            Post("accountsResult", new { ok = false, message = e.Message });
        }
    }

    /// <summary>
    /// Создать событие. Участников здесь нет и не появится: приложение создаёт
    /// только личный блок времени, никого не приглашая.
    /// </summary>
    private async Task CreateEventAsync(JsonElement payload)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object) return;

            var calendarId = payload.GetProperty("calendarId").GetString();
            var subject = payload.GetProperty("subject").GetString()?.Trim();
            var startOk = DateTime.TryParse(payload.GetProperty("startLocal").GetString(), out var start);
            var endOk = DateTime.TryParse(payload.GetProperty("endLocal").GetString(), out var end);

            if (string.IsNullOrEmpty(calendarId) || string.IsNullOrEmpty(subject) || !startOk || !endOk)
            {
                Post("createResult", new { ok = false, message = "Заполни тему и выбери календарь" });
                return;
            }

            // Создание ограничено одними сутками.
            if (end <= start || end - start > TimeSpan.FromHours(24))
            {
                Post("createResult", new { ok = false, message = "Некорректная длительность" });
                return;
            }

            // Без списка Exchange поставит своё напоминание по умолчанию, а iCloud — никакого
            var hasReminders = payload.TryGetProperty("reminders", out _);
            var reminders = hasReminders ? ParseReminders(payload) : null;
            if (hasReminders && reminders is null)
            {
                Post("createResult", new { ok = false, message = "Некорректное время напоминания" });
                return;
            }

            Log.Info($"Создаю событие «{subject}» {start:dd.MM HH:mm}–{end:HH:mm} в {calendarId}"
                     + (reminders is null ? "" : $", напоминания: {Describe(reminders)}"));

            if (calendarId.StartsWith("exchange:", StringComparison.Ordinal))
            {
                if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
                await _exchange.CreateAsync(subject, start.ToUniversalTime(), end.ToUniversalTime(),
                    reminders: reminders);
            }
            else
            {
                if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");
                await _icloud.CreateAsync(calendarId, subject,
                    start.ToUniversalTime(), end.ToUniversalTime(), reminders: reminders);
            }

            Log.Info("Событие создано");
            Post("createResult", new { ok = true });

            // Ближний опрос не увидит событие на дальний день: заготовка уйдёт,
            // а сама встреча появится только с полным опросом через четверть часа
            if (_sync is not null) await _sync.RefreshNowAsync(full: !SyncService.IsNear(start.ToUniversalTime()));
        }
        catch (Exception e)
        {
            Log.Error("Не удалось создать событие", e);
            Post("createResult", new { ok = false, message = e.Message });
        }
    }

    /// <summary>
    /// Удалить событие. В обоих источниках оно уходит в корзину, а не
    /// стирается: ошибочное удаление должно быть поправимо.
    /// </summary>
    private async Task DeleteEventAsync(JsonElement payload)
    {
        try
        {
            if (payload.ValueKind != JsonValueKind.Object || _sync?.Latest is not { } snapshot) return;

            var id = payload.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var target = id is null ? null : snapshot.Events.FirstOrDefault(e => e.Key == id);
            if (target is null)
            {
                Post("deleteResult", new { ok = false, message = "Событие не найдено" });
                return;
            }

            Log.Info($"Удаляю событие «{target.Subject}» ({target.Source})");

            if (target.Source == CalendarSource.Exchange)
            {
                if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
                await _exchange.DeleteAsync(target.ExternalId);
            }
            else
            {
                if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");
                if (target.ResourceUrl is null)
                    throw new InvalidOperationException("Неизвестен адрес события в iCloud");
                await _icloud.DeleteAsync(target.ResourceUrl);
            }

            Log.Info("Событие удалено");
            Post("deleteResult", new { ok = true });

            // Ближний опрос оставил бы на месте событие с дальнего дня и
            // остальные повторы ряда — они живут за пределами его окна
            if (_sync is not null)
                await _sync.RefreshNowAsync(full: target.Recurring || !SyncService.IsNear(target.StartUtc));
        }
        catch (Exception e)
        {
            Log.Error("Не удалось удалить событие", e);
            Post("deleteResult", new { ok = false, message = e.Message });
        }
    }

    /// <summary>
    /// Изменить событие из панели. Приходит только то, что поменяли в форме.
    ///
    /// О правке люди узнают лишь при флаге notify: без него она остаётся в
    /// своём календаре, как и ответ на приглашение. Участники правятся только
    /// у встреч Exchange.
    ///
    /// Результат отдаём после перечитывания календаря: в Exchange у события
    /// после правки новый идентификатор, и панели нужно знать, что показывать.
    /// </summary>
    private async Task UpdateEventAsync(JsonElement payload)
    {
        void Fail(string message) => Post("updateResult", new { ok = false, message });

        try
        {
            if (payload.ValueKind != JsonValueKind.Object || _sync?.Latest is not { } snapshot) return;

            string? Text(string name) =>
                payload.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            bool Flag(string name) =>
                payload.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

            var id = Text("id");
            var target = id is null ? null : snapshot.Events.FirstOrDefault(e => e.Key == id);
            if (target is null) { Fail("Событие не найдено — обнови календарь и повтори"); return; }
            if (!target.CanEdit) { Fail("Это событие править нельзя"); return; }

            var subject = Text("subject")?.Trim();
            if (subject is { Length: 0 }) { Fail("Тема не может быть пустой"); return; }

            DateTime? startUtc = null, endUtc = null;
            if (Text("startLocal") is { } startText && Text("endLocal") is { } endText)
            {
                if (!DateTime.TryParse(startText, out var start) || !DateTime.TryParse(endText, out var end))
                { Fail("Проверь дату и время"); return; }
                if (end <= start) { Fail("Окончание должно быть позже начала"); return; }
                if (end - start > TimeSpan.FromDays(31)) { Fail("Некорректная длительность"); return; }

                startUtc = start.ToUniversalTime();
                endUtc = end.ToUniversalTime();
            }

            List<string>? attendees = null;
            if (payload.TryGetProperty("attendees", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                attendees = [];
                foreach (var item in list.EnumerateArray())
                {
                    var address = item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null;
                    if (string.IsNullOrEmpty(address) || !System.Net.Mail.MailAddress.TryCreate(address, out _))
                    { Fail($"Не похоже на адрес: {address}"); return; }
                    attendees.Add(address);
                }
            }

            var calendarId = Text("calendarId") ?? target.CalendarId;
            var moving = calendarId != target.CalendarId;
            var fromExchange = target.Source == CalendarSource.Exchange;
            var toExchange = calendarId.StartsWith("exchange:", StringComparison.Ordinal);
            var wholeSeries = target.Recurring && Flag("wholeSeries");

            if (moving && target.Recurring)
            { Fail("У повторяющейся встречи календарь не меняется"); return; }
            if (attendees is not null && !(fromExchange && toExchange))
            { Fail("Участники есть только у встреч Exchange"); return; }
            if (moving && fromExchange != toExchange && target.Attendees.Count > 0)
            { Fail("Встречу с участниками в другой календарь не перенести"); return; }

            var edit = new EventEdit
            {
                Subject = subject,
                StartUtc = startUtc,
                EndUtc = endUtc,
                Body = Text("body")?.Replace("\r\n", "\n").Trim(),
                Attendees = attendees,
            };

            // Письма уходят только из Exchange и только по явному «да»
            var notify = fromExchange && toExchange && Flag("notify");

            Log.Info($"Меняю событие «{target.Subject}» ({target.Source})"
                     + (wholeSeries ? ", весь ряд" : "")
                     + (moving ? $", перенос в {calendarId}" : "")
                     + (attendees is not null ? $", участников станет {attendees.Count}" : "")
                     + (notify ? ", с оповещением участников" : ", без оповещения"));

            if (moving && fromExchange != toExchange)
            {
                await MoveBetweenSourcesAsync(target, calendarId, edit);
            }
            else if (fromExchange)
            {
                if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
                if (!edit.IsEmpty)
                    await _exchange.UpdateAsync(target.ExternalId, edit, wholeSeries, notify);
            }
            else
            {
                if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");
                if (!edit.IsEmpty)
                    await _icloud.UpdateAsync(target.ResourceUrl!, target.StartUtc, edit, wholeSeries);
                if (moving)
                    await _icloud.MoveAsync(target.ResourceUrl!, calendarId);
            }

            Log.Info("Событие изменено");

            // Ближний опрос не увидит ни ряд целиком, ни перенос на дальний день
            var newStart = startUtc ?? target.StartUtc;
            var near = !wholeSeries && SyncService.IsNear(target.StartUtc) && SyncService.IsNear(newStart);
            await _sync.RefreshNowAsync(full: !near);

            var newSubject = subject ?? target.Subject;
            var updated = _sync.Latest?.Events.FirstOrDefault(e =>
                e.CalendarId == calendarId && e.StartUtc == newStart && e.Subject == newSubject);
            Post("updateResult", new { ok = true, id = updated?.Key });
        }
        catch (Exception e)
        {
            Log.Error("Не удалось изменить событие", e);
            Fail(e.Message);
        }
    }

    /// <summary>
    /// Перенести событие в другой календарь — пункт «В календарь» в меню
    /// события. Повторяющаяся встреча переезжает всем рядом: одно вхождение
    /// в чужом календаре оставило бы ряд с дырой, которую нечем объяснить.
    ///
    /// Писем здесь нет и быть не может: встреча с участниками не переносится.
    /// </summary>
    private async Task MoveEventAsync(JsonElement payload)
    {
        void Fail(string message) => Post("moveResult", new { ok = false, message });

        try
        {
            if (payload.ValueKind != JsonValueKind.Object || _sync?.Latest is not { } snapshot) return;

            string? Text(string name) =>
                payload.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

            var id = Text("id");
            var calendarId = Text("calendarId");
            var target = id is null ? null : snapshot.Events.FirstOrDefault(e => e.Key == id);
            if (target is null) { Fail("Событие не найдено — обнови календарь и повтори"); return; }
            if (!target.CanEdit) { Fail("Это событие перенести нельзя"); return; }
            if (calendarId is null || calendarId == target.CalendarId) return;
            if (snapshot.Calendars.FirstOrDefault(c => c.Id == calendarId) is not { CanCreate: true })
            { Fail("В этот календарь писать нельзя"); return; }
            if (target.Attendees.Count > 0)
            { Fail("Встречу с участниками в другой календарь не перенести"); return; }

            var toExchange = calendarId.StartsWith("exchange:", StringComparison.Ordinal);
            var sameSource = toExchange == (target.Source == CalendarSource.Exchange);

            Log.Info($"Переношу событие «{target.Subject}» ({target.Source}) в {calendarId}"
                     + (target.Recurring ? ", весь ряд" : ""));

            if (sameSource)
            {
                // В Exchange календарь один, так что это всегда iCloud. Ресурс
                // переезжает целиком — ряд повторов вместе с исключениями
                if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");
                await _icloud.MoveAsync(target.ResourceUrl!, calendarId);
            }
            else if (target.Recurring)
            {
                await MoveSeriesBetweenSourcesAsync(target, calendarId);
            }
            else
            {
                await MoveBetweenSourcesAsync(target, calendarId, new EventEdit());
            }

            Log.Info("Событие перенесено");

            // Ближний опрос не увидит ряд целиком
            await _sync.RefreshNowAsync(full: target.Recurring || !SyncService.IsNear(target.StartUtc));

            var moved = _sync.Latest?.Events.FirstOrDefault(e =>
                e.CalendarId == calendarId && e.StartUtc == target.StartUtc && e.Subject == target.Subject);
            Post("moveResult", new { ok = true, id = moved?.Key });
        }
        catch (Exception e)
        {
            Log.Error("Не удалось перенести событие", e);
            Fail(e.Message);
        }
    }

    /// <summary>
    /// Ряд повторов между Exchange и iCloud. Порядок тот же, что у одиночного
    /// события: сначала новый ряд, потом удаление старого.
    /// </summary>
    private async Task MoveSeriesBetweenSourcesAsync(CalEvent target, string calendarId)
    {
        if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
        if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");

        if (target.Source == CalendarSource.Exchange)
        {
            var series = await _exchange.ReadSeriesAsync(target.ExternalId);
            await _icloud.CreateSeriesAsync(calendarId, series);
            await _exchange.DeleteSeriesAsync(target.ExternalId);
        }
        else
        {
            var series = await _icloud.ReadSeriesAsync(target.ResourceUrl!);
            await _exchange.CreateSeriesAsync(series);
            await _icloud.DeleteAsync(target.ResourceUrl!);
        }
    }

    /// <summary>
    /// Перенос между Exchange и iCloud: общего действия у них нет, поэтому
    /// событие создаётся в новом календаре и только потом удаляется в старом.
    /// Порядок такой, чтобы сбой посередине оставил два события, а не ни одного.
    /// </summary>
    private async Task MoveBetweenSourcesAsync(CalEvent target, string calendarId, EventEdit edit)
    {
        if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
        if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");

        var subject = edit.Subject ?? target.Subject;
        var start = edit.StartUtc ?? target.StartUtc;
        var end = edit.EndUtc ?? target.EndUtc;
        var body = edit.Body ?? target.Body;

        // Напоминания переезжают вместе с событием: от них зависит, придёт ли
        // уведомление, и перенос не должен молча его отключать
        if (target.Source == CalendarSource.Exchange)
        {
            await _icloud.CreateAsync(calendarId, subject, start, end, target.Location, body, target.Reminders);
            await _exchange.DeleteAsync(target.ExternalId);
        }
        else
        {
            await _exchange.CreateAsync(subject, start, end, target.Location, body, target.Reminders);
            await _icloud.DeleteAsync(target.ResourceUrl!);
        }
    }

    /// <summary>Самое раннее напоминание — за четыре недели: дальше уже не про встречу.</summary>
    private const int MaxReminderMinutes = 4 * 7 * 24 * 60;

    /// <summary>
    /// Список напоминаний из сообщения страницы, без повторов. null — списка
    /// нет или в нём что-то кроме минут от нуля до четырёх недель.
    /// </summary>
    private static List<int>? ParseReminders(JsonElement payload)
    {
        if (!payload.TryGetProperty("reminders", out var list) || list.ValueKind != JsonValueKind.Array)
            return null;

        var reminders = new List<int>();
        foreach (var item in list.EnumerateArray())
        {
            if (!item.TryGetInt32(out var minutes) || minutes is < 0 or > MaxReminderMinutes) return null;
            if (!reminders.Contains(minutes)) reminders.Add(minutes);
        }
        return reminders;
    }

    private static string Describe(IReadOnlyList<int> reminders) =>
        reminders.Count == 0 ? "нет" : string.Join(", ", reminders.Select(m => $"{m} мин"));

    /// <summary>
    /// Поменять напоминания из панели события. Напоминание личное: писем здесь
    /// нет ни при каком раскладе, поэтому и вопроса «оповестить?» тоже нет.
    /// У чужих встреч Exchange оно меняется так же, как у своих.
    /// </summary>
    private async Task SetRemindersAsync(JsonElement payload)
    {
        void Fail(string message) => Post("remindersResult", new { ok = false, message });

        try
        {
            if (payload.ValueKind != JsonValueKind.Object || _sync?.Latest is not { } snapshot) return;

            var id = payload.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
            var target = id is null ? null : snapshot.Events.FirstOrDefault(e => e.Key == id);
            if (target is null) { Fail("Событие не найдено — обнови календарь и повтори"); return; }
            if (!target.CanSetReminders) { Fail("Напоминания у этого события здесь не меняются"); return; }

            if (ParseReminders(payload) is not { } reminders) { Fail("Некорректное время напоминания"); return; }
            if (!target.MultipleReminders && reminders.Count > 1)
            { Fail("В Exchange у встречи одно напоминание"); return; }

            var wholeSeries = target.Recurring &&
                              payload.TryGetProperty("wholeSeries", out var series) &&
                              series.ValueKind == JsonValueKind.True;
            var edit = new EventEdit { Reminders = reminders };

            Log.Info($"Напоминания «{target.Subject}» ({target.Source}): {Describe(reminders)}"
                     + (wholeSeries ? ", весь ряд" : ""));

            if (target.Source == CalendarSource.Exchange)
            {
                if (_exchange is null) throw new InvalidOperationException("Exchange не настроен");
                await _exchange.UpdateAsync(target.ExternalId, edit, wholeSeries, notifyAttendees: false);
            }
            else
            {
                if (_icloud is null) throw new InvalidOperationException("iCloud не настроен");
                await _icloud.UpdateAsync(target.ResourceUrl!, target.StartUtc, edit, wholeSeries);
            }

            Log.Info("Напоминания изменены");

            // Ближний опрос не увидит остальные повторы ряда
            await _sync.RefreshNowAsync(full: wholeSeries || !SyncService.IsNear(target.StartUtc));

            // В Exchange у встречи после правки новый идентификатор, а с ним и ключ
            var updated = _sync.Latest?.Events.FirstOrDefault(e =>
                e.CalendarId == target.CalendarId && e.StartUtc == target.StartUtc && e.Subject == target.Subject);
            Post("remindersResult", new { ok = true, id = updated?.Key });
        }
        catch (Exception e)
        {
            Log.Error("Не удалось изменить напоминания", e);
            Fail(e.Message);
        }
    }

    /// <summary>
    /// Ответ на приглашение. О нём может узнать другой человек — и то лишь
    /// когда об этом попросили отдельно: без флага notify статус меняется
    /// только в своём календаре.
    /// </summary>
    private async Task RespondAsync(JsonElement payload)
    {
        string? Text(string name) => payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() : null;
        var id = Text("id");
        void Fail(string message) => Post("respondFailed", new { id, message });
        var sync = _sync;
        if (_exchange is null || sync?.Latest is not { } snapshot)
        {
            Fail("Exchange недоступен. Проверь подключение в настройках.");
            return;
        }

        var target = snapshot.Events.FirstOrDefault(e => e.Key == id);
        if (target is null || !target.CanRespond)
        {
            Log.Warn("Ответ на приглашение: встреча недоступна");
            Fail("Приглашение изменилось или удалено. Проверь календарь.");
            return;
        }

        var answer = Text("response");
        var kind = answer switch
        {
            "accepted" => ResponseKind.Accepted,
            "tentative" => ResponseKind.Tentative,
            "declined" => ResponseKind.Declined,
            _ => ResponseKind.None,
        };
        if (kind == ResponseKind.None)
        {
            Fail("Выбери ответ на приглашение.");
            return;
        }

        var wholeSeries = payload.TryGetProperty("wholeSeries", out var series) &&
                          series.ValueKind == JsonValueKind.True;

        // Отсутствие поля читается как «не оповещать»: письмо живому человеку
        // уходит по явному «да», а не потому, что поле потерялось по дороге
        var notify = payload.TryGetProperty("notify", out var n) &&
                     n.ValueKind == JsonValueKind.True;

        try
        {
            Log.Info($"Отвечаю на приглашение «{target.Subject}»: {answer}"
                     + (wholeSeries ? " (весь ряд)" : "")
                     + (notify ? ", с оповещением организатора" : ", без оповещения"));
            await _exchange.RespondAsync(target.ExternalId, kind, wholeSeries, notify);
            Log.Info(notify ? "Ответ отправлен организатору" : "Ответ записан в календаре");
        }
        catch (Exception e)
        {
            Log.Error("Не удалось ответить на приглашение", e);
            Fail("Exchange не подтвердил ответ. Проверь статус встречи перед повтором.");
            return;
        }

        // Запись уже подтверждена. Ошибка последующего чтения не повод повторять ответ.
        Post("responded", new { id, notify });
        if (_sync == sync)
            await sync.RefreshNowAsync(full: wholeSeries || !SyncService.IsNear(target.StartUtc));
    }

    private async Task RefreshAsync(SyncService sync)
    {
        await sync.RefreshNowAsync(full: true);
        Post("refreshDone", new { ok = sync == _sync && sync.Latest is { Partial: false } });
    }

    private void ScheduleLocal(string? id, bool atStart, bool enabled = true)
    {
        var meeting = _sync?.Latest?.Events.FirstOrDefault(e => e.Key == id);
        var ok = meeting is not null && _notifier?.Schedule(meeting, atStart, enabled) == true;
        Post("localReminderResult", new { id, ok, atStart, enabled, localStarts = _notifier?.LocalStarts });
    }

    // В уведомлении нет ответов на приглашения. Ссылку берём из свежего снимка.
    private void OnToastAction(string action, string? argument)
    {
        Dispatcher.BeginInvoke(() =>
        {
            Log.Info($"Уведомление: нажато «{action}»");
            switch (action)
            {
                case "dismiss":
                    return;
                case "start":
                case "later":
                    ScheduleLocal(argument, action == "start");
                    break;
                default:
                    var meeting = _sync?.Latest?.Events.FirstOrDefault(e => e.Key == argument);
                    if (action == "join" && meeting?.JoinUrl is { } url)
                    {
                        OpenExternally(url);
                        return;
                    }
                    RestoreFromTray();
                    if (meeting is not null) Post("focusEvent", UiMapper.Event(meeting));
                    else Post("eventUnavailable");
                    break;
            }
        });
    }

    private void OnSystemTimeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            TimeZoneInfo.ClearCachedData();      // иначе .NET отдаёт прежнюю зону
            Log.Info($"Часы или зона изменились, теперь {TimeZoneInfo.Local.Id}");
            UpdateDayIcon();                     // могли перевести и через полночь
            if (_sync?.Latest is { } snapshot) SendSnapshot(snapshot);
        });
    }

    /// <summary>
    /// Число на значке должно совпадать с сегодняшним днём — как у иконки
    /// Calendar в macOS. Проверяем раз в полминуты: после полуночи число
    /// сменится незаметно, а стоимость проверки — сравнение двух чисел.
    /// </summary>
    private void StartDayClock()
    {
        var reminders = new DispatcherTimer(TimeSpan.FromSeconds(5), DispatcherPriority.Background,
            (_, _) =>
            {
                if (_sync?.Latest is { } snapshot) _notifier?.Check(snapshot.Events);
            }, Dispatcher);
        Closed += (_, _) => reminders.Stop();
        _dayClock = new DispatcherTimer(
            TimeSpan.FromSeconds(30), DispatcherPriority.Background,
            (_, _) =>
            {
                UpdateDayIcon();
                UpdatePinnedIcon();   // день тот же, но ярлык могли закрепить только что
            }, Dispatcher);

        Closed += (_, _) => _dayClock?.Stop();
    }

    private void UpdateDayIcon()
    {
        var day = DateTime.Now.Day;
        if (day == _iconDay) return;

        _iconDay = day;
        _tray?.SetDay(day);

        try { Icon = CalendarIcon.ForWindow(day); }
        catch (Exception e) { Log.Warn($"Не удалось нарисовать значок окна: {e.Message}"); }

        try
        {
            _dayIconFile = CalendarIcon.SaveFile(day, Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "WinCal", "Icons"));
        }
        catch (Exception e)
        {
            _dayIconFile = null;
            Log.Warn($"Не удалось сохранить значок с числом {day}: {e.Message}");
        }
        UpdatePinnedIcon();
    }

    /// <summary>
    /// Закреплённая кнопка панели задач берёт значок из ярлыка, а не из окна.
    /// Проверяем на каждом тике часов: ярлык могут закрепить и посреди дня.
    /// </summary>
    private void UpdatePinnedIcon()
    {
        if (_dayIconFile is null || Environment.ProcessPath is not { } exe) return;
        try
        {
            var changed = StartMenuShortcut.PointPinnedIconsAt(exe, _dayIconFile);
            if (changed > 0) Log.Info($"Значок на панели задач: {Path.GetFileName(_dayIconFile)}, ярлыков {changed}");
        }
        catch (Exception e)
        {
            Log.Warn($"Не удалось обновить значок на панели задач: {e.Message}");
        }
    }

    private string? _dayIconFile;

    private DispatcherTimer? _dayClock;
    private int _iconDay;

    private void ToggleMaximize() =>
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;

    /// <summary>
    /// Свёрнутое окно по умолчанию уходит в трей, а не остаётся в панели задач:
    /// приложение висит целыми днями ради уведомлений, и держать под него место
    /// в панели незачем — значок в области уведомлений для этого и есть.
    /// В настройках это переключается на обычное сворачивание в панель.
    ///
    /// Ловим здесь, а не только в кнопке «свернуть»: свернуть окно можно и
    /// системой — Win+D, кликом по значку в панели, Snap-раскладкой.
    /// </summary>
    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);

        if (WindowState != WindowState.Minimized) _restoreState = WindowState;
        else if (_settings.MinimizeTo != "taskbar") Hide();
    }

    /// <summary>
    /// Вернуть окно из трея — тем же состоянием, каким его свернули.
    ///
    /// Порядок важен: Show первым. У скрытого окна WPF запоминает WindowState,
    /// но к самому окну его не применяет — если поставить состояние раньше,
    /// окно вылезет обратно свёрнутым (проверено: остаётся на -32000,-32000).
    /// </summary>
    public void RestoreFromTray()
    {
        Show();
        WindowState = _restoreState;
        Activate();
    }

    private WindowState _restoreState = WindowState.Normal;

    private const int WM_WINDOWPOSCHANGED = 0x0047;
    private const uint SWP_SHOWWINDOW = 0x0040;

    /// <summary>
    /// Окно, спрятанное в трей, может показать не WPF, а чужой процесс —
    /// ShowWindow по нашему дескриптору.
    /// Система окно показывает, а WPF о показе не знает: Visibility остаётся
    /// Hidden, WebView2 считает себя невидимым и не рисует — окно чёрное.
    ///
    /// Свой Show() сюда не попадает: WPF ставит Visible раньше, чем зовёт
    /// ShowWindow. Значит, показ при скрытом окне — всегда чужой, и его
    /// доводим до конца тем же путём, что и клик по значку в трее.
    /// </summary>
    private IntPtr ExternalShowHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_WINDOWPOSCHANGED && Visibility != Visibility.Visible)
        {
            var pos = Marshal.PtrToStructure<WindowPos>(lParam);
            if ((pos.Flags & SWP_SHOWWINDOW) != 0)
                Dispatcher.BeginInvoke(RestoreFromTray);
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Hwnd, HwndInsertAfter;
        public int X, Y, Cx, Cy;
        public uint Flags;
    }

    private void Post(string type, object? payload = null) =>
        Web.CoreWebView2?.PostWebMessageAsJson(Bridge.Envelope(type, payload));
}
