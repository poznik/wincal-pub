namespace WinCal.Core.Model;

public static class CalendarSourceNames
{
    public static string DisplayName(this CalendarSource source) =>
        source == CalendarSource.ICloud ? "iCloud" : source.ToString();
}
