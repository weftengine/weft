// Our C API over Recast Navigation (weft_recast.h). One file: the bake (Recast), the navmesh and its queries (Detour), the crowd (DetourCrowd) and the tile cache (DetourTileCache).
// Everything that is built is owned by a handle or a blob; no exception leaves a function (the library is compiled without them being needed: allocation failures end in a status).

#include "weft_recast.h"

#include <algorithm>
#include <climits>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <memory>
#include <new>
#include <vector>

#include "DetourAlloc.h"
#include "DetourCommon.h"
#include "DetourCrowd.h"
#include "DetourNavMesh.h"
#include "DetourNavMeshBuilder.h"
#include "DetourNavMeshQuery.h"
#include "DetourTileCache.h"
#include "DetourTileCacheBuilder.h"
#include "Recast.h"

namespace
{

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Small helpers

using Bytes = std::vector<uint8_t>;

bool Finite(float v) { return std::isfinite(v); }
bool Finite(const NvVec3& v) { return std::isfinite(v.x) && std::isfinite(v.y) && std::isfinite(v.z); }

const float* P(const NvVec3& v) { return &v.x; }

NvVec3 V(const float* p) { return NvVec3{p[0], p[1], p[2]}; }

// Little-endian writing and reading, so that a saved navmesh is the same bytes on every platform.
struct Writer
{
    Bytes& out;
    void U32(uint32_t v)
    {
        for (int i = 0; i < 4; i++)
            out.push_back(static_cast<uint8_t>(v >> (8 * i)));
    }
    void F32(float v)
    {
        uint32_t bits;
        std::memcpy(&bits, &v, 4);
        U32(bits);
    }
    void Raw(const uint8_t* data, size_t size) { out.insert(out.end(), data, data + size); }
};

struct Reader
{
    const uint8_t* data;
    size_t size;
    size_t at = 0;
    bool Left(size_t n) const { return size - at >= n; }
    bool U32(uint32_t& v)
    {
        if (!Left(4))
            return false;
        v = 0;
        for (int i = 0; i < 4; i++)
            v |= static_cast<uint32_t>(data[at + i]) << (8 * i);
        at += 4;
        return true;
    }
    bool F32(float& v)
    {
        uint32_t bits;
        if (!U32(bits))
            return false;
        std::memcpy(&v, &bits, 4);
        return true;
    }
};

template <class T, void (*Free)(T*)>
struct Deleter
{
    void operator()(T* p) const
    {
        if (p)
            Free(p);
    }
};

using HeightfieldPtr = std::unique_ptr<rcHeightfield, Deleter<rcHeightfield, rcFreeHeightField>>;
using CompactPtr = std::unique_ptr<rcCompactHeightfield, Deleter<rcCompactHeightfield, rcFreeCompactHeightfield>>;
using LayerSetPtr = std::unique_ptr<rcHeightfieldLayerSet, Deleter<rcHeightfieldLayerSet, rcFreeHeightfieldLayerSet>>;
using ContourPtr = std::unique_ptr<rcContourSet, Deleter<rcContourSet, rcFreeContourSet>>;
using PolyMeshPtr = std::unique_ptr<rcPolyMesh, Deleter<rcPolyMesh, rcFreePolyMesh>>;
using DetailPtr = std::unique_ptr<rcPolyMeshDetail, Deleter<rcPolyMeshDetail, rcFreePolyMeshDetail>>;

// Memory from dtAlloc, freed by dtFree.
struct DtFree
{
    void operator()(void* p) const { dtFree(p); }
};
using DtBuffer = std::unique_ptr<unsigned char, DtFree>;

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// The bake: config, geometry, the heightfield up to the compact one

// Coordinates further out than this are not on a mesh and not from a bake (a volume is at most some kilometres wide, about its own centre): their squares would leave the range of a float, and their tiles the
// range of an int.
constexpr float kMaxCoordinate = 1e6f;

bool Coordinates(const float* v, int count)
{
    for (int i = 0; i < count; i++)
        if (!(v[i] >= -kMaxCoordinate && v[i] <= kMaxCoordinate))
            return false;
    return true;
}

struct Grid
{
    int tilesX, tilesZ;
};

int32_t ValidateConfig(const NvBakeConfig& c)
{
    if (!(c.cellSize > 0.0f && Finite(c.cellSize) && c.cellHeight > 0.0f && Finite(c.cellHeight)))
        return NV_ERR_ARGUMENT;
    if (!(c.agentHeight > 0.0f && Finite(c.agentHeight) && c.agentRadius >= 0.0f && Finite(c.agentRadius) && c.agentMaxClimb >= 0.0f && Finite(c.agentMaxClimb)))
        return NV_ERR_ARGUMENT;
    // The distance to the border that the erosion works with is a byte, in half cells.
    if (c.agentRadius / c.cellSize > 127.0f)
        return NV_ERR_ARGUMENT;
    if (!(c.agentMaxSlope >= 0.0f && c.agentMaxSlope < 90.0f))
        return NV_ERR_ARGUMENT;
    if (c.regionMinSize < 0 || c.regionMergeSize < 0 || c.regionMinSize > 1000 || c.regionMergeSize > 1000)
        return NV_ERR_ARGUMENT;
    if (!(c.edgeMaxLen >= 0.0f && Finite(c.edgeMaxLen) && c.edgeMaxError >= 0.0f && Finite(c.edgeMaxError)))
        return NV_ERR_ARGUMENT;
    if (c.vertsPerPoly < 3 || c.vertsPerPoly > DT_VERTS_PER_POLYGON)
        return NV_ERR_ARGUMENT;
    if (!(c.detailSampleDist >= 0.0f && Finite(c.detailSampleDist) && c.detailSampleMaxError >= 0.0f && Finite(c.detailSampleMaxError)))
        return NV_ERR_ARGUMENT;
    if (c.tileSize < 8 || c.tileSize > 1024)
        return NV_ERR_ARGUMENT;
    if (!Finite(c.boundsMin) || !Finite(c.boundsMax) || !(c.boundsMax.x > c.boundsMin.x && c.boundsMax.y > c.boundsMin.y && c.boundsMax.z > c.boundsMin.z))
        return NV_ERR_ARGUMENT;
    // The box in cells has to fit an int with room to spare, and the height in voxels the 13 bits of a span.
    double cellsX = (static_cast<double>(c.boundsMax.x) - c.boundsMin.x) / c.cellSize;
    double cellsZ = (static_cast<double>(c.boundsMax.z) - c.boundsMin.z) / c.cellSize;
    double cellsY = (static_cast<double>(c.boundsMax.y) - c.boundsMin.y) / c.cellHeight;
    if (cellsX > 1.0e8 || cellsZ > 1.0e8 || cellsY > RC_SPAN_MAX_HEIGHT)
        return NV_ERR_ARGUMENT;
    return NV_OK;
}

Grid GridOf(const NvBakeConfig& c)
{
    int gw = 0, gh = 0;
    rcCalcGridSize(P(c.boundsMin), P(c.boundsMax), c.cellSize, &gw, &gh);
    return Grid{(gw + c.tileSize - 1) / c.tileSize, (gh + c.tileSize - 1) / c.tileSize};
}

int32_t ValidateGeometry(const NvGeometry& g)
{
    if (g.triangleCount == 0)
        return NV_OK;
    if (!g.vertices || !g.indices || g.vertexCount > static_cast<uint32_t>(INT_MAX) / 3 || g.triangleCount > static_cast<uint32_t>(INT_MAX) / 3)
        return NV_ERR_ARGUMENT;
    for (uint64_t i = 0; i < static_cast<uint64_t>(g.vertexCount) * 3; i++)
        if (!std::isfinite(g.vertices[i]))
            return NV_ERR_ARGUMENT;
    for (uint64_t i = 0; i < static_cast<uint64_t>(g.triangleCount) * 3; i++)
        if (g.indices[i] < 0 || static_cast<uint32_t>(g.indices[i]) >= g.vertexCount)
            return NV_ERR_ARGUMENT;
    if (g.areas)
        for (uint32_t i = 0; i < g.triangleCount; i++)
            if (g.areas[i] >= NV_AREA_COUNT)
                return NV_ERR_ARGUMENT;
    return NV_OK;
}

int32_t ValidateVolumes(const NvAreaVolume* volumes, uint32_t count)
{
    if (count && !volumes)
        return NV_ERR_ARGUMENT;
    for (uint32_t i = 0; i < count; i++)
    {
        const NvAreaVolume& v = volumes[i];
        if (!Finite(v.center) || !Finite(v.halfExtents) || !Finite(v.yaw) || v.halfExtents.x < 0 || v.halfExtents.y < 0 || v.halfExtents.z < 0 || v.area >= NV_AREA_COUNT)
            return NV_ERR_ARGUMENT;
    }
    return NV_OK;
}

// The rcConfig of one tile: the grid cell of tile (tx, ty) grown by the border that the bake reads around it, so that what is near a tile's edge is seen on both sides.
rcConfig TileConfig(const NvBakeConfig& c, int tx, int ty)
{
    rcConfig cfg;
    std::memset(&cfg, 0, sizeof(cfg));
    cfg.cs = c.cellSize;
    cfg.ch = c.cellHeight;
    cfg.walkableSlopeAngle = c.agentMaxSlope;
    // Higher than the highest column is as good as endless, and would not fit an int.
    cfg.walkableHeight = static_cast<int>(std::min(std::ceil(c.agentHeight / c.cellHeight), static_cast<float>(RC_SPAN_MAX_HEIGHT)));
    cfg.walkableClimb = static_cast<int>(std::min(std::floor(c.agentMaxClimb / c.cellHeight), static_cast<float>(RC_SPAN_MAX_HEIGHT)));
    cfg.walkableRadius = static_cast<int>(std::ceil(c.agentRadius / c.cellSize));
    cfg.maxEdgeLen = static_cast<int>(c.edgeMaxLen / c.cellSize);
    cfg.maxSimplificationError = c.edgeMaxError;
    cfg.minRegionArea = c.regionMinSize * c.regionMinSize;
    cfg.mergeRegionArea = c.regionMergeSize * c.regionMergeSize;
    cfg.maxVertsPerPoly = c.vertsPerPoly;
    cfg.detailSampleDist = c.detailSampleDist;
    cfg.detailSampleMaxError = c.detailSampleMaxError;
    cfg.tileSize = c.tileSize;
    cfg.borderSize = cfg.walkableRadius + 3;
    cfg.width = c.tileSize + cfg.borderSize * 2;
    cfg.height = c.tileSize + cfg.borderSize * 2;
    const float tileWorld = static_cast<float>(c.tileSize) * c.cellSize;
    const float border = static_cast<float>(cfg.borderSize) * c.cellSize;
    cfg.bmin[0] = c.boundsMin.x + static_cast<float>(tx) * tileWorld - border;
    cfg.bmin[1] = c.boundsMin.y;
    cfg.bmin[2] = c.boundsMin.z + static_cast<float>(ty) * tileWorld - border;
    cfg.bmax[0] = c.boundsMin.x + static_cast<float>(tx + 1) * tileWorld + border;
    cfg.bmax[1] = c.boundsMax.y;
    cfg.bmax[2] = c.boundsMin.z + static_cast<float>(ty + 1) * tileWorld + border;
    return cfg;
}

// Rasterizes the triangles that touch the tile, filters the spans, builds the compact heightfield, marks the volumes and erodes by the agent radius. Both the navmesh tile and
// the tile cache layers go on from here.
int32_t BuildCompact(rcContext& ctx, const rcConfig& cfg, const NvGeometry& geometry, const NvAreaVolume* volumes, uint32_t volumeCount, CompactPtr& compact)
{
    HeightfieldPtr solid(rcAllocHeightfield());
    if (!solid || !rcCreateHeightfield(&ctx, *solid, cfg.width, cfg.height, cfg.bmin, cfg.bmax, cfg.cs, cfg.ch))
        return NV_ERR_MEMORY;

    if (geometry.triangleCount > 0)
    {
        std::vector<int> triangles;
        std::vector<unsigned char> areas;
        const float* verts = geometry.vertices;
        for (uint32_t t = 0; t < geometry.triangleCount; t++)
        {
            const int* ix = geometry.indices + static_cast<size_t>(t) * 3;
            const float* a = verts + static_cast<size_t>(ix[0]) * 3;
            const float* b = verts + static_cast<size_t>(ix[1]) * 3;
            const float* d = verts + static_cast<size_t>(ix[2]) * 3;
            const float minX = std::min({a[0], b[0], d[0]}), maxX = std::max({a[0], b[0], d[0]});
            const float minZ = std::min({a[2], b[2], d[2]}), maxZ = std::max({a[2], b[2], d[2]});
            if (maxX < cfg.bmin[0] || minX > cfg.bmax[0] || maxZ < cfg.bmin[2] || minZ > cfg.bmax[2])
                continue;
            triangles.insert(triangles.end(), {ix[0], ix[1], ix[2]});
            areas.push_back(geometry.areas ? geometry.areas[t] : static_cast<unsigned char>(NV_AREA_DEFAULT));
        }

        if (!triangles.empty())
        {
            const int count = static_cast<int>(areas.size());
            // Steep triangles are not walkable whatever their area; the area stays on the rest.
            rcClearUnwalkableTriangles(&ctx, cfg.walkableSlopeAngle, verts, static_cast<int>(geometry.vertexCount), triangles.data(), count, areas.data());
            if (!rcRasterizeTriangles(&ctx, verts, static_cast<int>(geometry.vertexCount), triangles.data(), areas.data(), count, *solid, cfg.walkableClimb))
                return NV_ERR_BUILD;
        }
    }

    rcFilterLowHangingWalkableObstacles(&ctx, cfg.walkableClimb, *solid);
    rcFilterLedgeSpans(&ctx, cfg.walkableHeight, cfg.walkableClimb, *solid);
    rcFilterWalkableLowHeightSpans(&ctx, cfg.walkableHeight, *solid);

    compact.reset(rcAllocCompactHeightfield());
    if (!compact || !rcBuildCompactHeightfield(&ctx, cfg.walkableHeight, cfg.walkableClimb, *solid, *compact))
        return NV_ERR_BUILD;
    solid.reset();

    // The volumes go before the erosion, so that a cut (area 0) keeps the agent's radius away as a wall does.
    for (uint32_t i = 0; i < volumeCount; i++)
    {
        const NvAreaVolume& v = volumes[i];
        const float cs = std::cos(v.yaw), sn = std::sin(v.yaw);
        float poly[12];
        const float corners[4][2] = {{-v.halfExtents.x, -v.halfExtents.z}, {v.halfExtents.x, -v.halfExtents.z}, {v.halfExtents.x, v.halfExtents.z}, {-v.halfExtents.x, v.halfExtents.z}};
        for (int k = 0; k < 4; k++)
        {
            poly[k * 3 + 0] = v.center.x + corners[k][0] * cs + corners[k][1] * sn;
            poly[k * 3 + 1] = v.center.y;
            poly[k * 3 + 2] = v.center.z - corners[k][0] * sn + corners[k][1] * cs;
        }
        rcMarkConvexPolyArea(&ctx, poly, 4, v.center.y - v.halfExtents.y, v.center.y + v.halfExtents.y, v.area, *compact);
    }

    if (!rcErodeWalkableArea(&ctx, cfg.walkableRadius, *compact))
        return NV_ERR_BUILD;
    return NV_OK;
}

void SetStatus(int32_t* out, int32_t value)
{
    if (out)
        *out = value;
}

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Tile cache layers use no compression: a layer is its header and three byte grids (height, area, connections).

struct IdentityCompressor : dtTileCacheCompressor
{
    int maxCompressedSize(const int bufferSize) override { return bufferSize; }
    dtStatus compress(const unsigned char* buffer, const int bufferSize, unsigned char* compressed, const int maxCompressedSize, int* compressedSize) override
    {
        if (maxCompressedSize < bufferSize)
            return DT_FAILURE | DT_BUFFER_TOO_SMALL;
        std::memcpy(compressed, buffer, static_cast<size_t>(bufferSize));
        *compressedSize = bufferSize;
        return DT_SUCCESS;
    }
    dtStatus decompress(const unsigned char* compressed, const int compressedSize, unsigned char* buffer, const int maxBufferSize, int* bufferSize) override
    {
        if (maxBufferSize < compressedSize)
            return DT_FAILURE | DT_BUFFER_TOO_SMALL;
        std::memcpy(buffer, compressed, static_cast<size_t>(compressedSize));
        *bufferSize = compressedSize;
        return DT_SUCCESS;
    }
};

IdentityCompressor g_identity;

// The links of a navmesh, and the same as the arrays that Detour's tile builder takes.
struct LinkSet
{
    std::vector<NvLink> links;
    std::vector<float> verts;
    std::vector<float> radii;
    std::vector<unsigned short> flags;
    std::vector<unsigned char> areas;
    std::vector<unsigned char> directions;
    std::vector<unsigned int> ids;

    void Set(std::vector<NvLink>&& value)
    {
        LinkSet made;
        for (const NvLink& link : value)
        {
            made.verts.insert(made.verts.end(), {link.start.x, link.start.y, link.start.z, link.end.x, link.end.y, link.end.z});
            made.radii.push_back(link.radius);
            made.flags.push_back(link.flags);
            made.areas.push_back(link.area);
            made.directions.push_back(link.bidirectional ? DT_OFFMESH_CON_BIDIR : 0);
            made.ids.push_back(link.id);
        }
        made.links = std::move(value);
        *this = std::move(made);
    }
};

// Gives each polygon the flags of its area when the tile cache builds a tile, and the tile the links that start in it.
struct AreaFlagsProcess : dtTileCacheMeshProcess
{
    uint16_t flags[NV_AREA_COUNT];
    const LinkSet* links = nullptr;
    void process(dtNavMeshCreateParams* params, unsigned char* polyAreas, unsigned short* polyFlags) override
    {
        for (int i = 0; i < params->polyCount; i++)
            polyFlags[i] = flags[polyAreas[i] & 63];
        if (!links || links->links.empty())
            return;
        params->offMeshConVerts = links->verts.data();
        params->offMeshConRad = links->radii.data();
        params->offMeshConFlags = links->flags.data();
        params->offMeshConAreas = links->areas.data();
        params->offMeshConDir = links->directions.data();
        params->offMeshConUserID = links->ids.data();
        params->offMeshConCount = static_cast<int>(links->links.size());
    }
};

} // namespace

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Handles

struct NvBlob
{
    Bytes bytes;
};

struct NvBlobList
{
    std::vector<Bytes> items;
};

struct NvNavMesh
{
    dtNavMesh* mesh = nullptr;
    LinkSet links;
    ~NvNavMesh() { dtFreeNavMesh(mesh); }
};

struct NvQuery
{
    dtNavMeshQuery* query = nullptr;
    std::vector<dtPolyRef> polys;
    uint32_t rng = 0x9E3779B9u;
    ~NvQuery() { dtFreeNavMeshQuery(query); }
};

struct NvCrowd
{
    dtCrowd* crowd = nullptr;
    uint32_t capacity = 0;
    ~NvCrowd() { dtFreeCrowd(crowd); }
};

struct NvTileCache
{
    dtTileCache* cache = nullptr;
    dtTileCacheAlloc alloc;
    AreaFlagsProcess process;
    ~NvTileCache() { delete cache; }
};

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Blobs

extern "C"
{

const uint8_t* nv_blob_data(const NvBlob* blob) { return blob ? blob->bytes.data() : nullptr; }
uint32_t nv_blob_size(const NvBlob* blob) { return blob ? static_cast<uint32_t>(blob->bytes.size()) : 0; }
void nv_blob_free(NvBlob* blob) { delete blob; }

uint32_t nv_bloblist_count(const NvBlobList* list) { return list ? static_cast<uint32_t>(list->items.size()) : 0; }
const uint8_t* nv_bloblist_data(const NvBlobList* list, uint32_t index) { return list && index < list->items.size() ? list->items[index].data() : nullptr; }
uint32_t nv_bloblist_size(const NvBlobList* list, uint32_t index) { return list && index < list->items.size() ? static_cast<uint32_t>(list->items[index].size()) : 0; }
void nv_bloblist_free(NvBlobList* list) { delete list; }

// -------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Baking

NvBakeConfig nv_bake_config_default(void)
{
    NvBakeConfig c;
    std::memset(&c, 0, sizeof(c));
    c.cellSize = 0.3f;
    c.cellHeight = 0.15f;
    c.agentHeight = 1.8f;
    c.agentRadius = 0.4f;
    c.agentMaxClimb = 0.4f;
    c.agentMaxSlope = 45.0f;
    c.regionMinSize = 8;
    c.regionMergeSize = 20;
    c.edgeMaxLen = 12.0f;
    c.edgeMaxError = 1.3f;
    c.vertsPerPoly = 6;
    c.detailSampleDist = 1.8f;
    c.detailSampleMaxError = 0.15f;
    c.tileSize = 32;
    c.boundsMin = NvVec3{-50.0f, -50.0f, -50.0f};
    c.boundsMax = NvVec3{50.0f, 50.0f, 50.0f};
    for (int i = 1; i < NV_AREA_COUNT; i++)
        c.areaFlags[i] = NV_FLAG_WALK;
    return c;
}

int32_t nv_bake_grid(const NvBakeConfig* config, int32_t* tilesX, int32_t* tilesZ)
{
    if (!config || !tilesX || !tilesZ)
        return NV_ERR_ARGUMENT;
    if (int32_t status = ValidateConfig(*config); status < 0)
        return status;
    Grid grid = GridOf(*config);
    *tilesX = grid.tilesX;
    *tilesZ = grid.tilesZ;
    return NV_OK;
}

int32_t nv_bake_tile_bounds(const NvBakeConfig* config, int32_t tx, int32_t ty, NvVec3* outMin, NvVec3* outMax)
{
    if (!config || !outMin || !outMax)
        return NV_ERR_ARGUMENT;
    if (int32_t status = ValidateConfig(*config); status < 0)
        return status;
    Grid grid = GridOf(*config);
    if (tx < 0 || ty < 0 || tx >= grid.tilesX || ty >= grid.tilesZ)
        return NV_ERR_ARGUMENT;
    const float tileWorld = static_cast<float>(config->tileSize) * config->cellSize;
    *outMin = NvVec3{config->boundsMin.x + static_cast<float>(tx) * tileWorld, config->boundsMin.y, config->boundsMin.z + static_cast<float>(ty) * tileWorld};
    *outMax = NvVec3{config->boundsMin.x + static_cast<float>(tx + 1) * tileWorld, config->boundsMax.y, config->boundsMin.z + static_cast<float>(ty + 1) * tileWorld};
    return NV_OK;
}

NvBlob* nv_bake_tile(const NvBakeConfig* config, const NvGeometry* geometry, const NvAreaVolume* volumes, uint32_t volumeCount, int32_t tx, int32_t ty, int32_t* status)
{
    SetStatus(status, NV_ERR_ARGUMENT);
    if (!config || !geometry)
        return nullptr;
    int32_t check = ValidateConfig(*config);
    if (check == NV_OK)
        check = ValidateGeometry(*geometry);
    if (check == NV_OK)
        check = ValidateVolumes(volumes, volumeCount);
    if (check < 0)
    {
        SetStatus(status, check);
        return nullptr;
    }
    const Grid grid = GridOf(*config);
    if (tx < 0 || ty < 0 || tx >= grid.tilesX || ty >= grid.tilesZ)
        return nullptr;

    try
    {
        rcContext ctx(false);
        const rcConfig cfg = TileConfig(*config, tx, ty);
        CompactPtr compact;
        if (int32_t built = BuildCompact(ctx, cfg, *geometry, volumes, volumeCount, compact); built < 0)
        {
            SetStatus(status, built);
            return nullptr;
        }

        if (!rcBuildDistanceField(&ctx, *compact) || !rcBuildRegions(&ctx, *compact, cfg.borderSize, cfg.minRegionArea, cfg.mergeRegionArea))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }

        ContourPtr contours(rcAllocContourSet());
        if (!contours || !rcBuildContours(&ctx, *compact, cfg.maxSimplificationError, cfg.maxEdgeLen, *contours))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }
        if (contours->nconts == 0)
        {
            SetStatus(status, NV_EMPTY);
            return nullptr;
        }

        PolyMeshPtr polyMesh(rcAllocPolyMesh());
        if (!polyMesh || !rcBuildPolyMesh(&ctx, *contours, cfg.maxVertsPerPoly, *polyMesh))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }
        if (polyMesh->npolys == 0)
        {
            SetStatus(status, NV_EMPTY);
            return nullptr;
        }

        DetailPtr detail;
        if (cfg.detailSampleDist > 0.0f)
        {
            detail.reset(rcAllocPolyMeshDetail());
            if (!detail || !rcBuildPolyMeshDetail(&ctx, *polyMesh, *compact, cfg.detailSampleDist, cfg.detailSampleMaxError, *detail))
            {
                SetStatus(status, NV_ERR_BUILD);
                return nullptr;
            }
        }
        compact.reset();

        for (int i = 0; i < polyMesh->npolys; i++)
            polyMesh->flags[i] = config->areaFlags[polyMesh->areas[i] & 63];

        dtNavMeshCreateParams params;
        std::memset(&params, 0, sizeof(params));
        params.verts = polyMesh->verts;
        params.vertCount = polyMesh->nverts;
        params.polys = polyMesh->polys;
        params.polyAreas = polyMesh->areas;
        params.polyFlags = polyMesh->flags;
        params.polyCount = polyMesh->npolys;
        params.nvp = polyMesh->nvp;
        if (detail)
        {
            params.detailMeshes = detail->meshes;
            params.detailVerts = detail->verts;
            params.detailVertsCount = detail->nverts;
            params.detailTris = detail->tris;
            params.detailTriCount = detail->ntris;
        }
        params.walkableHeight = config->agentHeight;
        params.walkableRadius = config->agentRadius;
        params.walkableClimb = config->agentMaxClimb;
        rcVcopy(params.bmin, polyMesh->bmin);
        rcVcopy(params.bmax, polyMesh->bmax);
        params.cs = cfg.cs;
        params.ch = cfg.ch;
        params.buildBvTree = true;
        params.tileX = tx;
        params.tileY = ty;
        params.tileLayer = 0;

        unsigned char* data = nullptr;
        int dataSize = 0;
        if (!dtCreateNavMeshData(&params, &data, &dataSize))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }
        DtBuffer owned(data);
        std::unique_ptr<NvBlob> blob(new NvBlob);
        blob->bytes.assign(data, data + dataSize);
        SetStatus(status, NV_OK);
        return blob.release();
    }
    catch (const std::bad_alloc&)
    {
        SetStatus(status, NV_ERR_MEMORY);
        return nullptr;
    }
}

NvBlobList* nv_bake_tile_layers(const NvBakeConfig* config, const NvGeometry* geometry, const NvAreaVolume* volumes, uint32_t volumeCount, int32_t tx, int32_t ty, int32_t* status)
{
    SetStatus(status, NV_ERR_ARGUMENT);
    if (!config || !geometry)
        return nullptr;
    int32_t check = ValidateConfig(*config);
    if (check == NV_OK)
        check = ValidateGeometry(*geometry);
    if (check == NV_OK)
        check = ValidateVolumes(volumes, volumeCount);
    if (check < 0 || config->tileSize > 255)
    {
        SetStatus(status, check < 0 ? check : NV_ERR_ARGUMENT);
        return nullptr;
    }
    const Grid grid = GridOf(*config);
    if (tx < 0 || ty < 0 || tx >= grid.tilesX || ty >= grid.tilesZ)
        return nullptr;

    try
    {
        rcContext ctx(false);
        const rcConfig cfg = TileConfig(*config, tx, ty);
        CompactPtr compact;
        if (int32_t built = BuildCompact(ctx, cfg, *geometry, volumes, volumeCount, compact); built < 0)
        {
            SetStatus(status, built);
            return nullptr;
        }

        if (!rcBuildDistanceField(&ctx, *compact))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }
        LayerSetPtr layers(rcAllocHeightfieldLayerSet());
        if (!layers || !rcBuildHeightfieldLayers(&ctx, *compact, cfg.borderSize, cfg.walkableHeight, *layers))
        {
            SetStatus(status, NV_ERR_BUILD);
            return nullptr;
        }
        if (layers->nlayers == 0)
        {
            SetStatus(status, NV_EMPTY);
            return nullptr;
        }

        std::unique_ptr<NvBlobList> list(new NvBlobList);
        for (int i = 0; i < layers->nlayers; i++)
        {
            const rcHeightfieldLayer& layer = layers->layers[i];
            dtTileCacheLayerHeader header;
            std::memset(&header, 0, sizeof(header));
            header.magic = DT_TILECACHE_MAGIC;
            header.version = DT_TILECACHE_VERSION;
            header.tx = tx;
            header.ty = ty;
            header.tlayer = i;
            rcVcopy(header.bmin, layer.bmin);
            rcVcopy(header.bmax, layer.bmax);
            header.width = static_cast<unsigned char>(layer.width);
            header.height = static_cast<unsigned char>(layer.height);
            header.minx = static_cast<unsigned char>(layer.minx);
            header.maxx = static_cast<unsigned char>(layer.maxx);
            header.miny = static_cast<unsigned char>(layer.miny);
            header.maxy = static_cast<unsigned char>(layer.maxy);
            header.hmin = static_cast<unsigned short>(layer.hmin);
            header.hmax = static_cast<unsigned short>(layer.hmax);

            unsigned char* data = nullptr;
            int dataSize = 0;
            if (dtStatusFailed(dtBuildTileCacheLayer(&g_identity, &header, layer.heights, layer.areas, layer.cons, &data, &dataSize)))
            {
                SetStatus(status, NV_ERR_BUILD);
                return nullptr;
            }
            DtBuffer owned(data);
            list->items.emplace_back(data, data + dataSize);
        }
        SetStatus(status, NV_OK);
        return list.release();
    }
    catch (const std::bad_alloc&)
    {
        SetStatus(status, NV_ERR_MEMORY);
        return nullptr;
    }
}

} // extern "C"

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// The navmesh

namespace
{

int CeilLog2(uint32_t v)
{
    int bits = 0;
    while ((1ull << bits) < v)
        bits++;
    return bits;
}

dtQueryFilter MakeFilter(const NvFilter& f)
{
    dtQueryFilter out;
    out.setIncludeFlags(f.includeFlags);
    out.setExcludeFlags(f.excludeFlags);
    for (int i = 0; i < NV_AREA_COUNT; i++)
        out.setAreaCost(i, f.areaCost[i]);
    return out;
}

bool FilterValid(const NvFilter* f)
{
    if (!f)
        return false;
    for (int i = 0; i < NV_AREA_COUNT; i++)
        if (!(f->areaCost[i] >= 0.0f) || std::isinf(f->areaCost[i]))
            return false;
    return true;
}

// The size that Detour's tile data has for the counts in its header: the data is the header and its arrays, each padded to four bytes.
bool TileDataValid(const uint8_t* data, size_t size, dtMeshHeader& copy)
{
    if (!data || size < sizeof(dtMeshHeader) || size > static_cast<size_t>(INT_MAX))
        return false;
    // The header is read as it comes; the buffer may not be aligned.
    std::memcpy(&copy, data, sizeof(copy));
    if (copy.magic != DT_NAVMESH_MAGIC || copy.version != DT_NAVMESH_VERSION)
        return false;
    if (copy.polyCount < 0 || copy.vertCount < 0 || copy.maxLinkCount < 0 || copy.detailMeshCount < 0 || copy.detailVertCount < 0 || copy.detailTriCount < 0 || copy.bvNodeCount < 0 ||
        copy.offMeshConCount < 0)
        return false;
    auto pad = [](uint64_t n) { return (n + 3) & ~static_cast<uint64_t>(3); };
    const uint64_t total = pad(sizeof(dtMeshHeader)) + pad(sizeof(float) * 3 * static_cast<uint64_t>(copy.vertCount)) + pad(sizeof(dtPoly) * static_cast<uint64_t>(copy.polyCount)) +
                           pad(sizeof(dtLink) * static_cast<uint64_t>(copy.maxLinkCount)) + pad(sizeof(dtPolyDetail) * static_cast<uint64_t>(copy.detailMeshCount)) +
                           pad(sizeof(float) * 3 * static_cast<uint64_t>(copy.detailVertCount)) + pad(4 * static_cast<uint64_t>(copy.detailTriCount)) +
                           pad(sizeof(dtBVNode) * static_cast<uint64_t>(copy.bvNodeCount)) + pad(sizeof(dtOffMeshConnection) * static_cast<uint64_t>(copy.offMeshConCount));
    return total == size;
}

// Detour uses the indices in a tile as they are, and a tile may come from the file of a mod: every index has to be inside the array it is for. `data` is aligned and TileDataValid.
// Off-mesh connections are refused: no bake of ours makes them, links are put in by nv_navmesh_set_links.
bool TileContentValid(const uint8_t* data, const dtMeshHeader& h)
{
    if (h.polyCount < 1 || h.maxLinkCount < 1 || h.offMeshConCount != 0 || h.detailMeshCount != h.polyCount)
        return false;
    if (!Coordinates(h.bmin, 3) || !Coordinates(h.bmax, 3) || !Coordinates(&h.walkableHeight, 1) || !Coordinates(&h.walkableRadius, 1) || !Coordinates(&h.walkableClimb, 1) ||
        !Coordinates(&h.bvQuantFactor, 1))
        return false;

    // The arrays, in the order and with the padding of dtNavMesh::addTile.
    size_t at = dtAlign4(sizeof(dtMeshHeader));
    auto next = [&](size_t bytes) {
        const uint8_t* start = data + at;
        at += (bytes + 3) & ~static_cast<size_t>(3);
        return start;
    };
    const float* verts = reinterpret_cast<const float*>(next(sizeof(float) * 3 * h.vertCount));
    const dtPoly* polys = reinterpret_cast<const dtPoly*>(next(sizeof(dtPoly) * h.polyCount));
    next(sizeof(dtLink) * h.maxLinkCount); // Detour writes the links itself
    const dtPolyDetail* details = reinterpret_cast<const dtPolyDetail*>(next(sizeof(dtPolyDetail) * h.detailMeshCount));
    const float* detailVerts = reinterpret_cast<const float*>(next(sizeof(float) * 3 * h.detailVertCount));
    const uint8_t* detailTris = next(4 * static_cast<size_t>(h.detailTriCount));
    const dtBVNode* nodes = reinterpret_cast<const dtBVNode*>(next(sizeof(dtBVNode) * h.bvNodeCount));

    if (!Coordinates(verts, h.vertCount * 3) || !Coordinates(detailVerts, h.detailVertCount * 3))
        return false;
    for (int i = 0; i < h.polyCount; i++)
    {
        const dtPoly& poly = polys[i];
        if (poly.getType() != DT_POLYTYPE_GROUND || poly.vertCount < 3 || poly.vertCount > DT_VERTS_PER_POLYGON)
            return false;
        for (int j = 0; j < poly.vertCount; j++)
        {
            if (poly.verts[j] >= h.vertCount)
                return false;
            if (!(poly.neis[j] & DT_EXT_LINK) && poly.neis[j] > h.polyCount)
                return false;
        }

        // The nearest point on a polygon is looked for along the edges of its triangles: there has to be an edge, and one that is on the outside.
        const dtPolyDetail& detail = details[i];
        if (detail.triCount < 1 || static_cast<uint64_t>(detail.triBase) + detail.triCount > static_cast<uint64_t>(h.detailTriCount))
            return false;
        bool boundary = false;
        for (int j = 0; j < detail.triCount; j++)
        {
            const uint8_t* tri = &detailTris[(static_cast<size_t>(detail.triBase) + j) * 4];
            for (int k = 0; k < 3; k++)
            {
                if (tri[k] >= poly.vertCount && static_cast<uint64_t>(detail.vertBase) + (tri[k] - poly.vertCount) >= static_cast<uint64_t>(h.detailVertCount))
                    return false;
                boundary |= (dtGetDetailTriEdgeFlags(tri[3], k) & DT_DETAIL_EDGE_BOUNDARY) != 0;
            }
        }
        if (!boundary)
            return false;
    }

    // A node is a leaf with its polygon, or says how many nodes to skip.
    for (int i = 0; i < h.bvNodeCount; i++)
    {
        const int64_t value = nodes[i].i;
        if (value >= h.polyCount || i - value > h.bvNodeCount)
            return false;
    }
    return true;
}

int32_t AddTileData(dtNavMesh* mesh, const uint8_t* data, size_t size)
{
    dtMeshHeader header;
    if (!TileDataValid(data, size, header))
        return NV_ERR_DATA;
    if (header.polyCount > mesh->getParams()->maxPolys)
        return NV_ERR_DATA;

    unsigned char* copy = static_cast<unsigned char*>(dtAlloc(size, DT_ALLOC_PERM));
    if (!copy)
        return NV_ERR_MEMORY;
    std::memcpy(copy, data, size);
    if (!TileContentValid(copy, header))
    {
        dtFree(copy);
        return NV_ERR_DATA;
    }

    if (dtTileRef old = mesh->getTileRefAt(header.x, header.y, header.layer))
        mesh->removeTile(old, nullptr, nullptr);
    dtStatus status = mesh->addTile(copy, static_cast<int>(size), DT_TILE_FREE_DATA, 0, nullptr);
    if (dtStatusFailed(status))
    {
        dtFree(copy);
        if (status & DT_OUT_OF_MEMORY)
            return NV_ERR_FULL;
        return NV_ERR_DATA;
    }
    return NV_OK;
}

// How many tiles there may be over each other in one place of a mesh that has links (the engine's dynamic meshes have up to 3).
constexpr int kMaxTileLayers = 4;

// Which tile, of the 3 by 3 round a box, a point is in, as Detour's builder has it: 0xff is the box itself (its low borders count as in it, its high ones do not).
unsigned char SideOf(const NvVec3& p, const dtMeshHeader& h)
{
    const int x = p.x >= h.bmax[0] ? 1 : p.x < h.bmin[0] ? -1 : 0;
    const int z = p.z >= h.bmax[2] ? 1 : p.z < h.bmin[2] ? -1 : 0;
    if (x == 0 && z == 0)
        return 0xff;
    if (x > 0)
        return z == 0 ? 0 : z > 0 ? 1 : 7;
    if (x < 0)
        return z == 0 ? 4 : z > 0 ? 3 : 5;
    return z > 0 ? 2 : 6;
}

// Whether a link that starts at `p` is stored in the tile.
bool StartsIn(const NvLink& link, const dtMeshHeader& h)
{
    return SideOf(link.start, h) == 0xff && link.start.y >= h.bmin[1] - h.walkableClimb && link.start.y <= h.bmax[1] + h.walkableClimb;
}

// The data of a tile with `links` in place of the off-mesh connections it has: the ground is copied, and what Detour's builder adds for connections (two vertices, a polygon and the connection for each that starts
// in the tile, and room for the links of both ends) is added again. The tile takes as many links as it has room for in `maxPolys` polygons; `outAll` says whether that is all of them. A buffer of dtAlloc; null when
// there is no memory.
DtBuffer Weave(const dtMeshTile& tile, const std::vector<NvLink>& links, int maxPolys, int& outSize, bool& outAll)
{
    const dtMeshHeader& h = *tile.header;
    const int groundPolys = h.offMeshBase, groundVerts = h.vertCount - 2 * h.offMeshConCount;
    const int room = std::min({maxPolys, 0xffff - 1, groundPolys + (0xffff - 1 - groundVerts) / 2}) - groundPolys;
    std::vector<const NvLink*> stored;
    int landing = 0;
    outAll = true;
    for (const NvLink& link : links)
    {
        if (StartsIn(link, h))
        {
            if (static_cast<int>(stored.size()) < room)
                stored.push_back(&link);
            else
                outAll = false;
        }
        if (SideOf(link.end, h) == 0xff)
            landing++;
    }
    const int count = static_cast<int>(stored.size());

    // Detour makes a link both ways between the ground and a connection's start, one to the ground at its end in each layer of the tile there, and one back from that ground. The room for the links of the ground is a
    // link for each edge and two more for one on the border of the tile.
    int maxLinks = (2 + kMaxTileLayers) * count + landing;
    for (int i = 0; i < groundPolys; i++)
        for (int j = 0; j < tile.polys[i].vertCount; j++)
            maxLinks += (tile.polys[i].neis[j] & DT_EXT_LINK) ? 3 : 1;

    dtMeshHeader made = h;
    made.polyCount = groundPolys + count;
    made.vertCount = groundVerts + 2 * count;
    made.maxLinkCount = maxLinks;
    made.offMeshConCount = count;
    const size_t sizes[] = {sizeof(dtMeshHeader), sizeof(float) * 3 * made.vertCount, sizeof(dtPoly) * made.polyCount, sizeof(dtLink) * made.maxLinkCount, sizeof(dtPolyDetail) * made.detailMeshCount,
                            sizeof(float) * 3 * made.detailVertCount, size_t{4} * made.detailTriCount, sizeof(dtBVNode) * made.bvNodeCount, sizeof(dtOffMeshConnection) * made.offMeshConCount};
    size_t total = 0;
    for (size_t size : sizes)
        total += (size + 3) & ~size_t{3};
    if (total > static_cast<size_t>(INT_MAX))
        return nullptr;
    DtBuffer data(static_cast<unsigned char*>(dtAlloc(total, DT_ALLOC_PERM)));
    if (!data)
        return nullptr;
    std::memset(data.get(), 0, total);

    unsigned char* parts[9];
    size_t at = 0;
    for (int i = 0; i < 9; i++)
    {
        parts[i] = data.get() + at;
        at += (sizes[i] + 3) & ~size_t{3};
    }
    auto copy = [](void* to, const void* from, size_t bytes) {
        if (bytes > 0)
            std::memcpy(to, from, bytes);
    };
    float* verts = reinterpret_cast<float*>(parts[1]);
    dtPoly* polys = reinterpret_cast<dtPoly*>(parts[2]);
    dtOffMeshConnection* connections = reinterpret_cast<dtOffMeshConnection*>(parts[8]);
    copy(parts[0], &made, sizeof(made));
    copy(verts, tile.verts, sizeof(float) * 3 * groundVerts);
    copy(polys, tile.polys, sizeof(dtPoly) * groundPolys);
    copy(parts[4], tile.detailMeshes, sizes[4]);
    copy(parts[5], tile.detailVerts, sizes[5]);
    copy(parts[6], tile.detailTris, sizes[6]);
    copy(parts[7], tile.bvTree, sizes[7]);
    for (int i = 0; i < groundPolys; i++)
        polys[i].firstLink = 0; // Detour writes it when the tile is added; 0 is what the builder leaves
    for (int i = 0; i < count; i++)
    {
        const NvLink& link = *stored[i];
        float* ends3 = &verts[(groundVerts + 2 * i) * 3];
        dtVcopy(ends3, P(link.start));
        dtVcopy(ends3 + 3, P(link.end));
        dtPoly& poly = polys[groundPolys + i];
        poly.vertCount = 2;
        poly.verts[0] = static_cast<unsigned short>(groundVerts + 2 * i);
        poly.verts[1] = static_cast<unsigned short>(groundVerts + 2 * i + 1);
        poly.flags = link.flags;
        poly.setArea(link.area);
        poly.setType(DT_POLYTYPE_OFFMESH_CONNECTION);
        dtOffMeshConnection& connection = connections[i];
        dtVcopy(connection.pos, P(link.start));
        dtVcopy(connection.pos + 3, P(link.end));
        connection.rad = link.radius;
        connection.poly = static_cast<unsigned short>(groundPolys + i);
        connection.flags = link.bidirectional ? DT_OFFMESH_CON_BIDIR : 0;
        connection.side = SideOf(link.end, h);
        connection.userId = link.id;
    }
    outSize = static_cast<int>(total);
    return data;
}

// Puts a tile in again with the links it should have: NV_ERR_FULL when it has no room for all of them (it then has those with the lowest ids).
int32_t Reweave(dtNavMesh* mesh, const dtMeshTile* tile, const std::vector<NvLink>& links)
{
    int size = 0;
    bool all = true;
    DtBuffer data = Weave(*tile, links, mesh->getParams()->maxPolys, size, all);
    if (!data)
        return NV_ERR_MEMORY;
    mesh->removeTile(mesh->getTileRef(tile), nullptr, nullptr);
    if (dtStatusFailed(mesh->addTile(data.get(), size, DT_TILE_FREE_DATA, 0, nullptr)))
        return NV_ERR_FULL;
    data.release();
    return all ? NV_OK : NV_ERR_FULL;
}

bool SameLink(const NvLink& a, const NvLink& b)
{
    return a.id == b.id && a.radius == b.radius && a.flags == b.flags && a.area == b.area && a.bidirectional == b.bidirectional &&
           std::memcmp(&a.start, &b.start, sizeof(NvVec3)) == 0 && std::memcmp(&a.end, &b.end, sizeof(NvVec3)) == 0;
}

// The tiles in the order that they are listed and saved: by layer, then z, then x.
std::vector<const dtMeshTile*> OrderedTiles(const dtNavMesh* mesh)
{
    std::vector<const dtMeshTile*> tiles;
    for (int i = 0; i < mesh->getMaxTiles(); i++)
    {
        const dtMeshTile* tile = mesh->getTile(i);
        if (tile && tile->header && tile->dataSize > 0)
            tiles.push_back(tile);
    }
    std::sort(tiles.begin(), tiles.end(), [](const dtMeshTile* a, const dtMeshTile* b) {
        if (a->header->layer != b->header->layer)
            return a->header->layer < b->header->layer;
        if (a->header->y != b->header->y)
            return a->header->y < b->header->y;
        return a->header->x < b->header->x;
    });
    return tiles;
}

uint32_t TileTriangleCount(const dtMeshTile* tile)
{
    uint32_t count = 0;
    for (int i = 0; i < tile->header->polyCount; i++)
    {
        const dtPoly& poly = tile->polys[i];
        if (poly.getType() == DT_POLYTYPE_OFFMESH_CONNECTION)
            continue;
        count += tile->header->detailMeshCount > 0 ? tile->detailMeshes[i].triCount : (poly.vertCount >= 3 ? poly.vertCount - 2u : 0u);
    }
    return count;
}

// Appends the triangles of a tile to `out` while there is room, and returns how many the tile has.
uint32_t TileTriangles(const dtMeshTile* tile, NvDebugTriangle* out, uint32_t capacity, uint32_t& written)
{
    uint32_t count = 0;
    auto emit = [&](const float* a, const float* b, const float* c, const dtPoly& poly) {
        if (written < capacity)
        {
            NvDebugTriangle& t = out[written++];
            t.a = V(a);
            t.b = V(b);
            t.c = V(c);
            t.area = poly.getArea();
            t.flags = poly.flags;
        }
        count++;
    };
    for (int i = 0; i < tile->header->polyCount; i++)
    {
        const dtPoly& poly = tile->polys[i];
        if (poly.getType() == DT_POLYTYPE_OFFMESH_CONNECTION)
            continue;
        if (tile->header->detailMeshCount > 0)
        {
            const dtPolyDetail& detail = tile->detailMeshes[i];
            for (int j = 0; j < detail.triCount; j++)
            {
                const unsigned char* tri = &tile->detailTris[(detail.triBase + j) * 4];
                const float* v[3];
                for (int k = 0; k < 3; k++)
                    v[k] = tri[k] < poly.vertCount ? &tile->verts[poly.verts[tri[k]] * 3] : &tile->detailVerts[(detail.vertBase + (tri[k] - poly.vertCount)) * 3];
                emit(v[0], v[1], v[2], poly);
            }
        }
        else
        {
            for (int j = 2; j < poly.vertCount; j++)
                emit(&tile->verts[poly.verts[0] * 3], &tile->verts[poly.verts[j - 1] * 3], &tile->verts[poly.verts[j] * 3], poly);
        }
    }
    return count;
}

// Appends the polygon edges of a tile to `out` while there is room, and returns how many the tile has.
uint32_t TileEdges(const dtMeshTile* tile, NvDebugEdge* out, uint32_t capacity, uint32_t& written)
{
    uint32_t count = 0;
    for (int i = 0; i < tile->header->polyCount; i++)
    {
        const dtPoly& poly = tile->polys[i];
        if (poly.getType() == DT_POLYTYPE_OFFMESH_CONNECTION)
            continue;
        for (int j = 0; j < poly.vertCount; j++)
        {
            const unsigned short next = poly.neis[j];
            uint32_t flags = 0;
            if (next == 0)
                flags = NV_EDGE_BORDER;
            else if (next & DT_EXT_LINK)
                flags = NV_EDGE_PORTAL;
            else if (next - 1 < i)
                continue; // the other polygon of the pair draws it
            if (written < capacity)
            {
                NvDebugEdge& e = out[written++];
                e.a = V(&tile->verts[poly.verts[j] * 3]);
                e.b = V(&tile->verts[poly.verts[(j + 1) % poly.vertCount] * 3]);
                e.flags = flags;
            }
            count++;
        }
    }
    return count;
}

constexpr uint32_t kMeshMagic = 0x534D564Eu; // 'N' 'V' 'M' 'S' in a little-endian file
constexpr uint32_t kMeshVersion = 1;

} // namespace

extern "C"
{

int32_t nv_navmesh_desc(const NvBakeConfig* config, uint32_t layersPerTile, NvNavMeshDesc* out)
{
    if (!config || !out || layersPerTile == 0 || layersPerTile > 32)
        return NV_ERR_ARGUMENT;
    if (int32_t status = ValidateConfig(*config); status < 0)
        return status;
    const Grid grid = GridOf(*config);
    const uint64_t tiles = static_cast<uint64_t>(grid.tilesX) * static_cast<uint64_t>(grid.tilesZ) * layersPerTile;
    if (tiles == 0 || tiles > 65536)
        return NV_ERR_ARGUMENT;
    const int tileBits = CeilLog2(static_cast<uint32_t>(tiles));
    const int polyBits = std::min(22 - tileBits, 16);
    out->origin = config->boundsMin;
    out->tileWidth = static_cast<float>(config->tileSize) * config->cellSize;
    out->tileHeight = out->tileWidth;
    out->maxTiles = static_cast<uint32_t>(tiles);
    out->maxPolysPerTile = 1u << polyBits;
    return NV_OK;
}

NvNavMesh* nv_navmesh_create(const NvNavMeshDesc* desc)
{
    // A tile is not smaller than a centimetre: the number of a tile kMaxCoordinate away has to fit an int.
    if (!desc || !Coordinates(&desc->origin.x, 3) || !(desc->tileWidth >= 0.01f && Finite(desc->tileWidth)) || !(desc->tileHeight >= 0.01f && Finite(desc->tileHeight)) || desc->maxTiles == 0 ||
        desc->maxPolysPerTile == 0 || desc->maxTiles > (1u << 20) || desc->maxPolysPerTile > (1u << 20))
        return nullptr;
    if (CeilLog2(desc->maxTiles) + CeilLog2(desc->maxPolysPerTile) > 22)
        return nullptr;
    std::unique_ptr<NvNavMesh> mesh(new (std::nothrow) NvNavMesh);
    if (!mesh)
        return nullptr;
    mesh->mesh = dtAllocNavMesh();
    if (!mesh->mesh)
        return nullptr;
    dtNavMeshParams params;
    std::memset(&params, 0, sizeof(params));
    dtVcopy(params.orig, P(desc->origin));
    params.tileWidth = desc->tileWidth;
    params.tileHeight = desc->tileHeight;
    params.maxTiles = static_cast<int>(desc->maxTiles);
    params.maxPolys = static_cast<int>(desc->maxPolysPerTile);
    if (dtStatusFailed(mesh->mesh->init(&params)))
        return nullptr;
    return mesh.release();
}

void nv_navmesh_destroy(NvNavMesh* mesh) { delete mesh; }

int32_t nv_navmesh_add_tile(NvNavMesh* mesh, const uint8_t* data, uint32_t size)
{
    if (!mesh)
        return NV_ERR_ARGUMENT;
    if (int32_t status = AddTileData(mesh->mesh, data, size); status < 0)
        return status;
    if (!mesh->links.links.empty())
    {
        dtMeshHeader header;
        std::memcpy(&header, data, sizeof(header));
        return Reweave(mesh->mesh, mesh->mesh->getTileAt(header.x, header.y, header.layer), mesh->links.links);
    }
    return NV_OK;
}

int32_t nv_navmesh_set_links(NvNavMesh* mesh, const NvLink* links, uint32_t count)
{
    if (!mesh || (count > 0 && !links) || count > 65535)
        return NV_ERR_ARGUMENT;
    try
    {
        auto byId = [](const NvLink& a, const NvLink& b) { return a.id < b.id; };
        std::vector<NvLink> next(links, links + count);
        std::sort(next.begin(), next.end(), byId);
        for (size_t i = 0; i < next.size(); i++)
        {
            const NvLink& link = next[i];
            if (!Coordinates(&link.start.x, 3) || !Coordinates(&link.end.x, 3) || !(link.radius > 0.0f && link.radius <= kMaxCoordinate) || link.area >= NV_AREA_COUNT || (i > 0 && next[i - 1].id == link.id))
                return NV_ERR_ARGUMENT;
        }

        // The links that came, went or changed (both ways they were), and the tiles that have an end of one.
        std::vector<NvLink> changed;
        const std::vector<NvLink>& now = mesh->links.links;
        for (size_t a = 0, b = 0; a < now.size() || b < next.size();)
        {
            if (b == next.size() || (a < now.size() && now[a].id < next[b].id))
                changed.push_back(now[a++]);
            else if (a == now.size() || next[b].id < now[a].id)
                changed.push_back(next[b++]);
            else
            {
                if (!SameLink(now[a], next[b]))
                {
                    changed.push_back(now[a]);
                    changed.push_back(next[b]);
                }
                a++;
                b++;
            }
        }
        if (changed.empty())
            return NV_OK;

        std::vector<dtTileRef> touched;
        for (const dtMeshTile* tile : OrderedTiles(mesh->mesh))
            for (const NvLink& link : changed)
                if (StartsIn(link, *tile->header) || SideOf(link.end, *tile->header) == 0xff)
                {
                    touched.push_back(mesh->mesh->getTileRef(tile));
                    break;
                }
        mesh->links.Set(std::move(next));
        int32_t result = NV_OK;
        for (dtTileRef ref : touched)
            if (int32_t status = Reweave(mesh->mesh, mesh->mesh->getTileByRef(ref), mesh->links.links); status < 0)
                result = status;
        return result;
    }
    catch (const std::bad_alloc&)
    {
        return NV_ERR_MEMORY;
    }
}

bool nv_navmesh_link_connected(const NvNavMesh* mesh, uint32_t id)
{
    if (!mesh)
        return false;
    const dtNavMesh* nav = mesh->mesh;
    for (int i = 0; i < nav->getMaxTiles(); i++)
    {
        const dtMeshTile* tile = nav->getTile(i);
        if (!tile || !tile->header)
            continue;
        for (int k = 0; k < tile->header->offMeshConCount; k++)
        {
            const dtOffMeshConnection& connection = tile->offMeshCons[k];
            if (connection.userId != id)
                continue;
            bool ends[2] = {false, false};
            for (unsigned int l = tile->polys[connection.poly].firstLink; l != DT_NULL_LINK; l = tile->links[l].next)
                if (tile->links[l].edge < 2)
                    ends[tile->links[l].edge] = true;
            if (ends[0] && ends[1])
                return true; // a tile of several levels has it once in each: one of them is enough
        }
    }
    return false;
}

int32_t nv_navmesh_remove_tile(NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer)
{
    if (!mesh)
        return NV_ERR_ARGUMENT;
    dtTileRef ref = mesh->mesh->getTileRefAt(tx, ty, layer);
    if (!ref)
        return NV_ERR_NOT_FOUND;
    mesh->mesh->removeTile(ref, nullptr, nullptr);
    return NV_OK;
}

uint32_t nv_navmesh_tile_count(const NvNavMesh* mesh) { return mesh ? static_cast<uint32_t>(OrderedTiles(mesh->mesh).size()) : 0; }

uint32_t nv_navmesh_poly_count(const NvNavMesh* mesh)
{
    uint32_t count = 0;
    if (mesh)
        for (const dtMeshTile* tile : OrderedTiles(mesh->mesh))
            count += static_cast<uint32_t>(tile->header->offMeshBase);
    return count;
}

uint32_t nv_navmesh_get_tiles(const NvNavMesh* mesh, NvTileInfo* out, uint32_t capacity)
{
    if (!mesh)
        return 0;
    std::vector<const dtMeshTile*> tiles = OrderedTiles(mesh->mesh);
    for (size_t i = 0; i < tiles.size() && i < capacity; i++)
    {
        const dtMeshHeader* h = tiles[i]->header;
        out[i] = NvTileInfo{h->x, h->y, h->layer, static_cast<uint32_t>(h->polyCount), V(h->bmin), V(h->bmax)};
    }
    return static_cast<uint32_t>(tiles.size());
}

uint32_t nv_navmesh_triangle_count(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer)
{
    if (!mesh)
        return 0;
    if (tx >= 0)
    {
        const dtMeshTile* tile = mesh->mesh->getTileAt(tx, ty, layer);
        return tile ? TileTriangleCount(tile) : 0;
    }
    uint32_t count = 0;
    for (const dtMeshTile* tile : OrderedTiles(mesh->mesh))
        count += TileTriangleCount(tile);
    return count;
}

uint32_t nv_navmesh_get_triangles(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer, NvDebugTriangle* out, uint32_t capacity)
{
    if (!mesh)
        return 0;
    uint32_t written = 0, total = 0;
    if (tx >= 0)
    {
        const dtMeshTile* tile = mesh->mesh->getTileAt(tx, ty, layer);
        return tile ? TileTriangles(tile, out, capacity, written) : 0;
    }
    for (const dtMeshTile* tile : OrderedTiles(mesh->mesh))
        total += TileTriangles(tile, out, capacity, written);
    return total;
}

uint32_t nv_navmesh_get_edges(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer, NvDebugEdge* out, uint32_t capacity)
{
    if (!mesh)
        return 0;
    uint32_t written = 0, total = 0;
    if (tx >= 0)
    {
        const dtMeshTile* tile = mesh->mesh->getTileAt(tx, ty, layer);
        return tile ? TileEdges(tile, out, capacity, written) : 0;
    }
    for (const dtMeshTile* tile : OrderedTiles(mesh->mesh))
        total += TileEdges(tile, out, capacity, written);
    return total;
}

uint32_t nv_navmesh_edge_count(const NvNavMesh* mesh, int32_t tx, int32_t ty, int32_t layer) { return nv_navmesh_get_edges(mesh, tx, ty, layer, nullptr, 0); }

NvBlob* nv_navmesh_serialize(const NvNavMesh* mesh)
{
    if (!mesh)
        return nullptr;
    try
    {
        std::unique_ptr<NvBlob> blob(new NvBlob);
        Writer w{blob->bytes};
        const dtNavMeshParams* params = mesh->mesh->getParams();
        const std::vector<const dtMeshTile*> tiles = OrderedTiles(mesh->mesh);
        w.U32(kMeshMagic);
        w.U32(kMeshVersion);
        for (int i = 0; i < 3; i++)
            w.F32(params->orig[i]);
        w.F32(params->tileWidth);
        w.F32(params->tileHeight);
        w.U32(static_cast<uint32_t>(params->maxTiles));
        w.U32(static_cast<uint32_t>(params->maxPolys));
        w.U32(static_cast<uint32_t>(tiles.size()));
        for (const dtMeshTile* tile : tiles)
        {
            // Without the links, and without what Detour wrote in the tile while it was in use: the same mesh is always the same bytes.
            int size = 0;
            bool all = true;
            const DtBuffer ground = Weave(*tile, {}, mesh->mesh->getParams()->maxPolys, size, all);
            if (!ground)
                return nullptr;
            w.U32(static_cast<uint32_t>(size));
            w.Raw(ground.get(), static_cast<size_t>(size));
        }
        return blob.release();
    }
    catch (const std::bad_alloc&)
    {
        return nullptr;
    }
}

NvNavMesh* nv_navmesh_deserialize(const uint8_t* data, uint32_t size, int32_t* status)
{
    SetStatus(status, NV_ERR_DATA);
    if (!data)
        return nullptr;
    Reader r{data, size};
    uint32_t magic = 0, version = 0, maxTiles = 0, maxPolys = 0, tileCount = 0;
    NvNavMeshDesc desc{};
    if (!r.U32(magic) || magic != kMeshMagic || !r.U32(version) || version != kMeshVersion)
        return nullptr;
    if (!r.F32(desc.origin.x) || !r.F32(desc.origin.y) || !r.F32(desc.origin.z) || !r.F32(desc.tileWidth) || !r.F32(desc.tileHeight) || !r.U32(maxTiles) || !r.U32(maxPolys) || !r.U32(tileCount))
        return nullptr;
    desc.maxTiles = maxTiles;
    desc.maxPolysPerTile = maxPolys;
    if (tileCount > maxTiles)
        return nullptr;
    NvNavMesh* mesh = nv_navmesh_create(&desc);
    if (!mesh)
        return nullptr;
    std::unique_ptr<NvNavMesh> owner(mesh);
    for (uint32_t i = 0; i < tileCount; i++)
    {
        uint32_t tileSize = 0;
        if (!r.U32(tileSize) || !r.Left(tileSize))
            return nullptr;
        if (int32_t added = AddTileData(mesh->mesh, data + r.at, tileSize); added < 0)
        {
            SetStatus(status, added == NV_ERR_MEMORY ? NV_ERR_MEMORY : NV_ERR_DATA);
            return nullptr;
        }
        r.at += tileSize;
    }
    if (r.at != r.size)
        return nullptr;
    SetStatus(status, NV_OK);
    return owner.release();
}

} // extern "C"

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Queries

namespace
{

// findRandomPoint takes a bare function that returns a number in [0, 1): it reads the generator of the query that is calling.
thread_local uint32_t* t_rng = nullptr;

float NextRandom()
{
    uint32_t& s = *t_rng;
    s ^= s << 13;
    s ^= s >> 17;
    s ^= s << 5;
    return static_cast<float>(s >> 8) * (1.0f / 16777216.0f);
}

struct ScopedRng
{
    explicit ScopedRng(uint32_t& state) { t_rng = &state; }
    ~ScopedRng() { t_rng = nullptr; }
};

bool ExtentsValid(const NvVec3& e) { return Finite(e) && e.x >= 0 && e.y >= 0 && e.z >= 0; }

// Moves a point onto the navmesh: the nearest polygon the filter allows within the box, and the nearest point on it.
int32_t Snap(const dtNavMeshQuery* q, const dtQueryFilter& filter, const NvVec3& position, const NvVec3& halfExtents, dtPolyRef& ref, float* point)
{
    ref = 0;
    if (!Coordinates(&position.x, 3))
        return NV_ERR_NO_POLY;
    const float extents[3] = {std::min(halfExtents.x, kMaxCoordinate), std::min(halfExtents.y, kMaxCoordinate), std::min(halfExtents.z, kMaxCoordinate)};
    dtStatus status = q->findNearestPoly(P(position), extents, &filter, &ref, point);
    if (dtStatusFailed(status) || ref == 0)
        return NV_ERR_NO_POLY;
    return NV_OK;
}

} // namespace

extern "C"
{

NvFilter nv_filter_default(void)
{
    NvFilter f;
    f.includeFlags = 0xFFFFu;
    f.excludeFlags = 0;
    for (int i = 0; i < NV_AREA_COUNT; i++)
        f.areaCost[i] = 1.0f;
    return f;
}

NvQuery* nv_query_create(const NvNavMesh* mesh, uint32_t maxNodes, uint32_t maxPathPolygons)
{
    if (!mesh || maxNodes < 1 || maxNodes > 65535 || maxPathPolygons < 16 || maxPathPolygons > 4096)
        return nullptr;
    std::unique_ptr<NvQuery> query(new (std::nothrow) NvQuery);
    if (!query)
        return nullptr;
    query->query = dtAllocNavMeshQuery();
    if (!query->query || dtStatusFailed(query->query->init(mesh->mesh, static_cast<int>(maxNodes))))
        return nullptr;
    query->polys.resize(maxPathPolygons);
    return query.release();
}

void nv_query_destroy(NvQuery* query) { delete query; }

int32_t nv_query_nearest_point(NvQuery* query, const NvFilter* filter, NvVec3 position, NvVec3 halfExtents, NvVec3* outPoint, uint64_t* ref)
{
    if (!query || !FilterValid(filter) || !outPoint || !Finite(position) || !ExtentsValid(halfExtents))
        return NV_ERR_ARGUMENT;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef poly;
    float point[3];
    if (int32_t status = Snap(query->query, f, position, halfExtents, poly, point); status < 0)
        return status;
    *outPoint = V(point);
    if (ref)
        *ref = poly;
    return NV_OK;
}

int32_t nv_query_find_path(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents, NvVec3* outPoints, uint32_t capacity, uint32_t* outCount)
{
    if (outCount)
        *outCount = 0;
    if (!query || !FilterValid(filter) || !outPoints || !outCount || capacity < 2 || capacity > static_cast<uint32_t>(INT_MAX) || !Finite(start) || !Finite(end) || !ExtentsValid(halfExtents))
        return NV_ERR_ARGUMENT;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef startRef, endRef;
    float startPoint[3], endPoint[3];
    if (int32_t status = Snap(query->query, f, start, halfExtents, startRef, startPoint); status < 0)
        return status;
    if (int32_t status = Snap(query->query, f, end, halfExtents, endRef, endPoint); status < 0)
        return status;

    int polyCount = 0;
    dtStatus status = query->query->findPath(startRef, endRef, startPoint, endPoint, &f, query->polys.data(), &polyCount, static_cast<int>(query->polys.size()));
    if (dtStatusFailed(status) || polyCount <= 0)
        return NV_ERR_NO_POLY;
    bool partial = (status & (DT_PARTIAL_RESULT | DT_BUFFER_TOO_SMALL)) != 0 || query->polys[polyCount - 1] != endRef;
    if (query->polys[polyCount - 1] != endRef)
    {
        // The path stops at the nearest polygon it reached: it leads to the point of it that is nearest to the goal.
        bool over = false;
        if (dtStatusFailed(query->query->closestPointOnPoly(query->polys[polyCount - 1], endPoint, endPoint, &over)))
            return NV_ERR_NO_POLY;
    }

    int straightCount = 0;
    status = query->query->findStraightPath(startPoint, endPoint, query->polys.data(), polyCount, &outPoints[0].x, nullptr, nullptr, &straightCount, static_cast<int>(capacity));
    if (dtStatusFailed(status) || straightCount <= 0)
        return NV_ERR_NO_POLY;
    if (status & DT_BUFFER_TOO_SMALL)
        partial = true;
    *outCount = static_cast<uint32_t>(straightCount);
    return partial ? NV_PARTIAL : NV_OK;
}

bool nv_query_is_reachable(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents)
{
    if (!query || !FilterValid(filter) || !Finite(start) || !Finite(end) || !ExtentsValid(halfExtents))
        return false;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef startRef, endRef;
    float startPoint[3], endPoint[3];
    if (Snap(query->query, f, start, halfExtents, startRef, startPoint) < 0 || Snap(query->query, f, end, halfExtents, endRef, endPoint) < 0)
        return false;
    int polyCount = 0;
    dtStatus status = query->query->findPath(startRef, endRef, startPoint, endPoint, &f, query->polys.data(), &polyCount, static_cast<int>(query->polys.size()));
    return dtStatusSucceed(status) && polyCount > 0 && query->polys[polyCount - 1] == endRef && !(status & DT_BUFFER_TOO_SMALL);
}

int32_t nv_query_raycast(NvQuery* query, const NvFilter* filter, NvVec3 start, NvVec3 end, NvVec3 halfExtents, NvRaycastHit* out)
{
    if (!query || !FilterValid(filter) || !out || !Finite(start) || !Finite(end) || !ExtentsValid(halfExtents))
        return NV_ERR_ARGUMENT;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef startRef;
    float startPoint[3];
    if (int32_t status = Snap(query->query, f, start, halfExtents, startRef, startPoint); status < 0)
        return status;
    dtRaycastHit hit;
    std::memset(&hit, 0, sizeof(hit));
    if (dtStatusFailed(query->query->raycast(startRef, startPoint, P(end), &f, 0, &hit)))
        return NV_ERR_NO_POLY;
    *out = NvRaycastHit{};
    if (hit.t <= 1.0f)
    {
        out->hit = true;
        out->t = hit.t;
        out->normal = V(hit.hitNormal);
        out->point = NvVec3{startPoint[0] + (end.x - startPoint[0]) * hit.t, startPoint[1] + (end.y - startPoint[1]) * hit.t, startPoint[2] + (end.z - startPoint[2]) * hit.t};
    }
    else
    {
        out->t = 1.0f;
    }
    return NV_OK;
}

void nv_query_seed(NvQuery* query, uint32_t seed)
{
    if (query)
        query->rng = seed ? seed : 0x9E3779B9u; // xorshift never leaves zero
}

int32_t nv_query_random_point(NvQuery* query, const NvFilter* filter, NvVec3* outPoint)
{
    if (!query || !FilterValid(filter) || !outPoint)
        return NV_ERR_ARGUMENT;
    dtQueryFilter f = MakeFilter(*filter);
    ScopedRng scope(query->rng);
    dtPolyRef ref;
    float point[3];
    if (dtStatusFailed(query->query->findRandomPoint(&f, NextRandom, &ref, point)) || !ref)
        return NV_ERR_NO_POLY;
    *outPoint = V(point);
    return NV_OK;
}

int32_t nv_query_random_point_around(NvQuery* query, const NvFilter* filter, NvVec3 center, float radius, NvVec3 halfExtents, NvVec3* outPoint)
{
    if (!query || !FilterValid(filter) || !outPoint || !Finite(center) || !(radius >= 0.0f && Finite(radius)) || !ExtentsValid(halfExtents))
        return NV_ERR_ARGUMENT;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef startRef;
    float startPoint[3];
    if (int32_t status = Snap(query->query, f, center, halfExtents, startRef, startPoint); status < 0)
        return status;
    ScopedRng scope(query->rng);
    // Detour picks inside the polygons that the circle touches, and such a polygon can reach past it: draw again until the point is within the radius (the centre itself after many tries).
    for (int attempt = 0; attempt < 32; attempt++)
    {
        dtPolyRef ref;
        float point[3];
        if (dtStatusFailed(query->query->findRandomPointAroundCircle(startRef, startPoint, radius, &f, NextRandom, &ref, point)) || !ref)
            return NV_ERR_NO_POLY;
        if (dtVdistSqr(point, startPoint) <= radius * radius)
        {
            *outPoint = V(point);
            return NV_OK;
        }
    }
    *outPoint = V(startPoint);
    return NV_OK;
}

int32_t nv_query_area_at(NvQuery* query, const NvFilter* filter, NvVec3 position, NvVec3 halfExtents)
{
    if (!query || !FilterValid(filter) || !Finite(position) || !ExtentsValid(halfExtents))
        return -1;
    dtQueryFilter f = MakeFilter(*filter);
    dtPolyRef ref;
    float point[3];
    if (Snap(query->query, f, position, halfExtents, ref, point) < 0)
        return -1;
    unsigned char area = 0;
    if (dtStatusFailed(query->query->getAttachedNavMesh()->getPolyArea(ref, &area)))
        return -1;
    return area;
}

} // extern "C"

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// Crowds

namespace
{

bool AgentParamsValid(const NvAgentParams& p)
{
    return Finite(p.radius) && p.radius >= 0 && Finite(p.height) && p.height > 0 && Finite(p.maxAcceleration) && p.maxAcceleration >= 0 && Finite(p.maxSpeed) && p.maxSpeed >= 0 &&
           Finite(p.collisionQueryRange) && p.collisionQueryRange > 0 && Finite(p.pathOptimizationRange) && p.pathOptimizationRange > 0 && Finite(p.separationWeight) &&
           p.separationWeight >= 0 && p.updateFlags <= 31 && p.obstacleAvoidanceType >= 0 && p.obstacleAvoidanceType < DT_CROWD_MAX_OBSTAVOIDANCE_PARAMS && p.filterType >= 0 &&
           p.filterType < DT_CROWD_MAX_QUERY_FILTER_TYPE;
}

dtCrowdAgentParams ToDt(const NvAgentParams& p)
{
    dtCrowdAgentParams out;
    std::memset(&out, 0, sizeof(out));
    out.radius = p.radius;
    out.height = p.height;
    out.maxAcceleration = p.maxAcceleration;
    out.maxSpeed = p.maxSpeed;
    out.collisionQueryRange = p.collisionQueryRange;
    out.pathOptimizationRange = p.pathOptimizationRange;
    out.separationWeight = p.separationWeight;
    out.updateFlags = static_cast<unsigned char>(p.updateFlags);
    out.obstacleAvoidanceType = static_cast<unsigned char>(p.obstacleAvoidanceType);
    out.queryFilterType = static_cast<unsigned char>(p.filterType);
    return out;
}

bool AvoidanceValid(const NvAvoidanceParams& p)
{
    return Finite(p.velBias) && Finite(p.weightDesVel) && Finite(p.weightCurVel) && Finite(p.weightSide) && Finite(p.weightToi) && Finite(p.horizTime) && p.horizTime > 0 &&
           p.gridSize >= 1 && p.gridSize <= 255 && p.adaptiveDivs >= 1 && p.adaptiveDivs <= DT_MAX_PATTERN_DIVS && p.adaptiveRings >= 1 && p.adaptiveRings <= DT_MAX_PATTERN_RINGS &&
           p.adaptiveDepth >= 1 && p.adaptiveDepth <= 4;
}

dtObstacleAvoidanceParams ToDt(const NvAvoidanceParams& p)
{
    dtObstacleAvoidanceParams out;
    std::memset(&out, 0, sizeof(out));
    out.velBias = p.velBias;
    out.weightDesVel = p.weightDesVel;
    out.weightCurVel = p.weightCurVel;
    out.weightSide = p.weightSide;
    out.weightToi = p.weightToi;
    out.horizTime = p.horizTime;
    out.gridSize = static_cast<unsigned char>(p.gridSize);
    // Detour's sampling pattern leaves one sample unwritten (and so reads whatever the stack holds) when the number of divisions is even: an even number is made odd.
    int divs = p.adaptiveDivs;
    if ((divs & 1) == 0)
        divs = divs < DT_MAX_PATTERN_DIVS ? divs + 1 : divs - 1;
    out.adaptiveDivs = static_cast<unsigned char>(divs);
    out.adaptiveRings = static_cast<unsigned char>(p.adaptiveRings);
    out.adaptiveDepth = static_cast<unsigned char>(p.adaptiveDepth);
    return out;
}

const dtCrowdAgent* ActiveAgent(const NvCrowd* crowd, int32_t index)
{
    if (!crowd || index < 0 || index >= static_cast<int32_t>(crowd->capacity))
        return nullptr;
    const dtCrowdAgent* agent = crowd->crowd->getAgent(index);
    return agent && agent->active ? agent : nullptr;
}

} // namespace

extern "C"
{

NvAgentParams nv_agent_params_default(void)
{
    NvAgentParams p;
    p.radius = 0.4f;
    p.height = 1.8f;
    p.maxAcceleration = 8.0f;
    p.maxSpeed = 3.5f;
    p.collisionQueryRange = p.radius * 12.0f;
    p.pathOptimizationRange = p.radius * 30.0f;
    p.separationWeight = 2.0f;
    p.updateFlags = NV_AGENT_ANTICIPATE_TURNS | NV_AGENT_OBSTACLE_AVOIDANCE | NV_AGENT_SEPARATION | NV_AGENT_OPTIMIZE_VIS | NV_AGENT_OPTIMIZE_TOPO;
    p.obstacleAvoidanceType = 3;
    p.filterType = 0;
    return p;
}

NvAvoidanceParams nv_avoidance_preset(int32_t quality)
{
    quality = std::max(0, std::min(3, quality));
    NvAvoidanceParams p;
    p.velBias = 0.4f;
    p.weightDesVel = 2.0f;
    p.weightCurVel = 0.75f;
    p.weightSide = 0.75f;
    p.weightToi = 2.5f;
    p.horizTime = 2.5f;
    p.gridSize = 33;
    // More divisions and rings sample more velocities around the desired one, and more depth refines the best of them again.
    static const int divs[4] = {5, 5, 7, 9};
    static const int rings[4] = {2, 2, 2, 3};
    static const int depth[4] = {1, 2, 3, 4};
    p.adaptiveDivs = divs[quality];
    p.adaptiveRings = rings[quality];
    p.adaptiveDepth = depth[quality];
    return p;
}

NvCrowd* nv_crowd_create(NvNavMesh* mesh, uint32_t maxAgents, float maxAgentRadius)
{
    if (!mesh || maxAgents < 1 || maxAgents > 1024 || !(maxAgentRadius > 0.0f && Finite(maxAgentRadius)))
        return nullptr;
    std::unique_ptr<NvCrowd> crowd(new (std::nothrow) NvCrowd);
    if (!crowd)
        return nullptr;
    crowd->crowd = dtAllocCrowd();
    if (!crowd->crowd || !crowd->crowd->init(static_cast<int>(maxAgents), maxAgentRadius, mesh->mesh))
        return nullptr;
    crowd->capacity = maxAgents;
    for (int i = 0; i < 4; i++)
    {
        dtObstacleAvoidanceParams p = ToDt(nv_avoidance_preset(i));
        crowd->crowd->setObstacleAvoidanceParams(i, &p);
    }
    return crowd.release();
}

void nv_crowd_destroy(NvCrowd* crowd) { delete crowd; }

int32_t nv_crowd_set_avoidance(NvCrowd* crowd, int32_t slot, const NvAvoidanceParams* params)
{
    if (!crowd || !params || slot < 0 || slot >= DT_CROWD_MAX_OBSTAVOIDANCE_PARAMS || !AvoidanceValid(*params))
        return NV_ERR_ARGUMENT;
    dtObstacleAvoidanceParams p = ToDt(*params);
    crowd->crowd->setObstacleAvoidanceParams(slot, &p);
    return NV_OK;
}

int32_t nv_crowd_set_filter(NvCrowd* crowd, int32_t type, const NvFilter* filter)
{
    if (!crowd || !FilterValid(filter) || type < 0 || type >= DT_CROWD_MAX_QUERY_FILTER_TYPE)
        return NV_ERR_ARGUMENT;
    *crowd->crowd->getEditableFilter(type) = MakeFilter(*filter);
    return NV_OK;
}

int32_t nv_crowd_add_agent(NvCrowd* crowd, NvVec3 position, const NvAgentParams* params)
{
    if (!crowd || !params || !Coordinates(&position.x, 3) || !AgentParamsValid(*params))
        return NV_ERR_ARGUMENT;
    dtCrowdAgentParams p = ToDt(*params);
    int index = crowd->crowd->addAgent(P(position), &p);
    if (index < 0)
        return NV_ERR_FULL;
    if (crowd->crowd->getAgent(index)->state == DT_CROWDAGENT_STATE_INVALID)
    {
        // No walkable ground near the position: the agent is not on the navmesh and would never move.
        crowd->crowd->removeAgent(index);
        return NV_ERR_NO_POLY;
    }
    return index;
}

int32_t nv_crowd_update_agent(NvCrowd* crowd, int32_t agent, const NvAgentParams* params)
{
    if (!crowd || !params || !AgentParamsValid(*params))
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent))
        return NV_ERR_NOT_FOUND;
    dtCrowdAgentParams p = ToDt(*params);
    crowd->crowd->updateAgentParameters(agent, &p);
    return NV_OK;
}

int32_t nv_crowd_remove_agent(NvCrowd* crowd, int32_t agent)
{
    if (!crowd)
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent))
        return NV_ERR_NOT_FOUND;
    crowd->crowd->removeAgent(agent);
    return NV_OK;
}

int32_t nv_crowd_set_target(NvCrowd* crowd, int32_t agent, NvVec3 target, NvVec3 halfExtents)
{
    if (!crowd || !Finite(target) || !ExtentsValid(halfExtents))
        return NV_ERR_ARGUMENT;
    const dtCrowdAgent* a = ActiveAgent(crowd, agent);
    if (!a)
        return NV_ERR_NOT_FOUND;
    dtPolyRef ref = 0;
    float point[3];
    if (int32_t status = Snap(crowd->crowd->getNavMeshQuery(), *crowd->crowd->getFilter(a->params.queryFilterType), target, halfExtents, ref, point); status < 0)
        return status;
    return crowd->crowd->requestMoveTarget(agent, ref, point) ? NV_OK : NV_ERR_ARGUMENT;
}

int32_t nv_crowd_set_velocity(NvCrowd* crowd, int32_t agent, NvVec3 velocity)
{
    if (!crowd || !Finite(velocity))
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent))
        return NV_ERR_NOT_FOUND;
    return crowd->crowd->requestMoveVelocity(agent, P(velocity)) ? NV_OK : NV_ERR_ARGUMENT;
}

int32_t nv_crowd_reset_target(NvCrowd* crowd, int32_t agent)
{
    if (!crowd)
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent))
        return NV_ERR_NOT_FOUND;
    return crowd->crowd->resetMoveTarget(agent) ? NV_OK : NV_ERR_ARGUMENT;
}

int32_t nv_crowd_move_agent(NvCrowd* crowd, int32_t agent, NvVec3 offset, NvVec3* outPosition)
{
    if (!crowd || !outPosition || !Finite(offset))
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent))
        return NV_ERR_NOT_FOUND;
    dtCrowdAgent* a = crowd->crowd->getEditableAgent(agent);
    if (a->state != DT_CROWDAGENT_STATE_WALKING || !a->corridor.getFirstPoly())
        return NV_ERR_ARGUMENT;
    const float to[3] = {a->npos[0] + offset.x, a->npos[1] + offset.y, a->npos[2] + offset.z};
    // As dtCrowd::update does after it has moved an agent; the query is the crowd's own, which it only gives out as const.
    if (!a->corridor.movePosition(to, const_cast<dtNavMeshQuery*>(crowd->crowd->getNavMeshQuery()), crowd->crowd->getFilter(a->params.queryFilterType)))
        return NV_ERR_ARGUMENT;
    dtVcopy(a->npos, a->corridor.getPos());
    *outPosition = V(a->npos);
    return NV_OK;
}

void nv_crowd_update(NvCrowd* crowd, float deltaTime)
{
    if (crowd && deltaTime > 0.0f && Finite(deltaTime))
        crowd->crowd->update(deltaTime, nullptr);
}

int32_t nv_crowd_get_agent(const NvCrowd* crowd, int32_t agent, NvAgentState* out)
{
    if (!crowd || !out)
        return NV_ERR_ARGUMENT;
    *out = NvAgentState{};
    const dtCrowdAgent* a = ActiveAgent(crowd, agent);
    if (!a)
        return NV_ERR_NOT_FOUND;
    out->active = true;
    out->state = a->state;
    out->targetState = a->targetState;
    out->partial = a->partial;
    out->position = V(a->npos);
    out->velocity = V(a->vel);
    out->desiredVelocity = V(a->dvel);
    out->neighbourCount = static_cast<uint32_t>(a->nneis);
    out->distanceToTarget = -1.0f;
    if (a->targetState == DT_CROWDAGENT_TARGET_VALID || a->targetState == DT_CROWDAGENT_TARGET_REQUESTING || a->targetState == DT_CROWDAGENT_TARGET_WAITING_FOR_QUEUE ||
        a->targetState == DT_CROWDAGENT_TARGET_WAITING_FOR_PATH)
    {
        out->target = V(a->targetPos);
        out->distanceToTarget = dtVdist2D(a->npos, a->targetPos);
    }
    return NV_OK;
}

uint32_t nv_crowd_get_corners(const NvCrowd* crowd, int32_t agent, NvVec3* out, uint32_t capacity)
{
    const dtCrowdAgent* a = ActiveAgent(crowd, agent);
    if (!a)
        return 0;
    const uint32_t count = static_cast<uint32_t>(a->ncorners);
    for (uint32_t i = 0; out && i < count && i < capacity; i++)
        out[i] = V(&a->cornerVerts[i * 3]);
    return count;
}

int32_t nv_crowd_get_link(const NvCrowd* crowd, int32_t agent, NvAgentLink* out)
{
    if (!crowd || !out)
        return NV_ERR_ARGUMENT;
    *out = NvAgentLink{};
    const dtCrowdAgent* a = ActiveAgent(crowd, agent);
    if (!a || a->state != DT_CROWDAGENT_STATE_OFFMESH)
        return NV_ERR_NOT_FOUND;
    // The crowd stops an agent at the last corner of its path, which is the first that has the flag of a connection (what is behind it is left over from earlier); the path begins after the connection then.
    for (int i = 0; i < DT_CROWDAGENT_MAX_CORNERS; i++)
    {
        if (!(a->cornerFlags[i] & DT_STRAIGHTPATH_OFFMESH_CONNECTION))
            continue;
        const dtOffMeshConnection* connection = crowd->crowd->getNavMeshQuery()->getAttachedNavMesh()->getOffMeshConnectionByRef(a->cornerPolys[i]);
        if (!connection)
            return NV_ERR_NOT_FOUND; // the tile was replaced since
        out->id = connection->userId;
        out->start = V(&a->cornerVerts[i * 3]);
        out->end = V(a->corridor.getPos());
        return NV_OK;
    }
    return NV_ERR_NOT_FOUND;
}

int32_t nv_crowd_place_on_link(NvCrowd* crowd, int32_t agent, NvVec3 position)
{
    if (!crowd || !Coordinates(&position.x, 3))
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent) || crowd->crowd->getAgent(agent)->state != DT_CROWDAGENT_STATE_OFFMESH)
        return NV_ERR_NOT_FOUND;
    dtVcopy(crowd->crowd->getEditableAgent(agent)->npos, P(position));
    return NV_OK;
}

int32_t nv_crowd_leave_link(NvCrowd* crowd, int32_t agent)
{
    if (!crowd)
        return NV_ERR_ARGUMENT;
    if (!ActiveAgent(crowd, agent) || crowd->crowd->getAgent(agent)->state != DT_CROWDAGENT_STATE_OFFMESH)
        return NV_ERR_NOT_FOUND;
    dtCrowdAgent* a = crowd->crowd->getEditableAgent(agent);
    dtVcopy(a->npos, a->corridor.getPos());
    dtVset(a->vel, 0, 0, 0);
    a->state = DT_CROWDAGENT_STATE_WALKING;
    return NV_OK;
}

uint32_t nv_crowd_capacity(const NvCrowd* crowd) { return crowd ? crowd->capacity : 0; }

} // extern "C"

// ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------
// The tile cache

namespace
{

int32_t ObstacleStatus(dtStatus status)
{
    if (dtStatusSucceed(status))
        return NV_OK;
    if (status & (DT_BUFFER_TOO_SMALL | DT_OUT_OF_MEMORY))
        return NV_ERR_FULL;
    return NV_ERR_NOT_FOUND;
}

// The grids of a layer: area numbers that exist, and connections that stay inside the grid and that both cells have (Detour walks round a region along them, and trusts them).
bool LayerContentValid(const uint8_t* grids, int width, int height)
{
    const int cells = width * height;
    const uint8_t* areas = grids + cells;
    const uint8_t* cons = areas + cells;
    for (int z = 0; z < height; z++)
    {
        for (int x = 0; x < width; x++)
        {
            const int i = x + z * width;
            if (areas[i] >= NV_AREA_COUNT)
                return false;
            // Directions: 0 is -x, 1 is +z, 2 is +x, 3 is -z.
            if ((x == 0 && (cons[i] & 1)) || (z == 0 && (cons[i] & 8)))
                return false;
            const bool right = x + 1 < width && (cons[i + 1] & 1), down = z + 1 < height && (cons[i + width] & 8);
            if (((cons[i] & 4) != 0) != right || ((cons[i] & 2) != 0) != down)
                return false;
        }
    }
    return true;
}

void RemoveNavMeshTilesAt(dtNavMesh* mesh, int tx, int ty, int& removed)
{
    const dtMeshTile* tiles[32];
    const int count = mesh->getTilesAt(tx, ty, tiles, 32);
    for (int i = 0; i < count; i++)
    {
        mesh->removeTile(mesh->getTileRef(tiles[i]), nullptr, nullptr);
        removed++;
    }
}

} // namespace

extern "C"
{

NvTileCache* nv_tilecache_create(const NvBakeConfig* config, uint32_t maxLayers, uint32_t maxObstacles)
{
    if (!config || maxLayers < 1 || maxLayers > 65536 || maxObstacles < 1 || maxObstacles > 65535 || config->tileSize > 255 || ValidateConfig(*config) < 0)
        return nullptr;
    std::unique_ptr<NvTileCache> cache(new (std::nothrow) NvTileCache);
    if (!cache)
        return nullptr;
    for (int i = 0; i < NV_AREA_COUNT; i++)
        cache->process.flags[i] = config->areaFlags[i];
    cache->cache = new (std::nothrow) dtTileCache;
    if (!cache->cache)
        return nullptr;
    dtTileCacheParams params;
    std::memset(&params, 0, sizeof(params));
    dtVcopy(params.orig, P(config->boundsMin));
    params.cs = config->cellSize;
    params.ch = config->cellHeight;
    params.width = config->tileSize;
    params.height = config->tileSize;
    params.walkableHeight = config->agentHeight;
    params.walkableRadius = config->agentRadius;
    params.walkableClimb = config->agentMaxClimb;
    params.maxSimplificationError = config->edgeMaxError;
    params.maxTiles = static_cast<int>(maxLayers);
    params.maxObstacles = static_cast<int>(maxObstacles);
    if (dtStatusFailed(cache->cache->init(&params, &cache->alloc, &g_identity, &cache->process)))
        return nullptr;
    return cache.release();
}

void nv_tilecache_destroy(NvTileCache* cache) { delete cache; }

int32_t nv_tilecache_add_layer(NvTileCache* cache, const uint8_t* data, uint32_t size)
{
    if (!cache || !data)
        return NV_ERR_ARGUMENT;
    const size_t headerSize = static_cast<size_t>(dtAlign4(sizeof(dtTileCacheLayerHeader)));
    if (size < headerSize)
        return NV_ERR_DATA;
    dtTileCacheLayerHeader header;
    std::memcpy(&header, data, sizeof(header));
    if (header.magic != DT_TILECACHE_MAGIC || header.version != DT_TILECACHE_VERSION || header.width == 0 || header.height == 0)
        return NV_ERR_DATA;
    // Stored uncompressed: the header, then the height, area and connection grids.
    if (size != headerSize + static_cast<size_t>(header.width) * header.height * 3)
        return NV_ERR_DATA;
    if (header.tlayer < 0 || header.tlayer > 31)
        return NV_ERR_DATA;

    dtTileCache* tc = cache->cache;
    if (header.width != tc->getParams()->width || header.height != tc->getParams()->height || !Coordinates(header.bmin, 3) || !Coordinates(header.bmax, 3) ||
        !LayerContentValid(data + headerSize, header.width, header.height))
        return NV_ERR_DATA;
    if (dtCompressedTile* old = tc->getTileAt(header.tx, header.ty, header.tlayer))
        tc->removeTile(tc->getTileRef(old), nullptr, nullptr);

    unsigned char* copy = static_cast<unsigned char*>(dtAlloc(size, DT_ALLOC_PERM));
    if (!copy)
        return NV_ERR_MEMORY;
    std::memcpy(copy, data, size);
    dtStatus status = tc->addTile(copy, static_cast<int>(size), DT_COMPRESSEDTILE_FREE_DATA, nullptr);
    if (dtStatusFailed(status))
    {
        dtFree(copy);
        return (status & DT_OUT_OF_MEMORY) ? NV_ERR_FULL : NV_ERR_DATA;
    }
    return NV_OK;
}

int32_t nv_tilecache_build_tile(NvTileCache* cache, NvNavMesh* mesh, int32_t tx, int32_t ty)
{
    if (!cache || !mesh)
        return NV_ERR_ARGUMENT;
    dtCompressedTileRef refs[32];
    if (cache->cache->getTilesAt(tx, ty, refs, 32) == 0)
        return NV_ERR_NOT_FOUND;
    int removed = 0;
    RemoveNavMeshTilesAt(mesh->mesh, tx, ty, removed);
    cache->process.links = &mesh->links;
    return dtStatusSucceed(cache->cache->buildNavMeshTilesAt(tx, ty, mesh->mesh)) ? NV_OK : NV_ERR_BUILD;
}

int32_t nv_tilecache_remove_tile(NvTileCache* cache, NvNavMesh* mesh, int32_t tx, int32_t ty)
{
    if (!cache || !mesh)
        return NV_ERR_ARGUMENT;
    int removed = 0;
    RemoveNavMeshTilesAt(mesh->mesh, tx, ty, removed);
    dtCompressedTileRef refs[32];
    const int count = cache->cache->getTilesAt(tx, ty, refs, 32);
    for (int i = 0; i < count; i++)
    {
        cache->cache->removeTile(refs[i], nullptr, nullptr);
        removed++;
    }
    return removed ? NV_OK : NV_ERR_NOT_FOUND;
}

uint32_t nv_tilecache_layer_count(const NvTileCache* cache)
{
    uint32_t count = 0;
    if (cache)
        for (int i = 0; i < cache->cache->getTileCount(); i++)
            if (const dtCompressedTile* tile = cache->cache->getTile(i); tile->header && tile->data)
                count++;
    return count;
}

int32_t nv_tilecache_add_cylinder(NvTileCache* cache, NvVec3 position, float radius, float height, uint32_t* outId)
{
    if (!cache || !outId || !Coordinates(&position.x, 3) || !(radius > 0.0f && radius <= kMaxCoordinate) || !(height > 0.0f && height <= kMaxCoordinate))
        return NV_ERR_ARGUMENT;
    dtObstacleRef ref = 0;
    int32_t status = ObstacleStatus(cache->cache->addObstacle(P(position), radius, height, &ref));
    if (status == NV_OK)
        *outId = ref;
    return status;
}

int32_t nv_tilecache_add_box(NvTileCache* cache, NvVec3 center, NvVec3 halfExtents, float yaw, uint32_t* outId)
{
    if (!cache || !outId || !Coordinates(&center.x, 3) || !Coordinates(&halfExtents.x, 3) || halfExtents.x <= 0 || halfExtents.y <= 0 || halfExtents.z <= 0 || !Finite(yaw))
        return NV_ERR_ARGUMENT;
    dtObstacleRef ref = 0;
    int32_t status = ObstacleStatus(cache->cache->addBoxObstacle(P(center), P(halfExtents), yaw, &ref));
    if (status == NV_OK)
        *outId = ref;
    return status;
}

int32_t nv_tilecache_remove_obstacle(NvTileCache* cache, uint32_t id)
{
    if (!cache)
        return NV_ERR_ARGUMENT;
    if (!cache->cache->getObstacleByRef(id))
        return NV_ERR_NOT_FOUND;
    return ObstacleStatus(cache->cache->removeObstacle(id));
}

int32_t nv_tilecache_update(NvTileCache* cache, NvNavMesh* mesh, uint32_t maxTiles, bool* upToDate)
{
    if (!cache || !mesh)
        return NV_ERR_ARGUMENT;
    bool done = false;
    uint32_t rebuilt = 0;
    cache->process.links = &mesh->links;
    do
    {
        // Each call takes the waiting requests, then rebuilds one tile.
        if (dtStatusFailed(cache->cache->update(0.0f, mesh->mesh, &done)))
            return NV_ERR_BUILD;
        rebuilt++;
    } while (!done && (maxTiles == 0 || rebuilt < maxTiles));
    if (upToDate)
        *upToDate = done;
    return NV_OK;
}

} // extern "C"
