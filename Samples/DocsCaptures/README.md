# DocsCaptures

The scenes that the manual's animated pictures are recorded from: small Luau scenes (`game/packages/captures/scenes/`) over a shared stage (`stage.luau`: a floor, a sun, a camera, a fixed exposure) and, for the joints, a script that draws the editor's joint gizmos on the moving bodies (`gizmos.luau`).

```sh
dotnet build Source/Weft.Runtime -c Release
Samples/DocsCaptures/record.sh hinge out/hinge.gif 4 4 600x375    # scene, file, seconds to skip, seconds to record, size
```

`record.sh` runs the scene headless with `--record` and turns the frames into a GIF with ffmpeg (a palette made for the frames, then the frames dithered with it). The scene is chosen by the setting `captures.scene`, which the script writes into a scratch user folder. The scenes that loop (the joints, the animation) are recorded for whole periods, after a few seconds that let them settle.

A sample: run it by hand; CI does not run it. The models are the manual's [example models](../../Docs/assets/examples/README.md).

The `terrain` scene (a hill and a valley with three layers and a low sun) is a still, not a GIF: it is taken with `--screenshot` (`Weft.Runtime --game Samples/DocsCaptures/game --headless --size 1280x720 --frames 120 --screenshot <file>`, with `captures.scene` set to `terrain` as above) and kept as a JPEG in `Docs/assets/screenshots/terrain/`. Its heightmap, splat map and the three layer textures in `game/terrain/` are generated noise, so they carry no licence.
