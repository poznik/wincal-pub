using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Runtime.ExceptionServices;
using Xunit;

namespace WinCal.Desktop.Tests;

public class WindowPlacementTests
{
    [Fact]
    public void Обработчики_клавиш_получают_окно_при_раннем_создании_дескриптора()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var window = new Window { ShowInTaskbar = false, ShowActivated = false };
            try
            {
                HwndSource? source = null;
                window.SourceInitialized += (_, _) => source = NativeWindowStyle.Source(window);
                // Как в WindowPlacement.Attach, до Show и присоединения визуального дерева.
                var handle = new WindowInteropHelper(window).EnsureHandle();
                Assert.NotNull(source);
                Assert.Equal(handle, source.Handle);
                Assert.False(window.IsVisible);
            }
            catch (Exception ex) { error = ex; }
            finally { window.Close(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Fact]
    public void Реальное_окно_возвращается_на_сохранённый_экран_до_показа()
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var file = Path.GetTempFileName();
            try
            {
                foreach (var screen in Screen.AllScreens)
                {
                    var saved = new WindowBounds(screen.DeviceName, 12, 24, 1170, 620, false);
                    File.WriteAllText(file, JsonSerializer.Serialize(saved));
                    var window = new Window { WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.CenterScreen, ShowActivated = false, Opacity = 0 };
                    WindowPlacement.Attach(window, file);
                    window.Show();
                    var actual = Screen.FromHandle(new WindowInteropHelper(window).Handle);
                    var scale = System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX;
                    window.Close();
                    Assert.Equal(screen.DeviceName, actual.DeviceName);
                    var reopened = WindowPlacement.Load(file)!;
                    Assert.Equal(actual.DeviceName, reopened.Device);
                    var expected = WindowBounds.Fit(saved.Device, screen.WorkingArea, scale, saved);
                    Assert.Equal(expected, WindowBounds.Fit(saved.Device, screen.WorkingArea, scale, reopened));
                }
            }
            catch (Exception ex) { error = ex; }
            finally { File.Delete(file); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Theory]
    [InlineData(1920, 1032, 1, 1440, 928)]
    [InlineData(1920, 1020, 1.25, 1728, 918)]
    [InlineData(2560, 1392, 1.25, 1800, 1252)]
    [InlineData(1366, 708, 1.25, 1229, 637)]
    [InlineData(1920, 1008, 1.5, 1728, 907)]
    [InlineData(1440, 2512, 1, 1440, 1250)]
    public void Первый_запуск_учитывает_рабочую_область_и_DPI(int w, int h, double scale, int width, int height)
    {
        var area = new Rectangle(-w, 42, w, h);
        var window = WindowBounds.Fit("A", area, scale, null);
        Assert.Equal(new Rectangle(-w + (w - width) / 2, 42 + (h - height) / 2, width, height), window);
        var min = WindowBounds.Minimum(area, scale);
        Assert.True(window.Width >= min.Width && window.Height >= min.Height);
        Assert.True(area.Contains(window));
    }

    [Fact]
    public void Окно_переезжает_вместе_с_монитором_и_меняет_масштаб()
    {
        var area = new Rectangle(-1920, -180, 1920, 1032);
        var rect = new Rectangle(-1890, -100, 1200, 800);
        var saved = WindowBounds.Capture("A", area, 1, rect);
        Assert.Equal(rect, WindowBounds.Fit("A", area, 1, saved));
        Assert.Equal(new Rectangle(1965, 120, 1800, 1200),
            WindowBounds.Fit("A", new(1920, 0, 2560, 1392), 1.5, saved));
    }

    [Fact]
    public void После_отключения_экрана_открывается_по_центру_доступного()
    {
        var area = new Rectangle(70, 0, 1296, 740);
        var saved = new WindowBounds("B", 400, 600, 1500, 1300, true);
        Assert.Equal(WindowBounds.Fit("A", area, 1, null), WindowBounds.Fit("A", area, 1, saved));
        Assert.Equal(area, WindowBounds.Fit("B", area, 1, saved));
        Assert.True(area.Contains(WindowBounds.Fit("B", area, 1, saved with { X = -5000, Height = 670 })));
    }

    [Fact]
    public void Повреждённые_координаты_не_мешают_запуску()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{");
            Assert.Null(WindowPlacement.Load(path));
            var bounds = new WindowBounds("A", 10, 10, 1300, 800, true);
            File.WriteAllText(path, JsonSerializer.Serialize(bounds));
            Assert.Equal(bounds, WindowPlacement.Load(path));
        }
        finally { File.Delete(path); }
    }
}
