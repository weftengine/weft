# Audio

`Weft.Audio` is the game's sound: **OpenAL Soft** behind one `AudioSystem`, playing WAV, FLAC, MP3 and Ogg Vorbis files in 3D around the entity that has an `AudioListener`, on buses with effects, snapshots and ducking, with crossfading reverb zones, occlusion and binaural (HRTF) rendering.
In a game, scripts see it as the global `audio`.

> OpenAL Soft is LGPL, so it is its own shared library beside the program (`libopenal.so.1`, `OpenAL32.dll`, `libopenal.1.dylib` in `ThirdParty/openal-soft/lib`), loaded at run time and replaceable: see `Legal/THIRD_PARTY_NOTICES.md`
> for what a game that ships it does. Without the library `audio.is_active` is false: every call does nothing and returns an inert object, and the game runs in silence (the log says so once).
> The files are decoded by dr_wav, dr_flac, dr_mp3 and stb_vorbis in our `audio_decode` library ([Native libraries](../../engine/native/native-libraries.md)).

```lua
local horn = audio:load_sound("res://sounds/horn.ogg")   -- a file from the game or a mod
local voice = horn:play("vehicles", 0.8, 1.0, false, truckEntity)   -- bus, volume, pitch, loop, entity
audio:get_bus("music").volume = 0.5

local music = audio:load_sound("res://music/field.ogg", true, false, true)   -- stream, is_3d, loop
music:play("music")
```

**Another audio engine.** There is no backend layer: the engine has one audio library. Middleware such as FMOD or Wwise is built around authored events, which a "play a file" API does not cover, so a shared seam
would only get in the way; a game that needs one replaces `Weft.Audio`.

## The system

`new AudioSystem(world, options, files)` (a session makes it for you): the device and context start with it; `audio.is_active` says whether they did (no library, a library that cannot start: both give an inactive
system and a line in the log). `Update(dt)` is called once a frame **after** the world has progressed (`ScriptSession.Progress` does), because it reads world transforms.

`AudioOptions`: the output, the sample rate (48 kHz), and the Doppler and rolloff scales and the distance factor.
- `AudioOutput.Default` is the platform's device, in real time. With no device at all the system mixes into nowhere and says so.
- `AudioOutput.None` is OpenAL Soft's **loopback** device: nothing is played, but `Update(dt)` mixes the `dt` seconds it is given and drops the samples, so sounds start, loop and end exactly as they would be heard.
  Headless runs, script tests and the editor (when not playing) use it, and it needs no sound card.
- `AudioOutput.WavFile` is the same, written to `WavPath` as a 32-bit float WAV when the system is disposed: what the tests record and measure.

`audio.volume` is the master volume (the listener's gain, which is also the volume of the `master` bus).

The player's volumes are [settings](../settings/index.md#the-engines-settings): the setting `audio.volume` sets the master volume at the start and whenever it changes, and a game that defines a number setting
`audio.bus.music` (`settings:define("audio.bus.music", { type = "number", default = 1, min = 0, max = 1 })`) gets the volume of the bus `music` kept in the player's file and applied from the start.

**Files.** Sounds are read through the game's virtual file system: `res://`, `mod://<id>/`, packs and zips, so a mod brings its sounds and a pack can hold them. **Only virtual paths are read**: a path with no
`scheme://` is an error, so a script cannot ask for a file by its place on the disk. (A mod can still read any `res://`, `mod://` or `user://` file: the audio classes do not know which mod called them, like the UI and model classes.) The format is told from the file's first bytes, not its name. A file that is missing or is not audio we read is an error with the reason.
OpenAL's current context is process-wide: **one audio system per process**.

**Loading.** `load_sound(path, stream, is_3d, loop)` decodes the whole file into one OpenAL buffer, unless `stream` is true: then the file stays in memory and each voice decodes it as it plays, into four buffers of a
quarter of a second (music, long ambience). Files with more than two channels are folded down to stereo (a file that claims more than 32 is not opened).

## Imported sounds

A sound that was [imported](../assets/import.md) (`imported/sounds/door.ogg.wsnd`, [format](../../engine/content/binary-formats.md#wsnd-sound-v1)) loads from that: `load_sound("res://sounds/door.ogg")` takes the artifact when
there is one and the source file when there is not (a game in development that was never imported), and a shipped game, whose pack holds only the artifact, loads the same. The artifact holds the sound file as it was
(decoded at load as always) or, imported with `preload="pcm"`, 16-bit samples that go to the buffer with no decoder. A sound imported with `stream="true"` streams even when the call does not say so; a call with
`stream` true streams any sound, a sound of samples too (it is wrapped in a WAV header in memory).

What the import measured is on the loaded sound (`AudioSound.Imported`, null for a source that was not imported): the length, the loop points in frames (the sidecar's, or the ones the sound file declares), the
integrated loudness in LUFS and the peak. Playing does **not use them yet**: a looping voice still loops the whole sound, and nothing balances sounds by their loudness; the sound events that come next do. A
file that lies about its length (a header that claims more frames than it holds) cannot make the loader decode more than the length the import measured.

## The flow of a sound

A game that wants a footstep to sound a little different each time does not call `play` on a file: it makes a [sound event](sound-events.md) (**+ > Sound event** in the editor's Assets panel) and plays that.

![A diagram: a sound or a .wsfx event is played as a voice; its dry signal goes through its bus and the master to the output, and it also feeds the bus's chain of effects and two reverb slots; snapshots and ducking act on bus gains; the listener, occlusion and reverb zones change how the voice is heard](../../assets/diagrams/audio-flow.svg){ width="760" }

*What happens to a sound. Solid arrows carry the sound: a voice's dry signal goes through its bus and the master, and it also feeds the bus's effect chain and the reverb slots. Dashed ones change it: the nearest listener places the voice in 3D, a wall muffles it, the reverb zone around the listener picks the reverb, and snapshots and ducking turn bus gains. The bus names (`music`, `vehicles`, `ui`) are the game's own: the engine defines none.*

A worked example you can hear (or, headless, check by what it prints): a listener, a looping 440 Hz beep 20 m to the left on a bus of its own, and changes to the voice over a second and a half. The sound is a one-second mono WAV the script's package carries as `sounds/beep.wav`.

```lua
local Transform = world:component("Transform")
local AudioListener = world:component("AudioListener")

-- The ear: an entity with an AudioListener at the origin, looking along -Z.
local ear = world:create_entity("ear")
world:set(ear, Transform, { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:add(ear, AudioListener)

-- A source 20 m to the left, on its own bus.
local lamp = world:create_entity("lamp")
world:set(lamp, Transform, { Position = Vector3(-20, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })

local beep = audio:load_sound("res://sounds/beep.wav", false, true, true)   -- stream, is_3d, loop
audio:get_bus("effects").volume = 0.5
local voice = beep:play("effects", 0.8, 1.0, true, lamp)                      -- bus, volume, pitch, loop, entity
print("active:", audio.is_active, "playing:", voice.is_playing)

task.delay(0.5, function()
	voice.pitch = 1.5
	print("pitch:", voice.pitch, "position:", voice.position > 0.4)
end)
task.delay(1, function()
	audio:get_bus("effects").muted = true
	print("muted:", audio:get_bus("effects").muted)
end)
task.delay(1.5, function()
	voice:stop()
	print("stopped, playing:", voice.is_playing)
end)
```

With a sound card the beep is in the left speaker and quiet (20 m away), a fifth higher at 0.5 s, silent at 1 s when the bus is muted, and stopped at 1.5 s.

## Try it

- Move `lamp` to `Vector3(0, 0, -5)` (in front of the listener): the beep is now in both speakers and louder. A sound is louder the nearer it is, down to `min_distance` (1 m).
- Remove the `entity` argument from `play`: the voice is no longer positional and plays at its volume wherever the listener is.
- Add a second `audio:get_bus("music")` with `volume = 0.2` and play a looping sound on it: its gain is the voice's volume times the bus's times the master's.
- Run with `--headless`: nothing is played (the loopback device mixes and drops the samples) but `is_playing`, `position` and the signals behave as with a sound card.

## 3D, the listener and far from the origin

An entity with the `AudioListener` component (`Index`, 0 by default) is the ear: it looks along its local -Z with +Y up, as a camera does. Up to eight listeners (split screen). **OpenAL's own listener stays at the origin.**
Each voice is placed relative to the **nearest** `AudioListener`, in that listener's frame, taken in double precision and then narrowed, so a source 10 000 km from the origin is as exact as one near it. The voice's velocity
relative to that listener drives the Doppler effect (clamped to 300 m/s: a teleport must not shift the pitch to nonsense).

A voice is positional when its sound is 3D and it has an entity (the last argument of `play`): each frame it is placed at that entity's world transform. A sound loaded with `is_3d = false` is not. Sound fades with distance by
OpenAL's inverse-distance rolloff, clamped: no quieter-than-full inside `min_distance` (1 m), no quieter than it is at `max_distance` (10 000 m). Set them on a sound (`sound.min_distance`, `sound.max_distance`: every voice
it makes starts with them) or on one voice.

## Voices

`AudioVoice` is what is playing: `sound:play(bus, volume, pitch, loop, entity)`. `volume`, `pitch`, `paused`, `is_playing`, `position` (seconds), `min_distance`, `max_distance`, `occlusion`, `muffling`, `stop()`.
**Letting go:** a sound that does not loop plays to its end whether you keep the voice or not; a looping sound is stopped when the voice is destroyed, which is when a script drops it, so keep the voice of whatever loops.
Destroying a sound cuts every voice that is playing it.

## Buses

`audio:get_bus(name)` returns the bus of that name (the same object each time): `master` or an empty name is the whole mix, and any other name is a bus of your own, made on first use, that sounds are played on
(`sound:play("vehicles")`). The engine defines no other bus.

| Member | Default | |
| --- | --- | --- |
| `volume` | `1` | The bus's volume. On `master` it is `audio.volume`. |
| `muted`, `set_paused(bool)`, `stop_all()` | | Silence, pause or stop everything on the bus. |
| `dry` | `1` | Level of the unprocessed sound, 0 to 1. |
| `wet` | `1` | Level the voices feed the effect chain at, 0 to 1. |
| `set_effects(list)`, `clear_effects()`, `effect_count` | none | The [effect chain](#effects-on-a-bus). |
| `set_filter(filter)` | none | A [filter](#filters) on the dry sound. |
| `duck_when(bus, options)` | none | [Ducking](#ducking). |

A voice's gain is its volume times its bus's and the master's, times what [snapshots](#snapshots) and [ducking](#ducking) make of them.

## Effects on a bus

A bus may have a chain of up to 8 effects. Its voices play **dry** as before and also feed the chain's first effect at the `wet` level; each effect feeds the next, and the last one is heard beside the dry sound.

```lua
-- Footsteps in a tunnel.
local tunnel = audio:get_bus("footsteps")
tunnel:set_effects({
	{ type = "echo", delay = 0.18, lr_delay = 0.1, feedback = 0.45 },
	{ type = "reverb", preset = "cave" },
})
tunnel.wet = 0.8
audio:load_sound("res://sounds/step.wav"):play("footsteps")
```

- An effect gets only what the one before it made: in the example the reverb is heard on the echoes, and the echo itself is not heard apart from it. The unprocessed step is the dry sound.
- For an effect that replaces the sound (equalizer, distortion, compressor) set `dry = 0`, so that you hear only the processed one.
- Positional voices feed a chain less the farther they are, as their dry sound fades. An effect's output is not placed in 3D the way the voice is.
- Setting a chain again cuts whatever the old one was still sounding.
- The `master` bus can have a chain too: every voice feeds it (beside its own bus's chain, not after it).

An effect is a table with a `type` and any of its parameters. An unknown name or a value out of range is an error that says the range. Parameters left out have OpenAL's defaults.

| `type` | Parameters (range) |
| --- | --- |
| `echo` | `delay` (0 to 0.207 s), `lr_delay` (0 to 0.404 s), `damping` (0 to 0.99), `feedback` (0 to 1), `spread` (-1 to 1) |
| `chorus`, `flanger` | `waveform` (0 sine, 1 triangle), `phase` (-180 to 180), `rate` (0 to 10 Hz), `depth` (0 to 1), `feedback` (-1 to 1), `delay` (chorus 0 to 0.016 s, flanger 0 to 0.004 s) |
| `distortion` | `edge` (0 to 1), `gain` (0.01 to 1), `lowpass_cutoff`, `eq_center`, `eq_bandwidth` (80 to 24000 Hz) |
| `equalizer` | `low_gain`, `mid1_gain`, `mid2_gain`, `high_gain` (0.126 to 7.943), `low_cutoff` (50 to 800), `mid1_center` (200 to 3000), `mid2_center` (1000 to 8000), `high_cutoff` (4000 to 16000), `mid1_width`, `mid2_width` (0.01 to 1) |
| `compressor` | `on_off` (boolean) |
| `reverb` | `preset` (a [reverb preset](#reverb-zones)) to start from, and `density`, `diffusion`, `gain`, `gain_hf`, `gain_lf`, `echo_depth`, `modulation_depth` (0 to 1), `decay_time` (0.1 to 20 s), `decay_hf_ratio`, `decay_lf_ratio` (0.1 to 2), `reflections_gain` (0 to 3.16), `reflections_delay` (0 to 0.3 s), `late_reverb_gain` (0 to 10), `late_reverb_delay` (0 to 0.1 s), `echo_time` (0.075 to 0.25 s), `modulation_time` (0.04 to 4 s), `air_absorption_gain_hf` (0.892 to 1), `hf_reference` (1000 to 20000 Hz), `lf_reference` (20 to 1000 Hz), `room_rolloff_factor` (0 to 10), `decay_hf_limit` (boolean) |

### Filters

`bus:set_filter` puts one filter on the dry sound of the bus; `nil` removes it. The `gain` is the overall level, `gain_hf` the level above about 5000 Hz, `gain_lf` below about 250 Hz, each 0 to 1.

| `type` | Fields |
| --- | --- |
| `lowpass` | `gain`, `gain_hf` |
| `highpass` | `gain`, `gain_lf` |
| `bandpass` | `gain`, `gain_lf`, `gain_hf` |

```lua
-- A voice on a radio: thin at both ends.
audio:get_bus("radio"):set_filter({ type = "bandpass", gain_lf = 0.1, gain_hf = 0.1 })
audio:load_sound("res://sounds/dispatch.ogg", false, false):play("radio")
```

A filter does not touch the effect chain or the reverb. It multiplies with the master's filter, with a snapshot's and with [occlusion](#occlusion).

## Snapshots

A snapshot is a named change to the mix that a script turns on and off, such as a pause menu that muffles the game. For each bus it names, it multiplies the `volume` (the bus's own stays as it is) and may add a filter.

```lua
audio:define_snapshot("pause", {
	buses = {
		music = { volume = 0.3, filter = { type = "lowpass", gain_hf = 0.2 } },
		sfx = { volume = 0 },
	},
})

audio:push_snapshot("pause", 0.3)   -- fade in over 0.3 s (0 or left out: at once)
audio:pop_snapshot("pause", 0.3)
```

- A fade is even in decibels, and runs on real time: it works while the game's time scale is 0.
- Several active snapshots multiply. `audio.snapshots` lists the pushed ones.
- A name is pushed or not: pushing twice and popping once removes it. A push during a fade out turns the fade round.
- Snapshots are defined by scripts; there is no asset file for them.

## Ducking

Ducking turns one bus down while another is playing, such as music under dialogue.

```lua
local music = audio:get_bus("music")
music:duck_when(audio:get_bus("dialogue"), { amount = 0.3, attack = 0.1, release = 0.6 })
music:duck_when(audio:get_bus("dialogue"), nil)   -- remove it
```

While any voice plays on `dialogue` and is not paused, `music` is multiplied by `amount` (0.3), reached over `attack` (0.1 s) and let go over `release` (0.6 s), evenly in decibels. It follows voices, not how loud they
are: a silent part of a line still ducks. A bus cannot duck itself, and the `master` bus neither ducks nor triggers ducking.

## HRTF

HRTF (head-related transfer functions) renders 3D sound for **headphones**: a sound to one side reaches both ears, delayed and filtered as by a head. The player's choice is the setting `audio.hrtf`:

| `audio.hrtf` | |
| --- | --- |
| `auto` (default) | OpenAL Soft decides: on when the device reports headphones, or as the user's OpenAL configuration says. |
| `on` | Asked for. |
| `off` | Plain stereo panning. |

It takes effect at once. `audio.hrtf_status` says what happened (`enabled`, `disabled`, `denied`, `required`, `headphones detected`, `unsupported format`, or `unavailable` without audio), and `audio.hrtf_name` the
data set in use. The engine ships no data set of its own: OpenAL Soft has one built in, and uses one installed on the player's system when there is one.

## Reverb zones

The `ReverbZone` component is a box centered on its entity (`HalfExtents`, scaled by the entity's scale) with a `Preset`, a `Priority`, a `Level` (dB added to the wet level) and a `FadeTime`. Where the first listener is in several,
the highest priority wins, then the smallest. The presets are `generic`, `room`, `hallway`, `garage`, `barn`, `hangar`, `cave`, `forest` and `plain` (`off` outside every zone): our own approximations of those spaces, to be tuned by ear.

When the zone changes, the old reverb fades out and the new one in over the new zone's `FadeTime` (seconds; `0` is the default of 1 s, a negative value switches at once). Leaving every zone uses the fade of the one left.
`audio.current_reverb` is the preset that wins (the new one as soon as the fade starts), and `audio.reverb_fade` how far the fade is, 0 to 1. A third change during a fade lets the quieter of the two go first, so nothing jumps.
What the listener is in when the game starts is heard at once.

## Occlusion

A voice with `occlusion = true` and an entity, in an audio system with its `physics` set (`audio.physics = physics`; a session does), casts a ray from the nearest listener to the voice each frame and, when something blocks
the way, puts a low-pass and an attenuation on its direct sound and its reverb send (OpenAL's filters), moving smoothly toward the target (`8 · dt` a frame). `voice.muffling` is how much (0 to 1). The ray ignores sensors
and passes the voice's own body; it is one ray, so a source behind a thin pole is not muffled and behind a thick wall is.

## Not done

Snapshot assets and editing the mix in the editor, a sidechain that follows loudness (ducking follows voices), pan vectors of the EAX reverb, geometry-based occlusion, loop points played as the import has them, loudness balancing,
recording, sound banks, and audio in the editor's own viewport (the editor plays sound in play mode only).

For the C# side (sends, slots, how a gain is computed) see [Audio internals](../../engine/audio.md).
