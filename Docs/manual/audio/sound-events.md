# Sound Events (`.wsfx`)

Sound events (`.wsfx` XML files) wrap one or more audio clips with randomized volume/pitch, anti-repetition weighted selection, cooldowns, voice limits, 3D attenuation, and physics occlusion.

## Luau API (`audio`)

- `audio:play_event(path, entity)`: plays a `.wsfx` event (optionally attached to `entity` for 3D tracking) and returns an `AudioVoice` (inert if suppressed by cooldown or `maxVoices`).
- `audio:reload_events()`: clears cached `.wsfx` definitions.

## Where an event sounds

An event plays as a voice like any other: it goes to the bus the event names, is placed by the nearest listener when it has an entity, and is colored by the reverb zone and muffled by occlusion. See
[the flow of a sound](index.md#the-flow-of-a-sound) for the picture.
