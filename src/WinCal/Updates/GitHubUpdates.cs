using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCal.Updates;

internal sealed record Release(Version Version, long Size, string Sha256)
{
    public string FileName => $"WinCal-{Version}-win-x64-Setup.exe";
    public Uri Url => new($"https://github.com/poznik/wincal-pub/releases/download/v{Version}/{FileName}");

    public bool Valid => Version is { Build: >= 0, Revision: -1 } && Size is > 0 and <= 256 * 1024 * 1024 &&
        Sha256 is { Length: 64 } && Sha256.All(Uri.IsHexDigit);

    public async Task<bool> Matches(Stream file, CancellationToken token) =>
        file.Length == Size && Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false))
            .Equals(Sha256, StringComparison.OrdinalIgnoreCase);
}

internal sealed class GitHubUpdates(HttpClient http)
{
    private static readonly Uri Latest = new("https://api.github.com/repos/poznik/wincal-pub/releases/latest");
    private sealed record Asset(string Name, long Size, string? Digest, string State);
    private sealed record Listing([property: JsonPropertyName("tag_name")] string TagName,
        bool Draft, bool Prerelease, Asset[] Assets);

    internal static Release? Parse(string json, Version running)
    {
        var page = JsonSerializer.Deserialize<Listing>(json, Bridge.Json) ?? throw new InvalidDataException();
        if (page.Draft || page.Prerelease) return null;
        if (page.TagName is not ['v', .. var tag] || !Version.TryParse(tag, out var version) ||
            version.Build < 0 || version.Revision >= 0 || tag != version.ToString())
            throw new InvalidDataException();
        if (version <= running) return null;
        var name = $"WinCal-{version}-win-x64-Setup.exe";
        var asset = page.Assets?.FirstOrDefault(a => a is { State: "uploaded" } && a.Name == name);
        if (asset?.Digest?.StartsWith("sha256:", StringComparison.Ordinal) != true) throw new InvalidDataException();
        var result = new Release(version, asset.Size, asset.Digest[7..]);
        return result.Valid ? result : throw new InvalidDataException();
    }

    public async Task<Release?> LatestAsync(Version running, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd($"WinCal/{running}");
        using var response = await http.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false), running);
    }

    // URL строится по номеру версии. Разрешаем только хранилища GitHub, без автоматических редиректов.
    private async Task<HttpResponseMessage> OpenAsync(Uri url, CancellationToken token)
    {
        for (var hop = 0; hop < 5; hop++)
        {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                url.Host is not ("github.com" or "objects.githubusercontent.com" or "release-assets.githubusercontent.com"))
                throw new InvalidDataException();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("WinCal");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } next)
                    throw new HttpRequestException();
                url = new Uri(url, next);
            }
        }
        throw new InvalidDataException();
    }

    public async Task DownloadAsync(Release release, string path, IProgress<int> progress, CancellationToken token)
    {
        var part = path + ".part";
        using var response = await OpenAsync(release.Url, token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
            throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        try
        {
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int last = -1;
                int read;
                while ((read = await input.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + read > release.Size) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
                    int percent = (int)(100 * output.Position / release.Size);
                    if (percent != last) progress.Report(last = percent);
                }
                output.Position = 0;
                if (!await release.Matches(output, token).ConfigureAwait(false)) throw new InvalidDataException();
            }
            File.Move(part, path, overwrite: true);
        }
        finally { File.Delete(part); }
    }
}
