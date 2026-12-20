// Прогон ядра без интерфейса: читает оба источника и печатает день.
// Нужен, чтобы проверять работу с живыми ящиками, не поднимая окно.
//
// Запуск:  dotnet run --project tools/WinCal.Probe -- <путь к .env> [смещение в днях]
//
// ВАЖНО: одна попытка входа на источник. Повторные неудачные попытки
// блокируют доменную учётную запись.

using System.Text;

using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;

Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Укажи путь к файлу .env. Вывод может содержать данные встреч.");
    return 1;
}
var envPath = args[0];
var dayOffset = args.Length > 1 && int.TryParse(args[1], out var d) ? d : 0;
var env = LoadEnv(envPath);

var sources = new List<ICalendarSource>();

if (env.TryGetValue("EWS_SERVER", out var server) && server.Length > 0)
{
    sources.Add(new ExchangeSource(new ExchangeOptions
    {
        Server = server,
        Email = env.GetValueOrDefault("EWS_EMAIL", ""),
        UserName = env.GetValueOrDefault("EWS_USERNAME", ""),
        Password = env.GetValueOrDefault("EWS_PASSWORD", ""),
        VerifySsl = env.GetValueOrDefault("EWS_VERIFY_SSL", "true") != "false",
    }));
}

if (env.TryGetValue("ICLOUD_USER", out var icloudUser) && icloudUser.Length > 0)
{
    sources.Add(new ICloudSource(new ICloudOptions
    {
        UserName = icloudUser,
        AppPassword = env.GetValueOrDefault("ICLOUD_APPPASS", ""),
        RootUrl = env.GetValueOrDefault("ICLOUD_CALDAV_URL", "https://caldav.icloud.com"),
    }));
}

if (sources.Count == 0)
{
    Console.WriteLine("В .env не задан ни один источник");
    return 1;
}

var day = DateTime.Today.AddDays(dayOffset);
var fromUtc = day.ToUniversalTime();
var toUtc = day.AddDays(1).ToUniversalTime();

Console.WriteLine($"День {day:dd.MM.yyyy}, зона {TimeZoneInfo.Local.Id}\n");

var service = new CalendarService(sources);
var snapshot = await service.FetchAsync(fromUtc, toUtc);

Console.WriteLine($"Календари ({snapshot.Calendars.Count}):");
foreach (var calendar in snapshot.Calendars)
    Console.WriteLine($"  [{calendar.Group,-8}] {calendar.Name,-28} {calendar.Color}");

Console.WriteLine($"\nСобытия ({snapshot.Events.Count}):");
foreach (var e in snapshot.Events)
{
    var start = e.StartUtc.ToLocalTime();
    var end = e.EndUtc.ToLocalTime();
    var when = e.AllDay ? "весь день    " : $"{start:HH:mm}–{end:HH:mm}";
    var calendar = snapshot.Calendars.FirstOrDefault(c => c.Id == e.CalendarId)?.Name ?? e.CalendarId;

    Console.WriteLine($"  {when}  {e.Subject}");
    Console.WriteLine($"      календарь: {calendar}, статус: {Describe(e.MyResponse)}"
                      + (e.Recurring ? ", повторяется" : ""));
    if (e.JoinUrl is not null) Console.WriteLine($"      ссылка: {e.JoinUrl}");
    if (e.Attendees.Count > 0)
    {
        var answered = e.Attendees.Count(a => a.Response == ResponseKind.Accepted);
        Console.WriteLine($"      участников: {e.Attendees.Count}, подтвердили: {answered}");
    }
    foreach (var minutes in e.Reminders) Console.WriteLine($"      напоминание: за {minutes} мин");
    if (e.Body is { Length: > 0 } body)
    {
        var firstLine = body.Split('\n')[0];
        Console.WriteLine($"      описание ({body.Length} симв.): "
                          + (firstLine.Length > 60 ? firstLine[..60] + "…" : firstLine));
    }
}

foreach (var failure in snapshot.Failures)
{
    Console.WriteLine($"\n❌ {failure.Source}: {failure.Message}");
    if (failure.AuthFailed)
        Console.WriteLine("   Это отказ входа — повторять запрос нельзя, учётка блокируется.");
}

return snapshot.Failures.Count > 0 ? 2 : 0;


static string Describe(ResponseKind kind) => kind switch
{
    ResponseKind.Accepted => "принято",
    ResponseKind.Tentative => "возможно",
    ResponseKind.Declined => "отклонено",
    ResponseKind.NoResponse => "нет ответа",
    ResponseKind.Organizer => "я организатор",
    ResponseKind.Unknown => "неизвестно",
    _ => "без приглашения",
};

static Dictionary<string, string> LoadEnv(string path)
{
    var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (!File.Exists(path)) return result;

    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim();
        if (line.Length == 0 || line[0] == '#') continue;
        var separator = line.IndexOf('=');
        if (separator <= 0) continue;
        result[line[..separator].Trim()] = line[(separator + 1)..].Trim();
    }
    return result;
}
