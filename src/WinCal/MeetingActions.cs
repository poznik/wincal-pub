using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;

namespace WinCal;

internal sealed record LinkRequest(string Id, string? Revision, string Url);

/// <summary>Для выбора и для открытия используем последнюю версию встречи.</summary>
internal static class MeetingActions
{
    internal static MeetingLink[] Calls(CalEvent item, PresentationSettings privacy) =>
        privacy.Masks(item) ? [] : MeetingLinks.Resolve(item, privacy.MeetingDomains)
            .Where(l => l.Service != null).ToArray();

    internal static string? VerifiedUrl(CalendarSnapshot? snapshot, PresentationSettings privacy, LinkRequest choice)
    {
        if (snapshot == null || string.IsNullOrEmpty(choice.Id) || string.IsNullOrEmpty(choice.Url)) return null;
        var found = snapshot.Events.Where(e => e.Key == choice.Id).Take(2).ToList();
        if (found.Count != 1 || privacy.Masks(found[0]) || choice.Revision != found[0].Revision) return null;
        return MeetingLinks.Resolve(found[0], privacy.MeetingDomains).FirstOrDefault(l => l.Url == choice.Url)?.Url;
    }

    // Уведомление могло остаться в центре уведомлений после переноса встречи.
    // Не подменяем адрес, на котором пользователь нажал «Подключиться».
    internal static bool CanJoinAlert(CalEvent item, MeetingAlert.Content shown, PresentationSettings privacy, DateTime now)
    {
        if (!shown.CanJoin || item.Private || item.Revision != shown.Revision || item.AllDay ||
            item.MyResponse == ResponseKind.Declined || item.EndUtc <= now) return false;
        var current = Calls(item, privacy);
        return current.Length == 1 ? current[0].Url == shown.JoinUrl : current.Length > 1;
    }

    internal static CalEvent[] Candidates(CalendarSnapshot? snapshot, PresentationSettings privacy,
        UiSettings settings, DateTime now)
    {
        if (snapshot == null) return [];
        var limit = now.AddMinutes(10);
        var eligible = snapshot.Events.Where(e => e.EndUtc > now && e.StartUtc <= limit &&
            !e.AllDay && e.MyResponse != ResponseKind.Declined && !privacy.Masks(e) &&
            !settings.Hidden.Contains(e.CalendarId) &&
            (!settings.SecondMonitor || !settings.FilterMonitorCalendars || settings.MonitorCalendarIds.Contains(e.CalendarId)) &&
            !snapshot.Failures.Any(f => f.Source == e.Source) &&
            snapshot.LastSuccessUtc.TryGetValue(e.Source, out var time) && now - time <= TimeSpan.FromMinutes(3) &&
            Calls(e, privacy).Length > 0).OrderBy(e => e.StartUtc).ToArray();
        if (eligible.Length == 0) return [];
        return eligible[0].StartUtc <= now ? eligible.Where(e => e.StartUtc <= now).ToArray()
            : eligible.Where(e => e.StartUtc == eligible[0].StartUtc).ToArray();
    }
}
