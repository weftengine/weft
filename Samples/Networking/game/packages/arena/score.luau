--!nonstrict
-- The score: replicated properties of a behaviour, which every program shows.
local hud = require("./hud")

local Score = {}

Score.properties = {
	red = { type = "number", default = 0, replicated = true },
	blue = { type = "number", default = 0, replicated = true },
}

function Score.on_update(self)
	hud.score(self.red, self.blue)
end

return Score
