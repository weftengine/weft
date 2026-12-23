--!strict
-- A lamp on a point joint: free to turn any way about the anchor (the yellow sphere). A force that turns round keeps it swinging in a circle (3 s a turn).
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.0, 2.4, 5.0), Vector3(0, 1.6, 0), 40)
gizmos.size(1.4)
local beam = stage.fixed("beam", "cube", "grey", Vector3(0, 3.1, 0), Vector3(1.6, 0.2, 0.4))
local lamp = stage.body("lamp", "cylinder", "orange", Vector3(0, 1.9, 0), Vector3(0.5, 1.9, 0.5), 5, { AngularDamping = 0.6, LinearDamping = 0.15 })
world:set(lamp, Joint, { Kind = 1, Anchor = Vector3(0, 0.5, 0), Connected = beam })
gizmos.add(lamp)
local ball = stage.shape("weight", "sphere", "blue", Vector3(0, 0.9, 0), Vector3(0.7, 0.7, 0.7))
world:set_parent(ball, lamp, true)

stage.every_frame(function(t)
	if t > 0.2 then
		local a = t * math.pi * 2 / 3.0 -- a turn in 3 s
		physics:add_force(lamp, Vector3(math.cos(a), 0, math.sin(a)) * 9)
	end
end)
return true
