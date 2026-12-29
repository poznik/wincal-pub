using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;

using WinCal.Core.Diagnostics;
using WinCal.Core.Model;

namespace WinCal.Core.Sources;

/// <summary>
/// Получает календари iCloud и их цвета через CalDAV.
/// </summary>
public sealed partial class ICloudSource : ICalendarSource, IDisposable
{
    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace CalDav = "urn:ietf:params:xml:ns:caldav";
    private static readonly XNamespace Apple = "http://apple.com/ns/ical/";

    private readonly ICloudOptions _options;
    private readonly HttpClient _http;
    private readonly HttpClient _probe;

    /// <summary>
    /// Паузы перед повтором чтения при временных сбоях iCloud.
    /// </summary>
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];
    private static readonly TimeSpan QuickReadTimeout = TimeSpan.FromSeconds(8);

    private readonly CredentialGuard _guard;
    private readonly SemaphoreSlim _discovery = new(1, 1);
    private sealed record Collection(CalendarInfo Info, Uri Url);
    private volatile IReadOnlyDictionary<string, Collection>? _collections;
    private (Uri Principal, Uri Home)? _directory;
    private sealed record DavResult(Uri Url, XElement Root);

    // Автоматические редиректы не годятся: iCloud уводит на партиционный
    // хост, а HttpClient при смене хоста выбрасывает заголовок Authorization
    // и запрос упирается в 401. Ходим по Location сами.
    public ICloudSource(ICloudOptions options)
        : this(options, new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            // Зависшее установление TLS должно закончиться до следующей попытки.
            ConnectTimeout = TimeSpan.FromSeconds(5),
            ConnectCallback = new ICloudConnector().ConnectAsync,
        }, CredentialGuard.For(options))
    {
    }

    /// <summary>Свой обработчик — для проверки повторов без сервера.</summary>
    internal ICloudSource(ICloudOptions options, HttpMessageHandler handler)
        : this(options, handler, CredentialGuard.Isolated()) { }

    private ICloudSource(ICloudOptions options, HttpMessageHandler handler, CredentialGuard guard)
    {
        _guard = guard;
        _options = options;
        // Общий пул соединений, но у пробного клиента нет заголовка Authorization.
        _probe = new HttpClient(handler, disposeHandler: false);

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 32 * 1024 * 1024,
        };
        var basic = Convert.ToBase64String(
            Encoding.UTF8.GetBytes($"{options.UserName}:{options.AppPassword}"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", basic);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("WinCal/1.0");
    }

    public CalendarSource Kind => CalendarSource.ICloud;
    CredentialGuard? ICalendarSource.AuthGuard => _guard;

    // Включая адреса из ответов DAV и ручные переходы. Пароль приложения
    // не должен уйти через HTTP, произвольный поддомен или нестандартный порт.
    private static Uri Trusted(Uri uri)
    {
        var host = uri.IdnHost;
        const string suffix = "-caldav.icloud.com";
        var partition = host.StartsWith('p') && host.EndsWith(suffix, StringComparison.Ordinal)
                        && host.Length > suffix.Length + 1
                        && !host.AsSpan(1, host.Length - 1 - suffix.Length).ContainsAnyExceptInRange('0', '9');
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Fragment.Length != 0 || !(host == "caldav.icloud.com" || partition))
            throw new InvalidOperationException("Недоверенный адрес CalDAV. Запрос не отправлен");
        return uri;
    }

    private Task<HttpResponseMessage> SendAuthorizedAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Trusted(request.RequestUri!);
        return _guard.SendAsync(_http, request, ct);
    }

    public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
        GetCalendarsAsync(refresh: false, ct);

    public async Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(bool refresh, CancellationToken ct) =>
        (await CollectionsAsync(refresh, ct).ConfigureAwait(false)).Values.Select(c => c.Info).ToArray();

    // Публикуем каталог вместе с адресами и правами одним снимком. При сбое
    // полного опроса читатели продолжают видеть прежний комплект.
    private async Task<IReadOnlyDictionary<string, Collection>> CollectionsAsync(bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!refresh && _collections is { } cached) return cached;
        await _discovery.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && _collections is { } ready) return ready;
            return _collections = await DiscoverAsync(ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            _directory = null;
            throw;
        }
        finally { _discovery.Release(); }
    }

    private async Task<(Uri Principal, Uri Home)> DirectoryAsync(CancellationToken ct)
    {
        var principal = await PropFindHrefAsync(Trusted(new Uri(_options.RootUrl)),
            """<?xml version="1.0"?><propfind xmlns="DAV:"><prop><current-user-principal/></prop></propfind>""",
            Dav + "current-user-principal", ct).ConfigureAwait(false);

        var home = await PropFindHrefAsync(principal,
            """<?xml version="1.0"?><propfind xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav"><prop><C:calendar-home-set/></prop></propfind>""",
            CalDav + "calendar-home-set", ct).ConfigureAwait(false);
        return (principal, home);
    }

    private async Task<IReadOnlyDictionary<string, Collection>> DiscoverAsync(CancellationToken ct)
    {
        // Адрес уже известен. В полном опросе и перед записью заново запрашиваем
        // только коллекции и права. При исчезновении каталога начинаем с principal.
        var (principal, home) = _directory ??= await DirectoryAsync(ct).ConfigureAwait(false);
        var doc = await SendAsync(home, "PROPFIND", """
            <propfind xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav" xmlns:I="http://apple.com/ns/ical/">
              <prop><displayname/><resourcetype/><owner/><current-user-privilege-set/>
                <I:calendar-color/><C:supported-calendar-component-set/></prop>
            </propfind>
            """, "1", ct).ConfigureAwait(false);

        var collections = new Dictionary<string, Collection>();
        if (!doc.Root.Elements(Dav + "response").Any()) throw Incomplete();
        foreach (var response in Responses(doc))
        {
            var types = Property(response, Dav + "resourcetype") ?? throw Incomplete();
            if (types.Element(CalDav + "calendar") is null) continue;
            var components = Property(response, CalDav + "supported-calendar-component-set");
            if (components is { HasElements: true } &&
                !components.Elements().Any(c => c.Attribute("name")?.Value == "VEVENT")) continue;

            var url = ResourceUri(doc, response);
            if (!url.AbsolutePath.EndsWith('/')) url = new UriBuilder(url) { Path = url.AbsolutePath + "/" }.Uri;
            var id = "icloud:" + url.Segments[^1].Trim('/');
            var name = Property(response, Dav + "displayname")?.Value;
            var rights = Property(response, Dav + "current-user-privilege-set");
            var privileges = rights?.Elements(Dav + "privilege").Elements().Select(e => e.Name).ToHashSet() ?? [];
            // На серверах без ACL собственную коллекцию определяем по principal.
            // Явно выданные права приоритетнее совпадения владельца.
            var owner = Property(response, Dav + "owner")?.Element(Dav + "href")?.Value;
            var isOwner = !string.IsNullOrWhiteSpace(owner) &&
                          Trusted(new Uri(doc.Url, owner)).AbsolutePath.TrimEnd('/') == principal.AbsolutePath.TrimEnd('/');
            var rightsRejected = response.Elements(Dav + "propstat").Any(s =>
                s.Element(Dav + "prop")?.Element(Dav + "current-user-privilege-set") is not null &&
                !Successful(s) && s.Element(Dav + "status")?.Value.Contains(" 404 ") != true);
            var write = privileges.Contains(Dav + "all") || privileges.Contains(Dav + "write") ||
                        rights is null && !rightsRejected && isOwner;
            var permissions = new CalendarPermissions(
                write || privileges.Contains(Dav + "bind"),
                write || privileges.Contains(Dav + "write-content"),
                write || privileges.Contains(Dav + "unbind"));
            var info = new CalendarInfo
            {
                Id = id,
                Source = CalendarSource.ICloud,
                Name = string.IsNullOrWhiteSpace(name) ? "iCloud" : name,
                Color = NormalizeColor(Property(response, Apple + "calendar-color")?.Value),
                CanCreate = permissions.CanCreate,
                CanEdit = permissions.CanEdit,
                CanDelete = permissions.CanDelete,
                EffectiveRights = rights is null ? null : permissions,
            };
            if (!collections.TryAdd(id, new Collection(info, url)))
                throw new InvalidDataException("Список календарей iCloud неоднозначен");
        }
        return collections;
    }

    public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
        DateTime fromUtc, DateTime toUtc, CancellationToken ct = default) =>
        ReadEventsAsync(fromUtc, toUtc, null, ct);

    Task<IReadOnlyList<CalEvent>> ICalendarSource.ReadEventsAsync(
        DateTime fromUtc, DateTime toUtc, Action<CalendarInfo> reading, CancellationToken ct) =>
        ReadEventsAsync(fromUtc, toUtc, reading, ct);

    Task<IReadOnlyList<CalEvent>> ICalendarSource.ReadEventsAsync(DateTime fromUtc, DateTime toUtc,
        Action<CalendarInfo> reading, Action<CalEvent> cancelled, CancellationToken ct) =>
        ReadEventsAsync(fromUtc, toUtc, reading, ct, cancelled);

    private async Task<IReadOnlyList<CalEvent>> ReadEventsAsync(
        DateTime fromUtc, DateTime toUtc, Action<CalendarInfo>? reading, CancellationToken ct,
        Action<CalEvent>? cancelled = null)
    {
        var calendars = await CollectionsAsync(refresh: false, ct).ConfigureAwait(false);
        var result = new List<CalEvent>();

        // У плавающего времени и дат без часов серверная зона может не совпадать
        // с местной. Забираем соседние даты, точное окно проверяем при разборе.
        var body = FormattableString.Invariant($"""
            <?xml version="1.0"?>
            <C:calendar-query xmlns:D="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">
              <D:prop><D:getetag/><C:calendar-data/></D:prop>
              <C:filter><C:comp-filter name="VCALENDAR"><C:comp-filter name="VEVENT">
                <C:time-range start="{fromUtc.AddDays(-1):yyyyMMdd'T'HHmmss'Z'}" end="{toUtc.AddDays(1):yyyyMMdd'T'HHmmss'Z'}"/>
              </C:comp-filter></C:comp-filter></C:filter>
            </C:calendar-query>
            """);

        foreach (var (calendar, url) in calendars.Values)
        {
            ct.ThrowIfCancellationRequested();
            reading?.Invoke(calendar);
            var before = result.Count;
            var doc = await SendAsync(url, "REPORT", body, "1", ct).ConfigureAwait(false);
            var resources = 0;
            foreach (var response in Responses(doc))
            {
                ct.ThrowIfCancellationRequested();
                resources++;
                var data = Property(response, CalDav + "calendar-data")?.Value;
                var revision = Property(response, Dav + "getetag")?.Value.Trim();
                if (!EntityTagHeaderValue.TryParse(revision, out var tag) || tag.IsWeak || tag.Tag == "*")
                    revision = null;
                if (string.IsNullOrWhiteSpace(data)) throw Incomplete();
                var resource = ResourceUri(doc, response);
                var parsed = LoadResource(data);
                if (cancelled != null)
                    ReadCancellations(parsed, calendar.Id, fromUtc, toUtc, cancelled, ct);
                foreach (var item in Expand(parsed, calendar.Id, fromUtc, toUtc, resource.AbsoluteUri, revision, ct, cancelled))
                {
                    if (result.Count >= 100_000) throw TooMany();
                    result.Add(item);
                }
            }

            Log.Debug($"iCloud: ресурсов {resources}, событий {result.Count - before}");
        }

        return result;
    }

    /// <summary>iCloud отдаёт цвет как #RRGGBBAA — альфа нам не нужна.</summary>
    internal static string NormalizeColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "#8e8e93";
        var hex = value.Trim();
        if (!hex.StartsWith('#')) hex = "#" + hex;
        return hex.Length >= 7 && hex[1..7].All(Uri.IsHexDigit) ? hex[..7] : "#8e8e93";
    }

    private static InvalidDataException Incomplete() =>
        new("iCloud вернул неполные данные. Сохранены данные предыдущего опроса");

    private static Uri ResourceUri(DavResult doc, XElement response) =>
        response.Element(Dav + "href")?.Value is { Length: > 0 } href
            ? Trusted(new Uri(doc.Url, href)) : throw Incomplete();

    private static bool Successful(XElement element) =>
        element.Element(Dav + "status")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            is [_, { Length: 3 } code, ..] && int.TryParse(code, out var status) && status is >= 200 and < 300;

    private static IEnumerable<XElement> Responses(DavResult doc)
    {
        foreach (var response in doc.Root.Elements(Dav + "response"))
        {
            if (response.Element(Dav + "status") is not null && !Successful(response)) throw Incomplete();
            yield return response;
        }
    }

    // В 207 статус есть у каждой группы свойств. Ошибка необязательного
    // цвета не должна скрыть календарь, отказ в calendar-data — должен прервать опрос.
    private static XElement? Property(XElement response, XName name) =>
        response.Elements(Dav + "propstat").Where(Successful)
            .Select(s => s.Element(Dav + "prop")?.Element(name)).FirstOrDefault(p => p is not null);

    private async Task<Uri> PropFindHrefAsync(Uri url, string body, XName property, CancellationToken ct)
    {
        var doc = await SendAsync(url, "PROPFIND", body, "0", ct).ConfigureAwait(false);
        var href = Responses(doc).Select(r => Property(r, property)?.Element(Dav + "href")?.Value)
            .FirstOrDefault(h => !string.IsNullOrWhiteSpace(h)) ?? throw Incomplete();
        return Trusted(new Uri(doc.Url, href));
    }

    /// <summary>
    /// Запрос на чтение с повторами. Повторяются только сбои самого сервера
    /// и сети: отказ входа повтором не лечится, а 4xx означает ошибку запроса.
    /// </summary>
    private async Task<DavResult> SendAsync(
        Uri url, string method, string body, string depth, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            // Первые две попытки быстро освобождают зависшее соединение.
            // Последней оставляем все 30 секунд HttpClient для большого REPORT.
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (attempt < RetryDelays.Length) read.CancelAfter(QuickReadTimeout);
            var warmUp = Task.CompletedTask;
            try
            {
                return await SendOnceAsync(url, method, body, depth, read.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && attempt < RetryDelays.Length)
            {
                Log.Info($"iCloud: таймаут {method}, повтор {attempt + 1} через {RetryDelays[attempt].TotalSeconds:F0} с");
                warmUp = ICloudConnector.WarmUpAsync(_probe, new Uri(url, "/"), RetryDelays[attempt], ct);
            }
            catch (HttpRequestException e) when (attempt < RetryDelays.Length && IsTransient(e))
            {
                Log.Debug($"iCloud: {method} {url.Host} сорвался ({e.StatusCode}), "
                          + $"повтор {attempt + 1} через {RetryDelays[attempt].TotalSeconds:F0} с");
            }
            await Task.WhenAll(Task.Delay(RetryDelays[attempt], ct), warmUp).ConfigureAwait(false);
        }
    }

    /// <summary>Сбой, который проходит сам: 5xx или обрыв соединения без ответа.</summary>
    internal static bool IsTransient(HttpRequestException e) =>
        e.StatusCode is null || (int)e.StatusCode >= 500;

    private async Task<DavResult> SendOnceAsync(
        Uri url, string method, string body, string depth, CancellationToken ct)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/xml"),
            };
            request.Headers.Add("Depth", depth);

            using var response = await SendAuthorizedAsync(request, ct).ConfigureAwait(false);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null)
            {
                var location = response.Headers.Location;
                url = Trusted(new Uri(url, location));
                continue;
            }

            if ((int)response.StatusCode != 207)
                throw new HttpRequestException(
                    $"CalDAV ответил {(int)response.StatusCode} на {method}", null, response.StatusCode);

            var document = XDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (document.Root?.Name != Dav + "multistatus") throw Incomplete();
            return new DavResult(url, document.Root);
        }
        // Петля перенаправлений повтором не лечится, поэтому не HttpRequestException
        throw new InvalidOperationException("CalDAV: слишком много перенаправлений");
    }

    public void Dispose()
    {
        _probe.Dispose();
        _http.Dispose();
    }
}
