using WinCal.Core.Model;
using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

public class MeetingLinksTests
{
    private static readonly DateTime Start = new(2026, 12, 21, 8, 0, 0, DateTimeKind.Utc);
    private static readonly CalEvent Sample = new()
    {
        Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = "1",
        StartUtc = Start, EndUtc = Start.AddHours(1), Subject = "Совещание",
    };

    [Theory]
    [InlineData("https://trueconf.example.org/c/review", "TrueConf")]
    [InlineData("http://meet.example.org:8080/c/room", "TrueConf")]
    [InlineData("https://video.example.org/c/0123456789", "TrueConf")]
    [InlineData("https://telemost.yandex.ru/j/123456789", "Телемост")]
    [InlineData("https://space.ktalk.ru/team-room", "Контур.Толк")]
    [InlineData("https://talk.skbkontur.ru/guest/example", "Контур.Толк")]
    [InlineData("https://talk.kontur.ru/weekly", "Контур.Толк")]
    [InlineData("https://teams.vk.com/call/example", "VK Teams")]
    [InlineData("https://calls.mail.ru/example", "VK Teams")]
    [InlineData("https://vk.com/call/join/example", "VK Teams")]
    [InlineData("https://teams.microsoft.com/l/meetup-join/19%3ameeting_ABC%40thread.v2/0?context=%7B%7D", "Teams")]
    [InlineData("https://teams.live.com/meet/123456?p=123", "Teams")]
    [InlineData("https://teams.cloud.microsoft/meet/123456?p=123", "Teams")]
    [InlineData("https://company.zoom.us/j/123456?pwd=ABC&src=email", "Zoom")]
    [InlineData("https://zoom.us/my/example", "Zoom")]
    [InlineData("https://zoom.us/wc/join/12345", "Zoom")]
    [InlineData("https://meet.google.com/abc-defg-hij?authuser=1", "Google Meet")]
    [InlineData("https://meet.google.com/lookup/example", "Google Meet")]
    public void Распознаётся_служба_и_остаётся_настоящий_домен(string url, string service)
    {
        var e = Sample with { LinkSources = [url] };
        var link = Assert.Single(MeetingLinks.Resolve(e, []));
        Assert.Equal(url, link.Url);
        Assert.Equal(service, link.Service);
        Assert.Equal(new Uri(url).Host, link.Domain);
    }

    [Theory]
    [InlineData("https://zoom.us.example.org/j/123456789")]
    [InlineData("https://zoom.us/rec/share/demo")]
    [InlineData("https://zoom.us/j/example.pdf")]
    [InlineData("https://teams.microsoft.com/l/file/abcd")]
    [InlineData("https://telemost.yandex.ru/help")]
    [InlineData("https://space.ktalk.ru/recordings/report")]
    [InlineData("https://example.org/c/review")]
    [InlineData("https://documents.example.org/c/123456789")]
    [InlineData("https://documents.example.org/agenda?next=https://zoom.us/j/1234567")]
    public void Обычная_ссылка_доступна_только_как_материал(string url)
    {
        var parsed = MeetingLinks.Collect([url]);
        Assert.Null(parsed.JoinUrl);
        var link = Assert.Single(MeetingLinks.Resolve(Sample with { LinkSources = parsed }, []));
        Assert.Null(link.Service);
        Assert.Equal(url, link.Url);
    }

    [Fact]
    public void Убираются_скобки_и_повторы_при_сохранении_параметров()
    {
        const string first = "https://zoom.us/j/12345?pwd=AB%2FC&token=a=b";
        const string second = "https://docs.example.org/info(2)";
        var e = Sample with
        {
            Location = $"Зал «{first}».",
            Body = $"({first}), документация ({second}). <{second}>",
        };
        var links = MeetingLinks.Resolve(e, []);
        Assert.Equal([first, second], links.Select(l => l.Url));
    }

    [Fact]
    public void Старое_поле_адреса_поддерживается_при_отсутствии_других_данных()
    {
        const string url = "https://meet.google.com/abc-defg-hij";
        var e = Sample with { JoinUrl = url };
        Assert.Equal("Google Meet", Assert.Single(MeetingLinks.Resolve(e, [])).Service);
    }

    [Fact]
    public void Встреча_после_документа_за_границей_превью_остаётся_доступной()
    {
        const string agenda = "https://files.example.org/agenda.pdf";
        const string url = "https://zoom.us/j/87654321";
        var full = new string('я', 5000) + "\n" + url;
        var (body, links) = ExchangeSource.ReadDetails(agenda, full);
        Assert.DoesNotContain(url, body);
        Assert.Equal(url, links.JoinUrl);
        Assert.Equal([agenda, url], links);
        Assert.Null(ExchangeSource.ReadDetails(agenda, "Описание").Links.JoinUrl);
    }

    [Fact]
    public void Из_URL_места_и_описания_iCloud_извлекаются_варианты_на_весь_ряд()
    {
        const string ics = """
            BEGIN:VCALENDAR
            VERSION:2.0
            PRODID:-//Test//RU
            BEGIN:VEVENT
            UID:meeting
            DTSTART:20261221T090000Z
            DTEND:20261221T100000Z
            RRULE:FREQ=DAILY;COUNT=3
            LOCATION:https://docs.example.org/report
            URL:https://zoom.us/j/123456789
            DESCRIPTION:Также https://meet.google.com/abc-defg-hij
            END:VEVENT
            END:VCALENDAR
            """;
        var list = ICloudSource.Parse(ics, "home", Start, Start.AddDays(4), null).ToList();
        Assert.Equal(3, list.Count);
        Assert.Same(list[0].LinkSources, list[1].LinkSources);
        Assert.All(list, e =>
        {
            Assert.Equal("https://zoom.us/j/123456789", e.JoinUrl);
            Assert.Equal([null, "Zoom", "Google Meet"], MeetingLinks.Resolve(e, []).Select(l => l.Service));
        });
        var document = ics.Replace("https://zoom.us/j/123456789", "https://docs.example.org/other")
            .Replace("https://meet.google.com/abc-defg-hij", "");
        Assert.All(ICloudSource.Parse(document, "home", Start, Start.AddDays(4), null), e => Assert.Null(e.JoinUrl));
    }

    [Theory]
    [InlineData("mailto:example@example.org")]
    [InlineData("file:///C:/test")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://user:password@zoom.us/j/12345")]
    [InlineData("https://zoom.us:99999/j/123")]
    [InlineData("https://zoom.us\\other.example.org/j/12345")]
    [InlineData("https://zoom.us/j/1234\u202e5")]
    [InlineData("https://")]
    public void Небезопасные_или_неполные_адреса_пропускаются(string text)
    {
        Assert.Empty(MeetingLinks.Resolve(Sample with { Body = text }, []));
    }

    [Fact]
    public void Собственный_домен_применяется_точно_без_расширения_на_поддомены()
    {
        var e = Sample with { LinkSources = MeetingLinks.Collect([
            "https://video.example.org/meet-1", "https://sub.video.example.org/meet-1",
            "https://video.example.org.example.com/meet-1", "https://video.example.org/report.pdf",
        ]) };
        var links = MeetingLinks.Resolve(e, ["  VIDEO.example.org. "]);
        Assert.Equal(["Видеовстреча", null, null, null], links.Select(l => l.Service));
        Assert.All(MeetingLinks.Resolve(e, []), l => Assert.Null(l.Service));
        var settings = MeetingLinks.NormalizeDomains(["Example.org", "example.org", "пример.рф", " ", "EXAMPLE.org."]);
        Assert.Equal(["example.org", "xn--e1afmkfd.xn--p1ai"], settings);
        var idn = Assert.Single(MeetingLinks.Resolve(Sample with { Body = "https://пример.рф/team" }, settings));
        Assert.Equal(settings[1], idn.Domain);
        Assert.NotNull(idn.Service);
    }

    [Theory]
    [InlineData("https://video.example.org")]
    [InlineData("*.example.org")]
    [InlineData("example.org:8080")]
    [InlineData("somebody@example.com")]
    [InlineData("example.org/path")]
    [InlineData("bad domain.org")]
    [InlineData("example..org")]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("bad-.example.org")]
    public void Невалидная_настройка_запрещена(string domain)
    {
        Assert.Throws<InvalidOperationException>(() => MeetingLinks.NormalizeDomains([domain]));
    }
}
