# Replication on the wire

How `Weft.Network.Replication` keeps a client's world like the server's: the tick, what is kept per client, the byte layout of every message, and the client's clock. The game maker's side is
[Replication](../manual/network/replication.md); this page is for maintainers and for C\# games.

It lives in `Source/Weft.Network/Replication/` (namespace `Weft.Network.Replication`), in the library that has `NetSystem`, which therefore references `Weft.Ecs` (the world, the component registry); `Weft.Ecs` knows nothing of it.
`ReplicationSystem` (the Luau global `replication`) is made by `ScriptSession` next to `NetSystem`.

![A sequence diagram between a server and a client: hello and welcome, the component table and spawns on the reliable lane, a full snapshot, acknowledgements, a delta, a lost snapshot, a despawn and a close](../assets/diagrams/network-replication.svg){ width="760" }

*A join, from the hello to the first deltas. Reliable messages are on lane 0; snapshots go on lane 1 and acknowledgements on lane 2, both unreliable. Lanes 3 (unreliable remote calls) and 4 (a client's owner state and focus) are not in the picture.*

## Where it runs

`ScriptSession.Progress` calls, in order: `Net.Update()`, then `Replication.Receive(dt)`, then the input, `Replication.Simulate()`, the world and the scripts, and at the end of the frame `Replication.Send()`.

- **Receive** takes in what arrived. On a client it parses the snapshots, applies spawns and despawns, and puts the world as it is at the moment being shown (below) into the ECS, so the scripts of the frame see it.
- **Simulate** runs the client's predicted ticks (see [Prediction](#prediction)); `Send` calls it if nothing did this frame.
- **Send** runs on both sides after the world has stepped. On a client it sends the changes of what it owns (below). On a server it runs as many fixed ticks as the real time since the last call allows (`tick_rate`, at most 4 a frame, so that a hitch does not make a burst), and each tick it captures the replicated
  entities and sends the queued remote calls and the snapshots. A frame with no tick sends nothing.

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
   Because it is against what the client confirmed, never against what was sent, a lost packet needs no resend logic: the next record simply still holds the change. With nothing confirmed yet
   (-1) the record is the whole entity, and it also lists every component the entity no longer has: the client may hold one from a record it has not confirmed yet, and once this record is
   confirmed nothing would remove it.
4. **Choose.** The entities whose latest change is above `AckedTick` are candidates, unless the same change is already on its way (`LastSentTick` is at or above the change, and less than about 1.5 round trips have passed). Each one's
   priority grows by `1 / (1 + distance / 10)` per tick (distance from the client's focus, the first entity it owns or else the point it reported; 1 with no focus), and by 100 more while the client has nothing of it.
5. **Fill.** The candidates are taken in order of priority (then net id) while the client's **token bucket** has tokens: `bandwidth / tick_rate` bytes are added each tick, up to a tenth of a second of the rate plus one packet. A
   record is written, the packet is flushed at 1100 payload bytes, and each packet's size is taken from the bucket. A sent entity's priority returns to 0; one that did not fit keeps what it built up and goes first next tick. A tick with nothing to say
   still sends an empty snapshot, which tells the client the tick, so that its clock keeps going.

The packets sent to a client are numbered (`seq`). The server remembers, for 128 packets, which entities of each and at which tick. When the client acknowledges a packet, each of its entities gets `AckedTick = max(AckedTick, tick of that packet's capture)`.

**Reliable messages gate snapshots.** A spawn, or a component table that names a component, is a reliable control message, numbered per connection. The client says in each ack how many control messages it has processed, and the server writes no
snapshot record about an entity before its spawn was processed, and none that holds a component before the table that names it was. So the unreliable lane never refers to what the client cannot yet understand; the cost is up to a round trip
before a new entity's first state.

### Relevance

`Replicated.Relevance` and `Owner` are applied when a client's entities are synchronised (once a tick): an entity not within `Relevance` metres of the client's focus is despawned for that client (a despawn message, as if it had gone) and spawned again
when it comes back, with a 10 percent hysteresis. A parent that is not known to the client is spawned first. The focus is the position of the first entity the connection owns, else the point of its last Focus message.

## Remote calls

Handlers are kept by name on each side (`ReplicationSystem.On` in C\#, `replication:on` in scripts), each with whether clients may call it. The server checks that before it reads the arguments.

A client's call is sent at once. A server's call is **queued** and leaves in the next tick, after that tick's spawns for the connection, on the same reliable lane: that is what makes a call that names an entity of the same frame arrive after its spawn.
Unreliable calls take lane 3 and have no order with anything. A call reaches the clients that had joined when it was made.

Scripts' variable arguments do not fit the registry, so `call_server` and the others are native methods of the class that `Weft.Scripting` declares (`ScriptNatives`); they read the stack into `Value`s and hand them to the object
(`IVariadicCalls`). The limits (8 tables deep, 64 KB of arguments) are checked where the call is made and again where it arrives.

## Ownership

`Replicated.Owner` is set by the server. The components an owner may change are `ReplicationSystem.OwnerComponents` (default `Transform`), flagged to the clients in the component table.

- **On the owner**, a snapshot's copy of an owner component is not applied after the entity's first data, and its `Transform` is not interpolated. Once a server tick it encodes its owner components and sends those that differ from what
  the server has confirmed (and not sent in the last 1.5 round trips) in an Owner state packet. The server acknowledges packets the way a client acknowledges snapshots, so a loss is repaired by the next packet.
- **On the server**, a packet older than one already applied is only acknowledged. A change is taken only when the connection owns the entity now and the component is an owner component; then `OwnerChange`
  (`on_owner_change`) may refuse it. A refused change is answered by a reliable **Correction** with the server's value, which the owner applies and takes as confirmed. A taken change is written into the world, and goes to the others with the
  ordinary snapshots; the owner's own records leave owner components out.
- An entity that is stepped (see [Prediction](#prediction)) takes no part in this: its owner sends no state for it, and the server ignores any.
- When the owner changes, the owner components are marked changed again, so that the former owner gets the server's values. When a connection ends, its entities get `Owner` 0, or are destroyed if `DespawnWithOwner`.

**Behaviour properties.** A behaviour's component goes only with the fields whose `InspectorMeta.Replicated` is set (`ComponentCodec.WireFields`); the layout hash covers those fields, and a client writes them over its own component,
which it must already have on the entity.

## Prediction

`INetSimulation` (`Simulates(entity)`, `Simulate(entity, input, dt)`) is what steps an entity; `ReplicationSystem.Simulation` takes one. `ScriptSession.ConnectPrediction` gives it the behaviours' `on_net_tick` and, on a client, makes the
dynamic `Rigidbody` of a replicated entity kinematic. `InputProvider` (`replication:on_input`) returns the input of one tick. An input is a record of at most `MaxInputBytes` (256) bytes, encoded like the arguments of a call; numbers must
be finite and strings at most `MaxInputStringBytes` (32) bytes, and one that is not valid counts as empty.

**On the client**, `Simulate` counts fixed ticks from the real time (at most 4 a frame) while it owns a stepped entity. Each tick takes an input, keeps it (the last 128), steps the owned entities with it and sends an Input packet with
the newest 6 inputs, so that a loss of up to 5 packets in a row changes nothing.

**On the server**, at each tick and before the scan, each connection's next input is applied to the entities it owns. When the newest input received is more than 2 ahead of the applied one, two are applied in that tick; a connection earns one
step of credit per tick (at most 6 kept), so a client cannot run faster than the server. A tick whose input never came, with newer ones there, repeats the last input; with nothing newer the entity waits. A jump of more than 30 ticks
starts again from there. Entities with `Owner` 0 are stepped once a tick with the server's own input.

**The state.** A snapshot record of a stepped entity that goes to its owner has flag bit 1: the last input tick applied, and **all** of its components (not a delta, and with the owner components). It is written every tick, ahead of
everything else and even with an empty token bucket.

**Replay.** The client keeps the newest such state of each predicted entity. After a frame's snapshots it writes the state into the world and steps the inputs after the record's tick again (`replication.is_replaying` is true). This is done
for every new state, not only for a wrong one. Predicted entities are left out of interpolation.

**What is shown.** The `Transform` of a stepped entity is the simulated one only during a step. Between steps it holds a blend of the last two steps (one tick late, on the server too; `SmoothSteps` is false for a dedicated server). When a replay ends
somewhere else than before, the difference is kept as an offset on what is shown, which decays as `exp(-12 dt)`; one of more than 2 m, or with a turn of more than 60 degrees, is dropped at once. A `Transform` that something else wrote
between steps (a teleport by a script) becomes the simulated one.

## Messages

All numbers are little-endian. A **varint** is LEB128 (7 bits at a time, low first, the top bit says more follows). A **string** is a varint byte count and then UTF-8 (each has a limit: versions 64 bytes, a name 256, a prefab path 1024, a component name 128). The first byte of every message is its type.

| Lane | Direction | Type | Reliable |
| --- | --- | --- | --- |
| 0 | client to server | 1 Hello, 6 Call, 8 Goodbye | yes |
| 0 | server to client | 2 Welcome, 3 Components, 4 Spawn, 5 Despawn, 6 Call, 7 Correction, 8 Goodbye | yes |
| 1 | server to client | 16 Snapshot, 17 Owner ack | no |
| 2 | client to server | 32 Ack | no |
| 3 | both | 6 Call | no |
| 4 | client to server | 33 Owner state, 34 Focus, 35 Input | no |

A message that is too short, has a value out of range (a string longer than its limit, an ack of control messages that were never sent) or a component whose bytes are not the component's is dropped and counted (`RejectedPackets` of the
peer, and a warning in the log for the first, the hundredth and the ten thousandth) and never applied: a snapshot is read whole, and only then applied. A message of a type that does not belong to its lane, or that comes at the wrong time (a second hello), is ignored.

### Hello (1)

| Bytes | Field |
| --- | --- |
| 1 | type = 1 |
| 4 | magic, `0x50455257` ("WREP") |
| 2 | protocol version (`Protocol.Version`, now 4) |
| string | the engine's version text |
| string | the game's version (the manifest's; empty for a script) |

The server answers a different protocol with `Refused: the server speaks replication protocol 4 (Weft …), you 3 (Weft …).` and a different game version with `Refused: the server runs game version "a", you have "b".`, with a
[goodbye](#goodbye-8) of that text (at most 120 characters), which the client gets as the reason of `left`. What comes before the hello, other than the hello and a goodbye, is ignored. A connection that has not said hello
after ten seconds of real time (not the game's: a slow or fast frame does not change it) is sent the goodbye `No hello was sent.`

### Welcome (2)

| Bytes | Field |
| --- | --- |
| 1 | type = 2 |
| 2 | protocol version |
| 2 | the client's number (1, 2, 3 … in the order of joining) |
| 2 | tick rate |
| 4 | the server's tick now |

### Goodbye (8)

| Bytes | Field |
| --- | --- |
| 1 | type = 8 |
| string | the reason (at most 512 bytes) |

Whoever ends the session sends it before closing the connection: the server when it leaves or refuses a client, a client when it leaves. The other side closes its end and emits `left` with the reason at once. The
library's own close is a single packet: when that one is lost, a side that sends nothing would hear of the close only with its next keep-alive, ten seconds or more later. The goodbye is on the reliable lane, so it is
sent again until it arrives, and the connection is closed with linger so that it gets out. A server that left keeps its port open for three real seconds, because the library ends the connections of a listen socket
without a word when the socket closes. The goodbye keeps its layout in later versions, so that a refusal reaches a client of another protocol.

### Components (3)

The names of the components that will appear on the wire, announced before the first spawn that needs them. Wire ids are numbers from 1 in the order of announcement, per connection, and never change.

| Bytes | Field |
| --- | --- |
| 1 | type = 3 |
| varint | the first wire id of this message |
| varint | count |
| count x | name (string), layout hash (4 bytes), flags (1 byte: bit 0, an owner may change it) |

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
| 1 | flags: bit 0, the parent follows; bit 1, a predicted entity's state (see [Prediction](#prediction)) |
| varint | (with bit 0) the parent's net id, 0 for none |
| varint | (with bit 1) the last input tick applied |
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

Calls, corrections and the owner's messages are not counted in the "reliable messages processed" of the Ack: only the component table, spawns and despawns are.

### Call (6)

| Bytes | Field |
| --- | --- |
| 1 | type = 6 |
| string | the name (at most 128 bytes) |
| varint | the number of arguments |
| values | |

A **value** is a tag byte and its data:

| Tag | Value | Data |
| --- | --- | --- |
| 0, 1, 2 | nil, false, true | none |
| 3 | number | f64 |
| 4 | string | string |
| 5 | vector | 3 x f32 |
| 6 | `Quat` | 4 x f32 |
| 7 | entity | varint net id; read as nil when there is no such entity |
| 8 | buffer | varint length, bytes |
| 9 | list | varint count, values |
| 10 | record | varint count, then name (string) and value each |
| 11 | integer (C\# only) | varint, zigzag |

### Correction (7)

| Bytes | Field |
| --- | --- |
| 1 | type = 7 |
| varint | net id |
| varint | wire id |
| varint | length |
| | the component's bytes, as in a snapshot |

### Owner state (33), Owner ack (17) and Focus (34)

| Bytes | Field |
| --- | --- |
| 1 | type = 33 |
| 4 | the packet's number |
| varint | the number of entities |
| each | net id (varint), n (varint), then n x wire id (varint), length (varint), the component's bytes |

The owner ack is the type byte, the newest owner packet number received (4 bytes) and the 32 bits of the ones before it, as in an Ack. Focus is the type byte and three f64.

### Input (35)

| Bytes | Field |
| --- | --- |
| 1 | type = 35 |
| 4 | the tick of the newest input |
| 1 | count, 1 to 16 |
| count x | length (varint), the input record (values as in a call), oldest first |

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
The generator carries it into the registry. The list is in [Replication](../manual/network/replication.md#what-does-not-replicate). A behaviour component (`IsBehaviour`) is sent only for its replicated properties.

## Process-wide network conditions

`NetSystem.Simulate(lagMs, loss)` (`net:simulate`) sets GameNetworkingSockets' fake send lag and loss, which the library has only for the whole process (the shim's `an_simulate`). The tests that use it run one at a time
(`Tests/Weft.Network.Tests` is one collection) and reset it afterwards.

## Tests

`Tests/Weft.Network.Tests/Replication`: `WireTests` (a round trip of every `FieldKind`, the rotation's error, varints, truncated and corrupt input), `InterpolationTests`, `ReplicationTests` (two and three sessions in one process over the
loopback interface: spawn, change, remove, despawn, hierarchy, late joiners, refusals), `SceneReplicationTests` (prefabs and adopted scene entities) and `NetworkConditionsTests` (20 percent loss with 100 ms of lag converging, bandwidth with nearer
entities first, relevance, smooth interpolation that lags by the delay, the tick rate against the frame rate). `PredictionTests` covers prediction under lag and loss, corrections, smoothing and the inputs. `RemoteCallTests` and `OwnershipTests` cover calls, ownership and behaviour properties, `Tests/Weft.Host.Tests/ReplicationSessionTests` the same from scripts with a real behaviour, and
`Tests/Luau/replication.test.luau` runs it from scripts.
