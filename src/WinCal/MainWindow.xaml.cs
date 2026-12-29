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
    private string[] _myAddresses = [];

    /// <summary>Нужен отдельно от списка источников: отвечать на приглашения
    /// умеет только Exchange.</summary>
    private ExchangeSource? _exchange;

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
    private const string StartUrl = Bridge.StartUrl;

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
            if (NativeWindowStyle.Source(this) is { } source)
            {
                _maxButton.Attach(source);
                source.AddHook(ExternalShowHook);
                _hotkeys = new CalendarHotkeys(source, TogglePrivacy, JoinNearest);
            }
            Log.Info($"Глобальные клавиши WinCal: приватность {PrivacyKeyAvailable}, подключение {JoinKeyAvailable}");

            // Свой AUMID у окна — чтобы панель задач взяла значок окна, а не
            // ярлыка: значок окна мы меняем в полночь, значок ярлыка — нет
            StartMenuShortcut.SetWindowAumid(
                new WindowInteropHelper(this).Handle, MeetingNotifier.WindowAumid);
        };

        // Сетка рисуется в зоне машины, а времена приходят готовыми строками
        // местного времени. При смене зоны их нужно пересобрать — иначе день
        // остался бы нарисованным по старой зоне до перезапуска.
        Microsoft.Win32.SystemEvents.TimeChanged += OnSystemTimeChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += ScreensChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= ScreensChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.TimeChanged -= OnSystemTimeChanged;
        Closed += (_, _) => _hotkeys?.Dispose();
        Closed += (_, _) => _pipe?.Dispose();
        Closed += (_, _) => _updates?.Dispose();
        Closed += (_, _) => StopSession();
        WatchAbsence();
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
        core.SetVirtualHostNameToFolderMapping(Bridge.AppHost, wwwroot, CoreWebView2HostResourceAccessKind.Deny);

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
        core.NewWindowRequested += (_, e) => { e.Handled = true; if (!_privacy.Active) OpenExternally(e.Uri); };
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
        if (Bridge.IsAppPage(e.Uri)) return;

        e.Cancel = true;
        if (!_privacy.Active) OpenExternally(e.Uri);
    }

    private static void OpenExternally(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return;
        if (parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length != 0 || parsed.Host.Length == 0) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = parsed.AbsoluteUri,
                UseShellExecute = true,
            });
        }
        catch (System.ComponentModel.Win32Exception e) { Log.Error("Не удалось открыть ссылку", e); }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!Bridge.IsAppPage(e.Source) || Bridge.Parse(e.WebMessageAsJson) is not { } message) return;
        try { Dispatch(message); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            KeyNotFoundException or ArgumentException or FormatException or IOException or UnauthorizedAccessException)
        {
            Log.Error("Не удалось обработать сообщение окна", error);
        }
    }

    private void Dispatch(Bridge.Incoming message)
    {
        // Тип команды, без содержимого: по нему видно, что делал в окне —
        // листал дни, отвечал, создавал. Полей не пишем, чтобы журнал не
        // превратился в копию календаря.
        Log.Debug($"Из окна: {message.Type}");

        if (_privacy.Active && message.Type is "openAccounts" or "installUpdate" or "previewNotification" or "openLink")
            return;

        switch (message.Type)
        {
            case "markChangesSeen":
                if (!_privacy.Active && message.Payload.Deserialize<ReadChanges>(Bridge.Json) is { } seen)
                    _changes?.MarkSeen(seen);
                break;
            case "requestInvitation":
                ShowInvitation(message.Payload);
                break;
            case "cancelInvitation":
                if (message.Payload.ValueKind == JsonValueKind.Object &&
                    message.Payload.TryGetProperty("requestId", out var cancelId) &&
                    cancelId.ValueKind == JsonValueKind.String && cancelId.GetString() == _invitation?.RequestId)
                    _invitation = null;
                break;
            case "previewTransfer":
                _invitation = null;
                _ = PreviewTransferAsync(message.Payload);
                break;
            case "cancelTransfer":
                if (message.Payload.ValueKind == JsonValueKind.Object &&
                    message.Payload.TryGetProperty("requestId", out var requestId) && requestId.GetString() is { } previewId)
                    CancelTransfer(previewId);
                break;
            case "searchMeetings":
            case "requestWeek":
            case "cancelSearch":
            case "cancelWeek":
                Explore(message);
                break;
            case "requestBusy":
                if (!_privacy.Active && message.Payload.Deserialize<AvailabilityRequest>(Bridge.Json) is { } query)
                    Post("busyIntervals", Availability.Describe(query, _sync?.Latest, _sync?.Progress ?? [], DateTime.UtcNow));
                break;
            case "setPrivacy":
                SetPrivacy(message.Payload);
                break;
            case "saveMeetingDomains":
                SaveMeetingDomains(message.Payload);
                break;
            case "joinMeeting":
                OpenMeetingLink(message.Payload);
                break;
            case "ready":
                ResetExploration();
                CancelTransfer();
                _invitation = null;
                _webReady = true;
                SendNotificationScreens();
                SendState();
                if (_sync is null) ShowAccounts();
                Post("updateStatus", _updates?.Status);
                UpdateInstaller.SignalReady(Environment.GetCommandLineArgs()[1..]);
                break;

            case "checkUpdate":
                if (_updates != null) _ = _updates.RunAsync(manual: true);
                break;

            case "installUpdate":
                if (_busy) break;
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
                    var changed = updated.NotificationMode != _settings.NotificationMode ||
                        !(updated.MutedCalendarIds ?? []).SequenceEqual(_settings.MutedCalendarIds ?? []);
                    if (updated.NotificationMonitor != _settings.NotificationMonitor) _cards.CloseAll();
                    SettingsStore.Save(updated);
                    _settings = updated;
                    if (changed)
                    {
                        _notifier?.SettingsChanged();
                        if (updated.NotificationMode is "windows" or "off") _cards.CloseAll();
                        else if (_sync?.Latest is { } view)
                            _cards.Refresh(view.Events, _notifier?.LocalStarts ?? [], DateTime.UtcNow, _privacy);
                    }
                }
                break;

            case "previewNotification":
                if (_settings.NotificationMode == "wincal" && !_cards.Preview()) Post("previewFailed");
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
                    picked.Year is >= 2 and <= 9998 && picked.Date != _shownDate)
                {
                    _shownDate = picked.Date;
                    if (_sync?.Latest is { } current) SendSnapshot(current);
                }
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
            case "deleteEvent":
            case "updateEvent":
            case "moveEvent":
            case "copyEvent":
            case "setReminders":
            case "respond":
                _ = RunWriteAsync(message.Type, message.Payload);
                break;

            case "openAccounts":
                SendNotificationScreens();
                Post("accounts", AccountsDialog.ToUi(AccountSettings.Load()));
                break;

            case "testAccounts":
                _ = AccountsAsync(message.Payload, test: true);
                break;

            case "saveAccounts":
                _ = AccountsAsync(message.Payload, test: false);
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
        if (_busy) return;
        _busy = true;
        Web.IsEnabled = false;
        try { await _updates!.RunAsync(manual: true, install: true); }
        finally { Web.IsEnabled = true; _busy = false; }
    }

    private void StartSync()
    {
        try
        {
            var accounts = AccountSettings.Load();
            var (exchange, icloud) = (accounts.Exchange, accounts.ICloud);
            _myAddresses = string.IsNullOrWhiteSpace(exchange?.Email) ? [] : [exchange.Email];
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
                if (_webReady) ShowAccounts();
                return;
            }

            _cards.CloseAll();
            _notifier = new MeetingNotifier(OnToastAction, _cards, () => _privacy, () => _settings);
            var sync = _sync = new SyncService(new CalendarService(sources));
            StartChanges(accounts, sync);
            SendSyncStatus(null);
            // Опрос идёт в фоне, а трогать WebView2 можно только из потока окна
            sync.Updated += snapshot => Dispatcher.BeginInvoke(() =>
            {
                if (_sync != sync) return; // доступы уже поменяли
                Log.Info($"Снимок: календарей {snapshot.Calendars.Count},"
                         + $" событий {snapshot.Events.Count}, отказов {snapshot.Failures.Count}");
                foreach (var failure in snapshot.Failures)
                    Log.Warn($"{failure.Source}: ошибка чтения, отказ входа {failure.AuthFailed}");
                SendSnapshot(snapshot);
                _changes?.Observe(snapshot);
                _notifier?.Check(snapshot.Events);
            });
            sync.StatusChanged += () => Dispatcher.BeginInvoke(() =>
            {
                if (_sync == sync && _webReady) SendSyncStatus(sync.Latest);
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
            ? new CalendarView(snapshot, sync.Sources, _myAddresses) { Presentation = _privacy }
            : null;

    private void SendState()
    {
        Post("theme", new { dark = SystemTheme.IsDark, mica = _micaEnabled });
        SendPrivacy();
        Post("settings", _settings);
        if (_sync?.Latest is { } snapshot) SendSnapshot(snapshot);
        else SendSyncStatus(null);
        SendChanges();
    }

    private UiMapper.Inbox? _inbox;

    private void SendSnapshot(CalendarSnapshot snapshot)
    {
        if (!ReferenceEquals(snapshot, _indexedSnapshot)) ClearSearchIndex();
        var from = _shownDate - SentWindow;
        var to = _shownDate + SentWindow + TimeSpan.FromDays(1);

        var events = snapshot.Events
            .Where(e => e.EndUtc.ToLocalTime() >= from && e.StartUtc.ToLocalTime() < to)
            .ToList();

        Log.Info($"Отдано вёрстке: {events.Count} событий вокруг {_shownDate:dd.MM}");

        // Счётчик у календаря — сколько приглашений ждут ответа. Считаем по
        // всему загруженному окну, а не по видимому дню: это про «разгрести»,
        // а не про «что сегодня».
        if (!_privacy.Active && _inbox?.Snapshot != snapshot) _inbox = new UiMapper.Inbox(snapshot, _sync?.Progress);
        var calendars = snapshot.Calendars.ToDictionary(c => c.Id);

        Post("state", new
        {
            calendars = snapshot.Calendars.Select((c, i) =>
                UiMapper.Calendar(c, _inbox?.Pending.GetValueOrDefault(c.Id) ?? 0, _privacy, i)),
            events = events.Select(e => UiMapper.Event(e, calendars.GetValueOrDefault(e.CalendarId), _privacy)),
            monitorEvents = UiMapper.MonitorEvents(snapshot.Events, DateTime.Today, _privacy),
            shownDate = _shownDate.ToString("yyyy-MM-dd"),
            inbox = _inbox?.Items ?? [],
            localStarts = _privacy.Active ? [] : _notifier?.LocalStarts,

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
        Post("syncStatus", SyncDiagnostics.Describe(_sync, snapshot, _privacy.Mode, _shownDate));
    }

    /// <summary>Показать окно доступов — из меню значка или при первом запуске.</summary>
    public void ShowAccounts()
    {
        if (_privacy.Active) return;
        Show();
        Activate();
        SendNotificationScreens();
        Post("accounts", AccountsDialog.ToUi(AccountSettings.Load()));
    }

    public void ShowUpdates()
    {
        if (_privacy.Active) return;
        RestoreFromTray();
        Post("showUpdates", AccountsDialog.ToUi(AccountSettings.Load()));
    }

    // Все точки входа работают на Dispatcher. Пока меняется встреча, не заменяем
    // клиентов, не закрываем приложение установщиком и не принимаем вторую запись.
    private bool _busy;
    private bool _webReady;

    private void StopSession()
    {
        ResetExploration();
        CancelTransfer();
        _invitation = null;
        StopChanges();
        var old = _sync;
        _sync = null;
        old?.Dispose();
        _exchange = null;
        _icloud?.Dispose();
        _icloud = null;
        _myAddresses = [];
        _notifier = null;
        _inbox = null;
        _cards.CloseAll();
    }

    private async Task AccountsAsync(JsonElement payload, bool test)
    {
        if (_privacy.Active) return;
        if (_busy)
        {
            Post("accountsResult", new { ok = false, message = "Дождись завершения текущего действия." });
            return;
        }
        _busy = true;
        try
        {
            var current = AccountSettings.Load();
            var accounts = AccountsDialog.FromUi(payload, current);
            if (!accounts.Configured)
                throw new InvalidOperationException("Заполни хотя бы один источник.");
            if (test)
            {
                var (ok, message) = await AccountsDialog.TestAsync(accounts);
                if (!_privacy.Active) Post("accountsResult", new { ok, message, close = false });
                return;
            }

            CredentialStore.Save(accounts);
            if (accounts != current || _sync == null)
            {
                StopSession();
                var updated = AccountsDialog.ForAccounts(_settings, current, accounts);
                if (updated != _settings)
                {
                    _settings = updated;
                    SettingsStore.Save(updated);
                }
                Post("resetSession");
                SendPrivacy();
                Post("settings", _settings);
                StartSync();
            }
            Post("accountsResult", new { ok = true, close = true });
        }
        catch (Exception e)
        {
            Log.Error("Ошибка настройки доступа", e);
            Post("accountsResult", new { ok = false, message = e is InvalidOperationException
                ? e.Message : "Не удалось обработать настройки доступа." });
        }
        finally { _busy = false; }
    }

    private async Task RunWriteAsync(string type, JsonElement payload)
    {
        var operationId = payload.ValueKind == JsonValueKind.Object &&
            payload.TryGetProperty("operationId", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        DateTime? pendingSinceUtc = null;
        string[] pendingGroups = [];
        bool pendingFull = false;
        TransferConfirmation? transfer = null;
        CalEvent? verifiedSource = null;

        void Reply(bool ok, string? message = null, string? id = null, bool notify = false, bool awaitingSync = false,
            bool partial = false)
        {
            var reply = type switch
            {
                "createEvent" => "createResult",
                "deleteEvent" => "deleteResult",
                "moveEvent" => "moveResult",
                "copyEvent" => "copyResult",
                "updateEvent" => "updateResult",
                "setReminders" => "remindersResult",
                _ => ok ? "responded" : "respondFailed",
            };
            if (_privacy.Active)
            {
                Post(reply, new { operationId, ok, notify, partial, message = ok ? null : "Операция недоступна или не подтверждена." });
                return;
            }
            Post(reply, new
            {
                operationId, ok, message, id, notify, awaitingSync, pendingSinceUtc, pendingGroups, pendingFull,
                partial, sourceId = verifiedSource?.Key, targetId = transfer == null ? null : id,
                sourceStartLocal = (verifiedSource?.StartUtc ?? transfer?.SourceStart)?.ToLocalTime().ToString("s"),
                targetStartLocal = transfer?.TargetStart.ToLocalTime().ToString("s"),
            });
        }

        if (_privacy.Active || _busy || _sync is not { } sync)
        {
            Reply(false, "Дождись завершения текущей операции и загрузки календаря.");
            return;
        }
        _busy = true;
        try
        {
            WriteResult result;
            try
            {
                if (!Guid.TryParseExact(operationId, "D", out _) ||
                    payload.Deserialize<CalendarCommand>(Bridge.Json) is not { } command)
                    throw new JsonException();
                pendingGroups = ChangedGroups(sync.Latest, command);
                if (type is "copyEvent" or "moveEvent" || type == "updateEvent" && command.PreviewToken != null)
                    transfer = _confirmation;
                CancelTransfer();
                var previousItem = command.Id == null ? null : sync.Latest?.Events.FirstOrDefault(e => e.Key == command.Id);
                var invitation = type == "respond" ? await RecheckInvitationAsync(command, sync) : null;
                _invitation = null;
                result = await new CalendarCommands(sync, _exchange, _icloud).ExecuteAsync(type, command, transfer, invitation);
                _changes?.ConfirmWrite(type, result, previousItem, transfer != null);
                pendingSinceUtc = DateTime.UtcNow;
                pendingFull = result.Full;
            }
            catch (TransferIncompleteException incomplete) when (transfer != null)
            {
                Log.Warn($"Нужно проверить оба календаря после {type}.");
                pendingSinceUtc = DateTime.UtcNow;
                pendingFull = true;
                var previous = sync.Latest;
                await RereadAsync(sync, true);
                verifiedSource = VerifiedSource(transfer, previous, sync.Latest);
                var copy = new WriteResult(true, transfer.Prepared.Destination.Id, incomplete.ExternalId, transfer.TargetStart);
                Reply(false, incomplete.Message, await TargetKeyAsync(transfer, copy, sync.Latest, previous), partial: true);
                return;
            }
            catch (Exception e)
            {
                if (transfer == null) Log.Error($"Не удалось выполнить {type}", e);
                else Log.Warn($"Не удалось выполнить {type} ({e.GetType().Name})");
                Reply(false, e switch
                {
                    SourceAuthException => "Вход отклонён. Проверь доступы. Повторный вход отложен на 30 минут после отказа.",
                    InvalidOperationException or NotSupportedException => e.Message,
                    JsonException => "Проверь данные встречи.",
                    _ => "Нет подтверждения от сервера. Проверь календарь перед повтором.",
                });
                if (e is not (JsonException or NotSupportedException or SourceAuthException)
                    && !(type == "respond" && e is InvalidOperationException)) _ = RereadAsync(sync, true);
                return;
            }

            // Подтверждение записи не зависит от доступности повторного чтения.
            if (type is "createEvent" or "deleteEvent" or "respond")
            {
                Reply(true, notify: result.Notify, awaitingSync: true);
                _ = RereadAsync(sync, result.Full);
                return;
            }
            var before = sync.Latest;
            var fresh = await RereadAsync(sync, result.Full);
            if (transfer != null) verifiedSource = VerifiedSource(transfer, before, sync.Latest);
            Reply(true, id: await TargetKeyAsync(transfer, result, sync.Latest, before), awaitingSync: !fresh);
        }
        finally { _busy = false; }
    }

    private static async Task<bool> RereadAsync(SyncService sync, bool full)
    {
        try { return await sync.RefreshNowAsync(full); }
        catch (Exception e)
        {
            Log.Error("Не удалось перечитать календарь", e);
            return false;
        }
    }

    private async Task RefreshAsync(SyncService sync)
    {
        var ok = await RereadAsync(sync, true);
        Post("refreshDone", new { ok = ok && sync == _sync });
    }

    private void ScheduleLocal(string? id, bool atStart, bool enabled = true)
    {
        var meeting = _sync?.Latest?.Events.FirstOrDefault(e => e.Key == id);
        var ok = meeting is not null && !_privacy.Masks(meeting) && _notifier?.Schedule(meeting, atStart, enabled) == true;
        Post("localReminderResult", new { id, ok, atStart, enabled, localStarts = _privacy.Active ? [] : _notifier?.LocalStarts });
    }

    // В уведомлении нет ответов на приглашения. Ссылку берём из свежего снимка.
    private void OnToastAction(string action, string argument, MeetingAlert.Content shown)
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
                    if (action == "join")
                    {
                        if (meeting is not null && MeetingActions.CanJoinAlert(meeting, shown, _privacy, DateTime.UtcNow))
                            JoinOrChoose([meeting]);
                        else JoinMessage("Ссылка изменилась или недоступна. Открой встречу заново.");
                        return;
                    }
                    RestoreFromTray();
                    if (meeting is not null) Post("focusEvent", UiMapper.Event(meeting,
                        _sync?.Latest?.Calendars.FirstOrDefault(c => c.Id == meeting.CalendarId), _privacy));
                    else Post("eventUnavailable");
                    break;
            }
        });
    }

    private void OnSystemTimeChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            CheckExpiry();
            TimeZoneInfo.ClearCachedData();      // иначе .NET отдаёт прежнюю зону
            Log.Info($"Часы или зона изменились, теперь {TimeZoneInfo.Local.Id}");
            UpdateDayIcon();                     // могли перевести и через полночь
            if (_sync?.Latest is { } snapshot) SendSnapshot(snapshot);
            _changes?.Reformat();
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
                CheckExpiry();
                TrackAbsence();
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
