--!strict
-- What a behaviour costs against a system: the same work (move an entity along x) for COUNT entities, done by a behaviour's on_update per entity or by one system.
-- Run it once per mode (edit MODE), by hand, in a release build of the runtime:
--   Bin/publish/runtime/Weft.Runtime --run Samples/Benchmarks/behaviours.luau --frames 300 --headless
-- It prints the average time of the on_update phase per frame. Not a test: CI does not run it.
local MODE: "behaviour" | "system" = "behaviour"
local COUNT = 10000
local FRAMES = 300
local WARMUP = 60

local Transform = world:component("Transform")
local Speed = world:component("BenchSpeed", { value = "f32" })

local function place(entity: number)
	world:set(entity, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
end

if MODE == "behaviour" then
	local mover = require("./bench_mover")
	for _ = 1, COUNT do
		local entity = world:create_entity()
		place(entity)
		world:add_behaviour(entity, mover)
	end
else
	world:system("BenchMove", { Transform, Speed }, function(_, transform: any, speed: any)
		transform.Position += Vector3(speed.value * world.delta_time, 0, 0)
	end, "on_update")
	for _ = 1, COUNT do
		local entity = world:create_entity()
		place(entity)
		world:set(entity, Speed, { value = 1 })
	end
end

-- The phase is timed from the one before it to the one after it, by a system over one tagged entity in each.
local Tap = world:component("BenchTap", {})
world:add(world:create_entity(), Tap)
local started = 0
local total = 0
local counted = 0
world:system("BenchStart", { Tap }, function()
	started = os.clock()
end, "pre_update")
world:system("BenchStop", { Tap }, function()
	if world.frame > WARMUP then
		total += os.clock() - started
		counted += 1
		if counted == FRAMES - WARMUP then
			print(`{MODE}: {COUNT} entities, {total / counted * 1000} ms per frame in on_update`)
		end
	end
end, "post_update")
