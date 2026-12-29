using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sundex.Editor.Session;

/// <summary>Somebody who is in a session that this editor hosts, or asks to come in.</summary>
internal sealed class SessionGuestSeat(int id, string address, SessionLink link)
{
    public int Id { get; } = id;
    public string Address { get; } = address;
    public SessionLink Link { get; } = link;

    /// <summary>What the guest shows to get files. Each has their own, so that removing one shuts only them out.</summary>
    public string Token { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    public string Name { get; set; } = "";
    public volatile bool IsIn;

    /// <summary>The level as it was when they were let in, by its files' paths. Goes when they leave.</summary>
    public volatile IReadOnlyDictionary<string, string>? LevelFiles;

    public volatile string? LevelFolder;
}

/// <summary>
///     The network side of hosting: connections and files. It decides nothing itself. What guests send waits in
///     <see cref="Inbox" /> for the main thread, which lets them in or not.
/// </summary>
internal sealed class SessionHost
{
    private const int MostAsking = 8;
    private const int PortsToTry = 10;

    private readonly ConcurrentDictionary<int, SessionGuestSeat> _seats = new();
    private WebApplication? _app;
    private int _lastId;
    private volatile bool _ended;

    public Guid Session { get; } = Guid.NewGuid();
    public int Port { get; private set; }
    public SessionFiles Files { get; } = new();

    /// <summary>Where files from guests go.</summary>
    public volatile string Root = "";

    /// <summary>A small picture of the level for those who look for a session, or null.</summary>
    public volatile byte[]? Picture;

    /// <summary>What arrived. A null message says that they are gone.</summary>
    public ConcurrentQueue<(SessionGuestSeat From, SessionMessage? Message, ReadOnlyMemory<byte> Payload)> Inbox { get; } = new();

    public Action? Wake { get; init; }

    public async Task StartAsync(int port)
    {
        for (var i = 0;; i++)
        {
            var app = Build(port + i);
            try
            {
                await app.StartAsync();
                (_app, Port) = (app, port + i);
                return;
            }
            catch (IOException ex) when (ex.InnerException is AddressInUseException && i + 1 < PortsToTry)
            {
                await app.DisposeAsync();
            }
            catch
            {
                await app.DisposeAsync();
                throw;
            }
        }
    }

    private WebApplication Build(int port)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.ListenAnyIP(port);
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 0;
            kestrel.Limits.MaxConcurrentConnections = 200;
            kestrel.Limits.MaxConcurrentUpgradedConnections = MostAsking + SessionProtocol.MostPeople;
        });
        builder.Services.AddSingleton<IHostLifetime, EditorScene.NoHostLifetime>();
        var app = builder.Build();
        // Finds out within half a minute that a computer went to sleep.
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(10), KeepAliveTimeout = TimeSpan.FromSeconds(20) });
        app.Use(async (HttpContext http, RequestDelegate next) =>
        {
            // A web page in somebody's browser says where it's from. Editors don't.
            if (http.Request.Headers.Origin.Count > 0) http.Response.StatusCode = StatusCodes.Status403Forbidden;
            else await next(http);
        });
        app.MapGet("/session", ReceiveGuestAsync);
        app.MapGet("/picture", () => Picture is { } picture ? Results.Bytes(picture, "image/jpeg") : Results.NotFound());
        app.MapGet("/file", GiveFile);
        app.MapPut("/file", (Delegate)TakeFileAsync);
        return app;
    }

    private async Task ReceiveGuestAsync(HttpContext http)
    {
        if (!http.WebSockets.IsWebSocketRequest)
        {
            http.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        var address = http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : "?";
        var link = new SessionLink(socket);
        if (_ended || _seats.Values.Count(s => !s.IsIn) >= MostAsking)
        {
            link.Send(new SessionMessage { Kind = SessionKind.Refuse, Reason = _ended ? RefusalReason.Closed : RefusalReason.Full });
            link.Finish();
            await link.RunAsync((_, _) => { });
            return;
        }

        // The host itself is 0.
        var seat = new SessionGuestSeat(Interlocked.Increment(ref _lastId), address, link);
        _seats[seat.Id] = seat;
        try
        {
            await link.RunAsync((message, payload) =>
            {
                // Before they're let in they can only ask.
                if (!seat.IsIn && message.Kind != SessionKind.Ask) return;
                Inbox.Enqueue((seat, message, payload));
                Wake?.Invoke();
            });
        }
        finally
        {
            _seats.TryRemove(seat.Id, out _);
            seat.IsIn = false;
            DeleteLevel(seat);
            Inbox.Enqueue((seat, null, default));
            Wake?.Invoke();
        }
    }

    // Who sends this, or null for somebody who wasn't let in.
    private SessionGuestSeat? SeatOf(HttpContext http)
    {
        var given = Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString());
        SessionGuestSeat? found = null;
        foreach (var seat in _seats.Values)
            if (seat.IsIn && CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes($"Bearer {seat.Token}"))) found = seat;
        return found;
    }

    private IResult GiveFile(HttpContext http, string path)
    {
        if (SeatOf(http) is not { } seat) return Results.StatusCode(StatusCodes.Status403Forbidden);
        // Only what the guest was told of, so a path can't lead anywhere else.
        var file = seat.LevelFiles?.GetValueOrDefault(path) ?? Files.Find(path);
        return file is not null && File.Exists(file) ? Results.File(file, "application/octet-stream") : Results.NotFound();
    }

    private async Task<IResult> TakeFileAsync(HttpContext http, string path, long size, string hash)
    {
        if (SeatOf(http) is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var file = new SessionFile(path, size, hash);
        try
        {
            SessionFiles.Place(Root, file, isWholeLevel: false);
            if (Files.Has(file)) return Results.Ok();
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = size;
            await Files.WriteAsync(Root, file, http.Request.Body, isWholeLevel: false, cancelled: http.RequestAborted);
            return Results.Ok();
        }
        catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
        {
            return Results.BadRequest();
        }
    }

    /// <summary>Lets somebody in: from now on they get what everybody gets.</summary>
    public static void Admit(SessionGuestSeat seat)
    {
        seat.Link.MostBytes = SessionLink.BigMessage;
        seat.IsIn = true;
    }

    /// <summary>Tells a guest where the level is, which lies in a folder of its own until they leave. On any thread.</summary>
    public void GiveLevel(SessionGuestSeat seat, string folder, IReadOnlyDictionary<string, string> files, SessionMessage level)
    {
        (seat.LevelFolder, seat.LevelFiles) = (folder, files);
        if (seat.IsIn) seat.Link.Send(level);
        else DeleteLevel(seat);
    }

    public static void Refuse(SessionGuestSeat seat, string reason)
    {
        seat.IsIn = false;
        seat.Link.Send(new SessionMessage { Kind = SessionKind.Refuse, Reason = reason });
        seat.Link.Finish();
    }

    /// <summary>Sends a message to everybody who is in, but <paramref name="except" />.</summary>
    public void Broadcast(SessionMessage message, byte[]? payload = null, SessionGuestSeat? except = null)
    {
        var packed = SessionLink.Pack(message, payload);
        foreach (var seat in _seats.Values)
            if (seat.IsIn && seat != except) seat.Link.Send(packed, message.Kind == SessionKind.Presence);
    }

    public async Task StopAsync()
    {
        _ended = true;
        foreach (var seat in _seats.Values) Refuse(seat, RefusalReason.Closed);
        if (_app is not { } app) return;
        // Gives them the time to hear why.
        for (var i = 0; i < 20 && !_seats.IsEmpty; i++) await Task.Delay(25);
        foreach (var seat in _seats.Values) seat.Link.Close();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await app.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // It ends with the editor at the latest.
        }
        await app.DisposeAsync();
        foreach (var seat in _seats.Values) DeleteLevel(seat);
    }

    private static void DeleteLevel(SessionGuestSeat seat)
    {
        seat.LevelFiles = null;
        if (seat.LevelFolder is not { } folder) return;
        seat.LevelFolder = null;
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (IOException)
        {
            // It's in the folder for temporary files.
        }
    }
}
