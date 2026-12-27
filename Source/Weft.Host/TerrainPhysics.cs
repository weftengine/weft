using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Content.Terrain;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Host;

/// <summary>
/// Gives the ground of every <see cref="Terrain"/> in a world a body in a physics world: a static body with a height field shape made from the terrain's heights and holes, placed at the entity's position (its rotation and
/// scale are ignored: a terrain is axis-aligned), in the layer and with the surface the component names. <see cref="Apply"/> (called before the physics world steps, as it makes the bodies of colliders) makes the bodies of
/// terrains that were added or whose ground, place, layer or surface changed, and takes away the ones of terrains that were removed, disabled or no longer load. A terrain that is edited in memory (<see cref="TerrainData.SetHeights"/>) keeps
/// its body until <see cref="Invalidate"/> says to make it again (an editor does that at the end of a stroke, not for every dab). A terrain whose body cannot be made (it is under a dynamic body, say) is logged once and
/// tried again when its ground, layer, surface or parent changes, or after <see cref="Invalidate"/>.
/// <para>
/// The height field the physics library has is a grid of heights spaced equally in x and z, cut a sample at a time: a sample that is a hole (<see cref="TerrainData.IsHoleSample"/>) has no collision, and neither has a
/// triangle that has it for a corner. A grid whose side is a power of two plus one is what the library wants (it pads the last row and column with holes to a multiple of its block of 2); a terrain of 8193 samples holds
/// 268 MB of heights while the body is made.
/// </para>
/// </summary>
public sealed class TerrainPhysics : IDisposable
{
    private readonly World _world;
    private readonly PhysicsWorld _physics;
    private readonly TerrainLibrary _library;
    private readonly Query<Terrain> _terrains;
    private readonly EachAction<Terrain> _collect;
    private readonly Dictionary<ulong, Made> _made = [];
    private readonly Dictionary<ulong, (Made Wanted, Entity Parent)> _refused = [];
    private readonly HashSet<ulong> _invalid = [];
    private readonly List<(Entity Entity, Terrain Terrain)> _present = []; // these two are of one Apply: kept, so that a frame makes no garbage
    private readonly HashSet<ulong> _seen = [];
    private bool _disposed;

    // What a body was made from: when any of it differs from what the terrain is now, the body is made again.
    private readonly record struct Made(uint Asset, uint Revision, Double3 Position, byte Layer, uint Material);

    /// <summary>Makes the sync for the terrains of <paramref name="world"/>, with bodies in <paramref name="physics"/>.</summary>
    /// <param name="world">The world with the <see cref="Terrain"/> components.</param>
    /// <param name="physics">The physics world that gets the bodies.</param>
    /// <param name="library">Where the terrains' ground is read from.</param>
    public TerrainPhysics(World world, PhysicsWorld physics, TerrainLibrary library)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(physics);
        ArgumentNullException.ThrowIfNull(library);
        _world = world;
        _physics = physics;
        _library = library;
        _terrains = world.Query<Terrain>();
        _collect = (Entity entity, ref Terrain terrain) => _present.Add((entity, terrain));
    }

    /// <summary>How many terrains have a body.</summary>
    public int BodyCount => _made.Count;

    /// <summary>Makes a terrain's body again at the next <see cref="Apply"/>, though nothing in the component changed: its ground was edited in memory.</summary>
    /// <param name="entity">The entity with the <see cref="Terrain"/> component.</param>
    public void Invalidate(Entity entity) => _invalid.Add(entity.Id);

    /// <summary>Makes, makes again and takes away the bodies of the terrains that changed since the last call.</summary>
    public void Apply()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _present.Clear();
        _seen.Clear();
        _terrains.Each(_collect);
        foreach ((Entity entity, Terrain terrain) in _present)
        {
            _seen.Add(entity.Id);
            TerrainData? data = terrain.Disabled ? null : _library.Find(terrain.Asset);
            if (data is null)
            {
                Remove(entity);
                continue;
            }

            Double3 position = _world.ComputeWorldTransform(entity).Position;
            var wanted = new Made(terrain.Asset, _library.RevisionOf(terrain.Asset), position, terrain.CollisionLayer, terrain.PhysicsMaterial);
            if (_made.TryGetValue(entity.Id, out Made made) && made == wanted && !_invalid.Contains(entity.Id) && _physics.HasBody(entity))
            {
                continue;
            }

            // Without the place: what is under a moving body is somewhere else each frame, and reading its heights again each time would cost up to 268 MB a frame.
            (Made, Entity) attempt = (wanted with { Position = default }, _world.GetParent(entity));
            if (!_invalid.Remove(entity.Id) && _refused.TryGetValue(entity.Id, out (Made, Entity) refused) && refused == attempt)
            {
                continue;
            }

            Remove(entity);
            if (_physics.HasBody(entity))
            {
                continue; // a script's, or a collider's
            }

            if (TryMake(entity, terrain, data, position))
            {
                _made[entity.Id] = wanted;
            }
            else
            {
                _refused[entity.Id] = attempt;
            }
        }

        foreach (ulong id in _made.Keys)
        {
            if (!_seen.Contains(id))
            {
                Remove(new Entity(id)); // the component or the entity went
            }
        }

        foreach (ulong id in _refused.Keys)
        {
            if (!_seen.Contains(id))
            {
                _refused.Remove(id);
            }
        }
    }

    private void Remove(Entity entity)
    {
        _refused.Remove(entity.Id);
        if (_made.Remove(entity.Id) && _world.IsAlive(entity) && _physics.HasBody(entity))
        {
            _physics.RemoveBody(entity);
        }
    }

    private bool TryMake(Entity entity, Terrain terrain, TerrainData data, Double3 position)
    {
        PhysicsShape? shape = null;
        try
        {
            shape = CreateShape(data);
            var desc = new BodyDesc
            {
                Shape = shape,
                Motion = MotionKind.Static,
                Layers = 1u << Math.Min((int)terrain.CollisionLayer, PhysicsLayers.Count - 1),
                Mask = PhysicsLayers.All,
                Material = terrain.PhysicsMaterial != 0 ? _physics.Assets?.Material(terrain.PhysicsMaterial) : null,
            };
            _physics.AddBodyAt(entity, desc, position);
            return true;
        }
        catch (Exception exception) when (exception is ValueException or PhysicsException)
        {
            Log.Warn("Physics", $"the terrain on entity {entity.Id} has no body: {exception.Message}");
            return false;
        }
        finally
        {
            shape?.Destroy(); // the body holds its own reference
        }
    }

    /// <summary>
    /// The height field shape of the ground: its heights in metres in the terrain's own space (the origin is the -x/-z corner), a grid spaced by <see cref="TerrainData.CellSize"/>, and a hole sample as the height the physics
    /// library takes for no collision. The caller destroys the shape once a body holds it.
    /// </summary>
    /// <param name="data">The ground.</param>
    /// <exception cref="ValueException">The physics library cannot make a shape of it.</exception>
    public static PhysicsShape CreateShape(TerrainData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        int samples = data.Samples;
        var heights = new float[samples * samples];
        ReadOnlySpan<ushort> raw = data.Heights;
        float scale = (data.MaxHeight - data.MinHeight) / ushort.MaxValue;
        bool holes = data.Holes is not null;
        for (int z = 0; z < samples; z++)
        {
            for (int x = 0; x < samples; x++)
            {
                int index = (z * samples) + x;
                heights[index] = holes && data.IsHoleSample(x, z) ? float.MaxValue : data.MinHeight + (raw[index] * scale);
            }
        }

        return PhysicsShape.HeightField(heights, samples, Vector3.Zero, new Vector3(data.CellSize, 1f, data.CellSize));
    }

    /// <summary>Stops making bodies. The bodies stay in the physics world, which frees them when it ends.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _terrains.Dispose();
        _made.Clear();
        _refused.Clear();
    }
}
