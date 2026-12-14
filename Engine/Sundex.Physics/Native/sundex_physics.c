/*
    The native side of Sundex.Physics: a flat C surface over Box3D, with ids packed into 64-bit
    integers and geometry behind opaque pointers, so the managed side needs none of Box3D's
    definition structs.

    box3d/ is erincatto/box3d at commit c49bcc63b0a4adabab43042cdcafd6cf9d5cedf3 (version 0.1.0),
    MIT, unmodified: its src/, include/ and LICENSE only. It is built with BOX3D_DOUBLE_PRECISION,
    so world positions (b3Pos) are doubles. Build with build/physics-native.sh.

    Threading: a world isn't thread-safe. The managed side calls each world from one thread at a
    time; Box3D steps on its own worker threads when a world has more than one worker.
*/
#include "box3d/box3d.h"
#include "box3d/collision.h"
#include "box3d/math_functions.h"

#include <float.h>
#include <string.h>

#if defined(_WIN32)
#define SUNDEX_API __declspec(dllexport)
#else
#define SUNDEX_API __attribute__((visibility("default")))
#endif

#ifndef BOX3D_DOUBLE_PRECISION
#error "Sundex.Physics passes world positions as doubles; build Box3D with BOX3D_DOUBLE_PRECISION"
#endif

_Static_assert(sizeof(b3WorldId) == 4, "world ids pack into 32 bits");
_Static_assert(sizeof(b3BodyId) == 8 && sizeof(b3ShapeId) == 8, "body and shape ids pack into 64 bits");

typedef uint64_t sundex_id;

static uint32_t pack_world(b3WorldId id) { uint32_t v; memcpy(&v, &id, sizeof v); return v; }
static b3WorldId world_of(uint32_t v) { b3WorldId id; memcpy(&id, &v, sizeof id); return id; }
static sundex_id pack_body(b3BodyId id) { sundex_id v; memcpy(&v, &id, sizeof v); return v; }
static b3BodyId body_of(sundex_id v) { b3BodyId id; memcpy(&id, &v, sizeof id); return id; }
static sundex_id pack_shape(b3ShapeId id) { sundex_id v; memcpy(&v, &id, sizeof v); return v; }
static b3ShapeId shape_of(sundex_id v) { b3ShapeId id; memcpy(&id, &v, sizeof id); return id; }

/* ---- worlds ---- */

SUNDEX_API uint32_t sundex_world_create(b3Vec3 gravity, int32_t workers)
{
    b3WorldDef def = b3DefaultWorldDef();
    def.gravity = gravity;
    def.workerCount = workers < 1 ? 1u : (uint32_t)workers;
    return pack_world(b3CreateWorld(&def));
}

SUNDEX_API void sundex_world_destroy(uint32_t world) { b3DestroyWorld(world_of(world)); }

SUNDEX_API void sundex_world_step(uint32_t world, float dt, int32_t substeps)
{
    b3World_Step(world_of(world), dt, substeps);
}

SUNDEX_API int32_t sundex_world_awake_body_count(uint32_t world)
{
    return b3World_GetAwakeBodyCount(world_of(world));
}

/* ---- bodies ---- */

SUNDEX_API sundex_id sundex_body_create(uint32_t world, int32_t type, b3Pos position, b3Quat rotation,
                                        uint64_t user_data)
{
    b3BodyDef def = b3DefaultBodyDef();
    def.type = (b3BodyType)type;
    def.position = position;
    def.rotation = rotation;
    def.userData = (void*)(uintptr_t)user_data;
    return pack_body(b3CreateBody(world_of(world), &def));
}

SUNDEX_API void sundex_body_destroy(sundex_id body) { b3DestroyBody(body_of(body)); }

SUNDEX_API void sundex_body_get_transform(sundex_id body, b3Pos* position, b3Quat* rotation)
{
    b3WorldTransform transform = b3Body_GetTransform(body_of(body));
    *position = transform.p;
    *rotation = transform.q;
}

SUNDEX_API void sundex_body_set_transform(sundex_id body, b3Pos position, b3Quat rotation)
{
    b3Body_SetTransform(body_of(body), position, rotation);
}

SUNDEX_API void sundex_body_get_velocity(sundex_id body, b3Vec3* velocity)
{
    *velocity = b3Body_GetLinearVelocity(body_of(body));
}

SUNDEX_API void sundex_body_set_velocity(sundex_id body, b3Vec3 velocity)
{
    b3Body_SetLinearVelocity(body_of(body), velocity);
}

SUNDEX_API int32_t sundex_body_is_awake(sundex_id body) { return b3Body_IsAwake(body_of(body)); }

/* ---- shapes ---- */

enum
{
    SUNDEX_SHAPE_SENSOR = 1,
    SUNDEX_SHAPE_SENSOR_EVENTS = 2
};

typedef struct sundex_shape_desc
{
    uint64_t category;
    uint64_t mask;
    uint64_t user_data;
    float friction;
    float restitution;
    float density;
    int32_t flags;
} sundex_shape_desc;

static b3ShapeDef shape_def(const sundex_shape_desc* desc)
{
    b3ShapeDef def = b3DefaultShapeDef();
    def.userData = (void*)(uintptr_t)desc->user_data;
    def.baseMaterial.friction = desc->friction;
    def.baseMaterial.restitution = desc->restitution;
    def.density = desc->density;
    def.filter.categoryBits = desc->category;
    def.filter.maskBits = desc->mask;
    def.isSensor = (desc->flags & SUNDEX_SHAPE_SENSOR) != 0;
    /* Box3D reports nothing for a sensor without its own events enabled. */
    def.enableSensorEvents = (desc->flags & (SUNDEX_SHAPE_SENSOR | SUNDEX_SHAPE_SENSOR_EVENTS)) != 0;
    return def;
}

SUNDEX_API sundex_id sundex_shape_sphere(sundex_id body, const sundex_shape_desc* desc, b3Vec3 center, float radius)
{
    b3ShapeDef def = shape_def(desc);
    b3Sphere sphere = { center, radius };
    return pack_shape(b3CreateSphereShape(body_of(body), &def, &sphere));
}

SUNDEX_API sundex_id sundex_shape_capsule(sundex_id body, const sundex_shape_desc* desc, b3Vec3 center1,
                                          b3Vec3 center2, float radius)
{
    b3ShapeDef def = shape_def(desc);
    b3Capsule capsule = { center1, center2, radius };
    return pack_shape(b3CreateCapsuleShape(body_of(body), &def, &capsule));
}

SUNDEX_API sundex_id sundex_shape_box(sundex_id body, const sundex_shape_desc* desc, b3Vec3 half_extents,
                                      b3Vec3 center)
{
    b3ShapeDef def = shape_def(desc);
    b3BoxHull box = b3MakeOffsetBoxHull(half_extents.x, half_extents.y, half_extents.z, center);
    return pack_shape(b3CreateHullShape(body_of(body), &def, &box.base));
}

/* The world keeps its own copy of the hull, so the caller may free it afterwards. */
SUNDEX_API sundex_id sundex_shape_hull(sundex_id body, const sundex_shape_desc* desc, const b3HullData* hull,
                                       b3Vec3 scale)
{
    b3ShapeDef def = shape_def(desc);
    if (scale.x == 1.0f && scale.y == 1.0f && scale.z == 1.0f)
        return pack_shape(b3CreateHullShape(body_of(body), &def, hull));
    return pack_shape(b3CreateTransformedHullShape(body_of(body), &def, hull, b3Transform_identity, scale));
}

/* The shape refers to the mesh, which must outlive it. */
SUNDEX_API sundex_id sundex_shape_mesh(sundex_id body, const sundex_shape_desc* desc, const b3MeshData* mesh,
                                       b3Vec3 scale)
{
    b3ShapeDef def = shape_def(desc);
    return pack_shape(b3CreateMeshShape(body_of(body), &def, mesh, scale));
}

/* The shape refers to the height field, which must outlive it. */
SUNDEX_API sundex_id sundex_shape_height_field(sundex_id body, const sundex_shape_desc* desc,
                                               const b3HeightFieldData* field)
{
    b3ShapeDef def = shape_def(desc);
    return pack_shape(b3CreateHeightFieldShape(body_of(body), &def, field));
}

SUNDEX_API void sundex_shape_destroy(sundex_id shape) { b3DestroyShape(shape_of(shape), true); }

SUNDEX_API int32_t sundex_shape_is_valid(sundex_id shape) { return b3Shape_IsValid(shape_of(shape)); }

SUNDEX_API sundex_id sundex_shape_body(sundex_id shape) { return pack_body(b3Shape_GetBody(shape_of(shape))); }

SUNDEX_API uint64_t sundex_shape_user_data(sundex_id shape)
{
    return (uint64_t)(uintptr_t)b3Shape_GetUserData(shape_of(shape));
}

/* ---- geometry ---- */

/* NULL when the points don't make a hull: fewer than four, flat, or too thin. */
SUNDEX_API b3HullData* sundex_hull_create(const b3Vec3* points, int32_t count)
{
    return b3CreateHull(points, count, B3_MAX_HULL_VERTICES);
}

SUNDEX_API void sundex_hull_destroy(b3HullData* hull) { b3DestroyHull(hull); }

SUNDEX_API b3MeshData* sundex_mesh_create(const b3Vec3* vertices, int32_t vertex_count, const int32_t* indices,
                                          int32_t triangle_count)
{
    b3MeshDef def = { 0 };
    def.vertices = (b3Vec3*)vertices;
    def.indices = (int32_t*)indices;
    def.vertexCount = vertex_count;
    def.triangleCount = triangle_count;
    def.identifyEdges = true;
    return b3CreateMesh(&def, NULL, 0);
}

SUNDEX_API void sundex_mesh_destroy(b3MeshData* mesh) { b3DestroyMesh(mesh); }

/* Heights are row-major, count_x per row; Box3D quantizes them to 16 bits over [min_height, max_height]. */
SUNDEX_API b3HeightFieldData* sundex_height_field_create(const float* heights, int32_t count_x, int32_t count_z,
                                                         b3Vec3 scale, float min_height, float max_height)
{
    b3HeightFieldDef def = { 0 };
    def.heights = (float*)heights;
    def.scale = scale;
    def.countX = count_x;
    def.countZ = count_z;
    def.globalMinimumHeight = min_height;
    def.globalMaximumHeight = max_height;
    return b3CreateHeightField(&def);
}

SUNDEX_API void sundex_height_field_destroy(b3HeightFieldData* field) { b3DestroyHeightField(field); }

/* ---- queries ---- */

typedef struct sundex_hit
{
    b3Pos point;
    b3Vec3 normal;
    float fraction;
    sundex_id shape;
    uint64_t user_data;
} sundex_hit;

/* The closest shape the ray hits, ignoring back faces of meshes and height fields. */
SUNDEX_API int32_t sundex_cast_ray(uint32_t world, b3Pos origin, b3Vec3 translation, uint64_t category,
                                   uint64_t mask, sundex_hit* hit)
{
    b3QueryFilter filter = { category, mask, 0, NULL };
    b3RayResult result = b3World_CastRayClosest(world_of(world), origin, translation, filter);
    if (!result.hit) return 0;
    hit->point = result.point;
    hit->normal = result.normal;
    hit->fraction = result.fraction;
    hit->shape = pack_shape(result.shapeId);
    hit->user_data = (uint64_t)(uintptr_t)b3Shape_GetUserData(result.shapeId);
    return 1;
}

typedef struct sundex_sensor_event
{
    sundex_id sensor;
    sundex_id visitor;
    int32_t begin;
    int32_t padding;
} sundex_sensor_event;

/*
    Copies up to capacity of the last step's sensor events, the begin events first, and returns how
    many there are in all. An end event's shapes may already be destroyed.
*/
SUNDEX_API int32_t sundex_world_sensor_events(uint32_t world, sundex_sensor_event* events, int32_t capacity)
{
    b3SensorEvents all = b3World_GetSensorEvents(world_of(world));
    int32_t n = 0;
    for (int32_t i = 0; i < all.beginCount; ++i, ++n)
        if (n < capacity)
            events[n] = (sundex_sensor_event){ pack_shape(all.beginEvents[i].sensorShapeId),
                                               pack_shape(all.beginEvents[i].visitorShapeId), 1, 0 };
    for (int32_t i = 0; i < all.endCount; ++i, ++n)
        if (n < capacity)
            events[n] = (sundex_sensor_event){ pack_shape(all.endEvents[i].sensorShapeId),
                                               pack_shape(all.endEvents[i].visitorShapeId), 0, 0 };
    return n;
}

/* ---- character movers ---- */

enum
{
    SUNDEX_MOVER_PLANES = 16,
    SUNDEX_MOVER_ITERATIONS = 5
};

typedef struct mover_planes
{
    b3CollisionPlane planes[SUNDEX_MOVER_PLANES];
    int count;
    float min_ground_y;
} mover_planes;

/*
    Keeps the planes the mover touches. A plane that faces up but is too steep to stand on becomes a
    vertical wall through the same point: otherwise the solver slides the capsule's round bottom up
    over ledges and steep slopes.
*/
static bool collect_planes(b3ShapeId shape, const b3PlaneResult* results, int count, void* context)
{
    (void)shape;
    mover_planes* planes = context;
    for (int i = 0; i < count && planes->count < SUNDEX_MOVER_PLANES; ++i)
    {
        b3Plane plane = results[i].plane;
        if (plane.normal.y > 0.0f && plane.normal.y < planes->min_ground_y)
        {
            b3Vec3 wall = { plane.normal.x, 0.0f, plane.normal.z };
            float length = b3Length(wall);
            if (length > 1e-4f)
            {
                wall = b3MulSV(1.0f / length, wall);
                plane.offset *= b3Dot(wall, plane.normal);
                plane.normal = wall;
            }
        }
        planes->planes[planes->count++] = (b3CollisionPlane){ plane, FLT_MAX, 0.0f, true };
    }
    return true;
}

/*
    Moves a capsule mover at *position by delta, sliding along whatever it touches, then clips
    *velocity against the surfaces it ends up touching so speed can't build up against a wall.
    Surfaces whose normal's y is below min_ground_y are walls. The capsule is relative to the
    position. Returns how many surfaces it touches.
    Follows the solve-then-cast loop of Box3D's geometric mover sample.
*/
SUNDEX_API int32_t sundex_mover_move(uint32_t world, b3Pos* position, b3Vec3* velocity, b3Vec3 delta,
                                     const b3Capsule* capsule, float min_ground_y, uint64_t category,
                                     uint64_t mask)
{
    const float tolerance = 0.001f;
    b3WorldId id = world_of(world);
    b3QueryFilter filter = { category, mask, 0, NULL };
    b3Pos p = *position;
    b3Pos target = b3OffsetPos(p, delta);
    mover_planes planes;
    planes.count = 0;
    planes.min_ground_y = min_ground_y;

    for (int i = 0; i < SUNDEX_MOVER_ITERATIONS; ++i)
    {
        planes.count = 0;
        b3World_CollideMover(id, p, capsule, filter, collect_planes, &planes);
        b3PlaneSolverResult solved = b3SolvePlanes(b3SubPos(target, p), planes.planes, planes.count);
        float fraction = b3World_CastMover(id, p, capsule, solved.delta, filter, NULL, NULL);
        b3Vec3 step = b3MulSV(fraction, solved.delta);
        p = b3OffsetPos(p, step);
        if (b3LengthSquared(step) < tolerance * tolerance) break;
    }

    *position = p;
    *velocity = b3ClipVector(*velocity, planes.planes, planes.count);
    return planes.count;
}

/* How far along translation the capsule mover at origin gets before it hits something, from 0 to 1. */
SUNDEX_API float sundex_mover_cast(uint32_t world, b3Pos origin, const b3Capsule* capsule, b3Vec3 translation,
                                   uint64_t category, uint64_t mask)
{
    b3QueryFilter filter = { category, mask, 0, NULL };
    return b3World_CastMover(world_of(world), origin, capsule, translation, filter, NULL, NULL);
}

SUNDEX_API int64_t sundex_byte_count(void) { return b3GetByteCount(); }
