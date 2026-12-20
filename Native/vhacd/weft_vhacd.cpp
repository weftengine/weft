// Our C API over V-HACD (weft_vhacd.h). V-HACD is one header; this is the one file that holds its implementation.
#define ENABLE_VHACD_IMPLEMENTATION 1
#include "VHACD.h"

#include "weft_vhacd.h"

#include <cmath>
#include <new>
#include <vector>

struct VhResult
{
    struct Hull
    {
        std::vector<float> points; // x y z of each point
        double volume = 0;
    };
    std::vector<Hull> hulls;
};

VhSettings vh_default_settings(void)
{
    VhSettings settings;
    settings.maxHulls = 16;
    settings.resolution = 100000;
    settings.maxVerticesPerHull = 64;
    settings.minVolumeErrorPercent = 1.0;
    settings.maxRecursionDepth = 10;
    settings.shrinkWrap = true;
    settings.fillMode = 0;
    settings.minEdgeLength = 2;
    return settings;
}

static bool settings_valid(const VhSettings& s)
{
    return s.maxHulls >= 1 && s.maxHulls <= 1024 && s.resolution >= 10000 && s.resolution <= 64000000 && s.maxVerticesPerHull >= 4 && s.maxVerticesPerHull <= 1024
        && s.minVolumeErrorPercent >= 0.0 && s.minVolumeErrorPercent <= 100.0 && s.maxRecursionDepth >= 1 && s.maxRecursionDepth <= 32 && s.fillMode <= 2
        && s.minEdgeLength >= 1 && s.minEdgeLength <= 32;
}

VhResult* vh_decompose(const float* vertices, uint32_t vertexCount, const uint32_t* indices, uint32_t triangleCount, const VhSettings* settings)
{
    VhSettings own = vh_default_settings();
    if (settings != nullptr)
    {
        own = *settings;
    }

    if (vertices == nullptr || indices == nullptr || vertexCount < 4 || triangleCount < 1 || triangleCount > 0x15555555u || !settings_valid(own))
    {
        return nullptr;
    }

    for (uint64_t i = 0; i < (uint64_t)vertexCount * 3; i++)
    {
        if (!std::isfinite(vertices[i]))
        {
            return nullptr;
        }
    }

    for (uint64_t i = 0; i < (uint64_t)triangleCount * 3; i++)
    {
        if (indices[i] >= vertexCount)
        {
            return nullptr;
        }
    }

    try
    {
        VHACD::IVHACD::Parameters parameters;
        parameters.m_maxConvexHulls = own.maxHulls;
        parameters.m_resolution = own.resolution;
        parameters.m_maxNumVerticesPerCH = own.maxVerticesPerHull;
        parameters.m_minimumVolumePercentErrorAllowed = own.minVolumeErrorPercent;
        parameters.m_maxRecursionDepth = own.maxRecursionDepth;
        parameters.m_shrinkWrap = own.shrinkWrap;
        parameters.m_fillMode = own.fillMode == 1 ? VHACD::FillMode::SURFACE_ONLY : own.fillMode == 2 ? VHACD::FillMode::RAYCAST_FILL : VHACD::FillMode::FLOOD_FILL;
        parameters.m_minEdgeLength = own.minEdgeLength;
        parameters.m_asyncACD = false; // one thread: the same hulls on every run and machine

        VHACD::IVHACD* vhacd = VHACD::CreateVHACD(); // the synchronous interface: Compute returns when it is done
        if (vhacd == nullptr)
        {
            return nullptr;
        }

        VhResult* result = nullptr;
        if (vhacd->Compute(vertices, vertexCount, indices, triangleCount, parameters))
        {
            uint32_t count = vhacd->GetNConvexHulls();
            result = new VhResult();
            for (uint32_t i = 0; i < count; i++)
            {
                VHACD::IVHACD::ConvexHull hull;
                if (!vhacd->GetConvexHull(i, hull) || hull.m_points.size() < 4)
                {
                    continue;
                }

                VhResult::Hull out;
                out.volume = hull.m_volume;
                out.points.reserve(hull.m_points.size() * 3);
                for (const VHACD::Vertex& point : hull.m_points)
                {
                    out.points.push_back((float)point.mX);
                    out.points.push_back((float)point.mY);
                    out.points.push_back((float)point.mZ);
                }

                result->hulls.push_back(std::move(out));
            }

            if (result->hulls.empty())
            {
                delete result;
                result = nullptr;
            }
        }

        vhacd->Release();
        return result;
    }
    catch (...)
    {
        return nullptr; // out of memory: nothing may throw across the C boundary
    }
}

VhResult* vh_convex_hull(const float* vertices, uint32_t vertexCount, uint32_t maxVertices)
{
    if (vertices == nullptr || vertexCount < 4 || maxVertices < 4 || maxVertices > 1024)
    {
        return nullptr;
    }

    try
    {
        std::vector<VHACD::Vertex> points;
        points.reserve(vertexCount);
        for (uint32_t i = 0; i < vertexCount; i++)
        {
            if (!std::isfinite(vertices[i * 3]) || !std::isfinite(vertices[i * 3 + 1]) || !std::isfinite(vertices[i * 3 + 2]))
            {
                return nullptr;
            }

            points.emplace_back(vertices[i * 3], vertices[i * 3 + 1], vertices[i * 3 + 2]);
        }

        VHACD::QuickHull quickHull;
        if (quickHull.ComputeConvexHull(points, maxVertices) == 0 || quickHull.GetVertices().size() < 4)
        {
            return nullptr;
        }

        VhResult::Hull out;
        const std::vector<VHACD::Vertex>& hull = quickHull.GetVertices();
        out.points.reserve(hull.size() * 3);
        for (const VHACD::Vertex& point : hull)
        {
            out.points.push_back((float)point.mX);
            out.points.push_back((float)point.mY);
            out.points.push_back((float)point.mZ);
        }

        // The volume: the tetrahedra the faces make with the first point (the hull is closed, so the sum does not depend on which point).
        const VHACD::Vertex& origin = hull[0];
        for (const VHACD::Triangle& face : quickHull.GetIndices())
        {
            const VHACD::Vertex& a = hull[face.mI0];
            const VHACD::Vertex& b = hull[face.mI1];
            const VHACD::Vertex& c = hull[face.mI2];
            double ax = a.mX - origin.mX, ay = a.mY - origin.mY, az = a.mZ - origin.mZ;
            double bx = b.mX - origin.mX, by = b.mY - origin.mY, bz = b.mZ - origin.mZ;
            double cx = c.mX - origin.mX, cy = c.mY - origin.mY, cz = c.mZ - origin.mZ;
            out.volume += (ax * (by * cz - bz * cy) - ay * (bx * cz - bz * cx) + az * (bx * cy - by * cx)) / 6.0;
        }

        out.volume = std::fabs(out.volume);
        if (!(out.volume > 0.0))
        {
            return nullptr; // flat
        }

        VhResult* result = new VhResult();
        result->hulls.push_back(std::move(out));
        return result;
    }
    catch (...)
    {
        return nullptr;
    }
}

uint32_t vh_result_hull_count(const VhResult* result)
{
    return result != nullptr ? (uint32_t)result->hulls.size() : 0;
}

uint32_t vh_hull_vertex_count(const VhResult* result, uint32_t hull)
{
    return result != nullptr && hull < result->hulls.size() ? (uint32_t)(result->hulls[hull].points.size() / 3) : 0;
}

const float* vh_hull_vertices(const VhResult* result, uint32_t hull)
{
    return result != nullptr && hull < result->hulls.size() ? result->hulls[hull].points.data() : nullptr;
}

double vh_hull_volume(const VhResult* result, uint32_t hull)
{
    return result != nullptr && hull < result->hulls.size() ? result->hulls[hull].volume : 0.0;
}

void vh_result_free(VhResult* result)
{
    delete result;
}
