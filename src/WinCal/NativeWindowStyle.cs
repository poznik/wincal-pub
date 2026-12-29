using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WinCal;

/// <summary>
/// Материал Mica и тёмная рамка окна. Оба включаются одним и тем же
/// DwmSetWindowAttribute, просто разными атрибутами.
/// </summary>
internal static partial class NativeWindowStyle
{
    // WindowPlacement создаёт HWND до Show. В SourceInitialized визуальное
    // дерево ещё не подключено и PresentationSource.FromVisual возвращает null.
    public static HwndSource? Source(Window window) =>
        HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    /// <summary>Mica — материал главного окна приложения.</summary>
    private const int DWMSBT_MAINWINDOW = 2;

    /// <summary>Скругление углов как у остальных окон Windows 11.</summary>
    private const int DWMWCP_ROUND = 2;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>
    /// Вызывать после SourceInitialized: до этого HWND ещё не существует.
    /// Возвращает true, если система приняла материал Mica. Если нет —
    /// окно нельзя оставлять с прозрачным фоном, иначе вместо материала
    /// получится дыра, сквозь которую видны чужие окна.
    /// </summary>
    public static bool Apply(Window window, bool dark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;

        var darkFlag = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkFlag, sizeof(int));

        // С WindowStyle=None система не скругляет углы сама — просим явно
        var corner = DWMWCP_ROUND;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        // Mica намеренно не включается. Материал берёт цвет обоев, и вид
        // приложения начинает зависеть от того, какие они: на тёмных обоях
        // светлые панели macOS превращались в серые. Вернёмся на этапе 8,
        // вместе со сверкой внешнего вида по референсу.
        _ = DWMSBT_MAINWINDOW;
        return false;
    }
}
