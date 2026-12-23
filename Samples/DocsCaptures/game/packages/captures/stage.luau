--!strict
-- A floor, a sun, a sky and a camera, and helpers to put boxes, spheres and rods in the world.
local Transform = world:component("Transform")
local ModelRenderer = world:component("ModelRenderer")
local Collider = world:component("Collider")
local Rigidbody = world:component("Rigidbody")
local Light = world:component("Light")
local SkyEnvironment = world:component("SkyEnvironment")
local CameraComponent = world:component("CameraComponent")
local MainCamera = world:component("MainCamera")
local PostProcess = world:component("PostProcess")

local stage = {}

local up = Vector3(0, 1, 0)

function stage.place(name: string, position: vector, scale: vector?, rotation: any?, parent: number?): number
	local entity = world:create_entity(name)
	world:set(entity, Transform, { Position = position, Rotation = rotation or Quat.identity, Scale = scale or Vector3(1, 1, 1) })
	if parent then
		world:set_parent(entity, parent)
	end
	return entity
end

-- An entity drawn as a unit model ("cube", "sphere", "cylinder", "cone") of a material, scaled to `size`.
function stage.shape(name: string, model: string, material: string, position: vector, size: vector, rotation: any?): number
	local entity = stage.place(name, position, size, rotation)
	world:set(entity, ModelRenderer, { Model = models:load("res://models/" .. model .. ".glb"), Material = materials:load("res://materials/" .. material .. ".wmat") })
	return entity
end

-- A static box collider as big as the entity (a box of size 1 on the scale).
function stage.fixed(name: string, model: string, material: string, position: vector, size: vector, rotation: any?): number
	local entity = stage.shape(name, model, material, position, size, rotation)
	world:set(entity, Collider, { Shape = if model == "sphere" then 1 elseif model == "cylinder" then 3 else 0, Radius = 0.5, Height = 1 })
	return entity
end

-- A dynamic body. `extra` adds to the Rigidbody's fields.
function stage.body(name: string, model: string, material: string, position: vector, size: vector, mass: number, extra: { [string]: any }?, rotation: any?): number
	local entity = stage.fixed(name, model, material, position, size, rotation)
	local body: { [string]: any } = { Mass = mass, LinearDamping = 0.05, AngularDamping = 0.1 }
	if extra then
		for key, value in extra do
			body[key] = value
		end
	end
	world:set(entity, Rigidbody, body)
	return entity
end

-- The floor, the sun and the sky, and a camera at `eye` that looks at `target`.
function stage.set(eye: vector, target: vector, fov: number?, night: boolean?): number
	local floor = stage.shape("floor", "plane", "floor", Vector3(0, 0, 0), Vector3(400, 1, 400))
	world:set(floor, Collider, { Size = Vector3(400, 0.2, 400), Center = Vector3(0, -0.1, 0) })
	local sun = stage.place("sun", Vector3(0, 10, 0), nil, Quat.euler(Vector3(math.rad(-50), math.rad(32), 0)))
	world:set(sun, Light, { Intensity = if night then 0.4 else 100000, Color = if night then Vector3(0.6, 0.7, 1) else Vector3(1, 0.97, 0.92), Kind = 0, CastsShadows = true })
	world:set(stage.place("sky", Vector3(0, 0, 0)), SkyEnvironment, { Source = 0, GroundAlbedo = Vector3(0.35, 0.35, 0.37), BrightnessStops = if night then -1 else 0.6 })
	local camera = stage.place("camera", eye, nil, Quat.lookAt((target - eye):normalized(), up))
	world:set(camera, CameraComponent, { FovDegrees = fov or 45, Near = 0.1, ClusterFar = 300 })
	world:add(camera, MainCamera)
	-- A fixed exposure, so that the first frames are lit like the rest, and the neutral tone mapper keeps the colors of the gizmos.
	world:set(stage.place("post process", Vector3(0, 0, 0)), PostProcess, { ExposureMode = 1, Ev100 = if night then 4.5 else 14.6, Tonemapper = 1, Gtao = true, Taa = true, TaaBlendFactor = 0.1 })
	if not night then
		stage.grid(8)
	end
	local gizmos = require("./gizmos")
	local forward = (target - eye):normalized()
	local right = vector.normalize(vector.cross(forward, up))
	gizmos.camera(right, vector.cross(right, forward))
	return camera
end

-- A grid on the floor (every half metre, `half` metres out), so that motion has something to be seen against.
function stage.grid(half: number)
	task.spawn(function()
		local color = Vector3(0.5, 0.51, 0.55)
		while true do
			for i = -half * 2, half * 2 do
				debug_draw.line(Vector3(i / 2, 0.005, -half), Vector3(i / 2, 0.005, half), color)
				debug_draw.line(Vector3(-half, 0.005, i / 2), Vector3(half, 0.005, i / 2), color)
			end
			task.wait()
		end
	end)
end

-- Calls `step(t)` once per frame, t in seconds of game time (the runtime steps 1/60 s a frame).
function stage.every_frame(step: (number) -> ())
	task.spawn(function()
		local frames = 0
		while true do
			if frames >= 3 then -- the bodies are made in the first frames
				step(frames / 60)
			end
			frames += 1
			task.wait()
		end
	end)
end

return stage
