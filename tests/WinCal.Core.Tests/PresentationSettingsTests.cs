using WinCal.Core.Settings;

namespace WinCal.Core.Tests;

public class PresentationSettingsTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    public void Срок_и_последний_режим_переживают_перезапуск(int minutes)
    {
        var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        try
        {
            var initial = PresentationSettings.Load(path);
            Assert.False(initial.Active);
            Assert.False(initial.ProtectPipe);
            Assert.Equal(PresentationSettings.Busy, initial.Toggle().Mode);
            var active = initial.Select(PresentationSettings.Personal, minutes, now)
                with { ProtectPipe = true, MeetingDomains = ["CALL.example.org"] };
            Assert.True(active.Save(path));
            var restored = PresentationSettings.Load(path);
            Assert.True(restored.ProtectPipe);
            Assert.Equal("call.example.org", Assert.Single(restored.MeetingDomains));
            Assert.Equal(PresentationSettings.Personal, restored.At(now.AddMinutes(minutes).AddTicks(-1)).Mode);
            var expired = restored.At(now.AddMinutes(minutes));
            Assert.False(expired.Active);
            Assert.Null(expired.UntilUtc);
            Assert.True(expired.Save(path));
            var toggle = PresentationSettings.Load(path).Toggle();
            Assert.Equal(PresentationSettings.Personal, toggle.Mode);
            Assert.Null(toggle.UntilUtc);
            Assert.True(toggle.At(now.AddYears(10)).Active);
            Assert.False(toggle.Toggle().Active);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("""{"mode":"unexpected"}""")]
    public void Повреждённые_настройки_не_раскрывают_встречи(string json)
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, json);
            var result = PresentationSettings.Load(file);
            Assert.Equal(PresentationSettings.Maximum, result.Mode);
            Assert.True(result.ProtectPipe);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void Недопустимый_режим_или_срок_отклоняется()
    {
        var initial = new PresentationSettings();
        Assert.Throws<ArgumentException>(() => initial.Select("other", 0, DateTime.UtcNow));
        Assert.Throws<ArgumentException>(() => initial.Select(PresentationSettings.Busy, -1, DateTime.UtcNow));
    }
}
