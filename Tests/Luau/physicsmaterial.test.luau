--!strict
-- Physics materials (.wphy) as scripts use them: assets:load_physics_material over the fixture folder beside this file, BodyDesc.material and physics:get_surface.
local test = require("@engine/test")

-- Only in hosts that give the tests an asset library and the physics library (the runtime does; the scripting tests' host does not).
if assets == nil or PhysicsWorld == nil then
	return
end

local function crate(world: World, physics: any, desc: any): number
	local Transform = world:component("Transform")
	local entity = world:create_entity()
	world:set(entity, Transform, { Position = Vector3(0, 5, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
	desc.shape = PhysicsShape.box(Vector3(0.5, 0.5, 0.5))
	physics:add_body(entity, desc)
	return entity
end

test.describe("assets:load_physics_material", function()
	test.it("reads a material and lays its parent under it", function()
		local ice = assets:load_physics_material("res://physics/ice.wphy")
		test.expect(ice.friction).toBeNear(0.05, 1e-6)
		test.expect(ice.restitution).toBeNear(0.1, 1e-6)
		test.expect(ice.density).toBe(2400) -- from the parent
		test.expect(ice.surface).toBe("ice")
		local stone = assets:load_physics_material("res://physics/stone.wphy")
		test.expect(stone.restitution).toBe(0)
		test.expect(stone.surface).toBe("stone")
	end)

	test.it("takes a uid or a reference as well as a path", function()
		test.expect(assets:load_physics_material("uid://4k2m9x7q1w3zk").surface).toBe("stone")
		test.expect(assets:load_physics_material("res://old/place/stone.wphy|uid://4k2m9x7q1w3zk").surface).toBe("stone")
		test.expect(assets:load_physics_material(assets:ref_of("res://physics/stone.wphy")).density).toBe(2400)
	end)

	test.it("raises an error with the reason for what is not a material", function()
		test.expect(function()
			assets:load_physics_material("res://physics/broken.wphy")
		end).toThrow("friction")
		test.expect(function()
			assets:load_physics_material("res://physics/broken.wphy")
		end).toThrow("broken.wphy")
		test.expect(function()
			assets:load_physics_material("res://physics/nothing.wphy")
		end).toThrow("does not exist")
		test.expect(function()
			assets:load_physics_material("res://data/notes.txt")
		end).toThrow("not a physics material")
		test.expect(function()
			assets:load_physics_material("not|a|reference")
		end).toThrow()
	end)
end)

test.describe("a body with a material", function()
	test.it("takes its friction, restitution, density and surface", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local desc = BodyDesc.new()
		desc.material = assets:load_physics_material("res://physics/ice.wphy")
		test.expect(desc.friction).toBeNear(0.05, 1e-6)
		test.expect(desc.restitution).toBeNear(0.1, 1e-6)
		local entity = crate(world, physics, desc)
		test.expect(physics:get_surface(entity)).toBe("ice")
		test.expect(physics:get_mass(entity)).toBeNear(2400, 1) -- 1 m³ of 2400 kg/m³
	end)

	test.it("lets a value set on the description win", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local desc = BodyDesc.new()
		desc.material = assets:load_physics_material("res://physics/ice.wphy")
		desc.friction = 0.7
		desc.density = 500
		test.expect(desc.friction).toBeNear(0.7, 1e-6)
		local entity = crate(world, physics, desc)
		test.expect(physics:get_mass(entity)).toBeNear(500, 1)
		test.expect(physics:get_surface(entity)).toBe("ice")
	end)

	test.it("has no surface without a material", function()
		local world = test.world()
		local physics = PhysicsWorld.create(world)
		local entity = crate(world, physics, BodyDesc.new())
		test.expect(physics:get_surface(entity)).toBe("")
	end)
end)
