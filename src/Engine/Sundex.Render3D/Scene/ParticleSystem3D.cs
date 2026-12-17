using System.Runtime.InteropServices;
using OpenTK.Mathematics;
using Sundex.Engine.Renderer.Buffers;

namespace Sundex.Render3D;

/// <summary>
///     Particles that respawn inside an emitter sphere and drift under gravity and turbulence. The GPU holds
///     them AoSoA(64): blocks of 64 positions-and-ages followed by 64 velocities-and-lifetimes.
/// </summary>
public sealed class ParticleSystem3D : IDisposable
{
    public const int BlockSize = 64;
    public const int StrideBytes = 32;

    public ParticleSystem3D(int count = 4096)
    {
        Count = (Math.Max(1, count) + BlockSize - 1) / BlockSize * BlockSize;
        ParticleBuffer = new GpuOnlyBuffer(BufferUsage.Storage | BufferUsage.Vertex, Count * StrideBytes);
    }

    public int Count { get; }
    public GpuOnlyBuffer ParticleBuffer { get; }
    public Vector3 EmitterCenter { get; set; } = new(0f, 2f, 0f);
    public float EmitterRadius { get; set; } = 3f;
    public Vector3 Velocity { get; set; } = new(0f, 0.4f, 0f);
    public float VelocitySpread { get; set; } = 0.3f;
    public Vector3 Gravity { get; set; }
    public float Turbulence { get; set; } = 0.6f;
    public float TurbulenceFrequency { get; set; } = 0.7f;
    public float Lifetime { get; set; } = 6f;
    public float Size { get; set; } = 0.035f;
    public Vector3 Color { get; set; } = new(1f, 0.8f, 0.45f);
    public float Intensity { get; set; } = 2f;

    internal bool Cleared { get; set; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SimPush
    {
        public Vector4 Emitter;
        public Vector4 Velocity;
        public Vector4 Gravity;
        public Vector4 Turbulence;
        public uint Count;
        public uint Seed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct DrawPush
    {
        public ulong Particles;
        public uint Count;
        public uint Pad;
        public Vector4 Right;
        public Vector4 Up;
        public Vector4 Color;
    }

    internal SimPush BuildSimPush(float time, float dt, uint seed) => new()
    {
        Emitter = new Vector4(EmitterCenter, EmitterRadius),
        Velocity = new Vector4(Velocity, Lifetime),
        Gravity = new Vector4(Gravity, VelocitySpread),
        Turbulence = new Vector4(Turbulence, TurbulenceFrequency, time, dt),
        Count = (uint)Count,
        Seed = seed
    };

    public void Dispose() => ParticleBuffer.Dispose();
}
