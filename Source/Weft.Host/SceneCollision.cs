using System;
using Weft.Ecs;
using Weft.Physics;

namespace Weft.Host;

/// <summary>
/// The collision of a copy of a session's scene, in a physics world of its own: what a tool that does not run the game (the editor's navigation bake) reads the ground from. The copy is made from the scene as it is now,
/// edits that were not saved included, in a world that shares the session's models and files (<see cref="ScriptSession.CreateEditingWorld"/>); the session's own world gets no bodies, so nothing in it changes.
/// Dispose it when the collision has been read: it frees the bodies and the copy.
/// </summary>
public sealed class SceneCollision : IDisposable
{
    private readonly World _copy;

    private readonly TerrainPhysics _terrain;

    internal SceneCollision(World copy, PhysicsWorld physics, TerrainPhysics terrain)
    {
        _copy = copy;
        Physics = physics;
        _terrain = terrain;
    }

    /// <summary>The physics world with a body for every <c>Collider</c> and <c>Rigidbody</c> of the scene and for the ground of every <c>Terrain</c>, in the scene's own coordinates.</summary>
    public PhysicsWorld Physics { get; }

    /// <inheritdoc/>
    public void Dispose()
    {
        _terrain.Dispose();
        Physics.Dispose(); // before the world: it has observers in it
        _copy.Dispose();
    }
}

public sealed partial class ScriptSession
{
    /// <summary>
    /// Copies the open scene into a world of its own with a physics world over it (see <see cref="SceneCollision"/>): the bodies are made, nothing is stepped. The editor reads the ground of a navigation bake from it, since
    /// a scene that is being edited has no bodies (and must not get them: they would be saved and undone with it).
    /// </summary>
    /// <exception cref="ObjectDisposedException">The session is disposed.</exception>
    public SceneCollision CopyCollision()
    {
        World copy = CreateEditingWorld();
        PhysicsWorld? physics = null;
        try
        {
            _ = copy.LoadScene(World.SaveScene());
            copy.Progress(0f);
            physics = new PhysicsWorld(copy, new PhysicsOptions { ThreadCount = 1, TempBufferBytes = 4 * 1024 * 1024, MaxBodies = 1024 + (2 * World.Count<Collider>()) + World.Count<Weft.Rendering.Terrain>() })
            {
                Assets = new SessionPhysicsAssets(copy, Models, Assets),
            };
            var terrain = new TerrainPhysics(copy, physics, Terrain);
            terrain.Apply();
            physics.Update(0f); // makes the bodies; with no time to step nothing moves
            return new SceneCollision(copy, physics, terrain);
        }
        catch
        {
            physics?.Dispose();
            copy.Dispose();
            throw;
        }
    }
}
