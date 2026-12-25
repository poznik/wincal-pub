using System.IO;
using System.Net.Http;
using System.Windows.Threading;
using Windows.Networking.Connectivity;
using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;

namespace WinCal.Updates;

internal sealed record UpdateStatus(string Running, string State, string? Version = null,
    int Percent = 0, string? Checked = null);

internal sealed class UpdateService : IDisposable
{
    internal static readonly Version Running = new(typeof(App).Assembly.GetName().Version!.ToString(3));
    private static readonly string CheckedFile = Path.Combine(UpdateInstaller.Folder, "checked");
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 512 * 1024 };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Func<UiSettings> _settings;
    private readonly Action<UpdateStatus> _show;
    private readonly Action _exit;
    private DateTime _checked, _retry;
    private Release? _offer;
    private CancellationTokenSource? _active;
    private bool _disposed;
    public UpdateStatus Status { get; private set; } = new(Running.ToString(), "disabled");

    public UpdateService(Func<UiSettings> settings, Action<UpdateStatus> show, Action exit)
    {
        (_settings, _show, _exit) = (settings, show, exit);
        if (!UpdateInstaller.Installed) return;
        if (File.Exists(CheckedFile)) _checked = File.GetLastWriteTimeUtc(CheckedFile);
        Set(_checked == default ? "idle" : "current");
        _timer.Tick += (_, _) => _ = RunAsync(manual: false);
        _timer.Start();
    }

    internal static TimeSpan Interval(string every) => every switch
    {
        "hour" => TimeSpan.FromHours(1),
        "week" => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(1)
    };

    private static bool Unmetered()
    {
        try
        {
            return NetworkInformation.GetInternetConnectionProfile()?.GetConnectionCost() is
                { NetworkCostType: NetworkCostType.Unrestricted, Roaming: false, OverDataLimit: false, ApproachingDataLimit: false };
        }
        catch { return false; }
    }

    private void Set(string state, int percent = 0)
    {
        if (_disposed) return;
        Status = new(Running.ToString(), state, _offer?.Version.ToString(), percent,
            _checked == default ? null : _checked.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        _show(Status);
    }

    public async Task RunAsync(bool manual, bool install = false)
    {
        if (_disposed || _active != null || Status.State is "disabled" or "installing") return;
        if (install && _offer == null) return;
        var now = DateTime.UtcNow;
        bool due = now < _checked || now - _checked >= Interval(_settings().UpdateEvery);
        if (!manual && (now < _retry || (!due && _retry == default &&
            !(Status.State == "offer" && _settings().UpdateAuto && Unmetered()))))
            return;

        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        _active = cancel;
        var token = cancel.Token;
        try
        {
            UpdateInstaller.CleanUp();
            var github = new GitHubUpdates(_http);
            if (!install && (manual || due || _retry != default))
            {
                Set("checking");
                _offer = await github.LatestAsync(Running, token);
                token.ThrowIfCancellationRequested();
                _checked = DateTime.UtcNow;
                _retry = default;
                Directory.CreateDirectory(UpdateInstaller.Folder);
                if (_offer == null)
                {
                    File.WriteAllText(CheckedFile, Running.ToString());
                    Set("current");
                    return;
                }
                File.Delete(CheckedFile);
            }
            if (_offer is not { } release) return;
            var path = Path.Combine(UpdateInstaller.Folder, release.FileName);
            var ready = false;
            if (File.Exists(path))
            {
                await using var saved = File.OpenRead(path);
                ready = await release.Matches(saved, token);
            }
            if (!ready)
            {
                if (!install && (!_settings().UpdateAuto || !Unmetered()))
                {
                    Set("offer");
                    return;
                }
                Set("downloading");
                var progress = new Progress<int>(p =>
                {
                    if (_active == cancel && Status.State == "downloading") Set("downloading", p);
                });
                await github.DownloadAsync(release, path, progress, token);
            }
            token.ThrowIfCancellationRequested();
            if (!install) { Set("ready"); return; }
            Set("installing");
            await UpdateInstaller.PrepareAsync(release);
            _exit();
        }
        catch (Exception ex)
        {
            if (_disposed) return;
            _retry = DateTime.UtcNow.AddMinutes(30);
            Log.Warn($"Не удалось обновить WinCal ({Status.State}, {ex.GetType().Name})");
            Set(Status.State == "checking" ? "offline" : "failed");
        }
        finally { _active = null; }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _active?.Cancel();
        _http.Dispose();
    }
}
