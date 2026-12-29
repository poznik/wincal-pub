using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Screen = System.Windows.Forms.Screen;

namespace WinCal;

/// <summary>Имена DISPLAY1 и DISPLAY2 могут поменяться местами. Идентификатор
/// сохраняем по пути устройства. Дублированный рабочий стол нельзя считать
/// одним конкретным экраном для показа личных уведомлений.</summary>
internal static class NotificationScreens
{
    internal sealed record Choice(string Id, string Name);
    internal sealed record Monitor(string Device, string Path, string Name, uint Connector);

    internal static Choice? Describe(string device, int width, int height, bool primary, Monitor[] monitors)
    {
        var matches = monitors.Where(m => m.Device.Equals(device, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1 || string.IsNullOrWhiteSpace(matches[0].Path)) return null;
        var monitor = matches[0];
        var id = "screen:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(monitor.Path.ToUpperInvariant())));
        var number = new string(device.Where(char.IsDigit).ToArray());
        var label = monitor.Connector is 6 or 11 or 13 or 0x80000000 ? "Встроенный экран" :
            string.IsNullOrWhiteSpace(monitor.Name) ? "Монитор" : monitor.Name;
        return new(id, $"{number} · {label} · {width} × {height}" + (primary ? " · основной" : ""));
    }

    private static IEnumerable<(Screen Screen, Choice Choice)> Connected()
    {
        var monitors = ActivePaths();
        foreach (var s in Screen.AllScreens)
            if (Describe(s.DeviceName, s.Bounds.Width, s.Bounds.Height, s.Primary, monitors) is { } choice)
                yield return (s, choice);
    }

    public static Choice[] List() => Connected().Select(p => p.Choice).OrderBy(c => c.Name).ToArray();

    public static Screen? Resolve(string? choice) =>
        choice?.StartsWith("screen:", StringComparison.Ordinal) == true
            ? Connected().FirstOrDefault(p => p.Choice.Id == choice).Screen
            : NotificationWindow.ActiveScreen(choice == "pointer");

    // CCD отдаёт соответствие источника GDI физическому выходу адаптера.
    // Если дисплеи только что переключились, запрашиваем размер ещё раз.
    private static Monitor[] ActivePaths()
    {
        const uint active = 2;
        for (var i = 0; i < 3; i++)
        {
            if (GetDisplayConfigBufferSizes(active, out var count, out var modes) != 0 ||
                count == 0 || count > 1024 || modes > 4096) break;
            var paths = new DisplayPath[count];
            var result = QueryDisplayConfig(active, ref count, paths, ref modes, new Mode[modes], IntPtr.Zero);
            if (result == 122) continue;
            if (result != 0) break;
            var found = new List<Monitor>();
            foreach (var p in paths.Take((int)count))
            {
                var source = new SourceName { Header = new(1, Marshal.SizeOf<SourceName>(), p.Source) };
                var target = new TargetName { Header = new(2, Marshal.SizeOf<TargetName>(), p.Target) };
                if (GetSource(ref source) != 0) return [];
                if (GetTarget(ref target) != 0)
                    found.Add(new(source.Device, "", "", 0));
                else found.Add(new(source.Device, target.DevicePath, target.Friendly, target.Technology));
            }
            return [.. found];
        }
        return [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Endpoint { public uint Low, High, Id; }
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct DisplayPath
    {
        [FieldOffset(0)] public Endpoint Source;
        [FieldOffset(20)] public Endpoint Target;
    }
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Mode { }
    [StructLayout(LayoutKind.Sequential)]
    private struct Header(int type, int size, Endpoint endpoint)
    {
        public int Type = type, Size = size;
        public Endpoint Endpoint = endpoint;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public Header Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Instance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint count, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint count,
        [Out] DisplayPath[] paths, ref uint modes, [Out] Mode[] modeInfo, IntPtr topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetSource(ref SourceName source);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
    private static extern int GetTarget(ref TargetName target);
}

public partial class MainWindow
{
    private void SendNotificationScreens()
    {
        if (_webReady && !_privacy.Active) Post("notificationScreens", new { screens = NotificationScreens.List() });
    }

    private void ScreensChanged(object? sender, EventArgs args) =>
        Dispatcher.BeginInvoke(() =>
        {
            if (_settings.NotificationMonitor?.StartsWith("screen:", StringComparison.Ordinal) == true)
                _cards.CloseAll();
            SendNotificationScreens();
        });
}
