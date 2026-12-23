--!strict
-- A six-DOF joint: movement along X is limited to -1.2 to 1.2 m (the yellow line), turning about Y is free, the other four are fixed. A force pushes the disc along the rail and a torque spins it.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.3, 2.2, 4.6), Vector3(0, 0.6, 0), 42)
gizmos.size(0.9)
local rail = stage.fixed("rail", "cube", "grey", Vector3(0, 0.15, 0), Vector3(3.8, 0.1, 0.5))
stage.fixed("post left", "cube", "grey", Vector3(-1.9, 0.1, 0), Vector3(0.2, 0.2, 0.7))
stage.fixed("post right", "cube", "grey", Vector3(1.9, 0.1, 0), Vector3(0.2, 0.2, 0.7))
local disc = stage.body("disc", "cylinder", "orange", Vector3(0, 0.45, 0), Vector3(0.9, 0.3, 0.9), 5, { AngularDamping = 0.5 })
local mark = stage.shape("mark", "cube", "white", Vector3(0.25, 0.62, 0), Vector3(0.4, 0.04, 0.12))
world:set_parent(mark, disc, true)
world:set(disc, Joint, { Kind = 7, Anchor = Vector3(0, 0.6, 0), Connected = rail,
	MoveX = 2, LinearLower = Vector3(-1.2, 0, 0), LinearUpper = Vector3(1.2, 0, 0), MoveY = 0, MoveZ = 0, TurnX = 0, TurnY = 1, TurnZ = 0 })
gizmos.add(disc)

stage.every_frame(function(t)
	physics:add_force(disc, Vector3(math.sin(t * math.pi / 2) * 60, 0, 0))
	physics:add_torque(disc, Vector3(0, 9 * math.cos(t * math.pi / 2), 0))
end)
return true
