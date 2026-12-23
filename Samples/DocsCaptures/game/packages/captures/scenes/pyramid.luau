--!strict
-- The pyramid of the physics page: fifteen crates and a heavy ball (800 kg at 24 m/s). The scene settles after about 3 s.
local stage = require("../stage")

stage.set(Vector3(2.5, 4.2, 11.5), Vector3(0.8, 1.3, 0), 48)
for row = 0, 4 do
	for i = 0, 4 - row do
		stage.body("crate " .. row .. "," .. i, "cube", if row % 2 == 0 then "orange" else "blue", Vector3((i - (4 - row) / 2) * 1.05, 0.5 + row, 0), Vector3(1, 1, 1), 20)
	end
end
stage.body("ball", "sphere", "grey", Vector3(-9, 1.6, 0.1), Vector3(1.2, 1.2, 1.2), 800, { InitialLinearVelocity = Vector3(24, 0, 0), LinearDamping = 0, AngularDamping = 0 })
return true
