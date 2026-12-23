# Path tracer

The path tracer draws the scene the way light really moves in it: a ray leaves the camera, hits a surface, and the engine follows it bounce after bounce (towards the sun, towards the lamps, towards the sky) until it has found
the light that reaches the pixel. One ray per pixel is noisy; the engine draws a new one every frame and keeps their average, so **a camera that stands still sees the picture sharpen** until it is clean.

It is a **reference**, not a way to play: it shows what the scene's light should look like (light that bounces off a wall onto the next one, contact shadows in corners, the inside of a room under a sunlit sky), and
it is what to compare the real-time lighting with. It needs a graphics card that can trace rays (any NVIDIA RTX, AMD RDNA 2 or later, and Intel Arc); on any other it does nothing and the usual picture is drawn.

## Turning it on

In the dev overlay (F1), under *Lighting*, the *Path tracer* checkbox appears when the card supports it. A line under it says `samples 128 / 4096`: how many rays each pixel has averaged, out of the target. In a game where things move, tick *Freeze the world* under *Debug* first: the game stops, nothing moves, and the average grows to the target.

In code, it is `RenderSettings.PathTracing` (off by default):

```csharp
view.Settings.PathTracing = true;
view.Settings.PathTracerSamples = 1024;    // stop at this many samples per pixel (default 4096)
```

| Setting | Default | |
| --- | --- | --- |
| `PathTracing` | `false` | Draw with the path tracer. |
| `PathTracerSamples` | `4096` | Samples per pixel to gather; at the target the picture stays as it is, at no cost but the final steps of the frame. |
| `PathTracerMaxBounces` | `8` | How many times a ray may bounce. 1 is direct light only (the sun and the lamps, with their shadows); 2 adds the light that bounces once, and so on. |
| `PathTracerClamp` | `0` | The brightest value (after the exposure) one sample may have, 0 for no limit. A low value hides the bright specks (fireflies) a rare path leaves in a dark corner, at the price of a little less light. |

## What it draws, and what it leaves out

The path tracer takes the same inputs as the normal picture: materials (base color, metallic, roughness, normal maps, emission, the clearcoat, sheen, anisotropy and specular layers), the sun and its size
(`RenderSettings.SunAngularDiameter`), point and spot lights and their `SourceRadius` (a lamp with a radius casts a soft shadow, as with [ray-traced shadows](ray-traced-shadows.md)), the atmosphere or the environment map for
the sky, the exposure, [bloom](post-processing.md) and the tone mapper. It does not use the shadow maps, the ambient occlusion or the temporal anti-aliasing: the rays find all that themselves.

* A **cut-out** (masked) surface is cut by its texture's alpha, and a **see-through** (blended) one lets through as much light as its alpha leaves.
* A material with the **unlit** flag shines with its base color.
* A [material graph](materials.md) or a [custom shader](custom-material-shaders.md) is not run: the surface is drawn with its plain material, and the occlusion texture is not used (the rays find the occlusion).
* `CastsShadows` is honoured per light and for the sun; `graphics.shadows` does not matter.
* Light that reaches a surface *only* by bouncing is found by chance: a room lit by a small window, or the inside of a building under the sky, takes many more samples than an open scene, and until then it is speckled.
* The debug draw, the user interface and the dev overlay are drawn over the picture as usual.

## Pictures to keep: `--path-trace`

`Weft.Runtime --headless --screenshot` with `--path-trace <samples>` writes an image made by the path tracer. The game runs a few frames to build its scene, then **its time stops** (nothing moves, so the picture can
converge) once its models are loaded, and the frames go on until every pixel has that many samples:

```sh
Weft.Runtime --game <folder> --headless --size 1920x1080 --path-trace 1024 --screenshot reference.png
```

`--frames` is the most frames it runs (by default the samples plus 32); `--overlay` draws the dev overlay in the image. It needs a GPU with ray queries: it says so and stops on one without. To compare, take the usual
picture of the same game with the same `--size` and without `--path-trace`.

## Limits

* Anything that changes the picture (the camera moves, a lamp flickers, an object moves, the sun goes round) starts the average again, so a game that moves is shown with one sample a pixel: one noisy ray. *Freeze the world* in the dev overlay stops the game so that it can converge (the camera stops too: put it where you want it first). A texture that
  streams in does not start it again.
* The sky is not sampled as a light: the sun and the lamps are, the rest of the sky only by the rays that happen to escape to it.
* It costs a frame time of its own, one path per pixel and frame: about 5 to 11 milliseconds at 1920x1012 for the demo's Sponza on an RTX 4080 SUPER, so a card of that class gathers about 100 samples a second.

How it works: [Engine development: Path tracer](../../engine/graphics/path-tracer.md).
