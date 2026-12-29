namespace WinCal.Core.Model;

// Контакты iCloud из одного VEVENT разделяют все его вхождения.
internal sealed record SearchPeople(string? Organizer, string? Address, string Attendees);

/// <summary>Индекс одного снимка в памяти. После построения не изменяется,
/// поэтому новый запрос можно начинать до завершения отменённого.</summary>
public sealed class CalendarSearchIndex
{
    public const int MaxQueryLength = 256;

    [Flags]
    public enum Field { None = 0, Subject = 1, Organizer = 2, Attendees = 4, Location = 8, Body = 16, Calendar = 32 }

    public sealed record Hit(string Id, string CalendarId, string Subject, DateTime StartUtc,
        DateTime EndUtc, bool AllDay, string? Organizer, Field MatchedFields);
    public sealed record Page(int Total, IReadOnlyList<Hit> Items);

    private readonly record struct Entry(CalEvent Item, int Subject, int Organizer, int Attendees,
        int Location, int Body, int Calendar, string? DisplayOrganizer);

    private readonly Entry[] _entries;
    private readonly List<string> _texts = [""];

    private static string Normalize(string value) => value.ToUpperInvariant().Replace('Ё', 'Е');

    public CalendarSearchIndex(IReadOnlyList<CalendarInfo> calendars,
        IReadOnlyList<CalEvent> events, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Индексируем каждую строку один раз, даже если описание, состав
        // встречи или имя календаря встречаются в сотнях вхождений.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        int Text(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            if (ids.TryGetValue(value, out var saved)) return saved;
            var id = _texts.Count;
            _texts.Add(Normalize(value));
            ids.Add(value, id);
            return id;
        }

        var names = calendars.ToDictionary(c => (c.Source, c.Id), c => Text(c.Name));
        _entries = new Entry[events.Count];
        var i = 0;
        foreach (var e in events.OrderBy(e => e.StartUtc))
        {
            ct.ThrowIfCancellationRequested();
            var name = e.SearchPeople?.Organizer ?? e.OrganizerName;
            var email = e.SearchPeople?.Address ?? e.OrganizerEmail;
            var organizer = string.IsNullOrWhiteSpace(name) ? email : name;
            var contacts = e.SearchPeople?.Attendees;
            if (contacts == null && e.Attendees.Count > 0)
            {
                var people = new System.Text.StringBuilder();
                foreach (var a in e.Attendees)
                    people.AppendLine(a.Name).AppendLine(a.Email);
                contacts = people.ToString();
            }

            // Разделители не дают совпасть концу одного имени с началом другого.
            var owner = email == null || organizer == email ? organizer : $"{organizer}\n{email}";
            _entries[i++] = new(e, Text(e.Subject), Text(owner), Text(contacts),
                Text(e.Location), Text(e.SearchBody ?? e.Body),
                names.GetValueOrDefault((e.Source, e.CalendarId)), organizer);
        }
    }

    /// <summary>Все слова обязательны, но могут находиться в разных полях.
    /// Возвращаем только первые limit карточек, число совпадений считаем целиком.</summary>
    public Page Find(string query, string filter, DateTime nowUtc, IReadOnlySet<string>? excluded,
        int limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (query.Length > MaxQueryLength) throw new ArgumentOutOfRangeException(nameof(query));
        if (limit <= 0) throw new ArgumentOutOfRangeException(nameof(limit));
        if (filter is not ("all" or "upcoming" or "past")) throw new ArgumentOutOfRangeException(nameof(filter));
        var words = Normalize(query).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).OrderByDescending(w => w.Length).ToArray();
        if (words.Length == 0) return new(0, []);

        var candidates = new int[_entries.Length];
        var matched = new Field[_entries.Length];
        var count = 0;
        for (var i = 0; i < _entries.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = _entries[i].Item;
            if (excluded?.Contains(item.CalendarId) == true ||
                (item.EndUtc > nowUtc ? filter == "past" : filter == "upcoming")) continue;
            candidates[count++] = i;
        }

        // Для каждого слова +номер означает, что оно найдено в строке,
        // -номер — не найдено. Повторы не требуют повторного просмотра текста.
        var checkedWord = new int[_texts.Count];
        for (var number = 1; number <= words.Length && count > 0; number++)
        {
            bool Contains(int id)
            {
                if (id == 0) return false;
                ref var result = ref checkedWord[id];
                if (Math.Abs(result) != number)
                    result = _texts[id].Contains(words[number - 1], StringComparison.Ordinal) ? number : -number;
                return result == number;
            }

            var kept = 0;
            for (var i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var index = candidates[i];
                ref readonly var row = ref _entries[index];
                var fields = Field.None;
                if (Contains(row.Subject)) fields |= Field.Subject;
                if (Contains(row.Organizer)) fields |= Field.Organizer;
                if (Contains(row.Attendees)) fields |= Field.Attendees;
                if (Contains(row.Location)) fields |= Field.Location;
                if (Contains(row.Body)) fields |= Field.Body;
                if (Contains(row.Calendar)) fields |= Field.Calendar;
                if (fields == Field.None) continue;
                matched[index] |= fields;
                candidates[kept++] = index;
            }
            count = kept;
        }

        var items = new List<Hit>(Math.Min(count, limit));
        void Add(int index, bool past)
        {
            ct.ThrowIfCancellationRequested();
            ref readonly var row = ref _entries[index];
            var e = row.Item;
            if ((e.EndUtc <= nowUtc) != past) return;
            items.Add(new(e.Key, e.CalendarId, e.Subject, e.StartUtc, e.EndUtc, e.AllDay,
                row.DisplayOrganizer, matched[index]));
        }

        if (filter != "past")
            for (var i = 0; i < count && items.Count < limit; i++) Add(candidates[i], false);
        if (filter != "upcoming")
            for (var i = count - 1; i >= 0 && items.Count < limit; i--) Add(candidates[i], true);
        return new(count, items);
    }
}
