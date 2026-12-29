using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.Jolt;
using Weft.Reflection;
using JoltApi = Weft.Native.Jolt.Jolt;

namespace Weft.Physics;

/// <summary>
/// Tracks which dynamic bodies are inside each <see cref="ForceZone"/>'s trigger body (from sensor enter/exit events, plus a one-time overlap query when a zone is added or rebuilt) and applies
/// the zones' forces every fixed step before the world updates.
/// </summary>
internal sealed unsafe class ForceZones
{
    private const double MinPullDistance = 0.01;

    private readonly PhysicsWorld _physics;
    private readonly World _ecs;
    private readonly List<Entity> _observers = [];
    private readonly HashSet<ulong> _dirty = [];
    private readonly List<ulong> _dirtyScratch = [];
    private readonly Dictionary<ulong, ZoneRecord> _zonesByEntity = [];
    private readonly Dictionary<uint, ZoneRecord> _zonesBySensor = [];
    private readonly Dictionary<uint, List<ZoneRecord>> _zonesOfBody = [];
    private readonly Stack<List<ZoneRecord>> _listPool = new();
    private readonly HashSet<ulong> _warned = [];
    private AjQueryHit[] _overlapHits = new AjQueryHit[64];
    private int _enabledCount;

    private sealed class ZoneRecord
    {
        public Entity Entity;
        public ForceZone Applied;
        public BodyRecord? Sensor;
        public readonly HashSet<uint> Inside = [];
    }

    public ForceZones(PhysicsWorld physics, World ecs)
    {
        _physics = physics;
        _ecs = ecs;
        foreach (ObserverEvent trigger in new[] { ObserverEvent.OnAdd, ObserverEvent.OnSet, ObserverEvent.OnRemove })
        {
            _observers.Add(ecs.AddObserver<ForceZone>($"PhysicsForceZone{trigger}", trigger, (Entity entity, ref ForceZone _) => _dirty.Add(entity.Id)));
        }

        using Query<ForceZone> zones = ecs.Query<ForceZone>();
        zones.Each((Entity entity, ref ForceZone _) => _dirty.Add(entity.Id));
    }

    public bool HasEnabledZones => _enabledCount > 0;

    public void Destroy()
    {
        foreach (Entity observer in _observers)
        {
            if (_ecs.IsAlive(observer))
            {
                _ecs.Destroy(observer);
            }
        }

        _observers.Clear();
        DestroyAll();
    }

    public void DestroyAll()
    {
        foreach (List<ZoneRecord> list in _zonesOfBody.Values)
        {
            list.Clear();
            _listPool.Push(list);
        }

        _zonesOfBody.Clear();
        _zonesBySensor.Clear();
        _zonesByEntity.Clear();
        _dirty.Clear();
        _warned.Clear();
        _enabledCount = 0;
    }

    /// <summary>Notifies the force zones when a body was created (a zone's rebuilt trigger, or a new dynamic body that may have spawned inside an existing zone).</summary>
    public void OnBodyCreated(BodyRecord record)
    {
        if (record.Sensor)
        {
            if (_zonesByEntity.ContainsKey(record.Entity.Id) || _ecs.Has<ForceZone>(record.Entity))
            {
                _ = _dirty.Add(record.Entity.Id);
            }

            return;
        }

        if (record.Motion == MotionKind.Dynamic && _zonesBySensor.Count > 0)
        {
            SeedDynamicBody(record);
        }
    }

    /// <summary>Updates zone membership immediately when a body or sensor is teleported.</summary>
    public void OnBodyTeleported(BodyRecord record)
    {
        if (record.Sensor)
        {
            if (_zonesBySensor.TryGetValue(record.BodyId, out ZoneRecord? zone))
            {
                ClearZoneInside(zone);
                SeedSensor(zone, record);
                if (!zone.Applied.Disabled && WakesStationary(in zone.Applied))
                {
                    WakeAll(zone);
                }
            }

            return;
        }

        if (record.Motion == MotionKind.Dynamic && _zonesBySensor.Count > 0)
        {
            RemoveBodyFromAllZones(record.BodyId);
            SeedDynamicBody(record);
        }
    }

    /// <summary>Removes a body that was destroyed or taken out of the simulation from any zone it was in (or detaches a zone whose trigger body went away).</summary>
    public void OnBodyRemoved(uint bodyId)
    {
        if (_zonesBySensor.Remove(bodyId, out ZoneRecord? zone))
        {
            ClearZoneInside(zone);
            zone.Sensor = null;
            _ = _dirty.Add(zone.Entity.Id);
            RecomputeEnabledCount();
        }

        RemoveBodyFromAllZones(bodyId);
    }

    private void RemoveBodyFromAllZones(uint bodyId)
    {
        if (_zonesOfBody.Remove(bodyId, out List<ZoneRecord>? zones))
        {
            for (int i = 0; i < zones.Count; i++)
            {
                _ = zones[i].Inside.Remove(bodyId);
            }

            zones.Clear();
            _listPool.Push(zones);
        }
    }

    public void OnTriggerEnter(uint body1, uint body2)
    {
        HandleEnter(body1, body2);
        HandleEnter(body2, body1);
    }

    public void OnTriggerExit(uint body1, uint body2)
    {
        HandleExit(body1, body2);
        HandleExit(body2, body1);
    }

    /// <summary>Applies pending <see cref="ForceZone"/> additions, edits, removals and trigger-body rebuilds.</summary>
    public void Apply()
    {
        if (_dirty.Count == 0)
        {
            return;
        }

        _dirtyScratch.Clear();
        foreach (ulong id in _dirty)
        {
            _dirtyScratch.Add(id);
        }

        _dirty.Clear();
        _dirtyScratch.Sort();

        for (int i = 0; i < _dirtyScratch.Count; i++)
        {
            Reconcile(new Entity(_dirtyScratch[i]));
        }

        RecomputeEnabledCount();
    }

    /// <summary>Applies all active force zones to dynamic, awake bodies inside them for one fixed step of <paramref name="dt"/> seconds.</summary>
    public void ApplyForces(float dt)
    {
        if (_enabledCount == 0 || _zonesOfBody.Count == 0 || !(dt > 0f))
        {
            return;
        }

        Vector3 worldGravity = _physics.Gravity;
        foreach ((uint bodyId, List<ZoneRecord> zones) in _zonesOfBody)
        {
            if (zones.Count == 0 || !_physics.IsBodyAwakeAndDynamic(bodyId, out BodyRecord? body))
            {
                continue;
            }

            bool anyEnabled = false;
            bool gravityOff = false;
            Vector3 accel = Vector3.Zero;
            Vector3 weightedWind = Vector3.Zero;
            float totalWindRate = 0f;
            float totalLinearDrag = 0f;
            float totalAngularDrag = 0f;
            bool needPose = false;

            for (int i = 0; i < zones.Count; i++)
            {
                ZoneRecord zone = zones[i];
                if (zone.Sensor is null || zone.Applied.Disabled)
                {
                    continue;
                }

                anyEnabled = true;
                AccumulateZone(in zone.Applied, zone.Sensor, ref gravityOff, ref accel, ref weightedWind, ref totalWindRate, ref totalLinearDrag, ref totalAngularDrag, ref needPose);
            }

            if (!anyEnabled)
            {
                continue;
            }

            if (needPose)
            {
                AjRVec3 rawPos;
                AjQuat rawRot;
                JoltApi.BodyGetPose(_physics.Native, bodyId, &rawPos, &rawRot);
                Double3 bodyPos = Convert.FromJolt(rawPos);
                for (int i = 0; i < zones.Count; i++)
                {
                    ZoneRecord zone = zones[i];
                    if (zone.Sensor is null || zone.Applied.Disabled)
                    {
                        continue;
                    }

                    AccumulatePull(in zone.Applied, zone.Sensor.CurrentPosition, bodyPos, ref accel);
                }
            }

            if (gravityOff)
            {
                float gravityFactor = body.Part >= 0 ? 1f : body.Settings.GravityFactor;
                accel -= worldGravity * gravityFactor;
            }

            // The velocity is changed, in place of adding a force: a force restarts the time after which a body that lies still falls asleep, so nothing in a zone would ever sleep.
            float totalRate = totalWindRate + totalLinearDrag;
            if (accel != Vector3.Zero || totalRate > 0f)
            {
                Vector3 velocity = Convert.FromJolt(JoltApi.BodyGetLinearVelocity(_physics.Native, bodyId));
                Vector3 change = (accel + weightedWind - (velocity * totalRate)) * (float)(DragFactor(totalRate, dt) * dt);
                if (change != Vector3.Zero && Convert.IsFinite(change))
                {
                    JoltApi.BodySetLinearVelocity(_physics.Native, bodyId, Convert.ToJolt(velocity + change));
                }
            }

            if (totalAngularDrag > 0f)
            {
                Vector3 w = Convert.FromJolt(JoltApi.BodyGetAngularVelocity(_physics.Native, bodyId));
                if (w != Vector3.Zero)
                {
                    float keep = MathF.Exp(-totalAngularDrag * dt);
                    JoltApi.BodySetAngularVelocity(_physics.Native, bodyId, Convert.ToJolt(w * keep));
                }
            }
        }
    }

    /// <summary>
    /// How much of a step of <paramref name="dt"/> seconds an acceleration <c>a - rate * v</c> works at its first strength, so that the velocity ends where the exact solution does and never past it, however large
    /// <paramref name="rate"/> is: (1 - exp(-rate dt)) / (rate dt).
    /// </summary>
    internal static double DragFactor(float rate, float dt)
    {
        double x = (double)rate * dt;
        return !(x > 0) ? 1.0 : x < 1e-6 ? 1.0 - (0.5 * x) : (1.0 - Math.Exp(-x)) / x;
    }

    /// <summary>Computes the combined effect of all enabled zones overlapping a character capsule.</summary>
    public void ComputeCharacterEffect(
        Double3 capsuleCenter,
        Quaternion capsuleRotation,
        AjShape* capsuleShape,
        uint layers,
        uint mask,
        out bool gravityOff,
        out Vector3 acceleration,
        out Vector3 weightedWind,
        out float totalWindRate,
        out float totalLinearDrag)
    {
        gravityOff = false;
        acceleration = Vector3.Zero;
        weightedWind = Vector3.Zero;
        totalWindRate = 0f;
        totalLinearDrag = 0f;
        if (_enabledCount == 0 || capsuleShape == null)
        {
            return;
        }

        var filter = new AjQueryFilter
        {
            Mask = mask & PhysicsLayers.All,
            Flags = (uint)JoltApi.QueryTriggers,
        };
        uint count = OverlapWithBuffer(capsuleShape, capsuleCenter, capsuleRotation, &filter);
        int written = Math.Min((int)count, _overlapHits.Length);
        float unusedAngular = 0f;
        bool unusedNeedPose = false;
        for (int i = 0; i < written; i++)
        {
            if (!_zonesBySensor.TryGetValue(_overlapHits[i].Body, out ZoneRecord? zone) || zone.Sensor is null)
            {
                continue;
            }

            if ((layers & zone.Sensor.Settings.Mask) == 0)
            {
                continue;
            }

            if (zone.Applied.Disabled)
            {
                continue;
            }

            AccumulateZone(in zone.Applied, zone.Sensor, ref gravityOff, ref acceleration, ref weightedWind, ref totalWindRate, ref totalLinearDrag, ref unusedAngular, ref unusedNeedPose);
            AccumulatePull(in zone.Applied, zone.Sensor.CurrentPosition, capsuleCenter, ref acceleration);
        }
    }

    // ---- Internal state maintenance ---------------------------------------------------------------------------------------------

    private void Reconcile(Entity entity)
    {
        if (!_ecs.IsAlive(entity) || !_ecs.TryGet(entity, out ForceZone fz))
        {
            if (_zonesByEntity.Remove(entity.Id, out ZoneRecord? removed))
            {
                DetachSensor(removed);
            }

            _ = _warned.Remove(entity.Id);
            return;
        }

        BodyRecord? sensor = _physics.RecordOf(entity);
        if (sensor is not { Sensor: true })
        {
            if (_zonesByEntity.TryGetValue(entity.Id, out ZoneRecord? existing))
            {
                DetachSensor(existing);
                existing.Applied = fz;
            }
            else
            {
                _zonesByEntity[entity.Id] = new ZoneRecord { Entity = entity, Applied = fz };
            }

            if (_warned.Add(entity.Id))
            {
                Log.Warn("Physics", $"{Describe(entity)} has a ForceZone but no trigger body (add a Collider with IsTrigger = true)");
            }

            return;
        }

        _ = _warned.Remove(entity.Id);
        if (!_zonesByEntity.TryGetValue(entity.Id, out ZoneRecord? zone))
        {
            zone = new ZoneRecord { Entity = entity, Applied = fz };
            _zonesByEntity[entity.Id] = zone;
            AttachAndSeed(zone, sensor);
            if (!fz.Disabled && (WakesStationary(in fz) || fz.GravityOff))
            {
                WakeAll(zone);
            }

            return;
        }

        bool changedFields = !SameFields(in zone.Applied, in fz);
        bool turnedOn = zone.Applied.Disabled && !fz.Disabled;
        bool turnedOff = !zone.Applied.Disabled && fz.Disabled;
        zone.Applied = fz;

        if (!ReferenceEquals(zone.Sensor, sensor))
        {
            DetachSensor(zone);
            AttachAndSeed(zone, sensor);
            if (!fz.Disabled)
            {
                WakeAll(zone);
            }
        }
        else if ((changedFields && !fz.Disabled) || turnedOn || turnedOff)
        {
            WakeAll(zone);
        }
    }

    private void RecomputeEnabledCount()
    {
        int count = 0;
        foreach (ZoneRecord zone in _zonesByEntity.Values)
        {
            if (zone.Sensor is not null && !zone.Applied.Disabled)
            {
                count++;
            }
        }

        _enabledCount = count;
    }

    private void AttachAndSeed(ZoneRecord zone, BodyRecord sensor)
    {
        zone.Sensor = sensor;
        _zonesBySensor[sensor.BodyId] = zone;
        SeedSensor(zone, sensor);
    }

    private void DetachSensor(ZoneRecord zone)
    {
        if (zone.Sensor is { } old)
        {
            _ = _zonesBySensor.Remove(old.BodyId);
            ClearZoneInside(zone);
            zone.Sensor = null;
        }
    }

    private void ClearZoneInside(ZoneRecord zone)
    {
        if (zone.Inside.Count == 0)
        {
            return;
        }

        foreach (uint bodyId in zone.Inside)
        {
            if (_zonesOfBody.TryGetValue(bodyId, out List<ZoneRecord>? list))
            {
                _ = list.Remove(zone);
                if (list.Count == 0)
                {
                    _ = _zonesOfBody.Remove(bodyId);
                    _listPool.Push(list);
                }
            }
        }

        zone.Inside.Clear();
    }

    private void SeedSensor(ZoneRecord zone, BodyRecord sensor)
    {
        AjShape* shape = JoltApi.BodyGetShape(_physics.Native, sensor.BodyId);
        if (shape == null)
        {
            return;
        }

        uint ignored = sensor.BodyId;
        var filter = new AjQueryFilter
        {
            Mask = sensor.Settings.Mask,
            Flags = 0,
            Ignore = &ignored,
            IgnoreCount = 1,
        };
        uint count = OverlapWithBuffer(shape, sensor.CurrentPosition, sensor.CurrentRotation, &filter);
        int written = Math.Min((int)count, _overlapHits.Length);
        for (int i = 0; i < written; i++)
        {
            uint bodyId = _overlapHits[i].Body;
            if (_physics.RecordOfBody(bodyId) is { Motion: MotionKind.Dynamic, Sensor: false } other && (sensor.Settings.Layers & other.Settings.Mask) != 0)
            {
                AddPair(zone, bodyId);
            }
        }
    }

    private void SeedDynamicBody(BodyRecord body)
    {
        AjShape* shape = JoltApi.BodyGetShape(_physics.Native, body.BodyId);
        if (shape == null)
        {
            return;
        }

        uint ignored = body.BodyId;
        var filter = new AjQueryFilter
        {
            Mask = body.Settings.Mask,
            Flags = (uint)JoltApi.QueryTriggers,
            Ignore = &ignored,
            IgnoreCount = 1,
        };
        uint count = OverlapWithBuffer(shape, body.CurrentPosition, body.CurrentRotation, &filter);
        int written = Math.Min((int)count, _overlapHits.Length);
        for (int i = 0; i < written; i++)
        {
            if (_zonesBySensor.TryGetValue(_overlapHits[i].Body, out ZoneRecord? zone) && zone.Sensor is not null && (zone.Sensor.Settings.Mask & body.Settings.Layers) != 0)
            {
                AddPair(zone, body.BodyId);
                if (!zone.Applied.Disabled && WakesStationary(in zone.Applied))
                {
                    JoltApi.BodyActivate(_physics.Native, body.BodyId);
                }
            }
        }
    }

    private uint OverlapWithBuffer(AjShape* shape, Double3 position, Quaternion rotation, AjQueryFilter* filter)
    {
        AjRVec3 joltPos = Convert.ToJolt(position);
        AjQuat joltRot = Convert.ToJolt(rotation);
        uint count;
        fixed (AjQueryHit* hits = _overlapHits)
        {
            count = JoltApi.OverlapShape(_physics.Native, shape, joltPos, joltRot, filter, hits, (uint)_overlapHits.Length);
        }

        if (count > _overlapHits.Length)
        {
            _overlapHits = new AjQueryHit[Math.Max((int)count, _overlapHits.Length * 2)];
            fixed (AjQueryHit* hits = _overlapHits)
            {
                count = JoltApi.OverlapShape(_physics.Native, shape, joltPos, joltRot, filter, hits, (uint)_overlapHits.Length);
            }
        }

        return count;
    }

    private void HandleEnter(uint sensorId, uint otherId)
    {
        if (!_zonesBySensor.TryGetValue(sensorId, out ZoneRecord? zone))
        {
            return;
        }

        if (_physics.RecordOfBody(otherId) is not { Motion: MotionKind.Dynamic, Sensor: false })
        {
            return;
        }

        AddPair(zone, otherId);
        if (!zone.Applied.Disabled && WakesStationary(in zone.Applied))
        {
            JoltApi.BodyActivate(_physics.Native, otherId);
        }
    }

    private void HandleExit(uint sensorId, uint otherId)
    {
        if (_zonesBySensor.TryGetValue(sensorId, out ZoneRecord? zone))
        {
            RemovePair(zone, otherId);
        }
    }

    private void AddPair(ZoneRecord zone, uint bodyId)
    {
        if (!zone.Inside.Add(bodyId))
        {
            return;
        }

        if (!_zonesOfBody.TryGetValue(bodyId, out List<ZoneRecord>? list))
        {
            list = _listPool.Count > 0 ? _listPool.Pop() : new List<ZoneRecord>(2);
            _zonesOfBody[bodyId] = list;
        }

        // Keep per-body zones ordered by entity id so overlapping additions are deterministic regardless of thread order.
        int index = 0;
        while (index < list.Count && list[index].Entity.Id < zone.Entity.Id)
        {
            index++;
        }

        list.Insert(index, zone);
    }

    private void RemovePair(ZoneRecord zone, uint bodyId)
    {
        if (!zone.Inside.Remove(bodyId))
        {
            return;
        }

        if (_zonesOfBody.TryGetValue(bodyId, out List<ZoneRecord>? list))
        {
            _ = list.Remove(zone);
            if (list.Count == 0)
            {
                _ = _zonesOfBody.Remove(bodyId);
                _listPool.Push(list);
            }
        }
    }

    private void WakeAll(ZoneRecord zone)
    {
        foreach (uint bodyId in zone.Inside)
        {
            if (_physics.RecordOfBody(bodyId) is { Motion: MotionKind.Dynamic })
            {
                JoltApi.BodyActivate(_physics.Native, bodyId);
            }
        }
    }

    private static void AccumulateZone(
        in ForceZone fz,
        BodyRecord sensor,
        ref bool gravityOff,
        ref Vector3 accel,
        ref Vector3 weightedWind,
        ref float totalWindRate,
        ref float totalLinearDrag,
        ref float totalAngularDrag,
        ref bool needPose)
    {
        gravityOff |= fz.GravityOff;
        if (Convert.IsFinite(fz.Acceleration) && fz.Acceleration != Vector3.Zero)
        {
            accel += Vector3.Transform(fz.Acceleration, sensor.CurrentRotation);
        }

        if (float.IsFinite(fz.WindStrength) && fz.WindStrength > 0f)
        {
            totalWindRate += fz.WindStrength;
            if (Convert.IsFinite(fz.Wind) && fz.Wind != Vector3.Zero)
            {
                weightedWind += Vector3.Transform(fz.Wind, sensor.CurrentRotation) * fz.WindStrength;
            }
        }

        if (float.IsFinite(fz.LinearDrag) && fz.LinearDrag > 0f)
        {
            totalLinearDrag += fz.LinearDrag;
        }

        if (float.IsFinite(fz.AngularDrag) && fz.AngularDrag > 0f)
        {
            totalAngularDrag += fz.AngularDrag;
        }

        if (float.IsFinite(fz.Pull) && fz.Pull != 0f)
        {
            needPose = true;
        }
    }

    private static void AccumulatePull(in ForceZone fz, Double3 zoneOrigin, Double3 targetPos, ref Vector3 accel)
    {
        if (!float.IsFinite(fz.Pull) || fz.Pull == 0f)
        {
            return;
        }

        Double3 delta = zoneOrigin - targetPos;
        double distSq = delta.LengthSquared();
        if (distSq < MinPullDistance * MinPullDistance)
        {
            return;
        }

        double dist = Math.Sqrt(distSq);
        float range = float.IsFinite(fz.PullRange) && fz.PullRange > 0f ? fz.PullRange : 0f;
        if (range > 0f && dist >= range)
        {
            return;
        }

        float falloff = range > 0f ? (float)(1.0 - (dist / range)) : 1f;
        var dir = new Vector3((float)(delta.X / dist), (float)(delta.Y / dist), (float)(delta.Z / dist));
        accel += dir * (fz.Pull * falloff);
    }

    private static bool WakesStationary(in ForceZone fz) =>
        (Convert.IsFinite(fz.Acceleration) && fz.Acceleration != Vector3.Zero)
        || (float.IsFinite(fz.WindStrength) && fz.WindStrength > 0f && Convert.IsFinite(fz.Wind) && fz.Wind != Vector3.Zero)
        || (float.IsFinite(fz.Pull) && fz.Pull != 0f);

    private static bool SameFields(in ForceZone a, in ForceZone b) =>
        a.Acceleration == b.Acceleration
        && a.Wind == b.Wind
        && a.WindStrength == b.WindStrength
        && a.Pull == b.Pull
        && a.PullRange == b.PullRange
        && a.GravityOff == b.GravityOff
        && a.LinearDrag == b.LinearDrag
        && a.AngularDrag == b.AngularDrag
        && a.Disabled == b.Disabled;

    private string Describe(Entity entity) => _ecs.GetName(entity) is { Length: > 0 } name ? $"'{name}' ({entity.Id})" : $"entity {entity.Id}";
}
