using System.IO;
using System.Text.Json;
using WinCal.Core.Model;
using WinCal.Core.Sources;
using WinCal.Core.Sync;
using Xunit;

namespace WinCal.Desktop.Tests;

public class SyncDiagnosticsTests
{
    private sealed class Source(CalendarSource kind, string name) : ICalendarSource
    {
        public CalendarSource Kind => kind;
        public Exception? Error;
        public int Reads;

        public Task<IReadOnlyList<CalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CalendarInfo>>([new CalendarInfo
            {
                Id = "PRIVATE_ID_" + kind, Source = kind, Name = name, Color = "#123456",
                EffectiveRights = kind == CalendarSource.ICloud ? new(false, true, false) : null,
            }]);

        public Task<IReadOnlyList<CalEvent>> GetEventsAsync(
            DateTime fromUtc, DateTime toUtc, CancellationToken ct = default)
        {
            Reads++;
            if (Error is not null) throw Error;
            return Task.FromResult<IReadOnlyList<CalEvent>>([]);
        }
    }

    private static JsonElement[] Describe(SyncService sync, string mode, DateTime? day = null)
    {
        var status = SyncDiagnostics.Describe(sync, sync.Latest, mode, day);
        return JsonSerializer.SerializeToElement(status, Bridge.Json).GetProperty("sources").EnumerateArray().ToArray();
    }

    [Theory]
    [InlineData("normal", true, true)]
    [InlineData("personal", true, false)]
    [InlineData("busy", false, false)]
    [InlineData("maximum", false, false)]
    public async Task Названия_скрываются_до_передачи_в_интерфейс(string mode, bool office, bool personal)
    {
        var exchange = new Source(CalendarSource.Exchange, "PRIVATE_WORK");
        var cloud = new Source(CalendarSource.ICloud, "PRIVATE_HOME");
        using var sync = new SyncService(new CalendarService([exchange, cloud]));
        await sync.RefreshNowAsync(true);
        cloud.Error = new InvalidDataException("PRIVATE_ERROR");
        await sync.RefreshNowAsync();
        var sources = Describe(sync, mode);
        var json = JsonSerializer.Serialize(sources, Bridge.Json);
        Assert.Equal(office, json.Contains("PRIVATE_WORK"));
        Assert.Equal(personal, json.Contains("PRIVATE_HOME"));
        Assert.DoesNotContain("PRIVATE_ID", json);
        Assert.DoesNotContain("PRIVATE_ERROR", json);
        Assert.Equal(2, cloud.Reads);
        Assert.Equal(2, exchange.Reads);
        if (mode == "maximum")
        {
            var source = Assert.Single(sources);
            Assert.Equal("Календари", source.GetProperty("group").GetString());
            Assert.DoesNotContain("iCloud", json);
            Assert.DoesNotContain("Exchange", json);
            Assert.False(source.TryGetProperty("calendars", out _));
            Assert.True(source.GetProperty("failed").GetBoolean());
            Assert.Equal("Incomplete", source.GetProperty("problem").GetString());
        }
        else
        {
            Assert.False(sources[0].GetProperty("failed").GetBoolean());
            Assert.False(sources[0].GetProperty("calendars")[0].GetProperty("rightsKnown").GetBoolean());
            var failed = sources[1].GetProperty("calendars")[0];
            Assert.True(failed.GetProperty("rightsKnown").GetBoolean());
            Assert.True(failed.GetProperty("failed").GetBoolean());
            Assert.True(failed.GetProperty("canEdit").GetBoolean());
            Assert.False(failed.GetProperty("canCreate").GetBoolean());
            Assert.False(failed.GetProperty("canDelete").GetBoolean());
            Assert.Equal(0, failed.GetProperty("dayCount").GetInt32());
        }
    }

    [Fact]
    public async Task До_первого_успеха_всех_источников_нет_общего_подтверждения_записи()
    {
        var exchange = new Source(CalendarSource.Exchange, "Работа");
        var cloud = new Source(CalendarSource.ICloud, "Дом") { Error = new TimeoutException() };
        using var sync = new SyncService(new CalendarService([exchange, cloud]));
        Assert.False(await sync.RefreshNowAsync());
        var partial = Assert.Single(Describe(sync, "maximum"));
        Assert.False(partial.TryGetProperty("lastSuccessUtc", out _));
        Assert.False(partial.TryGetProperty("fullSuccessStartedUtc", out _));
        cloud.Error = null;
        Assert.True(await sync.RefreshNowAsync(true));
        var restored = Assert.Single(Describe(sync, "maximum"));
        Assert.Equal(sync.Latest!.LastFullRead.Values.Min(w => w.StartedUtc),
            restored.GetProperty("fullSuccessStartedUtc").GetDateTime());
        Assert.Equal(sync.Latest.LastRead.Values.Min(w => w.SuccessUtc),
            restored.GetProperty("daySuccessUtc").GetDateTime());
        var outside = Assert.Single(Describe(sync, "maximum", DateTime.Today.AddDays(100)));
        Assert.False(outside.TryGetProperty("daySuccessUtc", out _));
    }
}
