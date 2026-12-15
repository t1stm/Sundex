using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenTK.Mathematics;

[assembly: DisableRuntimeMarshalling]

namespace Sundex.Physics;

/// <summary>The C surface in Physics/Native/sundex_physics.c.</summary>
internal static unsafe partial class Native
{
    private const string Library = "sundex_physics";

    public const int ShapeSensor = 1;
    public const int ShapeSensorEvents = 2;

    static Native() => NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);

    /// <summary>
    ///     Package consumers find the library through deps.json. A project reference only copies it
    ///     to runtimes/&lt;rid&gt;/native next to the app, which the host doesn't search, so look there too.
    /// </summary>
    private static nint Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (name != Library) return 0;
        if (NativeLibrary.TryLoad(name, assembly, searchPath, out var handle)) return handle;

        string os, file;
        if (OperatingSystem.IsWindows()) (os, file) = ("win", "sundex_physics.dll");
        else if (OperatingSystem.IsMacOS()) (os, file) = ("osx", "libsundex_physics.dylib");
        else (os, file) = ("linux", "libsundex_physics.so");
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

        var path = Path.Combine(AppContext.BaseDirectory, "runtimes", $"{os}-{arch}", "native", file);
        return NativeLibrary.TryLoad(path, out handle) ? handle : 0;
    }

    /// <summary>sundex_shape_desc.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ShapeDesc
    {
        public ulong Category;
        public ulong Mask;
        public ulong UserData;
        public float Friction;
        public float Restitution;
        public float Density;
        public int Flags;
    }

    /// <summary>b3Capsule: two sphere centres and a radius.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Capsule(Vector3 center1, Vector3 center2, float radius)
    {
        public Vector3 Center1 = center1;
        public Vector3 Center2 = center2;
        public float Radius = radius;
    }

    [LibraryImport(Library, EntryPoint = "sundex_world_create")]
    public static partial uint WorldCreate(Vector3 gravity, int workers);

    [LibraryImport(Library, EntryPoint = "sundex_world_destroy")]
    public static partial void WorldDestroy(uint world);

    [LibraryImport(Library, EntryPoint = "sundex_world_step")]
    public static partial void WorldStep(uint world, float dt, int substeps);

    [LibraryImport(Library, EntryPoint = "sundex_world_awake_body_count")]
    public static partial int WorldAwakeBodyCount(uint world);

    [LibraryImport(Library, EntryPoint = "sundex_world_sensor_events")]
    public static partial int WorldSensorEvents(uint world, SensorEvent* events, int capacity);

    [LibraryImport(Library, EntryPoint = "sundex_body_create")]
    public static partial ulong BodyCreate(uint world, int type, Vector3d position, Quaternion rotation, ulong userData);

    [LibraryImport(Library, EntryPoint = "sundex_body_destroy")]
    public static partial void BodyDestroy(ulong body);

    [LibraryImport(Library, EntryPoint = "sundex_body_get_transform")]
    [SuppressGCTransition]
    public static partial void BodyGetTransform(ulong body, Vector3d* position, Quaternion* rotation);

    [LibraryImport(Library, EntryPoint = "sundex_body_set_transform")]
    public static partial void BodySetTransform(ulong body, Vector3d position, Quaternion rotation);

    [LibraryImport(Library, EntryPoint = "sundex_body_get_velocity")]
    [SuppressGCTransition]
    public static partial void BodyGetVelocity(ulong body, Vector3* velocity);

    [LibraryImport(Library, EntryPoint = "sundex_body_set_velocity")]
    [SuppressGCTransition]
    public static partial void BodySetVelocity(ulong body, Vector3 velocity);

    [LibraryImport(Library, EntryPoint = "sundex_body_is_awake")]
    [SuppressGCTransition]
    public static partial int BodyIsAwake(ulong body);

    [LibraryImport(Library, EntryPoint = "sundex_body_apply_force")]
    [SuppressGCTransition]
    public static partial void BodyApplyForce(ulong body, Vector3 force, Vector3d point, int wake);

    [LibraryImport(Library, EntryPoint = "sundex_body_apply_impulse")]
    [SuppressGCTransition]
    public static partial void BodyApplyImpulse(ulong body, Vector3 impulse, Vector3d point, int wake);

    [LibraryImport(Library, EntryPoint = "sundex_body_get_angular_velocity")]
    [SuppressGCTransition]
    public static partial void BodyGetAngularVelocity(ulong body, Vector3* velocity);

    [LibraryImport(Library, EntryPoint = "sundex_body_set_angular_velocity")]
    [SuppressGCTransition]
    public static partial void BodySetAngularVelocity(ulong body, Vector3 velocity);

    [LibraryImport(Library, EntryPoint = "sundex_body_get_mass")]
    [SuppressGCTransition]
    public static partial float BodyGetMass(ulong body);

    [LibraryImport(Library, EntryPoint = "sundex_body_limit_mass")]
    [SuppressGCTransition]
    public static partial float BodyLimitMass(ulong body, float maxMass);

    [LibraryImport(Library, EntryPoint = "sundex_body_point_velocity")]
    [SuppressGCTransition]
    public static partial void BodyPointVelocity(ulong body, Vector3d point, Vector3* velocity);

    [LibraryImport(Library, EntryPoint = "sundex_body_wake_touching")]
    public static partial void BodyWakeTouching(ulong body);

    [LibraryImport(Library, EntryPoint = "sundex_body_set_damping")]
    [SuppressGCTransition]
    public static partial void BodySetDamping(ulong body, float linearDamping, float angularDamping);

    [LibraryImport(Library, EntryPoint = "sundex_shape_sphere")]
    public static partial ulong ShapeSphere(ulong body, ShapeDesc* desc, Vector3 center, float radius);

    [LibraryImport(Library, EntryPoint = "sundex_shape_capsule")]
    public static partial ulong ShapeCapsule(ulong body, ShapeDesc* desc, Vector3 center1, Vector3 center2, float radius);

    [LibraryImport(Library, EntryPoint = "sundex_shape_box")]
    public static partial ulong ShapeBox(ulong body, ShapeDesc* desc, Vector3 halfExtents, Vector3 center,
        Quaternion rotation);

    [LibraryImport(Library, EntryPoint = "sundex_shape_hull")]
    public static partial ulong ShapeHull(ulong body, ShapeDesc* desc, nint hull, Vector3 scale, Vector3 position,
        Quaternion rotation);

    [LibraryImport(Library, EntryPoint = "sundex_shape_mesh")]
    public static partial ulong ShapeMesh(ulong body, ShapeDesc* desc, nint mesh, Vector3 scale);

    [LibraryImport(Library, EntryPoint = "sundex_shape_height_field")]
    public static partial ulong ShapeHeightField(ulong body, ShapeDesc* desc, nint field);

    [LibraryImport(Library, EntryPoint = "sundex_shape_destroy")]
    public static partial void ShapeDestroy(ulong shape);

    [LibraryImport(Library, EntryPoint = "sundex_shape_is_valid")]
    [SuppressGCTransition]
    public static partial int ShapeIsValid(ulong shape);

    [LibraryImport(Library, EntryPoint = "sundex_shape_body")]
    [SuppressGCTransition]
    public static partial ulong ShapeBody(ulong shape);

    [LibraryImport(Library, EntryPoint = "sundex_shape_user_data")]
    [SuppressGCTransition]
    public static partial ulong ShapeUserData(ulong shape);

    [LibraryImport(Library, EntryPoint = "sundex_hull_create")]
    public static partial nint HullCreate(Vector3* points, int count);

    [LibraryImport(Library, EntryPoint = "sundex_hull_destroy")]
    public static partial void HullDestroy(nint hull);

    [LibraryImport(Library, EntryPoint = "sundex_mesh_create")]
    public static partial nint MeshCreate(Vector3* vertices, int vertexCount, int* indices, int triangleCount);

    [LibraryImport(Library, EntryPoint = "sundex_mesh_destroy")]
    public static partial void MeshDestroy(nint mesh);

    [LibraryImport(Library, EntryPoint = "sundex_height_field_create")]
    public static partial nint HeightFieldCreate(float* heights, int countX, int countZ, Vector3 scale,
        float minHeight, float maxHeight);

    [LibraryImport(Library, EntryPoint = "sundex_height_field_destroy")]
    public static partial void HeightFieldDestroy(nint field);

    [LibraryImport(Library, EntryPoint = "sundex_cast_ray")]
    public static partial int CastRay(uint world, Vector3d origin, Vector3 translation, ulong category, ulong mask,
        RayHit* hit);

    [LibraryImport(Library, EntryPoint = "sundex_mover_move")]
    public static partial int MoverMove(uint world, Vector3d* position, Vector3* velocity, Vector3 delta,
        Capsule* capsule, float minGroundY, float maxPush, ulong standingOn, ulong category, ulong mask);

    [LibraryImport(Library, EntryPoint = "sundex_mover_shove")]
    public static partial void MoverShove(uint world, Vector3d position, Vector3* velocity, Capsule* capsule,
        float minGroundY, float mass, float dt, ulong standingOn, ulong category, ulong mask);

    [LibraryImport(Library, EntryPoint = "sundex_mover_cast")]
    public static partial float MoverCast(uint world, Vector3d origin, Capsule* capsule, Vector3 translation,
        ulong category, ulong mask);

    [LibraryImport(Library, EntryPoint = "sundex_byte_count")]
    public static partial long ByteCount();
}
