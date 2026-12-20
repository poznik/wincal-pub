using System.Windows;
using System.Windows.Interop;

namespace WinCal;

/// <summary>
/// Раскладки окон Windows 11 (те, что всплывают при наведении на кнопку
/// разворачивания) появляются только у окна, которое умеет отвечать
/// HTMAXBUTTON на проверку попадания курсора. Кнопка нарисована в вёрстке,
/// поэтому её границы приходят оттуда, а ответ системе даём здесь.
///
/// Заодно приходится самим обрабатывать нажатие: как только область объявлена
/// неклиентской, обычный клик до вёрстки не доходит.
/// </summary>
internal sealed class MaxButtonHitTest
{
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_NCMOUSEMOVE = 0x00A0;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCLBUTTONUP = 0x00A2;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int HTMAXBUTTON = 9;

    private readonly Window _window;
    private readonly Action _onClick;
    private readonly Action<bool> _onHover;

    private Rect _bounds = Rect.Empty;
    private bool _pressed;
    private bool _hovered;

    public MaxButtonHitTest(Window window, Action onClick, Action<bool> onHover)
    {
        _window = window;
        _onClick = onClick;
        _onHover = onHover;
    }

    /// <summary>Границы кнопки в единицах вёрстки, присланные из UI.</summary>
    public void SetBounds(double x, double y, double width, double height) =>
        _bounds = new Rect(x, y, width, height);

    public void Attach()
    {
        if (PresentationSource.FromVisual(_window) is HwndSource source)
            source.AddHook(Hook);
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_NCHITTEST when Contains(lParam):
                SetHover(true);
                handled = true;
                return HTMAXBUTTON;

            case WM_NCMOUSEMOVE when wParam.ToInt32() != HTMAXBUTTON:
            case WM_MOUSEMOVE:
                SetHover(false);
                break;

            case WM_NCLBUTTONDOWN when wParam.ToInt32() == HTMAXBUTTON:
                _pressed = true;
                handled = true;
                return IntPtr.Zero;

            case WM_NCLBUTTONUP when wParam.ToInt32() == HTMAXBUTTON:
                handled = true;
                if (_pressed) { _pressed = false; _onClick(); }
                return IntPtr.Zero;
        }
        return IntPtr.Zero;
    }

    private void SetHover(bool value)
    {
        if (_hovered == value) return;
        _hovered = value;
        _onHover(value);
    }

    private bool Contains(IntPtr lParam)
    {
        if (_bounds.IsEmpty) return false;

        // В lParam лежат экранные координаты: X в младшем слове, Y в старшем
        var packed = lParam.ToInt32();
        // Полное имя: с UseWindowsForms в проекте два разных типа Point
        var screen = new System.Windows.Point(
            (short)(packed & 0xFFFF), (short)((packed >> 16) & 0xFFFF));

        try
        {
            return _bounds.Contains(_window.PointFromScreen(screen));
        }
        catch (InvalidOperationException)
        {
            return false;   // окно уже закрывается
        }
    }
}
