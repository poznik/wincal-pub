// Ярлык в меню «Пуск» со свойством System.AppUserModel.ID.
//
// Без него Windows молча выбрасывает уведомления неупакованного приложения:
// Show() не падает, но до системы ничего не доходит. Одной записи в
// HKCU\Software\Classes\AppUserModelId недостаточно — проверено.

using System.Runtime.InteropServices;
using System.Text;

using WinCal.Core.Diagnostics;

namespace WinCal;

internal static class StartMenuShortcut
{
    // PKEY_AppUserModel_ID
    private static readonly PropertyKey AppUserModelIdKey =
        new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    private const ushort VT_LPWSTR = 31;

    /// <summary>Где лежит ярлык с таким именем.</summary>
    public static string Path(string name) => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Windows\Start Menu\Programs", name + ".lnk");

    public static string Create(string name, string aumid, string targetExe)
    {
        var path = Path(name);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

        var link = (IShellLinkW)new CShellLink();
        link.SetPath(targetExe);
        link.SetArguments("");
        link.SetWorkingDirectory(System.IO.Path.GetDirectoryName(targetExe)!);

        var store = (IPropertyStore)link;
        var pv = new PropVariant { vt = VT_LPWSTR, pointer = Marshal.StringToCoTaskMemUni(aumid) };
        try
        {
            store.SetValue(AppUserModelIdKey, ref pv);
            store.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(pv.pointer);
        }

        ((IPersistFile)link).Save(path, true);
        return path;
    }

    /// <summary>
    /// Задать окну собственный AUMID — отдельный от процессного.
    ///
    /// Панель задач ищет по AUMID окна ярлык в меню «Пуск» и берёт значок
    /// оттуда. Если ярлыка с таким AUMID нет, ей остаётся значок самого окна —
    /// а его мы меняем на ходу, в отличие от значка ярлыка.
    ///
    /// Уведомления это не задевает: они уходят под процессным AUMID, у
    /// которого ярлык на месте.
    /// </summary>
    public static void SetWindowAumid(IntPtr hwnd, string aumid)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0) return;

        var pv = new PropVariant { vt = VT_LPWSTR, pointer = Marshal.StringToCoTaskMemUni(aumid) };
        try
        {
            store.SetValue(AppUserModelIdKey, ref pv);
            store.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(pv.pointer);
        }
    }

    /// <summary>Ярлыки, закреплённые на панели задач.</summary>
    private static string PinnedFolder => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");

    /// <summary>
    /// Поставить значок на ярлыки панели задач, которые ведут на этот exe.
    ///
    /// Закреплённая кнопка рисует значок ярлыка, даже когда окно открыто, и
    /// значок окна туда не доходит. Ярлык при закреплении получает значок из
    /// ресурсов exe — с числом, нарисованным при сборке. Поэтому число на
    /// закреплённой кнопке меняем правкой самого ярлыка.
    ///
    /// Ярлык перезаписывается только если значок в нём другой, так что звать
    /// можно часто: так подхватывается и ярлык, закреплённый уже на ходу.
    /// </summary>
    /// <returns>Сколько ярлыков поправлено.</returns>
    public static int PointPinnedIconsAt(string targetExe, string icon)
    {
        if (!System.IO.Directory.Exists(PinnedFolder)) return 0;
        var stamp = System.IO.Directory.GetLastWriteTimeUtc(PinnedFolder);
        if (_lastScan == (targetExe, icon, stamp) && Environment.TickCount64 - _lastScanTick < 300_000)
            return 0;

        var changed = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(PinnedFolder, "*.lnk"))
        {
            var link = (IShellLinkW)new CShellLink();
            try
            {
                var file = (IPersistFile)link;
                file.Load(path, 0);   // STGM_READ: Save по пути пишет и без режима записи

                var target = new StringBuilder(MaxPath);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                if (!SamePath(target.ToString(), targetExe)) continue;

                var current = new StringBuilder(MaxPath);
                link.GetIconLocation(current, current.Capacity, out var index);
                if (SamePath(current.ToString(), icon) && index == 0) continue;

                link.SetIconLocation(icon, 0);
                file.Save(path, true);
                SHChangeNotify(SHCNE_UPDATEITEM, SHCNF_PATHW, path, IntPtr.Zero);
                changed++;
            }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException or System.IO.IOException)
            {
                Log.Warn($"Не удалось обновить значок ярлыка {System.IO.Path.GetFileName(path)}: {e.Message}");
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }
        }
        _lastScan = (targetExe, icon, stamp);
        _lastScanTick = Environment.TickCount64;
        return changed;
    }

    private static (string Target, string Icon, DateTime Stamp)? _lastScan;
    private static long _lastScanTick;

    private const int MaxPath = 260;
    private const int SHCNE_UPDATEITEM = 0x00002000;
    private const uint SHCNF_PATHW = 0x0005;

    private static bool SamePath(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return false;
        try
        {
            return string.Equals(
                System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(a)),
                System.IO.Path.GetFullPath(b),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException) { return false; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int eventId, uint flags, string item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(
        IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid formatId, uint propertyId)
    {
        private Guid _formatId = formatId;
        private uint _propertyId = propertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        private ushort _r1, _r2, _r3;
        public IntPtr pointer;
        private IntPtr _padding;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class CShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maxPath,
                     IntPtr findData, uint flags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int maxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int maxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int maxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotKey(out short hotkey);
        void SetHotKey(short hotkey);
        void GetShowCmd(out int showCmd);
        void SetShowCmd(int showCmd);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] StringBuilder icon, int maxPath,
                             out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string icon, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pathRel, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string file, uint mode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string? file,
                  [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
