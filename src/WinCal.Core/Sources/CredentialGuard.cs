using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal.Core.Sources;

/// <summary>
/// Один отказ останавливает все запросы с теми же данными, включая проверку в настройках.
/// В очереди после отказа могут стоять и запись, и фоновое чтение.
/// </summary>
internal sealed class CredentialGuard
{
    private static readonly ConcurrentDictionary<string, CredentialGuard> Guards = new();
    private static readonly object FileLock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeProvider _clock;
    private readonly string? _file;
    private readonly string? _id;
    private long? _failed;
    private static TimeSpan Pause => SyncService.AuthFailureInterval;

    // Вход могли отклонить при записи или проверке пароля в настройках.
    // Не ждём фонового запроса, чтобы показать начавшуюся паузу.
    internal event Action<TimeSpan>? Paused;

    private CredentialGuard(TimeProvider clock, string? file = null, string? id = null)
        => (_clock, _file, _id) = (clock, file, id);

    public static CredentialGuard For(ExchangeOptions options) =>
        Shared("Exchange", options.Server, options.UserName, options.Password);

    public static CredentialGuard For(ICloudOptions options) =>
        Shared("iCloud", options.RootUrl, options.UserName, options.AppPassword);

    private static CredentialGuard Shared(string source, string server, string user, string secret)
    {
        var id = Fingerprint(source, server, user, secret);
        return Guards.GetOrAdd(id, key => new CredentialGuard(TimeProvider.System,
            Path.Combine(SettingsStore.Directory, "auth-pause.dat"), key));
    }

    internal static string Fingerprint(string source, string server, string user, string secret)
    {
        var host = server.TrimEnd('/');
        if (Uri.TryCreate(host.Contains("://") ? host : $"https://{host}", UriKind.Absolute, out var address))
            host = $"{address.IdnHost.TrimEnd('.')}:{address.Port}";
        var data = JsonSerializer.SerializeToUtf8Bytes(new[] { source, host.ToUpperInvariant(),
            user.Trim().ToUpperInvariant(), secret });
        try { return Convert.ToHexString(SHA256.HashData(data)); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal static CredentialGuard Isolated(TimeProvider? clock = null, string? file = null, string? id = null)
        => new(clock ?? TimeProvider.System, file, id);

    private bool _restored;

    public async Task<T> RunAsync<T>(Func<Task<T>> request, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_restored)
            {
                _restored = true;
                var remaining = RecordedPause(save: false);
                if (remaining > TimeSpan.Zero)
                    _failed = _clock.GetTimestamp() - (long)((Pause - remaining).TotalSeconds * _clock.TimestampFrequency);
            }
            if (_failed is long t)
            {
                var left = Pause - _clock.GetElapsedTime(t);
                if (left > TimeSpan.Zero)
                    throw new SourceAuthException("После отказа входа действует пауза 30 минут. Проверь пароль.")
                        { RetryAfter = left };
                _failed = null;
            }
            try { return await request().ConfigureAwait(false); }
            catch (SourceAuthException refusal)
            {
                _failed = _clock.GetTimestamp();
                RecordedPause(save: true);
                var left = Pause - _clock.GetElapsedTime(_failed.Value);
                refusal.RetryAfter = left > TimeSpan.Zero ? left : TimeSpan.Zero;
                try { Paused?.Invoke(refusal.RetryAfter.Value); }
                catch (Exception e) { Log.Error("Не удалось сообщить о паузе входа", e); }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public Task RunAsync(Func<Task> request, CancellationToken ct = default) =>
        RunAsync(async () => { await request().ConfigureAwait(false); return true; }, ct);

    public Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken ct = default) =>
        RunAsync(async () =>
        {
            var response = await client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
            response.Dispose();
            throw new SourceAuthException("iCloud не принял пароль приложения");
        }, ct);

    // Между запусками сохраняются только защищённые DPAPI отпечатки и сроки отказов.
    // Монотонные часы внутри процесса независимы от смены времени в Windows.
    private TimeSpan RecordedPause(bool save)
    {
        if (_file is null || _id is null) return TimeSpan.Zero;
        lock (FileLock)
        {
            var now = _clock.GetUtcNow();
            var records = new Dictionary<string, DateTimeOffset>();
            try
            {
                if (File.Exists(_file))
                {
                    var bytes = ProtectedData.Unprotect(File.ReadAllBytes(_file), null, DataProtectionScope.CurrentUser);
                    records = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(bytes) ?? [];
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                Log.Warn("Не удалось прочитать время последнего отказа входа");
            }
            if (!save)
            {
                var left = records.GetValueOrDefault(_id) - now;
                return left > Pause ? Pause : left;
            }
            try
            {
                records = records.Where(pair => pair.Value > now).ToDictionary();
                records[_id] = now + Pause;
                var cipher = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(records), null, DataProtectionScope.CurrentUser);
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                File.WriteAllBytes(_file + ".tmp", cipher);
                File.Move(_file + ".tmp", _file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                Log.Warn("Не удалось сохранить паузу после отказа входа. Она действует до завершения процесса.");
            }
            return TimeSpan.Zero;
        }
    }
}
