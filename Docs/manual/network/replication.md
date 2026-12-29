# Replication

Replication synchronizes a world across a **server** (authoritative) and **clients** over [Network](network.md) (GameNetworkingSockets). Mark entities with `Replicated` on the server to mirror their components, hierarchy, and lifetime to clients, call named RPCs, delegate client ownership, or run client-side prediction. Available to the **base game only** (blocked in mods).

```lua
-- Server
local Replicated = world:component("Replicated")
replication:host(27020)
local coin = world:create_entity("Coin")
world:set(coin, Replicated, {})

-- Client
replication:join("192.168.1.20:27020")
```

## What replicates

- **Entities with `Replicated`:** Created, updated (dirty components only, per client ack), and destroyed on clients as the server changes or removes them.
- **Component fields:** Numbers, bools, `Vector3`, `Double3`, quaternions (compressed 7-byte smallest-three, error < 0.00005), `Entity` references (remapped via net ID; null if unreplicated), and asset handles (by UID). Both sides must register matching component layouts; mismatched components are skipped.
- **Names, hierarchy, prefabs, and scene adoption:** Entity names and replicated parents sync (children of unreplicated parents become roots). Prefab instances spawn from the same prefab on clients. Scene entities with `Replicated` matching by name and parent are adopted instead of duplicated.
- **Local components (never replicate):** `WorldTransform`, `PrefabInstance`, `PrefabMember`, `SiblingOrder`, `EditorOnly`, physics (`Body`, `Collider`, `ForceZone`, `Joint`, `Ragdoll`, `Rigidbody`—simulated on the server only), navigation (`NavMeshVolume`, `NavArea`, `NavObstacle`, `NavLink`, `NavAgent`), cameras (`CameraComponent`, `MainCamera`), `PostProcess`, and `AudioListener`. Custom components replicate by default unless marked local.

## Session API and signals

| Property / Call | Description |
| --- | --- |
| `replication:host(port)` | Starts hosting (`0` = free port). Returns bound port, or `0` on failure (also while the game itself listens with `net:listen`). |
| `replication:join(address)` | Connects to `host:port`. Returns `false` if address is invalid. |
| `replication:leave()` | Ends the session (clients destroy replicated entities; server keeps its world). |
| `is_server`, `is_client`, `local_number` | Role flags and peer number (`0` = server; clients = `1, 2, ...`). |
| `connections` | List of peers (`number`, `address`, `ping`, `snapshot_bytes_per_second`, `snapshot_bytes`, `entity_count`, `entities_waiting`, `interpolation_buffer_seconds`). |
| `tick_rate` | Server tick rate (`30` default, `1`–`120`). Set on server before `host`. |
| `bandwidth` | Max snapshot bytes/sec per client (`65536` default). The transport sends about 256 KB/s to a client at most, reliable messages included. |
| `owner_components` | Components an owner may edit directly (default `{ "Transform" }`). Set before `host`. |
| `max_clients` | How many clients the server takes (`256` default). The next one gets `left` with "the server is full". |
| `interpolation_delay` | Client render delay in seconds (`0.1` default). |
| `tick`, `server_time` | Current server tick and estimated server time (seconds). |

| Signal | Fires when |
| --- | --- |
| `joined(peer)` | Client joined (server) or connection accepted (client). |
| `left(peer, reason)` | Peer disconnected, timed out, or refused (including game/protocol version mismatch from `game.wgam`). |
| `spawned(entity)` / `despawned(entity)` | A replicated entity arrived or goes: on a client when its spawn or despawn is applied (it is destroyed right after `despawned`), on the server at the end of the tick that took it in or found it gone. What a handler marks there is told with the next tick. |

Simulate poor connections process-wide with `net:simulate(lag_ms, loss)` (`0, 0` disables).

## Remote calls (RPCs)

Register handlers with `replication:on(name, fn, opts?)`. Server handlers receive `(peer, ...)` and **must opt in with `{ from_clients = true }`** to accept calls from clients (otherwise dropped with a warning; always validate client arguments). Client handlers receive `(...)`.

| Call | Direction / Targets |
| --- | --- |
| `replication:call_server(name, ...)` | Client → server |
| `replication:call_client(peer, name, ...)` | Server → one client |
| `replication:call_all(name, ...)` | Server → all clients |
| `replication:call_all_except(peer, name, ...)` | Server → all clients except `peer` |
| `replication:call_owner(entity, name, ...)` | Server → entity owner (no-op if server-owned) |

- **Reliability:** Default calls are reliable, ordered, and flushed after same-tick spawns. Append `_unreliable` (e.g., `call_all_unreliable`) for transient effects (unordered, may drop).
- **Full connections:** A connection takes about 512 KB that waits to be sent. Beyond that `call_server` is an error, and the server keeps its reliable calls for later ticks, in order, up to 4 MB for each client: one that falls further behind is disconnected.
- **Allowed types:** `nil`, bool, number, string, vector, `Quat`, `buffer`, and list/record tables (no mixed keys, max depth 8, max 64 KB per call). Pass entities via `replication:net_id_of(entity)` and resolve with `replication:entity_of_net_id(id)`.

```lua
-- Server
replication:on("chat", function(peer, text)
	if type(text) == "string" and #text <= 200 then
		replication:call_all("chat", peer.number, text)
	end
end, { from_clients = true })

-- Client
replication:on("chat", function(who, text) print(who .. ": " .. text) end)
replication.joined:connect(function() replication:call_server("chat", "hello") end)
```

## Ownership

Assign an entity to a client with `replication:set_owner(entity, peer)` (`0` returns to server). Owners can modify `owner_components` (`Transform` by default) locally without waiting; changes sync to the server and other clients while ignoring server overwrites on the owner.

- **Always checked:** A change with a number that is not finite, a position beyond a million kilometres or a scale beyond a million is dropped, and a rotation is made unit length.
- **Validation (`on_owner_change`):** Return `true` to accept; return `false` to reject and correct the owner (write a clamped value with `world:set` before returning `false` to clamp).
- **Disconnect:** Owned entities return to server (`Owner = 0`), or destroy everywhere if `Replicated.DespawnWithOwner = true`.

```lua
replication.joined:connect(function(peer)
	local p = world:create_entity("Player" .. peer.number)
	world:set(p, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	world:set(p, Replicated, { DespawnWithOwner = true })
	replication:set_owner(p, peer)
end)

replication:on_owner_change(function(peer, entity, component, values)
	return math.abs(values.Position.x) <= 20
end)
```

## Prediction

For server-authoritative movement with zero input lag, add `on_net_tick(self, input, dt)` to a [behaviour](../scripting/behaviours.md) present on both server and client (prefab/scene) and assign ownership with `replication:set_owner`. This replaces `owner_components` for that entity.

```lua
-- res://walker.luau
local Walker = {}
Walker.properties = {
	speed = 7,
	vy = { type = "number", default = 0, replicated = true },
}

function Walker.on_net_tick(self, input, dt)
	local Transform = world:component("Transform")
	local t = world:get(self.entity, Transform)
	local move = input.move or Vector3(0, 0, 0)
	if vector.magnitude(move) > 1 then move = vector.normalize(move) end
	local vy = if input.jump and t.Position.y <= 0 then 6 else self.vy
	vy -= 18 * dt
	local y = math.max(t.Position.y + vy * dt, 0)
	t.Position = Vector3(t.Position.x + move.x * self.speed * dt, y, t.Position.z + move.z * self.speed * dt)
	world:set(self.entity, Transform, t)
	world:set(self.entity, world:component("Walker"), { vy = if y <= 0 then 0 else vy })
end
return Walker
```

```lua
-- Client (and host if playing): sampled once per tick (max 256 B; strings <= 32 B)
replication:on_input(function()
	return {
		move = Vector3(input:get_strength("right") - input:get_strength("left"), 0, input:get_strength("back") - input:get_strength("forward")),
		jump = input:is_held("jump"),
	}
end)
```

**Prediction and reconciliation rules:**

- Modify **only `self.entity`** (`Transform` and its replicated components); all state read by `on_net_tick` must live in replicated components written via `world:set`.
- Stay deterministic: use `dt` (`1 / tick_rate`), never `world.delta_time`, randomness, or wall clocks.
- Guard sounds, VFX, and RPCs with `if not replication.is_replaying then ... end`—clients rewind to server snapshots and replay unacknowledged inputs on every snapshot.
- Small mispredictions smooth out over ~0.2 s; errors > 2 m or > 60° snap immediately. Physics bodies are not re-simulated on clients (replicated dynamic rigidbodies become kinematic on clients).

![Two clients of the sample side by side with 100 ms of lag each way: each sees its own capsule move first and the other one a moment later, while the balls, the chat and the score agree](../../assets/screenshots/network/prediction.gif){ width="724" }
*`Samples/Networking` with 100 ms one-way lag: each client predicts its own capsule and interpolates the other.*

## Behaviour properties

Mark behaviour properties `replicated = true` using the table form (`open = { type = "bool", default = false, replicated = true }`). Behaviours execute on every peer—guard authoritative logic with `if replication.is_server then` and write via `world:set(self.entity, world:component("MyBehaviour"), ...)` so changes replicate. Strings and `enabled` do not replicate.

## Bandwidth, relevance, and interpolation

| `Replicated` field | Default | Description |
| --- | --- | --- |
| `Owner` | `0` | Owning peer number (`0` = server). |
| `DespawnWithOwner` | `false` | Destroys entity when owner disconnects. |
| `Relevance` | `0` | Max distance (m) from client focus (`0` = no limit; 10% hysteresis prevents edge flicker; owner always receives). |
| `NoInterpolation` | `false` | Snaps `Transform` directly instead of blending (teleports, instant toggles). |
| `NetId` | read-only | Unique session wire ID assigned by server. |

- **Priority & focus:** Snapshots stay within `bandwidth`, prioritizing entities nearest the client's focus (its first owned entity, or `replication:set_focus(pos)`) plus age weighting to prevent starvation.
- **Relevance and hierarchies:** An entity is only sent together with the replicated entity it is on. Leave a turret at `0` and it comes and goes with its car; give it a smaller `Relevance` and it goes sooner. An entity the client owns also brings what it is on.
- **Out of reach:** The entity is destroyed on the client and made again when it is near, so `replication.spawned` and `replication.despawned` run each time and an entity ID a script kept is no longer valid. Entity fields of replicated components that name it are empty meanwhile and are filled in again. An entity of the client's own scene comes back with everything it had, including children and components that are not replicated.
- **Interpolation:** Clients render `interpolation_delay` (`0.1` s) behind the latest snapshot, blending `Transform` smoothly and extrapolating up to `250` ms on packet loss before holding.
- **Monitoring:** Open the `F1` dev overlay (*Network*) to watch ping, loss, bandwidth, server `waiting` entities (increase `bandwidth` if consistently > 0), and client interpolation `buffer` (increase `interpolation_delay` if near 0).

## Launching, CLI, and editor testing

Read startup flags automatically in scripts:

```lua
if game.join_address() then
	replication:join(game.join_address())
else
	replication:host(game.host_port() or 27020)
end
```

| `Weft.Runtime --game <dir>` flag | Purpose |
| --- | --- |
| `--server` | Dedicated headless server (`game.is_dedicated_server() == true`). |
| `--host <port>` / `--connect <host:port>` | Populates `game.host_port()` / `game.join_address()` (auto-starts if scripts do not). |
| `--net-lag <ms>`, `--net-loss <0-1>` | Simulates outbound latency and packet loss. |
| `--scene <file>`, `--exit-on-disconnect` | Override entry scene; quit when server disconnects. |

### Play in the editor with clients

Click **...** next to Play → **Play as server with clients** to host in the editor viewport and spawn 0–3 local client windows with optional simulated lag/loss (logs route to Console as `Client 1`, `Client 2`, ...).

## Limits

- One replication session per process (its connections are private and do not emit `net` signals).
- Snapshot packets target ~1,100 bytes; larger single entities fragment and drop more easily—split oversized components.
- Requires `libGameNetworkingSockets`; without it, `host` returns `0` and `join` returns `false`.

For wire protocol details and C\# integration, see [Replication on the wire](../../engine/network-replication.md).
