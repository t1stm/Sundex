using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace Sundex.Editor.Session;

/// <summary>What a host tells everybody on the network.</summary>
internal sealed record SessionNotice(Guid Session, string Title, string Host, int People, int Port, string Build);

/// <summary>A session that somebody hosts on this network.</summary>
internal sealed record FoundSession(SessionNotice Notice, string Address, long SeenAt);

/// <summary>Tells the local network of a session, and finds those of others.</summary>
internal sealed class SessionDiscovery : IDisposable
{
    private const int Port = 7431;
    private const int MostFound = 32;
    private const long ForgetMs = 6000;
    private static readonly IPAddress Group = IPAddress.Parse("239.255.74.30");
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(1.5);

    private readonly CancellationTokenSource _ended = new();
    private readonly ConcurrentDictionary<Guid, FoundSession> _found = new();
    private bool _listens;

    /// <summary>What to tell of, or null for nothing.</summary>
    public Func<SessionNotice?>? Notice { get; init; }

    /// <summary>The sessions that were heard of lately.</summary>
    public FoundSession[] Found
    {
        get
        {
            foreach (var (id, found) in _found)
                if (Environment.TickCount64 - found.SeenAt > ForgetMs) _found.TryRemove(id, out _);
            return [.. _found.Values.OrderBy(f => f.Notice.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Notice.Session)];
        }
    }

    public void Tell() => _ = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(Every);
        try
        {
            do
            {
                if (Notice?.Invoke() is not { } notice) continue;
                var packet = JsonSerializer.SerializeToUtf8Bytes(notice, SessionProtocol.Json);
                // Without naming the network card, only the main one would be used.
                foreach (var address in OwnAddresses())
                    try
                    {
                        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                        socket.Bind(new IPEndPoint(address, 0));
                        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);
                        socket.SendTo(packet, new IPEndPoint(Group, Port));
                    }
                    catch (SocketException)
                    {
                        // This one is down, or can't do it.
                    }
            } while (await timer.WaitForNextTickAsync(_ended.Token));
        }
        catch (OperationCanceledException)
        {
        }
    });

    /// <summary>Starts to listen, once. Returns false when it can't.</summary>
    public bool Listen()
    {
        if (_listens) return true;
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            // Several editors on one computer listen at once.
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (var address in OwnAddresses())
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address));
                }
                catch (SocketException)
                {
                    // This one can't do it.
                }
        }
        catch (SocketException)
        {
            socket.Dispose();
            return false;
        }
        _listens = true;
        _ = Task.Run(async () =>
        {
            using var _ = socket;
            var buffer = new byte[2048];
            while (!_ended.IsCancellationRequested)
                try
                {
                    var packet = await socket.ReceiveFromAsync(buffer.AsMemory(), new IPEndPoint(IPAddress.Any, 0), _ended.Token);
                    if (JsonSerializer.Deserialize<SessionNotice>(buffer.AsSpan(0, packet.ReceivedBytes), SessionProtocol.Json) is not { Port: > 0 and < 65536 } notice) continue;
                    Hear(notice, ((IPEndPoint)packet.RemoteEndPoint).Address);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex) when (ex is SocketException or JsonException)
                {
                    // Not an editor's, or too long to be one.
                }
        });
        return true;
    }

    private void Hear(SessionNotice notice, IPAddress from)
    {
        if (notice.Session == Notice?.Invoke()?.Session || _found.Count >= MostFound && !_found.ContainsKey(notice.Session)) return;
        notice = notice with
        {
            Title = SessionProtocol.Clean(notice.Title, "Untitled", 60), Host = SessionProtocol.Clean(notice.Host, "Somebody"), Build = notice.Build ?? ""
        };
        // A computer with two network cards is heard twice. The address stays the first one.
        _found.AddOrUpdate(notice.Session, _ => new FoundSession(notice, $"{from}:{notice.Port}", Environment.TickCount64),
            (_, old) => old with { Notice = notice, SeenAt = Environment.TickCount64 });
    }

    /// <summary>This computer's addresses, those of real networks first.</summary>
    public static List<IPAddress> OwnAddresses()
    {
        var addresses = new List<(bool IsLocal, bool HasGateway, IPAddress Address)>();
        foreach (var card in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (card.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)) continue;
            var properties = card.GetIPProperties();
            foreach (var unicast in properties.UnicastAddresses)
                if (unicast.Address.AddressFamily == AddressFamily.InterNetwork)
                    addresses.Add((IPAddress.IsLoopback(unicast.Address), properties.GatewayAddresses.Count > 0, unicast.Address));
        }
        return [.. addresses.OrderBy(a => a.IsLocal).ThenByDescending(a => a.HasGateway).Select(a => a.Address)];
    }

    public void Dispose() => _ended.Cancel();
}
