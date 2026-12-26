# Audio internals

`Weft.Audio` sits directly on OpenAL Soft and its EFX extension. This page is how the mix is wired; what a game does with it is in the [Manual](../manual/audio/index.md).

## From C\#

The script calls have typed forms:

```csharp
AudioBus footsteps = audio.GetBus("footsteps");
footsteps.SetEffects([new AudioEffect(AudioEffectType.Echo, new Dictionary<string, float> { ["delay"] = 0.18f })]);
footsteps.SetFilter(new AudioFilter(AudioFilterType.Lowpass, gainHf: 0.3f));
audio.GetBus("music").DuckWhen(audio.GetBus("dialogue"), amount: 0.3f);
audio.DefineSnapshot("pause", new Dictionary<string, SnapshotBus> { ["music"] = new(0.3f) });
audio.PushSnapshot("pause", fade: 0.3f);
```

`AudioOptions.Hrtf` asks for HRTF when the context is made; `AudioSystem.Hrtf` changes it later with `alcResetDeviceSOFT`, which keeps sources and effect slots. `EngineSettings.ConnectAudio` sets it from the `audio.hrtf`
setting, which wins over the option.

## The device

The system plays on the default device. It asks for `ALC_CONNECTED` once a frame, and OpenAL Soft tells it when the user makes another device the default (`ALC_SOFT_system_events`). In both cases
`alcReopenDeviceSOFT` moves the device to the default one with its context, so voices, buses and effects go on as they were. With no device left the voices stand still, and a device is looked for once a second.
A game that starts on a machine without a device mixes into nowhere until it is started again.

Several systems can exist at once (a script makes its own with `AudioSystem.create`): OpenAL has one current context in the process, so each makes its own current (`MakeCurrent`) before it calls OpenAL.

## Sends

The context asks for four auxiliary sends (`ALC_MAX_AUXILIARY_SENDS`). Every source uses them the same way:

| Send | Slot | Filter on the send |
| --- | --- | --- |
| 0, 1 | The two reverb slots | Occlusion |
| 2 | First slot of its bus's chain, if any | Occlusion, the bus's `wet`, distance |
| 3 | First slot of the `master` chain, if any | Occlusion, the master's `wet`, distance |

A voice played on `master` uses send 3 only. A user's OpenAL configuration may grant fewer sends: the reverb comes first, then bus chains (needs 3), then the master chain (needs 4).

OpenAL attenuates a send by distance only for a reverb slot with a room rolloff. For chains the engine computes the clamped inverse-distance attenuation of the dry path itself (mono 3D sounds) and puts it in the send
filter's gain.

## Slots

- A chain is one effect slot per effect. Each slot's `AL_EFFECTSLOT_TARGET_SOFT` is the next one, so only the last reaches the output. `AL_EFFECTSLOT_AUXILIARY_SEND_AUTO` is off for them.
- A chain is replaced by making the new slots, moving the sources, then deleting the old ones (a slot in use cannot be deleted).
- The two reverb slots crossfade by slot gain, on an equal-power curve (`sin(w * pi / 2)` of a weight that moves linearly). A slot at weight 0 has no effect loaded, so OpenAL mixes nothing for it. When a third reverb is
  wanted while both sound, the quieter slot is drained over 150 ms and then reused.

## Gains and filters

`AudioSystem.MixGain` is the one place a source's gain is computed:

```text
voice volume x bus (volume, mute) x bus snapshots and ducks x master mute x master snapshots and ducks
```

`audio.volume` is the listener's gain, applied by OpenAL on top. Source gain reaches the sends too, so a silenced bus feeds nothing to its effects (their tails ring out).

The dry path's filter is the product, per band, of the bus's and master's `dry` level and filter, the active snapshots' filters and the voice's occlusion. All sources share one OpenAL filter object, because a
source copies a filter's values when it is set; the type (lowpass, highpass or bandpass) follows from which bands are below 1.

Snapshot and duck fades move a weight linearly in time and apply `value ^ weight`, which is linear in decibels; a value of 0 is treated as -60 dB until the weight reaches 1.

## Cost

A bus with no chain, filter, snapshot or duck makes no OpenAL object. A voice on it has its paths compared with what the source already has, and nothing is set. Ducking looks at the playing voices once a frame, for
each duck.

## Tests

`Tests/Weft.Audio.Tests` records the loopback device to a WAV file and measures it, HRTF included (OpenAL Soft renders HRTF on a loopback device when asked).
