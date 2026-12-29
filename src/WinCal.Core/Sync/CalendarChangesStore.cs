using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using WinCal.Core.Settings;

namespace WinCal.Core.Sync;

internal sealed record ChangeFile(int Version, DateTime SessionUtc, DateTime? BaselineUtc,
    ChangeBase[] Calendars, ChangeCard[] Cards);

/// <summary>На диске и во временном файле бывают только данные DPAPI текущего пользователя.</summary>
internal sealed class CalendarChangesStore
{
    internal const int Version = 1;
    internal const int MaxBytes = 8 * 1024 * 1024;
    internal const int MaxEvents = 8192;
    internal const int MaxCards = 300;
    internal const int MaxCalendars = 256;
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    // Позднее завершение старого сеанса не должно перезаписать кэш новой учётной записи.
    private static readonly Dictionary<string, CalendarChangesStore> Owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _path;
    private readonly byte[] _entropy;
    private readonly object _gate = new();
    private ChangeFile? _pending;
    private Task _worker = Task.CompletedTask;
    private bool _running;
    internal volatile bool StorageWarning;

    internal CalendarChangesStore(Accounts accounts, string? path)
    {
        _path = Path.GetFullPath(path ?? Path.Combine(SettingsStore.Directory, "changes.dat"));
        var exchange = accounts.Exchange;
        var cloud = accounts.ICloud;
        _entropy = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            "WinCal.Changes.v1",
            exchange?.Server.Trim().ToLowerInvariant(), exchange?.UserName.Trim().ToLowerInvariant(),
            exchange?.Email.Trim().ToLowerInvariant(),
            cloud?.RootUrl.Trim().TrimEnd('/'), cloud?.UserName.Trim().ToLowerInvariant(),
        }));
        lock (Owners) Owners[_path] = this;
    }

    internal ChangeFile? Load(DateTime now)
    {
        try
        {
            if (!File.Exists(_path)) return null;
            using var stream = File.OpenRead(_path);
            if (stream.Length is <= 0 or > MaxBytes) return null;
            var cipher = new byte[stream.Length];
            stream.ReadExactly(cipher);
            var plain = ProtectedData.Unprotect(cipher, _entropy, DataProtectionScope.CurrentUser);
            try
            {
                if (plain.Length > MaxBytes) return null;
                var file = JsonSerializer.Deserialize<ChangeFile>(plain, Json);
                if (file is not { Version: Version, Calendars.Length: <= MaxCalendars, Cards.Length: <= MaxCards }
                    || file.SessionUtc < now - Retention || file.SessionUtc > now
                    || file.Calendars.Sum(c => c.Items.Length + c.Ambiguous.Length) > MaxEvents)
                    return null;
                return file;
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (Exception)
        {
            // Локальная история необязательна. При смене учётки, повреждении или
            // недоступном профиле начинаем с пустой базы, без деталей в журнале.
            return null;
        }
    }

    // Снимки неизменяемы. Если два источника ответили подряд, достаточно записать последний.
    internal void Save(ChangeFile file)
    {
        lock (_gate)
        {
            _pending = file;
            if (_running) return;
            _running = true;
            _worker = Task.Run(WritePending);
        }
    }

    private void WritePending()
    {
        while (true)
        {
            ChangeFile file;
            lock (_gate)
            {
                if (_pending is null)
                {
                    _running = false;
                    return;
                }
                file = _pending;
                _pending = null;
            }
            var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var plain = JsonSerializer.SerializeToUtf8Bytes(file, Json);
                byte[] cipher;
                var oversized = plain.Length > MaxBytes - 4096;
                try
                {
                    // При необычно больших полях безопаснее заново набрать всю базу,
                    // чем оставить неполную и сообщить о сотнях мнимых добавлений.
                    if (oversized)
                    {
                        CryptographicOperations.ZeroMemory(plain);
                        plain = JsonSerializer.SerializeToUtf8Bytes(new ChangeFile(Version, file.SessionUtc, null, [], []), Json);
                    }
                    cipher = ProtectedData.Protect(plain, _entropy, DataProtectionScope.CurrentUser);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                if (cipher.Length > MaxBytes) throw new InvalidDataException();
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.WriteAllBytes(temp, cipher);
                lock (Owners)
                    if (Owners.GetValueOrDefault(_path) == this)
                    {
                        File.Move(temp, _path, overwrite: true);
                        StorageWarning = oversized;
                    }
            }
            catch (Exception) { StorageWarning = true; }
            finally
            {
                try { File.Delete(temp); }
                catch (Exception) { /* на диске мог остаться только шифротекст */ }
            }
        }
    }

    internal Task FlushAsync()
    {
        lock (_gate) return _worker;
    }

    internal async ValueTask CloseAsync()
    {
        await FlushAsync().ConfigureAwait(false);
        lock (Owners)
            if (Owners.GetValueOrDefault(_path) == this) Owners.Remove(_path);
    }
}
