--!strict
-- A door on a hinge (a slab along Z, so the arc's 0 line runs along the door): the cyan arrow is the axis, the yellow arc the range of the angle (-45 to 90 degrees), and the grey line the pose the door was made in (0).
-- The joint is driven by a position motor that swings its target between the limits; the limits stop it.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(2.4, 2.9, 4.3), Vector3(0, 1.1, 0.3), 42)
gizmos.size(1.4)
local post = stage.fixed("post", "cylinder", "grey", Vector3(0, 0.9, 0), Vector3(0.14, 1.8, 0.14))
local door = stage.body("door", "cube", "orange", Vector3(0, 0.8, 0.8), Vector3(0.08, 1.4, 1.6), 20)
local function hinge(target: number)
	-- The anchor is on the door's own axis, a little above it: a hinge turns about the same line wherever the anchor is along it.
	world:set(door, Joint, { Kind = 2, Anchor = Vector3(0, 0.55, -0.5), Axis = Vector3(0, 1, 0), Connected = post, LowerLimit = -45, UpperLimit = 90,
		MotorMode = 2, MotorTarget = target, MotorFrequency = 3, MotorDamping = 0.6, MotorMaxForce = 3000 })
end
hinge(0)
gizmos.add(door)

stage.every_frame(function(t)
	hinge(22.5 + 72 * math.sin(t * math.pi / 2)) -- a period of 4 s; the target is past both limits, so the door rests on each
end)
return true
