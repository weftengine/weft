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
        public ulong Lo;
        public ulong Hi;
        public int Index;
        public Double3 Point;
        public Vector3 Normal;
        public float Speed;
        public string FirstSurface;
        public string SecondSurface;
    }

    // A pair of bodies whose start was delivered and whose end was not yet; its entities in the order they were reported in.
    private readonly record struct Touching(Entity First, Entity Second, bool Trigger);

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
        if (_disposed || !_byEntity.TryGetValue(entity.Id, out BodyRecord? record) || !record.Authored || record.Sensor)
        {
            return;
        }

        bool wanted = WantsEvents(entity);
        if (wanted != record.Events)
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
                Log.Warn("Physics", $"{lost} collision events did not fit the queue and were dropped (this is said once; PhysicsWorld.DroppedEvents counts them): raise PhysicsOptions.EventCapacity or give fewer bodies Events");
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

    // A body goes: the pairs it was in that were delivered end now, for the other body (and for this one when its entity lives on), so that what counts the bodies in a zone is right. A start that was queued but not
    // yet delivered is dropped at DispatchEvents, because its body is gone.
    private void EndContactsOf(Entity entity)
    {
        if (_touching.Count == 0)
        {
            return;
        }

        var ended = new List<(ulong, ulong)>();
        foreach (KeyValuePair<(ulong, ulong), Touching> pair in _touching)
        {
            if (pair.Value.First == entity || pair.Value.Second == entity)
            {
                ended.Add(pair.Key);
            }
        }

        ended.Sort(static (a, b) => a.Item1 != b.Item1 ? a.Item1.CompareTo(b.Item1) : a.Item2.CompareTo(b.Item2));
        foreach ((ulong, ulong) key in ended)
        {
            Touching touching = _touching[key];
            _ = _touching.Remove(key);
            _queue.Add(new QueuedEvent
            {
                Kind = touching.Trigger ? EventKind.TriggerExit : EventKind.CollisionExit,
                Forced = true,
                First = touching.First,
                Second = touching.Second,
                Lo = key.Item1,
                Hi = key.Item2,
            });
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
                        // An entity or body that went since is not told of a start.
                        if (_ecs.IsAlive(e.First) && _ecs.IsAlive(e.Second) && HasPresence(e.First) && HasPresence(e.Second)
                            && _touching.TryAdd((e.Lo, e.Hi), new Touching(e.First, e.Second, e.Kind == EventKind.TriggerEnter)))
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
                        // An end is told only for a start that was.
                        if (e.Forced || _touching.Remove((e.Lo, e.Hi)))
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
