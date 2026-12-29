using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal;

public partial class MainWindow
{
    private ChangeSession? _changes;
    private Task _lastChanges = Task.CompletedTask;
    private ChangeView? _changeView;
    private readonly AbsenceTracker _absence = new();

    private void StartChanges(Accounts accounts, SyncService sync)
    {
        _changes = new ChangeSession(accounts, sync.Sources.Count, _lastChanges, view =>
        {
            if (Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (_sync != sync) return;
                _changeView = view;
                SendChanges();
            });
        });
    }

    private void SendChanges()
    {
        if (!_webReady || _privacy.Active || _changeView is not { } view) return;
        Post("changes", view with { AwayUtc = _absence.SinceUtc ?? view.AwayUtc });
    }

    private void StopChanges()
    {
        if (_changes != null) _lastChanges = _changes.CloseAsync();
        _changes = null;
        _changeView = null;
        _absence.Reset();
    }

    private void WatchAbsence()
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerChanged;
        Closed += (_, _) =>
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerChanged;
            // После StopSession файл может ещё дописываться. Не удерживаем выход
            // приложения бессрочно при неисправном или недоступном диске.
            try { _lastChanges.Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { Log.Warn("При закрытии не удалось сохранить историю календаря."); }
        };
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
            NoteAbsence(e.Reason == SessionSwitchReason.SessionLock);
    }

    private void OnPowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is PowerModes.Suspend or PowerModes.Resume) NoteAbsence(e.Mode == PowerModes.Suspend);
    }

    private void NoteAbsence(bool started)
    {
        var time = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() =>
        {
            if (started) _absence.Leave(time);
            else if (_absence.Return()) SendChanges();
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputTime { public uint Size; public uint Tick; }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref InputTime time);

    // Используем только длительность бездействия текущего сеанса Windows.
    private void TrackAbsence()
    {
        if (_changes == null) return;
        var last = new InputTime { Size = (uint)Marshal.SizeOf<InputTime>() };
        if (GetLastInputInfo(ref last) &&
            _absence.Poll(DateTime.UtcNow, unchecked((uint)Environment.TickCount - last.Tick)))
            SendChanges();
    }
}

internal sealed class AbsenceTracker
{
    internal DateTime? SinceUtc { get; private set; }
    private DateTime? _left;
    private DateTime? _previousPoll;

    internal void Leave(DateTime utc) => _left ??= utc;

    internal bool Return()
    {
        if (_left == null) return false;
        SinceUtc = _left;
        _left = null;
        return true;
    }

    internal bool Poll(DateTime now, uint idleMilliseconds)
    {
        const int cutoff = 5 * 60 * 1000;
        if (now - _previousPoll >= TimeSpan.FromMilliseconds(cutoff) && _previousPoll is { } last)
            Leave(last);
        _previousPoll = now;
        if (idleMilliseconds < cutoff) return Return();
        Leave(now.AddMilliseconds(-idleMilliseconds));
        return false;
    }

    internal void Reset() => SinceUtc = _left = _previousPoll = null;
}
