# Replication

Replication keeps a world the same in two or more programs: one program is the **server** and owns the truth, the others are **clients** that show it. You mark an entity on the server with the `Replicated` component and
every client gets an entity with the same components, kept up to date as they change, and destroyed when the server's one is. The programs call each other's functions by name, and a client may own an entity and move it, with prediction. It is built on the [Network](network.md) library (GameNetworkingSockets), and is the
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

Your own components replicate unless declared with `[Component(Local = true)]` in C\#. Of a [behaviour](../scripting/behaviours.md) (a script attached to entities) only the properties that say `replicated = true` go over
([Behaviour properties](#behaviour-properties)). An entity that a client makes itself, without `Replicated`, is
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
| `connections` | the `ReplicationPeer`s: on a server its clients, on a client the server. A peer has `number`, `address`, `ping` (ms), `snapshot_bytes_per_second`, `snapshot_bytes`, `entity_count`, `entities_waiting` and `interpolation_buffer_seconds` |
| `local_number` | on a client, its number in the session (the server is 0; clients are 1, 2, 3, in the order they joined) |
| `owner_components` | the components an owner may change, default `{ "Transform" }`. Set it on the server before `host` ([Ownership](#ownership)) |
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

## Remote calls

A program runs a function of another by name. It sets what runs with `replication:on(name, fn)`, and the other side calls it:

| Call | Who calls | Who runs it |
| --- | --- | --- |
| `replication:call_server(name, ...)` | a client | the server |
| `replication:call_client(peer, name, ...)` | the server | one client |
| `replication:call_all(name, ...)` | the server | every client |
| `replication:call_all_except(peer, name, ...)` | the server | every client but that one |
| `replication:call_owner(entity, name, ...)` | the server | the client that owns the entity (nothing is sent when the server does) |

On the server the handler gets the calling connection first, then the arguments; on a client it gets the arguments only.

**A client can only call what the server opened to clients**: `replication:on(name, fn, { from_clients = true })`. Anything else a client calls is dropped, with one warning for each name in the server's log. Treat the arguments of a
client like anything a player can change: check their type and size before you use them.

Calls are **reliable**: they arrive once and in the order they were made. A call that the server makes leaves with the next tick, after the spawns of that tick, so a call about an entity made in the same frame arrives when the entity is there.
Each call has an `_unreliable` form (`call_all_unreliable`, `call_server_unreliable` and so on) for what is out of date a moment later (a hit effect, a footstep): it may be lost, never arrives twice, and has no order with the reliable ones or with spawns.

Arguments can be nil, booleans, numbers, strings, vectors, `Quat`s, `buffer`s, and tables of these. A table is either a list (keys 1, 2, 3, with no holes) or a record (string keys). Tables go 8 deep and the arguments of one call
take at most 64 KB; more than that, a function, an object or a table that mixes both forms is an error at the line that calls.

An entity id is a number that means something only in its own program. To name an entity in a call, send `replication:net_id_of(entity)` and turn it back with `replication:entity_of_net_id(id)`, which gives nil when the entity is not
spawned there. (In C\#, a `Value.Entity` argument does this by itself.)

### A door and a chat

The door is in both programs from the start, as a scene would have it. A client asks to use it, the server changes its state and tells everybody who did:

```lua
local Transform = world:component("Transform")
local Replicated = world:component("Replicated")
local DoorState = world:component("DoorState", { open = "bool" })

local door = world:create_entity("Door")
world:set(door, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(door, DoorState, { open = false })
world:set(door, Replicated, {})                 -- a client's own door is adopted: same name

if game.is_dedicated_server() then
	replication:on("use_door", function(peer)
		local open = not world:get(door, DoorState).open
		world:set(door, DoorState, { open = open })      -- every client's door follows
		replication:call_all("door_used", peer.number, open)
	end, { from_clients = true })

	replication:on("chat", function(peer, text)
		if type(text) == "string" and #text <= 200 then      -- never trust what a client sends
			replication:call_all("chat", peer.number, text)
		end
	end, { from_clients = true })

	replication:host(27020)
else
	replication:on("door_used", function(who, open)
		print("player " .. who .. (if open then " opened" else " closed") .. " the door")
	end)
	replication:on("chat", function(who, text)
		print(who .. ": " .. text)
	end)

	replication.joined:connect(function()
		replication:call_server("chat", "hello")
		replication:call_server("use_door")
	end)
	replication:join("127.0.0.1:27020")
end
```

A script that is reloaded takes its handlers away with it and sets them again. A second `on` of a name replaces the first.

## Ownership

An entity's `Replicated.Owner` is a connection number; 0, the default, is the server. The server gives an entity to a client with `replication:set_owner(entity, peer)` (or its number; 0 takes it back). The owner may **change some of its
components itself**, and they go to the server and from there to the other clients. By default that is `Transform` and nothing else: a client moves its own character without asking, and everything else stays the server's.
On the owner, the server's copy of those components is not applied over its own (other components still follow the server).

```lua
-- the server: a player for each client
replication.joined:connect(function(peer)
	local player = world:create_entity("Player" .. peer.number)
	world:set(player, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	world:set(player, Replicated, { DespawnWithOwner = true })
	replication:set_owner(player, peer)
end)

-- the judge of what an owner sends: true takes it
replication:on_owner_change(function(peer, entity, component, values)
	return math.abs(values.Position.x) <= 20            -- nobody leaves the field
end)
```

```lua
-- a client: move what is mine
world:system("Move", { Replicated, Transform }, function(entity, replicated, transform)
	if replicated.Owner == replication.local_number then
		transform.Position += Vector3(world.delta_time, 0, 0)
	end
end, "on_update")
```

- `on_owner_change(fn(peer, entity, component, values) -> boolean)` is asked about each change. `values` is a table of the component's fields as the owner has them. Only `true` takes the change; otherwise the owner is told the server's
  value and goes back to it. To **clamp** a change, write the component with `world:set` inside the function and return false: the owner gets what you wrote. With no function, every change of an owner component is taken.
- To let owners change more than `Transform`, set `replication.owner_components = { "Transform", "Aim" }` on the server before `host`. A name is a component's, or a behaviour's component (for its replicated properties).
- What a client changes on an entity it does not own is not sent anywhere.
- **When the owner leaves**, its entities go back to the server (`Owner` 0) and stay. With `Replicated.DespawnWithOwner` they are destroyed instead, everywhere.
- The changes are sent once a tick and repeated until the server has them, so a lost packet costs a moment, not the change. The server only takes them from the connection that owns the entity at that moment.

The owner sees its own movement at once, and the server and the other clients see it a moment later. An owner is then trusted as far as your `on_owner_change` trusts it. For what the server must decide and the player must still
feel at once (a character, a car), use [prediction](#prediction): the client sends what it *does*, not where it *is*.

## Prediction

A [behaviour](../scripting/behaviours.md) with `on_net_tick(self, input, dt)` is **the step** of its entity. The server runs it for every such entity, once a tick (`tick_rate`), with the input of the entity's owner, and what the step did
is what everybody gets. The owning client runs the same function on the same input **at once**, without waiting for the server: that is the prediction, and the player feels no lag.

```lua
-- res://walker.luau
local Walker = {}
Walker.properties = {
	speed = 7,
	vy = { type = "number", default = 0, replicated = true },      -- the step depends on it: it must be replicated
}

function Walker.on_net_tick(self, input, dt)
	local Transform = world:component("Transform")
	local transform = world:get(self.entity, Transform)

	local move = input.move or Vector3(0, 0, 0)                  -- an empty input before the first one
	if vector.magnitude(move) > 1 then
		move = vector.normalize(move)                            -- never trust what a client sends
	end
	local vy = self.vy
	if input.jump and transform.Position.y <= 0 then
		vy = 6
	end
	vy -= 18 * dt
	local y = math.max(transform.Position.y + vy * dt, 0)
	transform.Position = Vector3(transform.Position.x + move.x * self.speed * dt, y, transform.Position.z + move.z * self.speed * dt)

	world:set(self.entity, Transform, transform)
	world:set(self.entity, world:component("Walker"), { vy = if y <= 0 then 0 else vy })
end

return Walker
```

```lua
-- in the script that starts the game, on every program that has a player
replication:on_input(function()
	return {
		move = Vector3(input:get_strength("right") - input:get_strength("left"), 0, input:get_strength("back") - input:get_strength("forward")),
		jump = input:is_held("jump"),
	}
end)
```

The server gives the entity to a client with `replication:set_owner`, as for [ownership](#ownership). Both sides must have the behaviour: put it in the prefab (or scene) the entity comes from.

### The input

`replication:on_input(fn)` sets the function that returns the input of one tick: a table of numbers, booleans, vectors and strings of at most 32 bytes, 256 bytes in all. Anything else gives an empty input, with an error in the log.
It is called once a tick, not once a frame, so send what is **held** (`input:is_held`), or remember a press in `on_update` until the next call. A client sends its inputs with their tick numbers, each packet with the few before it,
so that a lost packet costs nothing. The server applies them in order, one a tick; when a tick is lost for good it uses the one before it again. A client that sends faster than time passes gets no more steps than that.

### What may be in the step

- Change **only the entity itself**: its `Transform` and its replicated components. What the step changes on other entities is overwritten by the server's state.
- **Everything the step depends on must be in replicated components** (component fields, or behaviour properties with `replicated = true`, written with `world:set`). A value kept only in `self` or in a local variable is not taken
  back with the rest, and the two sides drift apart.
- Use `dt` (always `1 / tick_rate`), not `world.delta_time`, and nothing random or clock based. The same input on the same state must give the same result.
- The step runs **more than once** on a client for the same tick (see below). Make sounds, effects and calls only when `replication.is_replaying` is false.
- Physics is not stepped again: predicted entities move as the step says, like a character, not like a rigid body. On a client, the dynamic `Rigidbody` of a replicated entity is made kinematic, so only the server simulates it. What the
  step bumps into on a client is where that client shows it, a moment old.

### Reconciliation

Each snapshot tells the client the last input tick the server applied, and the whole state of the entities the client predicts. The client puts them back to that state and runs the inputs after it again. When both sides ran the same
step on the same inputs, nothing moves. When the server decided something else (a wall the client did not know of, a shove by another player, a teleport), the client is **corrected**: a small difference fades away over about a fifth of
a second, and one of more than 2 metres (or 60 degrees) is shown at once. Entities that are not predicted are [interpolated](#interpolation) as before. Between two ticks, what is shown is between the last two steps.

An owned entity with `on_net_tick` is not written by its owner any more: `owner_components` and `on_owner_change` are for the entities without it. An entity with `on_net_tick` that nobody owns (`Owner` 0) is the server's, and is stepped
with the server's own `on_input` (the player of the program that hosts and plays, or a moving platform that needs no input). When a player leaves, its entities come back to the server: give them `DespawnWithOwner`, or they follow the
host's input.

## Host or join, as asked

A game does not need to know how it was started if it asks:

```lua
if game.join_address() then
	replication:join(game.join_address())       -- --connect, or a client that the editor started
else
	replication:host(game.host_port() or 27020) -- --host, the editor's server, or the default
end
```

When a run was asked to join or host and its scripts did neither by the time they loaded, the engine does it.

| Option of `Weft.Runtime --game <folder>` | |
| --- | --- |
| `--host <port>` | `game.host_port()` is the port (0: any free one) |
| `--connect <host:port>` | `game.join_address()` is the address; with `--headless` the program runs in real time |
| `--server` | a dedicated server, without a window |
| `--net-lag <ms>`, `--net-loss <0-1>` | a bad network, on what this program sends |
| `--scene <file>` | start from this scene instead of the entry scene |
| `--exit-on-disconnect` | quit when the server is gone |

## Play in the editor with clients

The **...** button beside Play opens **Play as server with clients**: choose 0 to 3 clients, the lag and the loss (one way, on every program, so a round trip has twice the lag), and press **Play as server**. The editor's own
session is the server, and its viewport is the server's view; each client is a runtime of its own in a window (a whole program, because the game's interface can exist once per program), which joins over loopback and starts from the
scene as the editor has it, saved or not. Their output is in the Console as `Client 1`, `Client 2`... Stop ends them all.

## A sample

`Samples/Networking` is a small game for two to four players who push balls into goals: predicted capsules, balls that the server simulates, a chat made of remote calls and a score that is two replicated behaviour properties. Its
README says how to run a server and clients.

![Two clients of the sample side by side with 100 ms of lag each way: each sees its own capsule move first and the other one a moment later, while the balls, the chat and the score agree](../../assets/screenshots/network/prediction.gif){ width="724" }

*Two clients of a dedicated server, with 100 ms of lag each way. Each player is predicted on its own screen and interpolated on the other's.*

## Behaviour properties

A property of a [behaviour](../scripting/behaviours.md) that says `replicated = true` goes from the server to the clients as a component field does (and from the owner to the server when the behaviour's component is in
`owner_components`). Use the table form of the declaration:

```lua
-- res://door.luau
local Door = {}
Door.properties = {
	open = { type = "bool", default = false, replicated = true },
	angle = { type = "number", default = 0, replicated = true },
	speed = 90,                                  -- each program's own
}

function Door.on_update(self, dt)
	if replication.is_server then
		-- decide here, and write the component so that it goes out
		world:set(self.entity, world:component("Door"), { open = self.angle > 45 })
	else
		-- show what the server said: self.open and self.angle follow it
	end
end

return Door
```

A behaviour's code runs in **every** program, so `on_update` runs on the clients too: ask `replication.is_server` before it decides something. What replicates is what is in the component, so write it with `world:set`
(`self.open = true` changes only the script's own copy). The behaviour has to be on the entity on both sides: put it in the prefab or the scene the entity comes from. Strings, `enabled` and the properties without
`replicated = true` stay with each program.

## Bandwidth and priority

The server sends each client a **snapshot** every tick, with the entities that changed, never more than `bandwidth` bytes a second to that client. When there is more to send than that, the entities **nearer to what the client owns**
go first, and each tick an entity has waited makes it more important, so that nothing far away starves. A client's **focus** is the first entity it owns, or else the point it last reported with `replication:set_focus(position)`
(a spectator's camera, say); with neither, everything is equally near. A new entity
is sent whole, ahead of the rest. Look at `peer.snapshot_bytes_per_second` to see what a client costs.

An entity's `Replicated` has:

- `Owner`: a connection number (0 is the server): see [Ownership](#ownership).
- `DespawnWithOwner`: destroy the entity when its owner leaves.
- `Relevance`: a distance in metres. A client whose focus is farther from this entity than that is not told of it, and it is despawned there if it was; it comes back when the client gets nearer (it leaves 10 percent farther than it
  arrives, so that it does not flicker on the edge). 0 sends it to every client. Its owner always gets it, and so does a client with no focus.
- `NoInterpolation`: show a new `Transform` as it is, at the moment it belongs to, instead of blending between two, for what teleports or is either one or the other (a door).
- `NetId`: read only. The name of the entity on the wire, given by the server, never used twice in a session.

## Interpolation

A client does not show the world as the newest snapshot has it: it shows it **100 ms in the past** (`interpolation_delay`), at the moment between two snapshots it has both sides of, so a 30 Hz server looks smooth at any frame rate.
`Transform` (position, rotation, scale) is blended between the two; its rotation takes the short way. Other components are applied when the moment they belong to is shown, so a health bar and the position it goes with agree.
When no newer snapshot arrives (a lost packet, a hiccup) the client carries on in the direction the entity was going, for up to 250 ms, and then holds the last place until the server speaks again. A delay of 0 shows
the newest snapshot as it is, with every jump; a longer one hides more loss and shows older things.

## Seeing what it costs

The [dev overlay](../running/devtools.md) has a **Network** section while a session runs (F1 toggles the overlay): which side this program is and the tick, and for each connection its ping, the share of packets that arrive, the bytes a
second in and out, the size of the last snapshot, the entities, and then on a server how many entities with news are **waiting** because they did not fit in the bandwidth, or on a client how far its placements **buffer** beyond the
moment it shows. Waiting that stays above zero says the `bandwidth` is too low; a buffer near zero says the `interpolation_delay` is too short for the connection. A game reads the same numbers from the peers in `connections`
(C\#: `ReplicationSystem.Stats()`).

## Limits

- Only an entity's own step is predicted. What is not the owner's (a button press that opens a door) waits for the round trip, and physics is never run again on a client.
- The server's view of a stepped entity moves `tick_rate` times a second (shown between steps), and its scripts see what is shown.
- A client only sends what it owns and its calls. Its own entities without `Replicated`, and changes to entities it does not own, stay with it (and the latter are overwritten the next time the server changes that component).
- One session at a time per program; `replication` owns its connections, so `net`'s signals do not see them (use `net` for a connection of your own beside it).
- A component's layout must be the same on both sides (the same game, the same version): the check above skips what differs.
- A snapshot packet holds about 1100 bytes. An entity that is larger is sent whole, alone, in a larger packet (which the network splits and puts back together, and loses more easily); a component that big is better split in two.
- Joints and physics bodies are not replicated (see above), and of behaviours only their replicated properties; animation state is, as the components it is made of.
- A server needs the network library (`libGameNetworkingSockets`); without it `host` and `join` return 0 and false.

## Try it

- Run the game above with `--server` and one client, then a second: both see the same crate.
- Raise `replication.interpolation_delay` on a client to `0.3` and look at the crate: it lags more and never jumps. Set it to `0`: it jumps at every snapshot.
- Set `Replicated.Relevance = 3` on the crate and give client 1 an entity that moves (`replication:set_owner`): the crate appears for client 1 only when that entity is near.
- Run the door and chat above with two clients: each sees both chats and who used the door.
- Open the overlay on a client and look at Network while the crate circles.
- Run the sample from the editor with two clients and 100 ms of lag, and move in one window.
- Make the server's step clamp a player to half the field, and not the client's: watch the client be corrected.
- On a client call `net:simulate(150, 0.2)`: 150 ms of lag and 20 percent loss. The crate still reaches every place, and the game state never differs for long.

See [Replication on the wire](../../engine/network-replication.md) for how it works inside, and for what a C\# game has to do.
