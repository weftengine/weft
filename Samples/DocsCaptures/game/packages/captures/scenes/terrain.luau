--!strict
-- The terrain page: a hill, a valley and layers of grass, rock and sand, lit by a low sun, so that the hill's shadow falls on the ground. The camera walks slowly along the valley.
local Transform = world:component("Transform")
local Terrain = world:component("Terrain")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local PostProcess = world:component("PostProcess")

local up = Vector3(0, 1, 0)

local ground = world:create_entity("ground")
world:set(ground, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(ground, Terrain, { Asset = terrain:load("res://terrain/hills.wter") })

-- The sun is low and to the east: the shadow of the big hill (at 170, 250) lies over the ground to its west.
local sun = world:create_entity("sun")
world:set(sun, Transform, { Position = Vector3(0, 10, 0), Rotation = Quat.euler(Vector3(math.rad(-20), math.rad(-55), 0)), Scale = Vector3(1, 1, 1) })
world:set(sun, Light, { Intensity = 100000, Color = Vector3(1, 0.95, 0.88), Kind = 0, CastsShadows = true })
world:set(world:create_entity("sky"), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.1, 0.16, 0.07), BrightnessStops = 0.6 })
world:set(world:create_entity("post process"), PostProcess, { ExposureMode = 1, Ev100 = 14.2, Tonemapper = 1, Gtao = true, Taa = true, TaaBlendFactor = 0.1 })

local camera = world:create_entity("camera")
world:set(camera, Transform, { Position = Vector3(470, 60, 470), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(camera, CameraComponent, { FovDegrees = 60, Near = 0.3, ClusterFar = 1500 })
world:add(camera, MainCamera)

-- Calls `step(t)` once per frame, t in seconds of game time.
local frames = 0
task.spawn(function()
	while true do
		local t = frames / 60
		local eye = Vector3(470 - 5 * t, 60 + 2 * math.sin(t * 0.5), 470 - 4 * t)
		local target = Vector3(250, 6, 270)
		world:set(camera, Transform, { Position = eye, Rotation = Quat.lookAt((target - eye):normalized(), up), Scale = Vector3(1, 1, 1) })
		frames += 1
		task.wait()
	end
end)
return true
