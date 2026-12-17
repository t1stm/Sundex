using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using OpenTK.Mathematics;

namespace Sundex.Render3D.Landscape.Levels;

/// <summary>Camera pose transmitted over <see cref="LiveCameraLink" />.</summary>
public readonly record struct LiveCameraPose(Vector3 Position, float Yaw, float Pitch, float FovDegrees = 60f);

/// <summary>
///     Lightweight loopback UDP (<c>127.0.0.1</c>) camera link allowing <c>Sundex.Editor</c> to broadcast its live
///     camera pose to a running game window (or vice versa) without blocking.
/// </summary>
public sealed class LiveCameraLink : IDisposable
{
    public const int DefaultPort = 37914;
    private const uint PacketMagic = 0x4D435853u; // "SXCM"
    private const int PacketBytes = 28;

    private readonly UdpClient _udp;
    private readonly IPEndPoint _target;

    private LiveCameraLink(UdpClient udp, IPEndPoint target)
    {
        _udp = udp;
        _target = target;
    }

    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <summary>Creates a broadcaster sending camera poses to <c>127.0.0.1:<paramref name="port" /></c>.</summary>
    public static LiveCameraLink CreateSender(int port = DefaultPort)
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return new LiveCameraLink(udp, new IPEndPoint(IPAddress.Loopback, port));
    }

    /// <summary>Creates a non-blocking listener bound to <c>127.0.0.1:<paramref name="port" /></c> (0 picks an ephemeral port).</summary>
    public static LiveCameraLink CreateReceiver(int port = DefaultPort)
    {
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
        udp.Client.Blocking = false;
        return new LiveCameraLink(udp, new IPEndPoint(IPAddress.Loopback, port));
    }

    public void Send(in LiveCameraPose pose)
    {
        Span<byte> buf = stackalloc byte[PacketBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(buf[0..4], PacketMagic);
        BinaryPrimitives.WriteSingleLittleEndian(buf[4..8], pose.Position.X);
        BinaryPrimitives.WriteSingleLittleEndian(buf[8..12], pose.Position.Y);
        BinaryPrimitives.WriteSingleLittleEndian(buf[12..16], pose.Position.Z);
        BinaryPrimitives.WriteSingleLittleEndian(buf[16..20], pose.Yaw);
        BinaryPrimitives.WriteSingleLittleEndian(buf[20..24], pose.Pitch);
        BinaryPrimitives.WriteSingleLittleEndian(buf[24..28], pose.FovDegrees);
        try
        {
            _udp.Send(buf, _target);
        }
        catch (SocketException)
        {
            // Peer not listening; UDP link is best-effort.
        }
    }

    /// <summary>Drains any pending packets and outputs the most recent valid pose.</summary>
    public bool TryReceiveLatest(out LiveCameraPose pose)
    {
        pose = default;
        var received = false;
        var buf = new byte[64];
        while (_udp.Available > 0)
        {
            try
            {
                EndPoint remote = new IPEndPoint(IPAddress.Loopback, 0);
                var len = _udp.Client.ReceiveFrom(buf, ref remote);
                if (len < PacketBytes) continue;
                if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(0, 4)) != PacketMagic) continue;
                var px = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(4, 4));
                var py = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(8, 4));
                var pz = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(12, 4));
                var yaw = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(16, 4));
                var pitch = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(20, 4));
                var fov = BinaryPrimitives.ReadSingleLittleEndian(buf.AsSpan(24, 4));
                if (float.IsFinite(px) && float.IsFinite(py) && float.IsFinite(pz)
                    && float.IsFinite(yaw) && float.IsFinite(pitch) && float.IsFinite(fov))
                {
                    pose = new LiveCameraPose(new Vector3(px, py, pz), yaw, pitch, fov);
                    received = true;
                }
            }
            catch (SocketException)
            {
                break;
            }
        }
        return received;
    }

    public void Dispose() => _udp.Dispose();
}
