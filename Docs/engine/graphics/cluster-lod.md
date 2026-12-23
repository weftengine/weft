# Cluster levels of detail

A big static mesh is imported with its **levels of detail as clusters of triangles**: level 0 is the mesh as it is, cut into clusters of up to 128 triangles; each level above is groups of the clusters below simplified to half and cut into clusters again. A renderer picks, cluster by cluster, the coarsest level whose error it cannot see, so a mesh far away costs a fraction of its triangles and a mesh near the camera is drawn whole, with no seam where the levels meet. The idea is the one of hierarchical cluster LOD (Karis et al., "Nanite: A Deep Dive", SIGGRAPH 2021); the building blocks are meshoptimizer's (`meshopt_buildMeshlets`, `meshopt_partitionClusters`, `meshopt_simplifyWithAttributes`).

The code is `ClusterLod.cs` in `Weft.Content` (`ClusterLod.Build`, `ClusterHierarchy`, `ClusterData`) and `WmdlFile.Clusters.cs` (the file).

## Which meshes

A model import builds the hierarchies when its `Optimize` setting is on (the default; `ContentOptions.BuildClusters` for a C# caller of `GltfLoader`), for every **static** mesh (no skin, no morph targets) of more than `ClusterLod.MinMeshTriangles` (4096) triangles. A smaller mesh is drawn whole: its clusters would save less than they cost. `MeshData.Clusters` is the hierarchy, or null.

## How it is built

`ClusterLod.Build(vertices, indices)`, after the mesh's vertices were welded and reordered (`MeshProcessing.Optimize`):

1. **Level 0.** The triangles are cut into clusters of at most 128 triangles and 128 vertices (`meshopt_buildMeshlets`). The mesh's indices are **rewritten in the order of the clusters** (the same triangles, with the same winding), so a cluster of level 0 is a range of `MeshData.Indices`. Each has the sphere around its triangles (`meshopt_computeClusterBounds`) and the error 0.
2. **Each level above,** while more than one cluster is left (at most `ClusterLod.MaxLevels`, 32):
    * the clusters of the level are **grouped** by where they are and the vertices they share, about 16 to a group (`meshopt_partitionClusters`);
    * each group's triangles are **simplified** to about half (`meshopt_simplifyWithAttributes` with `LockBorder`, `Sparse` and `ErrorAbsolute`, no error limit, the normals weighing `ClusterLod.NormalWeight` (0.5) against the positions), **with its border locked**: the edges the group shares with its neighbours, and the mesh's own open edges, do not move, so the group meets the groups beside it whatever level they are drawn at;
    * a group whose simplification keeps more than `ClusterLod.StallRatio` (85%) of its triangles has **stopped**: its clusters are the coarsest of their part of the mesh, and their parent error stays infinite. So has a group whose simplified triangles would take more clusters than it has: that way **no cut has more clusters than level 0**, which is the room a renderer makes for a mesh's draws (the clusters a cut draws stand for disjoint sets of level 0's, at least one each);
    * otherwise the group's **error** is the larger of the simplification's (the farthest the simplified surface is from the group's, in the mesh's units, with how far its normals turned: a curved surface whose shape a simplification keeps but whose normals it spreads over larger triangles is shaded with other light, the global illumination above all, which is looked up by the normal, and it shows as blotches) and its clusters' own, and its **sphere** is the one around its clusters' spheres (`meshopt_computeSphereBounds`, grown if rounding left one out). Every cluster of the group gets them as its parent's sphere and error; the simplified triangles are cut into clusters again, which get them as their own;
    * the new clusters' indices are appended to `ClusterHierarchy.LodIndices`.

The result is deterministic (the same mesh gives the same bytes), and the errors are **monotonic**: a cluster's error is never more than its parent's, and its parent's sphere holds its own, so from any point the parent's error looks at least as large as the child's. That is what makes the choice below consistent.

On the demo's Sponza (3.75 million triangles, 148 of its 405 meshes over the threshold) the hierarchies take about 4 s of the import (one core), have up to 10 levels, add about as many triangles again as the meshes have (each level halves the one below: the sum of the levels above is about level 0), and make the model file 14% larger (111 to 126 MB).

## The data

`ClusterData` is a cluster: `FirstIndex` and `IndexCount` (in the mesh's indices followed by `LodIndices`), `Level`, `Bounds` (the sphere its error is measured from: xyz the centre in the mesh's space, w the radius; for level 0 its own triangles', above that its group's), `Error`, `ParentBounds` and `ParentError` (`+inf` for a cluster nothing replaces). `ClusterHierarchy` holds the clusters level by level (level 0 first, in the order of the mesh's indices) and `LodIndices`; every level uses the mesh's vertices.

`ClusterHierarchy.Problem` says what is wrong with a hierarchy for its mesh, and both the writer and the reader of the file ask it: the levels go up from 0, level 0's clusters follow one another through the mesh's indices and cover them, the other levels' lie in `LodIndices`, each cluster is 1 to 128 whole triangles, every number is finite (but an infinite parent error), no radius or error is negative and no error is larger than its parent's.

In the model file (format version 5, see [Binary formats](../content/binary-formats.md#wmdl-model-v6)) each mesh's index block holds its indices and then its levels', and one `CLUS` block holds every mesh's clusters. A version 4 file is read as meshes without hierarchies; importing it again builds them (the model importer's fingerprint has the format version in it, so a new engine imports its models again by itself).

## Choosing what to draw

A renderer draws a cluster when **its own error is small enough and its parent's is not**: with `e(c)` the error of a cluster projected to the screen from its sphere (`Error` and `Bounds`), and `p(c)` its parent's (`ParentError` and `ParentBounds`), the cluster is drawn when `e(c) <= threshold < p(c)`. Every cluster decides alone, in any order, on the GPU. Because the clusters of a group share their parent's error and sphere they all decide the same, and because the errors are monotonic exactly one level is drawn at each place of the mesh: where a group is drawn its children are not (their parent's error is under the threshold) and its parent is not (its own error is over it). The borders the levels share were locked when they were made, so the levels meet without cracks.

## How the renderer draws them

`RenderSettings.ClusterErrorPixels` (default 1) is the threshold: how many pixels a level's error may cover before a finer level is drawn. 0 draws every mesh whole, as before; the dev overlay has a slider for it (*LOD error*).

**On the GPU.** `GpuModel` puts each mesh's levels' indices right after its own in the geometry pool (one range, so `ModelNode.FirstIndex` and `IndexCount` are still level 0: the mesh whole) and the clusters of all its meshes in one buffer of `GpuLodCluster` (48 bytes: the two spheres, the first index and the index count, the two errors); `ModelNode.Lod` says where a mesh's clusters are, how many, and how many are level 0's.

**The instances.** An opaque or masked, static instance of such a mesh (a blended one, or one a material override makes blended, is drawn whole by the CPU's list; a skinned mesh has no levels) gets the flag `INSTANCE_CLUSTERED` and a range of commands of its own kind (`DrawRanges.Range.Clustered`), with room for as many commands as its mesh's level 0 has clusters: no cut has more (see above), so the cull pass cannot overflow it. Its clusters are listed for the frame in **chunks** of up to 64 (`GpuClusterChunk`: the address of the first cluster, the instance, the count), written to the upload arena with the frame's other cull data.

**The cull pass** (`cull.slang`, [the cull pass](rendering.md)) dispatches the instances' workgroups as before and then one workgroup for each chunk, by the number of views. An instance's thread skips a clustered instance. A cluster's thread:

1. chooses: `e(c) <= threshold < p(c)`, with the error projected from the camera (the world matrix is camera-relative, so the camera is the origin): `error * scale * k / max(|centre| - radius * scale, near)`, where `scale` is the largest scale of the instance's axes and `k` the pixels a unit covers at a distance of 1 (half the image's height over the tangent of half the field of view: `ClusterLodMath.Parameters`). A sphere the camera is in is seen from the near plane, so its error is large and a finer level is drawn. An error of 0 is 0 from anywhere, an infinite one infinite;
2. tests the cube around the cluster's sphere (camera-relative) against the view, as an instance's box is tested (the cluster's own triangles' sphere at level 0, the group's above: it holds the cluster's triangles, so the test is conservative), and in the first phase of [occlusion culling](rendering.md) against the old depth pyramid: a hidden cluster is marked (the marks are by thread, so a chunk's threads have theirs), and the second phase tests the marked clusters again against this frame's depth and lists those it does not hide;
3. lists `DrawIndexedIndirectCommand(IndexCount, 1, instance's FirstIndex + cluster's FirstIndex, 0, instance)` in the instance's range of the view. The draws read the instance record as for any draw, so the depth prepass, the forward pass and the shadow passes draw clusters without knowing it.

**Every view draws the camera's choice.** The shadow cascades and the local lights' views choose by the camera's errors, not by their own: what casts the shadow is what is seen, so a surface never shadows itself with another level's shape. Each view still culls the clusters against its own volume.

**Ray tracing** uses the meshes whole: a bottom-level structure is built from level 0 (`ModelNode.IndexCount`), so shadows, reflections, the probes and the path tracer see the mesh as it is.

**Statistics.** `RenderStats.LodClusters` and `LodTriangles` are the clusters the camera drew and their triangles (an atomic sum in the camera's views); each cluster is also a draw of `Draws` (twice: depth prepass and forward pass) and of `ShadowDraws`, and a clustered instance is never one of `Culled` or `Occluded`. The dev overlay shows them under the draws, and the *Mesh clusters* view (`DebugView.Clusters`) gives each draw its colour: a hash of the instance and the first index of the draw's command, which the shader reads through the draw's number in its indirect draw (`SV_DrawIndex`) from the range's first command (`GpuDrawPush.Commands`). The draw's number alone would not do: it is the place the cull pass gave the command, which the order of its atomic additions decides and which changes from frame to frame, so the colours would change every frame. On Metal, which has no draw number, each instance is one colour.

**What it costs.** A clustered mesh's range is as many commands as its level 0 has clusters, in every view (20 bytes each). The chunks are a few kilobytes a frame. The choice is a few dozen instructions a cluster, and every cluster of every level is tested in every view.

**What it gains.** Measured on an RTX 4080 SUPER at 1920 x 1080, headed, an average of 480 frames, flying through the demo's Sponza (148 of its meshes have levels):

| `ClusterErrorPixels` | Shadow cascades 0 to 3 | Depth prepass | Forward | The camera's clusters, triangles |
|---|---|---|---|---|
| 0 (whole meshes) | 0.28, 0.25, 0.24, 0.29 ms | 0.125 ms | 3.1 ms | — |
| 1 (the default) | 0.18, 0.12, 0.09, 0.09 ms | 0.042 ms | 3.4 ms | 2671, 324 k |
| 4 | 0.11, 0.07, 0.04, 0.04 ms | 0.032 ms | 3.3 ms | 1791, 213 k |

Most of the gain is the culling, which is finer: a cluster out of a cascade's box, or hidden, is left out where a whole mesh would have been drawn. The forward pass is the same within the runs' noise: its cost is the shading of the pixels, which the levels do not change. At 1 px the picture is almost the one of the whole meshes (compared at 1280 x 720, the 120th frame of the same flight): 0.13% of the pixels differ by more than 16 levels of 255, along the edges and the carved detail (mouldings, capitals, grilles) that moved by up to a pixel. Without the normals in the simplifier's error (`ClusterLod.NormalWeight`) 2% did, in blotches of the global illumination on the curved stone, and the camera drew 210 k triangles.

## Tests

`Tests/Weft.Content.Tests/ClusterLodTests.cs`: a small mesh gets no hierarchy; level 0 is the mesh's triangles in the clusters' order; each level has fewer triangles than the one below by the stall ratio, and the errors and spheres grow toward the root; **every cut** (the clusters with `Error <= t < ParentError`, for thresholds from 0 to infinity) has exactly the mesh's own open edges and no edge used more than twice (no crack, no overlap) and fewer triangles as `t` grows (the coarsest under an eighth of level 0) and never more clusters than level 0; a flat grid has no error to speak of until its normals roll, and then an error the size of the grid; the same mesh gives the same hierarchy; the glTF loader builds it only when asked; the file gives it back exactly, reads version 4 without it, and refuses clusters a renderer could not trust; the writer refuses a hierarchy that does not fit its mesh.

`Tests/Weft.Rendering.Tests/ClusterLodRenderingTests.cs`, on the GPU: under every error (a threshold of 10^-6 pixels) the clusters drawn are level 0, every triangle once, and the picture is the mesh drawn whole; farther away the mesh draws no more triangles, and far fewer from 400 m than from 4 m, as many as `ClusterLodMath` chooses on the CPU (to 1%); seen from above against a red ground at coarse levels no pixel of the mesh is red (no crack); at least three quarters of the clusters behind a wall are hidden by occlusion culling (the coarse ones' spheres reach past it) and the picture is the one without it, and clusters the old depth hid wrongly come back in the second phase; the shadow views draw the camera's clusters; the debug view gives the clusters many colours, the same ones frame after frame.
