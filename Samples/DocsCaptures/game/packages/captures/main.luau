-- The scene to run is the setting captures.scene (see record.sh): a file of scenes/.
settings:define("captures.scene", { type = "string", default = "hinge", help = "Which scene of scenes/ to run." })
require("./scenes/" .. settings:get("captures.scene"))
