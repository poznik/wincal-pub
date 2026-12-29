using System.Net;
using System.Text;

using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

/// <summary>
/// Проверки повторных запросов к iCloud при временных ошибках чтения.
/// </summary>
public class ICloudRetryTests
{
    [Fact]
    public void Новое_соединение_предпочитает_другой_адрес_из_свежего_DNS()
    {
        var connector = new ICloudConnector();
        var first = IPAddress.Parse("192.0.2.1");
        var second = IPAddress.Parse("192.0.2.2");
        var third = IPAddress.Parse("192.0.2.3");
        Assert.Equal([first, second], connector.Order([first, second]));
        connector.Remember(first);
        Assert.Equal([second, first], connector.Order([first, second]));
        connector.Remember(second);
        Assert.Equal([third, first, second], connector.Order([second, first, third]));
        Assert.Equal([second], connector.Order([second]));
    }

    /// <summary>Один ответ на все три шага: principal, home-set и список календарей.</summary>
    private const string Multistatus = """
        <?xml version="1.0"?>
        <multistatus xmlns="DAV:" xmlns:C="urn:ietf:params:xml:ns:caldav">
          <response>
            <href>/1/principal/</href>
            <propstat><prop>
              <current-user-principal><href>/1/principal/</href></current-user-principal>
              <C:calendar-home-set><href>/1/calendars/</href></C:calendar-home-set>
              <resourcetype><collection/></resourcetype>
            </prop><status>HTTP/1.1 200 OK</status></propstat>
          </response>
          <response>
            <href>/1/calendars/home/</href>
            <propstat><prop>
              <displayname>Дом</displayname>
              <resourcetype><collection/><C:calendar/></resourcetype>
            </prop><status>HTTP/1.1 200 OK</status></propstat>
          </response>
        </multistatus>
        """;

    /// <summary>Отвечает по очереди заданными кодами, дальше — 207.</summary>
    private sealed class ScriptedHandler(params HttpStatusCode[] failures) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status = Requests < failures.Length ? failures[Requests] : (HttpStatusCode)207;
            Requests++;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent((int)status != 207 ? "" : request.Method.Method == "REPORT"
                    ? """<multistatus xmlns="DAV:"/>""" : Multistatus, Encoding.UTF8, "application/xml"),
            });
        }
    }

    private static ICloudSource Source(HttpMessageHandler handler) =>
        new(new ICloudOptions { UserName = "user", AppPassword = "app-password" }, handler);

    private sealed class TimeoutHandler(string method, int failures = 1) : DelegatingHandler(new ScriptedHandler())
    {
        public int Attempts { get; private set; }
        public int Probes { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Options)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal("https://caldav.icloud.com/", request.RequestUri!.AbsoluteUri);
                Probes++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }
            Assert.NotNull(request.Headers.Authorization);
            if (request.Method.Method == method && ++Attempts <= failures)
            {
                Started.TrySetResult();
                throw new TaskCanceledException("HttpClient.Timeout", new TimeoutException());
            }
            return base.SendAsync(request, ct);
        }
    }

    [Theory]
    [InlineData("PROPFIND", 4)]
    [InlineData("REPORT", 2)]
    public async Task После_таймаута_чтение_продолжается_в_том_же_опросе(string method, int attempts)
    {
        var handler = new TimeoutHandler(method);
        using var source = Source(handler);
        await source.GetEventsAsync(DateTime.UtcNow, DateTime.UtcNow.AddDays(1));
        Assert.Equal(attempts, handler.Attempts);
        Assert.Equal(1, handler.Probes);
    }

    [Fact]
    public async Task Три_таймаута_завершают_опрос()
    {
        var handler = new TimeoutHandler("PROPFIND", int.MaxValue);
        using var source = Source(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetCalendarsAsync());
        Assert.Equal(3, handler.Attempts);
    }

    [Fact]
    public async Task Отмена_во_время_паузы_прерывает_повторы()
    {
        var handler = new TimeoutHandler("PROPFIND");
        using var source = Source(handler);
        using var stop = new CancellationTokenSource();
        var task = source.GetCalendarsAsync(stop.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        stop.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(stop.Token, error.CancellationToken);
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task Отказ_входа_не_повторяется()
    {
        var handler = new ScriptedHandler(HttpStatusCode.Unauthorized);
        using var source = Source(handler);
        await Assert.ThrowsAsync<SourceAuthException>(() => source.GetCalendarsAsync());
        Assert.Equal(1, handler.Requests);
    }

    private sealed class SlowFirstProbe : HttpMessageHandler
    {
        private int _calls;
        public bool Cancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Cancelled = ct.IsCancellationRequested; }
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Зависшая_проба_не_выходит_за_бюджет_паузы()
    {
        var handler = new SlowFirstProbe();
        using var client = new HttpClient(handler);
        await ICloudConnector.WarmUpAsync(client, new Uri("https://caldav.test/"),
            TimeSpan.FromSeconds(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(handler.Cancelled);
    }

    [Fact]
    public async Task Ответ_503_повторяется_и_календари_приходят()
    {
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        using var source = Source(handler);

        var calendars = await source.GetCalendarsAsync();

        Assert.Equal(["Дом"], calendars.Select(c => c.Name));
        Assert.Equal(4, handler.Requests);                  // три шага и один повтор
    }

    [Fact]
    public async Task Ошибка_запроса_не_повторяется()
    {
        var handler = new ScriptedHandler(HttpStatusCode.NotFound);
        using var source = Source(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => source.GetCalendarsAsync());
        Assert.Equal(1, handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public void Повторяются_только_сбои_сервера(HttpStatusCode status, bool transient) =>
        Assert.Equal(transient, ICloudSource.IsTransient(new HttpRequestException("сбой", null, status)));

    [Fact]
    public void Обрыв_соединения_повторяется() =>
        // «The response ended prematurely» приходит без кода ответа
        Assert.True(ICloudSource.IsTransient(new HttpRequestException("обрыв")));
}
