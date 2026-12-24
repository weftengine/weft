# Global illumination

**Global illumination (GI)** computes dynamic bounced light using ray-traced light probe grids placed via `GiVolume` components. Surfaces inside a volume receive indirect diffuse light from surrounding walls, floors, lights, and emissives—updating within about a second when lights toggle, doors open, or the sun moves.

Requires a hardware ray-tracing GPU (NVIDIA RTX, AMD RDNA 2+, Intel Arc). On unsupported GPUs, volumes are ignored (logged once) and lighting falls back to [Sky and image-based lighting](sky-and-ibl.md).

## Placing a `GiVolume`

Add `GiVolume` to an entity whose `Transform.Position` marks the volume center (rotation and scale are ignored). Size the box slightly **larger than the rooms it covers** so walls, floors, and ceilings sit inside; lighting fades to sky ambient over one probe spacing outside the box. Select the entity in the editor with *Helpers* enabled to visualize the bounds.

```xml
<Entity id="12" name="GI">
  <GiVolume Size="32 17 16" ProbeSpacing="1.5"/>
  <Transform Position="0 7 0" Rotation="0 0 0 1" Scale="1 1 1"/>
</Entity>
```

```lua
local GiVolume, Transform = world:component("GiVolume"), world:component("Transform")
local gi = world:create_entity("GI")
world:set(gi, Transform, { Position = Vector3(0, 7, 0), Rotation = Quat.identity, Scale = Vector3(1, 1, 1) })
world:set(gi, GiVolume, { Size = Vector3(32, 17, 16), ProbeSpacing = 1.5 })
```

| Field | Default | Description |
| --- | --- | --- |
| `Size` | `10 5 10` m | World-axis box dimensions (`0` on any axis uses its default). |
| `ProbeSpacing` | `1.5` m | Distance between probes. Smaller = sharper bounces, higher cost. |
| `RaysPerProbe` | `128` | Rays traced per probe update (`32`–`256`). Higher = less noise. |
| `Hysteresis` | `0.97` | Temporal blend (`0`–`0.999`). Higher = smoother/slower; abrupt light changes bypass hysteresis automatically. |
| `NormalBias`, `ViewBias` | `0.25` | Sampling offsets (fraction of `ProbeSpacing`) to prevent leaking. Raise for leaks; lower for dark corners. |
| `Priority` | `0` | Higher priority wins where volumes overlap. |
| `Disabled` | `false` | Disables the volume. |

## Spacing, limits, and memory

Keep `ProbeSpacing` smaller than architectural features and walls at least half a spacing thick to avoid light leaks:

- **Small rooms (4–6 m):** `0.75`–`1.0` m
- **Halls / streets:** `1.5`–`2.0` m
- **Open outdoor areas:** `3.0` m+

**Hard limits:**

- Probe count per axis = `size / spacing + 1`, capped at **64 per axis** and **32,768 total** per volume (oversized volumes auto-increase spacing with a log warning).
- Memory is ~2 KB per probe (e.g., 3,588 probes ≈ 7.5 MB).
- At most **4 volumes nearest the camera** are active simultaneously; distant volumes are freed and rebuild when revisited.

## Visual behavior and settings

- **Toggle at runtime:** `graphics.gi` (default `true`, see [Settings](../settings/index.md)) toggles GI globally (`settings:set("graphics.gi", false)`).
- **Mostly diffuse:** Specular reflections still sample sky IBL or [ray-traced reflections](ray-traced-reflections.md), attenuated uniformly by how much sky local probes see (preventing indoor floors from reflecting bright outdoor skies).
- **Combines with AO:** Screen-space GTAO / ray-traced AO applies on top of GI; reduce `PostProcess.GtaoStrength` if crevices appear too dark.
- **Auto-relocation:** Probes spawning inside geometry automatically shift outward (up to ~half a spacing) or go **inactive** if trapped or far from surfaces, reactivating if geometry moves.
- **Debugging (`F1` dev overlay):** Toggle *Global illumination*, inspect probe/ray/memory stats, or enable *GI probes* (and *inactive ones too*) to view live probe spheres—magenta rims mark relocated probes, grey spheres mark inactive ones.

## Troubleshooting

| Symptom | Fix |
| --- | --- |
| Light leaking across a wall | Thicken the wall (≥ 0.5× spacing), reduce `ProbeSpacing`, or raise `NormalBias`. |
| Bright seam near volume boundary | Expand `Size` past all walls/floors so no interior surface sits in the outer fade zone. |
| Flickering / noisy bounce light | Increase `RaysPerProbe` or `Hysteresis`. |
| Slow response to light changes | Lower `Hysteresis` (e.g., `0.9`). |
| Dark/bright blotch in a corner | Inspect with *GI probes*; decrease `ProbeSpacing` if nearby probes are inactive or heavily displaced. |
| No GI visible | Check log for RT support, verify `graphics.gi` is `true`, volume isn't `Disabled`, and it's within the 4 nearest volumes. |

## Performance

Probe tracing is resolution-independent (~0.4 ms for ~3,600 probes on an RTX 4080 SUPER); evaluating probes in the forward pass scales with resolution (~0.6 ms at 1080p). Reduce cost with larger `ProbeSpacing`, smaller volumes, or disabling `graphics.gi` on lower-tier hardware. For engine internals, see [Global illumination](../../engine/graphics/gi.md).
