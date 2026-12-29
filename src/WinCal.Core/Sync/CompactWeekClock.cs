using WinCal.Core.Model;

namespace WinCal.Core.Sync;

public static partial class CompactWeek
{
    /// <summary>Все расчёты пересечений идут в UTC. Локальные минуты нужны только
    /// для рабочего графика, отрисовки и формирования однозначного черновика.</summary>
    private sealed class DayClock
    {
        private readonly record struct Band(DateTime Utc, int First, int Last)
        {
            public DateTime At(int minute) => Utc.AddMinutes(minute - First);
            public int Floor(DateTime instant) => First + (int)((instant - Utc).Ticks / TimeSpan.TicksPerMinute);
            public int Ceil(DateTime instant) => First + CompactWeek.Minutes((instant - Utc).Ticks);
        }

        private readonly List<Band> _bands = [];
        private readonly bool _validEnd;
        public DateOnly Date { get; }
        public DateTime Start { get; }
        public DateTime End { get; }
        public int Minutes => (int)(End - Start).TotalMinutes;

        public DayClock(DateOnly date, TimeZoneInfo zone)
        {
            Date = date;
            var local = date.ToDateTime(TimeOnly.MinValue);
            var tomorrow = local.AddDays(1);
            Start = Midnight(local, zone);
            End = Midnight(tomorrow, zone);
            _validEnd = !zone.IsInvalidTime(tomorrow) && !zone.IsAmbiguousTime(tomorrow);
            if (Start >= End) return;
            int Minute(DateTime utc) => (int)(TimeZoneInfo.ConvertTimeFromUtc(utc, zone) - local).TotalMinutes;
            var at = Start;
            var first = Minute(at);
            // Два участка времени нужны только в дату перевода часов. Между
            // ними может быть пропуск или повтор, в том числе не на целый час.
            if (Minutes != 1440)
            {
                for (var utc = Start.AddMinutes(1); utc < End; utc = utc.AddMinutes(1))
                {
                    var expected = first + (int)(utc - at).TotalMinutes;
                    var actual = Minute(utc);
                    if (expected == actual) continue;
                    _bands.Add(new(at, first, expected));
                    at = utc;
                    first = actual;
                }
            }
            _bands.Add(new(at, first, first + (int)(End - at).TotalMinutes));
        }

        private static DateTime Midnight(DateTime local, TimeZoneInfo zone)
        {
            while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
            if (!zone.IsAmbiguousTime(local)) return TimeZoneInfo.ConvertTimeToUtc(local, zone);
            // Сутки начинаются с первого вхождения полуночи.
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max()).UtcDateTime;
        }

        public Range Clip(CalEvent e) => new(Later(e.StartUtc, Start), Earlier(e.EndUtc, End));

        public List<Range> Hours(int from, int to) => Merge(_bands
            .Where(b => b.First < to && b.Last > from)
            .Select(b => new Range(b.At(Math.Max(from, b.First)), b.At(Math.Min(to, b.Last)))));

        public WeekSpan[] Display(List<Range> ranges)
        {
            if (ranges.Count == 0) return [];
            if (_bands.Count > 1 && _bands[1].First < _bands[0].Last)
                return RepeatedHour(ranges);
            var result = new List<WeekSpan>(ranges.Count);
            foreach (var range in ranges)
            {
                var first = 1440;
                var last = 0;
                foreach (var band in _bands)
                {
                    var a = Later(range.Start, band.Utc);
                    var b = Earlier(range.End, band.At(band.Last));
                    if (a >= b) continue;
                    first = Math.Min(first, band.Floor(a));
                    last = Math.Max(last, band.Ceil(b));
                }
                if (first < last)
                    result.Add(new(first, last, CompactWeek.Minutes((range.End - range.Start).Ticks)));
            }
            return result.ToArray();
        }

        // При откате с 02:00 на 01:00 десятиминутная встреча с 01:55
        // занимает два края часа, а не все шестьдесят минут между ними.
        // Склеиваем на шкале только совпадающие участки, сохраняя физическое
        // время обеих встреч, если они пришлись на два вхождения одного часа.
        private WeekSpan[] RepeatedHour(List<Range> ranges)
        {
            var parts = new List<(int Start, int End, long Ticks)>();
            foreach (var range in ranges)
                foreach (var band in _bands)
                {
                    var a = Later(range.Start, band.Utc);
                    var b = Earlier(range.End, band.At(band.Last));
                    if (a < b) parts.Add((band.Floor(a), band.Ceil(b), (b - a).Ticks));
                }
            parts.Sort();
            var spans = new List<WeekSpan>();
            var current = parts[0];
            foreach (var piece in parts.Skip(1))
            {
                if (piece.Start > current.End)
                {
                    spans.Add(new(current.Start, current.End, CompactWeek.Minutes(current.Ticks)));
                    current = piece;
                }
                else current = (current.Start, Math.Max(current.End, piece.End), current.Ticks + piece.Ticks);
            }
            spans.Add(new(current.Start, current.End, CompactWeek.Minutes(current.Ticks)));
            return spans.ToArray();
        }

        public WeekSpan[] Slots(List<Range> free)
        {
            var result = new List<WeekSpan>();
            for (var i = 0; i < _bands.Count; i++)
            {
                var band = _bands[i];
                // Форма записи принимает только однозначные локальные часы.
                // Не допускаем ни повторное время, ни окончание в пропущенном часе.
                var first = i == 0 ? band.First : Math.Max(band.First, _bands[i - 1].Last);
                var last = i + 1 < _bands.Count ? Math.Min(band.Last, _bands[i + 1].First) - 1
                    : _validEnd ? band.Last : band.Last - 1;
                foreach (var range in free)
                {
                    var a = Later(range.Start, band.At(first));
                    var b = Earlier(range.End, band.At(last));
                    if (a >= b) continue;
                    var from = (band.Ceil(a) + 14) / 15 * 15;
                    var to = band.Floor(b);
                    if (from < to) result.Add(new(from, to, to - from));
                }
            }
            return result.ToArray();
        }
    }
}
