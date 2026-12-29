namespace WinCal.Core.Sources;

/// <summary>
/// У создаваемого в Exchange ряда смещение фиксировано. Проверяем и исходный,
/// и местный часовой пояс, чтобы последующие вхождения не сдвинулись.
/// Исторические правила перехода на летнее время на новые даты не влияют.
/// </summary>
internal static class TransferZone
{
    public static void Check(EventSeries series, TimeZoneInfo zone)
    {
        if (series.Rule is not { } rule || rule.Count == 1) return;
        var first = TimeZoneInfo.ConvertTimeFromUtc(series.StartUtc, zone);
        var end = TimeZoneInfo.ConvertTimeFromUtc(series.EndUtc, zone);
        if (!zone.GetAdjustmentRules().Any(r => r.DateEnd >= first.Date &&
            (r.DaylightDelta != TimeSpan.Zero || r.BaseUtcOffsetDelta != TimeSpan.Zero))) return;

        // Верхняя оценка длительности нужна, чтобы не разворачивать длинные ряды.
        // Между двумя «первыми вторниками месяца» может пройти до пяти недель.
        var days = (rule.Until ?? DateOnly.MaxValue).DayNumber - DateOnly.FromDateTime(first).DayNumber;
        if (rule.Count is > 1 and <= 366 && rule.Interval is > 0 and <= 366)
        {
            var period = rule.Frequency switch
            {
                SeriesFrequency.Daily => 1,
                SeriesFrequency.Weekly => 7,
                SeriesFrequency.Monthly => rule.WeekIndex is null ? 31 : 35,
                _ => rule.WeekIndex is null ? 366 : 371,
            };
            days = Math.Min(days, (rule.Count.Value - 1) * rule.Interval * period);
        }

        var offset = zone.GetUtcOffset(series.StartUtc);
        bool Stable(DateTime time) => !zone.IsInvalidTime(time) && !zone.IsAmbiguousTime(time)
            && zone.GetUtcOffset(time) == offset;
        if (days is >= 0 and <= 366)
        {
            var day = 0;
            while (day <= days && Stable(first.AddDays(day)) && Stable(end.AddDays(day))) day++;
            if (day > days) return;
        }
        throw new InvalidOperationException("При переносе ряда нельзя гарантировать время после перевода часов");
    }
}
