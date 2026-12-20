using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using WinCal.Core.Diagnostics;
using WinCal.Core.Sources;

namespace WinCal.Core.Settings;

/// <summary>Доступы к обоим календарям.</summary>
public sealed record Accounts(ExchangeOptions? Exchange, ICloudOptions? ICloud);

/// <summary>
/// Пароли на диске. Шифруются DPAPI с привязкой к учётной записи Windows:
/// файл не расшифруется ни под другим пользователем, ни на другой машине.
/// В журнал и в интерфейс пароли не попадают никогда.
/// </summary>
public static class CredentialStore
{
    private static string Path_ => System.IO.Path.Combine(SettingsStore.Directory, "credentials.dat");

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static bool Exists => File.Exists(Path_);

    public static Accounts? Load()
    {
        try
        {
            if (!File.Exists(Path_)) return null;

            var plain = ProtectedData.Unprotect(
                File.ReadAllBytes(Path_), optionalEntropy: null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Accounts>(Encoding.UTF8.GetString(plain), Json);
        }
        catch (CryptographicException e)
        {
            // Файл от другого пользователя или повреждён — не повод падать
            Log.Error("Не удалось расшифровать сохранённые доступы", e);
            return null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Log.Error("Не удалось прочитать сохранённые доступы", e);
            return null;
        }
    }

    public static void Save(Accounts accounts)
    {
        Directory.CreateDirectory(SettingsStore.Directory);

        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(accounts, Json));
        var encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(Path_, encrypted);

        Log.Info("Доступы сохранены");
    }
}
