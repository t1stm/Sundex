using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;

namespace Sundex.Editor.Session;

/// <summary>
///     The network side of being a guest: the connection to the host, and getting and sending files. What the host sends
///     waits in <see cref="Inbox" /> for the main thread.
/// </summary>
internal sealed class SessionGuest(string address)
{
    private const int AtOnce = 6;

    // Files come over the same network, not through a proxy that the system may have for the web.
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromMinutes(30) };
    private readonly CancellationTokenSource _left = new();
    private readonly SemaphoreSlim _getting = new(1); // what is told later is newer
    private SessionLink? _link;
    private long _bytes;

    public string Address { get; } = address;
    public string Token { get; set; } = "";
    public string Root { get; set; } = "";
    public SessionFiles Files { get; } = new();

    /// <summary>How much of the level is here, of <see cref="AllBytes" />.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    public long AllBytes { get; private set; }

    /// <summary>What arrived. A null message says that the connection is gone, with the reason if it never was there.</summary>
    public ConcurrentQueue<(SessionMessage? Message, ReadOnlyMemory<byte> Payload, string? Problem)> Inbox { get; } = new();

    public Action? Wake { get; init; }
    public bool HasLeft => _left.IsCancellationRequested;

    /// <summary>
    ///     Reads an address as somebody types it: a name or an IP address, with a port or without. Null when it isn't one.
    /// </summary>
    public static string? Parse(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Any(c => char.IsWhiteSpace(c) || c is '/' or '@' or '?' or '#')) return null;
        if (IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6 && !text.StartsWith('[')) text = $"[{ip}]";
        return Uri.TryCreate($"http://{text}", UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? $"{uri.Host}:{(uri.IsDefaultPort && !text.EndsWith(":80", StringComparison.Ordinal) ? SessionProtocol.DefaultPort : uri.Port).ToString(CultureInfo.InvariantCulture)}"
            : null;
    }

    public async Task RunAsync(string name)
    {
        string? problem = null;
        try
        {
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_left.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                await socket.ConnectAsync(new Uri($"ws://{Address}/session"), timeout.Token);
            }
            var link = new SessionLink(socket) { MostBytes = SessionLink.BigMessage };
            _link = link;
            await using var _ = _left.Token.Register(link.Finish);
            link.Send(new SessionMessage { Kind = SessionKind.Ask, Name = name, Build = SessionProtocol.Build });
            await link.RunAsync((message, payload) =>
            {
                Inbox.Enqueue((message, payload, null));
                Wake?.Invoke();
            });
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or HttpRequestException)
        {
            problem = $"No editor answers at {Address}. A firewall may be in the way.";
        }
        Inbox.Enqueue((null, default, problem));
        Wake?.Invoke();
    }

    public void Send(SessionMessage message, byte[]? payload = null) => _link?.Send(message, payload);

    /// <summary>Ends the connection, and whatever still comes over it.</summary>
    public void Leave() => _left.Cancel();

    /// <summary>
    ///     Gets the files of the level that aren't in <see cref="Root" /> yet, and removes those there that aren't part of it.
    /// </summary>
    /// <param name="keepOthers">Whether assets among those stay, as when the level that's open uses them.</param>
    public async Task GetLevelAsync(IReadOnlyList<SessionFile> files, bool keepOthers)
    {
        // Before anything is written or deleted.
        var places = files.Select(f => SessionFiles.Place(Root, f, isWholeLevel: true)).ToHashSet(StringComparer.Ordinal);
        AllBytes = files.Sum(f => f.Size);
        Directory.CreateDirectory(Root);
        foreach (var file in Directory.EnumerateFiles(Root, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            if (!places.Contains(file) && (!keepOthers || SessionFiles.IsOfLevel(Path.GetRelativePath(Root, file).Replace('\\', '/')))) File.Delete(file);
        await GetAsync(files);
    }

    /// <summary>Gets files that are new or changed, meshes after the textures that they load.</summary>
    public async Task GetAsync(IReadOnlyList<SessionFile> files)
    {
        await _getting.WaitAsync(_left.Token);
        try
        {
            await GetInOrderAsync(files);
        }
        finally
        {
            _getting.Release();
        }
    }

    private async Task GetInOrderAsync(IReadOnlyList<SessionFile> files)
    {
        foreach (var some in SessionFiles.InOrder(files).GroupBy(f => f.Path.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase)))
            await Parallel.ForEachAsync(some, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = _left.Token }, async (file, cancelled) =>
            {
                if (Files.Has(file)) return;
                if (Files.TryKeep(Root, file))
                {
                    Interlocked.Add(ref _bytes, file.Size);
                    return;
                }
                using var request = Request(HttpMethod.Get, $"path={Uri.EscapeDataString(file.Path)}");
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancelled);
                response.EnsureSuccessStatusCode();
                await using var body = await response.Content.ReadAsStreamAsync(cancelled);
                try
                {
                    await Files.WriteAsync(Root, file, body, isWholeLevel: true, count => Interlocked.Add(ref _bytes, count), cancelled);
                }
                catch (InvalidDataException) when (!SessionFiles.IsOfLevel(file.Path))
                {
                    // It changed since the host told of it. The host tells of the new one too.
                }
            });
    }

    /// <summary>Sends files that are new or changed here to the host, then says so.</summary>
    public async Task SendFilesAsync(IReadOnlyList<SessionFile> files)
    {
        foreach (var file in files)
        {
            if (Files.Find(file.Path) is not { } full) continue;
            await using var stream = File.OpenRead(full);
            using var request = Request(HttpMethod.Put, $"path={Uri.EscapeDataString(file.Path)}&size={file.Size.ToString(CultureInfo.InvariantCulture)}&hash={file.Hash}");
            request.Content = new StreamContent(stream);
            using var response = await _http.SendAsync(request, _left.Token);
            response.EnsureSuccessStatusCode();
        }
        Send(new SessionMessage { Kind = SessionKind.Files, Files = [.. files] });
    }

    private HttpRequestMessage Request(HttpMethod method, string query) => new(method, $"http://{Address}/file?{query}")
    {
        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", Token) }
    };
}
