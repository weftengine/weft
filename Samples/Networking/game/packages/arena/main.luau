--!nonstrict
-- Two to four players push balls into goals. Run it alone and it is a server with a player; `--connect` (or the editor's Play as server) makes a client; `--server` a server without a window.
local field = require("./field")
local hud = require("./hud")

local PORT = 27020
local QUICK = { ["1"] = "Nice!", ["2"] = "Defend!", ["3"] = "Mine!", ["4"] = "Good game" }

local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Collider = world:component("Collider")
local Replicated = world:component("Replicated")
local Light = world:component("Light")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local PostProcess = world:component("PostProcess")

-- ---- What every program makes for itself: the arena, the camera and the light ------------------------------------------------------------------------

local function shape(name, model, material, position, size)
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = Quat.identity, Scale = size })
	world:set(entity, ModelRenderer, { Model = models:load(`res://models/{model}.glb`), Material = materials:load(`res://materials/{material}.wmat`) })
	return entity
end

local function wall(name, material, position, size)
	world:set(shape(name, "cube", material, position, size), Collider, { Size = Vector3(1, 1, 1) })
end

local L, W, G = field.half_length, field.half_width, field.goal_half_width
wall("floor", "floor", Vector3(0, -0.5, 0), Vector3(2 * L + 4, 1, 2 * W + 2))
wall("north", "wall", Vector3(0, 0.5, -W - 0.75), Vector3(2 * L + 2, 1, 0.5))
wall("south", "wall", Vector3(0, 0.5, W + 0.75), Vector3(2 * L + 2, 1, 0.5))
for _, side in { -1, 1 } do
	local x = side * (L + 0.75)
	wall(`end_a{side}`, "wall", Vector3(x, 0.5, -(G + W + 1) / 2), Vector3(0.5, 1, W + 1 - G))
	wall(`end_b{side}`, "wall", Vector3(x, 0.5, (G + W + 1) / 2), Vector3(0.5, 1, W + 1 - G))
	wall(`net{side}`, if side < 0 then "red" else "blue", Vector3(side * (L + 2), 0.5, 0), Vector3(0.3, 1, 2 * G))
end

local camera = world:create_entity("camera")
world:set(camera, Transform, { Position = Vector3(0, 17, 13), Rotation = Quat.lookAt(Vector3(0, -17, -12.2):normalized(), Vector3(0, 1, 0)), Scale = Vector3(1, 1, 1) })
world:set(camera, CameraComponent, { FovDegrees = 45, Near = 0.1, ClusterFar = 100 })
world:add(camera, MainCamera)
local sun = world:create_entity("sun")
world:set(sun, Transform, { Position = Vector3(0, 10, 0), Rotation = Quat.euler(Vector3(math.rad(-55), math.rad(30), 0)), Scale = Vector3(1, 1, 1) })
world:set(sun, Light, { Intensity = 80000, Color = Vector3(1, 0.97, 0.92), Kind = 0, CastsShadows = true })
world:set(world:create_entity("post process"), PostProcess, { ExposureMode = 1, Ev100 = 14.6, Tonemapper = 1 })

-- ---- Input ---------------------------------------------------------------------------------------------------------------------------------------

input.map:add_situation({ "arena" })
input.map:add_action("left", { "arena" }, { "A", "Left", "Joy LX-" }, true)
input.map:add_action("right", { "arena" }, { "D", "Right", "Joy LX+" }, true)
input.map:add_action("forward", { "arena" }, { "W", "Up", "Joy LY-" }, true)
input.map:add_action("back", { "arena" }, { "S", "Down", "Joy LY+" }, true)
input.map:add_action("jump", { "arena" }, { "Space", "Joy A" })
for key in QUICK do
	input.map:add_action("say" .. key, { "arena" }, { key })
end
input.contexts = { "arena" }

-- With the setting arena.bot a program plays by itself (for recordings and for trying a session alone).
settings:define("arena.bot", { type = "bool", default = false, help = "Play by itself: run at the nearest ball." })

local function bot_input()
	local mine, ball, best = nil, nil, math.huge
	world:each({ Replicated, Transform }, function(entity, replicated, transform)
		if replicated.Owner == replication.local_number and world:get_name(entity):find("^Player") then
			mine = transform.Position
		end
	end)
	if not mine then
		return {}
	end
	world:each({ Replicated, Transform }, function(entity, _, transform)
		local offset = transform.Position - mine
		if world:get_name(entity):find("^Ball") and vector.magnitude(offset) < best then
			best, ball = vector.magnitude(offset), offset
		end
	end)
	local target = ball or Vector3(0, 0, 0)
	return { move = Vector3(math.clamp(target.x, -1, 1), 0, math.clamp(target.z, -1, 1)) }
end

replication:on_input(function()
	if settings:get("arena.bot") then
		return bot_input()
	end
	if ui.wants_keyboard then
		return {} -- typing
	end
	return {
		move = Vector3(input:get_strength("right") - input:get_strength("left"), 0, input:get_strength("back") - input:get_strength("forward")),
		jump = input:is_held("jump"),
	}
end)

-- ---- Chat: remote calls -----------------------------------------------------------------------------------------------------------------------------

local function say(text)
	if replication.is_server then
		local line = "Host: " .. text
		hud.chat(line)
		replication:call_all("chat", line)
	else
		replication:call_server("say", text)
	end
end

input.action_fired:connect(function(action)
	local key = action:match("^say(%d)$")
	if key and not ui.wants_keyboard then
		say(QUICK[key])
	end
end)
hud.on_say(say)

-- ---- The two roles ------------------------------------------------------------------------------------------------------------------------------------

local function client(address)
	replication:on("chat", hud.chat)
	replication.joined:connect(function()
		hud.status(`player {replication.local_number + 1}`)
		if settings:get("arena.bot") then
			task.delay(1 + replication.local_number, say, QUICK[tostring(replication.local_number)])
		end
	end)
	replication.left:connect(function(_, reason)
		hud.status("out of the session: " .. reason)
	end)
	replication:join(address)
end

local function server(port, plays)
	hud.status(`hosting on port {port}`)
	local players = {} -- by connection number
	local balls = {}

	local function spawn_player(number)
		local team = number % 2
		local entity = world:instantiate(if team == 0 then "res://prefabs/player_red.wprf" else "res://prefabs/player_blue.wprf")
		world:set_name(entity, "Player" .. number)
		local transform = world:get(entity, Transform)
		transform.Position = Vector3(if team == 0 then -5 else 5, field.ground, if number < 2 then 0 else 3)
		world:set(entity, Transform, transform)
		world:set(entity, Replicated, {})
		players[number] = entity
		return entity
	end

	local function spawn_ball(index)
		local entity = world:instantiate("res://prefabs/ball.wprf")
		world:set_name(entity, "Ball" .. index)
		local transform = world:get(entity, Transform)
		transform.Position = Vector3(0, 1.5, (index - 2) * 3)
		world:set(entity, Transform, transform)
		world:set(entity, Replicated, {})
		balls[index] = entity
	end

	replication:on("say", function(peer, text)
		if type(text) == "string" and #text <= 80 then
			local line = `Player {peer.number + 1}: {text}`
			hud.chat(line)
			replication:call_all("chat", line)
		end
	end, { from_clients = true })

	replication.joined:connect(function(peer)
		if peer.number > 3 then
			return -- four players; more watch
		end
		replication:set_owner(spawn_player(peer.number), peer)
		hud.status(`{#replication.connections} client(s)`)
	end)
	replication.left:connect(function(peer)
		if players[peer.number] then
			world:destroy(players[peer.number])
			players[peer.number] = nil
		end
		hud.status(`{#replication.connections} client(s)`)
	end)

	if replication:host(port) == 0 then
		hud.status("could not host on port " .. port)
		return
	end

	local score = world:instantiate("res://prefabs/score.wprf")
	world:set(score, Replicated, {})
	for index = 1, 3 do
		spawn_ball(index)
	end
	if plays then
		spawn_player(0) -- Owner 0: stepped with this program's input
	end

	-- Goals: only the server decides.
	task.spawn(function()
		while true do
			for index, ball in balls do
				local position = world:get(ball, Transform).Position
				if math.abs(position.x) > field.half_length + 0.6 or position.y < -3 then
					if position.y > -3 then
						local Score = world:component("ArenaScore")
						local points = world:get(score, Score)
						if position.x > 0 then
							world:set(score, Score, { red = points.red + 1 })
						else
							world:set(score, Score, { blue = points.blue + 1 })
						end
					end
					world:destroy(ball)
					spawn_ball(index)
				end
			end
			task.wait()
		end
	end)
end

local address = game.join_address()
if address then
	client(address)
else
	server(game.host_port() or PORT, not game.is_dedicated_server())
end
