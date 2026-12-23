--!strict
-- The Joint component as scripts use it: fields, the state of a joint (physics:get_joint_state) and the joint_broken signal.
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

local function place(world: World, position: vector, name: string): number
	local Transform = world:component("Transform")
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	return entity
end

test.describe("the Joint component", function()
	test.it("holds what a script sets and zero for what it leaves out", function()
		local world = test.world()
		local Joint = world:component("Joint")
		local entity = world:create_entity("door")
		-- Enums are numbers here: kinds 0 fixed, 1 point, 2 hinge, 3 slider, 4 distance, 5 cone, 6 swing twist, 7 six dof.
		world:set(entity, Joint, { Kind = 2, Axis = Vector3(0, 1, 0), UpperLimit = 90, BreakForce = 500 })
		local joint = world:get(entity, Joint)
		test.expect(joint.Kind).toBe(2)
		test.expect(joint.UpperLimit).toBe(90)
		test.expect(joint.LowerLimit).toBe(0)
		test.expect(joint.BreakForce).toBe(500)
		test.expect(joint.Broken).toBe(false)
		test.expect(joint.CollideConnected).toBe(false)
		test.expect(joint.MotorMode).toBe(0)
	end)

	test.it("makes a joint whose state a script reads, and says when it broke", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local Collider = world:component("Collider")
		local Rigidbody = world:component("Rigidbody")
		local Joint = world:component("Joint")
		local post = place(world, Vector3(0, 1, 0), "post")
		world:set(post, Collider, { Size = Vector3(0.2, 3, 0.2) })
		local door = place(world, Vector3(0.5, 1, 0), "door")
		world:set(door, Collider, { Size = Vector3(1, 2, 0.1) })
		world:set(door, Rigidbody, { Mass = 20 })
		world:set(door, Joint, {
			Kind = 2,
			Anchor = Vector3(-0.5, 0, 0),
			Axis = Vector3(0, 1, 0),
			Connected = post,
			MotorMode = 2,
			MotorTarget = 30,
		})
		test.expect(physics:get_joint_state(door)).toBe(nil) -- nothing is made before the world runs

		run(world, physics, 3)

		local state = physics:get_joint_state(door)
		test.expect(state ~= nil).toBe(true)
		local s = state :: any
		test.expect(s.kind).toBe("hinge")
		test.expect(s.angle).toBeNear(30, 1)
		test.expect(s.broken).toBe(false)
		test.expect(s.position).toBe(nil)

		local weight = place(world, Vector3(5, 5, 0), "weight")
		world:set(weight, Collider, { Size = Vector3(0.5, 0.5, 0.5) })
		world:set(weight, Rigidbody, { Mass = 50 })
		world:set(weight, Joint, { Kind = 1, Anchor = Vector3(0, 0.25, 0), BreakForce = 300 })
		local broken = {}
		physics.joint_broken:connect(function(entity: number)
			table.insert(broken, entity)
		end)

		run(world, physics, 2)

		test.expect(#broken).toBe(1)
		test.expect(broken[1]).toBe(weight)
		test.expect(world:get(weight, Joint).Broken).toBe(true)
		local after = physics:get_joint_state(weight) :: any
		test.expect(after.broken).toBe(true)

		world:set(weight, Joint, { Kind = 1, Anchor = Vector3(0, 0.25, 0), BreakForce = 0, Broken = false })
		run(world, physics, 1)
		test.expect(#broken).toBe(1)
	end)
end)
