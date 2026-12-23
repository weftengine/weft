--!strict
-- A drawer on its rails: the cyan arrow is the axis, the yellow line the range of the position (-1.2 to 1.2 m) with a tick at each end.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.3, 2.2, 4.6), Vector3(0, 0.6, 0), 42)
gizmos.size(1.0)
local rail = stage.fixed("rail", "cube", "grey", Vector3(0, 0.15, 0), Vector3(3.8, 0.1, 0.5))
stage.fixed("post left", "cube", "grey", Vector3(-1.9, 0.1, 0), Vector3(0.2, 0.2, 0.7))
stage.fixed("post right", "cube", "grey", Vector3(1.9, 0.1, 0), Vector3(0.2, 0.2, 0.7))
local cart = stage.body("cart", "cube", "orange", Vector3(0, 0.55, 0), Vector3(0.9, 0.6, 0.6), 5)
local function slide(target: number)
	world:set(cart, Joint, { Kind = 3, Anchor = Vector3(0, 0.75, 0), Axis = Vector3(1, 0, 0), Connected = rail, LowerLimit = -1.2, UpperLimit = 1.2,
		MotorMode = 2, MotorTarget = target, MotorFrequency = 4, MotorDamping = 0.7, MotorMaxForce = 500 })
end
slide(0)
gizmos.add(cart)

stage.every_frame(function(t)
	slide(1.5 * math.sin(t * math.pi / 2)) -- a period of 4 s, past both limits
end)
return true
