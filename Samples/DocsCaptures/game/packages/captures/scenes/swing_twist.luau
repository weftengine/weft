--!strict
-- A swing-twist joint, a limb: the swing stays in the yellow elliptical cone (50 degrees about one axis, 20 about the other) and the twist in the yellow arc (-45 to 45). The orange flag turns with the twist.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.0, 2.3, 4.2), Vector3(0, 1.05, 0), 40)
gizmos.size(1.4)
local base = stage.fixed("base", "sphere", "grey", Vector3(0, 0.3, 0), Vector3(0.6, 0.6, 0.6))
local limb = stage.body("limb", "cylinder", "blue", Vector3(0, 1.1, 0), Vector3(0.16, 1.6, 0.16), 2, { NoGravity = true, NeverSleep = true, AngularDamping = 1.0, LinearDamping = 0.3 })
local flag = stage.shape("flag", "cube", "orange", Vector3(0.28, 1.6, 0), Vector3(0.4, 0.05, 0.25))
world:set_parent(flag, limb, true)
local function limbJoint(twist: number)
	world:set(limb, Joint, { Kind = 6, Anchor = Vector3(0, -0.5, 0), Axis = Vector3(0, 1, 0), Connected = base, SwingLimit = 50, SwingLimit2 = 20, LowerLimit = -45, UpperLimit = 45,
		MotorMode = 2, MotorTarget = twist, MotorFrequency = 3, MotorDamping = 0.6, MotorMaxForce = 200 })
end
limbJoint(0)
gizmos.add(limb)

stage.every_frame(function(t)
	limbJoint(60 * math.sin(t * math.pi / 2))
	if t > 0.2 then
		local a = t * math.pi * 2 / 4.0
		local push = Vector3(math.cos(a), 0, math.sin(a))
		physics:add_torque(limb, vector.cross(Vector3(0, 1, 0), push) * 25)
	end
end)
return true
