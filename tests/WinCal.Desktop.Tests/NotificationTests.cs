using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using Xunit;
using Button = System.Windows.Controls.Button;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace WinCal.Desktop.Tests;

public class NotificationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static readonly MeetingAlert.Content Example = new(
        "Встреча через 5 мин", "Обсуждение проекта", "11:00 — 11:30", true, true, true);

    [Theory]
    [InlineData("bottom-left", -1920, 820)]
    [InlineData("top-left", -1920, -40)]
    [InlineData("bottom-right", -390, 820)]
    [InlineData("top-right", -390, -40)]
    public void Координаты_учитывают_рабочую_область_слева_от_основного_экрана(string corner, int x, int y)
    {
        var pt = NotificationWindow.Corner(new Rectangle(-1920, -40, 1920, 1080), 390, 220, corner);
        Assert.Equal(new System.Drawing.Point(x, y), pt);
    }

    [Fact]
    public void На_каждом_экране_окно_остаётся_слева_внизу_и_не_забирает_фокус() => OnSta(() =>
    {
        Assert.NotEmpty(Screen.AllScreens);
        output.WriteLine($"Экранов для проверки: {Screen.AllScreens.Length}");
        foreach (var screen in Screen.AllScreens)
        {
            var window = MakeWindow(screen);
            var options = new UiSettings();
            try
            {
                window.Push("a", Example, DateTime.UtcNow.AddMinutes(30), options);
                Layout(window);
                Assert.False(window.IsActive);
                output.WriteLine($"Масштаб окна: {VisualTreeHelper.GetDpi(window).DpiScaleX:P0}");
                Assert.True(window.IsVisible);
                Assert.Equal(1d, window.Tag);
                Assert.False(window.ShowInTaskbar);
                Assert.True(window.Topmost);
                Assert.Equal(["dismiss", "join", "later", "open", "start"],
                    Buttons(window).Where(b => b.IsVisible).Select(b => (string)b.Tag).Distinct().Order().ToArray());
                CheckPosition(window, screen);
                if (Environment.GetEnvironmentVariable("WINCAL_TEST_PREVIEW") is { Length: > 0 } path)
                    SavePreview(window, path);
                window.Push("b", Example, DateTime.UtcNow.AddMinutes(30), options);
                Layout(window);
                Assert.Equal(2, window.Cards.Items.Count);
                CheckPosition(window, screen);
                window.Remove("b");
                Layout(window);
                CheckPosition(window, screen);
                foreach (var corner in new[] { "top-left", "top-right", "bottom-right" })
                {
                    window.Push("a", Example, DateTime.UtcNow.AddMinutes(30), options with { NotificationCorner = corner });
                    Layout(window);
                    var right = corner.EndsWith("right", StringComparison.Ordinal);
                    var top = corner.StartsWith("top", StringComparison.Ordinal);
                    var edge = window.PointToScreen(new System.Windows.Point(
                        right ? window.ActualWidth : 0, top ? 0 : window.ActualHeight));
                    var area = screen.WorkingArea;
                    Assert.InRange(Math.Abs((right ? area.Right : area.Left) - edge.X), 0, 1);
                    Assert.InRange(Math.Abs((top ? area.Top : area.Bottom) - edge.Y), 0, 1);
                }
            }
            finally { window.Close(); }
        }
    });

    [Fact]
    public void При_смене_режима_видимая_карточка_обновляется_в_обе_стороны() => OnSta(() =>
    {
        var now = DateTime.UtcNow;
        var e = new CalEvent
        {
            Source = CalendarSource.ICloud, CalendarId = "test", ExternalId = "a", Subject = "Тест показа",
            StartUtc = now.AddMinutes(10), EndUtc = now.AddHours(1), Revision = "r1",
            LinkSources = ["https://zoom.us/j/987654321"],
        };
        var window = MakeWindow(NotificationWindow.ActiveScreen(false));
        try
        {
            var content = MeetingAlert.Describe(e, 10, now, false, new());
            window.Push(e.Key, content, e.EndUtc, new UiSettings());
            Layout(window);
            Assert.Contains(Buttons(window), b => b.Tag is "join" && b.IsVisible);
            window.Refresh([e], [], now, new() { Mode = PresentationSettings.Personal });
            Layout(window);
            var masked = Assert.IsType<NotificationWindow.Card>(window.Cards.Items[0]).Content;
            Assert.Equal("Занято", masked.Subject);
            Assert.Null(masked.JoinUrl);
            Assert.DoesNotContain(Buttons(window), b => b.Tag is "join" or "start" or "later" && b.IsVisible);
            window.Refresh([e], [], now, new());
            Layout(window);
            Assert.Equal(content, Assert.IsType<NotificationWindow.Card>(window.Cards.Items[0]).Content);
            Assert.Contains(Buttons(window), b => b.Tag is "join" && b.IsVisible);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void Отложить_передаёт_ключ_встречи_а_пример_ничего_не_делает() => OnSta(() =>
    {
        var actions = new List<(string, string?)>();
        var window = MakeWindow(NotificationWindow.ActiveScreen(false), (a, k, _) => actions.Add((a, k)));
        window.Push("work", Example, DateTime.UtcNow.AddHours(1), new UiSettings());
        window.Push(null, Example, DateTime.UtcNow.AddHours(1), new UiSettings());
        Layout(window);
        var buttons = Buttons(window).Where(b => b.Tag is "later").ToArray();
        Assert.Equal(2, buttons.Length);
        buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Empty(actions);
        buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(("later", "work"), Assert.Single(actions));
        Assert.False(window.IsVisible);
    });

    [Fact]
    public void При_наведении_карточка_остаётся_видимой_до_ухода_курсора() => OnSta(() =>
    {
        var window = MakeWindow(NotificationWindow.ActiveScreen(false));
        window.Push("a", Example, DateTime.UtcNow.AddMinutes(40), new UiSettings());
        window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        window.Tick(DateTime.UtcNow, Environment.TickCount64 + 31_000);
        Assert.True(window.IsVisible);
        window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        window.Tick(DateTime.UtcNow, Environment.TickCount64 + 60_000);
        Assert.False(window.IsVisible);
    });

    [Fact]
    public void Таймер_обновление_и_отмена_не_оставляют_дублей() => OnSta(() =>
    {
        var window = MakeWindow(NotificationWindow.ActiveScreen(true));
        var end = DateTime.UtcNow.AddMinutes(40);
        window.Push("a", Example, end, new UiSettings());
        window.Push("b", Example, end, new UiSettings { NotificationSeconds = 0 });
        window.Push("b", Example, end, new UiSettings { NotificationSeconds = 0 });
        Assert.Equal(2, window.Cards.Items.Count);
        window.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        window.Tick(DateTime.UtcNow, Environment.TickCount64 + 31_000);
        Assert.Single(window.Cards.Items);
        window.Refresh([], [], DateTime.UtcNow);
        Assert.False(window.IsVisible);
    });

    private static NotificationWindow MakeWindow(Screen screen, NotificationAction? action = null)
    {
        var window = new NotificationWindow(screen, action ?? ((_, _, _) => { }));
        // Окно WPF проходит настоящее измерение и размещение без вспышки на рабочем столе.
        window.ContentRendered += (_, _) =>
        {
            window.Tag ??= window.Opacity;
            window.Opacity = 0;
        };
        return window;
    }

    private static void Layout(NotificationWindow window) =>
        window.Dispatcher.Invoke(() => window.UpdateLayout(), DispatcherPriority.ApplicationIdle);

    private static void CheckPosition(NotificationWindow window, Screen screen)
    {
        var bottomLeft = window.PointToScreen(new System.Windows.Point(0, window.ActualHeight));
        Assert.InRange(Math.Abs(screen.WorkingArea.Left - bottomLeft.X), 0, 1);
        Assert.InRange(Math.Abs(screen.WorkingArea.Bottom - bottomLeft.Y), 0, 1);
    }

    private static IEnumerable<Button> Buttons(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button) yield return button;
            foreach (var nested in Buttons(child)) yield return nested;
        }
    }

    private static void SavePreview(NotificationWindow window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = System.IO.File.Create(path);
        png.Save(file);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);

    private static void OnSta(Action test)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SetThreadDpiAwarenessContext(new IntPtr(-4)); // PerMonitorV2, как в app.manifest
                test();
            }
            catch (Exception e) { failure = ExceptionDispatchInfo.Capture(e); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)));
        failure?.Throw();
    }
}
