--!strict
-- What the editor draws for a selected Joint (Source/Weft.Editor/Editing/JointGizmos.cs), drawn from a script so that a run of the runtime shows it: the anchor, the axis as a cyan arrow, a line to the
-- connected entity, and the limits in yellow.
local Joint = world:component("Joint")
local WorldTransform = world:component("WorldTransform")
local Transform = world:component("Transform")

local SIZE = 0.5
local THICK = 0.006
local rightOffset = Vector3(THICK, 0, 0)
local upOffset = Vector3(0, THICK, 0)
local CYAN = Vector3(0.1, 0.9, 1)
local YELLOW = Vector3(1, 0.85, 0.1)
local GREY = Vector3(0.62, 0.62, 0.68)
local RED = Vector3(1, 0.25, 0.25)
local GREEN = Vector3(0.3, 0.9, 0.3)
local BLUE = Vector3(0.3, 0.5, 1)

local gizmos = {}

-- How big the arrows and arcs are, in metres (the editor's is 0.5).
function gizmos.size(size: number)
	SIZE = size
end

-- Lines are 1.5 pixels wide: each is drawn three times, shifted along the camera's right and up, to be seen in a small picture.
function gizmos.camera(right: vector, up: vector)
	rightOffset, upOffset = right * THICK, up * THICK
end

local function line(a: vector, b: vector, color: vector)
	debug_draw.line(a, b, color)
	debug_draw.line(a + rightOffset, b + rightOffset, color)
	debug_draw.line(a + upOffset, b + upOffset, color)
end

local function arrow(from: vector, to: vector, color: vector)
	line(from, to, color)
	local d = to - from
	local length = vector.magnitude(d)
	if length < 1e-6 then
		return
	end
	local dir = d / length
	local helper = if math.abs(dir.y) < 0.9 then Vector3(0, 1, 0) else Vector3(1, 0, 0)
	local side = vector.normalize(vector.cross(dir, helper))
	local other = vector.cross(dir, side)
	local head, wide = math.min(0.18, length * 0.3), math.min(0.18, length * 0.3) * 0.4
	local base = to - dir * head
	for _, offset in { side * wide, -side * wide, other * wide, -other * wide } do
		line(to, base + offset, color)
	end
end

local joints: { number } = {}

local function arc(center: vector, u: vector, v: vector, radius: number, from: number, to: number, color: vector, rays: boolean)
	local low, high = math.min(from, to), math.max(from, to)
	local segments = math.max(2, math.ceil((high - low) / 6))
	local function point(degrees: number): vector
		local a = math.rad(degrees)
		return center + u * (math.cos(a) * radius) + v * (math.sin(a) * radius)
	end
	local previous = point(low)
	if rays then
		line(center, previous, color)
	end
	for i = 1, segments do
		local nextPoint = point(low + (high - low) * i / segments)
		line(previous, nextPoint, color)
		previous = nextPoint
	end
	if rays then
		line(center, previous, color)
	end
end

local function swingDirection(y: vector, z: vector, swingY: number, swingZ: number): vector
	local d = z * swingZ + y * swingY
	if vector.magnitude(d) < 1e-6 then
		return Vector3(0, 0, 0)
	end
	return vector.normalize(d)
end

local function cone(apex: vector, x: vector, y: vector, z: vector, normal: number, plane: number, size: number)
	local a, b = math.rad(math.clamp(normal, 0, 180)), math.rad(math.clamp(plane, 0, 180))
	local segments = 32
	local previous = apex
	for i = 0, segments do
		local t = i * math.pi * 2 / segments
		local swingZ, swingY = a * math.cos(t), b * math.sin(t)
		local angle = math.sqrt(swingZ * swingZ + swingY * swingY)
		local direction = x * math.cos(angle) + swingDirection(y, z, swingY, swingZ) * math.sin(angle)
		local point = apex + direction * size
		if i > 0 then
			line(previous, point, YELLOW)
		end
		if i % (segments / 4) == 0 and i < segments then
			line(apex, point, YELLOW)
		end
		previous = point
	end
end

local function axis(anchor: vector, x: vector)
	local length = math.min(SIZE, 1.0)
	arrow(anchor - x * (length * 0.6), anchor + x * length, CYAN)
end

-- The limits belong to the connected body (a door's arc stays on its post when the door swings), so the frame they are drawn in is the one the joint had in the pose it was made in, carried by that body.
local rest: { [number]: { anchor: vector, x: vector, y: vector } } = {}

local function frameOf(joint: any, rotation: any, position: vector, scale: vector)
	local x = if vector.magnitude(joint.Axis) > 1e-6 then vector.normalize(joint.Axis) else Vector3(1, 0, 0)
	-- The joint's frame: Axis is X, and Y is the entity's own Y at a right angle to it (its Z when the axis is along Y).
	local y = Vector3(0, 1, 0) - x * vector.dot(x, Vector3(0, 1, 0))
	if vector.magnitude(y) < 1e-3 then
		y = Vector3(0, 0, 1) - x * vector.dot(x, Vector3(0, 0, 1))
	end
	y = vector.normalize(y)
	return position + rotation * (scale * joint.Anchor), rotation * x, rotation * vector.normalize(y)
end

function gizmos.add(entity: number)
	table.insert(joints, entity)
	local joint = world:get(entity, Joint)
	local placed = world:get(entity, Transform)
	local anchor, x, y = frameOf(joint, placed.Rotation, placed.Position, placed.Scale)
	local there = if joint.Connected ~= nil and joint.Connected ~= 0 then world:get(joint.Connected, Transform) else nil
	if there then
		local back = there.Rotation:inverse()
		rest[entity] = { anchor = back * (anchor - there.Position), x = back * x, y = back * y }
	else
		rest[entity] = { anchor = anchor, x = x, y = y }
	end
end

local function drawJoint(entity: number)
	local joint = world:get(entity, Joint)
	local placed = world:get(entity, WorldTransform)
	if joint == nil or placed == nil then
		return
	end
	local anchor, x, y = frameOf(joint, placed.Rotation, placed.Position, placed.Scale)
	local z = vector.cross(x, y)
	-- The same frame as the connected body carries it.
	local there = if joint.Connected ~= nil and joint.Connected ~= 0 then world:get(joint.Connected, WorldTransform) else nil
	local r = rest[entity]
	local base, bx, by
	if there then
		base, bx, by = there.Position + there.Rotation * r.anchor, there.Rotation * r.x, there.Rotation * r.y
	else
		base, bx, by = r.anchor, r.x, r.y
	end
	local bz = vector.cross(bx, by)
	debug_draw.sphere(anchor, 0.05, Vector3(1, 1, 1))

	local other = base
	local hasOther = there ~= nil
	if there then
		if joint.ManualConnectedAnchor then
			other = there.Position + there.Rotation * joint.ConnectedAnchor
		end
		line(anchor, other, GREY)
	end

	local kind = joint.Kind
	local free = joint.LowerLimit == 0 and joint.UpperLimit == 0
	if kind == 0 then
		arrow(anchor, anchor + x * (SIZE * 0.8), RED)
		arrow(anchor, anchor + y * (SIZE * 0.8), GREEN)
		arrow(anchor, anchor + z * (SIZE * 0.8), BLUE)
	elseif kind == 1 then
		debug_draw.sphere(anchor, SIZE * 0.4, YELLOW)
	elseif kind == 2 then
		axis(anchor, x)
		arc(base, by, bz, SIZE, if free then -180 else joint.LowerLimit, if free then 180 else joint.UpperLimit, if free then GREY else YELLOW, not free)
		line(base, base + by * SIZE, GREY) -- the pose the joint was made in, where the angle is 0
		line(anchor, anchor + y * (SIZE * 1.08), Vector3(1, 1, 1)) -- where the angle is now
	elseif kind == 3 then
		axis(anchor, x)
		local low, high = if free then -1 else joint.LowerLimit, if free then 1 else joint.UpperLimit
		local a, b = base + bx * low, base + bx * high
		line(a, b, if free then GREY else YELLOW)
		if not free then
			for _, e in { a, b } do
				line(e - by * 0.08, e + by * 0.08, YELLOW)
			end
		end
	elseif kind == 4 then
		if hasOther then
			local reach = if joint.UpperLimit > 0 then joint.UpperLimit else vector.magnitude(anchor - other)
			debug_draw.sphere(other, reach, YELLOW)
			if joint.LowerLimit > 0 then
				debug_draw.sphere(other, joint.LowerLimit, GREY)
			end
		end
	elseif kind == 5 then
		axis(anchor, x)
		cone(base, bx, by, bz, joint.SwingLimit, joint.SwingLimit, SIZE)
	elseif kind == 6 then
		axis(anchor, x)
		cone(base, bx, by, bz, joint.SwingLimit, joint.SwingLimit2, SIZE)
		arc(base, by, bz, SIZE * 0.4, if free then -180 else joint.LowerLimit, if free then 180 else joint.UpperLimit, YELLOW, not free)
		line(anchor, anchor + y * (SIZE * 0.44), Vector3(1, 1, 1))
	elseif kind == 7 then
		arrow(anchor, anchor + x * SIZE, RED)
		arrow(anchor, anchor + y * SIZE, GREEN)
		arrow(anchor, anchor + z * SIZE, BLUE)
		local axes = { { bx, joint.MoveX, joint.LinearLower.x, joint.LinearUpper.x }, { by, joint.MoveY, joint.LinearLower.y, joint.LinearUpper.y }, { bz, joint.MoveZ, joint.LinearLower.z, joint.LinearUpper.z } }
		for _, a in axes do
			if a[2] == 2 then
				line(base + a[1] * a[3], base + a[1] * a[4], YELLOW)
			elseif a[2] == 1 then
				line(base - a[1] * SIZE, base + a[1] * SIZE, GREY)
			end
		end
	end
end

task.spawn(function()
	while true do
		for _, entity in joints do
			drawJoint(entity)
		end
		task.wait()
	end
end)

return gizmos
