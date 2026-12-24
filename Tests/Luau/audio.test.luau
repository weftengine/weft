--!strict
-- The audio system as scripts see it. OpenAL Soft ships beside the program but may be missing, so these hold either way: with it the calls play (into nowhere here), without it they do nothing
-- and return objects that are inert.
local test = require("@engine/test")

-- Only in hosts that have the audio library (the runtime does; the scripting tests' host does not).
if AudioSystem == nil then
	return
end

test.describe("audio", function()
	test.it("is active exactly when OpenAL Soft is installed, and says so", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		test.expect(audio.is_active).toBe(AudioSystem.is_installed())
		audio.volume = 0.5
		test.expect(audio.volume).toBe(0.5)
		audio:update(0.016)
	end)

	test.it("gives buses a volume of their own, and the same bus for the same name", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		local music = audio:get_bus("music")
		music.volume = 0.25
		music.muted = true
		test.expect(music.volume).toBe(0.25)
		test.expect(music.muted).toBe(true)
		test.expect(audio:get_bus("music")).toBe(music)
		test.expect(audio:get_bus("music") ~= audio:get_bus("ui")).toBe(true)
	end)

	test.it("refuses a sound that is not there only when it could play it", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		local ok, message = pcall(function()
			audio:load_sound("res://no_such_sound.wav")
		end)
		if audio.is_active then
			test.expect(ok).toBe(false)
			test.expect(tostring(message)).toContainText("could not load the sound")
		else
			test.expect(ok).toBe(true)
			local voice = audio:load_sound("res://no_such_sound.wav"):play("music", 1, 1)
			test.expect(voice.is_playing).toBe(false)
		end
	end)

	test.it("has a listener and reverb zones as components", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		local Transform = world:component("Transform")
		local AudioListener = world:component("AudioListener")
		local ReverbZone = world:component("ReverbZone")
		local ear = world:create_entity("ear")
		world:set(ear, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
		world:set(ear, AudioListener, { Index = 0 })
		local garage = world:create_entity("garage")
		world:set(garage, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
		world:set(garage, ReverbZone, { HalfExtents = Vector3(10, 5, 10), Preset = 4, Priority = 1, Level = 0 })
		world:progress(0.016)
		audio:update(0.016)
		if audio.is_active then
			test.expect(audio.current_reverb).toBe("garage")
		else
			test.expect(audio.current_reverb).toBe("off")
		end
	end)

	-- Everything below holds with OpenAL Soft and without it: an inactive system keeps what it is told and does nothing with it.
	test.it("chains effects and filters on a bus, and says what is wrong", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		local tunnel = audio:get_bus("tunnel")
		test.expect(tunnel.wet).toBe(1)
		test.expect(tunnel.dry).toBe(1)
		tunnel:set_effects({
			{ type = "echo", delay = 0.1, feedback = 0.4 },
			{ type = "reverb", preset = "cave", decay_time = 3 },
			{ type = "compressor", on_off = true },
		})
		test.expect(tunnel.effect_count).toBe(3)
		tunnel.wet = 0.5
		tunnel.dry = 2
		test.expect(tunnel.wet).toBe(0.5)
		test.expect(tunnel.dry).toBe(1)
		tunnel:set_filter({ type = "lowpass", gain = 1, gain_hf = 0.3 })
		tunnel:set_filter(nil)
		tunnel:clear_effects()
		test.expect(tunnel.effect_count).toBe(0)
		tunnel:set_effects({})

		test.expect(function() tunnel:set_effects({ { type = "wah" } }) end).toThrow("not an effect type")
		test.expect(function() tunnel:set_effects({ { delay = 0.1 } }) end).toThrow("needs a 'type'")
		test.expect(function() tunnel:set_effects({ { type = "echo", pitch = 1 } }) end).toThrow("no parameter 'pitch'")
		test.expect(function() tunnel:set_effects({ { type = "echo", delay = 3 } }) end).toThrow("between 0 and 0.207")
		test.expect(function() tunnel:set_effects({ { type = "echo", delay = "long" } }) end).toThrow("must be a number")
		test.expect(function() tunnel:set_effects({ { type = "reverb", preset = "attic" } }) end).toThrow("not a reverb preset")
		test.expect(function() tunnel:set_effects({ type = "echo" }) end).toThrow("a list of effects")
		test.expect(function() tunnel:set_filter({ type = "notch" }) end).toThrow("not a filter type")
		test.expect(function() tunnel:set_filter({ type = "lowpass", gain_lf = 0.5 }) end).toThrow("no 'gain_lf'")
		test.expect(function() tunnel:set_filter({ type = "lowpass", q = 2 }) end).toThrow("no field 'q'")
	end)

	test.it("pushes and pops snapshots", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		audio:define_snapshot("pause", {
			buses = {
				music = { volume = 0.3, filter = { type = "lowpass", gain_hf = 0.2 } },
				sfx = { volume = 0 },
			},
		})
		test.expect(#audio.snapshots).toBe(0)
		audio:push_snapshot("pause", 0.5)
		test.expect(audio.snapshots[1]).toBe("pause")
		audio:update(0.1)
		audio:pop_snapshot("pause", 0.5)
		test.expect(#audio.snapshots).toBe(0)
		audio:push_snapshot("pause")
		audio:pop_snapshot("pause")
		test.expect(function() audio:push_snapshot("menu") end).toThrow("not a snapshot")
		test.expect(function() audio:define_snapshot("bad", { busses = {} }) end).toThrow("no field 'busses'")
		test.expect(function() audio:define_snapshot("bad", { buses = { music = { pitch = 1 } } }) end).toThrow("no field 'pitch'")
		test.expect(function() audio:define_snapshot("bad", { buses = { music = { volume = -1 } } }) end).toThrow("0 or more")
	end)

	test.it("ducks a bus while another plays", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		local music = audio:get_bus("music")
		local dialogue = audio:get_bus("dialogue")
		music:duck_when(dialogue, { amount = 0.3, attack = 0.1, release = 0.6 })
		music:duck_when(dialogue, {})
		audio:update(0.1)
		music:duck_when(dialogue, nil)
		test.expect(function() music:duck_when(music, {}) end).toThrow("duck itself")
		test.expect(function() music:duck_when(dialogue, { amount = 2 }) end).toThrow("between 0 and 1")
		test.expect(function() music:duck_when(dialogue, { hold = 1 }) end).toThrow("no field 'hold'")
	end)

	test.it("says what HRTF does", function()
		local world = test.world()
		local audio = AudioSystem.create(world)
		test.expect(audio.hrtf).toBe("auto")
		audio.hrtf = "on"
		test.expect(audio.hrtf).toBe("on")
		test.expect(audio.hrtf_status).toBe(audio.is_active and "enabled" or "unavailable")
		audio.hrtf = "off"
		test.expect(audio.hrtf_status).toBe(audio.is_active and "disabled" or "unavailable")
		test.expect(type(audio.hrtf_name)).toBe("string")
		test.expect(audio.reverb_fade).toBe(1)
	end)
end)
