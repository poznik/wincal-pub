using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Xunit;
using Xunit.Abstractions;
using Monitor = WinCal.NotificationScreens.Monitor;

namespace WinCal.Desktop.Tests;

public sealed class NotificationScreensTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(6u)]
    [InlineData(11u)]
    [InlineData(13u)]
    [InlineData(0x80000000u)]
    public void Типы_встроенного_дисплея_отличаются_от_внешнего_даже_при_одинаковых_названиях(uint connector)
    {
        var choices = new Monitor[]
        {
            new("DISPLAY3", "internal-path", "Экран", connector),
            new("DISPLAY4", "external-path", "Экран", 10),
        };
        var laptop = NotificationScreens.Describe("display3", 1920, 1200, true, choices)!;
        var external = NotificationScreens.Describe("DISPLAY4", 2560, 1440, false, choices)!;
        Assert.Equal("3 · Встроенный экран · 1920 × 1200 · основной", laptop.Name);
        Assert.Equal("4 · Экран · 2560 × 1440", external.Name);
        Assert.NotEqual(laptop.Id, external.Id);
        Assert.Matches("^screen:[0-9A-F]{64}$", laptop.Id);
        Assert.DoesNotContain("internal-path", laptop.Name);
    }

    [Fact]
    public void Номер_разрешение_имя_и_основной_экран_могут_смениться_но_выбор_следует_за_устройством()
    {
        var first = new Monitor("DISPLAY1", "Panel-A", "Экран", 5);
        var second = new Monitor("DISPLAY2", "Panel-B", "Экран", 5);
        var before = NotificationScreens.Describe("DISPLAY1", 1920, 1080, true, [first, second])!;
        Monitor[] swapped =
        [
            second with { Device = "DISPLAY1" },
            first with { Device = "DISPLAY12", Path = "PANEL-a", Name = "" },
        ];
        var after = NotificationScreens.Describe("DISPLAY12", 1280, 720, false, swapped)!;
        Assert.Equal(before.Id, after.Id);
        Assert.Equal("12 · Монитор · 1280 × 720", after.Name);
        Assert.NotEqual(before.Id, NotificationScreens.Describe("DISPLAY1", 1920, 1080, true, swapped)!.Id);
    }

    [Fact]
    public void Дублирование_рабочего_стола_отсутствие_и_неизвестный_путь_исключают_экран_из_выбора()
    {
        var panel = new Monitor("DISPLAY1", "path", "Экран", 5);
        Assert.Null(NotificationScreens.Describe("DISPLAY1", 1, 1, true, []));
        Assert.Null(NotificationScreens.Describe("DISPLAY2", 1, 1, true, [panel]));
        Assert.Null(NotificationScreens.Describe("DISPLAY1", 1, 1, true, [panel with { Path = " " }]));
        Assert.Null(NotificationScreens.Describe("DISPLAY1", 1, 1, true, [panel, panel with { Path = "clone" }]));
        Assert.Null(NotificationScreens.Describe("DISPLAY1", 1, 1, true, [panel, panel with { Path = "" }]));
    }

    [Fact]
    public void Размеры_и_смещения_CCD_соответствуют_структурам_Windows_SDK()
    {
        // sizeof и offsetof из wingdi.h, Windows SDK 10.0.26100.0.
        static Type Layout(string name) =>
            typeof(NotificationScreens).GetNestedType(name, BindingFlags.NonPublic)!;
        static int Offset(string type, string name) => Marshal.OffsetOf(Layout(type), name).ToInt32();
        Assert.Equal(12, Marshal.SizeOf(Layout("Endpoint")));
        Assert.Equal(72, Marshal.SizeOf(Layout("DisplayPath")));
        Assert.Equal(20, Offset("DisplayPath", "Target"));
        Assert.Equal(64, Marshal.SizeOf(Layout("Mode")));
        Assert.Equal(20, Marshal.SizeOf(Layout("Header")));
        Assert.Equal(8, Offset("Header", "Endpoint"));
        Assert.Equal(84, Marshal.SizeOf(Layout("SourceName")));
        Assert.Equal(20, Offset("SourceName", "Device"));
        Assert.Equal(420, Marshal.SizeOf(Layout("TargetName")));
        Assert.Equal(24, Offset("TargetName", "Technology"));
        Assert.Equal(36, Offset("TargetName", "Friendly"));
        Assert.Equal(164, Offset("TargetName", "DevicePath"));
        Assert.Equal(840, Marshal.SizeOf<DisplayDevice>());
    }

    [Fact]
    public void Подключённые_экраны_проверяются_отдельно_через_CCD_и_GDI_без_открытия_окон()
    {
        var screens = Screen.AllScreens;
        var choices = NotificationScreens.List();
        var resolved = 0;
        var confirmed = 0;
        var comparable = 0;
        var distinct = new HashSet<string>();
        foreach (var choice in choices)
        {
            var display = NotificationScreens.Resolve(choice.Id);
            if (display == null || !screens.Any(s => s.DeviceName == display.DeviceName && s.Bounds == display.Bounds))
                continue;
            resolved++;
            distinct.Add(display.DeviceName);
            // Второй путь к физическому выходу, независимый от QueryDisplayConfig.
            // В удалённом сеансе или у виртуального экрана GDI может не вернуть
            // путь монитора. Имена, идентификаторы и пути в отчёт не выводятся.
            var ids = InterfaceIds(display.DeviceName);
            if (ids.Count == 0) continue;
            comparable++;
            if (ids.Contains(choice.Id)) confirmed++;
        }
        output.WriteLine($"Рабочих областей {screens.Length}, вариантов CCD {choices.Length}, " +
            $"совпадений Resolve {resolved}, разных экранов {distinct.Count}, " +
            $"проверено по GDI {comparable}, совпадений по физическому пути {confirmed}.");
        Assert.Equal(choices.Length, resolved);
        Assert.Equal(choices.Length, distinct.Count);
        Assert.Equal(comparable, confirmed);
        Assert.True(NotificationScreens.Resolve("screen:disconnected") == null);
    }

    private static HashSet<string> InterfaceIds(string device)
    {
        const uint getInterfaceName = 1, active = 1;
        var ids = new HashSet<string>();
        for (uint index = 0; index < 64; index++)
        {
            var info = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(device, index, ref info, getInterfaceName)) break;
            if ((info.State & active) == 0 || !info.Id.StartsWith(@"\\?\", StringComparison.Ordinal)) continue;
            ids.Add("screen:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(info.Id.ToUpperInvariant()))));
        }
        return ids;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint State;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumDisplayDevices(string name, uint index, ref DisplayDevice device, uint flags);
}
