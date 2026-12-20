-- The ECS from a script: components, views, queries and systems.
local test = require("@engine/test")

test.describe("components", function()
	test.it("are defined by name and hold their fields", function()
		local world = test.world()
		local Position = world:component("Position", { value = "vec3", on = "bool" })
		local entity = world:create_entity("hero")
		world:set(entity, Position, { value = Vector3(1, 2, 3), on = true })

		local position = world:get(entity, Position)
		test.expect(position.value).toBe(Vector3(1, 2, 3))
		test.expect(position.on).toBe(true)
		test.expect(world:lookup("hero")).toBe(entity)
		test.expect(world:component("Position")).toBe(Position)
	end)

	test.it("reject a field that is not there", function()
		local world = test.world()
		local Position = world:component("Position", { value = "vec3" })
		test.expect(function()
			world:set(world:create_entity(), Position, { nope = 1 })
		end).toThrow("'nope' is not a field of Position")
	end)

	test.it("are tags when they have no fields", function()
		local world = test.world()
		local Frozen = world:component("Frozen", {})
		local entity = world:create_entity()
		test.expect(world:has(entity, Frozen)).toBe(false)
		world:set(entity, Frozen)
		test.expect(world:has(entity, Frozen)).toBe(true)
		world:remove(entity, Frozen)
		test.expect(world:has(entity, Frozen)).toBe(false)
	end)
end)

test.describe("each", function()
	test.it("gives views that write in place", function()
		local world = test.world()
		local Counter = world:component("Counter", { n = "i32" })
		local entities = {}
		for i = 1, 3 do
			entities[i] = world:create_entity()
			world:set(entities[i], Counter, { n = i })
		end

		local visited = 0
		world:each({ Counter }, function(_, counter)
			visited += 1
			counter.n *= 10
		end)

		test.expect(visited).toBe(3)
		test.expect(world:get(entities[2], Counter).n).toBe(20)
	end)

	test.it("can leave out a component", function()
		local world = test.world()
		local Counter = world:component("Counter", { n = "i32" })
		local Frozen = world:component("Frozen", {})
		for i = 1, 4 do
			local entity = world:create_entity()
			world:set(entity, Counter, { n = i })
			if i > 1 then
				world:set(entity, Frozen)
			end
		end

		test.expect(world:count({ Counter })).toBe(4)
		test.expect(world:count({ Counter, { Frozen, "not" } })).toBe(1)
	end)

	test.it("does not let a view outlive its call", function()
		local world = test.world()
		local Counter = world:component("Counter", { n = "i32" })
		world:set(world:create_entity(), Counter, { n = 1 })
		local kept
		world:each({ Counter }, function(_, counter)
			kept = counter
		end)
		test.expect(function()
			return kept.n
		end).toThrow("only valid during the call")
	end)
end)

test.describe("systems", function()
	test.it("run in their phases", function()
		local world = test.world()
		local Marker = world:component("Marker", {})
		world:set(world:create_entity(), Marker)
		local order = {}
		world:system("Late", { Marker }, function()
			table.insert(order, "late")
		end, "post_update")
		world:system("Main", { Marker }, function()
			table.insert(order, "main")
		end)
		world:system("Early", { Marker }, function()
			table.insert(order, "early")
		end, "pre_update")

		test.frames(1)

		test.expect(order).toEqual({ "early", "main", "late" })
	end)

	test.it("see the time step", function()
		local world = test.world()
		local Clock = world:component("Clock", { t = "f64" })
		local entity = world:create_entity()
		world:set(entity, Clock, { t = 0 })
		world:system("Tick", { Clock }, function(_, clock)
			clock.t += world.delta_time
		end)

		test.frames(60)

		test.expect(world:get(entity, Clock).t).toBeNear(1, 1e-3)
	end)
end)

test.describe("scenes", function()
	test.it("are saved as text and loaded again, with the hierarchy, components and a reference between entities", function()
		local world = test.world()
		local Health = world:component("Health", { current = "i32", max = "i32" })
		local Link = world:component("Link", { target = "entity" })
		local Frozen = world:component("Frozen", {})
		local root = world:create_entity("root")
		local child = world:create_entity("child", root)
		world:set(root, Health, { current = 7, max = 9 })
		world:set(child, Link, { target = root })
		world:add(child, Frozen)

		local text = world:save_scene()
		test.expect(type(text)).toBe("string")
		world:destroy(child)
		world:destroy(root)
		test.expect(#world:roots()).toBe(0)

		local loaded = world:load_scene(text)
		test.expect(#loaded).toBe(2)
		local root2 = world:lookup("root")
		local child2 = world:lookup("root.child")
		test.expect(world:get(root2, Health).current).toBe(7)
		test.expect(world:get(child2, Link).target).toBe(root2)
		test.expect(world:has(child2, Frozen)).toBe(true)
		test.expect(world:children(root2)[1]).toBe(child2)
		test.expect(world:get_parent(child2)).toBe(root2)
	end)

	test.it("lists children in their order and reorders them", function()
		local world = test.world()
		local root = world:create_entity("root")
		local a = world:create_entity("a", root)
		local b = world:create_entity("b", root)
		local c = world:create_entity("c", root)
		test.expect(world:children(root)[1]).toBe(a)
		test.expect(world:get_sibling_index(c)).toBe(2)

		world:set_sibling_index(c, 0)
		local order = world:children(root)
		test.expect(order[1]).toBe(c)
		test.expect(order[2]).toBe(a)
		test.expect(order[3]).toBe(b)
		test.expect(world:get_sibling_index(b)).toBe(2)

		local d = world:create_entity("d", root)   -- made later: last
		test.expect(world:children(root)[4]).toBe(d)
		world:set_sibling_index(a, 99)             -- past the end: last
		test.expect(world:children(root)[4]).toBe(a)

		local names = {}
		for _, child in world:children(root) do
			table.insert(names, world:get_name(child))
		end
		test.expect(table.concat(names, ",")).toBe("c,b,d,a")
	end)

	test.it("make a root of an entity made with a nil parent", function()
		local world = test.world()
		local a = world:create_entity("a", nil)
		local b = world:create_entity(nil, nil)
		test.expect(world:get_parent(a)).toBeNil()
		test.expect(world:get_parent(b)).toBeNil()
		test.expect(world:children(a)).toEqual({})
		test.expect(#world:roots()).toBe(2)
		test.expect(world:create_unique_entity("a", nil)).never.toBe(a)
	end)

	test.it("say nothing for the parent of a root and the parent of a child", function()
		local world = test.world()
		local root = world:create_entity("root")
		local child = world:create_entity("child", root)
		test.expect(world:get_parent(root)).toBeNil()
		test.expect(world:get_parent(child)).toBe(root)
	end)

	test.it("are moved under another parent, or made roots again", function()
		local world = test.world()
		local a = world:create_entity("a")
		local b = world:create_entity("b")
		local child = world:create_entity("child", a)
		local other = world:create_entity("other", a)

		world:set_parent(child, b)
		test.expect(world:get_parent(child)).toBe(b)
		test.expect(world:children(b)[1]).toBe(child)
		test.expect(world:children(a)[1]).toBe(other)
		test.expect(#world:children(a)).toBe(1)
		test.expect(world:lookup("b.child")).toBe(child)

		world:set_parent(child, nil)
		test.expect(world:get_parent(child)).toBeNil()
		test.expect(#world:children(b)).toBe(0)
		test.expect(world:roots()[3]).toBe(child)   -- a root made last: after a and b
	end)

	test.it("put a moved entity last among its new siblings, and keep names unique there", function()
		local world = test.world()
		local a = world:create_entity("a")
		local b = world:create_entity("b")
		local x1 = world:create_entity("x", a)
		local y = world:create_entity("y", b)
		local x2 = world:create_entity("x", b)
		local z = world:create_entity("z", b)

		world:set_parent(x1, b)   -- b has an "x" already
		test.expect(world:get_name(x1)).toBe("x 2")
		test.expect(world:get_name(x2)).toBe("x")
		local order = world:children(b)
		test.expect(#order).toBe(4)
		test.expect(order[1]).toBe(y)
		test.expect(order[2]).toBe(x2)
		test.expect(order[3]).toBe(z)
		test.expect(order[4]).toBe(x1)
		test.expect(world:get_sibling_index(x1)).toBe(3)
		test.expect(#world:children(a)).toBe(0)
	end)

	test.it("reject a parent that would make a cycle", function()
		local world = test.world()
		local a = world:create_entity("a")
		local b = world:create_entity("b", a)
		local c = world:create_entity("c", b)
		test.expect(function() world:set_parent(a, c) end).toThrow("cycle")
		test.expect(function() world:set_parent(a, a) end).toThrow("cycle")
		test.expect(function() world:set_parent(a, b) end).toThrow("cycle")
		test.expect(world:get_parent(a)).toBeNil()
		test.expect(world:get_parent(b)).toBe(a)
	end)

	test.it("reject a parent change for an entity that is gone", function()
		local world = test.world()
		local a = world:create_entity("a")
		local gone = world:create_entity("gone")
		world:destroy(gone)
		test.expect(function() world:set_parent(gone, a) end).toThrow("not a live entity")
		test.expect(function() world:set_parent(a, gone) end).toThrow("not a live entity")
		test.expect(function() world:create_entity("c", gone) end).toThrow("not a live entity")
	end)

	test.it("keep the local transform when moved, or the world one when asked", function()
		local world = test.world()
		local Transform = world:component("Transform")
		local function place(entity, position)
			world:set(entity, Transform, { Position = position, Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
		end
		local a = world:create_entity("a")
		local b = world:create_entity("b")
		local keeps = world:create_entity("keeps", a)
		local stays = world:create_entity("stays", a)
		place(a, Vector3(10, 0, 0))
		place(b, Vector3(0, 100, 0))
		place(keeps, Vector3(1, 2, 3))
		place(stays, Vector3(1, 2, 3))

		world:set_parent(keeps, b)
		test.expect(world:get(keeps, Transform).Position).toBe(Vector3(1, 2, 3))

		world:set_parent(stays, b, true)   -- was at (11, 2, 3) in the world: (11, -98, 3) under b
		test.expect(world:get(stays, Transform).Position).toBe(Vector3(11, -98, 3))
	end)

	test.it("walk and rebuild a hierarchy from a script", function()
		local world = test.world()
		local root = world:create_entity("root")
		for i = 1, 3 do
			world:create_entity("n" .. i, root)
		end
		local names = {}
		for _, child in world:children(root) do
			table.insert(names, world:get_name(child))
		end
		test.expect(table.concat(names, ",")).toBe("n1,n2,n3")

		local holder = world:create_entity("holder")
		for _, child in world:children(root) do
			world:set_parent(child, holder)
		end
		test.expect(#world:children(root)).toBe(0)
		local moved = {}
		for _, child in world:children(holder) do
			table.insert(moved, world:get_name(child))
		end
		test.expect(table.concat(moved, ",")).toBe("n1,n2,n3")
	end)

	test.it("give an existing entity back when create_entity gets a name a sibling has", function()
		local world = test.world()
		local root = world:create_entity("root")
		local lamp = world:create_entity("lamp", root)
		test.expect(world:create_entity("lamp", root)).toBe(lamp)
		test.expect(#world:children(root)).toBe(1)
	end)

	test.it("always make a new entity with create_unique_entity, with a free name", function()
		local world = test.world()
		local root = world:create_entity("root")
		local lamp = world:create_entity("lamp", root)
		local second = world:create_unique_entity("lamp", root)
		local third = world:create_unique_entity("lamp", root)
		test.expect(second).never.toBe(lamp)
		test.expect(world:get_name(second)).toBe("lamp 2")
		test.expect(world:get_name(third)).toBe("lamp 3")
		test.expect(world:get_parent(second)).toBe(root)
		test.expect(world:children(root)[3]).toBe(third)

		local free = world:create_unique_entity("free", root)
		test.expect(world:get_name(free)).toBe("free")
		local top = world:create_unique_entity("root")
		test.expect(world:get_name(top)).toBe("root 2")
		local anonymous = world:create_unique_entity()
		test.expect(world:get_name(anonymous)).toBeNil()
	end)

	test.it("find a child by name", function()
		local world = test.world()
		local root = world:create_entity("root")
		local lamp = world:create_entity("lamp", root)
		local top = world:create_entity("lamp")
		test.expect(world:find_child(root, "lamp")).toBe(lamp)
		test.expect(world:find_child(nil, "lamp")).toBe(top)
		test.expect(world:find_child(root, "nope")).toBeNil()
		test.expect(world:find_child(lamp, "lamp")).toBeNil()
		test.expect(world:find_child(nil, "Transform")).toBeNil()   -- the engine's own entities are not found
	end)

	test.it("reject text that is not a scene", function()
		local world = test.world()
		test.expect(function() world:load_scene("not a scene") end).toThrow("not valid XML")
		test.expect(function() world:load_scene("<Level version=\"1\"/>") end).toThrow("Scene")
	end)
end)
