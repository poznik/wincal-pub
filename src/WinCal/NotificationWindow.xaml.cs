using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

namespace WinCal;

/// <summary>Стопка напоминаний на одном мониторе. Окно независимо от свёрнутого календаря.</summary>
internal partial class NotificationWindow : Window
{
    internal sealed record Card(string? Key, MeetingAlert.Content Content, DateTime EndUtc, long Created)
    {
        public long? HideAt { get; set; }
    }
    private readonly ObservableCollection<Card> _cards = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly NotificationAction _onAction;
    private readonly IntPtr _handle;
    private string _corner = "bottom-left";
    private Rectangle _area;
    private long? _hoverSince;
    private string? _fixedScreen;
    internal string MonitorName { get; private set; }

    internal NotificationWindow(Screen screen, NotificationAction onAction)
    {
        InitializeComponent();
        MonitorName = screen.DeviceName;
        _onAction = onAction;
        Cards.ItemsSource = _cards;
        if (SystemTheme.IsDark)
        {
            Resources["Surface"] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(43, 44, 48));
            Resources["Edge"] = new SolidColorBrush(System.Windows.Media.Color.FromArgb(48, 255, 255, 255));
            Resources["Ink"] = Brushes.WhiteSmoke;
            Resources["Secondary"] = Brushes.LightGray;
            Resources["Control"] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(65, 67, 73));
            Resources["Accent"] = new SolidColorBrush(System.Windows.Media.Color.FromRgb(124, 190, 255));
        }

        // Создаём HWND скрытым и переносим на нужный экран до измерения WPF.
        // При разном масштабе на мониторах размеры в DIP будут разными.
        Opacity = 0;
        _handle = new WindowInteropHelper(this).EnsureHandle();
        const int exStyle = -20, noActivate = 0x08000000, toolWindow = 0x80;
        SetWindowLong(_handle, exStyle, GetWindowLong(_handle, exStyle) | noActivate | toolWindow);
        SetArea(screen.WorkingArea);
        // Во время SizeChanged у HWND ещё может быть прежняя высота.
        SizeChanged += (_, _) => Dispatcher.InvokeAsync(Position, DispatcherPriority.Loaded);
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(() => SetArea(_area));
        ContentRendered += (_, _) =>
        {
            if (!IsVisible || _fixedScreen != null && SelectedScreen() == null) return;
            Position();
            Opacity = 1;
        };
        MouseEnter += (_, _) => _hoverSince = Environment.TickCount64;
        MouseLeave += (_, _) => ResumeTimeouts();
        _timer.Tick += (_, _) => Tick(DateTime.UtcNow, Environment.TickCount64);
        Closed += (_, _) => _timer.Stop();
    }

    internal void Push(string? key, MeetingAlert.Content content, DateTime end, UiSettings options)
    {
        _fixedScreen = NotificationCards.FixedScreen(options.NotificationMonitor) ? options.NotificationMonitor : null;
        _corner = options.NotificationCorner;
        var seconds = options.NotificationSeconds is 0 or 10 or 30 or 60 ? options.NotificationSeconds : 30;
        var tick = Environment.TickCount64;
        var item = new Card(key, content, end, tick) { HideAt = seconds == 0 ? null : tick + seconds * 1000L };
        var previous = _cards.FirstOrDefault(c => c.Key == key);
        if (previous != null) _cards.Remove(previous);
        var top = _corner is "top-left" or "top-right";
        _cards.Insert(top ? 0 : _cards.Count, item);
        if (!IsVisible) Show();
        UpdateLayout();
        if (top) Scroller.ScrollToTop();
        else Scroller.ScrollToBottom();
        Position();
        _timer.Start();
    }

    internal void Remove(string? key)
    {
        var item = _cards.FirstOrDefault(c => c.Key == key);
        if (item is not null) Dismiss(item);
    }

    // Если встречу перенесли, отменили или поменяли ссылку, не оставляем устаревших действий.
    internal void Refresh(IReadOnlyList<CalEvent> events, IEnumerable<string> starts, DateTime now,
        PresentationSettings? privacy = null, UiSettings? options = null)
    {
        foreach (var card in _cards.ToArray())
        {
            if (card.Key is null) continue; // пример из настроек
            var e = events.FirstOrDefault(e => e.Key == card.Key);
            if (e is null || e.AllDay || e.MyResponse == ResponseKind.Declined || now >= e.EndUtc ||
                options != null && !NotificationCards.Allowed(options, e))
            {
                Dismiss(card);
                continue;
            }
            var content = MeetingAlert.Describe(e, MeetingAlert.Minutes(e, now), now, starts.Contains(e.Key), privacy);
            if (content != card.Content || card.EndUtc != e.EndUtc)
                _cards[_cards.IndexOf(card)] = card with { Content = content, EndUtc = e.EndUtc };
        }
    }

    private void OnClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: Card card, Tag: string action }) return;
        Dismiss(card);
        // Тестовые кнопки ничего не меняют и не открывают ссылок.
        if (card.Key != null && action != "dismiss") _onAction(action, card.Key, card.Content);
    }

    private void Dismiss(Card card)
    {
        _cards.Remove(card);
        if (_cards.Count == 0) Close();
    }

    private void ResumeTimeouts()
    {
        if (_hoverSince is not { } start) return;
        _hoverSince = null;
        var now = Environment.TickCount64;
        foreach (var card in _cards)
            card.HideAt += now - Math.Max(start, card.Created);
    }

    internal void Tick(DateTime now, long tick)
    {
        foreach (var card in _cards.ToArray())
            if (now >= card.EndUtc || (_hoverSince == null && tick >= card.HideAt))
                Dismiss(card);
        if (_cards.Count == 0) return;

        // Автоматический выбор допускает перенос. Фиксированный экран
        // проверяем по пути устройства: имя DISPLAY1 могло перейти проектору.
        var screen = _fixedScreen != null ? SelectedScreen() :
            Screen.AllScreens.FirstOrDefault(s => s.DeviceName == MonitorName) ?? ActiveScreen(false);
        if (screen == null) return;
        MonitorName = screen.DeviceName;
        if (_area != screen.WorkingArea) SetArea(screen.WorkingArea);
    }

    private Screen? SelectedScreen()
    {
        try
        {
            var screen = NotificationScreens.Resolve(_fixedScreen);
            if (screen?.DeviceName == MonitorName) return screen;
        }
        catch (Exception) { /* При смене конфигурации дисплеев не показываем содержимое. */ }
        Opacity = 0;
        Close();
        return null;
    }

    internal static Screen ActiveScreen(bool pointer)
    {
        var foreground = GetForegroundWindow();
        if (!pointer && foreground != IntPtr.Zero && foreground != GetShellWindow() && !IsIconic(foreground))
            return Screen.FromHandle(foreground);
        return Screen.FromPoint(System.Windows.Forms.Cursor.Position);
    }

    private void SetArea(Rectangle area)
    {
        if (_area != area) Move(area.Left, area.Top);
        _area = area;
        var dpi = VisualTreeHelper.GetDpi(this);
        Width = Math.Min(390, area.Width / dpi.DpiScaleX);
        MaxHeight = area.Height / dpi.DpiScaleY;
        Position();
    }

    internal static Point Corner(Rectangle area, int width, int height, string corner) =>
        new(corner is "top-right" or "bottom-right" ? Math.Max(area.Left, area.Right - width) : area.Left,
            corner is "top-left" or "top-right" ? area.Top : Math.Max(area.Top, area.Bottom - height));

    private void Position()
    {
        if (!IsVisible || !GetWindowRect(_handle, out var r)) return;
        // HWND и рабочая область измерены в физических пикселях. Отступ уже есть внутри окна.
        var target = Corner(_area, r.Right - r.Left, r.Bottom - r.Top, _corner);
        if (target.X != r.Left || target.Y != r.Top) Move(target.X, target.Y);
    }

    private void Move(int x, int y)
    {
        const uint noSize = 1, noZOrder = 4, noActivate = 16;
        if (!SetWindowPos(_handle, IntPtr.Zero, x, y, 0, 0, noSize | noZOrder | noActivate))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}
