using System.IO;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Settings;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class ChangeSessionTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly CalendarInfo Work = new()
        { Id = "w", Name = "Встречи", Color = "orange", Source = CalendarSource.Exchange };
    private static readonly CalEvent Meeting = new()
    {
        Source = Work.Source, CalendarId = Work.Id, ExternalId = "id", Subject = "Заголовок",
        StartUtc = Now.AddHours(2), EndUtc = Now.AddHours(3), Body = "Не передавать", OrganizerName = "Не передавать",
    };
    private static readonly Accounts Owner = new(new()
        { Server = "server", Email = "user@example.invalid", UserName = "test", Password = "test" }, null);

    private static CalendarSnapshot View(int minute, params CalEvent[] events)
    {
        var time = Now.AddMinutes(minute);
        var read = new SyncWindow(time.AddSeconds(-1), time, Now.AddDays(-1), Now.AddDays(6));
        var view = new CalendarSnapshot([Work], events, time, []);
        return view with
        {
            LastRead = view.LastRead.Add(Work.Source, read),
            LastFullRead = view.LastFullRead.Add(Work.Source, read),
        };
    }

    [Fact]
    public async Task Очередь_сохраняет_порядок_снимков_и_подтверждений_между_сеансами()
    {
        var dir = Directory.CreateTempSubdirectory("WinCalSession");
        try
        {
            var path = Path.Combine(dir.FullName, "changes.dat");
            var list = new List<ChangeView>();
            var session = new ChangeSession(Owner, 1, Task.CompletedTask, list.Add, path);
            session.Observe(View(-5));
            session.ConfirmWrite("createEvent", new(true, Work.Id, "id", Meeting.StartUtc), null, false);
            var create = View(0, Meeting);
            var observed = new SyncWindow(DateTime.UtcNow, DateTime.UtcNow, Now.AddDays(-1), Now.AddDays(6));
            session.Observe(create with { LastRead = create.LastRead.SetItem(Work.Source, observed),
                LastFullRead = create.LastFullRead.SetItem(Work.Source, observed) });
            await session.CloseAsync();
            Assert.Equal(2, list.Count);
            Assert.Empty(list[0].Entries);
            var added = Assert.Single(list[1].Entries);
            Assert.True(added.Mine);
            Assert.Equal("added", Assert.Single(added.Kinds));
            Assert.Equal(Meeting.Key, added.After!.Id);
            Assert.DoesNotContain("Не передавать", JsonSerializer.Serialize(list, Bridge.Json));

            var next = new List<ChangeView>();
            var first = new TaskCompletionSource<ChangeView>(TaskCreationOptions.RunContinuationsAsynchronously);
            var restarted = new ChangeSession(Owner, 1, Task.CompletedTask, v => { next.Add(v); first.TrySetResult(v); }, path);
            restarted.Observe(View(1, Meeting));
            restarted.MarkSeen(new(list[1].Session, [added.Id]));
            var loaded = await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(list[1].Session, loaded.Session);
            Assert.False(Assert.Single(loaded.Entries).Seen);
            restarted.MarkSeen(new(loaded.Session, [added.Id]));
            await restarted.CloseAsync();
            Assert.Equal(2, next.Count);
            Assert.True(Assert.Single(next.Last().Entries).Seen);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void Карточка_сохраняет_старые_часы_и_назначение_только_при_подтверждении()
    {
        var item = new ChangeItem(Work.Source, Work.Id, "Тема", Now, Now.AddHours(1), false, "Место", false, "key")
            { CurrentStartUtc = Now.AddDays(5) };
        var view = ChangeDisplay.Map(new("id", ChangeKind.Location | ChangeKind.Moved, Now, item, item, null, 0, false, false));
        Assert.Contains("moved", view.Kinds);
        Assert.Contains("location", view.Kinds);
        Assert.NotEqual(view.After!.StartLocal, view.After.CurrentStartLocal);
        var masked = ChangeDisplayItem.Map(item with { Private = true })!;
        Assert.Equal("Занято", masked.Subject);
        Assert.Null(masked.Location);
        Assert.Null(masked.Id);
        Assert.Null(masked.CurrentStartLocal);
    }

    [Fact]
    public void Простой_пять_минут_запоминает_начало_перерыва_до_возвращения()
    {
        var absence = new AbsenceTracker();
        Assert.False(absence.Poll(Now, 299_999));
        Assert.Null(absence.SinceUtc);
        Assert.False(absence.Poll(Now.AddSeconds(1), 300_000));
        Assert.True(absence.Poll(Now.AddSeconds(8), 0));
        Assert.Equal(Now.AddSeconds(-299), absence.SinceUtc);
        Assert.False(absence.Poll(Now.AddSeconds(10), 0));
        absence.Reset();
        Assert.Null(absence.SinceUtc);
    }

    [Fact]
    public void Сон_и_блокировка_сохраняют_первое_время_ухода()
    {
        var absence = new AbsenceTracker();
        absence.Leave(Now);
        absence.Leave(Now.AddMinutes(2));
        Assert.True(absence.Return());
        Assert.False(absence.Return());
        Assert.Equal(Now, absence.SinceUtc);
        absence.Poll(Now.AddHours(1), 0);
        Assert.True(absence.Poll(Now.AddHours(4), 0));
        Assert.Equal(Now.AddHours(1), absence.SinceUtc);
    }
}
