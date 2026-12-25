using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using System.Windows.Threading;
using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;
using Size = System.Drawing.Size;

namespace WinCal;

// Размер и отступы от рабочей области храним в логических единицах WPF.
// HWND и Screen.WorkingArea используют физические пиксели, в том числе слева от основного экрана.
internal sealed record WindowBounds(string Device, double X, double Y, double Width, double Height, bool Maximized)
{
    public static WindowBounds Capture(string device, Rectangle area, double scale, Rectangle rect) =>
        new(device, (rect.Left - area.Left) / scale, (rect.Top - area.Top) / scale,
            rect.Width / scale, rect.Height / scale, false);

    public static Size Minimum(Rectangle area, double scale) =>
        new(Math.Min((int)(1100 * scale), area.Width * 9 / 10),
            Math.Min((int)(600 * scale), area.Height * 9 / 10));

    public static Rectangle Fit(string device, Rectangle area, double scale, WindowBounds? saved)
    {
        int width = (int)Math.Round(1440 * scale), height = (int)Math.Round(1250 * scale);
        if (saved is { Width: > 0, Height: > 0 } && saved.Device == device &&
            double.IsFinite(saved.X) && double.IsFinite(saved.Y) &&
            double.IsFinite(saved.Width) && double.IsFinite(saved.Height))
        {
            var minimum = Minimum(area, scale);
            width = (int)Math.Clamp(Math.Round(saved.Width * scale), minimum.Width, area.Width);
            height = (int)Math.Clamp(Math.Round(saved.Height * scale), minimum.Height, area.Height);
            return new(area.Left + (int)Math.Clamp(Math.Round(saved.X * scale), 0, area.Width - width),
                area.Top + (int)Math.Clamp(Math.Round(saved.Y * scale), 0, area.Height - height), width, height);
        }

        // На привычном вертикальном экране оставляем 1440 × 1250 целиком.
        if (width > area.Width || height > area.Height)
        {
            width = Math.Min(width, area.Width * 9 / 10);
            height = Math.Min(height, area.Height * 9 / 10);
        }
        return new(area.Left + (area.Width - width) / 2, area.Top + (area.Height - height) / 2, width, height);
    }
}

internal sealed class WindowPlacement
{
    private readonly Window _window;
    private readonly IntPtr _handle;
    private readonly string _file;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private WindowBounds? _last;
    private bool _adjust;

    // Отдельно от настроек WebView: их полная перезапись не должна терять положение окна.
    public static void Attach(Window window, string? file = null) =>
        _ = new WindowPlacement(window, file ?? Path.Combine(SettingsStore.Directory, "window.json"));

    private WindowPlacement(Window window, string file)
    {
        _window = window;
        _file = file;
        _handle = new WindowInteropHelper(window).EnsureHandle();
        // CenterScreen уже выбрал экран. При Show WPF иначе повторно центрирует HWND.
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        var saved = Load(file);
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == saved?.Device)
            ?? Screen.FromHandle(_handle);
        var area = screen.WorkingArea;
        // Сначала переведём ещё невидимое окно на нужный монитор, чтобы Windows дала его DPI.
        if (Screen.FromHandle(_handle).DeviceName != screen.DeviceName)
            Move(new Rectangle(area.Left, area.Top, 1, 1));
        var scale = Scale;
        SetMinimum(area, scale);
        var rect = WindowBounds.Fit(screen.DeviceName, area, scale, saved);
        Move(rect);
        _last = WindowBounds.Capture(screen.DeviceName, area, scale, rect);
        if (saved?.Maximized == true && saved.Device == screen.DeviceName)
            window.WindowState = WindowState.Maximized;

        _timer.Tick += (_, _) => Save();
        window.LocationChanged += (_, _) => Schedule();
        window.SizeChanged += (_, _) => Schedule();
        window.DpiChanged += (_, _) => Schedule(adjust: true);
        window.StateChanged += (_, _) => Schedule(adjust: true);
        window.IsVisibleChanged += (_, _) => Schedule(adjust: window.IsVisible);
        window.Closing += (_, _) => Save();
        window.Closed += (_, _) => _timer.Stop();
        HwndSource.FromHwnd(_handle)?.AddHook(DisplayChanged);
    }

    private double Scale => GetDpiForWindow(_handle) / 96d;

    private IntPtr DisplayChanged(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int displayChange = 0x7e, settingChange = 0x1a, setWorkArea = 0x2f;
        if (message == displayChange || (message == settingChange && wParam == setWorkArea))
            Schedule(adjust: true);
        return IntPtr.Zero;
    }

    private void Schedule(bool adjust = false)
    {
        _adjust |= adjust;
        _timer.Stop();
        _timer.Start();
    }

    private void SetMinimum(Rectangle area, double scale)
    {
        var min = WindowBounds.Minimum(area, scale);
        _window.MinWidth = min.Width / scale;
        _window.MinHeight = min.Height / scale;
    }

    private void Save()
    {
        _timer.Stop();
        if (_window.WindowState == WindowState.Minimized || !GetWindowRect(_handle, out var r)) return;
        var screen = Screen.FromHandle(_handle);
        var area = screen.WorkingArea;
        var scale = Scale;
        if (scale <= 0 || area.IsEmpty) return;
        SetMinimum(area, scale);
        if (_window.WindowState == WindowState.Normal)
        {
            var rect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
            if (rect.Width <= 0 || rect.Height <= 0) return;
            var current = WindowBounds.Capture(screen.DeviceName, area, scale, rect);
            var fit = WindowBounds.Fit(screen.DeviceName, area, scale, current);
            if ((_adjust || screen.DeviceName != _last?.Device) && fit != rect) Move(fit);
            _adjust = false;
            _last = WindowBounds.Capture(screen.DeviceName, area, scale, fit);
        }
        else if (_last != null)
            _last = _last with { Device = screen.DeviceName, Maximized = true };

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(_last));
            File.Move(_file + ".tmp", _file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("Не удалось сохранить положение окна");
        }
    }

    internal static WindowBounds? Load(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<WindowBounds>(File.ReadAllText(file)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Move(Rectangle rect)
    {
        const int noZOrder = 4, noActivate = 16;
        if (!SetWindowPos(_handle, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, noZOrder | noActivate))
            Log.Warn("Не удалось расположить окно на выбранном экране");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, int flags);
}
