using System.Drawing;
using System.IO;
using System.Windows;

using WinCal.Core.Diagnostics;
using WinCal.Core.Settings;
using WinCal.Updates;

using Forms = System.Windows.Forms;

namespace WinCal;

/// <summary>
/// Значок в области уведомлений. Закрытие окна сворачивает приложение сюда:
/// календарь должен висеть постоянно, иначе не будет уведомлений о встречах.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly MainWindow _window;
    private readonly Forms.ToolStripMenuItem _update = new() { Visible = false };

    public TrayIcon(MainWindow window)
    {
        _window = window;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => Restore());
        var accounts = menu.Items.Add("Календари…", null, (_, _) => _window.ShowAccounts());
        var join = new Forms.ToolStripMenuItem("Подключиться к встрече", null, (_, _) => _window.JoinNearest());
        if (_window.JoinKeyAvailable) join.ShortcutKeyDisplayString = "Ctrl+Alt+Shift+J";
        menu.Items.Add(join);
        var toggle = new Forms.ToolStripMenuItem("Скрыть детали", null, (_, _) => _window.TogglePrivacy());
        if (_window.PrivacyKeyAvailable) toggle.ShortcutKeyDisplayString = "Ctrl+Alt+Shift+P";
        menu.Items.Add(toggle);
        var privacy = new Forms.ToolStripMenuItem("Приватность");
        var modes = new Dictionary<string, Forms.ToolStripMenuItem>();
        foreach (var (mode, title) in new[]
        {
            (PresentationSettings.Normal, "Обычный режим"),
            (PresentationSettings.Personal, "Скрыть личное"),
            (PresentationSettings.Busy, "Только занятость"),
            (PresentationSettings.Maximum, "Максимальный"),
        })
        {
            var item = new Forms.ToolStripMenuItem(title, null, (_, _) => _window.ChoosePrivacy(mode, 0));
            modes.Add(mode, item);
            privacy.DropDownItems.Add(item);
        }
        privacy.DropDownItems.Add(new Forms.ToolStripSeparator());
        foreach (var minutes in new[] { 30, 60 })
            privacy.DropDownItems.Add($"Включить на {minutes} минут", null,
                (_, _) => _window.ChoosePrivacy(_window.Presentation.LastMode, minutes));
        menu.Items.Add(privacy);
        menu.Opening += (_, _) =>
        {
            var state = _window.Presentation;
            accounts.Enabled = _update.Enabled = !state.Active;
            join.Enabled = state.Mode is PresentationSettings.Normal or PresentationSettings.Personal;
            toggle.Text = state.Active ? "Показать детали" : modes[state.LastMode].Text;
            foreach (var pair in modes) pair.Value.Checked = pair.Key == state.Mode;
            privacy.Text = state.UntilUtc is { } end ? $"Приватность до {end.ToLocalTime():HH:mm}" : "Приватность";
        };
        _update.Click += (_, _) => _window.ShowUpdates();
        menu.Items.Add(_update);

        var autoStart = new Forms.ToolStripMenuItem("Запускать с Windows")
        {
            CheckOnClick = true,
            Checked = AutoStart.Enabled,
        };
        autoStart.CheckedChanged += (_, _) => AutoStart.Set(autoStart.Checked);
        menu.Items.Add(autoStart);

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => Exit());

        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "WinCal",
            Visible = true,
            ContextMenuStrip = menu,
        };
        SetDay(DateTime.Now.Day);   // значок из файла — лишь запас на случай сбоя

        // Одинарного клика достаточно: свёрнутое окно теперь живёт только здесь,
        // и заставлять кликать дважды, чтобы его вернуть, — лишний шаг
        _icon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) Restore();
        };
        _icon.DoubleClick += (_, _) => Restore();

        // Крестик прячет окно, выйти можно только из меню значка
        _window.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true;
            _window.Hide();
        };
    }

    private bool _exiting;
    private Icon? _drawn;

    /// <summary>
    /// Поставить на значок число месяца. Когда день менять — решает окно, у
    /// него для этого свои часы; здесь только рисование.
    /// </summary>
    public void SetDay(int day)
    {
        try
        {
            var fresh = CalendarIcon.Tray(day);
            _icon.Icon = fresh;

            // Прежнюю освобождаем только после подмены и только рисованную:
            // значок из файла держится всё время работы как запасной
            _drawn?.Dispose();
            _drawn = fresh;
        }
        catch (Exception e)
        {
            // Значок из файла уже стоит — приложение переживёт и без числа
            Log.Warn($"Не удалось нарисовать значок с числом {day}: {e.Message}");
        }
    }

    private static Icon LoadIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "app.ico");
        return File.Exists(path) ? new Icon(path) : SystemIcons.Application;
    }

    private void Restore() => _window.RestoreFromTray();

    public void ShowUpdate(UpdateStatus status)
    {
        _update.Visible = status.State is "offer" or "ready" or "failed" or "downloading";
        _update.Text = status.State == "downloading" ? $"Загрузка обновления · {status.Percent}%"
            : $"Обновить до {status.Version}…";
    }

    public void Exit()
    {
        _exiting = true;
        // Именно Dispose, а не только Visible=false: иначе значок остаётся
        // висеть в области уведомлений до наведения мышью
        _icon.Visible = false;
        _icon.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    public void Dispose()
    {
        _icon.Dispose();
        _drawn?.Dispose();       // рисованные значки — это GDI-хэндлы
    }
}
