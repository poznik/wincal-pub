using WinCal.Core.Model;
using WinCal.Core.Sync;

namespace WinCal.Core.Tests;

/// <summary>
/// Слияние узкого опроса с полным снимком. Здесь легко получить пустой день
/// или потерянные события, а заметно это будет только глазами.
/// </summary>
public class SnapshotMergeTests
{
    private static readonly DateTime Now = new(2026, 7, 29, 12, 0, 0, DateTimeKind.Utc);

    private static CalEvent Event(string id, DateTime start, int minutes = 30) => new()
    {
        Source = CalendarSource.Exchange,
        CalendarId = "cal",
        ExternalId = id,
        Subject = id,
        StartUtc = start,
        EndUtc = start.AddMinutes(minutes),
    };

    private static CalendarSnapshot Snapshot(IEnumerable<CalEvent> events,
                                             IEnumerable<SourceFailure>? failures = null) =>
        new([new CalendarInfo { Id = "cal", Source = CalendarSource.Exchange, Name = "Calendar", Color = "#fff" }],
            events.ToList(), Now, failures?.ToList() ?? []);

    [Fact]
    public void При_сбое_время_последнего_успеха_остаётся_у_своего_источника()
    {
        var previous = Snapshot([]) with
        {
            LastSuccessUtc = System.Collections.Immutable.ImmutableDictionary<CalendarSource, DateTime>
                .Empty.Add(CalendarSource.ICloud, Now.AddMinutes(-5)),
        };
        var failure = Snapshot([], [new SourceFailure(CalendarSource.ICloud, "Сбой", false)]);
        var merged = SnapshotMerge.Apply(previous, failure, Now.AddDays(-1), Now.AddDays(2));
        Assert.Equal(Now.AddMinutes(-5), merged.LastSuccessUtc[CalendarSource.ICloud]);
    }

    [Fact]
    public void Перенос_с_дальней_даты_не_оставляет_копию_и_не_удаляет_соседние_повторы()
    {
        var before = Snapshot([Event("1", Now.AddDays(10)), Event("2", Now.AddDays(10)) with { Recurring = true }]);
        var after = Snapshot([Event("1", Now), Event("2", Now) with { Recurring = true }]);

        var merged = SnapshotMerge.Apply(before, after, Now.AddDays(-1), Now.AddDays(2));
        Assert.Equal(Now, Assert.Single(merged.Events, e => e.ExternalId == "1").StartUtc);
        Assert.Equal(2, merged.Events.Count(e => e.ExternalId == "2"));
    }

    [Fact]
    public void Повтор_на_границе_не_дублируется_при_повторном_ответе()
    {
        var occurrence = Event("ряд", Now.AddMinutes(-30)) with { Recurring = true };
        var previous = Snapshot([occurrence]);
        var fresh = Snapshot([occurrence with { Subject = "После правки" }]);
        for (var i = 0; i < 5; i++)
            previous = SnapshotMerge.Apply(previous, fresh, Now, Now.AddDays(2));
        Assert.Equal("После правки", Assert.Single(previous.Events).Subject);
    }

    [Fact]
    public void События_внутри_окна_заменяются_свежими()
    {
        var full = Snapshot([
            Event("вне-до", Now.AddDays(-5)),
            Event("внутри-старое", Now.AddHours(2)),
            Event("вне-после", Now.AddDays(10)),
        ]);
        var fresh = Snapshot([Event("внутри-новое", Now.AddHours(3))]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));
        var ids = merged.Events.Select(e => e.ExternalId).ToList();

        Assert.Contains("вне-до", ids);
        Assert.Contains("вне-после", ids);
        Assert.Contains("внутри-новое", ids);
        Assert.DoesNotContain("внутри-старое", ids);        // заменено, а не задвоено
    }

    [Fact]
    public void События_за_окном_остаются_нетронутыми()
    {
        var full = Snapshot([Event("далёкое", Now.AddDays(40))]);
        var fresh = Snapshot([]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));

        Assert.Single(merged.Events);
        Assert.Equal("далёкое", merged.Events[0].ExternalId);
    }

    [Fact]
    public void Пустое_окно_очищает_только_своё_окно()
    {
        // Встречу отменили — свежий опрос вернул пусто, и в окне её быть не должно
        var full = Snapshot([Event("отменённая", Now.AddHours(2)), Event("далёкая", Now.AddDays(30))]);
        var fresh = Snapshot([]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));

        Assert.Single(merged.Events);
        Assert.Equal("далёкая", merged.Events[0].ExternalId);
    }

    [Fact]
    public void Сбой_узкого_опроса_сохраняет_прежние_события()
    {
        // Иначе один сетевой сбой показывал бы пустой день как «встреч нет»
        var full = Snapshot([Event("сегодняшняя", Now.AddHours(2))]);
        var fresh = Snapshot([], [new SourceFailure(CalendarSource.Exchange, "нет сети", AuthFailed: false)]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));

        Assert.Single(merged.Events);
        Assert.Equal("сегодняшняя", merged.Events[0].ExternalId);
        Assert.True(merged.Partial);                        // но об отказе сообщаем
    }

    [Fact]
    public void События_остаются_упорядоченными_по_времени()
    {
        var full = Snapshot([Event("поздняя", Now.AddDays(5)), Event("ранняя", Now.AddDays(-5))]);
        var fresh = Snapshot([Event("средняя", Now.AddHours(1))]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));

        Assert.Equal(["ранняя", "средняя", "поздняя"],
                     merged.Events.Select(e => e.ExternalId));
    }

    private static readonly CalendarInfo ExchangeCalendar =
        new() { Id = "cal", Source = CalendarSource.Exchange, Name = "Calendar", Color = "#fff" };

    private static readonly CalendarInfo ICloudCalendar =
        new() { Id = "icloud:home", Source = CalendarSource.ICloud, Name = "Дом", Color = "#f00" };

    private static CalEvent Personal(string id, DateTime start) =>
        Event(id, start) with { Source = CalendarSource.ICloud, CalendarId = ICloudCalendar.Id };

    private static readonly SourceFailure ICloudDown =
        new(CalendarSource.ICloud, "CalDAV ответил 503", AuthFailed: false);

    /// <summary>Оба источника: рабочий и личный, события в окне и за ним.</summary>
    private static CalendarSnapshot Both() => new(
        [ExchangeCalendar, ICloudCalendar],
        [
            Event("рабочая-сегодня", Now.AddHours(2)),
            Event("рабочая-далёкая", Now.AddDays(30)),
            Personal("личная-сегодня", Now.AddHours(4)),
            Personal("личная-далёкая", Now.AddDays(20)),
        ],
        Now, []);

    [Fact]
    public void Отказ_iCloud_в_узком_опросе_не_стирает_его_календари_и_события()
    {
        // Так и выглядела жалоба: iCloud ответил 503, Exchange ответил,
        // и личные календари исчезали целиком
        var fresh = new CalendarSnapshot([ExchangeCalendar],
            [Event("рабочая-новая", Now.AddHours(3))], Now, [ICloudDown]);

        var merged = SnapshotMerge.Apply(Both(), fresh, Now.AddDays(-1), Now.AddDays(2));
        var ids = merged.Events.Select(e => e.ExternalId).ToList();

        Assert.Equal([ExchangeCalendar.Id, ICloudCalendar.Id], merged.Calendars.Select(c => c.Id));
        Assert.Contains("личная-сегодня", ids);
        Assert.Contains("личная-далёкая", ids);
        Assert.Contains("рабочая-новая", ids);
        Assert.DoesNotContain("рабочая-сегодня", ids);     // Exchange ответил — его окно обновлено
        Assert.True(merged.Partial);
    }

    [Fact]
    public void Отказ_iCloud_в_полном_опросе_оставляет_прежний_iCloud()
    {
        var fresh = new CalendarSnapshot([ExchangeCalendar],
            [Event("рабочая-новая", Now.AddDays(10))], Now, [ICloudDown]);

        var merged = SnapshotMerge.Apply(Both(), fresh, Now.AddDays(-7), Now.AddDays(90), full: true);
        var ids = merged.Events.Select(e => e.ExternalId).ToList();

        Assert.Equal([ExchangeCalendar.Id, ICloudCalendar.Id], merged.Calendars.Select(c => c.Id));
        Assert.Equal(["личная-сегодня", "рабочая-новая", "личная-далёкая"], ids);
    }

    [Fact]
    public void Удачный_полный_опрос_заменяет_всё()
    {
        // Событие, удалённое на телефоне, не должно жить в снимке вечно
        var fresh = new CalendarSnapshot([ExchangeCalendar, ICloudCalendar],
            [Personal("личная-новая", Now.AddDays(5))], Now, []);

        var merged = SnapshotMerge.Apply(Both(), fresh, Now.AddDays(-7), Now.AddDays(90), full: true);

        Assert.Equal(["личная-новая"], merged.Events.Select(e => e.ExternalId));
        Assert.False(merged.Partial);
    }

    [Fact]
    public void Ответ_Exchange_не_трогает_iCloud_который_ещё_в_пути()
    {
        // Полный опрос: Exchange ответил, iCloud ещё ждём. Его календари,
        // события и прежний отказ остаются как были — в отказы он не попадает
        var previous = Both() with { Failures = [ICloudDown] };
        var fresh = new CalendarSnapshot([ExchangeCalendar],
            [Event("рабочая-новая", Now.AddDays(10))], Now, []);

        var merged = SnapshotMerge.Apply(previous, fresh, Now.AddDays(-7), Now.AddDays(90), full: true,
                                         untouched: new HashSet<CalendarSource> { CalendarSource.ICloud });

        Assert.Equal([ExchangeCalendar.Id, ICloudCalendar.Id], merged.Calendars.Select(c => c.Id));
        Assert.Equal(["личная-сегодня", "рабочая-новая", "личная-далёкая"],
                     merged.Events.Select(e => e.ExternalId));
        Assert.Equal([ICloudDown], merged.Failures);
    }

    [Fact]
    public void Первый_ответ_при_пустом_снимке_ложится_как_есть()
    {
        var empty = new CalendarSnapshot([], [], DateTime.MinValue, []);
        var fresh = new CalendarSnapshot([ExchangeCalendar],
            [Event("рабочая", Now.AddHours(1))], Now, []);

        var merged = SnapshotMerge.Apply(empty, fresh, Now.AddDays(-7), Now.AddDays(90), full: true,
                                         untouched: new HashSet<CalendarSource> { CalendarSource.ICloud });

        Assert.Equal(["рабочая"], merged.Events.Select(e => e.ExternalId));
        Assert.False(merged.Partial);
    }

    [Fact]
    public void Событие_на_границе_окна_не_теряется()
    {
        // Заканчивается ровно в начале окна — значит целиком снаружи
        var full = Snapshot([Event("впритык", Now.AddDays(-1).AddMinutes(-30))]);
        var fresh = Snapshot([]);

        var merged = SnapshotMerge.Apply(full, fresh, Now.AddDays(-1), Now.AddDays(2));

        Assert.Single(merged.Events);
    }
}
