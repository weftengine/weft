--!nonstrict
-- The CI's game: a RmlUi document with a script of its own and a data model (fonts, the UI shader), an ImGui panel, and marks in the user folder so the run can be checked.
local state = { clicks = 0 }
local model = ui:open_data_model("fixture", state) -- before the document that uses it loads

local document = ui:load_document("mod://core/ui/fixture.html")
assert(document, "the fixture's document loads")
document:show()

devtools.on_gui(function()
	if imgui.begin_window("Fixture") then
		imgui.text("ImGui in a shipped game")
		local pressed = imgui.button("Click")
		if pressed then
			state.clicks += 1
			model:dirty("clicks")
		end
	end
	imgui.end_window()
end)

-- A scene and a definition file. A pack made with --cooked holds them as binary XML at the same paths, so they are read with world:load_scene_file, defs and xml.load, which take a text file
-- and a cooked one alike (fs.read_text of a cooked file would give the bytes).
local made = world:load_scene_file("mod://core/scenes/start.wscn")
local camera = world:lookup("camera")
local MainCamera = world:component("MainCamera")
assert(camera and world:has(camera, MainCamera), "the scene's camera is there")
assert(world:lookup("camera.marker") ~= 0, "and its child")
assert(fs.write_text("user://scene.txt", #made .. " entities, a main camera and its child"))

-- Prefabs: the scene holds an instance of one that holds another (stack, with an override of the lid's handle), and a script makes one of its own. A cooked pack holds the prefab files as binary XML at the same paths.
local Transform = world:component("Transform")
local function height(path: string): number
	local entity = world:lookup(path) -- 0 for none
	assert(entity ~= 0, path .. " is there")
	return math.floor(world:get(entity, Transform).Position.y * 100 + 0.5)
end
local stack = world:lookup("stack")
assert(world:prefab_of(stack), "and is an instance")
local made_crate = world:instantiate("mod://core/prefabs/crate.wprf")
assert(world:prefab_of(made_crate) and world:prefab_of(world:lookup("Crate.Lid")), "the crate, and the lid inside it, are instances")
assert(fs.write_text("user://prefab.txt", "scene handle " .. height("stack.Lid.Handle") .. ", made handle " .. height("Crate.Lid.Handle") .. ", " .. #world:children(made_crate) .. " children, " .. #world:children(stack) .. " in the scene's"))

local crate = assert(defs.get("Crate", "fixture"), "the definition is loaded")
local file = assert(xml.load("mod://core/data/crates.xml"))
assert(fs.write_text("user://def.txt", file.children[1].attrs.id .. " weighs " .. crate.weight .. ", " .. #crate.Tag .. " tags, read from " .. file.name))

-- One file with a walk and no mesh moves three characters that have its skeleton: by the Animator of a scene, from a script and in an animation graph that the scene names: it stands until a script sets a flag and a trigger, and its walk is in a graph that it uses. A clip that does not load, or does not fit the skeleton, never gets to its end.
assert(world:load_scene_file("mod://core/scenes/characters.wscn"))
local Animator = world:component("Animator")
local knight, squire, giant = world:lookup("knight"), world:lookup("squire"), world:lookup("giant")
assert(animation:play(squire, "uid://7c8k4x27vxwd5#Walk", false))
assert(animation:set_flag(giant, "ready", true) and animation:set_trigger(giant, "go"), "the graph has its parameters before the model is read")
local off, stepped, walked = false, false, false
animation.event_fired:connect(function(entity, event)
	off = off or (entity == giant and event == "Off")
	stepped = stepped or (entity == giant and off and event == "Step")
end)
-- The same clip once more, as an action over what two of them do: over the clip of one, and where the graph of the other has a slot for it.
local acted = 0
animation.action_ended:connect(function(entity, clip, finished)
	acted += if finished and clip == "uid://7c8k4x27vxwd5#Walk" and (entity == knight or entity == giant) then 1 else 0
end)
assert(not animation:warp_action(knight, Vector3(0, 0, 0), 0, 0.05, Quat.identity), "nothing plays yet")
assert(animation:play_action(knight, "uid://7c8k4x27vxwd5#Walk", "", 0.02, 1, "Head") and animation:play_action(giant, "uid://7c8k4x27vxwd5#Walk", "top", 0.02))
-- What a character holds goes with it. The squire gets a cap here, on a joint. The knight's hat is in the scene, on a socket of the skeleton (models/people.wskl) that the knight's import settings name: it is there
-- once the game has been imported, as it is in a pack.
local WorldTransform = world:component("WorldTransform")
local hat, cap = world:lookup("knight.hat"), world:create_entity("cap")
assert(hat ~= 0, "the knight has a hat")
world:set_parent(cap, squire)
world:set(cap, Transform, { Position = Vector3(0, 0.1, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(cap, world:component("Attachment"), { Joint = animation:joint("Head") })
local function held(entity, wearer, joint: string)
	local at, turn = animation:joint_pose(wearer, joint)
	local off = world:get(entity, WorldTransform).Position - (at + turn * Vector3(0, 0.1, 0))
	assert(off:length() < 0.001, joint .. " holds what hangs from it")
end
-- The page bends down to a place in the scene. The giant is pulled aside, faster and faster (at one speed a cape hangs still), and its cape swings: that is in its skeleton (models/giant.wskl), which it has once the game has been imported.
local page, reach = world:lookup("page"), world:lookup("page.reach")
local swung = false
local pulled = 0
local function pull()
	pulled += 0.01
	local at = world:get(giant, Transform)
	world:set(giant, Transform, { Position = at.Position + Vector3(pulled, 0, 0), Rotation = at.Rotation, Scale = at.Scale })
	if animation:has_joint(giant, "hem") then
		local _, hips = animation:joint_pose(giant, "Hips")
		local _, cape = animation:joint_pose(giant, "Cape")
		swung = swung or (hips * Vector3(0, 1, 0) - cape * Vector3(0, 1, 0)):length() > 0.01
	end
end
local function ended(entity): boolean
	local animator = world:get(entity, Animator)
	return not animator.Playing and animator.Time > 0
end
world:system("Walked", { Animator }, function(entity)
	if entity == giant and not walked then
		pull()
	end
	if entity == knight and not walked and stepped and acted == 2 and ended(knight) and ended(squire) and (swung or not animation:has_joint(giant, "hem")) then
		walked = true
		assert(animation:state(giant) == "Walk" and animation:get_flag(giant, "ready") and not animation:get_flag(giant, "go"), "the transition used the trigger")
		assert(fs.write_text("user://animation.txt", "one walk, three characters"))
		assert((world:get(squire, Transform).Position - Vector3(0, 0, -9.6)):length() < 0.001, "the squire went as far as its clip goes")
		assert(fs.write_text("user://moved.txt", "the walk moved the squire"))
		held(cap, squire, "Head")
		assert(fs.write_text("user://held.txt", "a cap on the squire's head"))
		if animation:has_joint(knight, "crown") then
			held(hat, knight, "crown")
			assert(fs.write_text("user://socket.txt", "a hat on the knight's crown"))
			assert(fs.write_text("user://swung.txt", "the giant's cape swings"))
		end
		assert((animation:joint_pose(page, "Head") - world:get(reach, WorldTransform).Position):length() < 0.01, "the page's head is where it reaches")
		assert(fs.write_text("user://reached.txt", "the page reaches"))
	end
end, "on_update")

assert(fs.write_text("user://ran.txt", "core ran"))
print("fixture game: ready")
