using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace WinCal.Core.Sources;

/// <summary>
/// У iCloud TCP может открыться сразу, а TLS на этом адресе зависнуть.
/// При новом соединении сначала пробуем другие адреса из актуального ответа DNS.
/// За TLS, сертификат и имя сервера по-прежнему отвечает SocketsHttpHandler.
/// </summary>
internal sealed class ICloudConnector
{
    private readonly ConcurrentDictionary<IPAddress, long> _lastUsed = new();
    private long _sequence;

    internal IPAddress[] Order(IPAddress[] addresses) =>
        addresses.OrderBy(ip => _lastUsed.GetValueOrDefault(ip)).ToArray();

    internal void Remember(IPAddress address) =>
        _lastUsed[address] = Interlocked.Increment(ref _sequence);

    // Пока ждём повтора, ищем живое соединение в том же пуле. OPTIONS идёт
    // на корень без данных учётки. Уже начатой пробе пул может отдать только
    // что освободившееся соединение. Немедленная отмена закрыла бы и его.
    internal static async Task WarmUpAsync(HttpClient probe, Uri origin, TimeSpan budget, CancellationToken ct)
    {
        using var race = CancellationTokenSource.CreateLinkedTokenSource(ct);
        race.CancelAfter(budget);
        var ready = false;

        async Task ProbeAsync(int offset)
        {
            try
            {
                await Task.Delay(offset, race.Token);
                if (Volatile.Read(ref ready)) return;
                using var request = new HttpRequestMessage(HttpMethod.Options, origin);
                using var response = await probe.SendAsync(request, race.Token);
                if (response.IsSuccessStatusCode) Volatile.Write(ref ready, true);
            }
            catch (OperationCanceledException) when (race.IsCancellationRequested) { }
            catch (HttpRequestException) { } // Основной запрос всё равно состоится.
        }

        await Task.WhenAll(ProbeAsync(0), ProbeAsync(150), ProbeAsync(300));
    }

    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(Order(addresses), endpoint.Port, ct);
            var address = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            Remember(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
