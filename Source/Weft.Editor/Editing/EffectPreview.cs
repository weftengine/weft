using System;
using System.Collections.Generic;
using Weft.Ecs;
using Weft.Reflection;
using Weft.Rendering;

namespace Weft.Editor.Editing;

/// <summary>Which particle effects play in the viewport while the scene is edited.</summary>
public enum EffectPreviewMode
{
    /// <summary>None: nothing plays while editing.</summary>
    Off,

    /// <summary>The emitters of the selected entities, and of the entities under them.</summary>
    Selected,

    /// <summary>Every emitter of the scene.</summary>
    All,
}

/// <summary>What the preview does with one emitter.</summary>
public enum EffectPreviewState
{
    /// <summary>The emitter is not played: the preview is off, the emitter is not selected, the viewport is hidden, the game runs or a prefab is open.</summary>
    NotPreviewed,

    /// <summary>It plays.</summary>
    Playing,

    /// <summary>The preview is paused.</summary>
    Paused,

    /// <summary>It was stopped: what is alive plays out, and nothing spawns until it is restarted.</summary>
    Stopped,

    /// <summary>It has played to its end (a looping emitter never has); the preview starts it again after a short pause.</summary>
    Finished,
}

/// <summary>
/// Plays the particle effects of the scene in the viewport while it is edited. An editing session runs nothing (no scripts, physics or systems: the world only composes its transforms), so the editor steps the session's
/// <see cref="ParticleSystem"/> alone each frame, by the frame's real time, and the viewport draws what it did. <see cref="Mode"/> chooses which emitters play: the others have no instance, so they are not drawn, and an emitter
/// begins from its start when it is selected. What the preview does never reaches the scene: <see cref="Paused"/> is the preview's own state, not the component's <see cref="ParticleEmitter.Paused"/>; Restart, Stop and the
/// restart of a finished effect act on the instances, and an emitter that says <see cref="ParticleEmitter.DestroyWhenDone"/> is kept, not destroyed, and played again after <see cref="RestartPause"/> seconds (a stopped one is not).
/// The preview belongs to the editor project and follows its session: Play and Stop make a new system, and the preview starts over with it.
/// </summary>
public sealed class EffectPreview
{
    /// <summary>The seconds a finished effect rests before the preview plays it again.</summary>
    public const float RestartPause = 0.75f;

    private readonly EditorProject _project;
    private readonly HashSet<Entity> _selected = [];
    private readonly Dictionary<Entity, float> _finishedFor = [];
    private readonly List<Entity> _finished = [];
    private readonly List<Entity> _stale = [];
    private readonly Func<Entity, bool> _filter;
    private ParticleSystem? _bound;
    private EffectPreviewMode _effective;

    /// <summary>Makes the preview for <paramref name="project"/>.</summary>
    public EffectPreview(EditorProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        _project = project;
        _filter = Plays;
    }

    /// <summary>Which emitters play while editing (kept in the preferences by the viewport's setting).</summary>
    public EffectPreviewMode Mode { get; set; } = EffectPreviewMode.Selected;

    /// <summary>The preview is paused: the particles stand still until <see cref="Resume"/> (or a restart).</summary>
    public bool Paused { get; private set; }

    /// <summary>False while the viewport is not shown: nothing plays then, so that time does not pass unseen.</summary>
    public bool Visible { get; set; } = true;

    /// <summary>
    /// Where the number of particles alive of an emitter's effect is asked, by the entity's id: the viewport's renderer counts them on the GPU and reads them back a few frames late. Null (a test, or no viewport) leaves the count unknown.
    /// </summary>
    public Func<ulong, int>? LiveCount { get; set; }

    /// <summary>What the preview plays now, as of the last <see cref="Update"/>: the mode, or off while a prefab is open or the viewport is hidden.</summary>
    public EffectPreviewMode Effective => _effective;

    private bool Plays(Entity entity) => _effective == EffectPreviewMode.All || (_effective == EffectPreviewMode.Selected && _selected.Contains(entity));

    /// <summary>
    /// Steps the particle system of the editing session by <paramref name="deltaSeconds"/> of real time (nothing while a game runs: the game's own session does that), after the world composed the transforms. A finished effect is
    /// played again once it has rested for <see cref="RestartPause"/>.
    /// </summary>
    public void Update(float deltaSeconds)
    {
        if (_project.IsPlaying)
        {
            return;
        }

        ParticleSystem system = _project.Session.Particles;
        if (!ReferenceEquals(system, _bound))
        {
            Bind(system);
        }

        _effective = _project.InPrefabMode || !Visible ? EffectPreviewMode.Off : Mode;
        _selected.Clear();
        if (_effective == EffectPreviewMode.Selected)
        {
            foreach (Entity entity in _project.Selected.Items)
            {
                Collect(_project.World, entity);
            }
        }

        float dt = float.IsFinite(deltaSeconds) && deltaSeconds > 0f ? deltaSeconds : 0f;
        system.Update(Paused ? 0f : dt);
        Rest(system, Paused ? 0f : dt);
    }

    private void Bind(ParticleSystem system)
    {
        if (_bound is not null)
        {
            _bound.Filter = null;
            _bound.DestroysFinished = true;
        }

        _bound = system;
        system.Filter = _filter;
        system.DestroysFinished = false;
        Paused = false;
        _finishedFor.Clear();
    }

    private void Collect(World world, Entity entity)
    {
        if (!world.IsAlive(entity) || !_selected.Add(entity))
        {
            return;
        }

        foreach (Entity child in world.Children(entity))
        {
            Collect(world, child);
        }
    }

    // An effect that has played out rests, then plays again; one that was stopped stays stopped.
    private void Rest(ParticleSystem system, float dt)
    {
        _finished.Clear();
        system.FinishedEntities(_finished);
        foreach (Entity entity in _finished)
        {
            if (system.IsStopped(entity))
            {
                _finishedFor.Remove(entity);
                continue;
            }

            float rested = _finishedFor.GetValueOrDefault(entity) + dt;
            if (rested >= RestartPause)
            {
                _finishedFor.Remove(entity);
                system.Restart(entity);
            }
            else
            {
                _finishedFor[entity] = rested;
            }
        }

        if (_finishedFor.Count > 0)
        {
            _stale.Clear();
            foreach (Entity entity in _finishedFor.Keys)
            {
                if (!_finished.Contains(entity))
                {
                    _stale.Add(entity);
                }
            }

            foreach (Entity entity in _stale)
            {
                _finishedFor.Remove(entity);
            }
        }
    }

    // ---- Controls -------------------------------------------------------------------------------------------------------------------

    /// <summary>Whether the controls can act: the editing session's emitters are previewed (not while a game runs).</summary>
    public bool CanControl => !_project.IsPlaying && _bound is not null;

    /// <summary>Plays the emitters' effects again from their start (and resumes a paused preview). Does nothing for an entity that is not previewed.</summary>
    public void Restart(IEnumerable<Entity> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!CanControl)
        {
            return;
        }

        Paused = false;
        foreach (Entity entity in entities)
        {
            _bound!.Restart(entity);
            _finishedFor.Remove(entity);
        }
    }

    /// <summary>Pauses the preview, or resumes it: the preview's own state, which no file keeps (<see cref="ParticleEmitter.Paused"/> is another thing).</summary>
    public void TogglePause()
    {
        if (CanControl)
        {
            Paused = !Paused;
        }
    }

    /// <summary>Resumes a paused preview.</summary>
    public void Resume() => Paused = false;

    /// <summary>Stops the emitters spawning, so that what is alive plays out; with <paramref name="clear"/> the particles go at once. Restart plays them again.</summary>
    public void Stop(IEnumerable<Entity> entities, bool clear)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (!CanControl)
        {
            return;
        }

        Paused = false;
        foreach (Entity entity in entities)
        {
            _bound!.Stop(entity, clear);
        }
    }

    /// <summary>What the preview does with the emitter of <paramref name="entity"/>.</summary>
    public EffectPreviewState StateOf(Entity entity)
    {
        if (!CanControl || !_project.World.IsAlive(entity) || !ReferenceEquals(_project.World, _project.Session.World) || !Plays(entity)
            || !_project.World.TryGet(entity, out ParticleEmitter emitter) || emitter.Effect == 0)
        {
            return EffectPreviewState.NotPreviewed;
        }

        if (_bound!.IsStopped(entity))
        {
            return _bound.IsPlaying(entity) ? EffectPreviewState.Stopped : EffectPreviewState.Finished;
        }

        if (!_bound.IsPlaying(entity))
        {
            return EffectPreviewState.Finished;
        }

        return Paused ? EffectPreviewState.Paused : EffectPreviewState.Playing;
    }

    /// <summary>The particles alive of the emitter's effect (all its emitters added up), as the renderer last counted them, or -1 when that is not known (no viewport has drawn it).</summary>
    public int AliveOf(Entity entity) => LiveCount?.Invoke(entity.Id) ?? -1;
}
