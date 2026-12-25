using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using WinCal.Updates;

namespace WinCal;

/// <summary>
/// Полное имя типа указано намеренно: с UseWindowsForms в проекте два разных
/// класса Application, и короткое имя становится неоднозначным.
///
/// Экземпляр один на пользователя. Второй запуск не поднимает окно сам, а
/// будит первый — тот достаёт окно из трея — и сразу выходит. Иначе два
/// процесса ходили бы в Exchange параллельно и дублировали уведомления.
/// </summary>
public partial class App : System.Windows.Application
{
    private const string MutexName = @"Local\WinCal.SingleInstance";
    private const string ActivateEventName = @"Local\WinCal.Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--apply-update", ..])
        {
            UpdateInstaller.Apply(e.Args);
            Shutdown();
            return;
        }

        _instanceMutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            SignalRunningInstance();
            Shutdown();
            return;
        }

        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        WindowPlacement.Attach(window);
        window.Show();

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        var listener = new Thread(() =>
        {
            while (_activateEvent.WaitOne())
                Dispatcher.BeginInvoke(window.RestoreFromTray);
        }) { IsBackground = true, Name = "WinCal.Activate" };
        listener.Start();
    }

    /// <summary>
    /// Фокус окну может отдать только процесс, у которого он сейчас есть, —
    /// то есть этот, второй. Поэтому он разрешает первому вынести окно вперёд.
    /// </summary>
    private static void SignalRunningInstance()
    {
        AllowSetForegroundWindow(ASFW_ANY);
        if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var activate))
            using (activate) activate.Set();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    private const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int dwProcessId);
}
