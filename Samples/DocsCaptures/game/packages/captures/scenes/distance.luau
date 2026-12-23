--!strict
-- A weight on a rope: the distance joint keeps it between 0.9 and 1.3 m of the trolley (the grey sphere and the yellow one). The trolley runs back and forth along its beam.
local stage = require("../stage")
local gizmos = require("../gizmos")
local Joint = world:component("Joint")

stage.set(Vector3(0.0, 2.2, 6.0), Vector3(0, 1.5, 0), 42)
stage.fixed("beam", "cube", "grey", Vector3(0, 3.1, 0), Vector3(4.4, 0.12, 0.3))
local trolley = stage.body("trolley", "cube", "grey", Vector3(0, 2.95, 0), Vector3(0.35, 0.2, 0.35), 5, { Motion = 1 })
local weight = stage.body("weight", "sphere", "orange", Vector3(0, 1.1, 0), Vector3(0.7, 0.7, 0.7), 4, { LinearDamping = 0.2 })
world:set(weight, Joint, { Kind = 4, Anchor = Vector3(0, 0.5, 0), ManualConnectedAnchor = true, ConnectedAnchor = Vector3(0, 0, 0), Connected = trolley, LowerLimit = 0.9, UpperLimit = 1.3 })
gizmos.add(weight)
gizmos.size(0.8)

stage.every_frame(function(t)
	physics:teleport(trolley, Vector3(0.8 * math.sin(t * math.pi * 2 / 3), 2.95, 0), Quat.identity)
end)
return true
