--!strict
-- The Rigidbody and Collider components as scripts use them: set, read back, zero for what is left out, and the bodies they make.
local test = require("@engine/test")

-- Only in hosts that have the physics library (the runtime does; the scripting tests' host does not).
if PhysicsWorld == nil then
	return
end

local STEP = 1 / 64

local function run(world: World, physics: any, seconds: number)
	for _ = 1, math.floor(seconds / STEP) do
		physics:update(STEP)
		world:progress(STEP)
	end
end

local function place(world: World, position: vector, name: string?): number
	local Transform = world:component("Transform")
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	return entity
end

test.describe("the Rigidbody and Collider components", function()
	test.it("hold what a script sets and zero for what it leaves out", function()
		local world = test.world()
		local Collider = world:component("Collider")
		local Rigidbody = world:component("Rigidbody")
		local entity = world:create_entity("thing")
		-- Enums are numbers here: shapes 0 box, 1 sphere, 2 capsule, 3 cylinder, 4 model; axis flags 1 x, 2 y, 4 z.
		world:set(entity, Collider, { Shape = 2, Radius = 0.25, IsTrigger = true, Layer = 3 })
		world:set(entity, Rigidbody, { Mass = 12, LockRotation = 5, NeverSleep = true })
		local collider = world:get(entity, Collider)
		test.expect(collider.Shape).toBe(2)
		test.expect(collider.Radius).toBe(0.25)
		test.expect(collider.IsTrigger).toBe(true)
		test.expect(collider.Layer).toBe(3)
		test.expect(collider.Height).toBe(0) -- left out: 0, which is fitted to the model, or the default height
		test.expect(collider.Mask).toBe(0) -- 0: every layer
		local rigidbody = world:get(entity, Rigidbody)
		test.expect(rigidbody.Mass).toBe(12)
		test.expect(rigidbody.Motion).toBe(0) -- dynamic
		test.expect(rigidbody.GravityScale).toBe(0) -- 0 is normal gravity
		test.expect(rigidbody.LockRotation).toBe(5)
		test.expect(rigidbody.NeverSleep).toBe(true)
	end)

	test.it("make bodies that fall, rest and are pushed by scripts", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local Collider = world:component("Collider")
		local Rigidbody = world:component("Rigidbody")
		local ground = place(world, Vector3(0, -1, 0), "ground")
		world:set(ground, Collider, { Size = Vector3(100, 2, 100) })
		local box = place(world, Vector3(0, 3, 0), "box")
		world:set(box, Collider, { Size = Vector3(1, 1, 1) })
		world:set(box, Rigidbody, {})
		test.expect(physics.authored_body_count).toBe(0) -- bodies appear when the world runs
		run(world, physics, 3)
		test.expect(physics.authored_body_count).toBe(2)
		test.expect(physics:has_body(box)).toBe(true)
		test.expect(physics:get_mass(box)).toBeNear(1000, 1)
		local Transform = world:component("Transform")
		test.expect((world:get(box, Transform).Position :: vector).y).toBeNear(0.5, 0.05)
		physics:add_impulse(box, Vector3(500, 0, 0))
		test.expect(physics:get_linear_velocity(box).x).toBeNear(0.5, 0.01)
	end)

	test.it("are set and their bodies made at once with sync_components", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local Collider = world:component("Collider")
		local Rigidbody = world:component("Rigidbody")
		local ball = place(world, Vector3(0, 5, 0), "ball")
		world:set(ball, Collider, { Shape = 1, Radius = 0.5 })
		world:set(ball, Rigidbody, { Mass = 2 })
		physics:sync_components()
		test.expect(physics:has_body(ball)).toBe(true)
		test.expect(physics:get_mass(ball)).toBeNear(2, 0.01)
		world:remove(ball, Collider)
		physics:sync_components()
		test.expect(physics:has_body(ball)).toBe(false)
	end)

	test.it("leave a body a script made alone", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local Collider = world:component("Collider")
		local entity = place(world, Vector3(0, 5, 0), "mine")
		local desc = BodyDesc.new()
		desc.shape = PhysicsShape.sphere(1)
		desc.motion = "static"
		physics:add_body(entity, desc)
		world:set(entity, Collider, { Size = Vector3(1, 1, 1) })
		physics:sync_components()
		test.expect(physics.authored_body_count).toBe(0)
		test.expect(physics.body_count).toBe(1)
	end)

	test.it("lock axes in a body made by a script too", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local entity = place(world, Vector3(0, 5, 0), "flat")
		local desc = BodyDesc.new()
		desc.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
		desc.lock_position = { "x", "z" }
		desc.linear_velocity = Vector3(2, 0, 2)
		physics:add_body(entity, desc)
		run(world, physics, 0.5)
		local Transform = world:component("Transform")
		local position = world:get(entity, Transform).Position :: vector
		test.expect(position.x).toBeNear(0, 0.001)
		test.expect(position.z).toBeNear(0, 0.001)
		test.expect(position.y < 5).toBe(true)
	end)
end)
