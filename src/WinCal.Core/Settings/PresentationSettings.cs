using System.Text.Json;
using System.Text.Json.Serialization;
using WinCal.Core.Diagnostics;
using WinCal.Core.Model;

namespace WinCal.Core.Settings;

/// <summary>Состояние показа задаёт Windows. Обычное сохранение настроек из WebView
/// не должно отменять защиту, включённую в трее или клавишами.</summary>
public sealed record PresentationSettings
{
    public const string Normal = "normal", Personal = "personal", Busy = "busy", Maximum = "maximum";
    public string Mode { get; init; } = Normal;
    public string LastMode { get; init; } = Busy;
    public DateTime? UntilUtc { get; init; }
    public bool ProtectPipe { get; init; }
    public string[] MeetingDomains { get; init; } = [];

    [JsonIgnore] public bool Active => Mode != Normal;
    public bool Masks(CalEvent e) => Active && (Mode != Personal || e.Private || e.Source != CalendarSource.Exchange);
    public bool Masks(CalendarInfo c) => Active && (Mode != Personal || c.Source != CalendarSource.Exchange);

    public PresentationSettings Toggle() => Select(Active ? Normal : LastMode, 0, DateTime.UtcNow);

    public PresentationSettings Select(string mode, int minutes, DateTime now)
    {
        if (mode is not (Normal or Personal or Busy or Maximum) || minutes is not (0 or 30 or 60))
            throw new ArgumentException("Недопустимый режим или срок приватности.");
        return this with
        {
            Mode = mode,
            LastMode = mode == Normal ? LastMode : mode,
            UntilUtc = minutes > 0 && mode != Normal ? now.AddMinutes(minutes) : null,
        };
    }

    public PresentationSettings At(DateTime now) => Active && UntilUtc <= now ? Select(Normal, 0, now) : this;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static string FilePath => Path.Combine(SettingsStore.Directory, "presentation.json");

    public static PresentationSettings Load(string? path = null)
    {
        path ??= FilePath;
        try
        {
            var value = JsonSerializer.Deserialize<PresentationSettings>(File.ReadAllText(path), Json);
            if (value is null || value.Mode is not (Normal or Personal or Busy or Maximum)) throw new JsonException();
            return value with
            {
                LastMode = value.LastMode is Personal or Busy or Maximum ? value.LastMode : Busy,
                MeetingDomains = MeetingLinks.NormalizeDomains(value.MeetingDomains ?? []),
            };
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or ArgumentException)
        {
            Log.Error("Не удалось прочитать параметры приватности", ex);
            return new() { Mode = Maximum, LastMode = Maximum, ProtectPipe = true };
        }
    }

    public bool Save(string? path = null)
    {
        path ??= FilePath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
            File.Move(path + ".tmp", path, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("Не удалось сохранить параметры показа", ex);
            return false;
        }
    }
}
