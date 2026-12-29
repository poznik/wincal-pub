using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace WinCal;

/// <summary>Регистрация адресована конкретному окну, без перехвата чужой клавиатуры.</summary>
internal sealed class CalendarHotkeys : IDisposable
{
    private const int Message = 0x0312;
    private const int PrivacyId = 0x61, JoinId = 0x62;
    private const uint Modifiers = 0x4000 | 1 | 2 | 4; // без автоповтора, Alt, Ctrl, Shift
    private readonly HwndSource _source;
    private readonly Action _togglePrivacy;
    private readonly Action _join;
    public bool Privacy { get; }
    public bool Join { get; }

    public CalendarHotkeys(HwndSource source, Action togglePrivacy, Action join)
    {
        (_source, _togglePrivacy, _join) = (source, togglePrivacy, join);
        source.AddHook(Receive);
        Privacy = RegisterHotKey(source.Handle, PrivacyId, Modifiers, 'P');
        Join = RegisterHotKey(source.Handle, JoinId, Modifiers, 'J');
    }

    private IntPtr Receive(IntPtr hwnd, int message, IntPtr key, IntPtr parameters, ref bool handled)
    {
        if (message != Message) return IntPtr.Zero;
        if (key == PrivacyId && Privacy) { handled = true; _togglePrivacy(); }
        if (key == JoinId && Join) { handled = true; _join(); }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_source.IsDisposed) return;
        _source.RemoveHook(Receive);
        if (Privacy) UnregisterHotKey(_source.Handle, PrivacyId);
        if (Join) UnregisterHotKey(_source.Handle, JoinId);
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}
