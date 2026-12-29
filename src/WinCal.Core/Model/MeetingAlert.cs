using System.Globalization;
using System.Text;
using WinCal.Core.Settings;

namespace WinCal.Core.Model;

/// <summary>Содержимое уведомления и общий ключ для одинаковых напоминаний.</summary>
public static class MeetingAlert
{
    public sealed record Content(string Heading, string Subject, string When,
        bool CanJoin, bool CanRemind, bool CanSnooze, string JoinLabel = "Подключиться",
        string? Domain = null, string? Revision = null, string? JoinUrl = null)
    {
        public string TimeAndDomain => Domain is null ? When : $"{When} · {Domain}";
    }

    // У карточки WinCal и системного уведомления одни и те же действия.
    public static Content Describe(CalEvent e, int minutes, DateTime now, bool hasStart,
        PresentationSettings? privacy = null)
    {
        var start = e.StartUtc.ToLocalTime();
        var end = e.EndUtc.ToLocalTime();
        var date = start.Date == now.ToLocalTime().Date ? "" : start.ToString("d MMMM, ", Russian);
        var endDate = end.Date == start.Date ? "" : end.ToString("d MMMM, ", Russian);
        var masked = privacy?.Masks(e) == true;
        var hidden = e.Private || masked;
        var links = hidden || privacy == null ? [] : MeetingLinks.Resolve(e, privacy.MeetingDomains)
            .Where(l => l.Service is not null).ToArray();
        return new Content(Title(minutes), hidden ? "Занято" : e.Subject, $"{date}{start:HH:mm} — {endDate}{end:HH:mm}",
            !hidden && (privacy == null ? !string.IsNullOrWhiteSpace(e.JoinUrl) : links.Length > 0),
            !masked && e.StartUtc > now && !hasStart && !e.Reminders.Contains(0),
            !masked && now.AddMinutes(5) < e.EndUtc,
            links.Length switch
            {
                0 => "Подключиться",
                1 => "Подключиться · " + links[0].Service,
                _ => "Выбрать ссылку…",
            },
            links.Length == 1 ? links[0].Domain : null, hidden ? null : e.Revision,
            links.Length == 1 ? links[0].Url : null);
    }

    public static int Minutes(CalEvent e, DateTime due) =>
        (int)Math.Round((e.StartUtc - due).TotalMinutes, MidpointRounding.AwayFromZero);

    public static string Key(CalEvent e, int minutes) =>
        minutes == 0 ? e.Key : $"{e.Key}|{minutes}";

    /// <summary>Заголовок уведомления: сколько осталось до начала.</summary>
    internal static string Title(int minutes) => minutes switch
    {
        0 => "Начинается встреча",
        > 0 => $"Встреча через {Span(minutes)}",
        _ => $"Встреча идёт {Span(-minutes)}",
    };

    /// <summary>«15 мин», «1 ч 30 мин», «2 дня».</summary>
    internal static string Span(int minutes)
    {
        if (minutes >= 1440 && minutes % 1440 == 0)
        {
            var days = minutes / 1440;
            var word = (days % 10, days % 100) switch
            {
                (1, not 11) => "день",
                (2 or 3 or 4, not (12 or 13 or 14)) => "дня",
                _ => "дней",
            };
            return $"{days} {word}";
        }
        if (minutes < 60) return $"{minutes} мин";
        return minutes % 60 == 0 ? $"{minutes / 60} ч" : $"{minutes / 60} ч {minutes % 60} мин";
    }

    public static string Xml(CalEvent e, int minutes, DateTime now, bool hasStart,
        PresentationSettings? privacy = null)
    {
        // Ответов на приглашение здесь нет намеренно. Уведомление приходит к
        // началу встречи, когда отвечать уже поздно, а «Отклонить» рядом с
        // «Подключиться» — это одно неверное нажатие до того, как Exchange
        // уберёт встречу из календаря. Отвечают в окне, там есть подтверждение.
        var content = Describe(e, minutes, now, hasStart, privacy);
        var actions = new StringBuilder();
        if (content.CanJoin)
            actions.Append($"""<action content="{Escape(content.JoinLabel)}" arguments="join" activationType="foreground"/>""");

        if (content.CanRemind)
            actions.Append("""<action content="Напомнить в начале" arguments="start" activationType="foreground"/>""");
        if (content.CanSnooze)
            actions.Append("""<action content="Отложить на 5 мин" arguments="later" activationType="foreground"/>""");

        // Системное действие: закрывает плашку, даже не поднимая приложение
        actions.Append("""<action content="Закрыть" arguments="dismiss" activationType="system"/>""");

        return $"""
            <toast activationType="foreground" launch="open" scenario="reminder">
              <visual><binding template="ToastGeneric">
                <text>{content.Heading}</text>
                <text>{Escape(content.Subject)}</text>
                <text placement="attribution">{Escape(content.TimeAndDomain)}</text>
              </binding></visual>
              <actions>{actions}</actions>
            </toast>
            """;
    }

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}
