using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using WinCal.Core.Settings;
using WinCal.Updates;
using Xunit;

namespace WinCal.Desktop.Tests;

public class UpdateTests
{
    private static readonly byte[] Sample = "WinCal"u8.ToArray();
    private static readonly string Hash = Convert.ToHexStringLower(SHA256.HashData(Sample));
    private static readonly Version Running = new(1, 5, 2);

    private static string Page(string version = "1.5.10", string? digest = null, long size = 6,
        bool draft = false, bool prerelease = false) => JsonSerializer.Serialize(new
        {
            tag_name = "v" + version, draft, prerelease,
            assets = new[] { new { name = $"WinCal-{version}-win-x64-Setup.exe", size, state = "uploaded",
                digest = digest ?? "sha256:" + Hash, browser_download_url = "https://example.com/other.exe" } }
        });

    [Fact]
    public void Только_свежий_стабильный_релиз_из_публичного_репозитория()
    {
        Assert.Null(GitHubUpdates.Parse(Page("1.5.2"), Running));
        Assert.Null(GitHubUpdates.Parse(Page("1.4.99"), Running));
        Assert.Null(GitHubUpdates.Parse(Page(draft: true), Running));
        Assert.Null(GitHubUpdates.Parse(Page(prerelease: true), Running));
        var release = GitHubUpdates.Parse(Page(), Running)!;
        Assert.Equal("https://github.com/poznik/wincal-pub/releases/download/v1.5.10/WinCal-1.5.10-win-x64-Setup.exe",
            release.Url.AbsoluteUri);
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.Parse(Page("2.0.0-beta"), Running));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.Parse(Page(digest: "sha256:abc"), Running));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.Parse(Page(size: 0), Running));
        Assert.Throws<InvalidDataException>(() => GitHubUpdates.Parse(Page(size: long.MaxValue), Running));
    }

    [Fact]
    public void При_обновлении_старые_настройки_сохраняются()
    {
        var old = JsonSerializer.Deserialize<UiSettings>("""{"zoom":1.25}""", Bridge.Json)!;
        Assert.Equal(1.25, old.Zoom);
        Assert.True(old.UpdateAuto);
        Assert.Equal(TimeSpan.FromDays(1), UpdateService.Interval(old.UpdateEvery));
        Assert.Equal(TimeSpan.FromDays(7), UpdateService.Interval("week"));
        Assert.Equal(TimeSpan.FromHours(1), UpdateService.Interval("hour"));
    }

    private sealed class Reply(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(respond(request.RequestUri!));
    }

    [Theory]
    [InlineData("https://release-assets.githubusercontent.com/file", "WinCal", true)]
    [InlineData("https://release-assets.githubusercontent.com/file", "broken", false)]
    [InlineData("https://release-assets.githubusercontent.com/file", "short", false)]
    [InlineData("http://github.com/file", "WinCal", false)]
    [InlineData("https://example.com/file", "WinCal", false)]
    public async Task Проверка_при_скачивании_и_перед_установкой(string redirect, string data, bool valid)
    {
        using var http = new HttpClient(new Reply(url => url.Host switch
        {
            "api.github.com" => new(HttpStatusCode.OK) { Content = new StringContent(Page()) },
            "github.com" => new(HttpStatusCode.Redirect) { Headers = { Location = new Uri(redirect) } },
            _ => new(HttpStatusCode.OK) { Content = new StringContent(data) }
        }));
        var github = new GitHubUpdates(http);
        var release = (await github.LatestAsync(Running, default))!;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, release.FileName);
            var download = github.DownloadAsync(release, path, new Progress<int>(), default);
            if (valid)
            {
                await download;
                Assert.Equal(Sample, File.ReadAllBytes(path));
                File.WriteAllText(path, "broken");
                await using var changed = File.OpenRead(path);
                Assert.False(await release.Matches(changed, default));
            }
            else
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => download);
                Assert.False(File.Exists(path));
            }
            Assert.False(File.Exists(path + ".part"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void Сбой_установки_или_запуска_возвращает_старые_файлы(bool setup, bool starts)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string app = dir.CreateSubdirectory("app").FullName, backup = Path.Combine(dir.FullName, "previous");
            string exe = Path.Combine(app, "WinCal.exe"), web = Path.Combine(app, "wwwroot", "app.js");
            Directory.CreateDirectory(Path.GetDirectoryName(web)!);
            File.WriteAllText(exe, "old");
            File.WriteAllText(web, "old");
            var license = Path.Combine(app, "LICENSE");
            var icon = Path.Combine(app, "app.ico");
            var extra = Path.Combine(app, "wwwroot", "new.js");
            File.WriteAllText(license, "old");
            Directory.CreateDirectory(Path.Combine(backup, "wwwroot"));
            File.WriteAllText(Path.Combine(backup, "wwwroot", "stale.js"), "stale");
            File.WriteAllText(Path.Combine(backup, "app.ico"), "stale");
            File.WriteAllText(Path.Combine(app, "settings.json"), "local");
            UpdateInstaller.CopyApplication(app, backup);
            Assert.False(File.Exists(Path.Combine(backup, "settings.json")));
            Assert.False(File.Exists(Path.Combine(backup, "wwwroot", "stale.js")));
            Assert.False(File.Exists(Path.Combine(backup, "app.ico")));
            bool updated = UpdateInstaller.InstallOrRestore(app, backup, () =>
            {
                File.WriteAllText(exe, "new");
                File.WriteAllText(web, "new");
                File.WriteAllText(license, "new");
                File.WriteAllText(extra, "new");
                File.WriteAllText(icon, "new");
                return setup;
            }, _ => starts);
            Assert.Equal(setup && starts, updated);
            Assert.Equal(updated ? "new" : "old", File.ReadAllText(exe));
            Assert.Equal(updated ? "new" : "old", File.ReadAllText(web));
            Assert.Equal("local", File.ReadAllText(Path.Combine(app, "settings.json")));
            Assert.Equal(updated ? "new" : "old", File.ReadAllText(license));
            Assert.Equal(updated, File.Exists(icon));
            Assert.Equal(updated, File.Exists(extra));
        }
        finally { dir.Delete(true); }
    }
}
