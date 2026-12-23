--!strict
-- Five walkers on a navigation mesh baked from the walls and the floor, drawn with navigation.debug_draw: the mesh in blue, each agent's cylinder, its velocity (green arrow) and its path (magenta).
local stage = require("../stage")
local NavMeshVolume = world:component("NavMeshVolume")
local NavAgent = world:component("NavAgent")

stage.set(Vector3(0.6, 12, 8.4), Vector3(0.6, 0, 0.3), 38)
-- Walls: two long ones with a gap each, and a short one between them.
stage.fixed("wall back", "cube", "grey", Vector3(0, 0.6, -5), Vector3(14, 1.2, 0.4))
stage.fixed("wall front", "cube", "grey", Vector3(0, 0.6, 5), Vector3(14, 1.2, 0.4))
stage.fixed("wall left", "cube", "grey", Vector3(-7, 0.6, 0), Vector3(0.4, 1.2, 10.4))
stage.fixed("wall right", "cube", "grey", Vector3(7, 0.6, 0), Vector3(0.4, 1.2, 10.4))
stage.fixed("block 1", "cube", "blue", Vector3(-2.2, 0.6, -1.2), Vector3(0.6, 1.2, 5))
stage.fixed("block 2", "cube", "blue", Vector3(2.2, 0.6, 1.2), Vector3(0.6, 1.2, 5))
stage.fixed("block 3", "cube", "orange", Vector3(4.5, 0.6, -2.5), Vector3(2, 1.2, 2))
local volume = stage.place("navigation", Vector3(0, 1.5, 0))
world:set(volume, NavMeshVolume, { Size = Vector3(13.4, 4, 9.4), BakeOnStart = true, AgentRadius = 0.4, AgentHeight = 1.7 })

local colors = { "orange", "blue", "green", "white", "orange" }
local starts = { Vector3(-5.5, 0, -3.5), Vector3(-5.5, 0, 3.5), Vector3(0, 0, -3.5), Vector3(5.5, 0, 3.5), Vector3(5.5, 0, 0) }
local walkers: { number } = {}
for i, start in starts do
	local agent = stage.place("walker " .. i, start)
	world:set(agent, NavAgent, { Radius = 0.4, Height = 1.7, MaxSpeed = 2.2 })
	local body = stage.shape("body " .. i, "cylinder", colors[i], Vector3(0, 0.85, 0), Vector3(0.8, 1.7, 0.8))
	world:set_parent(body, agent)
	table.insert(walkers, agent)
end

navigation:seed(7)
navigation.debug_draw = true
local function go(agent: number)
	local here = world:get(agent, world:component("Transform")).Position
	local point = navigation:random_point(here, 16)
	if point then
		navigation:set_destination(agent, point)
	end
end
navigation.arrived:connect(go)
task.spawn(function()
	task.wait(1.0) -- the mesh is baked in the first frames
	for _, agent in walkers do
		go(agent)
	end
end)
return true
