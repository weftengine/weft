/*
 * Our C API over Jolt Physics (ThirdParty/jolt). It is written for what the engine needs, not as a mirror of Jolt: a world owns its job system, temp
 * allocator, layer filters and event queue; shapes, bodies, queries, a character controller, vehicles and drawbar joints are handles and plain structs.
 *
 * Built with JPH_DOUBLE_PRECISION (positions are `AjRVec3`, three doubles; rotations, scales and velocities are floats) and JPH_CROSS_PLATFORM_DETERMINISTIC
 * (see Native/jolt/CMakeLists.txt). Collision layers are part of the contract: a body is in `layers` (14 bits, a bit each) and collides with `mask`; two bodies
 * collide when each is in a layer the other's mask holds. Static bodies never collide with each other.
 *
 * Threads: Jolt runs contact and activation listeners on its worker threads inside aj_world_update, where managed code must not run, so they only append to a
 * queue that is drained with aj_events_take after the update. Nothing here is thread-safe except what is said: call it from one thread.
 * Errors: functions that can fail return false or null; none throws. A handle must not be used after it is destroyed.
 */
#ifndef WEFT_JOLT_H
#define WEFT_JOLT_H

#include <stdbool.h>
#include <stdint.h>

#ifndef WEFT_JOLT_API
#define WEFT_JOLT_API
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct AjVec3 { float x, y, z; } AjVec3;
typedef struct AjQuat { float x, y, z, w; } AjQuat;

/** A position: three doubles (Jolt is built with double precision). */
typedef struct AjRVec3 { double x, y, z; } AjRVec3;

typedef uint32_t AjBodyId;

/** The id of no body. */
#define AJ_INVALID_BODY 0xFFFFFFFFu

/** The collision layers a game can use (bits 0 to 13). */
#define AJ_LAYER_BITS 0x3FFFu

typedef struct AjWorld AjWorld;
typedef struct AjShape AjShape;
typedef struct AjCharacter AjCharacter;
typedef struct AjVehicle AjVehicle;
typedef struct AjJoint AjJoint;
typedef struct AjConstraint AjConstraint;

typedef enum AjMotionType
{
    AJ_MOTION_STATIC = 0,
    AJ_MOTION_KINEMATIC = 1,
    AJ_MOTION_DYNAMIC = 2,
} AjMotionType;

/* ---- The library ---- */

/** Registers Jolt's types. Once per process, before anything else; false if it failed. */
WEFT_JOLT_API bool aj_init(void);

/** Unregisters them. After every world and shape is gone. */
WEFT_JOLT_API void aj_shutdown(void);

/* ---- The world ---- */

typedef struct AjWorldDesc
{
    uint32_t maxBodies;
    uint32_t maxBodyPairs;
    uint32_t maxContactConstraints;
    /** Bytes of working memory for one update; a step that needs more allocates from the heap. */
    uint32_t tempBufferBytes;
    /** Worker threads of the job system (at least 1). The results do not depend on it. */
    int32_t threads;
    /** Events that can wait between two aj_events_take calls before activations are dropped and counted; contacts are always kept. */
    uint32_t eventCapacity;
    uint32_t velocitySteps;
    uint32_t positionSteps;
    AjVec3 gravity;
} AjWorldDesc;

WEFT_JOLT_API AjWorld* aj_world_create(const AjWorldDesc* desc);

/** Destroys the world with its bodies, constraints, characters and vehicles (shapes live on while someone holds them). */
WEFT_JOLT_API void aj_world_destroy(AjWorld* world);

/** Steps the simulation by `deltaTime` seconds, as one collision step. Returns 0, or a bit mask of Jolt's EPhysicsUpdateError (1 manifold cache, 2 body pair cache, 4 contact constraints full). */
WEFT_JOLT_API uint32_t aj_world_update(AjWorld* world, float deltaTime);

WEFT_JOLT_API void aj_world_set_gravity(AjWorld* world, AjVec3 gravity);
WEFT_JOLT_API AjVec3 aj_world_get_gravity(const AjWorld* world);

/** Writes the ids of the awake rigid bodies into `ids` (at most `capacity`) and returns how many there are in all. */
WEFT_JOLT_API uint32_t aj_world_get_active_bodies(const AjWorld* world, AjBodyId* ids, uint32_t capacity);

/* ---- Events ---- */

typedef enum AjEventKind
{
    /** Two bodies started touching (or a body entered a sensor): the position, normal and depth are those of the first contact point. */
    AJ_EVENT_CONTACT_ADDED = 1,
    /** They stopped (also when one of them goes to sleep). Only for pairs whose start was reported; position, normal and depth are zero. */
    AJ_EVENT_CONTACT_REMOVED = 2,
    /** A body woke up: `body1` is it. */
    AJ_EVENT_BODY_ACTIVATED = 3,
    AJ_EVENT_BODY_DEACTIVATED = 4,
} AjEventKind;

/** Set in `flags` of a contact event when one of the bodies is a sensor. */
#define AJ_EVENT_SENSOR 1u

typedef struct AjEvent
{
    int32_t kind;
    AjBodyId body1;
    AjBodyId body2;
    uint32_t flags;
    AjVec3 normal;
    float depth;
    /** How fast the two bodies approach each other along the normal at the first contact point, in metres per second (negative when they were moving apart). Zero for the other kinds. */
    float speed;
    /** The first contact point on body 1. */
    AjRVec3 position;
    uint64_t userData1;
    uint64_t userData2;
} AjEvent;

/** Moves up to `max` events, oldest first, into `out`; returns how many. Between updates, not during one. */
WEFT_JOLT_API uint32_t aj_events_take(AjWorld* world, AjEvent* out, uint32_t max);

/** How many events did not fit since the last call. Clears the count. */
WEFT_JOLT_API uint32_t aj_events_dropped(AjWorld* world);

/** Makes two bodies pass through each other (a truck and its trailer). Between updates only. */
WEFT_JOLT_API void aj_ignore_pair(AjWorld* world, AjBodyId a, AjBodyId b);
WEFT_JOLT_API void aj_allow_pair(AjWorld* world, AjBodyId a, AjBodyId b);

/* ---- Shapes: reference counted; every aj_shape_* function returns one reference (null on failure) that aj_shape_release gives back ---- */

WEFT_JOLT_API AjShape* aj_shape_box(AjVec3 halfExtents, float convexRadius);
WEFT_JOLT_API AjShape* aj_shape_sphere(float radius);
/** Along Y: a cylinder of `halfHeight` (without the caps) and a hemisphere on each end. */
WEFT_JOLT_API AjShape* aj_shape_capsule(float halfHeight, float radius);
WEFT_JOLT_API AjShape* aj_shape_cylinder(float halfHeight, float radius);
WEFT_JOLT_API AjShape* aj_shape_convex_hull(const AjVec3* points, uint32_t count);
/** Three indices per triangle. */
WEFT_JOLT_API AjShape* aj_shape_mesh(const AjVec3* vertices, uint32_t vertexCount, const uint32_t* indices, uint32_t triangleCount);
/** `size` by `size` heights row by row; a height of 1e30 or more is a hole. */
WEFT_JOLT_API AjShape* aj_shape_height_field(const float* heights, uint32_t size, AjVec3 offset, AjVec3 scale);
WEFT_JOLT_API AjShape* aj_shape_static_compound(AjShape* const* children, const AjVec3* positions, const AjQuat* rotations, uint32_t count);
/** The shape moved and turned inside its own space. */
WEFT_JOLT_API AjShape* aj_shape_offset(AjShape* shape, AjVec3 position, AjQuat rotation);
WEFT_JOLT_API AjShape* aj_shape_scaled(AjShape* shape, AjVec3 scale);
/** The shape with its center of mass moved by `offset`. */
WEFT_JOLT_API AjShape* aj_shape_offset_center_of_mass(AjShape* shape, AjVec3 offset);

/** A compound that can change (an attachment mounted on a truck): it starts as `first` at the origin, which is child 0. */
WEFT_JOLT_API AjShape* aj_mutable_compound(AjShape* first);
/** Adds a child and returns its index. */
WEFT_JOLT_API uint32_t aj_mutable_compound_add(AjShape* compound, AjShape* child, AjVec3 position, AjQuat rotation);
WEFT_JOLT_API void aj_mutable_compound_modify(AjShape* compound, uint32_t index, AjVec3 position, AjQuat rotation);
WEFT_JOLT_API void aj_mutable_compound_remove(AjShape* compound, uint32_t index);
/** Recomputes the center of mass after children changed. */
WEFT_JOLT_API void aj_mutable_compound_adjust_center_of_mass(AjShape* compound);

WEFT_JOLT_API void aj_shape_release(AjShape* shape);
WEFT_JOLT_API float aj_shape_volume(const AjShape* shape);
WEFT_JOLT_API AjVec3 aj_shape_center_of_mass(const AjShape* shape);
WEFT_JOLT_API bool aj_shape_is_valid_scale(const AjShape* shape, AjVec3 scale);
/** A mesh or a height field, or a shape with one in it: it has no mass, so a dynamic body cannot have it. */
WEFT_JOLT_API bool aj_shape_must_be_static(const AjShape* shape);

/* ---- Bodies ---- */

typedef struct AjBodyDesc
{
    AjShape* shape;
    AjRVec3 position;
    AjQuat rotation;
    AjMotionType motion;
    /** The collision layers the body is in, and the ones it collides with (AJ_LAYER_BITS). */
    uint32_t layers;
    uint32_t mask;
    /** Yours, whole: events report it back. */
    uint64_t userData;
    float friction;
    float restitution;
    float linearDamping;
    float angularDamping;
    float gravityFactor;
    /** A dynamic body's mass in kilograms; 0 takes it from the shape's volume and 1000 kg/m^3. */
    float mass;
    /** Does not collide: reports what is inside it. */
    bool sensor;
    /** Reports its contacts and when it wakes or sleeps (sensors always report contacts). */
    bool events;
    bool allowSleeping;
    /** Sweeps its whole path so a fast body cannot tunnel through a thin wall. */
    bool bullet;
    AjVec3 linearVelocity;
    AjVec3 angularVelocity;
    /** The degrees of freedom the body does not have, a bit each: 1, 2, 4 lock the movement along X, Y, Z of the world, 8, 16, 32 the turning around them. 0 locks nothing. */
    uint32_t lockedAxes;
    /** A dynamic body made asleep: it stays where it is until something touches it or wakes it. */
    bool startAsleep;
} AjBodyDesc;

/** Makes the body and adds it (awake, unless static). Returns AJ_INVALID_BODY if the world is full. */
WEFT_JOLT_API AjBodyId aj_body_create(AjWorld* world, const AjBodyDesc* desc);
WEFT_JOLT_API void aj_body_destroy(AjWorld* world, AjBodyId body);

WEFT_JOLT_API void aj_body_get_pose(const AjWorld* world, AjBodyId body, AjRVec3* position, AjQuat* rotation);
WEFT_JOLT_API void aj_body_set_pose(AjWorld* world, AjBodyId body, AjRVec3 position, AjQuat rotation);
/** Moves a kinematic body so that it arrives at the pose after `deltaTime` seconds, pushing what is in the way. */
WEFT_JOLT_API void aj_body_move_kinematic(AjWorld* world, AjBodyId body, AjRVec3 position, AjQuat rotation, float deltaTime);
WEFT_JOLT_API AjVec3 aj_body_get_linear_velocity(const AjWorld* world, AjBodyId body);
WEFT_JOLT_API void aj_body_set_linear_velocity(AjWorld* world, AjBodyId body, AjVec3 velocity);
WEFT_JOLT_API AjVec3 aj_body_get_angular_velocity(const AjWorld* world, AjBodyId body);
WEFT_JOLT_API void aj_body_set_angular_velocity(AjWorld* world, AjBodyId body, AjVec3 velocity);
/** For the next update only. */
WEFT_JOLT_API void aj_body_add_force(AjWorld* world, AjBodyId body, AjVec3 force);
WEFT_JOLT_API void aj_body_add_torque(AjWorld* world, AjBodyId body, AjVec3 torque);
WEFT_JOLT_API void aj_body_add_impulse(AjWorld* world, AjBodyId body, AjVec3 impulse);
WEFT_JOLT_API void aj_body_activate(AjWorld* world, AjBodyId body);
WEFT_JOLT_API bool aj_body_is_active(const AjWorld* world, AjBodyId body);
/** The body's shape (borrowed: the body holds the reference). */
WEFT_JOLT_API AjShape* aj_body_get_shape(const AjWorld* world, AjBodyId body);
/** Gives the body another shape; with `updateMass` its mass and inertia follow the shape's volume. */
WEFT_JOLT_API void aj_body_set_shape(AjWorld* world, AjBodyId body, AjShape* shape, bool updateMass);
/** The shape changed in place (a mutable compound): `previousCenterOfMass` is where its center of mass was. */
WEFT_JOLT_API void aj_body_notify_shape_changed(AjWorld* world, AjBodyId body, AjVec3 previousCenterOfMass);
/** Turns the reporting of the body's contacts and activations on or off (what AjBodyDesc.events set); contacts that began before are still reported when they end. Between updates only. */
WEFT_JOLT_API void aj_body_set_events(AjWorld* world, AjBodyId body, bool events);
/** A dynamic body's mass in kilograms (0 for the others). */
WEFT_JOLT_API float aj_body_get_mass(const AjWorld* world, AjBodyId body);
/** Sets the mass; the inertia is the body's shape's, scaled to it. */
WEFT_JOLT_API void aj_body_set_mass(AjWorld* world, AjBodyId body, float mass);

/* ---- Queries: `mask` picks the collision layers that count, `ignore` is a body the query passes through; sensors are never hit ---- */

typedef struct AjRayHit
{
    AjBodyId body;
    /** Of the length of the direction. */
    float fraction;
    AjVec3 normal;
} AjRayHit;

/** Casts a ray from `origin` along `direction` (its length is the range). */
WEFT_JOLT_API bool aj_raycast(const AjWorld* world, AjRVec3 origin, AjVec3 direction, uint32_t mask, AjBodyId ignore, AjRayHit* hit);

typedef struct AjCastHit
{
    AjBodyId body;
    float fraction;
    AjRVec3 point;
    AjVec3 normal;
} AjCastHit;

/** Sweeps a sphere from `origin` along `direction`; the first body it touches. */
WEFT_JOLT_API bool aj_cast_sphere(const AjWorld* world, AjRVec3 origin, AjVec3 direction, float radius, uint32_t mask, AjBodyId ignore, AjCastHit* hit);

/** Fills `ids` (at most `capacity`) with the bodies that touch a sphere, each once, and returns how many there are in all. */
WEFT_JOLT_API uint32_t aj_overlap_sphere(const AjWorld* world, AjRVec3 center, float radius, uint32_t mask, AjBodyId ignore, AjBodyId* ids, uint32_t capacity);
WEFT_JOLT_API uint32_t aj_overlap_box(const AjWorld* world, AjRVec3 center, AjQuat rotation, AjVec3 halfExtents, uint32_t mask, AjBodyId ignore, AjBodyId* ids, uint32_t capacity);

/* ---- Queries, the full form: any shape, every hit, contact data, several ignored bodies, triggers ---- */

/** Set in AjQueryFilter.flags: sensors (triggers) are hit too (the queries above never hit them). */
#define AJ_QUERY_TRIGGERS 1u
/** Set in AjQueryFilter.flags: a hit on the back of a mesh or height field triangle counts (aj_raycast does that; the queries below skip them unless this is set). */
#define AJ_QUERY_BACK_FACES 2u

/** What a query looks at. A null filter is: every layer, no ignored body, no triggers, no back faces. */
typedef struct AjQueryFilter
{
    /** The collision layers that count. */
    uint32_t mask;
    uint32_t flags;
    /** Bodies the query passes through (`ignoreCount` ids, null for none). */
    const AjBodyId* ignore;
    uint32_t ignoreCount;
} AjQueryFilter;

/** One hit of the queries below. Which fields count depends on the query; the others are zero. */
typedef struct AjQueryHit
{
    AjBodyId body;
    /** Jolt's id of the part of the body's shape that was hit (a child of a compound); opaque, only equal or not. */
    uint32_t subShape;
    /** Rays and casts: how far along the direction the hit is, as a fraction of its length. */
    float fraction;
    /** Overlaps, and casts that start touching: how deep the shapes sink into each other (0 for a graze). */
    float penetration;
    /** Where it was hit, on the hit body's surface. */
    AjRVec3 point;
    /** The surface normal at the hit, pointing out of the hit body (towards the ray or the query shape). */
    AjVec3 normal;
} AjQueryHit;

/**
 * Every surface a ray crosses, nearest first, into `hits` (at most `capacity`). Returns how many there are in all, so that a result of more than `capacity` says it was cut. A body with several parts or
 * a mesh the ray goes in and out of is hit once for each. Like aj_raycast, convex shapes are solid (a ray that starts inside hits at fraction 0).
 */
WEFT_JOLT_API uint32_t aj_raycast_all(const AjWorld* world, AjRVec3 origin, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity);

/** Sweeps `shape` (in its own space, at `position` and `rotation`) along `direction`; the first body it touches. The shape is not scaled. */
WEFT_JOLT_API bool aj_cast_shape(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hit);

/** The same, for every body the shape touches on its way: the nearest hit of each, nearest first, into `hits` (at most `capacity`); returns how many bodies there are in all. */
WEFT_JOLT_API uint32_t aj_cast_shape_all(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity);

/** The bodies that `shape` overlaps at this pose, deepest first, one hit each (the deepest contact of that body): the point, normal and penetration. Returns how many there are in all. */
WEFT_JOLT_API uint32_t aj_overlap_shape(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity);

/** Where a body's surface is nearest to a point. */
typedef struct AjClosestPoint
{
    /** On the body's surface (the nearest, or for a point inside a solid body the nearest the search found). */
    AjRVec3 point;
    /** The surface normal there, pointing out of the body. */
    AjVec3 normal;
    /** How far the query point is from `point`; 0 when it is inside. */
    float distance;
    /** The point is inside the body's shape (solid shapes only: a mesh has no inside). */
    bool inside;
} AjClosestPoint;

/** The point of the body's shape nearest to `point`, if it is within `maxDistance`; false when it is farther or the body does not exist. */
WEFT_JOLT_API bool aj_closest_point(const AjWorld* world, AjBodyId body, AjRVec3 point, float maxDistance, AjClosestPoint* result);

/** The bodies whose shape contains the point, each once, into `ids` (at most `capacity`); returns how many there are in all. A mesh contains nothing. Only `filter`'s mask, ignore list and triggers count. */
WEFT_JOLT_API uint32_t aj_collide_point(const AjWorld* world, AjRVec3 point, const AjQueryFilter* filter, AjBodyId* ids, uint32_t capacity);

/**
 * The triangles of a body's shape in world space (the body's position, rotation and the shape's scale applied; compound shapes, scaled shapes and meshes included, built with
 * Jolt's own triangle iteration) that touch a box. Positions are written relative to `origin` (so that a body far from the world's origin keeps its precision) as floats, three
 * AjVec3 for each triangle, wound counter-clockwise seen from outside (the normal of (b - a) x (c - a) points out). `boxMin` and `boxMax` are the box's corners relative to `origin`;
 * a triangle is written when its bounds overlap the box. At most `capacity` triangles are written (`vertices` needs 3 times as many AjVec3); the count of all that overlap is returned,
 * so that a call with capacity 0 sizes the buffer. Zero for a body that does not exist. Shapes that have no triangles of their own (a sensor's) are written as any other.
 */
WEFT_JOLT_API uint32_t aj_body_get_triangles(const AjWorld* world, AjBodyId body, AjRVec3 origin, AjVec3 boxMin, AjVec3 boxMax, AjVec3* vertices, uint32_t capacity);

/* ---- Character controller (Jolt's CharacterVirtual): a capsule that slides, climbs stairs and slopes and sticks to the ground ---- */

typedef struct AjCharacterDesc
{
    /** Feet to top; at least twice the radius. */
    float height;
    float radius;
    float maxSlopeRadians;
    float mass;
    float maxStrength;
    /** The feet. */
    AjRVec3 position;
    AjQuat rotation;
    uint32_t layers;
    uint32_t mask;
} AjCharacterDesc;

WEFT_JOLT_API AjCharacter* aj_character_create(AjWorld* world, const AjCharacterDesc* desc);
WEFT_JOLT_API void aj_character_destroy(AjCharacter* character);
/** Moves toward `velocity` (world space, m/s) for `deltaTime`: slides, steps up stairs (up to 0.4 m), sticks to the floor going down. */
WEFT_JOLT_API void aj_character_step(AjCharacter* character, float deltaTime, AjVec3 velocity);
WEFT_JOLT_API AjRVec3 aj_character_get_position(const AjCharacter* character);
WEFT_JOLT_API void aj_character_set_position(AjCharacter* character, AjRVec3 position);
WEFT_JOLT_API void aj_character_set_rotation(AjCharacter* character, AjQuat rotation);
/** The velocity it actually moved with in the last step. */
WEFT_JOLT_API AjVec3 aj_character_get_velocity(const AjCharacter* character);
/** Stands on something that holds it (not a slope too steep to stand on). */
WEFT_JOLT_API bool aj_character_is_supported(const AjCharacter* character);
WEFT_JOLT_API AjVec3 aj_character_get_ground_velocity(const AjCharacter* character);

/* ---- Vehicles (Jolt's VehicleConstraint, wheeled or tracked) ---- */

typedef struct AjWheelDesc
{
    /** The wheel's attachment point in the body's space: its center with the suspension extended, plus the travel. */
    AjVec3 position;
    float radius;
    float width;
    float suspensionMaxLength;
    float springFrequency;
    float springDamping;
    /** Wheeled: the angle at full steering, radians. */
    float maxSteer;
    float maxBrakeTorque;
    float maxHandbrakeTorque;
    float inertia;
    /** Scales Jolt's tire grip (a track's friction). */
    float friction;
} AjWheelDesc;

typedef struct AjDifferentialDesc
{
    /** Wheel indices; -1 for none. */
    int32_t leftWheel;
    int32_t rightWheel;
    float ratio;
    float engineTorqueRatio;
} AjDifferentialDesc;

typedef struct AjTrackDesc
{
    uint32_t drivenWheel;
    const uint32_t* wheels;
    uint32_t wheelCount;
    float ratio;
    float maxBrakeTorque;
} AjTrackDesc;

typedef struct AjVehicleDesc
{
    bool tracked;
    const AjWheelDesc* wheels;
    uint32_t wheelCount;
    float maxPitchRollRadians;
    float engineMaxTorque;
    float engineMinRpm;
    float engineMaxRpm;
    float engineInertia;
    /** The engine's torque as a share of the maximum at 17 evenly spaced points from 0 to the maximum rpm. */
    float torqueCurve[17];
    /** Torque the clutch carries per rad/s it slips. */
    float clutchStrength;
    /** Wheeled: a differential per axle of powered wheels. */
    const AjDifferentialDesc* differentials;
    uint32_t differentialCount;
    /** Tracked: the left (+X) and right track. */
    AjTrackDesc tracks[2];
} AjVehicleDesc;

typedef struct AjWheelState
{
    bool contact;
    float angularVelocity;
    float steerAngle;
    float suspensionLength;
    /** The suspension's impulse in the last step: divide by the step for newtons. */
    float suspensionLambda;
    /** The tire's longitudinal grip at a slip of 0.1 (0 for a track's wheel). */
    float grip;
    AjRVec3 contactPoint;
    AjVec3 contactNormal;
    AjBodyId contactBody;
    /** Where the wheel is in the body's space, with its axle along -X. */
    AjVec3 localPosition;
    AjQuat localRotation;
} AjWheelState;

/** Makes the vehicle on a dynamic body and adds it to the world; the transmission starts in neutral. */
WEFT_JOLT_API AjVehicle* aj_vehicle_create(AjWorld* world, AjBodyId body, const AjVehicleDesc* desc);
WEFT_JOLT_API void aj_vehicle_destroy(AjVehicle* vehicle);

/** The gear the game drives through: a signed overall ratio (0 is neutral) and how far the clutch is engaged (0 to 1). Jolt's transmission keeps one forward and one reverse gear, rewritten here. */
WEFT_JOLT_API void aj_vehicle_set_gearbox(AjVehicle* vehicle, float ratio, float clutch);
/** Wheeled: the inputs for the next step (the steering is each wheel's `aj_vehicle_set_wheel_steer`). */
WEFT_JOLT_API void aj_vehicle_drive_wheeled(AjVehicle* vehicle, float forward, float brake, float handbrake);
/** Tracked: the speed ratios of the left and right track (not 0). */
WEFT_JOLT_API void aj_vehicle_drive_tracked(AjVehicle* vehicle, float forward, float left, float right, float brake);
WEFT_JOLT_API void aj_vehicle_set_wheel_steer(AjVehicle* vehicle, uint32_t wheel, float angleRadians);
WEFT_JOLT_API void aj_vehicle_set_wheel_brake(AjVehicle* vehicle, uint32_t wheel, float torque);

WEFT_JOLT_API float aj_vehicle_get_engine_rpm(const AjVehicle* vehicle);
/** The engine's torque at this throttle (0 to 1), in newton meters. */
WEFT_JOLT_API float aj_vehicle_get_engine_torque(const AjVehicle* vehicle, float throttle);
WEFT_JOLT_API float aj_vehicle_get_gear_ratio(const AjVehicle* vehicle);
WEFT_JOLT_API int32_t aj_vehicle_get_gear(const AjVehicle* vehicle);
WEFT_JOLT_API bool aj_vehicle_get_wheel_state(const AjVehicle* vehicle, uint32_t wheel, AjWheelState* state);

/* ---- A drawbar: the point of one body held to a point of another, free to swing within limits ---- */

typedef struct AjDrawbarDesc
{
    AjBodyId bodyA;
    AjBodyId bodyB;
    /** The joint's frame on each body, in the world: a position and the X and Y axes. */
    AjRVec3 positionA;
    AjVec3 axisXA;
    AjVec3 axisYA;
    AjRVec3 positionB;
    AjVec3 axisXB;
    AjVec3 axisYB;
    /** The swing about the frame's X, Y and Z, radians either way. */
    AjVec3 angularLimits;
} AjDrawbarDesc;

WEFT_JOLT_API AjJoint* aj_drawbar_create(AjWorld* world, const AjDrawbarDesc* desc);
WEFT_JOLT_API void aj_drawbar_destroy(AjJoint* joint);

/* ---- Constraints (joints): two bodies held to each other, or one held to the world ---- */

typedef enum AjConstraintKind
{
    /** The two frames are one: no movement, no turning. */
    AJ_CONSTRAINT_FIXED = 0,
    /** The two anchors are one point; the bodies turn freely about it (a ball joint). */
    AJ_CONSTRAINT_POINT = 1,
    /** Turn about the frame's X axis only (a door, a wheel); limits in radians, relative to the pose the constraint was made in. */
    AJ_CONSTRAINT_HINGE = 2,
    /** Move along the frame's X axis only (a drawer, a piston); limits in metres, relative to the pose the constraint was made in. */
    AJ_CONSTRAINT_SLIDER = 3,
    /** The two anchors keep a distance between a minimum and a maximum (a rope; a spring with a soft limit); the bodies turn freely. */
    AJ_CONSTRAINT_DISTANCE = 4,
    /** The X axes of the two frames stay within a half angle of each other (a shoulder with no twist limit). */
    AJ_CONSTRAINT_CONE = 5,
    /** The X axis is the twist axis: a swing cone (a half angle about the frame's Y and about its Z) and a twist range (a limb). */
    AJ_CONSTRAINT_SWING_TWIST = 6,
    /** Each of the three movements and three turnings is fixed, free or limited. */
    AJ_CONSTRAINT_SIX_DOF = 7,
} AjConstraintKind;

typedef enum AjMotorMode
{
    AJ_MOTOR_OFF = 0,
    /** Drives to a target speed (rad/s for a hinge and a swing-twist's twist, m/s for a slider). */
    AJ_MOTOR_VELOCITY = 1,
    /** Drives to a target angle (rad) or position (m), like a spring of the given frequency and damping. */
    AJ_MOTOR_POSITION = 2,
} AjMotorMode;

/** How an axis of a six-DOF constraint moves. */
typedef enum AjAxisMode
{
    AJ_AXIS_FIXED = 0,
    AJ_AXIS_FREE = 1,
    AJ_AXIS_LIMITED = 2,
} AjAxisMode;

/** What bounds a constraint's movement. Which of the fields count depends on the kind; the others are ignored. It can change after the constraint was made (aj_constraint_set_limits). */
typedef struct AjConstraintLimits
{
    /**
     * Hinge: the angle range in radians (min no more than 0 and max no less than 0; -pi to pi is free). Slider: the position range in metres (the same rule; -1e30 to 1e30 is free).
     * Distance: the shortest and longest distance in metres (a negative one is the distance the constraint was made at). Swing-twist: the twist range in radians (-pi to pi).
     */
    float min;
    float max;
    /** Cone: the half angle in radians. Swing-twist: the half angle of the swing cone about the frame's Y axis (`swingNormal`) and about its Z axis (`swingPlane`). */
    float swingNormal;
    float swingPlane;
    /** A soft limit (hinge, slider, distance, six-DOF translation): the frequency of its spring in hertz, and its damping ratio. A frequency of 0 is a hard limit. */
    float springFrequency;
    float springDamping;
    /** Six-DOF: an AjAxisMode for the movement along X, Y, Z of the frame and the turning about them, and the range of each limited axis (metres or radians; the swing axes Y and Z are symmetric about 0). */
    uint8_t axisMode[6];
    float axisMin[6];
    float axisMax[6];
} AjConstraintLimits;

/** A motor (hinge, slider, and the twist of a swing-twist). It can change after the constraint was made (aj_constraint_set_motor). */
typedef struct AjConstraintMotor
{
    /** An AjMotorMode. */
    int32_t mode;
    /** The target speed or position (see AjMotorMode). */
    float target;
    /** The most force (slider, newtons) or torque (hinge and twist, newton metres) it uses; 0 is no limit. */
    float maxForce;
    /** Position mode: the frequency in hertz and damping ratio of the spring that pulls to the target (0 takes 4 Hz and 1). */
    float springFrequency;
    float springDamping;
} AjConstraintMotor;

/**
 * What a constraint is made of. Frames are in the world: each body's frame is a position and the X and Y axes (Z follows); for the kinds that have an axis (hinge, slider, cone, swing-twist) it is the frame's X
 * axis, and Y is the one a limit measures from. Both frames are given in world space, from the poses the bodies have now, so that how they sit at this moment is the constraint's rest: a hinge angle of 0, a
 * slider position of 0. If the two frames differ the constraint pulls them together. The state it reports is of body B relative to body A.
 */
typedef struct AjConstraintDesc
{
    /** An AjConstraintKind. */
    int32_t kind;
    /** Either may be AJ_INVALID_BODY: the world, which does not move. */
    AjBodyId bodyA;
    AjBodyId bodyB;
    AjRVec3 positionA;
    AjVec3 axisXA;
    AjVec3 axisYA;
    AjRVec3 positionB;
    AjVec3 axisXB;
    AjVec3 axisYB;
    AjConstraintLimits limits;
    AjConstraintMotor motor;
} AjConstraintDesc;

/** What a constraint is doing now. */
typedef struct AjConstraintState
{
    /** Hinge and swing-twist twist: the angle (radians); slider: the position along the axis (metres); distance: the distance between the anchors (metres); cone: the angle between the two axes (radians). Else 0. */
    float value;
    /** How fast `value` changes (rad/s or m/s). */
    float velocity;
    /** The impulse (newton seconds) that held the anchors together during the last step, with a slider's or distance's limit and motor included; divide by the step for a force. */
    float positionImpulse;
    /** The angular impulse (newton metre seconds) that held the turning in the last step, limits and motors included; divide by the step for a torque. */
    float rotationImpulse;
} AjConstraintState;

/** Makes the constraint and adds it to the world (enabled); null if a body does not exist, the kind is unknown or both bodies are the world. It is gone with a body it holds (the handle lives on, doing nothing). */
WEFT_JOLT_API AjConstraint* aj_constraint_create(AjWorld* world, const AjConstraintDesc* desc);
/** Removes it. Handles of a world that was destroyed are gone with it. */
WEFT_JOLT_API void aj_constraint_destroy(AjConstraint* constraint);
/** Whether the constraint is still in the world (false once a body it held was destroyed). */
WEFT_JOLT_API bool aj_constraint_is_alive(const AjConstraint* constraint);
/** A disabled constraint does nothing and holds nothing. Enabling wakes the bodies. */
WEFT_JOLT_API void aj_constraint_set_enabled(AjConstraint* constraint, bool enabled);
WEFT_JOLT_API bool aj_constraint_get_enabled(const AjConstraint* constraint);
/** Changes the limits of a constraint that was made; the rest pose it measures from stays what it was. */
WEFT_JOLT_API void aj_constraint_set_limits(AjConstraint* constraint, const AjConstraintLimits* limits);
/** Changes the motor (kinds without one ignore it); wakes the bodies. */
WEFT_JOLT_API void aj_constraint_set_motor(AjConstraint* constraint, const AjConstraintMotor* motor);
/** Reads the state after the last update; false when the constraint is gone. */
WEFT_JOLT_API bool aj_constraint_get_state(const AjConstraint* constraint, AjConstraintState* state);
/** How many constraints the world holds (all of the kinds: drawbars and vehicles too). */
WEFT_JOLT_API uint32_t aj_world_get_constraint_count(const AjWorld* world);

/* ---- Ragdolls: a tree of bodies held to each other by swing-twist constraints (Jolt's Ragdoll over a skeleton of the parts) ---- */

typedef struct AjRagdoll AjRagdoll;

/** A part's pose in the world. */
typedef struct AjPartPose
{
    AjRVec3 position;
    AjQuat rotation;
} AjPartPose;

/** One body of a ragdoll and the joint that holds it to its parent. All the numbers are in the world, as they are when the ragdoll is made (its pose at that moment is the rest of every joint). */
typedef struct AjRagdollPartDesc
{
    /** The part this one hangs from: an index below its own. The root is part 0 and has -1. */
    int32_t parent;
    /** The body's shape, in the body's own space (borrowed: the body holds its own reference). A capsule or any convex shape. */
    AjShape* shape;
    AjRVec3 position;
    AjQuat rotation;
    /** Kilograms. */
    float mass;
    /** The joint to the parent (not used by the root): where it is, its twist axis (the frame's X) and a plane axis (its Y, a right angle to the twist axis); the swing cone is about Y (`swingNormal`) and about Z (`swingPlane`). */
    AjRVec3 anchor;
    AjVec3 twistAxis;
    AjVec3 planeAxis;
    /** The twist range in radians (each within -pi to pi, min no more than max) and the half angles of the swing cone in radians. */
    float twistMin;
    float twistMax;
    float swingNormal;
    float swingPlane;
    /** The most torque, in newton metres, that rubs the joint when no motor drives it: a limp joint does not swing for ever. */
    float frictionTorque;
} AjRagdollPartDesc;

typedef struct AjRagdollDesc
{
    const AjRagdollPartDesc* parts;
    uint32_t partCount;
    /** The collision layers every part is in, and the ones they collide with (AJ_LAYER_BITS). */
    uint32_t layers;
    uint32_t mask;
    /** Yours, whole: every part's events report it back. */
    uint64_t userData;
    float friction;
    float restitution;
    float linearDamping;
    float angularDamping;
    /** The parts report their contacts and when they wake or sleep. */
    bool events;
    bool allowSleeping;
    /** The parts do not push, are moved by aj_ragdoll_follow (hitboxes) instead of simulated; aj_ragdoll_set_kinematic changes it. */
    bool kinematic;
} AjRagdollDesc;

/** What a part's joint is doing: the twist angle and the swing angles about the frame's Y and Z (radians), measured from the pose the ragdoll was made in. */
typedef struct AjRagdollJointState
{
    float twist;
    float swingNormal;
    float swingPlane;
} AjRagdollJointState;

/**
 * Makes the bodies and joints of a ragdoll, at the poses of `desc`: stabilizes the masses, gives the parts the collision rules that keep a part from colliding with its parent and with any part it overlaps in this pose.
 * It is not in the world yet (aj_ragdoll_add). Null when the world has no room for the bodies or the description is not valid (no parts, a parent that does not come first, a part without a shape).
 */
WEFT_JOLT_API AjRagdoll* aj_ragdoll_create(AjWorld* world, const AjRagdollDesc* desc);
/** Takes it out of the world if it is in, and destroys its bodies and joints. Before the world is destroyed or after: a world's destruction takes the ragdolls that are left. */
WEFT_JOLT_API void aj_ragdoll_destroy(AjRagdoll* ragdoll);
WEFT_JOLT_API uint32_t aj_ragdoll_part_count(const AjRagdoll* ragdoll);
/** The body of a part: every aj_body_* function works on it (impulses, velocities, user data and events). AJ_INVALID_BODY for a part that does not exist. */
WEFT_JOLT_API AjBodyId aj_ragdoll_get_body(const AjRagdoll* ragdoll, uint32_t part);
/** Puts its bodies and joints in the world, awake (or asleep when `activate` is false). */
WEFT_JOLT_API void aj_ragdoll_add(AjRagdoll* ragdoll, bool activate);
/** Takes them out of the world. The ragdoll stays and can be added again. */
WEFT_JOLT_API void aj_ragdoll_remove(AjRagdoll* ragdoll);
WEFT_JOLT_API bool aj_ragdoll_is_in_world(const AjRagdoll* ragdoll);
/** Puts every part at its pose at once (`poses` has a pose for each part) and forgets the joints' history; velocities are kept. */
WEFT_JOLT_API void aj_ragdoll_set_pose(AjRagdoll* ragdoll, const AjPartPose* poses);
WEFT_JOLT_API void aj_ragdoll_get_pose(const AjRagdoll* ragdoll, AjPartPose* poses);
/** Gives each part a velocity (a null array is zero for every part). */
WEFT_JOLT_API void aj_ragdoll_set_velocities(AjRagdoll* ragdoll, const AjVec3* linear, const AjVec3* angular);
/** Hitboxes: the parts are kinematic bodies (moved by aj_ragdoll_follow, pushing what is in the way) or dynamic ones again. */
WEFT_JOLT_API void aj_ragdoll_set_kinematic(AjRagdoll* ragdoll, bool kinematic);
/** Moves kinematic parts to `poses` so that they arrive after `deltaTime` seconds (at once when it is 0). */
WEFT_JOLT_API void aj_ragdoll_follow(AjRagdoll* ragdoll, const AjPartPose* poses, float deltaTime);
/**
 * Powers the joints toward a pose: `targets` is each part's rotation in the world (the position of the parts follows from the joints; the root is not driven), `strength` is 0 to 1: the spring that pulls each joint
 * gets stiffer, and the most torque it uses is `strength` times 40 newton metres for each kilogram of the parts it holds up (the part and all it carries), so that a joint of low strength sags under its load.
 * A strength of 0 turns the motors off, as aj_ragdoll_release does.
 */
WEFT_JOLT_API void aj_ragdoll_drive(AjRagdoll* ragdoll, const AjQuat* targets, float strength);
/** Turns every joint's motor off: the ragdoll is limp. */
WEFT_JOLT_API void aj_ragdoll_release(AjRagdoll* ragdoll);
/** Changes the layers the parts are in and collide with. */
WEFT_JOLT_API void aj_ragdoll_set_layers(AjRagdoll* ragdoll, uint32_t layers, uint32_t mask);
/** Wakes every part. */
WEFT_JOLT_API void aj_ragdoll_activate(AjRagdoll* ragdoll);
/** One or more parts are awake. */
WEFT_JOLT_API bool aj_ragdoll_is_active(const AjRagdoll* ragdoll);
/** The state of the joint that holds a part to its parent; false for the root and for a part that does not exist. */
WEFT_JOLT_API bool aj_ragdoll_get_joint_state(const AjRagdoll* ragdoll, uint32_t part, AjRagdollJointState* state);

/* ---- Debug drawing ---- */

/** A line, in world positions, with its color as bytes r, g, b, a (an AjDebugColor read as a little-endian uint32 is 0xAABBGGRR). */
typedef struct AjDebugLine
{
    AjRVec3 from;
    AjRVec3 to;
    uint32_t color;
    uint32_t padding;
} AjDebugLine;

/** A triangle, in world positions, wound counter-clockwise seen from outside, with its color as AjDebugLine's. */
typedef struct AjDebugTriangle
{
    AjRVec3 a;
    AjRVec3 b;
    AjRVec3 c;
    uint32_t color;
    uint32_t padding;
} AjDebugTriangle;

/** What aj_world_draw_debug puts in the collector. */
typedef struct AjDebugSettings
{
    /** Every body's shape. */
    bool shapes;
    /** Shapes as lines (their triangles' edges) instead of solid triangles. */
    bool wireframe;
    /** Color by motion type (static gray, kinematic green, dynamic by island, sleeping darker) instead of one color per body. */
    bool colorByMotion;
    bool boundingBoxes;
    bool centerOfMass;
    bool velocities;
    /** Joints, drawbars and vehicles (wheels, suspension, contact points). */
    bool constraints;
    /** The limits of the joints. */
    bool constraintLimits;
} AjDebugSettings;

/**
 * The lines and triangles that aj_world_draw_debug and aj_character_draw_debug add. There is one collector per process (Jolt allows one debug renderer at a time), made on first use and freed
 * by aj_shutdown. The pointers aj_debug_lines and aj_debug_triangles return stay valid until the next aj_debug_clear or draw call.
 */
WEFT_JOLT_API void aj_debug_clear(void);
WEFT_JOLT_API uint32_t aj_debug_line_count(void);
WEFT_JOLT_API const AjDebugLine* aj_debug_lines(void);
WEFT_JOLT_API uint32_t aj_debug_triangle_count(void);
WEFT_JOLT_API const AjDebugTriangle* aj_debug_triangles(void);

/** Adds what `settings` asks for to the collector. `camera` picks the level of detail of round shapes. Call aj_debug_clear first for a fresh picture. */
WEFT_JOLT_API void aj_world_draw_debug(AjWorld* world, const AjDebugSettings* settings, AjRVec3 camera);

/** Adds a shape (in its own space, at `position` and `rotation`) in a color (bytes r, g, b, a as AjDebugLine's). Round shapes get the level of detail of a camera at `position`. */
WEFT_JOLT_API void aj_shape_draw_debug(const AjShape* shape, AjRVec3 position, AjQuat rotation, uint32_t color, bool wireframe);

/** Adds the character's capsule (a character is not a body, so the world's drawing leaves it out). */
WEFT_JOLT_API void aj_character_draw_debug(const AjCharacter* character, bool wireframe);

#ifdef __cplusplus
}
#endif

#endif
