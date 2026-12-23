# Replication on the wire

How `Weft.Network.Replication` keeps a client's world like the server's: the tick, what is kept per client, the byte layout of every message, and the client's clock. The game maker's side is
[Replication](../manual/network/replication.md); this page is for maintainers and for C\# games.

It lives in `Source/Weft.Network/Replication/` (namespace `Weft.Network.Replication`), in the library that has `NetSystem`, which therefore references `Weft.Ecs` (the world, the component registry); `Weft.Ecs` knows nothing of it.
`ReplicationSystem` (the Luau global `replication`) is made by `ScriptSession` next to `NetSystem`.

![A sequence diagram between a server and a client: hello and welcome, the component table and spawns on the reliable lane, a full snapshot, acknowledgements, a delta, a lost snapshot, a despawn and a close](../assets/diagrams/network-replication.svg){ width="760" }

*A join, from the hello to the first deltas. Reliable messages are on lane 0; snapshots go on lane 1 and acknowledgements on lane 2, both unreliable.*

## Where it runs

`ScriptSession.Progress` calls, in order: `Net.Update()`, then `Replication.Receive(dt)`, then the input, the world and the scripts, and at the end of the frame `Replication.Send()`.

- **Receive** takes in what arrived. On a client it parses the snapshots, applies spawns and despawns, and puts the world as it is at the moment being shown (below) into the ECS, so the scripts of the frame see it.
- **Send** runs on a server after the world has stepped: it runs as many fixed ticks as the real time since the last call allows (`tick_rate`, at most 4 a frame, so that a hitch does not make a burst), and each tick it captures the replicated
  entities and sends the snapshots. A frame with no tick sends nothing.

`ReplicationSystem.Update(dt)` does both, for tests and for scripts that drive a system by hand. `NetSystem` leaves the connections of a session to it (`INetConnectionHandler`, internal): `net`'s signals and `bytes_received` never
see them.

`--server` runs `RuntimeLoop.Server`: no window and no GPU, a real-time loop of about 60 frames a second (the step capped at a quarter second) that stops on `game.quit()`, on `--frames`, and on SIGINT and SIGTERM.

## The tick, tracks and baselines

The server has a tick counter (a fixed rate; `tick_rate`, default 30). At each tick:

1. **Scan.** The entities that have `Replicated` are listed. A new one is given a `NetId` (the observer of `Replicated` does it as soon as the component is set, so that `get` returns it right away); one that is gone, or lost the component, is a despawn.
2. **Capture.** Each entity has an **entity track**: for every component that goes over, a slot with the component's **encoded bytes**, and the tick at which they last changed. The scan compares the new bytes with the slot's and sets
   `ChangedTick` when they differ, so what did not change costs one comparison and nothing on the wire. A component that was removed keeps a slot marked absent with its `ChangedTick`. The parent's net id has its own changed tick.
3. **Per connection.** Each client has, for each entity it knows (`ConnEntity`): `AckedTick`, the tick of the newest state of the entity that the client **confirmed** (-1 for none); `LastSentTick`; and a priority.
   The record of an entity holds every slot whose `ChangedTick` is above `AckedTick`: that is the **delta against the acknowledged baseline**. It is a delta by component (a changed component goes over whole, all of its fields).
   Because it is against what the client confirmed, never against what was sent, a lost packet needs no resend logic: the next record simply still holds the change.
4. **Choose.** The entities whose latest change is above `AckedTick` are candidates, unless the same change is already on its way (`LastSentTick` is at or above the change, and less than about 1.5 round trips have passed). Each one's
   priority grows by `1 / (1 + distance / 10)` per tick (distance from the client's focus, the first entity it owns; 1 with no focus), and by 100 more while the client has nothing of it.
5. **Fill.** The candidates are taken in order of priority (then net id) while the client's **token bucket** has tokens: `bandwidth / tick_rate` bytes are added each tick, up to a tenth of a second of the rate plus one packet. A
   record is written, the packet is flushed at 1100 payload bytes, and each packet's size is taken from the bucket. A sent entity's priority returns to 0; one that did not fit keeps what it built up and goes first next tick. A tick with nothing to say
   still sends an empty snapshot, which tells the client the tick, so that its clock keeps going.

The packets sent to a client are numbered (`seq`). The server remembers, for 128 packets, which entities of each and at which tick. When the client acknowledges a packet, each of its entities gets `AckedTick = max(AckedTick, tick of that packet's capture)`.

**Reliable messages gate snapshots.** A spawn, or a component table that names a component, is a reliable control message, numbered per connection. The client says in each ack how many control messages it has processed, and the server writes no
snapshot record about an entity before its spawn was processed, and none that holds a component before the table that names it was. So the unreliable lane never refers to what the client cannot yet understand; the cost is up to a round trip
before a new entity's first state.

### Relevance

`Replicated.Relevance` and `Owner` are applied when a client's entities are synchronised (once a tick): an entity not within `Relevance` metres of the client's focus is despawned for that client (a despawn message, as if it had gone) and spawned again
when it comes back, with a 10 percent hysteresis. A parent that is not known to the client is spawned first.

## Messages

All numbers are little-endian. A **varint** is LEB128 (7 bits at a time, low first, the top bit says more follows). A **string** is a varint byte count and then UTF-8 (each has a limit: versions 64 bytes, a name 256, a prefab path 1024, a component name 128). The first byte of every message is its type.

| Lane | Direction | Type | Reliable |
| --- | --- | --- | --- |
| 0 | client to server | 1 Hello | yes |
| 0 | server to client | 2 Welcome, 3 Components, 4 Spawn, 5 Despawn | yes |
| 1 | server to client | 16 Snapshot | no |
| 2 | client to server | 32 Ack | no |

A message that is too short, has a value out of range (a string longer than its limit, an ack of control messages that were never sent) or a component whose bytes are not the component's is dropped and counted (`RejectedPackets` of the
peer, and a warning in the log for the first, the hundredth and the ten thousandth) and never applied: a snapshot is read whole, and only then applied. A message of a type that does not belong to its lane, or that comes at the wrong time (a second hello), is ignored.

### Hello (1)

| Bytes | Field |
| --- | --- |
| 1 | type = 1 |
| 4 | magic, `0x50455257` ("WREP") |
| 2 | protocol version (`Protocol.Version`, now 1) |
| string | the engine's version text |
| string | the game's version (the manifest's; empty for a script) |

The server answers a different protocol with `Refused: the server speaks replication protocol 1 (Weft …), you 2 (Weft …).` and a different game version with `Refused: the server runs game version "a", you have "b".`, by closing the
connection with that text (at most 120 characters), which the client gets as the reason of `left`. What comes before the hello, other than the hello, is ignored.

### Welcome (2)

| Bytes | Field |
| --- | --- |
| 1 | type = 2 |
| 2 | protocol version |
| 2 | the client's number (1, 2, 3 … in the order of joining) |
| 2 | tick rate |
| 4 | the server's tick now |

### Components (3)

The names of the components that will appear on the wire, announced before the first spawn that needs them. Wire ids are numbers from 1 in the order of announcement, per connection, and never change.

| Bytes | Field |
| --- | --- |
| 1 | type = 3 |
| varint | the first wire id of this message |
| varint | count |
| count x | name (string), layout hash (4 bytes) |

The **layout hash** is FNV-1a over the component's name and, for each field, its name and kind. A client that has no component of that name, or has one with another hash, skips every record of that wire id.
(The order of fields is the order of the registry, so the same game has the same layout everywhere.)

### Spawn (4) and Despawn (5)

| Bytes | Field |
| --- | --- |
| 1 | type = 4 |
| varint | the net id |
| varint | the net id of the parent (0 for none, or a parent that is not replicated) |
| 1 | flags: bit 0, a prefab follows |
| string | the entity's name |
| string | (with the flag) the prefab's path |

A client makes the entity (from the prefab, so that its children exist, with `world.Instantiate`), or **adopts** one it has: an entity that already has `Replicated`, or is a member of a prefab instance, with the same name under the same parent. It sets
the entity's `Replicated.NetId` and emits `spawned`. Despawn is the type byte and the net id: the client emits `despawned` and destroys the entity (and, from the hierarchy, its children).

### Snapshot (16)

| Bytes | Field |
| --- | --- |
| 1 | type = 16 |
| 4 | `seq`, the packet's number on this connection |
| 4 | the server's tick |
| varint | the number of entity records |
| records | |

An **entity record**:

| Bytes | Field |
| --- | --- |
| varint | net id |
| 1 | flags: bit 0, the parent follows |
| varint | (with the flag) the parent's net id, 0 for none |
| varint | n, the number of components that changed |
| n x | wire id (varint), length (varint), the component's bytes |
| varint | m, the number of components that were removed |
| m x | wire id (varint) |

The component's bytes are its fields in order, with no names or padding (a tag has none):

| Kind | Bytes |
| --- | --- |
| `bool`, `i8`, `u8` | 1 |
| `i16`, `u16` | 2 |
| `i32`, `u32`, `f32` | 4 |
| `i64`, `u64`, `f64` | 8 |
| `Vector3` | 3 x f32 |
| `Double3` | 3 x f64 (a double-precision world stays so) |
| `Quaternion` | 7: a mode byte (the index 0 to 3 of the largest component) and the other three as `i16`, over -0.7071 to 0.7071, the largest one rebuilt from them and positive by the choice of sign; mode 4 is for what is not a unit quaternion (zeroed), followed by 4 x f32 |
| `Entity` | varint, the net id (0 for none, and for an entity that is not replicated) |
| asset handle | 1 byte: 0 none, 1 and then the UID as u64, 2 and then the path as a string (an asset without a UID) |

A rotation is off by under 5e-5 per component. A scale goes as three floats (a half float would have saved 6 bytes an entity; it is not done). The `Replicated` component goes too (its `NetId` is what the server says).

A **packet** holds records up to 1100 bytes of payload (more only for one record), so that the network splits and loses nothing it does not have to; an `Entity` field that names an entity the client has not been told about arrives as null.

### Ack (32)

| Bytes | Field |
| --- | --- |
| 1 | type = 32 |
| 4 | the newest `seq` received |
| 4 | bit i set: `seq - i - 1` was received (32 packets back) |
| 4 | how many reliable messages (of lane 0) the client has processed |

The client sends one in each frame in which a snapshot or a control message arrived, on lane 2, unreliable: a lost ack is covered by the next, which names the same packets again in its bits.

## The client's clock and interpolation

The client estimates the server's time: each snapshot says its tick, `tick / tick_rate` is the server time of what it holds, and the **offset** (server time minus the client's clock) snaps up to the largest seen (a packet is never early)
and drifts down at 2 percent a second, which follows a clock that runs slower and ignores packets that were late. The time shown is `clock + offset - interpolation_delay`.

- **Transform** goes to an `InterpolationBuffer` per entity, of the (server time, position, rotation, scale) of the snapshots. At the time shown, it finds the two samples around it and blends: a lerp for position and scale, a slerp for
  the rotation. If the time shown is after the newest sample (nothing newer arrived) it carries on with the velocity of the last two samples for up to 250 ms and then holds. Samples are kept in order of server time (a late
  snapshot is put in its place, a repeated time is dropped, and the oldest of 32 goes).
- **Other components** go in a queue ordered by server time and are applied when the time shown reaches the tick they belong to (the first data of an entity, at once). So what belongs to the same tick appears together. An entity with `NoInterpolation` has
  its `Transform` treated this way too: it is applied at its tick, not blended.
- A client writes `Transform` only when it differs from what it has, so that nothing is marked changed for nothing.

## The registry's `Local` flag

`[Component(Local = true)]` (`ComponentInfo.IsLocal`) says a component is never sent: it is derived on each side, or belongs to the program that has it (a camera, the audio listener), or is made by a system that runs only on the server (physics, navigation).
The generator carries it into the registry. The list is in [Replication](../manual/network/replication.md#what-does-not-replicate). Behaviour components (`IsBehaviour`) are not replicated in this version either.

## Process-wide network conditions

`NetSystem.Simulate(lagMs, loss)` (`net:simulate`) sets GameNetworkingSockets' fake send lag and loss, which the library has only for the whole process (the shim's `an_simulate`). The tests that use it run one at a time
(`Tests/Weft.Network.Tests` is one collection) and reset it afterwards.

## Tests

`Tests/Weft.Network.Tests/Replication`: `WireTests` (a round trip of every `FieldKind`, the rotation's error, varints, truncated and corrupt input), `InterpolationTests`, `ReplicationTests` (two and three sessions in one process over the
loopback interface: spawn, change, remove, despawn, hierarchy, late joiners, refusals), `SceneReplicationTests` (prefabs and adopted scene entities) and `NetworkConditionsTests` (20 percent loss with 100 ms of lag converging, bandwidth with nearer
entities first, relevance, smooth interpolation that lags by the delay, the tick rate against the frame rate). `Tests/Luau/replication.test.luau` runs it from scripts.
