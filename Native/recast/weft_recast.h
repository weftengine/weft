/*
 * Our C API over Recast Navigation (ThirdParty/recastnavigation): navigation meshes baked from triangles, path queries on them, crowds of agents that steer along them,
 * and a tile cache that rebuilds tiles when obstacles come and go. It is written for what the engine needs, not as a mirror of Recast and Detour: a navmesh, a query,
 * a crowd and a tile cache are opaque handles, the rest is plain structs, integers, floats and pointers. The header does not include any Recast header.
 *
 * The world is made of tiles. A bake config (NvBakeConfig) fixes the grid: its bounds are cut into square tiles of `tileSize` cells, and nv_bake_tile builds one tile (x, z)
 * from the triangles it is given into bytes (Detour's tile data) that nv_navmesh_add_tile puts into a navmesh. Tiles are independent, so they can be baked on worker threads
 * at the same time, and one tile can be baked again when its geometry changed. The tile cache works on the same grid with layers (compressed height columns) instead.
 *
 * Coordinates are metres, Y up, a right-handed world as the rest of the engine has it; positions are `NvVec3` (floats). Tile (tx, ty) is the tile at column tx along X and
 * ty along Z (Detour calls the second axis y).
 *
 * Determinism: the build uses no random numbers and strict floating point (see Native/recast/CMakeLists.txt), so the same input bakes the same bytes. nv_query_random_point
 * draws from a generator that is seeded by the caller.
 *
 * Threads: nv_bake_* functions use no shared state and may run on any number of threads at once. A navmesh, query, crowd or tile cache is used from one thread at a time
 * (a query may read a navmesh while no thread changes it: add_tile, remove_tile, the tile cache and the crowd's update change it). A query and a crowd must not outlive the
 * navmesh they were made for, and a tile cache is used with the one navmesh it builds into.
 * Errors: functions that can fail return a status (NvStatus: zero or positive is success, negative is an error) or null / false; none throws. A handle must not be used after it is
 * destroyed.
 */
#ifndef WEFT_RECAST_H
#define WEFT_RECAST_H

#include <stdbool.h>
#include <stdint.h>

#ifndef WEFT_RECAST_API
#if defined(_WIN32)
#define WEFT_RECAST_API __declspec(dllexport)
#else
#define WEFT_RECAST_API __attribute__((visibility("default")))
#endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct NvVec3 { float x, y, z; } NvVec3;

/** The result of a call that can fail: zero or positive when it worked, negative when it did not. */
typedef enum NvStatus
{
    NV_OK = 0,
    /** A bake found nothing walkable in the tile: there is no tile data to add (not an error). */
    NV_EMPTY = 1,
    /** A path was found but ends short of the goal (it was cut, or the goal cannot be reached): the path leads to the nearest point it could reach. */
    NV_PARTIAL = 2,
    /** An argument is out of range, null, or not finite. */
    NV_ERR_ARGUMENT = -1,
    NV_ERR_MEMORY = -2,
    /** The build of a tile failed inside Recast (out of memory or a limit of its data types, such as too many spans). */
    NV_ERR_BUILD = -3,
    /** Bytes that are not what they should be: a bad magic, version or size. */
    NV_ERR_DATA = -4,
    /** There is no walkable polygon near the point. */
    NV_ERR_NO_POLY = -5,
    /** No room: tiles, agents, obstacles or requests are at their limit. */
    NV_ERR_FULL = -6,
    /** There is no such tile, agent or obstacle. */
    NV_ERR_NOT_FOUND = -7,
} NvStatus;

/** Areas are numbered 0 to 63. Area 0 is not walkable (and cuts holes); a walkable area is 1 to 63. */
#define NV_AREA_COUNT 64
#define NV_AREA_NONE 0
/** The area that triangles without an area get. */
#define NV_AREA_DEFAULT 1

/** The one flag that every area has by default (see NvBakeConfig::areaFlags). */
#define NV_FLAG_WALK 0x0001

typedef struct NvBlob NvBlob;
typedef struct NvBlobList NvBlobList;
typedef struct NvNavMesh NvNavMesh;
typedef struct NvQuery NvQuery;
typedef struct NvCrowd NvCrowd;
typedef struct NvTileCache NvTileCache;

/* ---- Bytes the library hands out: a blob is owned by the caller until nv_blob_free ---- */

WEFT_RECAST_API const uint8_t* nv_blob_data(const NvBlob* blob);
WEFT_RECAST_API uint32_t nv_blob_size(const NvBlob* blob);
WEFT_RECAST_API void nv_blob_free(NvBlob* blob);

/** Several blobs, in order (the layers of a tile). */
WEFT_RECAST_API uint32_t nv_bloblist_count(const NvBlobList* list);
WEFT_RECAST_API const uint8_t* nv_bloblist_data(const NvBlobList* list, uint32_t index);
WEFT_RECAST_API uint32_t nv_bloblist_size(const NvBlobList* list, uint32_t index);
WEFT_RECAST_API void nv_bloblist_free(NvBlobList* list);

/* ---- Baking ---- */

typedef struct NvBakeConfig
{
    /** The size of a voxel on the ground plane, in metres: smaller is more exact, slower and bigger (0.1 to 0.5 for people). */
    float cellSize;
    /** The height of a voxel, in metres (usually half the cell size). */
    float cellHeight;
    /** The agent's height, radius, the highest step it climbs (metres), and the steepest slope it walks (degrees, 0 to 90 exclusive). */
    float agentHeight;
    float agentRadius;
    float agentMaxClimb;
    float agentMaxSlope;
    /** Regions of fewer cells than regionMinSize squared are dropped (islands), and smaller ones than regionMergeSize squared are merged into a neighbour. */
    int32_t regionMinSize;
    int32_t regionMergeSize;
    /** The longest edge of the polygons' outline in metres (0 = no limit) and how far an outline may stray from the voxel border, in cells. */
    float edgeMaxLen;
    float edgeMaxError;
    /** The most vertices of a polygon (3 to 6). */
    int32_t vertsPerPoly;
    /** The detail mesh that gives the polygons their height: the distance between its samples in metres (0 = none: polygons are flat) and the most the surface may stray from it. */
    float detailSampleDist;
    float detailSampleMaxError;
    /** The size of a tile in cells (8 to 1024; the tile cache wants at most 255). */
    int32_t tileSize;
    /** The part of the world that is baked (Y too: nothing outside it is seen). */
    NvVec3 boundsMin;
    NvVec3 boundsMax;
    /**
     * The query flags of the polygons of each area (see NvFilter): a polygon of area `a` gets `areaFlags[a]`. A walkable area with flags 0 is found by no filter.
     * nv_bake_config_default gives every walkable area NV_FLAG_WALK.
     */
    uint16_t areaFlags[NV_AREA_COUNT];
} NvBakeConfig;

/** The engine's defaults: cell 0.3 by 0.15, a person 1.8 tall, 0.4 wide, climbing 0.4 on slopes up to 45 degrees, 6 vertices, 32-cell tiles, bounds of a 100 metre cube around the origin. */
WEFT_RECAST_API NvBakeConfig nv_bake_config_default(void);

/** How many tiles the bounds make along X and along Z. NV_ERR_ARGUMENT when the config is not valid. */
WEFT_RECAST_API int32_t nv_bake_grid(const NvBakeConfig* config, int32_t* tilesX, int32_t* tilesZ);

/** The world box of tile (tx, ty), without the border that the bake reads around it: triangles that touch it, grown by the agent radius, are the ones the tile needs. */
WEFT_RECAST_API int32_t nv_bake_tile_bounds(const NvBakeConfig* config, int32_t tx, int32_t ty, NvVec3* outMin, NvVec3* outMax);

/** Triangles in world space: `vertices` is `vertexCount` points of three floats, `indices` three per triangle. */
typedef struct NvGeometry
{
    const float* vertices;
    uint32_t vertexCount;
    const int32_t* indices;
    uint32_t triangleCount;
    /** One area per triangle (0 = not walkable, a wall; 1 to 63 walkable), or null for NV_AREA_DEFAULT everywhere. Triangles that are too steep are not walkable whatever their area. */
    const uint8_t* areas;
} NvGeometry;

/**
 * A box that sets the area of the walkable ground inside it, applied in order after the triangles (a later one wins): area 0 cuts a hole that agents keep their radius away
 * from, another area marks a region (water, a road) that filters give a cost. The box is turned about the Y axis by `yaw` radians.
 */
typedef struct NvAreaVolume
{
    NvVec3 center;
    NvVec3 halfExtents;
    float yaw;
    uint8_t area;
} NvAreaVolume;

/**
 * Builds tile (tx, ty) as Detour tile data to give nv_navmesh_add_tile. Returns null with `*status` (when not null) set to NV_EMPTY when the tile has nothing walkable, or to
 * the error. The triangles may be all of the world's: the ones outside the tile are skipped (cut them with nv_bake_tile_bounds to save time).
 */
WEFT_RECAST_API NvBlob* nv_bake_tile(const NvBakeConfig* config, const NvGeometry* geometry, const NvAreaVolume* volumes, uint32_t volumeCount, int32_t tx, int32_t ty, int32_t* status);

/**
 * Builds the tile cache layers of tile (tx, ty): one blob for each walkable level of the tile (a bridge over a road is two), to give nv_tilecache_add_layer. Null with
 * `*status` NV_EMPTY when there is no walkable ground, or the error. The tile size must be at most 255.
 */
WEFT_RECAST_API NvBlobList* nv_bake_tile_layers(const NvBakeConfig* config, const NvGeometry* geometry, const NvAreaVolume* volumes, uint32_t volumeCount, int32_t tx, int32_t ty, int32_t* status);

/* ---- The navmesh ---- */

typedef struct NvNavMeshDesc
{
    /** The corner of tile (0, 0): the bake config's boundsMin. */
    NvVec3 origin;
    /** The size of a tile in metres: tileSize times cellSize. */
    float tileWidth;
    float tileHeight;
    /** The most tiles at a time (with the tile cache, a tile has one for each layer). */
    uint32_t maxTiles;
    /** The most polygons of a tile. maxTiles and maxPolysPerTile have to fit 22 bits together (as their powers of two); the more tiles, the fewer polygons each. */
    uint32_t maxPolysPerTile;
} NvNavMeshDesc;

/** The description for a bake config: `layersPerTile` tiles for each cell of the grid (1 without the tile cache, 2 or 3 with it) and as many polygons as fit. */
WEFT_RECAST_API int32_t nv_navmesh_desc(const NvBakeConfig* config, uint32_t layersPerTile, NvNavMeshDesc* out);

/** A navmesh without tiles. Null when the description is not valid. */
WEFT_RECAST_API NvNavMesh* nv_navmesh_create(const NvNavMeshDesc* desc);
WEFT_RECAST_API void nv_navmesh_destroy(NvNavMesh* mesh);

/**
 * Adds tile data from nv_bake_tile (copied: the bytes stay the caller's). A tile at the same place is replaced. Queries and crowds on the mesh see the change at once.
 * NV_ERR_DATA when the bytes are not tile data of this version or are damaged (an index outside its array, an off-mesh connection), NV_ERR_FULL when the mesh has no room.
 */
WEFT_RECAST_API int32_t nv_navmesh_add_tile(NvNavMesh* mesh, const uint8_t* data, uint32_t size);

/** Removes the tile at (tx, ty, layer) (layer 0 without the tile cache). NV_ERR_NOT_FOUND when there is none. */
WEFT_RECAST_API int32_t nv_navmesh_remove_tile(NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer);

WEFT_RECAST_API uint32_t nv_navmesh_tile_count(const NvNavMesh* mesh);

/** The polygons of all tiles (links are not counted). */
WEFT_RECAST_API uint32_t nv_navmesh_poly_count(const NvNavMesh* mesh);

typedef struct NvTileInfo
{
    int32_t x, y, layer;
    uint32_t polyCount;
    NvVec3 boundsMin;
    NvVec3 boundsMax;
} NvTileInfo;

/** Writes the tiles into `out` (at most `capacity`) and returns how many there are in all, ordered by layer, then ty, then tx. */
WEFT_RECAST_API uint32_t nv_navmesh_get_tiles(const NvNavMesh* mesh, NvTileInfo* out, uint32_t capacity);

/** A triangle of a polygon for debug drawing, in world space. The detail mesh is used when the tile has one (the triangles follow the surface), else the polygon is cut into a fan. */
typedef struct NvDebugTriangle
{
    NvVec3 a, b, c;
    int32_t area;
    uint32_t flags;
} NvDebugTriangle;

/** How many triangles there are in all (`tx` negative: of all tiles; else of the tile (tx, ty, layer)). */
WEFT_RECAST_API uint32_t nv_navmesh_triangle_count(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer);

/** Writes the triangles (at most `capacity`; `tx` negative: of all tiles in the order of nv_navmesh_get_tiles) and returns how many there are in all. */
WEFT_RECAST_API uint32_t nv_navmesh_get_triangles(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer, NvDebugTriangle* out, uint32_t capacity);

/** The bits of NvDebugEdge::flags. */
#define NV_EDGE_BORDER 1u
#define NV_EDGE_PORTAL 2u

/** An edge of a polygon for debug drawing, in world space (the polygon's own outline, flat: not the detail mesh). */
typedef struct NvDebugEdge
{
    NvVec3 a, b;
    /** NV_EDGE_BORDER when no polygon is on the other side (a wall or the end of the ground), NV_EDGE_PORTAL when the other side is a polygon of another tile (the edge lies on a tile's border); 0 for an edge between two polygons of a tile. */
    uint32_t flags;
} NvDebugEdge;

/** How many edges there are in all (`tx` negative: of all tiles; else of the tile (tx, ty, layer)). An edge between two polygons of one tile is counted once; border and portal edges once for each polygon that has them. */
WEFT_RECAST_API uint32_t nv_navmesh_edge_count(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer);

/** Writes the edges (at most `capacity`; `tx` negative: of all tiles in the order of nv_navmesh_get_tiles) and returns how many there are in all. */
WEFT_RECAST_API uint32_t nv_navmesh_get_edges(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer, NvDebugEdge* out, uint32_t capacity);

/**
 * A link: a way from one place of the navmesh to another that is not ground (a jump, a ladder, a door between two floors). Paths go through it and agents stop at it to be moved over (see NvAgentLink).
 * Both ends should be on the navmesh (nv_query_nearest_point): an end is connected to the ground within `radius` of it on the ground plane and the agent's climb in height.
 */
typedef struct NvLink
{
    NvVec3 start;
    NvVec3 end;
    float radius;
    /** What tells the links of a mesh apart: every link has its own. */
    uint32_t id;
    /** The query flags (see NvFilter) and the area of the link: what filters let through and what it costs, as for a polygon. */
    uint16_t flags;
    uint8_t area;
    /** Whether it can be crossed from the end to the start too. */
    bool bidirectional;
} NvLink;

/**
 * Makes `links` the links of the mesh, instead of the ones it had: the tiles that a link came to, left or changed in are put in again (what was found on them before is not valid any more, as after a tile was
 * replaced), the others are not touched. Tiles that are added or rebuilt later get their links by themselves. The links are not part of the saved bytes.
 * NV_ERR_ARGUMENT for a link that is not valid (not finite, an area above 63, two with one id): nothing is changed then.
 */
WEFT_RECAST_API int32_t nv_navmesh_set_links(NvNavMesh* mesh, const NvLink* links, uint32_t count);

/**
 * Whether the link with that id is connected at both ends now. It is not when an end has no ground near it (an obstacle can stand on it), or when the end is further than the tile next to the
 * start's: a link reaches no further.
 */
WEFT_RECAST_API bool nv_navmesh_link_connected(const NvNavMesh* mesh, uint32_t id);

/**
 * The whole navmesh as bytes, without its links (little-endian, ordered by tile so that the same tiles give the same bytes whatever order they were added in): the magic 'NVMS', a u32 version
 * (1), the NvNavMeshDesc as 3 f32 origin, f32 tileWidth, f32 tileHeight, u32 maxTiles, u32 maxPolysPerTile, a u32 tile count, then each tile as a u32 size and Detour's tile data.
 */
WEFT_RECAST_API NvBlob* nv_navmesh_serialize(const NvNavMesh* mesh);

/** The navmesh of bytes from nv_navmesh_serialize. Null, with `*status` (when not null) NV_ERR_DATA when they are not (truncated, a wrong magic or version, tile data that does not add up). */
WEFT_RECAST_API NvNavMesh* nv_navmesh_deserialize(const uint8_t* data, uint32_t size, int32_t* status);

/* ---- Queries ---- */

/**
 * Which polygons a query may use and what they cost. A polygon is used when it has one of `includeFlags` and none of `excludeFlags` (its flags come from NvBakeConfig::areaFlags);
 * walking through a polygon of area `a` costs its length times areaCost[a].
 */
typedef struct NvFilter
{
    uint16_t includeFlags;
    uint16_t excludeFlags;
    float areaCost[NV_AREA_COUNT];
} NvFilter;

/** Every flag included, none excluded, every area at cost 1. */
WEFT_RECAST_API NvFilter nv_filter_default(void);

/**
 * A query object for a navmesh. `maxNodes` is the size of its search pool (1 to 65535; 2048 is good for a level, more for long paths on big meshes); `maxPathPolygons` the
 * most polygons a path may pass (a path that needs more is cut: partial; 16 to 4096, 256 is usual). Null when the arguments are out of range.
 */
WEFT_RECAST_API NvQuery* nv_query_create(const NvNavMesh* mesh, uint32_t maxNodes, uint32_t maxPathPolygons);
WEFT_RECAST_API void nv_query_destroy(NvQuery* query);

/**
 * The point of the navmesh nearest to `position` within `halfExtents` of it (a box). `ref` (may be null) gets the polygon's id. NV_ERR_NO_POLY when there is none.
 */
WEFT_RECAST_API int32_t nv_query_nearest_point(NvQuery* query, const NvFilter* filter, NvVec3 position, NvVec3 halfExtents, NvVec3* outPoint, uint64_t* ref);

/**
 * The shortest path from `start` to `end`, pulled tight (a straight line between corners) and written into `outPoints` (at most `capacity`: the points that fit; `*outCount` is
 * how many). The two points are first moved to the navmesh as by nv_query_nearest_point with `halfExtents`. Returns NV_OK, NV_PARTIAL when the path ends short of `end`
 * (the goal is not reachable, the search ran out of nodes or the path out of room: the points lead to the nearest point it reached), NV_ERR_NO_POLY when the start or the end
 * is not near the mesh. `outCount` is 0 for an error.
 */
WEFT_RECAST_API int32_t nv_query_find_path(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents, NvVec3* outPoints, uint32_t capacity, uint32_t* outCount);

/** True when a walkable path leads from `start` to `end` (the same search as nv_query_find_path, without the points). */
WEFT_RECAST_API bool nv_query_is_reachable(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents);

typedef struct NvRaycastHit
{
    /** True when the segment ends at the edge of the navmesh (a wall, the border) before its end. */
    bool hit;
    /** Where on the segment, 0 (start) to 1 (end); 1 when nothing was hit. */
    float t;
    /** The point (start + t times the segment) and, on a hit, the horizontal normal of the edge, pointing back along the segment's side. Zero without a hit. */
    NvVec3 point;
    NvVec3 normal;
} NvRaycastHit;

/** Walks the straight segment on the navmesh from `start` to `end`. NV_ERR_NO_POLY when the start is not near the mesh (`halfExtents` as for nv_query_nearest_point). */
WEFT_RECAST_API int32_t nv_query_raycast(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents, NvRaycastHit* out);

/** Sets the seed of the generator that the random point functions draw from (any value; the same seed gives the same points). */
WEFT_RECAST_API void nv_query_seed(NvQuery* query, uint32_t seed);

/** A random point of the navmesh, spread over the area of its polygons. NV_ERR_NO_POLY when there is no polygon the filter allows. */
WEFT_RECAST_API int32_t nv_query_random_point(NvQuery* query, const NvFilter* filter, NvVec3* outPoint);

/** A random point within `radius` of `center` (which is moved to the navmesh as by nv_query_nearest_point) that can be reached from it (the moved centre when the circle has hardly any ground). */
WEFT_RECAST_API int32_t nv_query_random_point_around(NvQuery* query, const NvFilter* filter, NvVec3 center, float radius, NvVec3 halfExtents, NvVec3* outPoint);

/** The area of the polygon nearest to `position` within `halfExtents` (0 to 63), or -1 when there is none. */
WEFT_RECAST_API int32_t nv_query_area_at(NvQuery* query, const NvFilter* filter, NvVec3 position, NvVec3 halfExtents);

/* ---- Crowds ---- */

/** The bits of NvAgentParams::updateFlags. */
#define NV_AGENT_ANTICIPATE_TURNS 1u
#define NV_AGENT_OBSTACLE_AVOIDANCE 2u
#define NV_AGENT_SEPARATION 4u
#define NV_AGENT_OPTIMIZE_VIS 8u
#define NV_AGENT_OPTIMIZE_TOPO 16u

typedef struct NvAgentParams
{
    float radius;
    float height;
    float maxAcceleration;
    float maxSpeed;
    /** How far it looks for other agents and walls to avoid (metres; about 12 times the radius). */
    float collisionQueryRange;
    /** How far ahead it shortcuts its path where it can see (about 30 times the radius). */
    float pathOptimizationRange;
    /** How hard it is pushed away from neighbours (0 = not at all; 2 is a good start). */
    float separationWeight;
    /** NV_AGENT_* bits. */
    uint32_t updateFlags;
    /** Which of the crowd's avoidance presets it uses (0 to 7; 0 to 3 are the qualities of nv_avoidance_preset). */
    int32_t obstacleAvoidanceType;
    /** Which of the crowd's 16 filters it uses (nv_crowd_set_filter). */
    int32_t filterType;
} NvAgentParams;

/** Radius 0.4, height 1.8, acceleration 8, speed 3.5, every behaviour on, avoidance quality 3, filter 0. */
WEFT_RECAST_API NvAgentParams nv_agent_params_default(void);

/** How an agent steers around others and obstacles: it samples velocities and picks the best by these weights. */
typedef struct NvAvoidanceParams
{
    /** How much it prefers its desired velocity's direction over standing still (0 to 1). */
    float velBias;
    /** The weights of the score of a sampled velocity: how far it is from the desired velocity, from the current one, from steering to the side, and how soon it would collide. */
    float weightDesVel;
    float weightCurVel;
    float weightSide;
    float weightToi;
    /** How many seconds ahead collisions are looked for. */
    float horizTime;
    /** The size of the grid of velocities to sample (a quality, 1 to 255; 33 is the usual), and the adaptive sampler's divisions (1 to 32; an even number is used as the odd one above it, or below it for 32: Detour's sampling pattern is incomplete for an even number), rings (1 to 4) and depth (1 to 4). */
    int32_t gridSize;
    int32_t adaptiveDivs;
    int32_t adaptiveRings;
    int32_t adaptiveDepth;
} NvAvoidanceParams;

/** Quality 0 (fewest samples, fastest) to 3 (most). Out of range is clamped. */
WEFT_RECAST_API NvAvoidanceParams nv_avoidance_preset(int32_t quality);

/** A crowd on a navmesh: up to `maxAgents` agents (1 to 1024) whose radius is at most `maxAgentRadius`. The avoidance slots 0 to 3 hold the four presets. */
WEFT_RECAST_API NvCrowd* nv_crowd_create(NvNavMesh* mesh, uint32_t maxAgents, float maxAgentRadius);
WEFT_RECAST_API void nv_crowd_destroy(NvCrowd* crowd);

/** Sets avoidance slot `slot` (0 to 7). */
WEFT_RECAST_API int32_t nv_crowd_set_avoidance(NvCrowd* crowd, int32_t slot, const NvAvoidanceParams* params);

/** Sets filter `type` (0 to 15) that agents with that filterType use. */
WEFT_RECAST_API int32_t nv_crowd_set_filter(NvCrowd* crowd, int32_t type, const NvFilter* filter);

/** Adds an agent at `position` (moved to the navmesh within the crowd's query extents). Returns its index (0 or more; indices are reused after a removal), or a negative status. */
WEFT_RECAST_API int32_t nv_crowd_add_agent(NvCrowd* crowd, NvVec3 position, const NvAgentParams* params);
WEFT_RECAST_API int32_t nv_crowd_update_agent(NvCrowd* crowd, int32_t agent, const NvAgentParams* params);
WEFT_RECAST_API int32_t nv_crowd_remove_agent(NvCrowd* crowd, int32_t agent);

/** Sends an agent to `target` (moved to the navmesh within `halfExtents`); the path is found in the following updates. NV_ERR_NO_POLY when the target is not near the mesh. */
WEFT_RECAST_API int32_t nv_crowd_set_target(NvCrowd* crowd, int32_t agent, NvVec3 target, NvVec3 halfExtents);

/** Makes an agent walk at `velocity` until told otherwise (the way a player's input moves it: obstacle avoidance and the navmesh's edges still apply). */
WEFT_RECAST_API int32_t nv_crowd_set_velocity(NvCrowd* crowd, int32_t agent, NvVec3 velocity);

/** Stops an agent's movement request: it slows down and stays. */
WEFT_RECAST_API int32_t nv_crowd_reset_target(NvCrowd* crowd, int32_t agent);

/**
 * Moves an agent by `offset` along the surface of the navmesh at once, beside what the updates move it by: it stops at the edges, and keeps its path and its velocity. For small steps (a few metres). `outPosition` is where it is
 * then. NV_ERR_ARGUMENT for an agent that is not walking (off the mesh).
 */
WEFT_RECAST_API int32_t nv_crowd_move_agent(NvCrowd* crowd, int32_t agent, NvVec3 offset, NvVec3* outPosition);

/** Moves every agent on by `deltaTime` seconds (a fixed step of 1/30 to 1/60 is best). */
WEFT_RECAST_API void nv_crowd_update(NvCrowd* crowd, float deltaTime);

/** The states of NvAgentState::state and ::targetState. */
typedef enum NvAgentMode
{
    NV_AGENT_INVALID = 0,
    NV_AGENT_WALKING = 1,
    NV_AGENT_OFFMESH = 2,
} NvAgentMode;

typedef enum NvTargetState
{
    NV_TARGET_NONE = 0,
    /** The path to the target could not be found. */
    NV_TARGET_FAILED = 1,
    /** The target is set and the agent walks to it. */
    NV_TARGET_VALID = 2,
    NV_TARGET_REQUESTING = 3,
    NV_TARGET_WAITING_FOR_QUEUE = 4,
    NV_TARGET_WAITING_FOR_PATH = 5,
    /** Moved by nv_crowd_set_velocity. */
    NV_TARGET_VELOCITY = 6,
} NvTargetState;

typedef struct NvAgentState
{
    /** Whether the index holds an agent. */
    bool active;
    /** An NvAgentMode. */
    int32_t state;
    /** An NvTargetState. */
    int32_t targetState;
    /** True when the path found ends short of the target. */
    bool partial;
    NvVec3 position;
    /** The velocity it moves at, and the one it wants (from the path, before avoidance). */
    NvVec3 velocity;
    NvVec3 desiredVelocity;
    /** The target on the navmesh (zero without one) and the straight distance to it on the ground plane (negative without a target: none, failed or by velocity). When `partial`, the agent stops short of it. */
    NvVec3 target;
    float distanceToTarget;
    uint32_t neighbourCount;
} NvAgentState;

WEFT_RECAST_API int32_t nv_crowd_get_agent(const NvCrowd* crowd, int32_t agent, NvAgentState* out);

/**
 * The corners of the path an agent follows now, in order, from the next one to the farthest one it looks at (a few: the crowd keeps at most 4). Writes at most `capacity` and
 * returns how many the agent has (0 without a path, or for an agent that is not there).
 */
WEFT_RECAST_API uint32_t nv_crowd_get_corners(const NvCrowd* crowd, int32_t agent, NvVec3* out, uint32_t capacity);

/** The link that an agent in the state NV_AGENT_OFFMESH is on. */
typedef struct NvAgentLink
{
    /** The id of the link (NvLink::id). */
    uint32_t id;
    /** Where on the navmesh the agent leaves it and where it comes back to it: the link's ends, in the order the agent crosses it. */
    NvVec3 start;
    NvVec3 end;
} NvAgentLink;

/**
 * The link an agent is on. An agent whose path goes over a link stops when it is near its start, in the state NV_AGENT_OFFMESH, and stays there: the caller moves it (nv_crowd_place_on_link) and says when it is over
 * (nv_crowd_leave_link). NV_ERR_NOT_FOUND when the agent is not on a link.
 */
WEFT_RECAST_API int32_t nv_crowd_get_link(const NvCrowd* crowd, int32_t agent, NvAgentLink* out);

/** Says where an agent on a link is now, for the others that keep out of its way. */
WEFT_RECAST_API int32_t nv_crowd_place_on_link(NvCrowd* crowd, int32_t agent, NvVec3 position);

/** Puts an agent that is on a link at the link's end, from where it walks on. */
WEFT_RECAST_API int32_t nv_crowd_leave_link(NvCrowd* crowd, int32_t agent);

/** The most agents the crowd was made for. */
WEFT_RECAST_API uint32_t nv_crowd_capacity(const NvCrowd* crowd);

/* ---- The tile cache: obstacles that come and go ---- */

/**
 * A tile cache holds the layers of tiles (nv_bake_tile_layers) so that a tile can be rebuilt into the navmesh when an obstacle (a box or a cylinder, which cuts a hole in the
 * ground) is added or removed. It takes the grid, the agent and the area flags from the config. The layers are stored uncompressed: they are small (a byte per cell for height, area
 * and connections), and a compressor that is not a library of its own keeps this one a single dependency.
 * `maxLayers` is the most layers in all (a tile has one to three), `maxObstacles` at most 65535. Null when the arguments are not valid.
 */
WEFT_RECAST_API NvTileCache* nv_tilecache_create(const NvBakeConfig* config, uint32_t maxLayers, uint32_t maxObstacles);
WEFT_RECAST_API void nv_tilecache_destroy(NvTileCache* cache);

/**
 * Stores a layer from nv_bake_tile_layers (copied; a layer at the same tile and level is replaced). The navmesh is not touched: nv_tilecache_build_tile does that.
 * NV_ERR_DATA when the bytes are not a layer, NV_ERR_FULL when the cache has no room.
 */
WEFT_RECAST_API int32_t nv_tilecache_add_layer(NvTileCache* cache, const uint8_t* data, uint32_t size);

/**
 * (Re)builds the navmesh tiles of tile (tx, ty) from its layers into `mesh`, with the obstacles that touch them: the tiles that were there are replaced, those of levels the tile no
 * longer has are removed. Layers added after an obstacle are not touched by it until the obstacle is added again, so add the layers of a tile before its obstacles.
 */
WEFT_RECAST_API int32_t nv_tilecache_build_tile(NvTileCache* cache, NvNavMesh* mesh, int32_t tx, int32_t ty);

/** Removes the layers of tile (tx, ty) and its tiles from `mesh`. NV_ERR_NOT_FOUND when it has none. */
WEFT_RECAST_API int32_t nv_tilecache_remove_tile(NvTileCache* cache, NvNavMesh* mesh, int32_t tx, int32_t ty);

WEFT_RECAST_API uint32_t nv_tilecache_layer_count(const NvTileCache* cache);

/**
 * Adds a cylinder obstacle standing on `position` (its base) and a box one (`center` and `halfExtents`, turned about Y by `yaw` radians); `*outId` gets the obstacle's id. It takes
 * effect in nv_tilecache_update. An obstacle touches at most 8 tiles; at most 64 add and remove requests wait for an update (NV_ERR_FULL: update first).
 */
WEFT_RECAST_API int32_t nv_tilecache_add_cylinder(NvTileCache* cache, NvVec3 position, float radius, float height, uint32_t* outId);
WEFT_RECAST_API int32_t nv_tilecache_add_box(NvTileCache* cache, NvVec3 center, NvVec3 halfExtents, float yaw, uint32_t* outId);

/** Removes an obstacle (takes effect in nv_tilecache_update). NV_ERR_NOT_FOUND when the id is not one. */
WEFT_RECAST_API int32_t nv_tilecache_remove_obstacle(NvTileCache* cache, uint32_t id);

/**
 * Processes the waiting requests and rebuilds the tiles they touch into `mesh`, at most `maxTiles` tiles in this call (0 = all: the work can be spread over frames by
 * giving a number). `*upToDate` (may be null) tells whether nothing is left to do.
 */
WEFT_RECAST_API int32_t nv_tilecache_update(NvTileCache* cache, NvNavMesh* mesh, uint32_t maxTiles, bool* upToDate);

#ifdef __cplusplus
}
#endif

#endif /* WEFT_RECAST_H */
