# Sound Events (`.wsfx`)

Sound events (`.wsfx` XML files) wrap one or more audio clips with randomized volume/pitch, anti-repetition weighted selection, cooldowns, voice limits, 3D attenuation, and physics occlusion.

## Luau API (`audio`)

- `audio:play_event(path, entity)`: plays a `.wsfx` event (optionally attached to `entity` for 3D tracking) and returns an `AudioVoice` (inert if suppressed by cooldown or `maxVoices`).
- `audio:reload_events()`: clears cached `.wsfx` definitions.
