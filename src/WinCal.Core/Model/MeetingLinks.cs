using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;

namespace WinCal.Core.Model;

/// <summary>Service отсутствует у обычной веб-ссылки, например у документа.</summary>
public sealed record MeetingLink(string Url, string Domain, string? Service);

public static partial class MeetingLinks
{
    // В снимке остаются только адреса. Результат разбора одного VEVENT разделяют
    // его вхождения, при смене настроек повторно искать ссылки в тексте не нужно.
    internal sealed class Sources(IReadOnlyList<MeetingLink> links) : IReadOnlyList<string>
    {
        internal static readonly Sources Empty = new([]);
        internal IReadOnlyList<MeetingLink> Links => links;
        internal string? JoinUrl { get; } = links.FirstOrDefault(l => l.Service != null)?.Url;
        public int Count => links.Count;
        public string this[int index] => links[index].Url;
        public IEnumerator<string> GetEnumerator() => links.Select(l => l.Url).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>Разрешён только точный домен, без подстановок, порта, пути или схемы.</summary>
    public static string[] NormalizeDomains(IEnumerable<string> domains)
    {
        var normalized = new List<string>();
        var idn = new IdnMapping { UseStd3AsciiRules = true };
        foreach (var item in domains)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var value = item.Trim();
            if (value.EndsWith('.')) value = value[..^1];
            string host;
            try { host = idn.GetAscii(value).ToLowerInvariant(); }
            catch (ArgumentException) { throw InvalidDomain(); }
            if (host.Length > 253 || !host.Contains('.') || host.EndsWith('.') ||
                Uri.CheckHostName(host) != UriHostNameType.Dns) throw InvalidDomain();
            if (!normalized.Contains(host)) normalized.Add(host);
        }
        return [.. normalized];

        static InvalidOperationException InvalidDomain() =>
            new("Укажи доменное имя без https://, порта, пути и звёздочек. Например, video.example.org");
    }

    public static IReadOnlyList<MeetingLink> Resolve(CalEvent e, IReadOnlyList<string> customDomains)
    {
        var sources = e.LinkSources as Sources ?? (e.LinkSources.Count > 0
            ? Collect(e.LinkSources) : Collect([e.Location, e.JoinUrl, e.Body]));
        if (customDomains.Count == 0 || !sources.Links.Any(l => l.Service is null)) return sources.Links;

        var hosts = NormalizeDomains(customDomains);
        return sources.Links.Select(l => l.Service is null && hosts.Contains(l.Domain) &&
            !IsMaterial(new Uri(l.Url).AbsolutePath) ? l with { Service = "Видеовстреча" } : l).ToArray();
    }

    // Внешние адреса никогда не запрашиваем. Не захватываем кавычки, угловые
    // скобки и границы слов, не делим токены в запросе по знакам = и &.
    [GeneratedRegex("""\bhttps?://[^\s<>"'«»“”„‘’]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    internal static Sources Collect(IEnumerable<string?> fields)
    {
        List<MeetingLink>? links = null;
        HashSet<string>? seen = null;
        foreach (var text in fields)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (var match in UrlPattern().EnumerateMatches(text))
            {
                var value = TrimPunctuation(text.AsSpan(match.Index, match.Length));
                if (value.Length > 16_384 || !TryParse(value.ToString(), out var uri)) continue;
                if (!(seen ??= new(StringComparer.Ordinal)).Add(uri.AbsoluteUri)) continue;
                var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
                (links ??= []).Add(new MeetingLink(uri.AbsoluteUri, host, Recognize(host, uri.AbsolutePath)));
            }
        }
        return links is null ? Sources.Empty : new Sources(links);
    }

    private static bool TryParse(string value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (value.Contains('\\') || value.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E'
            or >= '\u2066' and <= '\u2069')) return false;
        if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme is not ("http" or "https") ||
            !uri.IsWellFormedOriginalString() || uri.UserInfo.Length != 0 || uri.HostNameType is not
                (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)) return false;
        // Uri разбирает международное имя лениво. Не даём одному плохому имени
        // сорвать весь опрос или показать в кнопке домен, отличный от адреса.
        try
        {
            if (uri.HostNameType == UriHostNameType.Dns && uri.Host != uri.IdnHost)
                uri = new UriBuilder(uri) { Host = uri.IdnHost }.Uri;
            return true;
        }
        catch (UriFormatException) { return false; }
    }

    private static ReadOnlySpan<char> TrimPunctuation(ReadOnlySpan<char> value)
    {
        var round = value.Count(')') - value.Count('(');
        var square = value.Count(']') - value.Count('[');
        while (!value.IsEmpty && (value[^1] is '.' or ',' or ';' or ':' or '!' or '?' or '…' ||
                                 value[^1] == ')' && round-- > 0 || value[^1] == ']' && square-- > 0))
            value = value[..^1];
        return value;
    }

    private static bool IsMaterial(string path)
    {
        var first = path.TrimStart('/').Split('/', 2)[0].ToLowerInvariant();
        return first is "docs" or "doc" or "files" or "file" or "documents" or "record" or "records"
            or "recordings" or "recording" or "rec" or "settings" or "help" or "download" or "support"
            || Path.GetExtension(path).ToLowerInvariant() is ".doc" or ".docx" or ".xls" or ".xlsx" or ".pdf"
                or ".ppt" or ".pptx" or ".zip" or ".mp4" or ".txt" or ".png" or ".jpg";
    }

    private static string? Recognize(string host, string path)
    {
        if (path.Length <= 1 || IsMaterial(path)) return null;
        bool Under(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        var parts = path.Trim('/').Split('/');
        if (parts.Any(string.IsNullOrWhiteSpace)) return null;
        var section = parts[0].ToLowerInvariant();
        var last = parts[^1];
        var numeric = last.All(char.IsAsciiDigit);

        if (host is "telemost.yandex.ru" or "telemost.yandex.com" or "telemost.ya.ru" &&
            parts.Length == 2 && section == "j") return "Телемост";

        if ((Under("ktalk.ru") || Under("talk.kontur.ru") || Under("talk.skbkontur.ru")) &&
            (parts.Length == 1 || parts.Length == 2 && section == "guest") &&
            last.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return "Контур.Толк";

        if (host is "teams.microsoft.com" or "teams.live.com" or "teams.cloud.microsoft" or "teams.microsoft.us" &&
            (parts.Length >= 3 && section == "l" && parts[1] == "meetup-join" ||
             parts.Length == 2 && section is "meet" or "join")) return "Teams";

        if ((Under("zoom.us") || Under("zoom.com") || Under("zoomgov.com")) &&
            (parts.Length == 2 && (section is "j" or "w" or "s" && numeric || section == "my") ||
             parts.Length == 3 && section == "wc" && parts[1] == "join" && numeric)) return "Zoom";

        if (host == "meet.google.com" &&
            (parts.Length == 1 && MeetCode().IsMatch(last) || parts.Length == 2 && section == "lookup"))
            return "Google Meet";

        if (host is "teams.vk.com" or "teams.vk.ru" or "myteam.mail.ru" or "teams.mail.ru"
                or "vk.com" or "vk.ru" or "calls.mail.ru" or "calls.vk.com" or "calls.vk.ru" &&
            (parts.Length >= 2 && section is "call" or "calls" ||
             host.StartsWith("calls.", StringComparison.Ordinal) && parts.Length == 1))
            return "VK Teams";

        // TrueConf Server бывает установлен на домене самой организации.
        // Один путь /c/ID без признаков видеосвязи в имени сервера неубедителен.
        if (parts.Length == 2 && section == "c" &&
            (Under("trueconf.ru") || Under("trueconf.com") ||
             host.Split('.')[0] is "trueconf" or "vks" or "meet" or "vc" or "video" or "videoconf"))
            return "TrueConf";

        return null;
    }

    [GeneratedRegex("^[a-z]{3}-[a-z]{4}-[a-z]{3}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MeetCode();
}
