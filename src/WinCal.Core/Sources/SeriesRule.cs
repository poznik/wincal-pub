using System.Globalization;

namespace WinCal.Core.Sources;

public enum SeriesFrequency
{
    Daily,
    Weekly,
    Monthly,
    Yearly,
}

/// <summary>
/// Правило повтора в виде, общем для Exchange и iCloud. Нужно только переносу
/// ряда между ними: у одного правило лежит объектом EWS, у другого — строкой
/// RRULE, и напрямую они друг в друга не переводятся.
///
/// Понимает ровно то, что одинаково значит в обоих источниках. Всё остальное —
/// отказ с объяснением: молча упростить правило значило бы получить в новом
/// календаре другой ряд.
/// </summary>
public sealed record SeriesRule
{
    private const string Unsupported =
        "Такое правило повтора между Exchange и iCloud не переносится";

    public required SeriesFrequency Frequency { get; init; }
    public int Interval { get; init; } = 1;
    public DayOfWeek WeekStart { get; init; } = DayOfWeek.Monday;

    /// <summary>Дни недели: у недельного ряда — все, у «второго вторника» — один.</summary>
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];

    /// <summary>Какая по счёту неделя месяца: 1–4 или −1 для последней.</summary>
    public int? WeekIndex { get; init; }

    public int? DayOfMonth { get; init; }
    public int? Month { get; init; }

    public int? Count { get; init; }

    /// <summary>Последний день ряда по местному календарю, включительно.</summary>
    public DateOnly? Until { get; init; }

    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>
    /// Разобрать RRULE. Начало ряда нужно потому, что правило вправе о нём
    /// молчать: «каждый месяц» без числа значит «в то же число, что и первое».
    /// </summary>
    public static SeriesRule Parse(string rrule, DateTime startLocal)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in rrule.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = piece.IndexOf('=');
            if (eq <= 0) throw new NotSupportedException(Unsupported);
            if (eq == piece.Length - 1 || !parts.TryAdd(piece[..eq], piece[(eq + 1)..]))
                throw new NotSupportedException(Unsupported);
        }

        string? Take(string name) => parts.Remove(name, out var value) ? value : null;
        static int Number(string text) =>
            int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                ? n : throw new NotSupportedException(Unsupported);

        var frequency = Take("FREQ")?.ToUpperInvariant() switch
        {
            "DAILY" => SeriesFrequency.Daily,
            "WEEKLY" => SeriesFrequency.Weekly,
            "MONTHLY" => SeriesFrequency.Monthly,
            "YEARLY" => SeriesFrequency.Yearly,
            _ => throw new NotSupportedException(Unsupported),
        };
        var interval = Take("INTERVAL") is { } i ? Number(i) : 1;
        int? count = Take("COUNT") is { } c ? Number(c) : null;
        var until = Take("UNTIL") is { } u ? ParseUntil(u, startLocal) : (DateOnly?)null;
        if (count.HasValue && until.HasValue || until < DateOnly.FromDateTime(startLocal))
            throw new NotSupportedException(Unsupported);
        var weekStart = Array.IndexOf(DayCodes, Take("WKST")?.ToUpperInvariant() ?? "MO");
        if (weekStart < 0) throw new NotSupportedException(Unsupported);

        var days = new List<DayOfWeek>();
        int? weekIndex = null;
        foreach (var code in (Take("BYDAY") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (code.Length < 2) throw new NotSupportedException(Unsupported);
            var day = Array.IndexOf(DayCodes, code[^2..].ToUpperInvariant());
            if (day < 0) throw new NotSupportedException(Unsupported);
            days.Add((DayOfWeek)day);
            if (code.Length > 2) weekIndex = Number(code[..^2]);
        }
        // Apple пишет «второй вторник» и так: BYDAY=TU;BYSETPOS=2
        if (Take("BYSETPOS") is { } position)
        {
            // Выбор позиции в наборе нескольких дней нельзя выразить списком дней EWS.
            if (days.Count != 1 || weekIndex is not null) throw new NotSupportedException(Unsupported);
            weekIndex = Number(position);
        }

        int? monthDay = Take("BYMONTHDAY") is { } d ? Number(d) : null;
        int? month = Take("BYMONTH") is { } m ? Number(m) : null;

        if (parts.Count > 0 || interval < 1 || count < 1) throw new NotSupportedException(Unsupported);
        var relative = weekIndex is not null;
        if (relative && (days.Count != 1 || weekIndex is not (1 or 2 or 3 or 4 or -1)))
            throw new NotSupportedException(Unsupported);

        var rule = new SeriesRule { Frequency = frequency, Interval = interval, Count = count, Until = until };
        switch (frequency)
        {
            case SeriesFrequency.Daily:
                if (monthDay is not null || month is not null || relative) throw new NotSupportedException(Unsupported);
                if (days.Count == 0) return rule;
                // «Каждый день по будням» — по сути недельный ряд
                if (interval != 1) throw new NotSupportedException(Unsupported);
                return rule with { Frequency = SeriesFrequency.Weekly, Days = days };

            case SeriesFrequency.Weekly:
                if (monthDay is not null || month is not null || relative) throw new NotSupportedException(Unsupported);
                return rule with { Days = days.Count > 0 ? days : [startLocal.DayOfWeek],
                    WeekStart = (DayOfWeek)weekStart };

            case SeriesFrequency.Monthly:
                if (month is not null) throw new NotSupportedException(Unsupported);
                break;

            default:
                if (interval != 1) throw new NotSupportedException(Unsupported);
                rule = rule with { Month = month ?? startLocal.Month };
                break;
        }

        if (relative)
        {
            if (monthDay is not null) throw new NotSupportedException(Unsupported);
            return rule with { Days = days, WeekIndex = weekIndex };
        }
        if (days.Count > 0) throw new NotSupportedException(Unsupported);
        return (rule with { DayOfMonth = monthDay ?? startLocal.Day }).Checked();
    }

    /// <summary>
    /// Числа после 28-го источники понимают по-разному: Exchange в коротком
    /// месяце берёт последний день, iCloud такой месяц пропускает.
    /// </summary>
    internal SeriesRule Checked() =>
        DayOfMonth is < 1 or > 28 || Month is < 1 or > 12 || Interval < 1
            ? throw new NotSupportedException(Unsupported)
            : this;

    internal string Description()
    {
        static string Day(DayOfWeek day) => CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat.GetAbbreviatedDayName(day);
        var text = Frequency switch
        {
            SeriesFrequency.Daily => Interval == 1 ? "Ежедневно" : $"Раз в {Interval} дн.",
            SeriesFrequency.Weekly => (Interval == 1 ? "Еженедельно" : $"Раз в {Interval} нед.")
                + ", " + string.Join(", ", Days.Select(Day)),
            SeriesFrequency.Monthly => Interval == 1 ? "Ежемесячно" : $"Раз в {Interval} мес.",
            _ => "Ежегодно, " + CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat.GetMonthName(Month!.Value),
        };
        if (WeekIndex is { } week)
            text += ", " + Day(Days[0]) + (week == -1 ? " (последний)" : $" (№ {week})");
        if (DayOfMonth is { } date) text += $", {date}-го числа";
        return text + (Count is { } count ? $" · всего {count}" :
            Until is { } last ? $" · по {last:dd.MM.yyyy}" : " · без окончания");
    }

    private static DateOnly ParseUntil(string value, DateTime startLocal)
    {
        if (DateOnly.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)) return date;
        var zulu = value.EndsWith('Z');
        if (!DateTime.TryParseExact(value, zulu ? "yyyyMMdd'T'HHmmss'Z'" : "yyyyMMdd'T'HHmmss",
                CultureInfo.InvariantCulture, zulu ? DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal
                    : DateTimeStyles.None, out var stamp))
            throw new NotSupportedException(Unsupported);
        var local = zulu ? stamp.ToLocalTime() : stamp;
        // EWS включает день целиком. Если граница раньше начала, этот день уже не входит.
        return DateOnly.FromDateTime(local.TimeOfDay < startLocal.TimeOfDay ? local.AddDays(-1) : local);
    }

    public string ToRRule()
    {
        var parts = new List<string> { $"FREQ={Frequency.ToString().ToUpperInvariant()}" };
        if (Interval > 1) parts.Add($"INTERVAL={Interval}");
        if (Frequency == SeriesFrequency.Weekly && WeekStart != DayOfWeek.Monday)
            parts.Add($"WKST={DayCodes[(int)WeekStart]}");
        if (Month is not null) parts.Add($"BYMONTH={Month}");
        if (DayOfMonth is not null) parts.Add($"BYMONTHDAY={DayOfMonth}");
        if (Days.Count > 0)
            parts.Add("BYDAY=" + string.Join(',', Days.Select(d => $"{WeekIndex}{DayCodes[(int)d]}")));
        if (Count is not null) parts.Add($"COUNT={Count}");
        if (Until is { } last)
        {
            // Граница включительная: берём последнюю секунду местного дня
            var end = last.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Local).ToUniversalTime();
            parts.Add($"UNTIL={end:yyyyMMdd'T'HHmmss'Z'}");
        }
        return string.Join(';', parts);
    }
}

/// <summary>Полная запись для переноса. У одиночной встречи нет правила повтора.</summary>
public sealed record EventSeries
{
    public required string Subject { get; init; }

    /// <summary>Первое вхождение ряда.</summary>
    public required DateTime StartUtc { get; init; }
    public required DateTime EndUtc { get; init; }

    public string? Location { get; init; }
    public string? Body { get; init; }

    public SeriesRule? Rule { get; init; }
    public bool Private { get; init; }
    public bool Free { get; init; }
    public string? Revision { get; init; }
    internal string? SourceZone { get; init; }

    /// <summary>Начала вхождений, удалённых из ряда.</summary>
    public IReadOnlyList<DateTime> DeletedUtc { get; init; } = [];

    /// <summary>
    /// Напоминания ряда в минутах до начала. Переезжают вместе с рядом: от
    /// них зависит, придёт ли уведомление.
    /// </summary>
    public IReadOnlyList<int> Reminders { get; init; } = [];
}
