# Cluster levels of detail

Static meshes above `4,096` triangles are imported with a hierarchical cluster LOD DAG (after Karis et al., "Nanite: A Deep Dive", SIGGRAPH 2021) built with `meshoptimizer` (`meshopt_buildMeshlets`, `meshopt_partitionClusters`, `meshopt_simplifyWithAttributes`). The GPU cull pass selects a crack-free cut per cluster based on screen-space geometric error. Primary code: `Weft.Content/ClusterLod.cs` (`ClusterLod.Build`, `ClusterHierarchy`, `ClusterData`), `WmdlFile.Clusters.cs`, `ClusterLodMath`, and `cull.slang`.

## Offline build pipeline (`ClusterLod.Build`)

Runs during model import when `Optimize` / `ContentOptions.BuildClusters` is enabled (default), for static meshes (no skinning) with `> ClusterLod.MinMeshTriangles` (`4,096`) triangles after vertex welding and mesh optimization (`MeshProcessing.Optimize`):

1. **Level 0:** Partitions triangles into clusters of `≤ 128` triangles and `≤ 128` vertices (`meshopt_buildMeshlets`). Reorders `MeshData.Indices` in cluster order (preserving winding) so level 0 clusters are contiguous slices of the base index buffer with `Error = 0` and tight bounding spheres (`meshopt_computeClusterBounds`).
2. **Upper levels (up to `ClusterLod.MaxLevels = 32`, until 1 cluster remains):**
   - Groups neighboring/vertex-sharing clusters (~16/group via `meshopt_partitionClusters`).
   - Simplifies each group to ~50% triangles (`meshopt_simplifyWithAttributes`: `LockBorder`, `Sparse`, `ErrorAbsolute`, `ClusterLod.NormalWeight = 0.5` so curved-surface normal drift counts against error and avoids GI blotches). Border locking guarantees adjacent groups at different LODs meet without cracks.
   - **Stop criteria:** A group halts (retaining `ParentError = +inf`) if simplification keeps `> ClusterLod.StallRatio` (`85%`) of triangles **or** produces more clusters than it consumed. This guarantees **no valid cut ever exceeds level 0's cluster count**, bounding GPU indirect command allocation.
   - **Monotonicity:** Group error = `max(simplificationError, maxChildError)`; group sphere encloses all child spheres (`meshopt_computeSphereBounds`, expanded if rounding excludes any). Every child receives `(groupSphere, groupError)` as its parent bounds/error; simplified triangles are re-clustered with those same values as their own bounds/error and appended to `ClusterHierarchy.LodIndices`.

The build is deterministic and monotonic (`Error <= ParentError`, child sphere inside parent sphere). On Sponza (3.75M tris, 148/405 meshes eligible): ~4 s single-threaded build, up to 10 levels, ~2× total indices, +14% `.wmdl` file size (111 → 126 MB).

## Data layout and binary format

- **`ClusterData`:** `FirstIndex`, `IndexCount` (offset into base indices + `LodIndices`), `Level`, `Bounds` (mesh-space sphere `xyz, r`), `Error`, `ParentBounds`, `ParentError` (`+inf` at roots).
- **Validation (`ClusterHierarchy.Problem`):** Checked on write and read—monotonic levels from 0, exact level-0 index coverage, valid `LodIndices` ranges, 1–128 triangles/cluster, finite values (except `+inf` parent error), non-negative radii/errors, `Error <= ParentError`.
- **File format:** `.wmdl` v5+ ([Binary formats](../content/binary-formats.md#wmdl-model-v9)) appends LOD indices to each mesh's index block and stores cluster metadata in a `CLUS` block. Version 4 files load without LOD; importer fingerprinting automatically re-imports models on version bumps.

## How the renderer draws them

Controlled by `RenderSettings.ClusterErrorPixels` (default `1.0` px; `0` draws whole meshes; dev overlay slider *LOD error*).

- **GPU layout:** `GpuModel` places base + LOD indices in one contiguous `GeometryPool` range (so `ModelNode.FirstIndex`/`IndexCount` still addresses whole level 0) and uploads all clusters to a `GpuLodCluster` buffer (`48 B`: two spheres, first index, index count with the level in its upper 8 bits, two errors).
- **Instance & chunk setup:** Static opaque/masked clustered instances get `INSTANCE_CLUSTERED` and a dedicated `DrawRanges.Range.Clustered` command range. For each instance the CPU leaves out the levels that no cluster can be drawn of at its distance (`ClusterLodMath.MostDrawn`: bounds of a level's errors and spheres, so never one too few), sizes the range to the most that can be drawn of the others (at most level 0's count, so it cannot overflow) and uploads their `GpuClusterChunk` records (up to 64 clusters each: cluster address, instance index, count) to the frame upload arena. A mesh far away costs a few commands and one or two chunks.
- **GPU selection (`cull.slang`):** Instance threads skip `INSTANCE_CLUSTERED` records; subsequent workgroups process 1 chunk/group across all views:
  1. **Cut test:** Evaluates `e(c) <= threshold < p(c)` where `e = error * maxAxisScale * k / max(|center| - radius * scale, near)` (`k = (height / 2) / tan(fovY / 2)` from `ClusterLodMath.Parameters`, camera at origin, or at `GpuCullData.Eye` while the [culling is frozen](debug-views.md#frozen-culling)). Monotonicity and shared parent spheres ensure every surface area selects exactly one level independently on the GPU.
  2. **View & Hi-Z culling:** Tests the camera-relative AABB enclosing the cluster sphere against the view (frustum/ortho/sphere) and runs two-phase Hi-Z occlusion culling (per-thread mark buffer, Phase 2 retest).
  3. **Command emit:** Emits `DrawIndexedIndirectCommand(cluster.IndexCount, 1, instance.FirstIndex + cluster.FirstIndex, cluster.Level, instanceId)` into the instance's range. Downstream depth, forward, and shadow passes require zero cluster-specific code.
- **View & RT invariants:**
  - **Shadow views use camera LOD:** Shadow cascades and local light views evaluate `e(c)` / `p(c)` from the **camera** (preventing LOD mismatch self-shadowing) while culling against their own volumes.
  - **Ray tracing uses level 0:** BLAS builds always reference `ModelNode.IndexCount` (full mesh).
  - **Blended/skinned exclusions:** Blended instances (including via material override) draw whole on the CPU list; skinned meshes have no cluster hierarchies.
- **Stats & debug view:** `RenderStats.LodClusters` and `LodTriangles` sum camera draws via atomics (each drawn cluster also counts in `Draws` and `ShadowDraws`; clustered instances are excluded from `Culled`/`Occluded`). `DebugView.Clusters` colors clusters deterministically by hashing `(instanceId, command.FirstIndex)` loaded via `SV_DrawIndex` from `GpuDrawPush.Commands` (on Metal without `SV_DrawIndex`, colors per instance).

## Performance

RTX 4080 SUPER, 1920×1080, 480-frame average over Sponza (148 clustered meshes):

| `ClusterErrorPixels` | Cascades 0–3 (ms) | Depth prepass (ms) | Forward (ms) | Camera clusters / tris |
| --- | --- | --- | --- | --- |
| `0` (whole meshes) | `0.28 / 0.25 / 0.24 / 0.29` | `0.125` | `3.1` | — |
| `1` (default) | `0.18 / 0.12 / 0.09 / 0.09` | `0.042` | `3.4` | `2,671` / `324 k` |
| `4` | `0.11 / 0.07 / 0.04 / 0.04` | `0.032` | `3.3` | `1,791` / `213 k` |

Gains come primarily from finer cluster-level frustum/cascade/occlusion culling. At `1 px`, only `0.13%` of pixels differ by `> 16/255` from whole meshes (vs. `2%` GI blotches without `NormalWeight`). Memory overhead is `20 B × views` in indirect commands for every cluster that can be drawn at an instance's distance, plus 16 B for every 64 clusters of the levels that are evaluated; both count every instance of the world, in view or not.

## Tests

- **Content (`Weft.Content.Tests/ClusterLodTests.cs`):** Threshold skip, level-0 coverage, stall ratio, monotonicity, crack/overlap-free edge validation across all cut thresholds, normal error sensitivity, determinism, glTF option, `.wmdl` v4/v5 round-trip and corruption rejection.
- **GPU (`Weft.Rendering.Tests/ClusterLodRenderingTests.cs`):** Level-0 exact parity at `10^-6 px`, distance reduction matching CPU `ClusterLodMath` within 1%, crack-free coarse rendering, two-phase occlusion culling, shadow-view camera-LOD parity, frame-stable `DebugView.Clusters`.
