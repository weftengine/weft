--!strict
-- The car of the vehicles page, driving a slalom: four powered wheels, the front pair steering. The camera stands still and turns to follow it.
local stage = require("../stage")
local Transform = world:component("Transform")

local camera = stage.set(Vector3(0, 5.5, 11), Vector3(-6, 0.5, 0), 45)
local up = Vector3(0, 1, 0)

for i = 0, 9 do
	stage.shape("cone " .. i, "cone", if i % 2 == 0 then "white" else "blue", Vector3(-6 + i * 3.5, 0.4, if i % 2 == 0 then 3.2 else -3.2), Vector3(0.6, 0.8, 0.6))
end

local car = stage.place("car", Vector3(-9, 0.9, 0), nil, Quat.euler(Vector3(0, math.rad(90), 0)))

local hull = stage.shape("hull", "cube", "orange", Vector3(0, 0, 0), Vector3(1.9, 0.7, 4))
world:set_parent(hull, car)
local cab = stage.shape("cab", "cube", "orange", Vector3(0, 0.6, -0.3), Vector3(1.4, 0.5, 1.8))
world:set_parent(cab, car)
local bodyDesc = BodyDesc.new()
bodyDesc.shape = PhysicsShape.box(Vector3(0.95, 0.35, 2))
bodyDesc.mass = 1200
bodyDesc.center_of_mass = Vector3(0, -0.3, 0)
physics:add_body(car, bodyDesc)

local desc = VehicleDesc.new()
desc.engine_max_torque = 600
local wheels = {}
for _, axle in { { z = 1.3, steer = 30 }, { z = -1.3, steer = 0 } } do
	for _, x in { 0.95, -0.95 } do
		local w = WheelDesc.new()
		w.position = Vector3(x, -0.1, axle.z)
		w.radius = 0.4
		w.powered = true
		w.max_steer_angle = axle.steer
		w.entity = stage.shape("wheel " .. #wheels, "wheel", "tire", Vector3(0, 0, 0), Vector3(0.8, 0.8, 0.8))
		world:set_parent(w.entity, car)
		table.insert(wheels, w)
	end
end
desc.wheels = wheels
local vehicle = physics:create_vehicle(car, desc)

local time = 0
vehicle.stepping:connect(function(dt)
	time += dt
	vehicle.forward = if time < 4.2 then 1 else 0
	vehicle.steering = 0.5 * math.sin(time * 2.6) -- of the front wheels' 30 degrees
	vehicle.drive_ratio = 6
	vehicle.clutch = 1
end)

stage.every_frame(function(t)
	local p = world:get(car, Transform).Position
	local eye = Vector3(p.x * 0.7, 4.5, 12)
	local target = Vector3(p.x, 0.6, 0)
	world:set(camera, Transform, { Position = eye, Rotation = Quat.lookAt((target - eye):normalized(), up), Scale = Vector3(1, 1, 1) })
end)
return true
