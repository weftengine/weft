// Our C API over Jolt Physics: see weft_jolt.h.

#include "weft_jolt.h"

#include <algorithm>
#include <atomic>
#include <cstring>
#include <deque>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include <Jolt/Jolt.h>

#include <Jolt/Core/Factory.h>
#include <Jolt/Core/JobSystemThreadPool.h>
#include <Jolt/Core/TempAllocator.h>
#include <Jolt/Math/Quat.h>
#include <Jolt/Physics/Body/BodyActivationListener.h>
#include <Jolt/Physics/Body/BodyCreationSettings.h>
#include <Jolt/Physics/Body/BodyLock.h>
#include <Jolt/Physics/Character/CharacterVirtual.h>
#include <Jolt/Physics/Collision/BroadPhase/BroadPhaseLayer.h>
#include <Jolt/Physics/Collision/CastResult.h>
#include <Jolt/Physics/Collision/CollidePointResult.h>
#include <Jolt/Physics/Collision/CollideShape.h>
#include <Jolt/Physics/Collision/CollisionCollectorImpl.h>
#include <Jolt/Physics/Collision/ContactListener.h>
#include <Jolt/Physics/Collision/ObjectLayer.h>
#include <Jolt/Physics/Collision/RayCast.h>
#include <Jolt/Physics/Collision/Shape/BoxShape.h>
#include <Jolt/Physics/Collision/Shape/CapsuleShape.h>
#include <Jolt/Physics/Collision/Shape/ConvexHullShape.h>
#include <Jolt/Physics/Collision/Shape/CylinderShape.h>
#include <Jolt/Physics/Collision/Shape/HeightFieldShape.h>
#include <Jolt/Physics/Collision/Shape/MeshShape.h>
#include <Jolt/Physics/Collision/Shape/MutableCompoundShape.h>
#include <Jolt/Physics/Collision/Shape/OffsetCenterOfMassShape.h>
#include <Jolt/Physics/Collision/Shape/RotatedTranslatedShape.h>
#include <Jolt/Physics/Collision/Shape/ScaledShape.h>
#include <Jolt/Physics/Collision/Shape/SphereShape.h>
#include <Jolt/Physics/Collision/Shape/StaticCompoundShape.h>
#include <Jolt/Physics/Collision/ShapeCast.h>
#include <Jolt/Physics/Collision/TransformedShape.h>
#include <Jolt/Physics/Constraints/ConeConstraint.h>
#include <Jolt/Physics/Constraints/DistanceConstraint.h>
#include <Jolt/Physics/Constraints/FixedConstraint.h>
#include <Jolt/Physics/Constraints/HingeConstraint.h>
#include <Jolt/Physics/Constraints/PointConstraint.h>
#include <Jolt/Physics/Constraints/SixDOFConstraint.h>
#include <Jolt/Physics/Constraints/SliderConstraint.h>
#include <Jolt/Physics/Constraints/SwingTwistConstraint.h>
#include <Jolt/Physics/Collision/GroupFilterTable.h>
#include <Jolt/Physics/PhysicsSettings.h>
#include <Jolt/Physics/PhysicsSystem.h>
#include <Jolt/Physics/Ragdoll/Ragdoll.h>
#include <Jolt/Physics/Vehicle/TrackedVehicleController.h>
#include <Jolt/Physics/Vehicle/VehicleCollisionTester.h>
#include <Jolt/Physics/Vehicle/VehicleConstraint.h>
#include <Jolt/Physics/Vehicle/WheeledVehicleController.h>
#include <Jolt/RegisterTypes.h>
#include <Jolt/Renderer/DebugRendererSimple.h>

using namespace JPH;

namespace
{
    // ---- Conversions -------------------------------------------------------------------------------------------------------------

    inline Vec3 ToJolt(AjVec3 v) { return Vec3(v.x, v.y, v.z); }
    inline Quat ToJolt(AjQuat q) { return Quat(q.x, q.y, q.z, q.w); }
    inline RVec3 ToJolt(AjRVec3 v) { return RVec3(v.x, v.y, v.z); }
    inline AjVec3 FromJolt(Vec3Arg v) { return AjVec3{ v.GetX(), v.GetY(), v.GetZ() }; }
    inline AjQuat FromJolt(QuatArg q) { return AjQuat{ q.GetX(), q.GetY(), q.GetZ(), q.GetW() }; }
    inline AjRVec3 FromJolt(RVec3Arg v) { return AjRVec3{ double(v.GetX()), double(v.GetY()), double(v.GetZ()) }; }

    inline Shape* ToJolt(AjShape* shape) { return reinterpret_cast<Shape*>(shape); }
    inline const Shape* ToJolt(const AjShape* shape) { return reinterpret_cast<const Shape*>(shape); }

    // A new shape comes with one reference, which the caller of the C API owns.
    AjShape* Own(const Shape* shape)
    {
        if (shape == nullptr)
        {
            return nullptr;
        }

        shape->AddRef();
        return reinterpret_cast<AjShape*>(const_cast<Shape*>(shape));
    }

    AjShape* Own(const ShapeSettings::ShapeResult& result) { return result.HasError() ? nullptr : Own(result.Get().GetPtr()); }

    // ---- Collision layers --------------------------------------------------------------------------------------------------------

    // An object layer is 32 bits: the low 16 are the body's group (its layers, 14 bits, with 0x4000 for a static body and 0x8000 for a sensor, which choose the broad phase
    // tree), the high 16 its mask. Two bodies collide when each is in a layer the other's mask holds, and they are not both static.
    constexpr uint32 cStaticBit = 0x4000u;
    constexpr uint32 cSensorBit = 0x8000u;
    constexpr uint32 cGroupMask = 0xFFFFu;

    ObjectLayer MakeObjectLayer(uint32 layers, uint32 mask, AjMotionType motion, bool sensor)
    {
        uint32 group = layers & AJ_LAYER_BITS;
        if (sensor)
        {
            group |= cSensorBit;
        }

        if (motion == AJ_MOTION_STATIC)
        {
            group |= cStaticBit;
        }

        return ObjectLayer(group | ((mask & AJ_LAYER_BITS) << 16));
    }

    class BroadPhaseLayers final : public BroadPhaseLayerInterface
    {
    public:
        uint GetNumBroadPhaseLayers() const override { return 3; } // 0 static, 1 sensor, 2 moving

        BroadPhaseLayer GetBroadPhaseLayer(ObjectLayer layer) const override
        {
            uint32 group = uint32(layer) & cGroupMask;
            if (group & cSensorBit)
            {
                return BroadPhaseLayer(1);
            }

            return BroadPhaseLayer((group & cStaticBit) ? 0 : 2);
        }

#if defined(JPH_EXTERNAL_PROFILE) || defined(JPH_PROFILE_ENABLED)
        const char* GetBroadPhaseLayerName(BroadPhaseLayer layer) const override
        {
            static const char* names[] = { "static", "sensor", "moving" };
            return names[(BroadPhaseLayer::Type)layer];
        }
#endif
    };

    class PairFilter final : public ObjectLayerPairFilter
    {
    public:
        bool ShouldCollide(ObjectLayer a, ObjectLayer b) const override
        {
            uint32 groupA = uint32(a) & AJ_LAYER_BITS;
            uint32 groupB = uint32(b) & AJ_LAYER_BITS;
            uint32 maskA = (uint32(a) >> 16) & AJ_LAYER_BITS;
            uint32 maskB = (uint32(b) >> 16) & AJ_LAYER_BITS;
            return (groupA & maskB) != 0 && (groupB & maskA) != 0 && (uint32(a) & uint32(b) & cStaticBit) == 0;
        }
    };

    class ObjectVsBroadPhase final : public ObjectVsBroadPhaseLayerFilter
    {
    public:
        bool ShouldCollide(ObjectLayer layer, BroadPhaseLayer broadPhase) const override
        {
            // Static bodies do not collide with each other; everything else may meet anything.
            return !((uint32(layer) & cStaticBit) != 0 && (BroadPhaseLayer::Type)broadPhase == 0);
        }
    };

    // A query's filters: the layers it asks for (never a sensor), and one body it passes through.
    class QueryLayers final : public ObjectLayerFilter
    {
    public:
        explicit QueryLayers(uint32 mask) : mMask(mask & AJ_LAYER_BITS) {}

        bool ShouldCollide(ObjectLayer layer) const override
        {
            uint32 group = uint32(layer) & cGroupMask;
            return (group & cSensorBit) == 0 && (group & mMask) != 0;
        }

    private:
        uint32 mMask;
    };

    class IgnoreBody final : public BodyFilter
    {
    public:
        explicit IgnoreBody(AjBodyId ignore) : mIgnore(ignore) {}

        bool ShouldCollide(const BodyID& id) const override { return id.GetIndexAndSequenceNumber() != mIgnore; }

    private:
        AjBodyId mIgnore;
    };

    // The full form's filters: the layers asked for (sensors only when triggers count), and any number of ignored bodies.
    class FilterLayers final : public ObjectLayerFilter
    {
    public:
        FilterLayers(uint32 mask, bool triggers) : mMask(mask & AJ_LAYER_BITS), mTriggers(triggers) {}

        bool ShouldCollide(ObjectLayer layer) const override
        {
            uint32 group = uint32(layer) & cGroupMask;
            return ((group & cSensorBit) == 0 || mTriggers) && (group & mMask) != 0;
        }

    private:
        uint32 mMask;
        bool mTriggers;
    };

    class IgnoreBodies final : public BodyFilter
    {
    public:
        IgnoreBodies(const AjBodyId* ids, uint32 count) : mIds(ids), mCount(ids != nullptr ? count : 0) {}

        bool ShouldCollide(const BodyID& id) const override
        {
            uint32 value = id.GetIndexAndSequenceNumber();
            for (uint32 i = 0; i < mCount; i++)
            {
                if (mIds[i] == value)
                {
                    return false;
                }
            }

            return true;
        }

    private:
        const AjBodyId* mIds;
        uint32 mCount;
    };

    // What a null AjQueryFilter means: every layer, nothing ignored, no triggers, no back faces.
    struct QueryFilters
    {
        explicit QueryFilters(const AjQueryFilter* filter)
            : layers(filter != nullptr ? filter->mask : AJ_LAYER_BITS, filter != nullptr && (filter->flags & AJ_QUERY_TRIGGERS) != 0),
              bodies(filter != nullptr ? filter->ignore : nullptr, filter != nullptr ? filter->ignoreCount : 0),
              backFaces(filter != nullptr && (filter->flags & AJ_QUERY_BACK_FACES) != 0)
        {
        }

        FilterLayers layers;
        IgnoreBodies bodies;
        bool backFaces;
    };

    AjQueryHit NoHit()
    {
        AjQueryHit hit;
        std::memset(&hit, 0, sizeof(hit));
        hit.body = AJ_INVALID_BODY;
        return hit;
    }

    inline BodyID BodyOf(const ShapeCastResult& hit) { return hit.mBodyID2; }
    inline BodyID BodyOf(const CollideShapeResult& hit) { return hit.mBodyID2; }

    // The distinct bodies of sorted hits (the first of each wins), as indices.
    template <class Results>
    void FirstOfEachBody(const Results& results, std::vector<size_t>& picked)
    {
        std::unordered_set<uint32_t> seen;
        for (size_t i = 0; i < results.size(); i++)
        {
            if (seen.insert(BodyOf(results[i]).GetIndexAndSequenceNumber()).second)
            {
                picked.push_back(i);
            }
        }
    }

    AjQueryHit FromCast(const ShapeCastResult& result, RVec3Arg baseOffset)
    {
        AjQueryHit hit = NoHit();
        hit.body = result.mBodyID2.GetIndexAndSequenceNumber();
        hit.subShape = result.mSubShapeID2.GetValue();
        hit.fraction = result.mFraction;
        hit.penetration = std::max(result.mPenetrationDepth, 0.0f);
        hit.point = FromJolt(baseOffset + result.mContactPointOn2);
        hit.normal = FromJolt(-result.mPenetrationAxis.NormalizedOr(Vec3::sAxisY()));
        return hit;
    }

    ShapeCastSettings CastSettings(const QueryFilters& filters)
    {
        ShapeCastSettings settings;
        settings.mBackFaceModeTriangles = filters.backFaces ? EBackFaceMode::CollideWithBackFaces : EBackFaceMode::IgnoreBackFaces;
        settings.mReturnDeepestPoint = true; // a shape that starts inside something gets the real contact (point, normal and depth), not an arbitrary one
        return settings;
    }

    RShapeCast MakeCast(const AjShape* shape, AjRVec3 position, AjQuat rotation, AjVec3 direction)
    {
        return RShapeCast::sFromWorldTransform(ToJolt(shape), Vec3::sReplicate(1.0f), RMat44::sRotationTranslation(ToJolt(rotation), ToJolt(position)), ToJolt(direction));
    }
}

// ---- The world ---------------------------------------------------------------------------------------------------------------------

struct AjWorld;

// A constraint made by aj_constraint_create. `constraint` is null once a body it held was destroyed (the handle stays valid until aj_constraint_destroy).
struct AjConstraint
{
    AjWorld* world;
    Ref<TwoBodyConstraint> constraint;
    int32_t kind;
    AjBodyId bodyA;
    AjBodyId bodyB;
    float initialDistance; // a distance constraint's length when it was made
};

// A ragdoll made by aj_ragdoll_create: Jolt's own, over a skeleton of the parts, and what the drive needs to know about each part.
struct AjRagdoll
{
    AjWorld* world;
    Ref<RagdollSettings> settings;
    Ref<Ragdoll> ragdoll;
    bool inWorld = false;
    std::vector<int32_t> parents;
    std::vector<float> loads; // each part's mass and that of everything that hangs from it, in kilograms
    std::vector<float> inertias; // each part's mean moment of inertia about its center of mass
};

constexpr uint64 cEventsBit = 0x8000000000000000ULL; // set in a body's user data when it reports its contacts and activations

struct AjWorld final : public ContactListener, public BodyActivationListener
{
    BroadPhaseLayers broadPhaseLayers;
    PairFilter pairFilter;
    ObjectVsBroadPhase objectVsBroadPhase;
    TempAllocatorImplWithMallocFallback temp; // a buffer that is too small costs time, not a crash
    JobSystemThreadPool jobs;
    PhysicsSystem system;
    uint32 eventCapacity;

    std::mutex eventsMutex; // the listeners run on Jolt's worker threads
    std::deque<AjEvent> events;
    std::unordered_set<uint64> reported; // the pairs of shapes whose start was counted, so that their end is too
    std::unordered_map<uint64, uint32> touching; // for each pair of bodies, how many of those: one start event when it becomes 1, one end event when it is back to 0 (a compound body touches in several places)
    uint32 dropped = 0;
    std::shared_mutex ignoredMutex;
    std::unordered_map<uint64, uint32> ignored; // for each pair of bodies, how many callers asked to ignore it
    std::atomic<uint32> ignoredCount{ 0 };
    std::vector<AjConstraint*> constraints; // the constraints aj_constraint_create made and nobody destroyed yet
    std::vector<AjRagdoll*> ragdolls; // the ragdolls aj_ragdoll_create made and nobody destroyed yet
    uint32 nextRagdollGroup = 1; // the collision group of the next ragdoll

    AjWorld(const AjWorldDesc& desc)
        : temp(desc.tempBufferBytes),
          jobs(cMaxPhysicsJobs, cMaxPhysicsBarriers, std::max(desc.threads, 1)),
          eventCapacity(desc.eventCapacity)
    {
        system.Init(desc.maxBodies, 0, desc.maxBodyPairs, desc.maxContactConstraints, broadPhaseLayers, objectVsBroadPhase, pairFilter);
        PhysicsSettings settings = system.GetPhysicsSettings();
        settings.mNumVelocitySteps = desc.velocitySteps;
        settings.mNumPositionSteps = desc.positionSteps;
        settings.mPenetrationSlop = 0.02f;
        settings.mSpeculativeContactDistance = 0.02f;
        settings.mBaumgarte = 0.2f;
        system.SetPhysicsSettings(settings);
        system.SetGravity(ToJolt(desc.gravity));
        system.SetContactListener(this);
        system.SetBodyActivationListener(this);
    }

    ~AjWorld() override
    {
        system.SetContactListener(nullptr);
        system.SetBodyActivationListener(nullptr);
        for (AjRagdoll* ragdoll : ragdolls)
        {
            if (ragdoll->inWorld)
            {
                ragdoll->ragdoll->RemoveFromPhysicsSystem();
            }

            delete ragdoll; // its bodies go while the system is still there
        }

        for (AjConstraint* constraint : constraints)
        {
            delete constraint; // the system takes the constraints it holds down with it
        }
    }

    static uint64 PairKey(uint32 a, uint32 b) { return a < b ? (uint64(a) << 32) | b : (uint64(b) << 32) | a; }

    static uint64 PairKey(const SubShapeIDPair& pair)
    {
        // The pair of shapes: both bodies and both sub shapes, in the order Jolt names them.
        uint64 a = (uint64(pair.GetBody1ID().GetIndexAndSequenceNumber()) << 32) | pair.GetSubShapeID1().GetValue();
        uint64 b = (uint64(pair.GetBody2ID().GetIndexAndSequenceNumber()) << 32) | pair.GetSubShapeID2().GetValue();
        return a * 0x9E3779B97F4A7C15ULL ^ (b + 0x7F4A7C15ULL + (a << 6) + (a >> 2));
    }

    // With eventsMutex held. The starts and ends of contacts are always kept: whoever counts what is in a zone never gets over one that is missing, and there are no more than pairs of bodies that touch.
    void Push(const AjEvent& event)
    {
        bool contact = event.kind == AJ_EVENT_CONTACT_ADDED || event.kind == AJ_EVENT_CONTACT_REMOVED;
        if (!contact && events.size() >= eventCapacity)
        {
            dropped++;
            return;
        }

        events.push_back(event);
    }

    ValidateResult OnContactValidate(const Body& body1, const Body& body2, RVec3Arg, const CollideShapeResult&) override
    {
        if (ignoredCount.load(std::memory_order_relaxed) != 0)
        {
            std::shared_lock<std::shared_mutex> lock(ignoredMutex);
            if (ignored.count(PairKey(body1.GetID().GetIndexAndSequenceNumber(), body2.GetID().GetIndexAndSequenceNumber())) != 0)
            {
                return ValidateResult::RejectAllContactsForThisBodyPair;
            }
        }

        return ValidateResult::AcceptAllContactsForThisBodyPair;
    }

    void OnContactAdded(const Body& body1, const Body& body2, const ContactManifold& manifold, ContactSettings&) override
    {
        uint64 user1 = body1.GetUserData();
        uint64 user2 = body2.GetUserData();
        bool sensor = body1.IsSensor() || body2.IsSensor();
        if (!sensor && ((user1 | user2) & cEventsBit) == 0)
        {
            return;
        }

        AjEvent event;
        std::memset(&event, 0, sizeof(event));
        event.kind = AJ_EVENT_CONTACT_ADDED;
        event.body1 = body1.GetID().GetIndexAndSequenceNumber();
        event.body2 = body2.GetID().GetIndexAndSequenceNumber();
        event.flags = sensor ? AJ_EVENT_SENSOR : 0;
        event.userData1 = user1 & ~cEventsBit;
        event.userData2 = user2 & ~cEventsBit;
        event.normal = FromJolt(manifold.mWorldSpaceNormal);
        event.depth = manifold.mPenetrationDepth;
        if (manifold.mRelativeContactPointsOn1.size() > 0)
        {
            RVec3 point = manifold.GetWorldSpaceContactPointOn1(0);
            event.position = FromJolt(point);
            event.speed = (body1.GetPointVelocity(point) - body2.GetPointVelocity(point)).Dot(manifold.mWorldSpaceNormal);
        }

        std::lock_guard<std::mutex> lock(eventsMutex);
        if (!reported.insert(PairKey(SubShapeIDPair(body1.GetID(), manifold.mSubShapeID1, body2.GetID(), manifold.mSubShapeID2))).second)
        {
            return;
        }

        if (++touching[PairKey(event.body1, event.body2)] == 1)
        {
            Push(event);
        }
    }

    void OnContactRemoved(const SubShapeIDPair& pair) override
    {
        std::lock_guard<std::mutex> lock(eventsMutex);
        if (reported.erase(PairKey(pair)) == 0)
        {
            return;
        }

        AjEvent event;
        std::memset(&event, 0, sizeof(event));
        event.kind = AJ_EVENT_CONTACT_REMOVED;
        event.body1 = pair.GetBody1ID().GetIndexAndSequenceNumber();
        event.body2 = pair.GetBody2ID().GetIndexAndSequenceNumber();
        auto found = touching.find(PairKey(event.body1, event.body2));
        if (found != touching.end() && --found->second == 0)
        {
            touching.erase(found);
            Push(event);
        }
    }

    void Activation(int32 kind, const BodyID& id, uint64 userData)
    {
        if ((userData & cEventsBit) == 0)
        {
            return;
        }

        AjEvent event;
        std::memset(&event, 0, sizeof(event));
        event.kind = kind;
        event.body1 = id.GetIndexAndSequenceNumber();
        event.userData1 = userData & ~cEventsBit;
        std::lock_guard<std::mutex> lock(eventsMutex);
        Push(event);
    }

    void OnBodyActivated(const BodyID& id, uint64 userData) override { Activation(AJ_EVENT_BODY_ACTIVATED, id, userData); }

    void OnBodyDeactivated(const BodyID& id, uint64 userData) override { Activation(AJ_EVENT_BODY_DEACTIVATED, id, userData); }
};

namespace
{
    BodyInterface& Bodies(AjWorld* world) { return world->system.GetBodyInterface(); }

    const BodyInterface& Bodies(const AjWorld* world) { return world->system.GetBodyInterface(); }

    inline BodyID Id(AjBodyId id) { return BodyID(id); }

    // Whether the body was asked for as a static one (a static sensor is a kinematic body to Jolt, see aj_body_create).
    bool IsStanding(const AjWorld* world, AjBodyId body) { return (uint32(Bodies(world).GetObjectLayer(Id(body))) & cStaticBit) != 0; }
}

#ifdef JPH_DEBUG_RENDERER
namespace
{
    // The collector Jolt draws into. DebugRendererSimple turns solid geometry into DrawTriangle calls and wireframe geometry into DrawLine calls; we keep both lists as they come.
    class DebugCollector final : public DebugRendererSimple
    {
    public:
        std::vector<AjDebugLine> lines;
        std::vector<AjDebugTriangle> triangles;

        void DrawLine(RVec3Arg from, RVec3Arg to, ColorArg color) override
        {
            lines.push_back(AjDebugLine{ { from.GetX(), from.GetY(), from.GetZ() }, { to.GetX(), to.GetY(), to.GetZ() }, color.GetUInt32(), 0 });
        }

        void DrawTriangle(RVec3Arg a, RVec3Arg b, RVec3Arg c, ColorArg color, ECastShadow) override
        {
            triangles.push_back(AjDebugTriangle{ { a.GetX(), a.GetY(), a.GetZ() }, { b.GetX(), b.GetY(), b.GetZ() }, { c.GetX(), c.GetY(), c.GetZ() }, color.GetUInt32(), 0 });
        }

        void DrawText3D(RVec3Arg, const std::string_view&, ColorArg, float) override
        {
            // Text is not drawn: the collector has only lines and triangles.
        }
    };

    DebugCollector* g_collector = nullptr;

    DebugCollector& Collector()
    {
        if (g_collector == nullptr)
        {
            g_collector = new DebugCollector();
        }

        return *g_collector;
    }

    void FreeDebugCollector()
    {
        delete g_collector;
        g_collector = nullptr;
    }
}
#else
namespace
{
    void FreeDebugCollector() {}
}
#endif

extern "C"
{
    // ---- The library -----------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API bool aj_init(void)
    {
        RegisterDefaultAllocator();
        if (Factory::sInstance == nullptr)
        {
            Factory::sInstance = new Factory();
        }

        RegisterTypes();
        return true;
    }

    WEFT_JOLT_API void aj_shutdown(void)
    {
        FreeDebugCollector();
        UnregisterTypes();
        delete Factory::sInstance;
        Factory::sInstance = nullptr;
    }

    // ---- The world -------------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API AjWorld* aj_world_create(const AjWorldDesc* desc) { return desc == nullptr ? nullptr : new AjWorld(*desc); }

    WEFT_JOLT_API void aj_world_destroy(AjWorld* world) { delete world; }

    WEFT_JOLT_API uint32_t aj_world_update(AjWorld* world, float deltaTime)
    {
        return uint32_t(world->system.Update(deltaTime, 1, &world->temp, &world->jobs));
    }

    WEFT_JOLT_API void aj_world_set_gravity(AjWorld* world, AjVec3 gravity) { world->system.SetGravity(ToJolt(gravity)); }

    WEFT_JOLT_API AjVec3 aj_world_get_gravity(const AjWorld* world) { return FromJolt(world->system.GetGravity()); }

    WEFT_JOLT_API uint32_t aj_world_get_active_bodies(const AjWorld* world, AjBodyId* ids, uint32_t capacity)
    {
        // Without a lock or a copy: no step runs while this is called.
        uint32 count = world->system.GetNumActiveBodies(EBodyType::RigidBody);
        const BodyID* active = world->system.GetActiveBodiesUnsafe(EBodyType::RigidBody);
        for (uint32 i = 0; i < capacity && i < count; i++)
        {
            ids[i] = active[i].GetIndexAndSequenceNumber();
        }

        return count;
    }

    // ---- Events ----------------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API uint32_t aj_events_take(AjWorld* world, AjEvent* out, uint32_t max)
    {
        std::lock_guard<std::mutex> lock(world->eventsMutex);
        uint32_t count = 0;
        while (count < max && !world->events.empty())
        {
            out[count++] = world->events.front();
            world->events.pop_front();
        }

        return count;
    }

    WEFT_JOLT_API uint32_t aj_events_dropped(AjWorld* world)
    {
        std::lock_guard<std::mutex> lock(world->eventsMutex);
        uint32_t dropped = world->dropped;
        world->dropped = 0;
        return dropped;
    }

    WEFT_JOLT_API void aj_ignore_pair(AjWorld* world, AjBodyId a, AjBodyId b)
    {
        std::unique_lock<std::shared_mutex> lock(world->ignoredMutex);
        world->ignored[AjWorld::PairKey(a, b)]++;
        world->ignoredCount.store(uint32_t(world->ignored.size()), std::memory_order_relaxed);
    }

    WEFT_JOLT_API void aj_allow_pair(AjWorld* world, AjBodyId a, AjBodyId b)
    {
        std::unique_lock<std::shared_mutex> lock(world->ignoredMutex);
        auto found = world->ignored.find(AjWorld::PairKey(a, b));
        if (found != world->ignored.end() && --found->second == 0)
        {
            world->ignored.erase(found);
        }

        world->ignoredCount.store(uint32_t(world->ignored.size()), std::memory_order_relaxed);
    }

    // ---- Shapes ----------------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API AjShape* aj_shape_box(AjVec3 halfExtents, float convexRadius)
    {
        float radius = std::min(std::max(convexRadius, 0.0f), std::min(halfExtents.x, std::min(halfExtents.y, halfExtents.z)));
        return Own(new BoxShape(ToJolt(halfExtents), radius));
    }

    WEFT_JOLT_API AjShape* aj_shape_sphere(float radius) { return Own(new SphereShape(radius)); }

    WEFT_JOLT_API AjShape* aj_shape_capsule(float halfHeight, float radius) { return Own(new CapsuleShape(halfHeight, radius)); }

    WEFT_JOLT_API AjShape* aj_shape_cylinder(float halfHeight, float radius) { return Own(new CylinderShape(halfHeight, radius)); }

    WEFT_JOLT_API AjShape* aj_shape_convex_hull(const AjVec3* points, uint32_t count)
    {
        Array<Vec3> hull;
        hull.reserve(count);
        for (uint32_t i = 0; i < count; i++)
        {
            hull.push_back(ToJolt(points[i]));
        }

        ConvexHullShapeSettings settings(hull);
        return Own(settings.Create());
    }

    WEFT_JOLT_API AjShape* aj_shape_mesh(const AjVec3* vertices, uint32_t vertexCount, const uint32_t* indices, uint32_t triangleCount)
    {
        VertexList vertexList;
        vertexList.reserve(vertexCount);
        for (uint32_t i = 0; i < vertexCount; i++)
        {
            vertexList.push_back(Float3(vertices[i].x, vertices[i].y, vertices[i].z));
        }

        IndexedTriangleList triangles;
        triangles.reserve(triangleCount);
        for (uint32_t i = 0; i < triangleCount; i++)
        {
            triangles.push_back(IndexedTriangle(indices[i * 3], indices[(i * 3) + 1], indices[(i * 3) + 2]));
        }

        MeshShapeSettings settings(std::move(vertexList), std::move(triangles));
        return Own(settings.Create());
    }

    WEFT_JOLT_API AjShape* aj_shape_height_field(const float* heights, uint32_t size, AjVec3 offset, AjVec3 scale)
    {
        HeightFieldShapeSettings settings(heights, ToJolt(offset), ToJolt(scale), size);
        for (float& height : settings.mHeightSamples)
        {
            if (height >= 1e30f)
            {
                height = HeightFieldShapeConstants::cNoCollisionValue; // Jolt's hole is this value only: any other counts as a height, and the highest one sets the precision of all
            }
        }

        return Own(settings.Create());
    }

    WEFT_JOLT_API AjShape* aj_shape_static_compound(AjShape* const* children, const AjVec3* positions, const AjQuat* rotations, uint32_t count)
    {
        StaticCompoundShapeSettings settings;
        for (uint32_t i = 0; i < count; i++)
        {
            settings.AddShape(ToJolt(positions[i]), rotations != nullptr ? ToJolt(rotations[i]) : Quat::sIdentity(), ToJolt(children[i]));
        }

        return Own(settings.Create());
    }

    WEFT_JOLT_API AjShape* aj_shape_offset(AjShape* shape, AjVec3 position, AjQuat rotation)
    {
        return Own(new RotatedTranslatedShape(ToJolt(position), ToJolt(rotation), ToJolt(shape)));
    }

    WEFT_JOLT_API AjShape* aj_shape_scaled(AjShape* shape, AjVec3 scale) { return Own(new ScaledShape(ToJolt(shape), ToJolt(scale))); }

    WEFT_JOLT_API AjShape* aj_shape_offset_center_of_mass(AjShape* shape, AjVec3 offset)
    {
        return Own(new OffsetCenterOfMassShape(ToJolt(shape), ToJolt(offset)));
    }

    WEFT_JOLT_API AjShape* aj_mutable_compound(AjShape* first)
    {
        MutableCompoundShapeSettings settings;
        settings.AddShape(Vec3::sZero(), Quat::sIdentity(), ToJolt(first));
        return Own(settings.Create());
    }

    WEFT_JOLT_API uint32_t aj_mutable_compound_add(AjShape* compound, AjShape* child, AjVec3 position, AjQuat rotation)
    {
        return static_cast<MutableCompoundShape*>(ToJolt(compound))->AddShape(ToJolt(position), ToJolt(rotation), ToJolt(child));
    }

    WEFT_JOLT_API void aj_mutable_compound_modify(AjShape* compound, uint32_t index, AjVec3 position, AjQuat rotation)
    {
        static_cast<MutableCompoundShape*>(ToJolt(compound))->ModifyShape(index, ToJolt(position), ToJolt(rotation));
    }

    WEFT_JOLT_API void aj_mutable_compound_remove(AjShape* compound, uint32_t index)
    {
        static_cast<MutableCompoundShape*>(ToJolt(compound))->RemoveShape(index);
    }

    WEFT_JOLT_API void aj_mutable_compound_adjust_center_of_mass(AjShape* compound)
    {
        static_cast<MutableCompoundShape*>(ToJolt(compound))->AdjustCenterOfMass();
    }

    WEFT_JOLT_API void aj_shape_release(AjShape* shape)
    {
        if (shape != nullptr)
        {
            ToJolt(shape)->Release();
        }
    }

    WEFT_JOLT_API float aj_shape_volume(const AjShape* shape) { return ToJolt(shape)->GetVolume(); }

    WEFT_JOLT_API AjVec3 aj_shape_center_of_mass(const AjShape* shape) { return FromJolt(ToJolt(shape)->GetCenterOfMass()); }

    WEFT_JOLT_API bool aj_shape_is_valid_scale(const AjShape* shape, AjVec3 scale) { return ToJolt(shape)->IsValidScale(ToJolt(scale)); }

    WEFT_JOLT_API bool aj_shape_must_be_static(const AjShape* shape) { return ToJolt(shape)->MustBeStatic(); }

    // ---- Bodies ----------------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API AjBodyId aj_body_create(AjWorld* world, const AjBodyDesc* desc)
    {
        // A static sensor sees only bodies that are awake, and loses the ones that fall asleep in it. An active kinematic one sees both, and a sensor never falls asleep: so that is what it is for Jolt.
        bool standing = desc->sensor && desc->motion == AJ_MOTION_STATIC;
        EMotionType motion = standing ? EMotionType::Kinematic : desc->motion == AJ_MOTION_STATIC ? EMotionType::Static : desc->motion == AJ_MOTION_KINEMATIC ? EMotionType::Kinematic : EMotionType::Dynamic;
        BodyCreationSettings settings(ToJolt(desc->shape), ToJolt(desc->position), ToJolt(desc->rotation), motion, MakeObjectLayer(desc->layers, desc->mask, desc->motion, desc->sensor));
        settings.mUserData = (desc->userData & ~cEventsBit) | (desc->events ? cEventsBit : 0);
        settings.mFriction = desc->friction;
        settings.mRestitution = desc->restitution;
        settings.mLinearDamping = desc->linearDamping;
        settings.mAngularDamping = desc->angularDamping;
        settings.mGravityFactor = desc->gravityFactor;
        settings.mIsSensor = desc->sensor;
        settings.mAllowSleeping = desc->allowSleeping;
        settings.mMotionQuality = desc->bullet ? EMotionQuality::LinearCast : EMotionQuality::Discrete;
        settings.mLinearVelocity = ToJolt(desc->linearVelocity);
        settings.mAngularVelocity = ToJolt(desc->angularVelocity);
        settings.mAllowedDOFs = static_cast<EAllowedDOFs>(static_cast<uint8>(~desc->lockedAxes) & static_cast<uint8>(EAllowedDOFs::All));
        if (desc->motion == AJ_MOTION_DYNAMIC && desc->mass > 0)
        {
            // Otherwise Jolt takes the mass from the shape's volume and its density (1000 kg/m^3 for ours).
            settings.mOverrideMassProperties = EOverrideMassProperties::CalculateInertia;
            settings.mMassPropertiesOverride.mMass = std::max(desc->mass, 0.001f);
        }

        if (standing)
        {
            settings.mLinearVelocity = settings.mAngularVelocity = Vec3::sZero();
            settings.mOverrideMassProperties = EOverrideMassProperties::MassAndInertiaProvided; // nothing pushes it, and a mesh has no mass of its own
            settings.mMassPropertiesOverride.mMass = 1.0f;
            settings.mMassPropertiesOverride.mInertia = Mat44::sIdentity();
        }

        bool asleep = motion == EMotionType::Static || (desc->startAsleep && !desc->sensor);
        BodyID id = Bodies(world).CreateAndAddBody(settings, asleep ? EActivation::DontActivate : EActivation::Activate);
        return id.IsInvalid() ? AJ_INVALID_BODY : id.GetIndexAndSequenceNumber();
    }

    WEFT_JOLT_API void aj_body_destroy(AjWorld* world, AjBodyId body)
    {
        // A constraint holds its bodies by pointer: the ones that hold this body go first (their handles live on, doing nothing).
        for (AjConstraint* constraint : world->constraints)
        {
            if (constraint->constraint != nullptr && (constraint->bodyA == body || constraint->bodyB == body))
            {
                world->system.RemoveConstraint(constraint->constraint);
                constraint->constraint = nullptr;
            }
        }

        BodyInterface& bodies = Bodies(world);
        bodies.RemoveBody(Id(body));
        bodies.DestroyBody(Id(body));
    }

    WEFT_JOLT_API void aj_body_get_pose(const AjWorld* world, AjBodyId body, AjRVec3* position, AjQuat* rotation)
    {
        RVec3 p;
        Quat r;
        Bodies(world).GetPositionAndRotation(Id(body), p, r);
        *position = FromJolt(p);
        *rotation = FromJolt(r);
    }

    WEFT_JOLT_API void aj_body_set_pose(AjWorld* world, AjBodyId body, AjRVec3 position, AjQuat rotation)
    {
        BodyInterface& bodies = Bodies(world);
        bodies.SetPositionAndRotation(Id(body), ToJolt(position), ToJolt(rotation), bodies.GetMotionType(Id(body)) == EMotionType::Static ? EActivation::DontActivate : EActivation::Activate);
    }

    WEFT_JOLT_API void aj_body_move_kinematic(AjWorld* world, AjBodyId body, AjRVec3 position, AjQuat rotation, float deltaTime)
    {
        Bodies(world).MoveKinematic(Id(body), ToJolt(position), ToJolt(rotation), deltaTime);
    }

    WEFT_JOLT_API AjVec3 aj_body_get_linear_velocity(const AjWorld* world, AjBodyId body) { return FromJolt(Bodies(world).GetLinearVelocity(Id(body))); }

    WEFT_JOLT_API void aj_body_set_linear_velocity(AjWorld* world, AjBodyId body, AjVec3 velocity)
    {
        if (!IsStanding(world, body))
        {
            Bodies(world).SetLinearVelocity(Id(body), ToJolt(velocity));
        }
    }

    WEFT_JOLT_API AjVec3 aj_body_get_angular_velocity(const AjWorld* world, AjBodyId body) { return FromJolt(Bodies(world).GetAngularVelocity(Id(body))); }

    WEFT_JOLT_API void aj_body_set_angular_velocity(AjWorld* world, AjBodyId body, AjVec3 velocity)
    {
        if (!IsStanding(world, body))
        {
            Bodies(world).SetAngularVelocity(Id(body), ToJolt(velocity));
        }
    }

    WEFT_JOLT_API void aj_body_add_force(AjWorld* world, AjBodyId body, AjVec3 force) { Bodies(world).AddForce(Id(body), ToJolt(force)); }

    WEFT_JOLT_API void aj_body_add_torque(AjWorld* world, AjBodyId body, AjVec3 torque) { Bodies(world).AddTorque(Id(body), ToJolt(torque)); }

    WEFT_JOLT_API void aj_body_add_impulse(AjWorld* world, AjBodyId body, AjVec3 impulse) { Bodies(world).AddImpulse(Id(body), ToJolt(impulse)); }

    WEFT_JOLT_API void aj_body_activate(AjWorld* world, AjBodyId body) { Bodies(world).ActivateBody(Id(body)); }

    WEFT_JOLT_API bool aj_body_is_active(const AjWorld* world, AjBodyId body) { return Bodies(world).IsActive(Id(body)); }

    WEFT_JOLT_API AjShape* aj_body_get_shape(const AjWorld* world, AjBodyId body)
    {
        return reinterpret_cast<AjShape*>(const_cast<Shape*>(Bodies(world).GetShape(Id(body)).GetPtr()));
    }

    WEFT_JOLT_API void aj_body_set_shape(AjWorld* world, AjBodyId body, AjShape* shape, bool updateMass)
    {
        Bodies(world).SetShape(Id(body), ToJolt(shape), updateMass, EActivation::Activate);
    }

    WEFT_JOLT_API void aj_body_notify_shape_changed(AjWorld* world, AjBodyId body, AjVec3 previousCenterOfMass)
    {
        Bodies(world).NotifyShapeChanged(Id(body), ToJolt(previousCenterOfMass), false, EActivation::Activate);
    }

    WEFT_JOLT_API float aj_body_get_mass(const AjWorld* world, AjBodyId body)
    {
        BodyLockRead lock(world->system.GetBodyLockInterface(), Id(body));
        if (!lock.Succeeded() || !lock.GetBody().IsDynamic())
        {
            return 0;
        }

        float inverse = lock.GetBody().GetMotionProperties()->GetInverseMass();
        return inverse > 0 ? 1.0f / inverse : 0;
    }

    WEFT_JOLT_API void aj_body_set_mass(AjWorld* world, AjBodyId body, float mass)
    {
        BodyLockWrite lock(world->system.GetBodyLockInterface(), Id(body));
        if (!lock.Succeeded() || !lock.GetBody().IsDynamic())
        {
            return;
        }

        MassProperties properties = lock.GetBody().GetShape()->GetMassProperties();
        properties.ScaleToMass(std::max(mass, 0.001f));
        lock.GetBody().GetMotionProperties()->SetMassProperties(lock.GetBody().GetMotionProperties()->GetAllowedDOFs(), properties);
    }

    WEFT_JOLT_API void aj_body_set_events(AjWorld* world, AjBodyId body, bool events)
    {
        BodyLockWrite lock(world->system.GetBodyLockInterface(), Id(body));
        if (!lock.Succeeded())
        {
            return;
        }

        uint64 user = lock.GetBody().GetUserData() & ~cEventsBit;
        lock.GetBody().SetUserData(user | (events ? cEventsBit : 0));
    }

    // ---- Queries ---------------------------------------------------------------------------------------------------------------

    WEFT_JOLT_API bool aj_raycast(const AjWorld* world, AjRVec3 origin, AjVec3 direction, uint32_t mask, AjBodyId ignore, AjRayHit* hit)
    {
        QueryLayers layers(mask);
        IgnoreBody filter(ignore);
        RRayCast ray(ToJolt(origin), ToJolt(direction));
        RayCastResult result;
        if (!world->system.GetNarrowPhaseQuery().CastRay(ray, result, {}, layers, filter))
        {
            return false;
        }

        hit->body = result.mBodyID.GetIndexAndSequenceNumber();
        hit->fraction = result.mFraction;
        hit->normal = AjVec3{ 0, 1, 0 };
        BodyLockRead lock(world->system.GetBodyLockInterface(), result.mBodyID);
        if (lock.Succeeded())
        {
            hit->normal = FromJolt(lock.GetBody().GetWorldSpaceSurfaceNormal(result.mSubShapeID2, ray.GetPointOnRay(result.mFraction)));
        }

        return true;
    }

    WEFT_JOLT_API bool aj_cast_sphere(const AjWorld* world, AjRVec3 origin, AjVec3 direction, float radius, uint32_t mask, AjBodyId ignore, AjCastHit* hit)
    {
        QueryLayers layers(mask);
        IgnoreBody filter(ignore);
        SphereShape sphere(radius);
        sphere.SetEmbedded();
        RShapeCast cast = RShapeCast::sFromWorldTransform(&sphere, Vec3::sReplicate(1.0f), RMat44::sTranslation(ToJolt(origin)), ToJolt(direction));
        ShapeCastSettings settings;
        ClosestHitCollisionCollector<CastShapeCollector> collector;
        world->system.GetNarrowPhaseQuery().CastShape(cast, settings, ToJolt(origin), collector, {}, layers, filter);
        if (!collector.HadHit())
        {
            return false;
        }

        hit->body = collector.mHit.mBodyID2.GetIndexAndSequenceNumber();
        hit->fraction = collector.mHit.mFraction;
        hit->point = FromJolt(ToJolt(origin) + collector.mHit.mContactPointOn2);
        hit->normal = FromJolt(-collector.mHit.mPenetrationAxis.NormalizedOr(Vec3::sAxisY()));
        return true;
    }

    static uint32_t Overlap(const AjWorld* world, const Shape* shape, RMat44Arg transform, RVec3Arg center, uint32_t mask, AjBodyId ignore, AjBodyId* ids, uint32_t capacity)
    {
        QueryLayers layers(mask);
        IgnoreBody filter(ignore);
        CollideShapeSettings settings;
        AllHitCollisionCollector<CollideShapeCollector> collector;
        world->system.GetNarrowPhaseQuery().CollideShape(shape, Vec3::sReplicate(1.0f), transform, settings, center, collector, {}, layers, filter);
        uint32_t count = 0;
        std::vector<uint32_t> seen;
        for (const CollideShapeResult& hit : collector.mHits)
        {
            uint32_t id = hit.mBodyID2.GetIndexAndSequenceNumber();
            if (std::find(seen.begin(), seen.end(), id) == seen.end())
            {
                seen.push_back(id);
                if (count < capacity)
                {
                    ids[count] = id;
                }

                count++;
            }
        }

        return count;
    }

    WEFT_JOLT_API uint32_t aj_overlap_sphere(const AjWorld* world, AjRVec3 center, float radius, uint32_t mask, AjBodyId ignore, AjBodyId* ids, uint32_t capacity)
    {
        SphereShape sphere(radius);
        sphere.SetEmbedded();
        return Overlap(world, &sphere, RMat44::sTranslation(ToJolt(center)), ToJolt(center), mask, ignore, ids, capacity);
    }

    WEFT_JOLT_API uint32_t aj_overlap_box(const AjWorld* world, AjRVec3 center, AjQuat rotation, AjVec3 halfExtents, uint32_t mask, AjBodyId ignore, AjBodyId* ids, uint32_t capacity)
    {
        BoxShape box(ToJolt(halfExtents), 0.0f);
        box.SetEmbedded();
        return Overlap(world, &box, RMat44::sRotationTranslation(ToJolt(rotation), ToJolt(center)), ToJolt(center), mask, ignore, ids, capacity);
    }

    // ---- Queries, the full form ----------------------------------------------------------------------------------------------------

    WEFT_JOLT_API uint32_t aj_raycast_all(const AjWorld* world, AjRVec3 origin, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity)
    {
        QueryFilters filters(filter);
        RRayCast ray(ToJolt(origin), ToJolt(direction));
        RayCastSettings settings;
        settings.mBackFaceModeTriangles = filters.backFaces ? EBackFaceMode::CollideWithBackFaces : EBackFaceMode::IgnoreBackFaces;
        AllHitCollisionCollector<CastRayCollector> collector;
        world->system.GetNarrowPhaseQuery().CastRay(ray, settings, collector, {}, filters.layers, filters.bodies);
        collector.Sort();
        uint32_t total = uint32_t(collector.mHits.size());
        for (uint32_t i = 0; i < total && i < capacity; i++)
        {
            const RayCastResult& result = collector.mHits[i];
            RVec3 at = ray.GetPointOnRay(result.mFraction);
            AjQueryHit hit = NoHit();
            hit.body = result.mBodyID.GetIndexAndSequenceNumber();
            hit.subShape = result.mSubShapeID2.GetValue();
            hit.fraction = result.mFraction;
            hit.point = FromJolt(at);
            hit.normal = AjVec3{ 0, 1, 0 };
            BodyLockRead lock(world->system.GetBodyLockInterface(), result.mBodyID);
            if (lock.Succeeded())
            {
                hit.normal = FromJolt(lock.GetBody().GetWorldSpaceSurfaceNormal(result.mSubShapeID2, at));
            }

            hits[i] = hit;
        }

        return total;
    }

    WEFT_JOLT_API bool aj_cast_shape(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hit)
    {
        QueryFilters filters(filter);
        ClosestHitCollisionCollector<CastShapeCollector> collector;
        world->system.GetNarrowPhaseQuery().CastShape(MakeCast(shape, position, rotation, direction), CastSettings(filters), ToJolt(position), collector, {}, filters.layers, filters.bodies);
        if (!collector.HadHit())
        {
            return false;
        }

        *hit = FromCast(collector.mHit, ToJolt(position));
        return true;
    }

    WEFT_JOLT_API uint32_t aj_cast_shape_all(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, AjVec3 direction, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity)
    {
        QueryFilters filters(filter);
        AllHitCollisionCollector<CastShapeCollector> collector;
        world->system.GetNarrowPhaseQuery().CastShape(MakeCast(shape, position, rotation, direction), CastSettings(filters), ToJolt(position), collector, {}, filters.layers, filters.bodies);
        collector.Sort();
        std::vector<size_t> picked;
        FirstOfEachBody(collector.mHits, picked);
        for (size_t i = 0; i < picked.size() && i < capacity; i++)
        {
            hits[i] = FromCast(collector.mHits[picked[i]], ToJolt(position));
        }

        return uint32_t(picked.size());
    }

    WEFT_JOLT_API uint32_t aj_overlap_shape(const AjWorld* world, const AjShape* shape, AjRVec3 position, AjQuat rotation, const AjQueryFilter* filter, AjQueryHit* hits, uint32_t capacity)
    {
        QueryFilters filters(filter);
        CollideShapeSettings settings;
        settings.mBackFaceMode = filters.backFaces ? EBackFaceMode::CollideWithBackFaces : EBackFaceMode::IgnoreBackFaces;
        AllHitCollisionCollector<CollideShapeCollector> collector;
        RVec3 base = ToJolt(position);
        world->system.GetNarrowPhaseQuery().CollideShape(ToJolt(shape), Vec3::sReplicate(1.0f), RMat44::sRotationTranslation(ToJolt(rotation), base), settings, base, collector, {}, filters.layers, filters.bodies);
        collector.Sort(); // the deepest first
        std::vector<size_t> picked;
        FirstOfEachBody(collector.mHits, picked);
        for (size_t i = 0; i < picked.size() && i < capacity; i++)
        {
            const CollideShapeResult& result = collector.mHits[picked[i]];
            AjQueryHit hit = NoHit();
            hit.body = result.mBodyID2.GetIndexAndSequenceNumber();
            hit.subShape = result.mSubShapeID2.GetValue();
            hit.penetration = std::max(result.mPenetrationDepth, 0.0f);
            hit.point = FromJolt(base + result.mContactPointOn2);
            hit.normal = FromJolt(-result.mPenetrationAxis.NormalizedOr(Vec3::sAxisY()));
            hits[i] = hit;
        }

        return uint32_t(picked.size());
    }

    WEFT_JOLT_API bool aj_closest_point(const AjWorld* world, AjBodyId body, AjRVec3 point, float maxDistance, AjClosestPoint* result)
    {
        TransformedShape transformed;
        {
            BodyLockRead lock(world->system.GetBodyLockInterface(), Id(body));
            if (!lock.Succeeded())
            {
                return false;
            }

            transformed = lock.GetBody().GetTransformedShape();
        }

        // A tiny sphere at the point, collided with the body's shape within the range: the contact point on the body is the nearest point of its surface.
        constexpr float cRadius = 1.0e-4f;
        SphereShape sphere(cRadius);
        sphere.SetEmbedded();
        CollideShapeSettings settings;
        settings.mMaxSeparationDistance = std::max(maxDistance, 0.0f);
        settings.mBackFaceMode = EBackFaceMode::CollideWithBackFaces;
        ClosestHitCollisionCollector<CollideShapeCollector> collector;
        RVec3 base = ToJolt(point);
        transformed.CollideShape(&sphere, Vec3::sReplicate(1.0f), RMat44::sTranslation(base), settings, base, collector);
        if (!collector.HadHit())
        {
            return false;
        }

        const CollideShapeResult& hit = collector.mHit;
        result->inside = hit.mPenetrationDepth > cRadius;
        result->point = FromJolt(base + hit.mContactPointOn2);
        result->normal = FromJolt(-hit.mPenetrationAxis.NormalizedOr(Vec3::sAxisY()));
        result->distance = result->inside ? 0.0f : hit.mContactPointOn2.Length();
        return result->inside || result->distance <= maxDistance;
    }

    WEFT_JOLT_API uint32_t aj_collide_point(const AjWorld* world, AjRVec3 point, const AjQueryFilter* filter, AjBodyId* ids, uint32_t capacity)
    {
        QueryFilters filters(filter);
        AllHitCollisionCollector<CollidePointCollector> collector;
        world->system.GetNarrowPhaseQuery().CollidePoint(ToJolt(point), collector, {}, filters.layers, filters.bodies);
        std::vector<uint32_t> seen;
        for (const CollidePointResult& hit : collector.mHits)
        {
            uint32_t id = hit.mBodyID.GetIndexAndSequenceNumber();
            if (std::find(seen.begin(), seen.end(), id) == seen.end())
            {
                if (seen.size() < capacity)
                {
                    ids[seen.size()] = id;
                }

                seen.push_back(id);
            }
        }

        return uint32_t(seen.size());
    }
}

extern "C"
{
    WEFT_JOLT_API uint32_t aj_body_get_triangles(const AjWorld* world, AjBodyId body, AjRVec3 origin, AjVec3 boxMin, AjVec3 boxMax, AjVec3* vertices, uint32_t capacity)
    {
        TransformedShape shape;
        {
            BodyLockRead lock(world->system.GetBodyLockInterface(), Id(body));
            if (!lock.Succeeded())
            {
                return 0;
            }

            shape = lock.GetBody().GetTransformedShape();
        }

        // Everything is moved to be relative to `origin` first: Jolt collects the leaf shapes with single precision boxes, which loses the metres far from the world's origin.
        shape.mShapePositionCOM -= ToJolt(origin);
        AABox box(ToJolt(boxMin), ToJolt(boxMax));
        AllHitCollisionCollector<TransformedShapeCollector> leaves;
        shape.CollectTransformedShapes(box, leaves);

        uint32_t count = 0;
        Float3 triangles[64 * 3];
        for (const TransformedShape& leaf : leaves.mHits)
        {
            Shape::GetTrianglesContext context;
            leaf.GetTrianglesStart(context, box, RVec3::sZero());
            for (;;)
            {
                int got = leaf.GetTrianglesNext(context, 64, triangles);
                if (got == 0)
                {
                    break;
                }

                for (int i = 0; i < got; i++)
                {
                    const Float3* t = triangles + i * 3;
                    // Jolt culls coarsely: a triangle is kept when its own bounds touch the box.
                    if (std::min(t[0].x, std::min(t[1].x, t[2].x)) > boxMax.x || std::max(t[0].x, std::max(t[1].x, t[2].x)) < boxMin.x
                        || std::min(t[0].y, std::min(t[1].y, t[2].y)) > boxMax.y || std::max(t[0].y, std::max(t[1].y, t[2].y)) < boxMin.y
                        || std::min(t[0].z, std::min(t[1].z, t[2].z)) > boxMax.z || std::max(t[0].z, std::max(t[1].z, t[2].z)) < boxMin.z)
                    {
                        continue;
                    }

                    if (count < capacity)
                    {
                        for (int v = 0; v < 3; v++)
                        {
                            vertices[count * 3 + v] = AjVec3{ t[v].x, t[v].y, t[v].z };
                        }
                    }

                    count++;
                }
            }
        }

        return count;
    }
}

// ---- Character controller --------------------------------------------------------------------------------------------------------

struct AjCharacter
{
    AjWorld* world;
    Ref<CharacterVirtual> character;
    ObjectLayer layer;
};

extern "C"
{
    WEFT_JOLT_API AjCharacter* aj_character_create(AjWorld* world, const AjCharacterDesc* desc)
    {
        // The feet are the origin: a capsule moved up by half the height.
        float halfCylinder = (desc->height / 2) - desc->radius;
        RefConst<Shape> standing = RotatedTranslatedShapeSettings(Vec3(0, desc->height / 2, 0), Quat::sIdentity(), new CapsuleShape(halfCylinder, desc->radius)).Create().Get();
        CharacterVirtualSettings settings;
        settings.mShape = standing;
        settings.mUp = Vec3::sAxisY();
        settings.mMaxSlopeAngle = desc->maxSlopeRadians;
        settings.mMass = desc->mass;
        settings.mMaxStrength = desc->maxStrength;
        auto* result = new AjCharacter{ world, new CharacterVirtual(&settings, ToJolt(desc->position), ToJolt(desc->rotation), 0, &world->system), MakeObjectLayer(desc->layers, desc->mask, AJ_MOTION_DYNAMIC, false) };
        return result;
    }

    WEFT_JOLT_API void aj_character_destroy(AjCharacter* character) { delete character; }

    WEFT_JOLT_API void aj_character_step(AjCharacter* character, float deltaTime, AjVec3 velocity)
    {
        character->character->SetLinearVelocity(ToJolt(velocity));
        CharacterVirtual::ExtendedUpdateSettings settings;
        settings.mStickToFloorStepDown = Vec3(0, -0.5f, 0);
        settings.mWalkStairsStepUp = Vec3(0, 0.4f, 0);
        settings.mWalkStairsMinStepForward = 0.02f;
        settings.mWalkStairsStepForwardTest = 0.15f;
        settings.mWalkStairsCosAngleForwardContact = std::cos(75.0f * JPH_PI / 180.0f);
        PhysicsSystem& system = character->world->system;
        character->character->ExtendedUpdate(deltaTime, system.GetGravity(), settings, system.GetDefaultBroadPhaseLayerFilter(character->layer), system.GetDefaultLayerFilter(character->layer), {}, {}, character->world->temp);
    }

    WEFT_JOLT_API AjRVec3 aj_character_get_position(const AjCharacter* character) { return FromJolt(character->character->GetPosition()); }

    WEFT_JOLT_API void aj_character_set_position(AjCharacter* character, AjRVec3 position) { character->character->SetPosition(ToJolt(position)); }

    WEFT_JOLT_API void aj_character_set_rotation(AjCharacter* character, AjQuat rotation) { character->character->SetRotation(ToJolt(rotation)); }

    WEFT_JOLT_API AjVec3 aj_character_get_velocity(const AjCharacter* character) { return FromJolt(character->character->GetLinearVelocity()); }

    WEFT_JOLT_API bool aj_character_is_supported(const AjCharacter* character) { return character->character->IsSupported(); }

    WEFT_JOLT_API AjVec3 aj_character_get_ground_velocity(const AjCharacter* character) { return FromJolt(character->character->GetGroundVelocity()); }
}

// ---- Vehicles ----------------------------------------------------------------------------------------------------------------------

struct AjVehicle
{
    AjWorld* world;
    Ref<VehicleConstraint> constraint;
    bool tracked;
    std::vector<Ref<WheelSettings>> wheels;

    VehicleEngine& Engine() const
    {
        return tracked ? static_cast<TrackedVehicleController*>(constraint->GetController())->GetEngine()
                       : static_cast<WheeledVehicleController*>(constraint->GetController())->GetEngine();
    }

    VehicleTransmission& Transmission() const
    {
        return tracked ? static_cast<TrackedVehicleController*>(constraint->GetController())->GetTransmission()
                       : static_cast<WheeledVehicleController*>(constraint->GetController())->GetTransmission();
    }
};

namespace
{
    void FillEngine(VehicleEngineSettings& engine, const AjVehicleDesc& desc)
    {
        engine.mMaxTorque = desc.engineMaxTorque;
        engine.mMinRPM = desc.engineMinRpm;
        engine.mMaxRPM = desc.engineMaxRpm;
        engine.mInertia = desc.engineInertia;
        engine.mNormalizedTorque.Clear();
        for (int i = 0; i <= 16; i++)
        {
            engine.mNormalizedTorque.AddPoint(i / 16.0f, desc.torqueCurve[i]);
        }
    }

    void FillTransmission(VehicleTransmissionSettings& transmission, const AjVehicleDesc& desc)
    {
        // Manual, one forward and one reverse gear whose ratio the game rewrites every step.
        transmission.mMode = ETransmissionMode::Manual;
        transmission.mGearRatios = { 1.0f };
        transmission.mReverseGearRatios = { -1.0f };
        transmission.mClutchStrength = desc.clutchStrength;
    }

    void ScaleCurve(LinearCurve& curve, float factor)
    {
        for (LinearCurve::Point& point : curve.mPoints)
        {
            point.mY *= factor;
        }
    }
}

extern "C"
{
    WEFT_JOLT_API AjVehicle* aj_vehicle_create(AjWorld* world, AjBodyId body, const AjVehicleDesc* desc)
    {
        auto* vehicle = new AjVehicle{ world, nullptr, desc->tracked, {} };
        VehicleConstraintSettings settings;
        settings.mUp = Vec3::sAxisY();
        settings.mForward = Vec3::sAxisZ();
        settings.mMaxPitchRollAngle = desc->maxPitchRollRadians;
        for (uint32_t i = 0; i < desc->wheelCount; i++)
        {
            const AjWheelDesc& wheel = desc->wheels[i];
            WheelSettings* common;
            if (desc->tracked)
            {
                auto* tv = new WheelSettingsTV;
                tv->mLongitudinalFriction *= wheel.friction;
                tv->mLateralFriction *= wheel.friction;
                common = tv;
            }
            else
            {
                auto* wv = new WheelSettingsWV;
                wv->mMaxSteerAngle = wheel.maxSteer;
                wv->mMaxBrakeTorque = wheel.maxBrakeTorque;
                wv->mMaxHandBrakeTorque = wheel.maxHandbrakeTorque;
                wv->mInertia = wheel.inertia;
                ScaleCurve(wv->mLongitudinalFriction, wheel.friction);
                ScaleCurve(wv->mLateralFriction, wheel.friction);
                common = wv;
            }

            common->mPosition = ToJolt(wheel.position);
            common->mSuspensionMinLength = 0.0f;
            common->mSuspensionMaxLength = wheel.suspensionMaxLength;
            common->mSuspensionSpring = SpringSettings(ESpringMode::FrequencyAndDamping, wheel.springFrequency, wheel.springDamping);
            common->mRadius = wheel.radius;
            common->mWidth = wheel.width;
            settings.mWheels.push_back(common);
            vehicle->wheels.push_back(common);
        }

        if (desc->tracked)
        {
            Ref<TrackedVehicleControllerSettings> controller = new TrackedVehicleControllerSettings;
            FillEngine(controller->mEngine, *desc);
            FillTransmission(controller->mTransmission, *desc);
            for (int side = 0; side < 2; side++)
            {
                const AjTrackDesc& track = desc->tracks[side];
                VehicleTrackSettings& out = controller->mTracks[side];
                out.mWheels.clear();
                for (uint32_t i = 0; i < track.wheelCount; i++)
                {
                    out.mWheels.push_back(track.wheels[i]);
                }

                out.mDrivenWheel = track.drivenWheel;
                out.mDifferentialRatio = track.ratio;
                out.mMaxBrakeTorque = track.maxBrakeTorque;
            }

            settings.mController = controller;
        }
        else
        {
            Ref<WheeledVehicleControllerSettings> controller = new WheeledVehicleControllerSettings;
            FillEngine(controller->mEngine, *desc);
            FillTransmission(controller->mTransmission, *desc);
            for (uint32_t i = 0; i < desc->differentialCount; i++)
            {
                VehicleDifferentialSettings differential;
                differential.mLeftWheel = desc->differentials[i].leftWheel;
                differential.mRightWheel = desc->differentials[i].rightWheel;
                differential.mDifferentialRatio = desc->differentials[i].ratio;
                differential.mEngineTorqueRatio = desc->differentials[i].engineTorqueRatio;
                controller->mDifferentials.push_back(differential);
            }

            settings.mController = controller;
        }

        {
            BodyLockWrite lock(world->system.GetBodyLockInterface(), Id(body));
            if (!lock.Succeeded())
            {
                delete vehicle;
                return nullptr;
            }

            vehicle->constraint = new VehicleConstraint(lock.GetBody(), settings);
            vehicle->constraint->SetVehicleCollisionTester(new VehicleCollisionTesterCastCylinder(lock.GetBody().GetObjectLayer(), 0.1f));
        }

        world->system.AddConstraint(vehicle->constraint);
        world->system.AddStepListener(vehicle->constraint);
        vehicle->Transmission().Set(0, 0.0f); // neutral
        return vehicle;
    }

    WEFT_JOLT_API void aj_vehicle_destroy(AjVehicle* vehicle)
    {
        if (vehicle == nullptr)
        {
            return;
        }

        vehicle->world->system.RemoveStepListener(vehicle->constraint);
        vehicle->world->system.RemoveConstraint(vehicle->constraint);
        delete vehicle;
    }

    WEFT_JOLT_API void aj_vehicle_set_gearbox(AjVehicle* vehicle, float ratio, float clutch)
    {
        VehicleTransmission& transmission = vehicle->Transmission();
        if (std::fabs(ratio) < 1e-6f)
        {
            transmission.Set(0, 0.0f);
            return;
        }

        transmission.mGearRatios[0] = std::fabs(ratio);
        transmission.mReverseGearRatios[0] = -std::fabs(ratio);
        transmission.Set(ratio > 0 ? 1 : -1, std::min(std::max(clutch, 0.0f), 1.0f));
    }

    WEFT_JOLT_API void aj_vehicle_drive_wheeled(AjVehicle* vehicle, float forward, float brake, float handbrake)
    {
        // The steering is in each wheel's angle, so the controller's input is 1: it sets the wheel to its maximum angle.
        static_cast<WheeledVehicleController*>(vehicle->constraint->GetController())->SetDriverInput(forward, 1.0f, brake, handbrake);
    }

    WEFT_JOLT_API void aj_vehicle_drive_tracked(AjVehicle* vehicle, float forward, float left, float right, float brake)
    {
        static_cast<TrackedVehicleController*>(vehicle->constraint->GetController())->SetDriverInput(forward, left, right, brake);
    }

    WEFT_JOLT_API void aj_vehicle_set_wheel_steer(AjVehicle* vehicle, uint32_t wheel, float angleRadians)
    {
        if (!vehicle->tracked && wheel < vehicle->wheels.size())
        {
            static_cast<WheelSettingsWV*>(vehicle->wheels[wheel].GetPtr())->mMaxSteerAngle = angleRadians;
        }
    }

    WEFT_JOLT_API void aj_vehicle_set_wheel_brake(AjVehicle* vehicle, uint32_t wheel, float torque)
    {
        if (!vehicle->tracked && wheel < vehicle->wheels.size())
        {
            static_cast<WheelSettingsWV*>(vehicle->wheels[wheel].GetPtr())->mMaxBrakeTorque = torque;
        }
    }

    WEFT_JOLT_API float aj_vehicle_get_engine_rpm(const AjVehicle* vehicle) { return vehicle->Engine().GetCurrentRPM(); }

    WEFT_JOLT_API float aj_vehicle_get_engine_torque(const AjVehicle* vehicle, float throttle) { return vehicle->Engine().GetTorque(throttle); }

    WEFT_JOLT_API float aj_vehicle_get_gear_ratio(const AjVehicle* vehicle) { return vehicle->Transmission().GetCurrentRatio(); }

    WEFT_JOLT_API int32_t aj_vehicle_get_gear(const AjVehicle* vehicle) { return vehicle->Transmission().GetCurrentGear(); }

    WEFT_JOLT_API bool aj_vehicle_get_wheel_state(const AjVehicle* vehicle, uint32_t index, AjWheelState* state)
    {
        if (index >= vehicle->wheels.size())
        {
            return false;
        }

        const Wheel* wheel = vehicle->constraint->GetWheels()[index];
        std::memset(state, 0, sizeof(*state));
        state->contact = wheel->HasContact();
        state->angularVelocity = wheel->GetAngularVelocity();
        state->steerAngle = wheel->GetSteerAngle();
        state->suspensionLength = wheel->GetSuspensionLength();
        state->suspensionLambda = wheel->GetSuspensionLambda();
        state->contactBody = AJ_INVALID_BODY;
        if (state->contact)
        {
            state->contactPoint = FromJolt(wheel->GetContactPosition());
            state->contactNormal = FromJolt(wheel->GetContactNormal());
            state->contactBody = wheel->GetContactBodyID().GetIndexAndSequenceNumber();
        }

        if (!vehicle->tracked)
        {
            state->grip = static_cast<const WheelSettingsWV*>(vehicle->wheels[index].GetPtr())->mLongitudinalFriction.GetValue(0.1f);
        }

        // Wheel models have their axle along X, and +X is the vehicle's left.
        Mat44 local = vehicle->constraint->GetWheelLocalTransform(index, Vec3(-1, 0, 0), Vec3(0, 1, 0));
        state->localPosition = FromJolt(local.GetTranslation());
        state->localRotation = FromJolt(local.GetQuaternion());
        return true;
    }
}

// ---- A drawbar -----------------------------------------------------------------------------------------------------------------------

struct AjJoint
{
    AjWorld* world;
    Ref<Constraint> constraint;
};

extern "C"
{
    WEFT_JOLT_API AjJoint* aj_drawbar_create(AjWorld* world, const AjDrawbarDesc* desc)
    {
        SixDOFConstraintSettings settings;
        settings.mSpace = EConstraintSpace::WorldSpace;
        settings.mPosition1 = ToJolt(desc->positionA);
        settings.mAxisX1 = ToJolt(desc->axisXA);
        settings.mAxisY1 = ToJolt(desc->axisYA);
        settings.mPosition2 = ToJolt(desc->positionB);
        settings.mAxisX2 = ToJolt(desc->axisXB);
        settings.mAxisY2 = ToJolt(desc->axisYB);
        settings.MakeFixedAxis(SixDOFConstraintSettings::EAxis::TranslationX);
        settings.MakeFixedAxis(SixDOFConstraintSettings::EAxis::TranslationY);
        settings.MakeFixedAxis(SixDOFConstraintSettings::EAxis::TranslationZ);
        settings.SetLimitedAxis(SixDOFConstraintSettings::EAxis::RotationX, -desc->angularLimits.x, desc->angularLimits.x);
        settings.SetLimitedAxis(SixDOFConstraintSettings::EAxis::RotationY, -desc->angularLimits.y, desc->angularLimits.y);
        settings.SetLimitedAxis(SixDOFConstraintSettings::EAxis::RotationZ, -desc->angularLimits.z, desc->angularLimits.z);
        TwoBodyConstraint* constraint = Bodies(world).CreateConstraint(&settings, Id(desc->bodyA), Id(desc->bodyB));
        if (constraint == nullptr)
        {
            return nullptr;
        }

        world->system.AddConstraint(constraint);
        return new AjJoint{ world, constraint };
    }

    WEFT_JOLT_API void aj_drawbar_destroy(AjJoint* joint)
    {
        if (joint != nullptr)
        {
            joint->world->system.RemoveConstraint(joint->constraint);
            delete joint;
        }
    }
}

// ---- Constraints -----------------------------------------------------------------------------------------------------------------------

namespace
{
    constexpr float cPi = 3.14159265358979323846f;
    constexpr float cBig = 1.0e30f;
    constexpr float cDefaultMotorFrequency = 4.0f;
    constexpr float cDefaultMotorDamping = 1.0f;

    // The frame's X axis made a unit vector and its Y axis one at a right angle to it (any, when they were the same or one was zero), so that Jolt's checks on its settings hold whatever the caller gave.
    void Orthonormal(AjVec3 xIn, AjVec3 yIn, Vec3& x, Vec3& y)
    {
        x = ToJolt(xIn);
        x = x.LengthSq() > 1e-12f ? x.Normalized() : Vec3::sAxisX();
        y = ToJolt(yIn);
        y = y - x * x.Dot(y);
        if (y.LengthSq() < 1e-8f)
        {
            y = x.GetNormalizedPerpendicular();
        }
        else
        {
            y = y.Normalized();
        }
    }

    SpringSettings Spring(float frequency, float damping)
    {
        return SpringSettings(ESpringMode::FrequencyAndDamping, std::max(frequency, 0.0f), std::max(damping, 0.0f));
    }

    float Clamped(float v, float low, float high) { return std::min(std::max(v, low), high); }

    float Norm2(float a, float b) { return std::sqrt(a * a + b * b); }

    EMotorState StateOf(int32_t mode)
    {
        return mode == AJ_MOTOR_VELOCITY ? EMotorState::Velocity : mode == AJ_MOTOR_POSITION ? EMotorState::Position : EMotorState::Off;
    }

    MotorSettings MotorOf(const AjConstraintMotor& motor, bool torque)
    {
        MotorSettings settings;
        settings.mSpringSettings = Spring(motor.springFrequency > 0 ? motor.springFrequency : cDefaultMotorFrequency, motor.springFrequency > 0 || motor.springDamping > 0 ? motor.springDamping : cDefaultMotorDamping);
        float limit = motor.maxForce > 0 ? motor.maxForce : FLT_MAX;
        if (torque)
        {
            settings.SetTorqueLimit(limit);
        }
        else
        {
            settings.SetForceLimit(limit);
        }

        return settings;
    }

    // The limits that a six-DOF axis mode and range come to: fixed is min = max = 0, free is as far as it goes.
    void SixDofRange(const AjConstraintLimits& limits, int axis, float& low, float& high)
    {
        switch (limits.axisMode[axis])
        {
            case AJ_AXIS_FREE:
                low = -FLT_MAX;
                high = FLT_MAX;
                break;
            case AJ_AXIS_LIMITED:
                low = limits.axisMin[axis];
                high = std::max(limits.axisMax[axis], low);
                if (low == high)
                {
                    high = low + 1e-6f; // a range of nothing is a fixed axis, and only mode 0 asks for that
                }

                break;
            default:
                low = 0;
                high = 0;
                break;
        }

        if (axis >= 3 && limits.axisMode[axis] == AJ_AXIS_LIMITED)
        {
            low = Clamped(low, -cPi, cPi);
            high = Clamped(high, -cPi, cPi);
        }
    }

    void ApplyLimits(AjConstraint* c, const AjConstraintLimits& l)
    {
        TwoBodyConstraint* base = c->constraint;
        switch (c->kind)
        {
            case AJ_CONSTRAINT_HINGE:
            {
                HingeConstraint* hinge = static_cast<HingeConstraint*>(base);
                hinge->SetLimits(Clamped(l.min, -cPi, 0.0f), Clamped(l.max, 0.0f, cPi));
                hinge->SetLimitsSpringSettings(Spring(l.springFrequency, l.springDamping));
                break;
            }

            case AJ_CONSTRAINT_SLIDER:
            {
                SliderConstraint* slider = static_cast<SliderConstraint*>(base);
                slider->SetLimits(l.min <= -cBig ? -FLT_MAX : Clamped(l.min, -FLT_MAX, 0.0f), l.max >= cBig ? FLT_MAX : Clamped(l.max, 0.0f, FLT_MAX));
                slider->SetLimitsSpringSettings(Spring(l.springFrequency, l.springDamping));
                break;
            }

            case AJ_CONSTRAINT_DISTANCE:
            {
                DistanceConstraint* distance = static_cast<DistanceConstraint*>(base);
                float low = l.min < 0 ? c->initialDistance : l.min;
                float high = l.max < 0 ? c->initialDistance : std::max(l.max, low);
                distance->SetDistance(std::min(low, high), high);
                distance->SetLimitsSpringSettings(Spring(l.springFrequency, l.springDamping));
                break;
            }

            case AJ_CONSTRAINT_CONE:
                static_cast<ConeConstraint*>(base)->SetHalfConeAngle(Clamped(l.swingNormal, 0.0f, cPi));
                break;

            case AJ_CONSTRAINT_SWING_TWIST:
            {
                SwingTwistConstraint* swing = static_cast<SwingTwistConstraint*>(base);
                float low = Clamped(l.min, -cPi, cPi);
                swing->SetNormalHalfConeAngle(Clamped(l.swingNormal, 0.0f, cPi));
                swing->SetPlaneHalfConeAngle(Clamped(l.swingPlane, 0.0f, cPi));
                swing->SetTwistMinAngle(low);
                swing->SetTwistMaxAngle(std::max(Clamped(l.max, -cPi, cPi), low));
                break;
            }

            case AJ_CONSTRAINT_SIX_DOF:
            {
                SixDOFConstraint* six = static_cast<SixDOFConstraint*>(base);
                float low[6];
                float high[6];
                for (int axis = 0; axis < 6; axis++)
                {
                    SixDofRange(l, axis, low[axis], high[axis]);
                }

                six->SetTranslationLimits(Vec3(low[0], low[1], low[2]), Vec3(high[0], high[1], high[2]));
                six->SetRotationLimits(Vec3(low[3], low[4], low[5]), Vec3(high[3], high[4], high[5]));
                for (int axis = 0; axis < 3; axis++)
                {
                    six->SetLimitsSpringSettings(SixDOFConstraintSettings::EAxis(axis), Spring(l.springFrequency, l.springDamping));
                }

                break;
            }

            default:
                break;
        }
    }

    void ApplyMotor(AjConstraint* c, const AjConstraintMotor& m)
    {
        TwoBodyConstraint* base = c->constraint;
        switch (c->kind)
        {
            case AJ_CONSTRAINT_HINGE:
            {
                HingeConstraint* hinge = static_cast<HingeConstraint*>(base);
                hinge->GetMotorSettings() = MotorOf(m, true);
                hinge->SetMotorState(StateOf(m.mode));
                if (m.mode == AJ_MOTOR_VELOCITY)
                {
                    hinge->SetTargetAngularVelocity(m.target);
                }
                else if (m.mode == AJ_MOTOR_POSITION)
                {
                    hinge->SetTargetAngle(m.target);
                }

                break;
            }

            case AJ_CONSTRAINT_SLIDER:
            {
                SliderConstraint* slider = static_cast<SliderConstraint*>(base);
                slider->GetMotorSettings() = MotorOf(m, false);
                slider->SetMotorState(StateOf(m.mode));
                if (m.mode == AJ_MOTOR_VELOCITY)
                {
                    slider->SetTargetVelocity(m.target);
                }
                else if (m.mode == AJ_MOTOR_POSITION)
                {
                    slider->SetTargetPosition(m.target);
                }

                break;
            }

            case AJ_CONSTRAINT_SWING_TWIST:
            {
                SwingTwistConstraint* swing = static_cast<SwingTwistConstraint*>(base);
                swing->GetTwistMotorSettings() = MotorOf(m, true);
                swing->SetTwistMotorState(StateOf(m.mode));
                if (m.mode == AJ_MOTOR_VELOCITY)
                {
                    swing->SetTargetAngularVelocityCS(Vec3(m.target, 0, 0));
                }
                else if (m.mode == AJ_MOTOR_POSITION)
                {
                    swing->SetTargetOrientationCS(Quat::sRotation(Vec3::sAxisX(), m.target));
                }

                break;
            }

            default:
                break;
        }
    }

    // The body (or the world) at one end of a constraint.
    const Body& EndOf(const TwoBodyConstraint* constraint, bool first)
    {
        return first ? *constraint->GetBody1() : *constraint->GetBody2();
    }

    void WakeBodies(AjConstraint* c)
    {
        for (AjBodyId id : { c->bodyA, c->bodyB })
        {
            if (id != AJ_INVALID_BODY && Bodies(c->world).GetMotionType(Id(id)) != EMotionType::Static)
            {
                Bodies(c->world).ActivateBody(Id(id));
            }
        }
    }
}

extern "C"
{
    WEFT_JOLT_API AjConstraint* aj_constraint_create(AjWorld* world, const AjConstraintDesc* desc)
    {
        if (desc->bodyA == AJ_INVALID_BODY && desc->bodyB == AJ_INVALID_BODY)
        {
            return nullptr;
        }

        Vec3 xA, yA, xB, yB;
        Orthonormal(desc->axisXA, desc->axisYA, xA, yA);
        Orthonormal(desc->axisXB, desc->axisYB, xB, yB);
        RVec3 pA = ToJolt(desc->positionA);
        RVec3 pB = ToJolt(desc->positionB);

        // Everything is made unlimited and without a motor, and the limits and the motor are applied after, the way they are changed later.
        Ref<TwoBodyConstraintSettings> settings;
        switch (desc->kind)
        {
            case AJ_CONSTRAINT_FIXED:
            {
                FixedConstraintSettings* fixed = new FixedConstraintSettings;
                fixed->mSpace = EConstraintSpace::WorldSpace;
                fixed->mAutoDetectPoint = false;
                fixed->mPoint1 = pA;
                fixed->mAxisX1 = xA;
                fixed->mAxisY1 = yA;
                fixed->mPoint2 = pB;
                fixed->mAxisX2 = xB;
                fixed->mAxisY2 = yB;
                settings = fixed;
                break;
            }

            case AJ_CONSTRAINT_POINT:
            {
                PointConstraintSettings* point = new PointConstraintSettings;
                point->mSpace = EConstraintSpace::WorldSpace;
                point->mPoint1 = pA;
                point->mPoint2 = pB;
                settings = point;
                break;
            }

            case AJ_CONSTRAINT_HINGE:
            {
                HingeConstraintSettings* hinge = new HingeConstraintSettings;
                hinge->mSpace = EConstraintSpace::WorldSpace;
                hinge->mPoint1 = pA;
                hinge->mHingeAxis1 = xA;
                hinge->mNormalAxis1 = yA;
                hinge->mPoint2 = pB;
                hinge->mHingeAxis2 = xB;
                hinge->mNormalAxis2 = yB;
                settings = hinge;
                break;
            }

            case AJ_CONSTRAINT_SLIDER:
            {
                SliderConstraintSettings* slider = new SliderConstraintSettings;
                slider->mSpace = EConstraintSpace::WorldSpace;
                slider->mAutoDetectPoint = false;
                slider->mPoint1 = pA;
                slider->mSliderAxis1 = xA;
                slider->mNormalAxis1 = yA;
                slider->mPoint2 = pB;
                slider->mSliderAxis2 = xB;
                slider->mNormalAxis2 = yB;
                settings = slider;
                break;
            }

            case AJ_CONSTRAINT_DISTANCE:
            {
                DistanceConstraintSettings* distance = new DistanceConstraintSettings;
                distance->mSpace = EConstraintSpace::WorldSpace;
                distance->mPoint1 = pA;
                distance->mPoint2 = pB;
                distance->mMinDistance = -1;
                distance->mMaxDistance = -1; // the distance they are at now
                settings = distance;
                break;
            }

            case AJ_CONSTRAINT_CONE:
            {
                ConeConstraintSettings* cone = new ConeConstraintSettings;
                cone->mSpace = EConstraintSpace::WorldSpace;
                cone->mPoint1 = pA;
                cone->mTwistAxis1 = xA;
                cone->mPoint2 = pB;
                cone->mTwistAxis2 = xB;
                settings = cone;
                break;
            }

            case AJ_CONSTRAINT_SWING_TWIST:
            {
                SwingTwistConstraintSettings* swing = new SwingTwistConstraintSettings;
                swing->mSpace = EConstraintSpace::WorldSpace;
                swing->mPosition1 = pA;
                swing->mTwistAxis1 = xA;
                swing->mPlaneAxis1 = yA;
                swing->mPosition2 = pB;
                swing->mTwistAxis2 = xB;
                swing->mPlaneAxis2 = yB;
                settings = swing;
                break;
            }

            case AJ_CONSTRAINT_SIX_DOF:
            {
                SixDOFConstraintSettings* six = new SixDOFConstraintSettings;
                six->mSpace = EConstraintSpace::WorldSpace;
                six->mPosition1 = pA;
                six->mAxisX1 = xA;
                six->mAxisY1 = yA;
                six->mPosition2 = pB;
                six->mAxisX2 = xB;
                six->mAxisY2 = yB;
                settings = six;
                break;
            }

            default:
                return nullptr;
        }

        BodyInterface& bodies = Bodies(world);
        for (AjBodyId id : { desc->bodyA, desc->bodyB })
        {
            if (id != AJ_INVALID_BODY && !bodies.IsAdded(Id(id)))
            {
                return nullptr;
            }
        }

        TwoBodyConstraint* made = bodies.CreateConstraint(settings, desc->bodyA == AJ_INVALID_BODY ? BodyID() : Id(desc->bodyA), desc->bodyB == AJ_INVALID_BODY ? BodyID() : Id(desc->bodyB));
        if (made == nullptr)
        {
            return nullptr;
        }

        AjConstraint* constraint = new AjConstraint{ world, made, desc->kind, desc->bodyA, desc->bodyB, 0 };
        if (desc->kind == AJ_CONSTRAINT_DISTANCE)
        {
            constraint->initialDistance = static_cast<DistanceConstraint*>(made)->GetMaxDistance();
        }

        ApplyLimits(constraint, desc->limits);
        ApplyMotor(constraint, desc->motor);
        world->system.AddConstraint(made);
        world->constraints.push_back(constraint);
        return constraint;
    }

    WEFT_JOLT_API void aj_constraint_destroy(AjConstraint* constraint)
    {
        if (constraint == nullptr)
        {
            return;
        }

        AjWorld* world = constraint->world;
        if (constraint->constraint != nullptr)
        {
            world->system.RemoveConstraint(constraint->constraint);
        }

        world->constraints.erase(std::remove(world->constraints.begin(), world->constraints.end(), constraint), world->constraints.end());
        delete constraint;
    }

    WEFT_JOLT_API bool aj_constraint_is_alive(const AjConstraint* constraint) { return constraint != nullptr && constraint->constraint != nullptr; }

    WEFT_JOLT_API void aj_constraint_set_enabled(AjConstraint* constraint, bool enabled)
    {
        if (constraint->constraint != nullptr && constraint->constraint->GetEnabled() != enabled)
        {
            constraint->constraint->SetEnabled(enabled);
            WakeBodies(constraint);
        }
    }

    WEFT_JOLT_API bool aj_constraint_get_enabled(const AjConstraint* constraint)
    {
        return constraint->constraint != nullptr && constraint->constraint->GetEnabled();
    }

    WEFT_JOLT_API void aj_constraint_set_limits(AjConstraint* constraint, const AjConstraintLimits* limits)
    {
        if (constraint->constraint != nullptr)
        {
            ApplyLimits(constraint, *limits);
            WakeBodies(constraint);
        }
    }

    WEFT_JOLT_API void aj_constraint_set_motor(AjConstraint* constraint, const AjConstraintMotor* motor)
    {
        if (constraint->constraint != nullptr)
        {
            ApplyMotor(constraint, *motor);
            WakeBodies(constraint);
        }
    }

    WEFT_JOLT_API bool aj_constraint_get_state(const AjConstraint* constraint, AjConstraintState* state)
    {
        *state = AjConstraintState{};
        const TwoBodyConstraint* base = constraint->constraint;
        if (base == nullptr)
        {
            return false;
        }

        const Body& a = EndOf(base, true);
        const Body& b = EndOf(base, false);
        // The point of the first frame in the world, and its X axis: where the relative speeds are read.
        RMat44 frame = a.GetCenterOfMassTransform() * RMat44(base->GetConstraintToBody1Matrix());
        Vec3 axis = frame.GetAxisX();
        RVec3 point = frame.GetTranslation();
        Vec3 relativeVelocity = b.GetPointVelocity(point) - a.GetPointVelocity(point);
        Vec3 relativeSpin = b.GetAngularVelocity() - a.GetAngularVelocity();
        switch (constraint->kind)
        {
            case AJ_CONSTRAINT_FIXED:
            {
                const FixedConstraint* fixed = static_cast<const FixedConstraint*>(base);
                state->positionImpulse = fixed->GetTotalLambdaPosition().Length();
                state->rotationImpulse = fixed->GetTotalLambdaRotation().Length();
                break;
            }

            case AJ_CONSTRAINT_POINT:
                state->positionImpulse = static_cast<const PointConstraint*>(base)->GetTotalLambdaPosition().Length();
                break;

            case AJ_CONSTRAINT_HINGE:
            {
                const HingeConstraint* hinge = static_cast<const HingeConstraint*>(base);
                state->value = hinge->GetCurrentAngle();
                state->velocity = relativeSpin.Dot(axis);
                state->positionImpulse = hinge->GetTotalLambdaPosition().Length();
                Vector<2> rotation = hinge->GetTotalLambdaRotation();
                float swing = Norm2(rotation[0], rotation[1]);
                state->rotationImpulse = std::sqrt(swing * swing + hinge->GetTotalLambdaRotationLimits() * hinge->GetTotalLambdaRotationLimits() + hinge->GetTotalLambdaMotor() * hinge->GetTotalLambdaMotor());
                break;
            }

            case AJ_CONSTRAINT_SLIDER:
            {
                const SliderConstraint* slider = static_cast<const SliderConstraint*>(base);
                state->value = slider->GetCurrentPosition();
                state->velocity = relativeVelocity.Dot(axis);
                Vector<2> position = slider->GetTotalLambdaPosition();
                float across = Norm2(position[0], position[1]);
                state->positionImpulse = std::sqrt(across * across + slider->GetTotalLambdaPositionLimits() * slider->GetTotalLambdaPositionLimits() + slider->GetTotalLambdaMotor() * slider->GetTotalLambdaMotor());
                state->rotationImpulse = slider->GetTotalLambdaRotation().Length();
                break;
            }

            case AJ_CONSTRAINT_DISTANCE:
            {
                const DistanceConstraint* distance = static_cast<const DistanceConstraint*>(base);
                RVec3 p1 = a.GetCenterOfMassTransform() * RVec3(base->GetConstraintToBody1Matrix().GetTranslation());
                RVec3 p2 = b.GetCenterOfMassTransform() * RVec3(base->GetConstraintToBody2Matrix().GetTranslation());
                Vec3 between = Vec3(p2 - p1);
                state->value = between.Length();
                state->velocity = state->value > 1e-6f ? (b.GetPointVelocity(p2) - a.GetPointVelocity(p1)).Dot(between / state->value) : 0.0f;
                state->positionImpulse = std::abs(distance->GetTotalLambdaPosition());
                break;
            }

            case AJ_CONSTRAINT_CONE:
            {
                const ConeConstraint* cone = static_cast<const ConeConstraint*>(base);
                Vec3 axisB = (b.GetCenterOfMassTransform() * RMat44(base->GetConstraintToBody2Matrix())).GetAxisX();
                state->value = std::acos(Clamped(axis.Dot(axisB), -1.0f, 1.0f));
                state->positionImpulse = cone->GetTotalLambdaPosition().Length();
                state->rotationImpulse = std::abs(cone->GetTotalLambdaRotation());
                break;
            }

            case AJ_CONSTRAINT_SWING_TWIST:
            {
                const SwingTwistConstraint* swing = static_cast<const SwingTwistConstraint*>(base);
                Quat swingPart, twistPart;
                swing->GetRotationInConstraintSpace().GetSwingTwist(swingPart, twistPart);
                float twist = 2.0f * std::atan2(twistPart.GetX(), twistPart.GetW());
                state->value = twist > cPi ? twist - 2.0f * cPi : twist < -cPi ? twist + 2.0f * cPi : twist;
                state->velocity = relativeSpin.Dot(axis);
                state->positionImpulse = swing->GetTotalLambdaPosition().Length();
                float limits = std::sqrt(swing->GetTotalLambdaTwist() * swing->GetTotalLambdaTwist() + swing->GetTotalLambdaSwingY() * swing->GetTotalLambdaSwingY() + swing->GetTotalLambdaSwingZ() * swing->GetTotalLambdaSwingZ());
                float motor = swing->GetTotalLambdaMotor().Length();
                state->rotationImpulse = std::sqrt(limits * limits + motor * motor);
                break;
            }

            case AJ_CONSTRAINT_SIX_DOF:
            {
                const SixDOFConstraint* six = static_cast<const SixDOFConstraint*>(base);
                float motion = six->GetTotalLambdaMotorTranslation().Length();
                float turn = six->GetTotalLambdaMotorRotation().Length();
                state->positionImpulse = Norm2(six->GetTotalLambdaPosition().Length(), motion);
                state->rotationImpulse = Norm2(six->GetTotalLambdaRotation().Length(), turn);
                break;
            }

            default:
                break;
        }

        return true;
    }

    WEFT_JOLT_API uint32_t aj_world_get_constraint_count(const AjWorld* world) { return uint32_t(world->system.GetConstraints().size()); }
}

// ---- Ragdolls --------------------------------------------------------------------------------------------------------------------

namespace
{
    // At strength 1 a joint pulls to its target with a stiffness of this many newton metres per radian for each kilogram it holds up (so that an arm of 3.5 kg is held within a few degrees of its pose against gravity), and uses
    // at most this many newton metres for each of them.
    constexpr float cRagdollStiffnessPerKilogram = 150.0f;
    constexpr float cRagdollTorquePerKilogram = 40.0f;

    SwingTwistConstraint* JointOf(AjRagdoll* ragdoll, uint32_t part)
    {
        if (part >= ragdoll->parents.size() || ragdoll->settings->GetConstraintIndexForBodyIndex(int(part)) < 0)
        {
            return nullptr;
        }

        return static_cast<SwingTwistConstraint*>(ragdoll->ragdoll->GetConstraint(ragdoll->settings->GetConstraintIndexForBodyIndex(int(part))));
    }

    void SetMotorState(SwingTwistConstraint* joint, EMotorState state)
    {
        joint->SetSwingMotorState(state);
        joint->SetTwistMotorState(state);
    }
}

extern "C"
{
    WEFT_JOLT_API AjRagdoll* aj_ragdoll_create(AjWorld* world, const AjRagdollDesc* desc)
    {
        if (world == nullptr || desc == nullptr || desc->parts == nullptr || desc->partCount == 0)
        {
            return nullptr;
        }

        uint32 count = desc->partCount;
        Ref<Skeleton> skeleton = new Skeleton;
        Ref<RagdollSettings> settings = new RagdollSettings;
        settings->mSkeleton = skeleton;
        settings->mParts.resize(count);
        std::vector<Mat44> matrices(count);
        RVec3 origin = ToJolt(desc->parts[0].position);
        std::vector<float> loads(count);
        std::vector<float> inertias(count);
        std::vector<int32_t> parents(count);
        for (uint32 i = 0; i < count; i++)
        {
            const AjRagdollPartDesc& part = desc->parts[i];
            if (part.shape == nullptr || part.parent >= int32_t(i) || (i == 0 ? part.parent != -1 : part.parent < 0))
            {
                return nullptr;
            }

            skeleton->AddJoint("part" + std::to_string(i), part.parent);
            parents[i] = part.parent;
            loads[i] = part.mass;

            RagdollSettings::Part& body = settings->mParts[i];
            body.SetShape(ToJolt(part.shape));
            body.mPosition = ToJolt(part.position);
            body.mRotation = ToJolt(part.rotation);
            body.mMotionType = desc->kinematic ? EMotionType::Kinematic : EMotionType::Dynamic;
            body.mObjectLayer = MakeObjectLayer(desc->layers, desc->mask, desc->kinematic ? AJ_MOTION_KINEMATIC : AJ_MOTION_DYNAMIC, false);
            body.mFriction = desc->friction;
            body.mRestitution = desc->restitution;
            body.mLinearDamping = desc->linearDamping;
            body.mAngularDamping = desc->angularDamping;
            body.mAllowSleeping = desc->allowSleeping;
            body.mOverrideMassProperties = EOverrideMassProperties::CalculateInertia;
            body.mMassPropertiesOverride.mMass = std::max(part.mass, 0.001f);
            matrices[i] = Mat44::sRotationTranslation(ToJolt(part.rotation), Vec3(ToJolt(part.position) - origin));

            if (part.parent >= 0)
            {
                Vec3 twist, plane;
                Orthonormal(part.twistAxis, part.planeAxis, twist, plane);
                SwingTwistConstraintSettings* joint = new SwingTwistConstraintSettings;
                joint->mSpace = EConstraintSpace::WorldSpace;
                joint->mPosition1 = joint->mPosition2 = ToJolt(part.anchor);
                joint->mTwistAxis1 = joint->mTwistAxis2 = twist;
                joint->mPlaneAxis1 = joint->mPlaneAxis2 = plane;
                float low = Clamped(part.twistMin, -cPi, cPi);
                joint->mTwistMinAngle = low;
                joint->mTwistMaxAngle = std::max(Clamped(part.twistMax, -cPi, cPi), low);
                joint->mNormalHalfConeAngle = Clamped(part.swingNormal, 0.0f, cPi);
                joint->mPlaneHalfConeAngle = Clamped(part.swingPlane, 0.0f, cPi);
                joint->mMaxFrictionTorque = std::max(part.frictionTorque, 0.0f);
                body.mToParent = joint;
            }
        }

        for (uint32 i = count - 1; i > 0; i--)
        {
            loads[parents[i]] += loads[i];
        }

        // The masses are made to hang together (a limb is never much lighter than what it holds), the joints are ordered so that the ones near the root win, and parts that touch do not collide.
        settings->Stabilize();
        for (uint32 i = 0; i < count; i++)
        {
            Vec3 diagonal = settings->mParts[i].GetMassProperties().mInertia.GetDiagonal3();
            inertias[i] = std::max((diagonal.GetX() + diagonal.GetY() + diagonal.GetZ()) / 3.0f, 1e-5f);
        }

        settings->CalculateConstraintPriorities();
        settings->DisableParentChildCollisions(matrices.data(), 0.0f);
        settings->CalculateBodyIndexToConstraintIndex();
        settings->CalculateConstraintIndexToBodyIdxPair();

        uint64 userData = (desc->userData & ~cEventsBit) | (desc->events ? cEventsBit : 0);
        Ragdoll* made = settings->CreateRagdoll(world->nextRagdollGroup++, userData, &world->system);
        if (made == nullptr)
        {
            return nullptr;
        }

        AjRagdoll* ragdoll = new AjRagdoll;
        ragdoll->world = world;
        ragdoll->settings = settings;
        ragdoll->ragdoll = made;
        ragdoll->parents = std::move(parents);
        ragdoll->loads = std::move(loads);
        ragdoll->inertias = std::move(inertias);
        world->ragdolls.push_back(ragdoll);
        return ragdoll;
    }

    WEFT_JOLT_API void aj_ragdoll_destroy(AjRagdoll* ragdoll)
    {
        if (ragdoll == nullptr)
        {
            return;
        }

        AjWorld* world = ragdoll->world;
        if (ragdoll->inWorld)
        {
            ragdoll->ragdoll->RemoveFromPhysicsSystem();
        }

        world->ragdolls.erase(std::remove(world->ragdolls.begin(), world->ragdolls.end(), ragdoll), world->ragdolls.end());
        delete ragdoll;
    }

    WEFT_JOLT_API uint32_t aj_ragdoll_part_count(const AjRagdoll* ragdoll) { return uint32_t(ragdoll->parents.size()); }

    WEFT_JOLT_API AjBodyId aj_ragdoll_get_body(const AjRagdoll* ragdoll, uint32_t part)
    {
        return part < ragdoll->parents.size() ? ragdoll->ragdoll->GetBodyID(int(part)).GetIndexAndSequenceNumber() : AJ_INVALID_BODY;
    }

    WEFT_JOLT_API void aj_ragdoll_add(AjRagdoll* ragdoll, bool activate)
    {
        if (!ragdoll->inWorld)
        {
            ragdoll->ragdoll->AddToPhysicsSystem(activate ? EActivation::Activate : EActivation::DontActivate);
            ragdoll->inWorld = true;
        }
    }

    WEFT_JOLT_API void aj_ragdoll_remove(AjRagdoll* ragdoll)
    {
        if (ragdoll->inWorld)
        {
            ragdoll->ragdoll->RemoveFromPhysicsSystem();
            ragdoll->inWorld = false;
        }
    }

    WEFT_JOLT_API bool aj_ragdoll_is_in_world(const AjRagdoll* ragdoll) { return ragdoll->inWorld; }

    WEFT_JOLT_API void aj_ragdoll_set_pose(AjRagdoll* ragdoll, const AjPartPose* poses)
    {
        BodyInterface& bodies = Bodies(ragdoll->world);
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            bodies.SetPositionAndRotation(ragdoll->ragdoll->GetBodyID(i), ToJolt(poses[i].position), ToJolt(poses[i].rotation), EActivation::DontActivate);
        }

        ragdoll->ragdoll->ResetWarmStart();
    }

    WEFT_JOLT_API void aj_ragdoll_get_pose(const AjRagdoll* ragdoll, AjPartPose* poses)
    {
        const BodyInterface& bodies = Bodies(ragdoll->world);
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            RVec3 position;
            Quat rotation;
            bodies.GetPositionAndRotation(ragdoll->ragdoll->GetBodyID(i), position, rotation);
            poses[i].position = FromJolt(position);
            poses[i].rotation = FromJolt(rotation);
        }
    }

    WEFT_JOLT_API void aj_ragdoll_set_velocities(AjRagdoll* ragdoll, const AjVec3* linear, const AjVec3* angular)
    {
        BodyInterface& bodies = Bodies(ragdoll->world);
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            BodyID id = ragdoll->ragdoll->GetBodyID(i);
            bodies.SetLinearAndAngularVelocity(id, linear != nullptr ? ToJolt(linear[i]) : Vec3::sZero(), angular != nullptr ? ToJolt(angular[i]) : Vec3::sZero());
        }
    }

    WEFT_JOLT_API void aj_ragdoll_set_kinematic(AjRagdoll* ragdoll, bool kinematic)
    {
        BodyInterface& bodies = Bodies(ragdoll->world);
        EMotionType motion = kinematic ? EMotionType::Kinematic : EMotionType::Dynamic;
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            BodyID id = ragdoll->ragdoll->GetBodyID(i);
            if (bodies.GetMotionType(id) != motion)
            {
                // A body that is not in the world has no activation to give: it is activated when it is added.
                bodies.SetMotionType(id, motion, ragdoll->inWorld ? EActivation::Activate : EActivation::DontActivate);
                if (kinematic)
                {
                    bodies.SetLinearAndAngularVelocity(id, Vec3::sZero(), Vec3::sZero()); // a kinematic body keeps moving with the velocity it had
                }
            }
        }
    }

    WEFT_JOLT_API void aj_ragdoll_follow(AjRagdoll* ragdoll, const AjPartPose* poses, float deltaTime)
    {
        BodyInterface& bodies = Bodies(ragdoll->world);
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            BodyID id = ragdoll->ragdoll->GetBodyID(i);
            if (deltaTime > 0 && ragdoll->inWorld && bodies.GetMotionType(id) == EMotionType::Kinematic)
            {
                bodies.MoveKinematic(id, ToJolt(poses[i].position), ToJolt(poses[i].rotation), deltaTime);
            }
            else
            {
                bodies.SetPositionAndRotation(id, ToJolt(poses[i].position), ToJolt(poses[i].rotation), EActivation::DontActivate);
            }
        }
    }

    WEFT_JOLT_API void aj_ragdoll_drive(AjRagdoll* ragdoll, const AjQuat* targets, float strength)
    {
        if (!(strength > 0))
        {
            aj_ragdoll_release(ragdoll);
            return;
        }

        strength = std::min(strength, 1.0f);
        for (uint32 i = 1; i < ragdoll->parents.size(); i++)
        {
            SwingTwistConstraint* joint = JointOf(ragdoll, i);
            if (joint == nullptr)
            {
                continue;
            }

            // A spring of a stiffness (not of a frequency: that one would depend on how light the bodies are), damped about critically for the two bodies it turns against each other.
            float stiffness = strength * cRagdollStiffnessPerKilogram * ragdoll->loads[i];
            float inertia = ragdoll->inertias[i] * ragdoll->inertias[ragdoll->parents[i]] / (ragdoll->inertias[i] + ragdoll->inertias[ragdoll->parents[i]]);
            MotorSettings motor(ESpringMode::StiffnessAndDamping, stiffness, 2.0f * std::sqrt(stiffness * inertia));
            motor.SetTorqueLimit(strength * cRagdollTorquePerKilogram * ragdoll->loads[i]);
            joint->GetSwingMotorSettings() = motor;
            joint->GetTwistMotorSettings() = motor;
            SetMotorState(joint, EMotorState::Position);
            Quat parent = ToJolt(targets[ragdoll->parents[i]]);
            joint->SetTargetOrientationBS(parent.Conjugated() * ToJolt(targets[i]));
        }
    }

    WEFT_JOLT_API void aj_ragdoll_release(AjRagdoll* ragdoll)
    {
        for (uint32 i = 1; i < ragdoll->parents.size(); i++)
        {
            if (SwingTwistConstraint* joint = JointOf(ragdoll, i))
            {
                SetMotorState(joint, EMotorState::Off);
            }
        }
    }

    WEFT_JOLT_API void aj_ragdoll_set_layers(AjRagdoll* ragdoll, uint32_t layers, uint32_t mask)
    {
        BodyInterface& bodies = Bodies(ragdoll->world);
        for (int i = 0; i < int(ragdoll->parents.size()); i++)
        {
            BodyID id = ragdoll->ragdoll->GetBodyID(i);
            bodies.SetObjectLayer(id, MakeObjectLayer(layers, mask, bodies.GetMotionType(id) == EMotionType::Kinematic ? AJ_MOTION_KINEMATIC : AJ_MOTION_DYNAMIC, false));
        }
    }

    WEFT_JOLT_API void aj_ragdoll_activate(AjRagdoll* ragdoll)
    {
        if (ragdoll->inWorld)
        {
            ragdoll->ragdoll->Activate();
        }
    }

    WEFT_JOLT_API bool aj_ragdoll_is_active(const AjRagdoll* ragdoll) { return ragdoll->inWorld && ragdoll->ragdoll->IsActive(); }

    WEFT_JOLT_API bool aj_ragdoll_get_joint_state(const AjRagdoll* ragdoll, uint32_t part, AjRagdollJointState* state)
    {
        *state = AjRagdollJointState{};
        const SwingTwistConstraint* joint = JointOf(const_cast<AjRagdoll*>(ragdoll), part);
        if (joint == nullptr)
        {
            return false;
        }

        Quat swing, twist;
        joint->GetRotationInConstraintSpace().GetSwingTwist(swing, twist);
        float angle = 2.0f * std::atan2(twist.GetX(), twist.GetW());
        state->twist = angle > cPi ? angle - 2.0f * cPi : angle < -cPi ? angle + 2.0f * cPi : angle;
        // The swing has no X part: its Y and Z parts over (1 + w) are tangents of a quarter of the angles about those axes.
        float denominator = 1.0f + swing.GetW();
        state->swingNormal = 4.0f * std::atan(swing.GetY() / denominator);
        state->swingPlane = 4.0f * std::atan(swing.GetZ() / denominator);
        return true;
    }
}

// ---- Debug drawing -----------------------------------------------------------------------------------------------------------------

extern "C"
{
#ifdef JPH_DEBUG_RENDERER
    WEFT_JOLT_API void aj_debug_clear(void)
    {
        if (g_collector != nullptr)
        {
            g_collector->lines.clear();
            g_collector->triangles.clear();
        }
    }

    WEFT_JOLT_API uint32_t aj_debug_line_count(void) { return g_collector != nullptr ? (uint32_t)g_collector->lines.size() : 0; }

    WEFT_JOLT_API const AjDebugLine* aj_debug_lines(void) { return g_collector != nullptr ? g_collector->lines.data() : nullptr; }

    WEFT_JOLT_API uint32_t aj_debug_triangle_count(void) { return g_collector != nullptr ? (uint32_t)g_collector->triangles.size() : 0; }

    WEFT_JOLT_API const AjDebugTriangle* aj_debug_triangles(void) { return g_collector != nullptr ? g_collector->triangles.data() : nullptr; }

    WEFT_JOLT_API void aj_world_draw_debug(AjWorld* world, const AjDebugSettings* settings, AjRVec3 camera)
    {
        DebugCollector& collector = Collector();
        collector.SetCameraPos(RVec3(camera.x, camera.y, camera.z));

        if (settings->shapes || settings->boundingBoxes || settings->centerOfMass || settings->velocities)
        {
            BodyManager::DrawSettings draw;
            draw.mDrawShape = settings->shapes;
            draw.mDrawShapeWireframe = settings->wireframe;
            draw.mDrawShapeColor = settings->colorByMotion ? BodyManager::EShapeColor::MotionTypeColor : BodyManager::EShapeColor::InstanceColor;
            draw.mDrawBoundingBox = settings->boundingBoxes;
            draw.mDrawCenterOfMassTransform = settings->centerOfMass;
            draw.mDrawVelocity = settings->velocities;
            world->system.DrawBodies(draw, &collector);
        }

        if (settings->constraints)
        {
            world->system.DrawConstraints(&collector);
        }

        if (settings->constraintLimits)
        {
            world->system.DrawConstraintLimits(&collector);
        }
    }

    WEFT_JOLT_API void aj_shape_draw_debug(const AjShape* shape, AjRVec3 position, AjQuat rotation, uint32_t color, bool wireframe)
    {
        DebugCollector& collector = Collector();
        collector.SetCameraPos(ToJolt(position));
        RMat44 transform = RMat44::sRotationTranslation(ToJolt(rotation), ToJolt(position)) * Mat44::sTranslation(ToJolt(shape)->GetCenterOfMass());
        ToJolt(shape)->Draw(&collector, transform, Vec3::sReplicate(1.0f), Color(color), false, wireframe);
    }

    WEFT_JOLT_API void aj_character_draw_debug(const AjCharacter* character, bool wireframe)
    {
        DebugCollector& collector = Collector();
        const CharacterVirtual& virtualCharacter = *character->character;
        virtualCharacter.GetShape()->Draw(&collector, virtualCharacter.GetCenterOfMassTransform(), Vec3::sReplicate(1.0f), Color::sGreen, false, wireframe);
    }
#else
    // Built without the debug renderer: the collector stays empty and drawing does nothing.
    WEFT_JOLT_API void aj_debug_clear(void) {}
    WEFT_JOLT_API uint32_t aj_debug_line_count(void) { return 0; }
    WEFT_JOLT_API const AjDebugLine* aj_debug_lines(void) { return nullptr; }
    WEFT_JOLT_API uint32_t aj_debug_triangle_count(void) { return 0; }
    WEFT_JOLT_API const AjDebugTriangle* aj_debug_triangles(void) { return nullptr; }
    WEFT_JOLT_API void aj_world_draw_debug(AjWorld*, const AjDebugSettings*, AjRVec3) {}
    WEFT_JOLT_API void aj_shape_draw_debug(const AjShape*, AjRVec3, AjQuat, uint32_t, bool) {}
    WEFT_JOLT_API void aj_character_draw_debug(const AjCharacter*, bool) {}
#endif
}
