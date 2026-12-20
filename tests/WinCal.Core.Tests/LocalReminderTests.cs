using System.Xml.Linq;
using WinCal.Core.Model;

namespace WinCal.Core.Tests;

public sealed class LocalReminderTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("wincal-reminders-");
    private string Store => Path.Combine(_directory.FullName, "reminders.json");
    private static readonly DateTime Now = new(2026, 12, 21, 9, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);
    private static readonly CalEvent Meeting = new()
    {
        Source = CalendarSource.Exchange, CalendarId = "work", ExternalId = "a",
        Subject = "Обзор <макета> & тесты", JoinUrl = "https://example.com/room",
        StartUtc = Now.AddMinutes(15), EndUtc = Now.AddMinutes(45),
        MyResponse = ResponseKind.NoResponse, Reminders = [15],
    };

    public void Dispose()
    {
        File.Delete(Store);
        _directory.Delete();
    }

    [Fact]
    public void Напоминание_в_начале_переживает_перезапуск_и_приходит_один_раз()
    {
        var local = new LocalReminders(Store);
        Assert.True(local.Set(Meeting, Now, atStart: true));
        Assert.True(local.Set(Meeting, Now, atStart: true));
        Assert.DoesNotContain(Meeting.Subject, File.ReadAllText(Store));
        var restored = new LocalReminders(Store);
        Assert.Equal(Meeting.Key, Assert.Single(restored.Starts));
        Assert.Empty(restored.TakeDue([Meeting], Meeting.StartUtc.AddSeconds(-1), Fresh));
        Assert.Empty(restored.TakeDue([], Meeting.StartUtc, Fresh));
        var (current, request) = Assert.Single(restored.TakeDue([Meeting], Meeting.StartUtc.AddSeconds(5), Fresh));
        Assert.Equal(Meeting.Key, MeetingAlert.Key(current, MeetingAlert.Minutes(current, request.DueUtc)));
        Assert.Empty(new LocalReminders(Store).TakeDue([Meeting], Meeting.StartUtc.AddSeconds(10), Fresh));
    }

    [Fact]
    public void Отложить_на_пять_минут_не_зависит_от_отмены_напоминания_в_начале()
    {
        var local = new LocalReminders(Store);
        Assert.True(local.Set(Meeting, Now, atStart: true));
        Assert.True(local.Set(Meeting, Now, atStart: false));
        Assert.True(local.Set(Meeting, Now, atStart: true, enabled: false));
        Assert.Empty(local.Starts);
        Assert.Empty(local.TakeDue([Meeting], Now.AddSeconds(299), Fresh));
        var (_, request) = Assert.Single(new LocalReminders(Store).TakeDue([Meeting], Now.AddMinutes(5), Fresh));
        Assert.False(request.AtStart);
        Assert.Equal(Now.AddMinutes(5), request.DueUtc);
        Assert.Equal(Meeting.Key + "|10", MeetingAlert.Key(Meeting, MeetingAlert.Minutes(Meeting, request.DueUtc)));
    }

    [Fact]
    public void Отказ_перенос_и_просроченное_напоминание_не_поднимают_уведомление()
    {
        var local = new LocalReminders(Store);
        var declined = Meeting with { MyResponse = ResponseKind.Declined };
        Assert.False(local.Set(declined, Now, true));
        Assert.False(local.Set(Meeting with { AllDay = true }, Now, true));
        Assert.False(local.Set(Meeting, Meeting.EndUtc.AddMinutes(-5), false));
        Assert.False(local.Set(Meeting, Meeting.StartUtc, true));
        Assert.True(local.Set(Meeting, Now, true));
        Assert.Empty(local.TakeDue([declined], Meeting.StartUtc, Fresh));
        Assert.Empty(local.Starts);
        Assert.True(local.Set(Meeting, Now, true));
        Assert.Empty(local.TakeDue([Meeting with { StartUtc = Meeting.StartUtc.AddMinutes(10) }], Meeting.StartUtc, Fresh));
        Assert.Empty(local.TakeDue([Meeting], Meeting.StartUtc.AddMinutes(3), Fresh));
        Assert.Empty(local.Starts);
    }

    [Fact]
    public void Уведомление_экранирует_тему_и_не_содержит_ответов_на_приглашение()
    {
        var xml = XElement.Parse(MeetingAlert.Xml(Meeting, 15, Now, false));
        Assert.Contains(Meeting.Subject, xml.Descendants("text").Select(x => x.Value));
        Assert.Equal(["join", "start", "later", "dismiss"],
            xml.Descendants("action").Select(a => a.Attribute("arguments")!.Value).ToArray());
        Assert.Equal("system", xml.Descendants("action").Last().Attribute("activationType")!.Value);
    }

    [Fact]
    public void Windows_создаёт_уведомление_с_четырьмя_действиями_без_показа()
    {
        var document = new Windows.Data.Xml.Dom.XmlDocument();
        document.LoadXml(MeetingAlert.Xml(Meeting, 15, Now, false));
        var toast = new Windows.UI.Notifications.ToastNotification(document);
        Assert.Equal(4u, toast.Content.GetElementsByTagName("action").Length);
    }

    [Fact]
    public void Лишние_кнопки_не_появляются_повторно_или_к_концу_встречи()
    {
        Assert.DoesNotContain("arguments=\"start\"", MeetingAlert.Xml(Meeting, 15, Now, true));
        Assert.DoesNotContain("arguments=\"start\"", MeetingAlert.Xml(Meeting with { Reminders = [0] }, 15, Now, false));
        var xml = XElement.Parse(MeetingAlert.Xml(Meeting with { JoinUrl = null }, -25, Meeting.EndUtc.AddMinutes(-5), false));
        Assert.Equal("dismiss", Assert.Single(xml.Descendants("action")).Attribute("arguments")!.Value);
    }

    [Fact]
    public void Пересечение_есть_только_с_занятым_промежутком_другой_встречи()
    {
        var other = Meeting with { CalendarId = "personal", Source = CalendarSource.ICloud };
        Assert.True(Meeting.ConflictsWith(other));
        Assert.False(Meeting.ConflictsWith(Meeting));
        Assert.False(Meeting.ConflictsWith(other with { Free = true }));
        Assert.False(Meeting.ConflictsWith(other with { MyResponse = ResponseKind.Declined }));
        Assert.False(Meeting.ConflictsWith(other with { StartUtc = Meeting.EndUtc, EndUtc = Meeting.EndUtc.AddHours(1) }));
        Assert.False(Meeting.ConflictsWith(other with { StartUtc = Now, EndUtc = Meeting.StartUtc }));
    }
}
