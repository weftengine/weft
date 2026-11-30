--!strict
-- String tables (.wloc) as scripts load them: assets:load_strings over the fixture folder beside this file.
local test = require("@engine/test")

-- Only in hosts that give the tests an asset library (the runtime does, over the fixture; the scripting tests' host does not).
if assets == nil then
	return
end

test.describe("assets:load_strings", function()
	test.it("gives the table of the ids and their texts", function()
		local fr = assets:load_strings("res://text/fr.wloc")

		test.expect(fr["menu.play"]).toBe("Jouer")
		test.expect(fr["menu.quit"]).toBe("Quitter")
		test.expect(fr["nothing"]).toBeNil()
	end)

	test.it("keeps the placeholders in the text: filling them in is for the code that shows it", function()
		local fr = assets:load_strings("res://text/fr.wloc")

		test.expect(fr["hud.greeting"]).toBe("Bonjour, {player} !")
	end)

	test.it("gives the other form of an entry with plural forms", function()
		local fr = assets:load_strings("res://text/fr.wloc")

		test.expect(fr["inventory.coins"]).toBe("{count} pièces")
	end)

	test.it("lists every id with pairs", function()
		local ids: { string } = {}
		for id, text in assets:load_strings("res://text/fr.wloc") do
			table.insert(ids, id)
			test.expect(type(text)).toBe("string")
		end
		table.sort(ids)

		test.expect(ids).toEqual({ "hud.greeting", "inventory.coins", "menu.play", "menu.quit" })
	end)

	test.it("takes a uid or a reference as well as a path", function()
		test.expect(assets:load_strings("uid://4k2m9x7q1w3zh")["menu.play"]).toBe("Jouer")
		test.expect(assets:load_strings("res://old/place/fr.wloc|uid://4k2m9x7q1w3zh")["menu.play"]).toBe("Jouer")
		test.expect(assets:load_strings(assets:ref_of("res://text/fr.wloc"))["menu.quit"]).toBe("Quitter")
	end)

	test.it("reads each file as it is: tables of one language in other files are not merged in", function()
		test.expect(assets:load_strings("res://text/en.wloc")["menu.play"]).toBe("Play")
		test.expect(assets:load_strings("res://text/en.wloc")["menu.quit"]).toBeNil()
	end)

	test.it("raises an error that names the file when the document breaks a rule", function()
		test.expect(function()
			assets:load_strings("res://text/broken.wloc")
		end).toThrow("broken.wloc")
		test.expect(function()
			assets:load_strings("res://text/broken.wloc")
		end).toThrow("used twice")
	end)

	test.it("raises an error for a file that is missing or not a string table", function()
		test.expect(function()
			assets:load_strings("res://text/nothing.wloc")
		end).toThrow("does not exist")
		test.expect(function()
			assets:load_strings("res://data/notes.txt")
		end).toThrow("is not a string table")
		test.expect(function()
			assets:load_strings("not|a|reference")
		end).toThrow("not an asset reference")
	end)
end)
