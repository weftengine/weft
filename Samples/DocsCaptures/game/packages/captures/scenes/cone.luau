--!strict
-- A cone joint: the rod's axis (cyan) stays inside the yellow cone, 35 degrees about the base's axis. A torque that turns round pushes the rod against the edge of the cone.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.0, 2.3, 4.2), Vector3(0, 1.05, 0), 40)
gizmos.size(1.4)
local base = stage.fixed("base", "sphere", "grey", Vector3(0, 0.3, 0), Vector3(0.6, 0.6, 0.6))
local rod = stage.body("rod", "cylinder", "orange", Vector3(0, 1.1, 0), Vector3(0.14, 1.6, 0.14), 2, { NoGravity = true, NeverSleep = true, AngularDamping = 1.0, LinearDamping = 0.3 })
world:set(rod, Joint, { Kind = 5, Anchor = Vector3(0, -0.5, 0), Axis = Vector3(0, 1, 0), Connected = base, SwingLimit = 35 })
gizmos.add(rod)
local tip = stage.shape("tip", "sphere", "blue", Vector3(0, 1.95, 0), Vector3(0.3, 0.3, 0.3))
world:set_parent(tip, rod, true)

stage.every_frame(function(t)
	if t > 0.2 then
		local a = t * math.pi * 2 / 4.0
		local push = Vector3(math.cos(a), 0, math.sin(a)) -- where the tip is pushed to
		physics:add_torque(rod, vector.cross(Vector3(0, 1, 0), push) * 25)
	end
end)
return true
