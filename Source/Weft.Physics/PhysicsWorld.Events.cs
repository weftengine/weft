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

/// <summary>What a collision reports besides the two entities: where, how hard, and what the two surfaces are.</summary>
/// <param name="Point">The first contact point, in world space.</param>
/// <param name="Normal">The contact normal, pointing from the first entity toward the second.</param>
/// <param name="Speed">How fast the two bodies came together along the normal, in metres per second (negative when they were moving apart at the moment they touched: a body that is pushed along).</param>
/// <param name="FirstSurface">The surface name of the first body's material (<see cref="PhysicsMaterial.Surface"/>), or an empty string.</param>
/// <param name="SecondSurface">The surface name of the second body's material, or an empty string.</param>
public readonly record struct ContactInfo(Double3 Point, Vector3 Normal, float Speed, string FirstSurface, string SecondSurface);

public sealed unsafe partial class PhysicsWorld
{
    private enum EventKind : byte
    {
        CollisionEnter,
        CollisionExit,
        TriggerEnter,
        TriggerExit,
        Woke,
        Slept,
    }

    // One event between Jolt's queue and the signals. Lo and Hi (the two entities' ids, the smaller first) and Index (where Jolt reported it) are what the events of a step are put in order by.
    private struct QueuedEvent
    {
        public EventKind Kind;
        public bool Forced;
        public Entity First;
        public Entity Second;
        public (uint, uint) Bodies;
        public ulong Lo;
        public ulong Hi;
        public int Index;
        public Double3 Point;
        public Vector3 Normal;
        public float Speed;
        public string FirstSurface;
        public string SecondSurface;
    }

    // Two entities whose start was delivered and whose end was not yet, in the order they were reported in, and how many pairs of their bodies touch (_contacts has them): all parts of a ragdoll are one entity, which leaves
    // a zone with its last part.
    private readonly record struct Touching(Entity First, Entity Second, int Count);

    /// <summary>
    /// Says whether an entity wants to hear of its collisions: a game's behaviours answer yes for an entity that has one with a collision callback. The bodies that <see cref="Rigidbody"/> and <see cref="Collider"/>
    /// components make report their contacts only for such entities (a script's body has <see cref="BodyDesc.Events"/> for that); triggers are always reported. Null: no entity does.
    /// </summary>
    public Func<Entity, bool>? EventInterest { get; set; }

    internal bool WantsEvents(Entity entity) => EventInterest?.Invoke(entity) ?? false;

    /// <summary>
    /// Asks <see cref="EventInterest"/> again about an entity whose body a Rigidbody or Collider made, and turns the reporting of its contacts on or off to match (behaviours call it when they are added or removed).
    /// A body that a script made keeps what its <see cref="BodyDesc.Events"/> said.
    /// </summary>
    public void RefreshEvents(Entity entity)
    {
        if (_disposed)
        {
            return;
        }

        bool wanted = WantsEvents(entity);
        if (_byEntity.TryGetValue(entity.Id, out BodyRecord? record))
        {
            SetEvents(record, wanted);
        }

        foreach (BodyRecord part in _ragdolls.PartsOf(entity))
        {
            SetEvents(part, wanted);
        }
    }

    private void SetEvents(BodyRecord record, bool wanted)
    {
        if (record.Authored && !record.Sensor && wanted != record.Events)
        {
            record.Events = wanted;
            record.Settings.Events = wanted;
            JoltApi.BodySetEvents(_native, record.BodyId, wanted);
        }
    }

    // By body ids: how many steps one of the two has been awake since.
    private readonly Dictionary<(uint, uint), int> _dormant = [];

    // ---- Queue -----------------------------------------------------------------------------------------------------------------

    // Takes what Jolt queued during the step, puts it in an order that does not depend on its threads (by the two entities, the smaller id first, then as reported), and keeps it for DispatchEvents.
    private void DrainEvents()
    {
        uint lost = JoltApi.EventsDropped(_native);
        if (lost > 0)
        {
            _dropped += lost;
            if (!_warnedDropped)
            {
                _warnedDropped = true;
                Log.Warn("Physics", $"{lost} bodies woke or fell asleep in a step with too many events and were not reported (this is said once; PhysicsWorld.DroppedEvents counts them): raise PhysicsOptions.EventCapacity or give fewer bodies Events");
            }
        }

        _stepEvents.Clear();
        uint count;
        fixed (AjEvent* buffer = _eventBuffer)
        {
            do
            {
                count = JoltApi.EventsTake(_native, buffer, EventBatch);
                for (int i = 0; i < count; i++)
                {
                    Collect(in buffer[i]);
                }
            }
            while (count == EventBatch);
        }

        EndDormant();
        if (_stepEvents.Count > 1)
        {
            _stepEvents.Sort(static (a, b) =>
            {
                int order = a.Lo.CompareTo(b.Lo);
                if (order == 0)
                {
                    order = a.Hi.CompareTo(b.Hi);
                }

                return order != 0 ? order : a.Index.CompareTo(b.Index);
            });
        }

        for (int i = 0; i < _stepEvents.Count; i++)
        {
            QueuedEvent ev = _stepEvents[i];
            if (ev.Kind == EventKind.TriggerEnter)
            {
                _forceZones.OnTriggerEnter(ev.Bodies.Item1, ev.Bodies.Item2);
            }
            else if (ev.Kind == EventKind.TriggerExit)
            {
                _forceZones.OnTriggerExit(ev.Bodies.Item1, ev.Bodies.Item2);
            }
        }

        _queue.AddRange(_stepEvents);
        _stepEvents.Clear();
    }

    private void Collect(in AjEvent e)
    {
        switch ((AjEventKind)e.Kind)
        {
            case AjEventKind.ContactAdded:
                if (_byBodyId.TryGetValue(e.Body1, out BodyRecord? a) && _byBodyId.TryGetValue(e.Body2, out BodyRecord? b))
                {
                    _ = _dormant.Remove(PairOf(a, b));
                    bool swap = !a.Sensor && b.Sensor; // a sensor is named first
                    BodyRecord first = swap ? b : a;
                    BodyRecord second = swap ? a : b;
                    Add(a.Sensor || b.Sensor ? EventKind.TriggerEnter : EventKind.CollisionEnter, first, second, new Double3(e.Position.X, e.Position.Y, e.Position.Z), new Vector3(e.Normal.X, e.Normal.Y, e.Normal.Z) * (swap ? -1 : 1), e.Speed);
                }

                break;
            case AjEventKind.ContactRemoved:
                if (_byBodyId.TryGetValue(e.Body1, out BodyRecord? c) && _byBodyId.TryGetValue(e.Body2, out BodyRecord? d))
                {
                    // Jolt ends the contacts of a body that falls asleep, and starts them again when it wakes: neither is a change of who touches whom, so the end is not reported (the start that follows is, then, a pair that
                    // is known already and is not reported either) unless the start does not come, see EndDormant. A sensor never sleeps, and keeps what sleeps in it.
                    if (!c.Sensor && !d.Sensor && (IsAsleep(c) || IsAsleep(d)))
                    {
                        _dormant[PairOf(c, d)] = 0;
                        break;
                    }

                    bool swap = !c.Sensor && d.Sensor;
                    Add(c.Sensor || d.Sensor ? EventKind.TriggerExit : EventKind.CollisionExit, swap ? d : c, swap ? c : d, default, default, 0);
                }

                break;
            case AjEventKind.BodyActivated:
                if (_byBodyId.TryGetValue(e.Body1, out BodyRecord? woke))
                {
                    Add(EventKind.Woke, woke, woke, default, default, 0);
                }

                break;
            case AjEventKind.BodyDeactivated:
                if (_byBodyId.TryGetValue(e.Body1, out BodyRecord? slept))
                {
                    Add(EventKind.Slept, slept, slept, default, default, 0);
                }

                break;
        }
    }

    private static (uint, uint) PairOf(BodyRecord a, BodyRecord b) => a.BodyId < b.BodyId ? (a.BodyId, b.BodyId) : (b.BodyId, a.BodyId);

    // The pairs whose contact ended because a body fell asleep: when one of the two has been awake for two steps (Jolt finds the contacts of a body in the step it wakes in, or in the next) and the contact did not start again,
    // it is over: the body was moved away in its sleep, or what it lay on was.
    private void EndDormant()
    {
        if (_dormant.Count == 0)
        {
            return;
        }

        foreach (((uint, uint) pair, int awake) in _dormant) // a dictionary may be changed so (a value, or a removal) while it is walked
        {
            if (!_byBodyId.TryGetValue(pair.Item1, out BodyRecord? a) || !_byBodyId.TryGetValue(pair.Item2, out BodyRecord? b))
            {
                _ = _dormant.Remove(pair);
            }
            else if (JoltApi.BodyIsActive(_native, a.BodyId) || JoltApi.BodyIsActive(_native, b.BodyId))
            {
                if (awake == 0)
                {
                    _dormant[pair] = 1;
                    continue;
                }

                _ = _dormant.Remove(pair);
                Add(EventKind.CollisionExit, a, b, default, default, 0);
            }
        }
    }

    private bool IsAsleep(BodyRecord record) => record.Motion == MotionKind.Dynamic && !JoltApi.BodyIsActive(_native, record.BodyId);

    private void Add(EventKind kind, BodyRecord first, BodyRecord second, Double3 point, Vector3 normal, float speed)
    {
        bool single = kind is EventKind.Woke or EventKind.Slept;
        _stepEvents.Add(new QueuedEvent
        {
            Kind = kind,
            First = first.Entity,
            Second = second.Entity,
            Bodies = PairOf(first, second),
            Lo = single ? first.Entity.Id : Math.Min(first.Entity.Id, second.Entity.Id),
            Hi = single ? 0 : Math.Max(first.Entity.Id, second.Entity.Id),
            Index = _stepEvents.Count,
            Point = point,
            Normal = normal,
            Speed = speed,
            FirstSurface = first.Settings.Surface,
            SecondSurface = second.Settings.Surface,
        });
    }

    // Two bodies touch. True when they are the first ones of their entities that do: then the start is told.
    private bool BeginContact(in QueuedEvent e)
    {
        (ulong, ulong, bool) key = (e.Lo, e.Hi, e.Kind == EventKind.TriggerEnter);
        if (!_contacts.TryAdd(e.Bodies, key))
        {
            return false;
        }

        _ = (_byBodyId[e.Bodies.Item1].Contacts ??= []).Add(e.Bodies);
        _ = (_byBodyId[e.Bodies.Item2].Contacts ??= []).Add(e.Bodies);

        bool known = _touching.TryGetValue(key, out Touching touching);
        _touching[key] = known ? touching with { Count = touching.Count + 1 } : new Touching(e.First, e.Second, 1);
        return !known;
    }

    // Two bodies stopped touching. True when they were the last ones of their entities that did: then the end is told.
    private bool EndContact((uint, uint) bodies, out (ulong Lo, ulong Hi, bool Trigger) key, out Touching touching)
    {
        touching = default;
        if (!_contacts.Remove(bodies, out key))
        {
            return false; // an end is told only for a start that was
        }

        _ = _byBodyId[bodies.Item1].Contacts!.Remove(bodies);
        _ = _byBodyId[bodies.Item2].Contacts!.Remove(bodies);
        touching = _touching[key];
        if (touching.Count > 1)
        {
            _touching[key] = touching with { Count = touching.Count - 1 };
            return false;
        }

        return _touching.Remove(key);
    }

    // A body goes: the pairs it was in that were delivered end now, for the other body (and for this one when its entity lives on), so that what counts the bodies in a zone is right. A start that was queued but not
    // yet delivered is dropped at DispatchEvents, because its body is gone.
    private void EndContactsOf(BodyRecord record)
    {
        if (record.Contacts is not { Count: > 0 } contacts)
        {
            return;
        }

        List<((uint, uint) Bodies, (ulong, ulong, bool) Entities)> ended = [];
        foreach ((uint, uint) bodies in contacts)
        {
            ended.Add((bodies, _contacts[bodies]));
        }

        ended.Sort(static (a, b) => a.Entities.CompareTo(b.Entities) is not 0 and int order ? order : a.Bodies.CompareTo(b.Bodies));
        foreach (((uint, uint) bodies, _) in ended)
        {
            if (EndContact(bodies, out (ulong Lo, ulong Hi, bool Trigger) key, out Touching touching))
            {
                _queue.Add(new QueuedEvent
                {
                    Kind = key.Trigger ? EventKind.TriggerExit : EventKind.CollisionExit,
                    Forced = true,
                    First = touching.First,
                    Second = touching.Second,
                    Lo = key.Lo,
                    Hi = key.Hi,
                });
            }
        }
    }

    // ---- Dispatch --------------------------------------------------------------------------------------------------------------

    // Sends the queued events to the signals, on the caller's thread, after the step and the write-back. An event can make more (a callback that removes a body ends its contacts), which are sent in the same pass.
    private void DispatchEvents()
    {
        if (_queue.Count == 0)
        {
            return;
        }

        try
        {
            for (int i = 0; i < _queue.Count; i++)
            {
                if (_disposed)
                {
                    return;
                }

                QueuedEvent e = _queue[i];
                switch (e.Kind)
                {
                    case EventKind.CollisionEnter:
                    case EventKind.TriggerEnter:
                        // An entity or body that went since is not told of a start, and more bodies of two entities that touch already are only counted.
                        if (_ecs.IsAlive(e.First) && _ecs.IsAlive(e.Second) && _byBodyId.ContainsKey(e.Bodies.Item1) && _byBodyId.ContainsKey(e.Bodies.Item2)
                            && BeginContact(in e))
                        {
                            if (e.Kind == EventKind.TriggerEnter)
                            {
                                SensorEntered.Emit(e.First, e.Second);
                            }
                            else
                            {
                                Collided.Emit(e.First, e.Second, new ContactInfo(e.Point, e.Normal, e.Speed, e.FirstSurface, e.SecondSurface));
                                ContactBegan.Emit(e.First, e.Second, e.Point, e.Normal);
                            }
                        }

                        break;
                    case EventKind.CollisionExit:
                    case EventKind.TriggerExit:
                        if (e.Forced || EndContact(e.Bodies, out _, out _))
                        {
                            if (e.Kind == EventKind.TriggerExit)
                            {
                                SensorExited.Emit(e.First, e.Second);
                            }
                            else
                            {
                                ContactEnded.Emit(e.First, e.Second);
                            }
                        }

                        break;
                    case EventKind.Woke:
                        if (_ecs.IsAlive(e.First))
                        {
                            BodyWoke.Emit(e.First);
                        }

                        break;
                    case EventKind.Slept:
                        if (_ecs.IsAlive(e.First))
                        {
                            BodySlept.Emit(e.First);
                        }

                        break;
                }
            }
        }
        finally
        {
            _queue.Clear();
        }
    }
}
