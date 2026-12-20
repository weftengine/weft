/*
 * Our C API over V-HACD (ThirdParty/vhacd): approximate convex decomposition. A triangle mesh goes in; a few convex hulls, each a set of points, come out. A hull is
 * a convex shape, so a dynamic body can be made of them (a concave mesh cannot be dynamic), and a handful of them follow a concave model far better than one hull.
 *
 * The model importer calls this once, when a model is imported with `<Collision kind="decomposed"/>`; the hulls are stored in the model file, so a game never runs it.
 *
 * The result is the same for the same input and settings: the decomposition runs on one thread (V-HACD's own worker pool is not used).
 * Errors: functions that can fail return null; none throws. A result is used from one thread at a time and must not be used after vh_result_free.
 */
#ifndef WEFT_VHACD_H
#define WEFT_VHACD_H

#include <stdbool.h>
#include <stdint.h>

#ifndef WEFT_VHACD_API
#if defined(_WIN32)
#define WEFT_VHACD_API __declspec(dllexport)
#else
#define WEFT_VHACD_API __attribute__((visibility("default")))
#endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

/** The hulls of one decomposition. */
typedef struct VhResult VhResult;

typedef struct VhSettings
{
    /** The most hulls to make (1 to 1024). */
    uint32_t maxHulls;
    /** The voxel resolution the mesh is rasterized at (10000 to 64000000): more is more exact and slower. */
    uint32_t resolution;
    /** The most points of a hull (4 to 1024). */
    uint32_t maxVerticesPerHull;
    /** A part is not split more when its hull is within this percent of its volume (0 to 100). */
    double minVolumeErrorPercent;
    /** The deepest a part is split (1 to 32). */
    uint32_t maxRecursionDepth;
    /** Pull the hulls' points back onto the mesh's surface (they come out of the voxels otherwise). */
    bool shrinkWrap;
    /** How the inside of the mesh is found: 0 flood fill (a closed mesh), 1 the surface only (a hollow skin), 2 raycast (a mesh with holes). */
    uint32_t fillMode;
    /** A part with every side under this many voxels is not split more (1 to 32). */
    uint32_t minEdgeLength;
} VhSettings;

/** The settings with the engine's defaults: 16 hulls, resolution 100000, 64 points a hull, 1 percent, depth 10, shrink wrap, flood fill, edge 2. */
WEFT_VHACD_API VhSettings vh_default_settings(void);

/**
 * Decomposes a mesh: `vertices` is `vertexCount` points of three floats (x y z), `indices` three per triangle. Null when the input is not a mesh (fewer than 4 vertices,
 * no triangles, an index past the vertices, a number that is not finite, a setting out of range) or the decomposition made no hull (a flat or empty mesh).
 */
WEFT_VHACD_API VhResult* vh_decompose(const float* vertices, uint32_t vertexCount, const uint32_t* indices, uint32_t triangleCount, const VhSettings* settings);

/**
 * The convex hull of a set of points, as a result of one hull: `vertices` is `vertexCount` points of three floats. The hull keeps at most `maxVertices` of them (4 to 1024; the
 * points that matter most). Null when the points are not finite, fewer than 4, or flat.
 */
WEFT_VHACD_API VhResult* vh_convex_hull(const float* vertices, uint32_t vertexCount, uint32_t maxVertices);

/** How many hulls there are (at least 1). */
WEFT_VHACD_API uint32_t vh_result_hull_count(const VhResult* result);

/** How many points hull `hull` has (0 when there is no such hull). */
WEFT_VHACD_API uint32_t vh_hull_vertex_count(const VhResult* result, uint32_t hull);

/** The points of hull `hull`: vh_hull_vertex_count points of three floats, owned by the result (null when there is no such hull). */
WEFT_VHACD_API const float* vh_hull_vertices(const VhResult* result, uint32_t hull);

/** The volume of hull `hull` in the mesh's units cubed (0 when there is no such hull). */
WEFT_VHACD_API double vh_hull_volume(const VhResult* result, uint32_t hull);

WEFT_VHACD_API void vh_result_free(VhResult* result);

#ifdef __cplusplus
}
#endif

#endif
