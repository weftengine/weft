using System.Collections.Generic;
using Weft.Native.Recast;
using RecastApi = Weft.Native.Recast.Recast;

namespace Weft.Navigation;

/// <summary>What a path query may use and what it costs: the defaults are every area at the cost of its <see cref="NavArea"/> components (1 where there is none).</summary>
public sealed class NavQueryOptions
{
    /// <summary>The cost of walking through an area, as a multiple of the same distance on plain ground, by area number (1 to 63): it replaces the cost the volume's <see cref="NavArea"/> components give that area.</summary>
    public IReadOnlyDictionary<int, float>? AreaCosts { get; init; }

    /// <summary>The areas (1 to 15) the path may not go through: a query can leave out the first fifteen areas, for the rest only <see cref="AreaCosts"/> counts.</summary>
    public IReadOnlyCollection<int>? ExcludeAreas { get; init; }

    internal unsafe NvFilter FilterFor(float[] volumeCosts)
    {
        NvFilter filter = RecastApi.FilterDefault();
        for (int area = 1; area < RecastApi.AreaCount; area++)
        {
            float cost = AreaCosts is not null && AreaCosts.TryGetValue(area, out float given) ? given : volumeCosts[area];
            filter.AreaCost[area] = float.IsFinite(cost) && cost > 0 ? cost : 1f;
        }

        if (ExcludeAreas is not null)
        {
            foreach (int area in ExcludeAreas)
            {
                if (area is >= 1 and <= 15)
                {
                    filter.ExcludeFlags |= (ushort)(1 << area);
                }
            }
        }

        return filter;
    }
}
