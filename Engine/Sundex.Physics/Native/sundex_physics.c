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

SUNDEX_API void sundex_body_apply_force(sundex_id body, b3Vec3 force, b3Pos point, int32_t wake)
{
    b3Body_ApplyForce(body_of(body), force, point, wake != 0);
}

SUNDEX_API void sundex_body_apply_impulse(sundex_id body, b3Vec3 impulse, b3Pos point, int32_t wake)
{
    b3Body_ApplyLinearImpulse(body_of(body), impulse, point, wake != 0);
}

SUNDEX_API void sundex_body_get_angular_velocity(sundex_id body, b3Vec3* velocity)
{
    *velocity = b3Body_GetAngularVelocity(body_of(body));
}

SUNDEX_API void sundex_body_set_angular_velocity(sundex_id body, b3Vec3 velocity)
{
    b3Body_SetAngularVelocity(body_of(body), velocity);
}

SUNDEX_API float sundex_body_get_mass(sundex_id body)
{
    return b3Body_GetMass(body_of(body));
}

/* The velocity of the body's point that is now at point: zero for static and sleeping bodies. */
SUNDEX_API void sundex_body_point_velocity(sundex_id body, b3Pos point, b3Vec3* velocity)
{
    *velocity = b3Body_GetWorldPointVelocity(body_of(body), point);
}

/* Scales the body's mass and inertia down to max_mass, until its shapes change. Returns its mass. */
SUNDEX_API float sundex_body_limit_mass(sundex_id body, float max_mass)
{
    b3BodyId id = body_of(body);
    b3MassData data = b3Body_GetMassData(id);
    if (data.mass <= max_mass) return data.mass;
    float scale = max_mass / data.mass;
    data.mass = max_mass;
    data.inertia.cx = b3MulSV(scale, data.inertia.cx);
    data.inertia.cy = b3MulSV(scale, data.inertia.cy);
    data.inertia.cz = b3MulSV(scale, data.inertia.cz);
    b3Body_SetMassData(id, data);
    return max_mass;
}

/*
    Wakes the bodies touching this one. A sleeping body stays where it is when the body holding it up
    is moved away with sundex_body_set_transform.
*/
SUNDEX_API void sundex_body_wake_touching(sundex_id body)
{
    b3BodyId id = body_of(body);
    b3ContactData contacts[16];
    int count = b3Body_GetContactData(id, contacts, 16);
    for (int i = 0; i < count; ++i)
    {
        b3BodyId a = b3Shape_GetBody(contacts[i].shapeIdA);
        b3Body_SetAwake(B3_ID_EQUALS(a, id) ? b3Shape_GetBody(contacts[i].shapeIdB) : a, true);
    }
}

SUNDEX_API void sundex_body_set_damping(sundex_id body, float linear_damping, float angular_damping)
{
    b3BodyId id = body_of(body);
    b3Body_SetLinearDamping(id, linear_damping);
    b3Body_SetAngularDamping(id, angular_damping);
}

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
                                      b3Vec3 center, b3Quat rotation)
{
    b3ShapeDef def = shape_def(desc);
    b3Transform transform = { center, rotation };
    b3BoxHull box = b3MakeTransformedBoxHull(half_extents.x, half_extents.y, half_extents.z, transform);
    return pack_shape(b3CreateHullShape(body_of(body), &def, &box.base));
}

/*
    The hull scaled, then turned, then moved to position. The world keeps its own copy of the hull, so
    the caller may free it afterwards.
*/
SUNDEX_API sundex_id sundex_shape_hull(sundex_id body, const sundex_shape_desc* desc, const b3HullData* hull,
                                       b3Vec3 scale, b3Vec3 position, b3Quat rotation)
{
    b3ShapeDef def = shape_def(desc);
    b3Transform transform = { position, rotation };
    return pack_shape(b3CreateTransformedHullShape(body_of(body), &def, hull, transform, scale));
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
    b3ShapeId shapes[SUNDEX_MOVER_PLANES];
    b3Vec3 points[SUNDEX_MOVER_PLANES];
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
        planes->shapes[planes->count] = shape;
        planes->points[planes->count] = results[i].point;
        planes->planes[planes->count++] = (b3CollisionPlane){ plane, FLT_MAX, 0.0f, true };
    }
    return true;
}

/*
    Pushes the dynamic bodies a mover at position walks into at velocity: level, up to the mover's own
    speed, and by at most max_impulse each. It pushes at the height of the body's centre, so a body
    slides away rather than tipping over. The body of the shape standing_on gets no push, since the
    push back through the mover's feet would cancel it. A mover that doesn't move into a body doesn't
    push it: what runs into the mover is sundex_mover_shove's.
*/
static void push_bodies(const mover_planes* planes, b3Pos position, b3Vec3 velocity, float max_impulse,
                        sundex_id standing_on)
{
    b3ShapeId ground = shape_of(standing_on);
    b3BodyId carrier = b3Shape_IsValid(ground) ? b3Shape_GetBody(ground) : b3_nullBodyId;
    for (int i = 0; i < planes->count; ++i)
    {
        b3Vec3 normal = planes->planes[i].plane.normal;
        if (normal.y >= planes->min_ground_y) continue;
        normal.y = 0.0f;
        float length = b3Length(normal);
        if (length < 0.5f) continue;
        normal = b3MulSV(1.0f / length, normal);
        if (b3Dot(velocity, normal) >= 0.0f) continue;

        b3BodyId body = b3Shape_GetBody(planes->shapes[i]);
        if (b3Body_GetType(body) != b3_dynamicBody || B3_ID_EQUALS(body, carrier)) continue;
        b3Pos point = b3OffsetPos(position, planes->points[i]);
        point.y = b3Body_GetWorldCenter(body).y;
        float closing = b3Dot(b3Sub(b3Body_GetWorldPointVelocity(body, point), velocity), normal);
        if (closing <= 0.0f) continue;
        float impulse = b3MinFloat(closing * b3Body_GetMass(body), max_impulse);
        b3Body_ApplyLinearImpulse(body, b3MulSV(-impulse, normal), point, true);
    }
}

/*
    Moves a capsule mover at *position by delta, sliding along whatever it touches, then clips
    *velocity against the surfaces it ends up touching so speed can't build up against a wall.
    Surfaces whose normal's y is below min_ground_y are walls. The capsule is relative to the
    position. Dynamic bodies in its way get a push of at most max_push newton-seconds, except the one
    it's standing on. Returns how many surfaces it touches.
    Follows the solve-then-cast loop of Box3D's geometric mover sample.
*/
SUNDEX_API int32_t sundex_mover_move(uint32_t world, b3Pos* position, b3Vec3* velocity, b3Vec3 delta,
                                     const b3Capsule* capsule, float min_ground_y, float max_push,
                                     sundex_id standing_on, uint64_t category, uint64_t mask)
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

    if (max_push > 0.0f) push_bodies(&planes, p, *velocity, max_push, standing_on);
    *position = p;
    *velocity = b3ClipVector(*velocity, planes.planes, planes.count);
    return planes.count;
}

static bool collect_dynamic_planes(b3ShapeId shape, const b3PlaneResult* results, int count, void* context)
{
    if (b3Body_GetType(b3Shape_GetBody(shape)) != b3_dynamicBody) return true;
    return collect_planes(shape, results, count, context);
}

/*
    Lets the dynamic bodies that reach a mover within dt shove it along. Each shares its level momentum
    with the mover, which weighs mass, as if the two stuck together: *velocity, the mover's, rises and
    the body slows down. One that has the mover against a wall stops. The body of the shape standing_on
    is left out.
*/
SUNDEX_API void sundex_mover_shove(uint32_t world, b3Pos position, b3Vec3* velocity, const b3Capsule* capsule,
                                   float min_ground_y, float mass, float dt, sundex_id standing_on,
                                   uint64_t category, uint64_t mask)
{
    /* Looks this far ahead, so a fast body shoves the mover before it's inside it. */
    const float margin = 0.15f;
    b3WorldId id = world_of(world);
    b3QueryFilter filter = { category, mask, 0, NULL };
    b3Capsule grown = *capsule;
    grown.radius += margin;
    mover_planes planes;
    planes.count = 0;
    planes.min_ground_y = min_ground_y;
    b3World_CollideMover(id, position, &grown, filter, collect_dynamic_planes, &planes);

    b3ShapeId ground = shape_of(standing_on);
    b3BodyId carrier = b3Shape_IsValid(ground) ? b3Shape_GetBody(ground) : b3_nullBodyId;
    for (int i = 0; i < planes.count; ++i)
    {
        b3Plane plane = planes.planes[i].plane;
        if (plane.normal.y >= min_ground_y) continue;
        b3Vec3 normal = { plane.normal.x, 0.0f, plane.normal.z };
        float length = b3Length(normal);
        if (length < 0.5f) continue;
        normal = b3MulSV(1.0f / length, normal);

        b3BodyId body = b3Shape_GetBody(planes.shapes[i]);
        if (B3_ID_EQUALS(body, carrier)) continue;
        b3Pos point = b3OffsetPos(position, planes.points[i]);
        float approach = b3Dot(b3Body_GetWorldPointVelocity(body, point), normal);
        float closing = approach - b3Dot(*velocity, normal);
        if (approach <= 0.0f || closing * dt <= margin - plane.offset) continue;

        float body_mass = b3Body_GetMass(body);
        b3Vec3 way = b3MulSV(approach * dt + 0.02f, normal);
        bool stuck = b3World_CastMover(id, position, capsule, way, filter, NULL, NULL) < 1.0f;
        float impulse = stuck ? approach * body_mass : closing * mass * body_mass / (mass + body_mass);
        point.y = b3Body_GetWorldCenter(body).y;
        b3Body_ApplyLinearImpulse(body, b3MulSV(-impulse, normal), point, true);
        if (!stuck) *velocity = b3MulAdd(*velocity, impulse / mass, normal);
    }
}

/* How far along translation the capsule mover at origin gets before it hits something, from 0 to 1. */
SUNDEX_API float sundex_mover_cast(uint32_t world, b3Pos origin, const b3Capsule* capsule, b3Vec3 translation,
                                   uint64_t category, uint64_t mask)
{
    b3QueryFilter filter = { category, mask, 0, NULL };
    return b3World_CastMover(world_of(world), origin, capsule, translation, filter, NULL, NULL);
}

SUNDEX_API int64_t sundex_byte_count(void) { return b3GetByteCount(); }
