using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal;

/// <summary>Статус для WebView. В сообщении нет адресов, идентификаторов и
/// текста исключений провайдера. Политику показа применяем до сериализации.</summary>
internal static class SyncDiagnostics
{
    private sealed record Source(string Group, DateOnly ShownDate)
    {
        public DateTime? LastAttemptUtc { get; init; }
        public DateTime? NextAttemptUtc { get; init; }
        public DateTime? PausedUntilUtc { get; init; }
        public DateTime? LastSuccessUtc { get; init; }
        public DateTime? LastSuccessStartedUtc { get; init; }
        public DateTime? DaySuccessUtc { get; init; }
        public DateTime? FullSuccessUtc { get; init; }
        public DateTime? FullSuccessStartedUtc => Full?.StartedUtc;
        public SyncWindow? Full { get; init; }
        public SyncWindow? Near { get; init; }
        public SyncAttempt? Current { get; init; }
        public bool Loading { get; init; }
        public bool PartialDay { get; init; }
        public bool Failed { get; init; }
        public bool AuthFailed { get; init; }
        public string? Problem { get; init; }
        public IReadOnlyList<object>? Calendars { get; init; }
    }

    public static object Describe(SyncService sync, CalendarSnapshot? snapshot, string mode, DateTime? shownDate = null)
    {
        var day = DateOnly.FromDateTime(shownDate ?? DateTime.Today);
        var statuses = sync.Describe(snapshot, day);
        var numbers = snapshot?.Calendars.Select((c, i) => (c.Id, Number: i + 1))
            .ToDictionary(c => c.Id, c => c.Number);
        var next = numbers?.Count ?? 0;
        var sources = statuses.Select(s =>
        {
            var p = s.Progress;
            var auth = p.PausedUntilUtc is not null || s.Failure?.AuthFailed == true;
            var mask = mode != PresentationSettings.Normal &&
                (mode != PresentationSettings.Personal || p.Source != CalendarSource.Exchange);
            return new Source(p.Source.DisplayName(), day)
            {
                LastAttemptUtc = p.LastAttemptUtc,
                NextAttemptUtc = p.NextAttemptUtc,
                PausedUntilUtc = p.PausedUntilUtc,
                LastSuccessUtc = snapshot?.LastSuccessUtc.TryGetValue(p.Source, out var latest) == true ? latest : null,
                FullSuccessUtc = snapshot?.LastFullSuccessUtc.TryGetValue(p.Source, out var full) == true ? full : null,
                LastSuccessStartedUtc = s.LastRead?.StartedUtc,
                DaySuccessUtc = s.Day?.SuccessUtc,
                PartialDay = s.PartialDay,
                Full = s.Full,
                Near = s.Near,
                Current = p.Current,
                Loading = p.Current is not null,
                Failed = auth || s.Failure is not null,
                AuthFailed = auth,
                Problem = s.Failure?.Problem.ToString(),
                Calendars = s.Calendars.Select(c =>
                {
                    var calendar = c.Calendar;
                    var rights = calendar.EffectiveRights;
                    var number = numbers?.TryGetValue(calendar.Id, out var i) == true ? i : ++next;
                    return (object)new
                    {
                        name = !mask ? calendar.Name : $"Календарь {number}",
                        number,
                        rightsKnown = rights is not null,
                        canCreate = rights?.CanCreate ?? calendar.CanCreate,
                        canEdit = rights?.CanEdit ?? calendar.CanEdit,
                        canDelete = rights?.CanDelete ?? calendar.CanDelete,
                        c.Count, c.DayCount, c.Failed,
                    };
                }).ToArray(),
            };
        }).ToArray();

        if (mode == PresentationSettings.Maximum && sources.Length > 0) sources = [Combine(sources)];
        return new { sources };
    }

    // В максимальном режиме видна одна сводка. Успех подтверждён только
    // при чтении каждого источника. У диапазонов оставляем общую часть.
    private static Source Combine(Source[] sources)
    {
        DateTime? Common(Func<Source, DateTime?> time) => sources.All(s => time(s).HasValue) ? sources.Min(time) : null;
        SyncWindow? Intersection(Func<Source, SyncWindow?> window)
        {
            var all = sources.Select(window).OfType<SyncWindow>().ToArray();
            if (all.Length != sources.Length) return null;
            var from = all.Max(w => w.FromUtc);
            var to = all.Min(w => w.ToUtc);
            return to <= from ? null : new(all.Min(w => w.StartedUtc), all.Min(w => w.SuccessUtc), from, to);
        }

        return new Source("Календари", sources[0].ShownDate)
        {
            LastAttemptUtc = sources.Max(s => s.LastAttemptUtc),
            NextAttemptUtc = sources.Min(s => s.NextAttemptUtc),
            PausedUntilUtc = sources.Max(s => s.PausedUntilUtc),
            LastSuccessUtc = Common(s => s.LastSuccessUtc),
            FullSuccessUtc = Common(s => s.FullSuccessUtc),
            LastSuccessStartedUtc = Common(s => s.LastSuccessStartedUtc),
            DaySuccessUtc = Common(s => s.DaySuccessUtc),
            PartialDay = sources.Any(s => s.PartialDay),
            Full = Intersection(s => s.Full),
            Near = Intersection(s => s.Near),
            Loading = sources.Any(s => s.Loading),
            Failed = sources.Any(s => s.Failed),
            AuthFailed = sources.Any(s => s.AuthFailed),
            Problem = sources.Any(s => s.Problem == nameof(ReadProblem.Incomplete)) ? nameof(ReadProblem.Incomplete) : null,
        };
    }
}
