using Weft.Reflection;

namespace Weft.Rendering;

#pragma warning disable CA1051 // components are plain data with public fields

/// <summary>
/// A terrain (<c>.wter</c>, see <c>Docs/manual/terrain/terrain.md</c>): a square of ground made from a heightmap, drawn and collided with. The entity's position is the terrain's -x/-z corner, so the ground spreads from
/// there along +x and +z for the asset's <c>size</c> metres, and its heights are relative to the entity's height. The entity's <b>rotation and scale are ignored</b>: a terrain is axis-aligned and its size and height range
/// are the asset's. Several entities may name one asset and several terrains may stand in one scene (tiles of a bigger world). Every field is made so that 0 is the usual value, which is what a scene file that leaves it out gets.
/// </summary>
[Component]
public struct Terrain
{
    /// <summary>The terrain: an id from <see cref="TerrainLibrary"/> (a scene stores the <c>.wter</c> file's path). 0 is no terrain: nothing is drawn or collided with.</summary>
    [Property(Asset = "terrain", Category = "Terrain")]
    public uint Asset;

    /// <summary>The collision layer of the ground, 0 to 13 (the layers of <c>Collider.Layer</c>); 0 is the default layer. It collides with every layer.</summary>
    [Property(Min = 0, Max = 13, Category = "Collision")]
    public byte CollisionLayer;

    /// <summary>The <c>.wphy</c> surface of the ground: friction, restitution and the surface name that physics queries give back. 0 is none (friction 0.5, no bounce).</summary>
    [Property(Category = "Collision", Asset = "physicsmaterial")]
    public uint PhysicsMaterial;

    /// <summary>True stops the terrain casting shadows (so a scene file that leaves it out has a terrain that casts them).</summary>
    [Property(Category = "Terrain")]
    public bool NoShadows;

    /// <summary>True switches the terrain off: it is not drawn, has no body and answers no query (so a scene file that leaves it out has the terrain on).</summary>
    [Property(Category = "Terrain")]
    public bool Disabled;
}

#pragma warning restore CA1051
