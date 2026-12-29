using System.Buffers;
using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Sundex.Render3D.Landscape.Levels;

namespace Sundex.Editor.Session;

internal enum SessionKind
{
    /// <summary>A guest asks to come in.</summary>
    Ask,

    /// <summary>The host turns a guest away, or ends the session for them, for a <see cref="SessionMessage.Reason" />.</summary>
    Refuse,

    /// <summary>The host lets a guest in, with the files of the level to get.</summary>
    Level,

    /// <summary>Things that changed. The payload is a <see cref="LevelPatch" />.</summary>
    Patch,

    /// <summary>Who is in the session.</summary>
    People,

    /// <summary>Where a person looks and what they do.</summary>
    Presence,

    /// <summary>Files that are new or changed.</summary>
    Files
}

internal static class RefusalReason
{
    public const string Declined = "declined";
    public const string Version = "version";
    public const string Full = "full";
    public const string Removed = "removed";
    public const string Closed = "closed";
    public const string Failed = "failed";
}

internal sealed class SessionMessage
{
    public SessionKind Kind { get; set; }
    public string? Name { get; set; }
    public string? Build { get; set; }
    public string? Reason { get; set; }
    public string? Token { get; set; }
    public Guid? Level { get; set; }
    public string? Title { get; set; }

    /// <summary>Whom it is about. In <see cref="SessionKind.Level" /> it's the guest that gets the message.</summary>
    public int By { get; set; }

    /// <summary>A guest's change, or the change of this guest that the host answers.</summary>
    public long Id { get; set; }

    public SessionPerson[]? People { get; set; }
    public SessionFile[]? Files { get; set; }
    public SessionPresence? Presence { get; set; }
}

internal sealed record SessionPerson(int Id, string Name);

internal sealed record SessionFile(string Path, long Size, string Hash);

/// <summary>Where a person looks, and what they have in their hand.</summary>
internal sealed class SessionPresence
{
    /// <summary>Of the camera: x, y, z, yaw, pitch.</summary>
    public float[] View { get; set; } = [];

    public bool TopDown { get; set; }
    public string Doing { get; set; } = "";

    /// <summary>Whether they look where somebody else looks, so that their own view needs no mark.</summary>
    public bool Spectates { get; set; }

    public Guid[]? Selected { get; set; }

    /// <summary>Of the brush on the ground: x, z, radius.</summary>
    public float[]? Brush { get; set; }

    public SessionDrag[]? Drags { get; set; }
}

/// <summary>An object in somebody's hand: position, rotation and scale.</summary>
internal sealed record SessionDrag(Guid Id, float[] At);

/// <summary>What both sides of a session agree on.</summary>
internal static class SessionProtocol
{
    private const int Version = 1;
    public const int DefaultPort = 7430;
    public const int MostPeople = 8;
    public const int MostNameLength = 32;
    public const int MostThings = 64; // that one person's presence names

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Two editors can share a level when this is the same. It names the commit they were built from.</summary>
    public static readonly string Build =
        $"{Version}.{Level.FormatVersion} {typeof(SessionProtocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion}";

    /// <summary>A text from another computer, fit to show: on one line and not too long.</summary>
    public static string Clean(string? text, string fallback, int most = MostNameLength)
    {
        var clean = new string([.. (text ?? "").Where(c => !char.IsControl(c)).Take(most)]).Trim();
        return clean.Length > 0 ? clean : fallback;
    }

    public static SessionPresence? Clean(SessionPresence? presence)
    {
        if (presence is not { View.Length: 5 } || !Array.TrueForAll(presence.View, float.IsFinite)) return null;
        presence.Doing = Clean(presence.Doing, "", 80);
        if (presence.Selected?.Length > MostThings) presence.Selected = presence.Selected[..MostThings];
        if (presence.Brush is { } brush && (brush.Length != 3 || !Array.TrueForAll(brush, float.IsFinite) || brush[2] is not (> 0f and < 10_000f))) presence.Brush = null;
        presence.Drags = presence.Drags?.Where(d => d is { At.Length: 9 } && Array.TrueForAll(d.At, float.IsFinite)).Take(MostThings).ToArray();
        return presence;
    }
}

/// <summary>One connection of a session: whole messages in and out, each a header and maybe a payload.</summary>
internal sealed class SessionLink(WebSocket socket)
{
    public const int SmallMessage = 16 << 10;
    public const int BigMessage = 256 << 20;
    private const long MostQueued = 512L << 20;
    private const long TooBusyForPresence = 1 << 20;

    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _closed = new();
    private long _queued;

    /// <summary>The biggest message to take, which is little until the other side is let in.</summary>
    public int MostBytes { get; set; } = SmallMessage;

    /// <summary>Puts a message in the queue. On any thread.</summary>
    public void Send(SessionMessage message, byte[]? payload = null) => Send(Pack(message, payload), message.Kind == SessionKind.Presence);

    public void Send(byte[] packed, bool canSkip = false)
    {
        if (canSkip && Interlocked.Read(ref _queued) > TooBusyForPresence) return;
        // The other side doesn't read any more. It can join again.
        if (Interlocked.Add(ref _queued, packed.Length) > MostQueued) Close();
        else _out.Writer.TryWrite(packed);
    }

    public static byte[] Pack(SessionMessage message, byte[]? payload = null)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(message, SessionProtocol.Json);
        var packed = new byte[4 + header.Length + (payload?.Length ?? 0)];
        BinaryPrimitives.WriteInt32LittleEndian(packed, header.Length);
        header.CopyTo(packed, 4);
        payload?.CopyTo(packed, 4 + header.Length);
        return packed;
    }

    /// <summary>Sends what's in the queue, then ends the connection.</summary>
    public void Finish() => _out.Writer.TryComplete();

    public void Close()
    {
        _out.Writer.TryComplete();
        _closed.Cancel();
    }

    /// <summary>Runs the connection until it ends. <paramref name="received" /> gets the messages one by one, on another thread.</summary>
    public async Task RunAsync(Action<SessionMessage, ReadOnlyMemory<byte>> received)
    {
        var sending = SendAsync();
        try
        {
            while (await ReceiveAsync() is { } bytes)
            {
                if (bytes.Length < 4 || BinaryPrimitives.ReadInt32LittleEndian(bytes) is var length && (length < 0 || length > bytes.Length - 4)) break;
                if (JsonSerializer.Deserialize<SessionMessage>(bytes.AsSpan(4, length), SessionProtocol.Json) is not { } message) break;
                received(message, bytes.AsMemory(4 + length));
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or JsonException or ObjectDisposedException)
        {
            // Gone, or not an editor. Either way it's over.
        }
        finally
        {
            Close();
            await sending;
        }
    }

    private async Task<byte[]?> ReceiveAsync()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(64 << 10);
        try
        {
            using var whole = new MemoryStream();
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(), _closed.Token);
                if (part.MessageType == WebSocketMessageType.Close || whole.Length + part.Count > MostBytes) return null;
                whole.Write(buffer, 0, part.Count);
                if (part.EndOfMessage) return whole.ToArray();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task SendAsync()
    {
        try
        {
            await foreach (var packed in _out.Reader.ReadAllAsync(_closed.Token))
            {
                await socket.SendAsync(packed, WebSocketMessageType.Binary, true, _closed.Token);
                Interlocked.Add(ref _queued, -packed.Length);
            }
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _closed.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The receiving side finds out too.
        }
    }
}
