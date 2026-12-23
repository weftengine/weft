--!strict
-- A fixed joint: the box is held to the arm as if they were one body. The arm is kinematic and the script swings it; the three axes are the joint's frame.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")
local Transform = world:component("Transform")

stage.set(Vector3(1.0, 2.9, 4.8), Vector3(1.0, 0.7, 0), 42)
gizmos.size(0.8)
local arm = stage.body("arm", "cube", "grey", Vector3(1.0, 1.4, 0), Vector3(2.4, 0.2, 0.2), 10, { Motion = 1 })
local crate = stage.body("crate", "cube", "orange", Vector3(2.0, 0.85, 0), Vector3(0.8, 0.8, 0.8), 8)
world:set(crate, Joint, { Kind = 0, Anchor = Vector3(0, 0.5, 0), Connected = arm })
gizmos.add(crate)
local mast = stage.fixed("mast", "cylinder", "grey", Vector3(0, 0.7, 0), Vector3(0.2, 1.4, 0.2))

stage.every_frame(function(t)
	local yaw = Quat.axisAngle(Vector3(0, 1, 0), math.rad(55) * math.sin(t * math.pi / 2))
	local position = Vector3(0, 1.4 + 0.25 * math.sin(t * math.pi), 0) + yaw * Vector3(1.0, 0, 0)
	physics:teleport(arm, position, yaw)
end)
return true
