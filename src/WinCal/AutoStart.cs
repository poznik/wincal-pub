using Microsoft.Win32;

using WinCal.Core.Diagnostics;

namespace WinCal;

/// <summary>
/// Запуск вместе с Windows. Календарь должен висеть постоянно — иначе не будет
/// уведомлений о встречах, ради которых он и нужен.
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "WinCal";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is not null;
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return;
            }

            var exe = Environment.ProcessPath;
            if (exe is null) return;
            key.SetValue(ValueName, $"\"{exe}\"");
        }
        catch (Exception e)
        {
            Log.Error("Не удалось настроить автозапуск", e);
        }
    }
}
