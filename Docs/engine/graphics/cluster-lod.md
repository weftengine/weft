# Cluster levels of detail

A big static mesh is imported with its **levels of detail as clusters of triangles**: level 0 is the mesh as it is, cut into clusters of up to 128 triangles; each level above is groups of the clusters below simplified to half and cut into clusters again. A renderer picks, cluster by cluster, the coarsest level whose error it cannot see, so a mesh far away costs a fraction of its triangles and a mesh near the camera is drawn whole, with no seam where the levels meet. The idea is the one of hierarchical cluster LOD (Karis et al., "Nanite: A Deep Dive", SIGGRAPH 2021); the building blocks are meshoptimizer's (`meshopt_buildMeshlets`, `meshopt_partitionClusters`, `meshopt_simplify`).

The code is `ClusterLod.cs` in `Weft.Content` (`ClusterLod.Build`, `ClusterHierarchy`, `ClusterData`) and `WmdlFile.Clusters.cs` (the file).

## Which meshes

A model import builds the hierarchies when its `Optimize` setting is on (the default; `ContentOptions.BuildClusters` for a C# caller of `GltfLoader`), for every **static** mesh (no skin, no morph targets) of more than `ClusterLod.MinMeshTriangles` (4096) triangles. A smaller mesh is drawn whole: its clusters would save less than they cost. `MeshData.Clusters` is the hierarchy, or null.

## How it is built

`ClusterLod.Build(vertices, indices)`, after the mesh's vertices were welded and reordered (`MeshProcessing.Optimize`):

1. **Level 0.** The triangles are cut into clusters of at most 128 triangles and 128 vertices (`meshopt_buildMeshlets`). The mesh's indices are **rewritten in the order of the clusters** (the same triangles, with the same winding), so a cluster of level 0 is a range of `MeshData.Indices`. Each has the sphere around its triangles (`meshopt_computeClusterBounds`) and the error 0.
2. **Each level above,** while more than one cluster is left (at most `ClusterLod.MaxLevels`, 32):
    * the clusters of the level are **grouped** by where they are and the vertices they share, about 16 to a group (`meshopt_partitionClusters`);
    * each group's triangles are **simplified** to about half (`meshopt_simplify` with `LockBorder`, `Sparse` and `ErrorAbsolute`, no error limit), **with its border locked**: the edges the group shares with its neighbours, and the mesh's own open edges, do not move, so the group meets the groups beside it whatever level they are drawn at;
    * a group whose simplification keeps more than `ClusterLod.StallRatio` (85%) of its triangles has **stopped**: its clusters are the coarsest of their part of the mesh, and their parent error stays infinite. So has a group whose simplified triangles would take more clusters than it has: that way **no cut has more clusters than level 0**, which is the room a renderer makes for a mesh's draws (the clusters a cut draws stand for disjoint sets of level 0's, at least one each);
    * otherwise the group's **error** is the larger of the simplification's (the farthest the simplified surface is from the group's, in the mesh's units) and its clusters' own, and its **sphere** is the one around its clusters' spheres (`meshopt_computeSphereBounds`, grown if rounding left one out). Every cluster of the group gets them as its parent's sphere and error; the simplified triangles are cut into clusters again, which get them as their own;
    * the new clusters' indices are appended to `ClusterHierarchy.LodIndices`.

The result is deterministic (the same mesh gives the same bytes), and the errors are **monotonic**: a cluster's error is never more than its parent's, and its parent's sphere holds its own, so from any point the parent's error looks at least as large as the child's. That is what makes the choice below consistent.

On the demo's Sponza (3.75 million triangles, 148 of its 405 meshes over the threshold) the hierarchies take about 3.5 s of the import (one core), have up to 10 levels, add about as many triangles again as the meshes have (each level halves the one below: the sum of the levels above is about level 0), and make the model file 14% larger (111 to 126 MB).

## The data

`ClusterData` is a cluster: `FirstIndex` and `IndexCount` (in the mesh's indices followed by `LodIndices`), `Level`, `Bounds` (the sphere its error is measured from: xyz the centre in the mesh's space, w the radius; for level 0 its own triangles', above that its group's), `Error`, `ParentBounds` and `ParentError` (`+inf` for a cluster nothing replaces). `ClusterHierarchy` holds the clusters level by level (level 0 first, in the order of the mesh's indices) and `LodIndices`; every level uses the mesh's vertices.

`ClusterHierarchy.Problem` says what is wrong with a hierarchy for its mesh, and both the writer and the reader of the file ask it: the levels go up from 0, level 0's clusters follow one another through the mesh's indices and cover them, the other levels' lie in `LodIndices`, each cluster is 1 to 128 whole triangles, every number is finite (but an infinite parent error), no radius or error is negative and no error is larger than its parent's.

In the model file (format version 5, see [Binary formats](../content/binary-formats.md#wmdl-model-v5)) each mesh's index block holds its indices and then its levels', and one `CLUS` block holds every mesh's clusters. A version 4 file is read as meshes without hierarchies; importing it again builds them (the model importer's fingerprint has the format version in it, so a new engine imports its models again by itself).

## Choosing what to draw

A renderer draws a cluster when **its own error is small enough and its parent's is not**: with `e(c)` the error of a cluster projected to the screen from its sphere (`Error` and `Bounds`), and `p(c)` its parent's (`ParentError` and `ParentBounds`), the cluster is drawn when `e(c) <= threshold < p(c)`. Every cluster decides alone, in any order, on the GPU. Because the clusters of a group share their parent's error and sphere they all decide the same, and because the errors are monotonic exactly one level is drawn at each place of the mesh: where a group is drawn its children are not (their parent's error is under the threshold) and its parent is not (its own error is over it). The borders the levels share were locked when they were made, so the levels meet without cracks.

## Tests

`Tests/Weft.Content.Tests/ClusterLodTests.cs`: a small mesh gets no hierarchy; level 0 is the mesh's triangles in the clusters' order; each level has fewer triangles than the one below by the stall ratio, and the errors and spheres grow toward the root; **every cut** (the clusters with `Error <= t < ParentError`, for thresholds from 0 to infinity) has exactly the mesh's own open edges and no edge used more than twice (no crack, no overlap) and fewer triangles as `t` grows (the coarsest under an eighth of level 0) and never more clusters than level 0; the same mesh gives the same hierarchy; the glTF loader builds it only when asked; the file gives it back exactly, reads version 4 without it, and refuses clusters a renderer could not trust; the writer refuses a hierarchy that does not fit its mesh.
