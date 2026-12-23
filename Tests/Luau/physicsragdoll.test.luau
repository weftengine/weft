--!strict
-- The Ragdoll component and the ragdoll calls of the physics world as scripts use them.
local test = require("@engine/test")

-- Only in hosts that have the physics library (the runtime does; the scripting tests' host does not).
if PhysicsWorld == nil then
	return
end

test.describe("the Ragdoll component", function()
	test.it("holds what a script sets and zero for what it leaves out", function()
		local world = test.world()
		local Ragdoll = world:component("Ragdoll")
		local entity = world:create_entity("person")
		-- Modes are numbers here: 0 off, 1 simulated, 2 powered.
		world:set(entity, Ragdoll, { Mode = 2, Strength = 0.8, Hitboxes = true })
		local ragdoll = world:get(entity, Ragdoll)
		test.expect(ragdoll.Mode).toBe(2)
		test.expect(ragdoll.Hitboxes).toBe(true)
		test.expect(ragdoll.BlendTime).toBe(0)
		test.expect(ragdoll.Layer).toBe(0)
	end)
end)

test.describe("physics:ragdoll", function()
	test.it("refuses a mode it does not know and has nothing to do for an entity without a ragdoll", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local entity = world:create_entity("person")
		test.expect(function()
			physics:ragdoll(entity, "floppy")
		end).toThrow("ragdoll mode")
		test.expect(physics:apply_ragdoll_impulse(entity, "Head", Vector3(0, 0, 1))).toBe(false)
		test.expect(physics:get_ragdoll_part(entity, "Head") == nil).toBe(true)
	end)
end)
