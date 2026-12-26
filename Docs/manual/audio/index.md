# Audio

Weft's audio system (powered by OpenAL Soft) plays WAV, FLAC, MP3, and Ogg Vorbis audio in 2D or 3D via the Luau global `audio`, with buses, effect chains, filters, mix snapshots, ducking, reverb zones, occlusion, and HRTF. For randomized/layered gameplay audio, see [Sound events](sound-events.md).

```lua
local horn = audio:load_sound("res://sounds/horn.ogg")
local voice = horn:play("vehicles", 0.8, 1.0, false, truck_entity) -- bus, volume, pitch, loop, entity

local music = audio:load_sound("res://music/field.ogg", true, false, true) -- stream, is_3d, loop
audio:get_bus("music").volume = 0.5
music:play("music")
```

> **Note:** OpenAL Soft is LGPL and ships as a replaceable shared library beside the executable (see `Legal/THIRD_PARTY_NOTICES.md`). If missing, `audio.is_active` is `false` and calls silently no-op. Sound follows the system's default output device; when a device is unplugged, voices go on with the next one, and pause while there is none. In `--headless` runs, a silent loopback mixer still advances playback time and voice state accurately.

![A diagram: a sound or a .wsfx event is played as a voice; its dry signal goes through its bus and the master to the output, and it also feeds the bus's chain of effects and two reverb slots; snapshots and ducking act on bus gains; the listener, occlusion and reverb zones change how the voice is heard](../../assets/diagrams/audio-flow.svg){ width="760" }

*Signal flow: dry audio passes through its bus and master; wet sends feed the bus effect chain and active reverb zones.*

## Loading sounds and voices

`audio:load_sound(path, stream?, is_3d?, loop?)` reads through the virtual file system (`res://`, `mod://<id>/`, `user://`, packs, and zips—raw disk paths are rejected) and detects format from file contents.

- **Streaming:** `stream = false` decodes the whole file into memory; `stream = true` decodes on the fly (ideal for music/ambience). Multi-channel files (>2 channels, up to 32) fold down to stereo.
- **Imported sounds:** If a sound was [imported](../assets/import.md) as `.wsnd`, `load_sound` transparently loads the artifact (honouring `preload="pcm"` and `stream="true"` import settings).
- **Voice lifetime:** `sound:play(bus?, volume?, pitch?, loop?, entity?)` returns an `AudioVoice`. Non-looping voices play to completion even if you drop the handle; **looping and paused voices stop when their handle is garbage-collected**, so keep a reference. Destroying a sound stops all its voices.

| `AudioVoice` member | Description |
| --- | --- |
| `volume`, `pitch` | Gain and playback speed multiplier. |
| `paused`, `is_playing` | Playback state. |
| `position` | Current playback position in seconds. |
| `min_distance`, `max_distance` | Distance attenuation bounds (defaults `1` m and `10000` m; also settable on sounds). |
| `occlusion`, `muffling` | Enable physics occlusion raycasts; read current muffling factor `[0, 1]`. |
| `stop()` | Stops the voice immediately. |

## 3D audio and listeners

Attach an `AudioListener` component (`Index`, default `0`; up to 8 listeners for split-screen) to an entity—it faces local `-Z` with `+Y` up, matching cameras.

```lua
local ear = world:create_entity("ear")
world:set(ear, world:component("Transform"), { Position = Vector3(0, 0, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:add(ear, world:component("AudioListener"))
```

- **Large-world precision:** Each 3D voice is transformed relative to its nearest `AudioListener` in double precision before passing to OpenAL, avoiding jitter far from the origin.
- **Attenuation & Doppler:** Clamped inverse-distance rolloff between `min_distance` and `max_distance`; relative velocity drives Doppler (clamped to `300` m/s to prevent teleport spikes). Passing no `entity` (or loading with `is_3d = false`) plays non-positionally.

## Buses and player settings

`audio:get_bus(name)` returns (or creates) a named bus; `"master"` (or `""`) is the master bus (`audio.volume` mirrors `master.volume`). Final voice gain multiplies voice volume × bus volume × master volume × active snapshots × ducking.

| Bus member | Default | Description |
| --- | --- | --- |
| `volume` | `1` | Bus gain multiplier. |
| `muted` | `false` | Silences the bus. |
| `set_paused(bool)` / `stop_all()` | | Pauses or stops all voices on the bus. |
| `dry` / `wet` | `1` / `1` | Dry signal level and effect-chain send level (`[0, 1]`). |
| `set_effects(list)`, `clear_effects()`, `effect_count` | none | Serial chain of up to 8 bus effects. |
| `set_filter(filter \| nil)` | none | Dry-signal frequency filter. |
| `duck_when(trigger_bus, opts \| nil)` | none | Sidechain volume reduction. |

**Persistent settings:** `audio.volume` binds automatically to the engine's [settings](../settings/index.md#the-engines-settings). Defining a number setting named `audio.bus.<name>` (e.g., `audio.bus.music`) persists and applies that bus's volume automatically.

## Effects and filters

### Bus effect chain

Each bus supports up to 8 chained effects fed at the bus's `wet` level (set `dry = 0` for insert-style effects like distortion, EQ, or compression). Calling `set_effects` cuts any decaying tail from the old chain.

```lua
local tunnel = audio:get_bus("footsteps")
tunnel:set_effects({
	{ type = "echo", delay = 0.18, lr_delay = 0.1, feedback = 0.45 },
	{ type = "reverb", preset = "cave" },
})
tunnel.wet = 0.8
```

| `type` | Parameters (ranges) |
| --- | --- |
| `echo` | `delay` (`0..0.207` s), `lr_delay` (`0..0.404` s), `damping` (`0..0.99`), `feedback` (`0..1`), `spread` (`-1..1`) |
| `chorus`, `flanger` | `waveform` (`0` sine, `1` triangle), `phase` (`-180..180`), `rate` (`0..10` Hz), `depth` (`0..1`), `feedback` (`-1..1`), `delay` (chorus `0..0.016` s, flanger `0..0.004` s) |
| `distortion` | `edge` (`0..1`), `gain` (`0.01..1`), `lowpass_cutoff`, `eq_center`, `eq_bandwidth` (`80..24000` Hz) |
| `equalizer` | `low_gain`, `mid1_gain`, `mid2_gain`, `high_gain` (`0.126..7.943`), `low_cutoff` (`50..800`), `mid1_center` (`200..3000`), `mid2_center` (`1000..8000`), `high_cutoff` (`4000..16000`), `mid1_width`, `mid2_width` (`0.01..1`) |
| `compressor` | `on_off` (boolean) |
| `reverb` | `preset` ([Reverb zones and occlusion](#reverb-zones-and-occlusion)), `density`, `diffusion`, `gain`, `gain_hf`, `gain_lf`, `echo_depth`, `modulation_depth` (`0..1`), `decay_time` (`0.1..20` s), `decay_hf_ratio`, `decay_lf_ratio` (`0.1..2`), `reflections_gain` (`0..3.16`), `reflections_delay` (`0..0.3` s), `late_reverb_gain` (`0..10`), `late_reverb_delay` (`0..0.1` s), `echo_time` (`0.075..0.25` s), `modulation_time` (`0.04..4` s), `air_absorption_gain_hf` (`0.892..1`), `hf_reference` (`1000..20000` Hz), `lf_reference` (`20..1000` Hz), `room_rolloff_factor` (`0..10`), `decay_hf_limit` (boolean) |

### Bus filters

`bus:set_filter(tbl)` filters the dry signal (`nil` clears it); gains are `[0, 1]` (`gain_hf` > ~5 kHz, `gain_lf` < ~250 Hz):

- `lowpass`: `gain`, `gain_hf`
- `highpass`: `gain`, `gain_lf`
- `bandpass`: `gain`, `gain_lf`, `gain_hf`

## Snapshots and ducking

**Snapshots** apply temporary named volume/filter overrides across buses, fading evenly in decibels on real time (even when `time_scale` is `0`):

```lua
audio:define_snapshot("pause", {
	buses = {
		music = { volume = 0.3, filter = { type = "lowpass", gain_hf = 0.2 } },
		sfx = { volume = 0 },
	},
})
audio:push_snapshot("pause", 0.3)   -- fade in (s)
audio:pop_snapshot("pause", 0.3)    -- fade out (s)
```

Active snapshots multiply together (`audio.snapshots` lists active names).

**Ducking** attenuates one bus whenever any unpaused voice plays on another (cannot target self or `master`):

```lua
local music = audio:get_bus("music")
music:duck_when(audio:get_bus("dialogue"), { amount = 0.3, attack = 0.1, release = 0.6 })
```

## HRTF

Binaural headphone spatialization is controlled immediately by the `audio.hrtf` setting (`"auto"` default, `"on"`, or `"off"`). Inspect `audio.hrtf_status` and `audio.hrtf_name` for the active OpenAL Soft state.

## Reverb zones and occlusion

- **`ReverbZone` component:** Entity-centered box (`HalfExtents` × entity scale) with `Preset` (`generic`, `room`, `hallway`, `garage`, `barn`, `hangar`, `cave`, `forest`, `plain`, or `off`), `Priority` (highest wins, then smallest volume), `Level` (wet dB offset), and `FadeTime` (seconds; `0` defaults to `1` s, `< 0` snaps instantly). Read `audio.current_reverb` and `audio.reverb_fade`.
- **Occlusion:** Set `voice.occlusion = true` on a positional voice to cast one physics ray per frame from the nearest listener (ignoring sensors and the voice's own body). Blocked rays smoothly apply low-pass filtering and attenuation (`voice.muffling` in `[0, 1]`).

## Current limitations

Not yet implemented: authored snapshot assets / editor mix UI, amplitude-based sidechain ducking (ducking tracks active voices), EAX reverb pan vectors, multi-ray geometry occlusion, automatic playback of imported loop points / LUFS normalization, audio recording, sound banks, and viewport audio outside Play mode.

**From C#:** [Audio internals](../../engine/audio.md).
