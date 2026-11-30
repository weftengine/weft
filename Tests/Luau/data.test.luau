--!strict
-- Typed data assets (.wdat) as scripts load them: assets:load_data over the fixture folder beside this file (its schemas declare Enemy and Gold).
local test = require("@engine/test")

-- Only in hosts that give the tests an asset library (the runtime does, over the fixture; the scripting tests' host does not).
if assets == nil then
	return
end

test.describe("assets:load_data", function()
	test.it("gives the record as a table typed by its schema", function()
		local goblin = assets:load_data("res://data/goblin.wdat")

		test.expect(goblin.name).toBe("Goblin")
		test.expect(goblin.health).toBe(30)
		test.expect(goblin.speed).toBe(2.5)
		test.expect(goblin.flies).toBe(true)
		test.expect(goblin.spawn).toBe(Vector3(0, 1, 0))
		test.expect(goblin.rarity).toBe("rare")
		test.expect(goblin.portrait).toBe("res://ui/goblin.png")
		test.expect(goblin.uid).toBeNil() -- the uid and the version belong to the file, not to the record
		test.expect(goblin.version).toBeNil()
	end)

	test.it("gives the child elements that repeat as a list of tables", function()
		local goblin = assets:load_data("res://data/goblin.wdat")

		test.expect(#goblin.Drop).toBe(2)
		test.expect(goblin.Drop[1].item).toBe("coin")
		test.expect(goblin.Drop[1].chance).toBe(0.5)
		test.expect(goblin.Drop[2].item).toBe("rusty sword")
		test.expect(goblin.Drop[2].chance).toBe(1) -- the schema's default
	end)

	test.it("fills in the defaults of what the file leaves out", function()
		local rat = assets:load_data("res://data/rat.wdat")

		test.expect(rat.name).toBe("Rat")
		test.expect(rat.health).toBe(10)
		test.expect(rat.flies).toBe(false)
		test.expect(rat.rarity).toBe("common")
		test.expect(rat.speed).toBeNil()
		test.expect(rat.spawn).toBeNil()
	end)

	test.it("takes a uid or a reference as well as a path", function()
		test.expect(assets:load_data("uid://4k2m9x7q1w3zf").name).toBe("Rat")
		test.expect(assets:load_data("res://old/place/rat.wdat|uid://4k2m9x7q1w3zf").name).toBe("Rat") -- the path is stale, the uid finds it
		test.expect(assets:load_data(assets:ref_of("res://data/goblin.wdat")).name).toBe("Goblin")
	end)

	test.it("makes a new table every time", function()
		local first = assets:load_data("res://data/rat.wdat")
		first.name = "Changed"

		test.expect(assets:load_data("res://data/rat.wdat").name).toBe("Rat")
	end)

	test.it("raises an error that names the file when it does not match its schema", function()
		test.expect(function()
			assets:load_data("res://data/broken.wdat")
		end).toThrow("broken.wdat")
		test.expect(function()
			assets:load_data("res://data/broken.wdat")
		end).toThrow("lots")
	end)

	test.it("raises an error for a type no schema declares and for a type that is not a record", function()
		test.expect(function()
			assets:load_data("res://data/dragon.wdat")
		end).toThrow("<Dragon> is not a type")
		test.expect(function()
			assets:load_data("res://data/gold.wdat")
		end).toThrow("not a record")
	end)

	test.it("raises an error for a file that is missing or not a data asset", function()
		test.expect(function()
			assets:load_data("res://data/nothing.wdat")
		end).toThrow("does not exist")
		test.expect(function()
			assets:load_data("res://data/notes.txt")
		end).toThrow("is not a data asset")
		test.expect(function()
			assets:load_data("not|a|reference")
		end).toThrow("not an asset reference")
	end)
end)
