using Microsoft.Win32;

namespace WinCal;

/// <summary>Светлая или тёмная тема Windows — приложение следует системной.</summary>
internal static class SystemTheme
{
    private const string PersonalizeKey =
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static bool IsDark
    {
        get
        {
            // AppsUseLightTheme: 0 — тёмная, 1 — светлая. Ключа может не быть.
            var value = Registry.GetValue(PersonalizeKey, "AppsUseLightTheme", 1);
            return value is int light && light == 0;
        }
    }
}
