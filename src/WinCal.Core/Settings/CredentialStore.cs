using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

using WinCal.Core.Diagnostics;
using WinCal.Core.Sources;

namespace WinCal.Core.Settings;

public sealed record Accounts(ExchangeOptions? Exchange, ICloudOptions? ICloud)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Configured => Exchange != null || ICloud != null;
}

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

    public static Accounts? Load() => Load(Path_);

    internal static Accounts? Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;

            var plain = ProtectedData.Unprotect(
                File.ReadAllBytes(path), optionalEntropy: null, DataProtectionScope.CurrentUser);
            // Лишние поля старых версий пропускаются. Чтение не изменяет профиль.
            try { return JsonSerializer.Deserialize<Accounts>(plain, Json); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException e)
        {
            // Файл от другого пользователя или повреждён — не повод падать
            Log.Error("Не удалось расшифровать сохранённые доступы", e);
            return null;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            Log.Error("Не удалось прочитать сохранённые доступы", e);
            return null;
        }
    }

    public static void Save(Accounts accounts)
    {
        Save(accounts, Path_);
        Log.Info("Доступы сохранены");
    }

    internal static void Save(Accounts accounts, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);

        var plain = JsonSerializer.SerializeToUtf8Bytes(accounts, Json);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        File.WriteAllBytes(path + ".tmp", encrypted);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
