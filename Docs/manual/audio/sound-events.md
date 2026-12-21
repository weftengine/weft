# Sound Events (`.wsfx`)

Sound events (`.wsfx` XML files) wrap one or more audio clips with randomized volume/pitch, anti-repetition weighted selection, cooldowns, voice limits, 3D attenuation, and physics occlusion.

## Making one

In the editor, press **+** in the Assets panel and choose **Sound event**: it writes a `.wsfx` with no clip yet and every setting written out at its default. Open it in a text editor and add one `<Clip path="res://..."/>` line for each sound
(a `weight` makes a clip more or less likely); the settings and the file's layout are in [the format](../assets/formats.md#implemented-formats). The file has a UID like any asset, and an asset field for sound events offers it.

```xml
<SoundEvent version="1" bus="sfx" is3d="true" volumeMin="0.8" volumeMax="1" pitchMin="0.9" pitchMax="1.1" cooldown="0.15" maxVoices="4">
  <Clip path="res://sounds/step1.wav" weight="2"/>
  <Clip path="res://sounds/step2.wav"/>
</SoundEvent>
```

## Luau API (`audio`)

- `audio:play_event(path, entity)`: plays a `.wsfx` event (optionally attached to `entity` for 3D tracking) and returns an `AudioVoice` (inert if suppressed by cooldown or `maxVoices`).
- `audio:reload_events()`: clears cached `.wsfx` definitions.

## Where an event sounds

An event plays as a voice like any other: it goes to the bus the event names, is placed by the nearest listener when it has an entity, and is colored by the reverb zone and muffled by occlusion. See
[the flow of a sound](index.md#the-flow-of-a-sound) for the picture.
