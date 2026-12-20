using System.IO;
using System.Text;

using WinCal.Core.Settings;

namespace WinCal.Core.Diagnostics;

/// <summary>
/// Журнал приложения. Пароли сюда не попадают никогда, адрес сервера — только
/// в отладочных записях, которых по умолчанию нет.
/// </summary>
public enum LogLevel
{
    Debug,
    Info,
    Warning,
    Error,
}

public static class Log
{
    private static readonly Lock Gate = new();
    private static readonly string Path_ = Path.Combine(SettingsStore.Directory, "wincal.log");

    /// <summary>
    /// Ёмкость журнала: четыре файла по восемь мегабайт. Прежние два мегабайта
    /// с одним архивом рассчитаны на уровень Info; на Debug такой журнал
    /// затирает сам себя за сутки, а разбирать приходится несколько дней.
    /// </summary>
    private const long MaxBytes = 8 * 1024 * 1024;
    private const int Archives = 3;

    /// <summary>
    /// Порог записи. Задаётся при старте из настроек; по умолчанию пишем всё
    /// от Info — отладочные подробности включаются вручную, когда что-то
    /// разбираем.
    /// </summary>
    public static LogLevel MinLevel { get; set; } = LogLevel.Info;

    /// <summary>Разобрать значение вида INFO или DEBUG. Неизвестное — Info.</summary>
    public static LogLevel ParseLevel(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "DEBUG" => LogLevel.Debug,
        "WARN" or "WARNING" => LogLevel.Warning,
        "ERROR" => LogLevel.Error,
        _ => LogLevel.Info,
    };

    public static void Debug(string message) => Write(LogLevel.Debug, "DEBUG", message);
    public static void Info(string message) => Write(LogLevel.Info, "INFO ", message);
    public static void Warn(string message) => Write(LogLevel.Warning, "WARN ", message);

    public static void Error(string message, Exception? e = null) =>
        Write(LogLevel.Error, "ERROR", e is null ? message : $"{message}: {e.GetType().Name}: {e.Message}");

    private static void Write(LogLevel level, string label, string message)
    {
        if (level < MinLevel) return;

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(SettingsStore.Directory);

                // Ротация по размеру: журнал не должен расти бесконечно
                if (File.Exists(Path_) && new FileInfo(Path_).Length > MaxBytes)
                    Rotate();

                File.AppendAllText(Path_,
                    $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {label} {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Журнал не должен ронять приложение
        }
    }

    /// <summary>Сдвигаем архивы: .2 становится .3, .1 становится .2, самый старый уходит.</summary>
    private static void Rotate()
    {
        var oldest = $"{Path_}.{Archives}";
        if (File.Exists(oldest)) File.Delete(oldest);

        for (var i = Archives - 1; i >= 1; i--)
        {
            var from = $"{Path_}.{i}";
            if (File.Exists(from)) File.Move(from, $"{Path_}.{i + 1}", overwrite: true);
        }

        File.Move(Path_, $"{Path_}.1", overwrite: true);
    }
}
