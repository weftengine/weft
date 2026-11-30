--!strict
-- Curve assets (.wcur) as scripts load them: assets:load_curve over the fixture folder beside this file, and a tween that eases with one.
local test = require("@engine/test")

-- Only in hosts that give the tests an asset library (the runtime does, over the fixture; the scripting tests' host does not).
if assets == nil then
	return
end

test.describe("assets:load_curve", function()
	test.it("gives a curve that evaluates between its keys", function()
		local pulse = assets:load_curve("res://curves/pulse.wcur")

		test.expect(pulse:evaluate(0)).toBe(0)
		test.expect(pulse:evaluate(0.25)).toBeNear(0.625, 1e-9) -- halfway up the first cubic segment
		test.expect(pulse:evaluate(0.5)).toBe(1)
		test.expect(pulse:evaluate(0.75)).toBeNear(0.5, 1e-9)
		test.expect(pulse:evaluate(1)).toBe(0)
	end)

	test.it("follows its wrap modes outside its keys", function()
		local pulse = assets:load_curve("res://curves/pulse.wcur") -- clamped before the first key, looped after the last

		test.expect(pulse:evaluate(-5)).toBe(0)
		test.expect(pulse:evaluate(1.25)).toBeNear(0.625, 1e-9)
		test.expect(pulse:evaluate(100.5)).toBeNear(1, 1e-9) -- 100 whole cycles and half
		test.expect(pulse:evaluate(-1e300)).toBe(0)
		test.expect(pulse:evaluate(1e300) >= 0).toBe(true)
		test.expect(pulse:evaluate(0 / 0)).toBe(0) -- NaN is the time of the first key
	end)

	test.it("knows its times and how many keys it has", function()
		local pulse = assets:load_curve("res://curves/pulse.wcur")

		test.expect(pulse.start_time).toBe(0)
		test.expect(pulse.end_time).toBe(1)
		test.expect(pulse.key_count).toBe(3)
	end)

	test.it("takes a uid or a reference as well as a path", function()
		test.expect(assets:load_curve("uid://4k2m9x7q1w3zg"):evaluate(0.5)).toBe(1)
		test.expect(assets:load_curve("res://old/place/pulse.wcur|uid://4k2m9x7q1w3zg"):evaluate(0.5)).toBe(1)
		test.expect(assets:load_curve(assets:ref_of("res://curves/pulse.wcur")):evaluate(0.5)).toBe(1)
	end)

	test.it("raises an error that names the file when the document breaks a rule", function()
		test.expect(function()
			assets:load_curve("res://curves/broken.wcur")
		end).toThrow("broken.wcur")
		test.expect(function()
			assets:load_curve("res://curves/broken.wcur")
		end).toThrow("strictly increase")
	end)

	test.it("raises an error for a file that is missing or not a curve", function()
		test.expect(function()
			assets:load_curve("res://curves/nothing.wcur")
		end).toThrow("does not exist")
		test.expect(function()
			assets:load_curve("res://data/notes.txt")
		end).toThrow("is not a curve asset")
		test.expect(function()
			assets:load_curve("not|a|reference")
		end).toThrow("not an asset reference")
	end)
end)

test.describe("tween with a curve", function()
	test.it("eases by the curve: its value on the progress of the tween is the fraction", function()
		local ease = assets:load_curve("res://curves/ease.wcur") -- a smoothstep: 0.15625 at 1/4
		local last = 0
		tween.value(0, 10, 1, function(v: number)
			last = v
		end, { ease = ease })

		test.frames(15)
		test.expect(last).toBeNear(1.5625, 1e-5)
		test.frames(15)
		test.expect(last).toBeNear(5, 1e-5)
		test.frames(30)
		test.expect(last).toBe(10) -- the last write is exactly the target
	end)

	test.it("goes outside the range when the curve does", function()
		local overshoot = assets:load_curve("res://curves/overshoot.wcur") -- 1.5 at the middle
		local highest = 0
		local last = 0
		tween.value(0, 10, 1, function(v: number)
			highest = math.max(highest, v)
			last = v
		end, { ease = overshoot })

		test.frames(60)
		test.expect(highest).toBeNear(15, 1e-4)
		test.expect(last).toBe(10)
	end)

	test.it("works with the other options and with vectors", function()
		local ease = assets:load_curve("res://curves/ease.wcur")
		local last = Vector3(0, 0, 0)
		tween.value(Vector3(0, 0, 0), Vector3(8, 0, 0), 1, function(v: vector)
			last = v
		end, { ease = ease, reverses = true, repeats = 1 })

		test.frames(30)
		test.expect(last.x).toBeNear(4, 1e-4)
		test.frames(60) -- the second pass runs backwards: at its middle it is where it was
		test.expect(last.x).toBeNear(4, 1e-4)
		test.frames(30)
		test.expect(last).toBe(Vector3(0, 0, 0))
	end)

	test.it("tween.ease reads a curve on a time from 0 to 1", function()
		local ease = assets:load_curve("res://curves/ease.wcur")

		test.expect(tween.ease(ease, 0.25)).toBeNear(0.15625, 1e-9)
		test.expect(tween.ease(ease, -3)).toBe(0)
		test.expect(tween.ease(ease, 3)).toBe(1)
		test.expect(tween.ease(assets:load_curve("res://curves/overshoot.wcur"), 0.5)).toBe(1.5)
	end)

	test.it("refuses an ease that is neither a name nor a curve", function()
		test.expect(function()
			tween.value(0, 1, 1, function(_: number) end, { ease = 5 :: any })
		end).toThrow("ease")
		test.expect(function()
			tween.value(0, 1, 1, function(_: number) end, { ease = assets :: any })
		end).toThrow("ease")
		test.expect(function()
			tween.ease(5 :: any, 0.5)
		end).toThrow("string or Curve")
	end)
end)
