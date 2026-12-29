--!strict
-- Navigation as scripts see it: a volume baked from the physics world, then paths, points and rays on its mesh.
local test = require("@engine/test")

-- Only in hosts that have the navigation library (the runtime does; the scripting tests' host does not).
if NavigationSystem == nil then
	return
end

local STEP = 1 / 64

local function setup(): (World, any, any, any)
	local world = test.world()
	local physics = PhysicsWorld.create(world)
	local navigation = NavigationSystem.create(world, physics)
	local Transform = world:component("Transform")
	return world, physics, navigation, Transform
end

local function place(world: World, Transform: any, position: vector, name: string?): number
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	return entity
end

local function wall(world: World, physics: any, Transform: any, position: vector, half: vector, name: string)
	local entity = place(world, Transform, position, name)
	local desc = BodyDesc.new()
	desc.shape = PhysicsShape.box(half)
	desc.motion = "static"
	physics:add_body(entity, desc)
end

local function frame(world: World, physics: any, navigation: any)
	physics:update(STEP)
	navigation:update(STEP) -- agents write their Transform, the transform system composes it in the same frame
	world:progress(STEP)
end

-- A 40 by 40 floor with a wall across the middle that ends 3 metres short of z = 3, and a volume of 24 by 8 by 24 above it.
local function level(): (World, any, any, number)
	local world, physics, navigation, Transform = setup()
	wall(world, physics, Transform, Vector3(0, -0.5, 0), Vector3(20, 0.5, 20), "floor")
	wall(world, physics, Transform, Vector3(0, 1, -2), Vector3(0.5, 1, 5), "wall")
	local volume = place(world, Transform, Vector3(0, 3, 0), "nav")
	world:set(volume, world:component("NavMeshVolume"), { Size = Vector3(24, 8, 24) })
	frame(world, physics, navigation)
	return world, physics, navigation, volume
end

local function bake(world: World, physics: any, navigation: any, volume: number)
	local done = false
	navigation.baked:connect(function()
		done = true
	end)
	navigation:bake(volume)
	local deadline = os.clock() + 120 -- a wall-clock limit, not a frame count: a slow machine bakes slowly
	while os.clock() < deadline do
		frame(world, physics, navigation)
		if done then
			return
		end
		local until_ = os.clock() + 0.002 -- the bake runs on worker threads: give them the time
		while os.clock() < until_ do
		end
	end
	error("the bake did not finish")
end

test.describe("a baked volume", function()
	test.it("has no mesh until it is baked", function()
		local _, _, navigation, volume = level()
		test.expect(navigation:is_ready(volume)).toBe(false)
		local path = navigation:find_path(Vector3(-8, 0, 0), Vector3(8, 0, 0))
		test.expect(#path).toBe(0)
	end)

	test.it("finds a path round the wall", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		test.expect(navigation:is_ready(volume)).toBe(true)
		local path, partial = navigation:find_path(Vector3(-8, 0, 0), Vector3(8, 0, 0))
		test.expect(partial).toBe(false)
		test.expect(#path >= 3).toBe(true)
		test.expect(navigation:is_reachable(Vector3(-8, 0, 0), Vector3(8, 0, 0))).toBe(true)
		test.expect(navigation:is_reachable(Vector3(-8, 0, 0), Vector3(80, 0, 0))).toBe(false)
	end)

	test.it("snaps points to the mesh and casts rays along it", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local near = navigation:nearest_point(Vector3(3, 1, 3))
		test.expect(near ~= nil).toBe(true)
		test.expect(navigation:nearest_point(Vector3(3, 40, 3))).toBe(nil)
		local hit = navigation:raycast(Vector3(-8, 0, 0), Vector3(8, 0, 0))
		test.expect(hit).toBe(true)
		local clear = navigation:raycast(Vector3(-8, 0, 8), Vector3(8, 0, 8))
		test.expect(clear).toBe(false)
	end)

	test.it("gives the same random points for the same seed", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		navigation:seed(11)
		local a = navigation:random_point()
		local b = navigation:random_point(Vector3(-6, 0, 6), 3)
		navigation:seed(11)
		test.expect(navigation:random_point()).toBe(a)
		test.expect(navigation:random_point(Vector3(-6, 0, 6), 3)).toBe(b)
	end)

	test.it("refuses an area that cannot be excluded", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		test.expect(function()
			navigation:find_path(Vector3(-8, 0, 0), Vector3(8, 0, 0), nil, { exclude = { 16 } })
		end).toThrow("from 1 to 15")
	end)
end)

local function agent(world: World, position: vector, name: string): number
	local entity = place(world, world:component("Transform"), position, name)
	world:set(entity, world:component("NavAgent"), {})
	return entity
end

local function position(world: World, entity: number): vector
	return world:get(entity, world:component("Transform")).Position
end

test.describe("agents", function()
	test.it("walks to a destination round the wall and says when it arrived", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local walker = agent(world, Vector3(-8, 0, 0), "walker")
		local arrivals = 0
		local arrived_entity = nil
		navigation.arrived:connect(function(entity)
			arrivals += 1
			arrived_entity = entity
		end)

		test.expect(navigation:has_arrived(walker)).toBe(false)
		test.expect(navigation:set_destination(walker, Vector3(8, 0, 0))).toBe(true)
		local deadline = os.clock() + 120
		for _ = 1, 64 * 60 do
			frame(world, physics, navigation)
			if arrivals > 0 or os.clock() > deadline then
				break
			end
		end
		test.expect(arrivals).toBe(1)
		test.expect(arrived_entity).toBe(walker)
		test.expect(navigation:has_arrived(walker)).toBe(true)
		local at = position(world, walker)
		test.expect(math.abs(at.x - 8) < 0.5).toBe(true)
		test.expect(math.abs(at.z) < 0.5).toBe(true)
		for _ = 1, 64 do
			frame(world, physics, navigation)
		end
		test.expect(arrivals).toBe(1)
	end)

	test.it("stops where it is and reports its velocity", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local walker = agent(world, Vector3(-8, 0, 8), "walker")
		test.expect(navigation:set_destination(walker, Vector3(8, 0, 8))).toBe(true)
		for _ = 1, 64 do
			frame(world, physics, navigation)
		end
		local velocity = navigation:get_velocity(walker)
		test.expect(velocity.x > 0.5).toBe(true)
		navigation:stop(walker)
		for _ = 1, 128 do
			frame(world, physics, navigation)
		end
		local stopped = navigation:get_velocity(walker)
		test.expect(stopped.x * stopped.x + stopped.z * stopped.z < 0.01).toBe(true)
		local at = position(world, walker)
		test.expect(at.x > -8 and at.x < 8).toBe(true)
		test.expect(navigation:has_arrived(walker)).toBe(false)
	end)

	test.it("is refused a destination off the mesh", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local walker = agent(world, Vector3(-8, 0, 8), "walker")
		test.expect(navigation:set_destination(walker, Vector3(80, 0, 0))).toBe(false)
	end)

	test.it("needs a NavAgent", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local plain = place(world, world:component("Transform"), Vector3(-8, 0, 8), "plain")
		test.expect(function()
			navigation:set_destination(plain, Vector3(8, 0, 8))
		end).toThrow("NavAgent")
	end)
end)

test.describe("a navigation link", function()
	-- A way through the wall of the level, whose end is an entity of its own.
	local function door(world: World, motion: number): (number, number, any)
		local Transform, NavLink = world:component("Transform"), world:component("NavLink")
		local target = place(world, Transform, Vector3(2, 0, -2), "other side")
		local link = place(world, Transform, Vector3(-2, 0, -2), "door")
		world:set(link, NavLink, { Target = target, Motion = motion })
		return link, target, NavLink
	end

	local function length(path: { vector }): number
		local sum = 0
		for i = 2, #path do
			sum += vector.magnitude(path[i] - path[i - 1])
		end
		return sum
	end

	test.it("is a way for paths at once, until it is switched off", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local from, to = Vector3(-6, 0, -2), Vector3(6, 0, -2)
		local round = length(navigation:find_path(from, to))
		local link, target, NavLink = door(world, 0)
		frame(world, physics, navigation)
		test.expect(navigation:is_link_connected(link)).toBe(true)
		test.expect(length(navigation:find_path(from, to)) < round - 1).toBe(true)

		world:set(link, NavLink, { Target = target, Disabled = true })
		frame(world, physics, navigation)
		test.expect(navigation:is_link_connected(link)).toBe(false)
		test.expect(math.abs(length(navigation:find_path(from, to)) - round) < 0.01).toBe(true)
	end)

	test.it("is crossed by a script when its motion is manual", function()
		local world, physics, navigation, volume = level()
		bake(world, physics, navigation, volume)
		local link = door(world, 2)
		local walker = agent(world, Vector3(-6, 0, -2), "walker")
		local started, ended = 0, 0
		navigation.link_started:connect(function(who, which)
			started += 1
			test.expect(who).toBe(walker)
			test.expect(which).toBe(link)
			test.expect(navigation:get_link(walker)).toBe(link)
		end)
		navigation.link_ended:connect(function()
			ended += 1
		end)
		frame(world, physics, navigation)
		test.expect(navigation:finish_link(walker)).toBe(false)
		test.expect(navigation:set_destination(walker, Vector3(6, 0, -2))).toBe(true)
		for _ = 1, 64 * 10 do
			frame(world, physics, navigation)
			if started > 0 then
				break
			end
		end
		test.expect(started).toBe(1)

		-- It waits where the link starts, for as long as the script takes.
		for _ = 1, 64 do
			frame(world, physics, navigation)
		end
		test.expect(position(world, walker).x < -1).toBe(true)
		test.expect(ended).toBe(0)
		test.expect(navigation:finish_link(walker)).toBe(true)
		for _ = 1, 64 * 10 do
			frame(world, physics, navigation)
			if navigation:has_arrived(walker) then
				break
			end
		end
		test.expect(ended).toBe(1)
		test.expect(position(world, walker).x > 5).toBe(true)
	end)
end)
