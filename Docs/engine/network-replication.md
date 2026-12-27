# Replication on the wire

`Weft.Network.Replication` (`Source/Weft.Network/Replication/`) synchronizes ECS worlds between a server and clients over `NetSystem` (`Weft.Ecs` has no reverse dependency). `ScriptSession` creates `ReplicationSystem` (Luau `replication`) alongside `NetSystem`; see [Replication](../manual/network/replication.md) for the game-maker guide.

![A sequence diagram between a server and a client: hello and welcome, the component table and spawns on the reliable lane, a full snapshot, acknowledgements, a delta, a lost snapshot, a despawn and a close](../assets/diagrams/network-replication.svg){ width="760" }

*Join through first deltas: lane 0 (reliable control), lane 1 (unreliable snapshots), lane 2 (unreliable acks); lanes 3 (unreliable calls) and 4 (owner state, focus, input) omitted.*

## Frame lifecycle

`ScriptSession.Progress` drives replication each frame; `NetSystem` delegates session connections via internal `INetConnectionHandler` so `net` signals never observe them.

| Stage | Side | Work |
|---|---|---|
| `Net.Update()` | Both | Polls `GameNetworkingSockets`. |
| `Replication.Receive(dt)` | Both | Client parses snapshots, applies spawns/despawns, advances interpolation/tick queues into ECS. |
| Input | Both | Captures frame input. |
| `Replication.Simulate()` | Client | Runs fixed predicted ticks for owned simulated entities (`Send` invokes it if skipped). |
| World & scripts | Both | Steps ECS, physics, navigation, and behaviours. |
| `Replication.Send()` | Both | Client sends owner deltas; server steps up to 4 fixed ticks (`tick_rate`), captures tracks, sends queued calls and snapshots. |

`ReplicationSystem.Update(dt)` combines receive and send for tests/manual loops. `--server` runs headless `RuntimeLoop.Server` (~60 Hz, dt capped at 0.25 s; stops on `game.quit()`, `--frames`, `SIGINT`, `SIGTERM`).

## Server tick, tracks and baselines

Each server tick (`tick_rate`, default 30 Hz) runs five steps:

1. **Scan:** Lists `Replicated` entities. New entities get a `NetId` via observer; destroyed or un-replicated ones queue despawns.
2. **Capture:** Each entity track stores encoded component bytes and `ChangedTick` (plus parent net ID). Unchanged components cost one compare; removals stay marked absent with `ChangedTick`.
3. **Relevance & baseline delta:** Entities beyond `Replicated.Relevance` from client focus (first owned entity, else last `Focus`) despawn (children first) and respawn (parents first) with 10% hysteresis. An entity is in reach only when every tracked ancestor is; owned entities and their ancestors always are. The client keeps a scene copy of an adopted entity that despawns, lets go of tracked children the server did not despawn before their parent, and refills entity fields when the entity they name (re)spawns. Per-client `ConnEntity` tracks `AckedTick` (`-1` initially) and `LastSentTick`. Records emit every whole component with `ChangedTick > AckedTick` (`-1` sends full state + removals), avoiding resend logic.
4. **Priority:** Dirty candidates (not in flight within ~1.5 RTT) gain `1 / (1 + distance / 10)` per tick (`+100` while unacked).
5. **Fill & acks:** Serializes by priority then net ID within the token bucket (`bandwidth / tick_rate` per tick, cap 0.1 s + 1 packet, and never more than 48 KB waiting in the transport, so that confirmations arrive while the server still knows what a packet held), flushing at 1100 B. Idle ticks send empty snapshots to drive the client clock. Tracks 128 `seq` records; acks advance `AckedTick = max(AckedTick, packetTick)`.

**A full transport:** GameNetworkingSockets refuses a message when 512 KB wait on the connection. A control message that is refused is not counted, and the tick's spawns and despawns go on from there at the next one; reliable calls and corrections wait in `ServerConn.Waiting` (at most 4 MB), behind the spawns.

**Reliable gating:** Lane 0 control messages (Components, Spawn, Despawn) are numbered per connection and acknowledged in `Ack`. Snapshots never reference an entity or wire ID before its defining control message is acked (<=1 RTT spawn latency).

## Remote calls, ownership and prediction

- **Remote calls:** Registered via `ReplicationSystem.On` / `replication:on` with a client-callable flag checked pre-decode. Client calls send immediately; server reliable calls queue until the next tick after spawns on lane 0 (preserving entity ordering), while unreliable calls use lane 3 unordered. Luau variadic calls route through `ScriptNatives` -> `IVariadicCalls` (max 8 nested tables, 64 KB payload enforced on both sides).
- **Ownership:** `OwnerComponents` (default `Transform`) are flagged in the component table. Owners skip snapshot updates/interpolation for owned components after initial state and send dirty `Owner state` packets once per server tick (repaired via `Owner ack`). The server validates ownership and `OwnerChange` (`on_owner_change`), replying with reliable `Correction` on refusal or replicating accepted writes to other clients. Ownership transfer dirties owner components; disconnect sets `Owner = 0` (or destroys if `DespawnWithOwner`). Behaviours replicate only `InspectorMeta.Replicated` fields (`ComponentCodec.WireFields`).
- **Prediction (`INetSimulation`):** Claimed entities (`ScriptSession.ConnectPrediction` wires `on_net_tick` and switches client dynamic `Rigidbody` to kinematic) opt out of owner-state packets. `InputProvider` (`replication:on_input`) encodes <=`MaxInputBytes` (256 B; finite numbers, strings <=32 B). Clients step <=4 fixed ticks/frame, buffer 128 inputs, and send the newest 6 per `Input` packet. Servers apply 1 input/tick (2 if >2 behind, credit 1/tick cap 6; repeat last across gaps; reset on >30-tick jump; server input for `Owner == 0`). Predicted owner snapshots set flag bit 1, send full state + last input tick, and bypass the token bucket. Clients apply the newest state and replay buffered inputs (`is_replaying == true`). Visual `Transform` blends the last two steps (`SmoothSteps = false` on dedicated servers); replay offsets decay as `exp(-12 dt)` (snapping >2 m or >60°).

## Messages

Little-endian; **varint** is unsigned LEB128; **string** is varint length + UTF-8 (caps: version 64 B, name 256 B, prefab 1024 B, component/call name 128 B; the server cuts a longer entity name, spawns a bare entity for a longer prefab and skips a component with a longer name, each with one warning). Byte 0 is message type.

| Lane | Direction | Message types | Reliable |
|---|---|---|---|
| 0 | C -> S | 1 Hello, 6 Call, 8 Goodbye | Yes |
| 0 | S -> C | 2 Welcome, 3 Components, 4 Spawn, 5 Despawn, 6 Call, 7 Correction, 8 Goodbye | Yes |
| 1 | S -> C | 16 Snapshot, 17 Owner ack | No |
| 2 | C -> S | 32 Ack | No |
| 3 | Both | 6 Call | No |
| 4 | C -> S | 33 Owner state, 34 Focus, 35 Input | No |

A malformed or truncated message from a client ends its connection (the transport authenticates packets, so the network did not damage it); one from the server is dropped whole before application (`RejectedPackets`; logged at 1, 100, 10000). Known messages on a wrong lane or out of phase are ignored. The server reads at most two packets of owner state per tick from a client (60 at once), each component of an entity at most once in a packet; what it skips is not confirmed, so the client sends it again.

### Wire layouts

| Msg (ID) | Payload after type byte | Notes |
|---|---|---|
| **Hello (1)** | `u32` `"WREP"` (`0x50455257`), `u16` proto (`4`), `str` engine ver, `str` game ver | 10 s real-time timeout or version mismatch -> Goodbye refusal (<=120 chars). |
| **Welcome (2)** | `u16` proto, `u16` clientId (`1..65535`, then the free ones again), `u16` tickRate, `u32` serverTick | Begins session. |
| **Goodbye (8)** | `str` reason (<=512 B) | Reliable + linger close; server keeps listen socket open 3 s on exit. Layout frozen. |
| **Components (3)** | `varint` firstId (`1..`), `varint` n, `n * (str name, u32 fnv1aHash, u8 flags)` | `flags` bit 0 = owner-writable. Unknown/hash-mismatched IDs skipped. |
| **Spawn (4)** | `varint` netId, `varint` parentId, `u8` flags (`bit 0` prefab), `str` name, `[str prefab]` | Instantiates prefab or adopts existing entity; emits `spawned`. |
| **Despawn (5)** | `varint` netId | Emits `despawned`; destroys entity + children. |
| **Snapshot (16)** | `u32` seq, `u32` tick, `varint` count, `records...` | <=1100 B payload target (exceeded only for one large record). |
| **Ack (32)** | `u32` newestSeq, `u32` ackBits (`seq-1..seq-32`), `u32` controlCount | Control count tracks Components/Spawn/Despawn only. |
| **Call (6)** | `str` name, `varint` argCount, `values...` | Lane 0 (reliable) or lane 3 (unreliable). |
| **Correction (7)** | `varint` netId, `varint` wireId, `varint` len, `bytes` | Authoritative override on owner refusal. |
| **Owner state (33)** | `u32` seq, `varint` count, `count * (varint netId, varint n, n * (varint wireId, varint len, bytes))` | Client owner deltas. |
| **Owner ack (17)** | `u32` newestSeq, `u32` ackBits | Same bitmask as `Ack`. |
| **Focus (34)** | `3 * f64` position | Relevance fallback when client owns no entities. |
| **Input (35)** | `u32` newestTick, `u8` count (`1..16`), `count * (varint len, record)` | Oldest first; Call value encoding. |

**Snapshot record:** `varint netId`, `u8 flags` (`bit 0` parent, `bit 1` predicted full state), `[varint parentId]`, `[varint lastInputTick]`, `varint changedN`, `changedN * (varint wireId, varint len, bytes)`, `varint removedM`, `removedM * varint wireId`.

### Field and value encoding

Component fields pack sequentially with no names/padding (tags: 0 B):

| `FieldKind` | Bytes |
|---|---|
| `bool`/`i8`/`u8` · `i16`/`u16` · `i32`/`u32`/`f32` · `i64`/`u64`/`f64` | 1 · 2 · 4 · 8 |
| `Vector3` / `Double3` | `3 * f32` / `3 * f64` |
| `Quaternion` | 7 B: mode (`0..3` max component) + `3 * i16` in `[-0.7071, 0.7071]` (<5e-5 err); mode `4` + `4 * f32` non-unit |
| `Entity` | `varint` netId (`0` = none/unreplicated; unknown arrives null) |
| Asset handle | `u8` tag: `0` none, `1` + `u64` UID, `2` + `str` path |

Call/input **Value** tags: `0` nil, `1` false, `2` true, `3` `f64`, `4` `str`, `5` `3*f32`, `6` `4*f32` `Quat`, `7` `varint` entity, `8` `varint len + bytes`, `9` `varint n + values` list, `10` `varint n + (str, value)` record, `11` zigzag `varint` int (C\# only).

## Client clock and interpolation

- **Clock offset:** `offset = (tick / tick_rate) - localClock` snaps up on early packets and drifts down at 2%/s. Display time is `localClock + offset - interpolation_delay`.
- **Transforms (`InterpolationBuffer`):** Keeps 32 time-ordered samples per entity; lerps position/scale and slerps rotation, extrapolating linearly up to 250 ms when starved, writing `Transform` only on change.
- **Discrete state:** Non-`Transform` components (and `Transform` on `NoInterpolation` entities) queue by server time and apply at their tick (initial data applies immediately).

## The registry's `Local` flag

`[Component(Local = true)]` sets `ComponentInfo.IsLocal`, excluding derived, client-only, or server-only components ([what replicates](../manual/network/replication.md#what-replicates)). `NetSystem.Simulate(lagMs, loss)` (`an_simulate`) applies process-wide fake lag/loss; tests using it run serially and reset it afterward.

## Tests

`Tests/Weft.Network.Tests/Replication` (`WireTests`, `InterpolationTests`, `ReplicationTests`, `SceneReplicationTests`, `NetworkConditionsTests`, `PredictionTests`, `RemoteCallTests`, `OwnershipTests`), `Tests/Weft.Host.Tests/ReplicationSessionTests`, and `Tests/Luau/replication.test.luau`.
