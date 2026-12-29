using WinCal.Core.Sources;

namespace WinCal.Core.Tests;

public class CredentialGuardTests
{
    private sealed class Clock : TimeProvider
    {
        public long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
    }

    [Fact]
    public async Task Отказ_блокирует_ожидающие_и_переживает_перезапуск()
    {
        var clock = new Clock();
        var directory = Directory.CreateTempSubdirectory("wincal-auth-");
        try
        {
            var path = Path.Combine(directory.FullName, "pause.dat");
            CredentialGuard Session(string key = "testKey") => CredentialGuard.Isolated(clock, path, key);
            var first = Session();
            var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            Task<int> Attempt() => Task.FromResult(++calls);
            var rejection = first.RunAsync(() => paused.Task);
            var queued = first.RunAsync(Attempt);
            paused.SetException(new SourceAuthException("Отказ"));
            await Assert.ThrowsAsync<SourceAuthException>(() => rejection);
            await Assert.ThrowsAsync<SourceAuthException>(() => queued);
            Assert.Equal(0, calls);
            Assert.True(File.Exists(path));
            Assert.DoesNotContain("testKey", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)));

            clock.Seconds = 1799;
            var restarted = Session();
            var denied = await Assert.ThrowsAsync<SourceAuthException>(() => restarted.RunAsync(Attempt));
            Assert.Equal(TimeSpan.FromSeconds(1), denied.RetryAfter);
            Assert.Equal(1, await Session("another").RunAsync(Attempt));
            clock.Seconds++;
            Assert.Equal(2, await restarted.RunAsync(Attempt));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Стандартный_порт_и_регистр_не_сбрасывают_паузу()
    {
        static string Id(string server, string user = "demo", string password = "value") =>
            CredentialGuard.Fingerprint("Exchange", server, user, password);
        Assert.Equal(Id("mail.test"), Id("MAIL.test:443", "Demo"));
        Assert.NotEqual(Id("mail.test"), Id("mail.test:8443"));
        Assert.NotEqual(Id("mail.test"), Id("mail.test", password: "value "));
    }

    [Fact]
    public async Task Сетевая_ошибка_не_блокирует_учётную_запись()
    {
        var guard = CredentialGuard.Isolated();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            guard.RunAsync(() => Task.FromException(new HttpRequestException())));
        Assert.True(await guard.RunAsync(() => Task.FromResult(true)));
    }
}
