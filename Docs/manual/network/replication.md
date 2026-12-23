# Replication

Replication keeps a world the same in two or more programs: one program is the **server** and owns the truth, the others are **clients** that show it. You mark an entity on the server with the `Replicated` component and
every client gets an entity with the same components, kept up to date as they change, and destroyed when the server's one is. It is built on the [Network](network.md) library (GameNetworkingSockets), and is the
base game's only: `ReplicationSystem` is `ModsBlocked`, as are its peers.

```lua
-- the server
local Replicated = world:component("Replicated")
replication:host(27020)
local coin = world:create_entity("Coin")
world:set(coin, Replicated, {})            -- now it exists on every client, with its other components
```

```lua
-- a client
replication:join("192.168.1.20:27020")
```

## What replicates

- **Entities with `Replicated`.** On the server, any entity that has the component (put there in a scene, a prefab or by a script) is shown to the clients. When the entity is destroyed, or the component is removed, the clients' copies are destroyed.
- **Their components.** Every component the entity has goes over, with every field: numbers and booleans as they are, `Vector3` as three floats, `Double3` as three doubles (a double-precision world stays precise), rotations in 7 bytes
  (smallest-three, 16 bits each: the error is under 0.00005), an `Entity` field as the entity's net id (it points at the same entity on the client; at an entity that is not replicated it becomes null) and an asset handle as the asset's UID. A
  component added later is added on the clients, and one removed is removed. Only what changed since the client last confirmed is sent, a component at a time.
- **The name and the hierarchy.** The entity's name, and its parent when the parent is replicated too. A child of an entity that is not replicated appears as a root on the clients, so mark the parents of what you replicate.
- **Prefabs.** An entity made from a prefab is made from the same prefab on the client (the spawn names it), so its children and local pieces exist there as they do on the server. Put `Replicated` on the prefab's root and on the children that change.
- **Scene entities.** An entity with `Replicated` in a scene that both programs load is not duplicated on a client: the client's one (same name, same parent) is adopted and becomes the server's entity.

### What does not replicate

A component marked **local** stays where it is. These are the engine's local components:

| Component | Why |
| --- | --- |
| `WorldTransform` | derived from `Transform` and the hierarchy, on each side |
| `PrefabInstance`, `PrefabMember` | bookkeeping of how an entity was made |
| `SiblingOrder`, `EditorOnly` | the editor's |
| `Body`, `Collider`, `Joint`, `Ragdoll`, `Rigidbody` | physics runs on the server; a client sees the result as `Transform` |
| `NavMeshVolume`, `NavArea`, `NavObstacle`, `NavAgent` | navigation runs on the server |
| `CameraComponent`, `MainCamera`, `PostProcess` | a view belongs to the program that shows it |
| `AudioListener` | the same |

Your own components replicate unless declared with `[Component(Local = true)]` in C\#. A game's behaviours (scripts attached to entities) do not replicate yet. An entity that a client makes itself, without `Replicated`, is
the client's own and is never sent anywhere.

Physics bodies of replicated entities do not exist on a client: only the server simulates, and the clients show the `Transform` it sends. That is why the client's copy of a moving crate needs no physics, and why
nothing there can push it.

## Host and join

```lua
local port = replication:host(27020)    -- 0 for a free port; returns the port, or 0 if it could not listen or a session is running
local ok = replication:join("host:27020")   -- false when the address cannot be used
replication:leave()                         -- ends the session here
```

`replication` is a global of the base game. A program is a server, a client, or neither; `replication.is_server`, `replication.is_client`. A client that leaves has its replicated entities destroyed; a server that leaves keeps its world
(the entities lose their net ids and the clients are told the session ended).

| | |
| --- | --- |
| `connections` | the `ReplicationPeer`s: on a server its clients, on a client the server. A peer has `number`, `address`, `ping` (ms), `snapshot_bytes_per_second` and `entity_count` |
| `local_number` | on a client, its number in the session (the server is 0; clients are 1, 2, 3, in the order they joined) |
| `tick_rate` | the server's ticks a second, default 30 (1 to 120). Set it before `host`; a client takes the server's |
| `bandwidth` | the bytes a second of snapshots the server sends to each client, default 65536 (64 KB/s) |
| `interpolation_delay` | seconds, default 0.1: how far behind the server a client shows the world |
| `tick`, `server_time` | the server's current tick (the newest one a client has), and the server's time in seconds (`tick / tick_rate` on the server; the estimate on a client) |

Signals:

| Signal | When |
| --- | --- |
| `joined(peer)` | a client joined (on a server), or the server accepted this client (on a client) |
| `left(peer, reason)` | a client left or timed out, or the connection to the server ended; a join that was refused ends here, with the server's message |
| `spawned(entity)` | a replicated entity now exists here (on a client, when it arrived) |
| `despawned(entity)` | a replicated entity is about to go (on a client, because the server removed it) |

`net:simulate(lag_ms, loss)` makes the network worse on purpose, to see how the game behaves on a bad connection: `lag_ms` is added to every packet this program sends and `loss` (0 to 1) is the fraction that is dropped.
It is for the whole process (the library only has it that way), so two programs in one process share it, and `net:simulate(0, 0)` turns it off. Reliable messages are not lost, but are delayed.

### Versions

A client says which replication protocol and which game version it has when it connects. A server with another one refuses it with a message such as `Refused: the server runs game version "1.2.0", you have "1.1.0".`, which the
client gets as `left(server, message)`; the game version is the one of the [game manifest](../packages/game-manifest.md) (empty for a single script). A different engine
protocol is refused the same way. A component that is called the same but has other fields on the two sides is skipped, not misread.

## A small game

The server makes a crate, moves it round, and counts the clients that joined in a component; a client shows what it gets. One game folder runs as either (`--server` is a server without a window, see below):

```lua
local Transform = world:component("Transform")
local Replicated = world:component("Replicated")
local Orbit = world:component("Orbit", { angle = "f32" })
local Visitors = world:component("Visitors", { count = "i32" })

if game.is_dedicated_server() then
	print("hosting on", replication:host(27020))

	local crate = world:create_entity("Crate")
	world:set(crate, Transform, { Position = Vector3(5, 1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	world:set(crate, Orbit, { angle = 0 })
	world:set(crate, Visitors, { count = 0 })
	world:set(crate, Replicated, {})                     -- from here on the clients have it

	world:system("Orbit", { Orbit, Transform }, function(entity, orbit, transform)
		orbit.angle += world.delta_time
		transform.Position = Vector3(math.cos(orbit.angle) * 5, 1, math.sin(orbit.angle) * 5)
	end, "on_update")

	replication.joined:connect(function(peer)
		print("a client joined:", peer.number)
		world:set(crate, Visitors, { count = world:get(crate, Visitors).count + 1 })
	end)
else
	replication.joined:connect(function() print("in the session as client", replication.local_number) end)
	replication.left:connect(function(_, reason) print("out of the session:", reason) end)
	replication.spawned:connect(function(entity) print("spawned", world:get_name(entity)) end)
	replication:join("127.0.0.1:27020")
end
```

Both programs declare the components, so the client knows `Orbit` and `Visitors` by their names; a component the client does not have is skipped.

Run a server with `Weft.Runtime --game <folder> --server`, and as many clients as you like with `Weft.Runtime --game <folder>` (each in a window). The crate circles on every client, and each new client adds one to the crate's `Visitors`.
(`game.is_dedicated_server()` is true for `--server`; a game that also lets a player host from a window decides in its own way and calls `replication:host` there.)

## Bandwidth and priority

The server sends each client a **snapshot** every tick, with the entities that changed, never more than `bandwidth` bytes a second to that client. When there is more to send than that, the entities **nearer to what the client owns**
go first, and each tick an entity has waited makes it more important, so that nothing far away starves. A client that owns nothing (see `Owner` below) is treated as if everything were equally near. A new entity
is sent whole, ahead of the rest. Look at `peer.snapshot_bytes_per_second` to see what a client costs.

An entity's `Replicated` has:

- `Owner`: a connection number (0 is the server). The first entity a client owns is its focus: priority and relevance count from where it is. Owning gives nothing else yet (see Limits).
- `Relevance`: a distance in metres. A client whose focus is farther from this entity than that is not told of it, and it is despawned there if it was; it comes back when the client gets nearer (it leaves 10 percent farther than it
  arrives, so that it does not flicker on the edge). 0 sends it to every client, and so does an owner or a client that owns nothing.
- `NoInterpolation`: show a new `Transform` as it is, at the moment it belongs to, instead of blending between two, for what teleports or is either one or the other (a door).
- `NetId`: read only. The name of the entity on the wire, given by the server, never used twice in a session.

## Interpolation

A client does not show the world as the newest snapshot has it: it shows it **100 ms in the past** (`interpolation_delay`), at the moment between two snapshots it has both sides of, so a 30 Hz server looks smooth at any frame rate.
`Transform` (position, rotation, scale) is blended between the two; its rotation takes the short way. Other components are applied when the moment they belong to is shown, so a health bar and the position it goes with agree.
When no newer snapshot arrives (a lost packet, a hiccup) the client carries on in the direction the entity was going, for up to 250 ms, and then holds the last place until the server speaks again. A delay of 0 shows
the newest snapshot as it is, with every jump; a longer one hides more loss and shows older things.

## Limits

- **A client never replicates anything back** in this version. What a client changes on a replicated entity is not sent, and is overwritten the next time the server changes that component; a client's own entities are not sent either.
  Input goes to the server with your own messages ([Network](network.md)) until the next steps arrive.
- **Not yet:** remote procedure calls from a client to the server and back, a client that owns and moves an entity, and client-side prediction with correction. These are the next steps, so for now a game sends its commands as messages and applies them on the server.
- One session at a time per program; `replication` owns its connections, so `net`'s signals do not see them (use `net` for a connection of your own beside it).
- A component's layout must be the same on both sides (the same game, the same version): the check above skips what differs.
- A snapshot packet holds about 1100 bytes. An entity that is larger is sent whole, alone, in a larger packet (which the network splits and puts back together, and loses more easily); a component that big is better split in two.
- Behaviours, joints and physics bodies are not replicated (see above); animation state is, as the components it is made of.
- A server needs the network library (`libGameNetworkingSockets`); without it `host` and `join` return 0 and false.

## Try it

- Run the game above with `--server` and one client, then a second: both see the same crate.
- Raise `replication.interpolation_delay` on a client to `0.3` and look at the crate: it lags more and never jumps. Set it to `0`: it jumps at every snapshot.
- Set `Replicated.Relevance = 3` on the crate and `Owner = 1` on an entity that moves: the crate appears for client 1 only when that entity is near.
- On a client call `net:simulate(150, 0.2)`: 150 ms of lag and 20 percent loss. The crate still reaches every place, and the game state never differs for long.

See [Replication on the wire](../../engine/network-replication.md) for how it works inside, and for what a C\# game has to do.
