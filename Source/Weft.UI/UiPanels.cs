using System;
using System.Collections.Generic;
using System.Numerics;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Native.RmlUi;
using Weft.Reflection;
using Weft.Rendering;
using Weft.Rendering.Graph;
using Weft.Graphics;

namespace Weft.UI;

/// <summary>
/// The <see cref="UiPanel"/>s of one world: each has a context of its own with its document, is drawn into a texture when what it shows changed (with a renderer), and takes the pointer. The session makes
/// one for its world, which <see cref="UiSystem.Update"/> keeps up to date; another world that is drawn (a prefab an editor has open) has its own, which is brought up to date when it is drawn.
/// </summary>
public sealed unsafe class UiPanels : IScenePanels, IDisposable
{
    private const float DefaultReach = 3f;

    private sealed class Panel
    {
        public Entity Entity { get; init; }

        public ArContext* Context;

        public uint DocumentId { get; set; }

        public ulong Document { get; set; }

        public UiElement? Element { get; set; }

        /// <summary>A model was opened after the document loaded: it loads again, so that it sees it.</summary>
        public bool Reload { get; set; }

        /// <summary>The document did not load: not tried again until it is another.</summary>
        public bool Failed { get; set; }

        public HashSet<string>? Dependencies { get; set; }

        /// <summary>The document was loaded without its scripts (no game was running).</summary>
        public bool Inert { get; set; }

        public bool Loading { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public UiPanel Component;

        public Double3 Position { get; set; }

        public Quaternion Rotation { get; set; }

        public Vector2 Size { get; set; }

        public UiRenderer.Surface? Surface { get; set; }

        public Action? RenderAction { get; set; }

        public bool Seen { get; set; }
    }

    private readonly record struct View(Double3 Position, Vector3 Forward, Vector3 Right, float TanHalf, uint Width, uint Height);

    private readonly World _world;
    private readonly UiSystem _ui;
    private readonly bool _isGame;
    private readonly Query<UiPanel, WorldTransform> _query;
    private readonly EachAction<UiPanel, WorldTransform> _gather;
    private readonly Dictionary<ulong, Panel> _panels = [];
    private readonly List<(Entity Entity, UiPanel Component, WorldTransform Placement)> _found = [];
    private readonly List<ulong> _gone = [];
    private readonly List<UiRenderer.Surface> _retired = [];
    private View? _view;
    private Panel? _aimed;
    private Panel? _pressed;
    private int _pressedButtons;
    private bool _wantsPointer;
    private bool _disposed;
    private bool _updated;
    private readonly List<Panel> _laidOut = [];

    /// <param name="world">The world whose panels these are.</param>
    /// <param name="ui">The interface they belong to.</param>
    /// <param name="isGame">The world is the game's: <paramref name="ui"/> updates them, hands them the pointer and its scripts reach their documents.</param>
    public UiPanels(World world, UiSystem ui, bool isGame = true)
    {
        _world = world;
        _ui = ui;
        _isGame = isGame;
        _query = world.Query<UiPanel, WorldTransform>();
        _gather = (Entity entity, ref UiPanel panel, ref WorldTransform placement) => _found.Add((entity, panel, placement));
        if (isGame)
        {
            ui.Panels = this;
        }
    }

    /// <summary>
    /// Whether something in the world is between a point and a distance along a ray, the panel's own entity aside: what keeps a panel behind a wall from being clicked. Null blocks nothing.
    /// </summary>
    public Func<Double3, Vector3, float, Entity, bool>? Blocked { get; set; }

    /// <summary>How many panels have a context.</summary>
    public int Count => _panels.Count;

    /// <summary>The entity of the interactive panel that is pointed at and within reach, or none.</summary>
    public Entity Aimed => _aimed?.Entity ?? default;

    /// <summary>The pointer is on an element of the panel that is pointed at, or has a button down on one.</summary>
    public bool WantsPointer => _wantsPointer || _pressed is not null;

    /// <summary>The document of the entity's panel, loaded now if it was not yet; null when the entity has none or it does not load.</summary>
    public UiElement? DocumentOf(Entity entity)
    {
        if (_disposed || Ensure(entity) is not { } panel)
        {
            return null;
        }

        Load(panel, live: true);
        return panel.Element;
    }

    /// <summary>The path of the document the entity's panel is to show, or null.</summary>
    internal string? PathOf(Entity entity) =>
        !_disposed && !entity.IsNull && _world.IsAlive(entity) && _world.TryGet(entity, out UiPanel component) ? _ui.PanelPathOf(component.Document) : null;

    /// <summary>The context a data model for the entity's panel goes into; its document is (re)loaded at the next update, so that it sees the model. Null without a panel.</summary>
    internal ArContext* ContextForModel(Entity entity)
    {
        if (_disposed || Ensure(entity) is not { } panel)
        {
            return null;
        }

        panel.Reload |= panel.Document != 0;
        return panel.Context;
    }

    /// <summary>For tests: how often the entity's picture was drawn.</summary>
    internal int DrawsOf(Entity entity) => _panels.TryGetValue(entity.Id, out Panel? panel) ? panel.Surface?.Draws ?? 0 : 0;

    /// <summary>For tests: the context of the entity's panel.</summary>
    internal ArContext* ContextOf(Entity entity) => _panels.TryGetValue(entity.Id, out Panel? panel) ? panel.Context : null;

    // ---- Keeping up with the world ----

    /// <summary>Makes and drops panels as entities get and lose them, loads their documents, lays out what changed and finds what is pointed at.</summary>
    public void Update()
    {
        if (_disposed)
        {
            return;
        }

        Refresh(live: true);
        _updated = true;
        if (_isGame)
        {
            Point(0);
        }
    }

    // The panels as the world has them now, their documents laid out. Not live is a world that no game runs (an editor): documents are shown without their scripts.
    private void Refresh(bool live)
    {
        Sync(live);

        // Over a copy: an event of one panel may run a script that asks for another's document, which makes its panel.
        _laidOut.Clear();
        _laidOut.AddRange(_panels.Values);
        foreach (Panel panel in _laidOut)
        {
            _ = Rml.ContextUpdate(panel.Context);
        }
    }

    private void Sync(bool live)
    {
        _found.Clear();
        _query.Each(_gather);
        foreach (Panel panel in _panels.Values)
        {
            panel.Seen = false;
        }

        // After the query: a document's scripts run when it loads, and may change the world.
        foreach ((Entity entity, UiPanel component, WorldTransform placement) in _found)
        {
            if (component.Document == 0 || !_world.IsAlive(entity))
            {
                continue;
            }

            Panel panel = PanelOf(entity, component);
            panel.Seen = true;
            panel.Component = component;
            panel.Position = placement.Position;
            panel.Rotation = placement.Rotation;
            panel.Size = component.SizeInMeters * new Vector2(MathF.Abs(placement.Scale.X), MathF.Abs(placement.Scale.Y));
            Load(panel, live);
        }

        _gone.Clear();
        foreach ((ulong key, Panel panel) in _panels)
        {
            if (!panel.Seen)
            {
                _gone.Add(key);
            }
        }

        foreach (ulong key in _gone)
        {
            Drop(key);
        }
    }

    private Panel? Ensure(Entity entity) =>
        !entity.IsNull && _world.IsAlive(entity) && _world.TryGet(entity, out UiPanel component) ? PanelOf(entity, component) : null;

    private Panel PanelOf(Entity entity, in UiPanel component)
    {
        (int width, int height) = component.Pixels;
        if (!_panels.TryGetValue(entity.Id, out Panel? panel))
        {
            panel = new Panel { Entity = entity, Width = width, Height = height, Component = component, Context = _ui.CreatePanelContext(width, height), Seen = true };
            _panels[entity.Id] = panel;
        }
        else if (panel.Width != width || panel.Height != height)
        {
            panel.Width = width;
            panel.Height = height;
            Rml.ContextSetSize(panel.Context, width, height);
        }

        panel.Component = component;
        return panel;
    }

    private void Load(Panel panel, bool live)
    {
        uint id = panel.Component.Document;
        if (panel.Loading) // its own script asks for it
        {
            return;
        }

        if (panel.DocumentId == id && !panel.Reload && !(live && panel.Inert) && (panel.Document != 0 || panel.Failed))
        {
            return;
        }

        if (_ui.PanelPathOf(id) is not { } path)
        {
            Unload(panel);
            panel.Inert = !live;
            panel.DocumentId = id;
            panel.Reload = false;
            panel.Failed = id != 0;
            return;
        }

        ulong nextDoc;
        HashSet<string> dependencies;
        panel.Loading = true;
        try
        {
            nextDoc = _ui.LoadPanelDocument(panel.Context, path, panel.Entity, runScripts: live, out dependencies);
        }
        finally
        {
            panel.Loading = false;
        }

        if (nextDoc == 0 && panel.Document != 0 && panel.DocumentId == id)
        {
            panel.Reload = false;
            return;
        }

        Unload(panel);
        panel.Inert = !live;
        panel.DocumentId = id;
        panel.Reload = false;
        panel.Dependencies = dependencies;
        panel.Document = nextDoc;
        panel.Failed = nextDoc == 0;
        panel.Element = nextDoc == 0 ? null : _ui.RegisterElement(new UiElement(_ui, nextDoc));
    }

    private void Unload(Panel panel)
    {
        if (panel.Element is { } element)
        {
            _ui.CloseDocument(element);
            element.Destroy();
            panel.Element = null;
        }

        panel.Document = 0;
        panel.Dependencies = null;
    }

    internal void ReloadMatching(HashSet<string> changed)
    {
        if (_disposed || changed.Count == 0)
        {
            return;
        }

        foreach (Panel panel in _panels.Values)
        {
            string? path = _ui.PanelPathOf(panel.Component.Document);
            if ((path is not null && changed.Contains(path)) || (panel.Dependencies?.Overlaps(changed) ?? false))
            {
                panel.Reload = true;
                panel.Failed = false;
            }
        }
    }

    private void Drop(ulong key)
    {
        if (!_panels.Remove(key, out Panel? panel))
        {
            return;
        }

        if (ReferenceEquals(_aimed, panel))
        {
            _aimed = null;
            _wantsPointer = false;
        }

        if (ReferenceEquals(_pressed, panel))
        {
            _pressed = null;
            _pressedButtons = 0;
        }

        Unload(panel);
        _ui.DestroyPanelContext(panel.Context);
        if (panel.Surface is { } surface)
        {
            _retired.Add(surface); // a frame in flight may still sample it
        }
    }

    // ---- Drawing ----

    /// <inheritdoc/>
    public void Prepare(RenderGraph graph, Frame frame, Camera camera, uint width, uint height, List<ScenePanel> into)
    {
        if (_disposed)
        {
            return;
        }

        if (_isGame)
        {
            _view = new View(camera.Position, camera.Forward, camera.Right, MathF.Tan(camera.VerticalFov * 0.5f), width, height);
        }

        if (!_updated)
        {
            Refresh(live: false); // no game updated the panels since the last picture (an editor): what is drawn is what is there
        }

        _updated = false;

        if (_ui.Renderer is not { } renderer)
        {
            return;
        }

        foreach (UiRenderer.Surface surface in _retired)
        {
            renderer.Retire(surface, frame);
        }

        _retired.Clear();
        foreach (Panel panel in _panels.Values)
        {
            if (panel.Document == 0 || (panel.Component.MaxDistance > 0f && panel.Position.RelativeTo(camera.Position).Length() > panel.Component.MaxDistance))
            {
                continue;
            }

            if (panel.Surface is { } old && (old.Disposed || old.Width != panel.Width || old.Height != panel.Height || !renderer.Owns(old)))
            {
                if (renderer.Owns(old))
                {
                    renderer.Retire(old, frame);
                }

                panel.Surface = null;
            }

            panel.Surface ??= renderer.CreateSurface(panel.Width, panel.Height);
            ArContext* context = panel.Context;
            panel.RenderAction ??= () => Rml.ContextRender(context);
            ImageHandle picture = renderer.DrawSurface(graph, frame, panel.Surface, panel.RenderAction);
            into.Add(new ScenePanel(panel.Entity.Id, panel.Position, panel.Rotation, panel.Size, picture, MathF.Max(panel.Component.Luminance, 0f),
                (ScenePanelFacing)Math.Min(panel.Component.Facing, (byte)2), panel.Component.OnTop, panel.Component.TwoSided));
        }
    }

    // ---- The pointer ----

    /// <summary>The mouse moved, or the camera did: finds the panel and the point of it that is pointed at.</summary>
    internal void PointerMoved(int modifiers) => Point(modifiers);

    private void Point(int modifiers)
    {
        (Panel? panel, Vector2 at) = Cast();
        Panel? before = _aimed;
        if (_pressed is { } held)
        {
            // A button that went down on a panel stays with it: a slider dragged past its edge follows.
            if (!ReferenceEquals(panel, held))
            {
                panel = held;
                at = Project(held) ?? at;
            }
        }

        if (before is not null && !ReferenceEquals(before, panel))
        {
            _ = Rml.ContextMouseLeave(before.Context);
        }

        _aimed = panel;
        _wantsPointer = false;
        if (panel is not null)
        {
            _ = Rml.ContextMouseMove(panel.Context, (int)at.X, (int)at.Y, modifiers);
            _wantsPointer = Rml.ContextIsMouseOverUi(panel.Context);
        }
    }

    /// <summary>A button of the pointer. False when a panel took it.</summary>
    internal bool Button(int button, bool down, int modifiers, bool blocked)
    {
        if (!down)
        {
            if (_pressed is not { } held)
            {
                return true;
            }

            _pressedButtons &= ~(1 << button);
            if (_pressedButtons == 0)
            {
                _pressed = null;
            }

            _ = Rml.ContextMouseButton(held.Context, button, false, modifiers);
            return false;
        }

        if (blocked)
        {
            return true;
        }

        Point(modifiers);
        if (_aimed is not { } panel || !_wantsPointer)
        {
            return true;
        }

        _pressed = panel;
        _pressedButtons |= 1 << button;
        _ = Rml.ContextMouseButton(panel.Context, button, true, modifiers);
        return false;
    }

    internal bool Wheel(float x, float y, int modifiers) => _aimed is not { } panel || !_wantsPointer || Rml.ContextMouseWheel(panel.Context, x, y, modifiers);

    private bool Ray(out Vector3 direction)
    {
        direction = default;
        if (_view is not { } view || view.Width == 0 || view.Height == 0)
        {
            return false;
        }

        float x = 0f;
        float y = 0f;
        if (!_ui.AimFromCenter)
        {
            (int mouseX, int mouseY) = _ui.MousePosition;
            if (mouseX < 0 || mouseY < 0 || mouseX >= view.Width || mouseY >= view.Height)
            {
                return false;
            }

            x = (2f * (mouseX + 0.5f) / view.Width) - 1f;
            y = 1f - (2f * (mouseY + 0.5f) / view.Height);
        }

        float aspect = view.Width / (float)view.Height;
        Vector3 up = Vector3.Cross(view.Right, view.Forward);
        direction = Vector3.Normalize(view.Forward + (view.Right * (x * view.TanHalf * aspect)) + (up * (y * view.TanHalf)));
        return true;
    }

    /// <summary>Where the ray meets the plane of the panel, in the pixels of its document, and how far away; null when it does not meet a side of it that is seen.</summary>
    private static (Vector2 At, float Distance)? Meet(Panel panel, View view, Vector3 direction)
    {
        Vector3 center = panel.Position.RelativeTo(view.Position);
        (Vector3 right, Vector3 up, Vector3 normal) = ScenePanelAxes.Of((ScenePanelFacing)Math.Min(panel.Component.Facing, (byte)2), panel.Rotation, -center, view.Forward, view.Right);
        float facing = Vector3.Dot(direction, normal);
        if (MathF.Abs(facing) < 1e-6f || (facing > 0f && !panel.Component.TwoSided) || panel.Size.X <= 0f || panel.Size.Y <= 0f)
        {
            return null;
        }

        float distance = Vector3.Dot(center, normal) / facing;
        if (distance <= 0f)
        {
            return null;
        }

        Vector3 local = (direction * distance) - center;
        float u = Vector3.Dot(local, right) / panel.Size.X * (facing > 0f ? -1f : 1f); // from behind the picture is turned back, so that it reads
        float v = Vector3.Dot(local, up) / panel.Size.Y;
        return (new Vector2((u + 0.5f) * panel.Width, (0.5f - v) * panel.Height), distance);
    }

    private Vector2? Project(Panel panel) => Ray(out Vector3 direction) && Meet(panel, _view!.Value, direction) is { } met ? met.At : null;

    private (Panel? Panel, Vector2 At) Cast()
    {
        if (!Ray(out Vector3 direction))
        {
            return default;
        }

        View view = _view!.Value;
        Panel? nearest = null;
        Vector2 at = default;
        float best = float.MaxValue;
        foreach (Panel panel in _panels.Values)
        {
            if (!panel.Component.Interactive || panel.Document == 0 || Meet(panel, view, direction) is not { } met || met.Distance >= best)
            {
                continue;
            }

            float reach = panel.Component.Reach > 0f ? panel.Component.Reach : DefaultReach;
            if (met.Distance > reach || met.At.X < 0f || met.At.Y < 0f || met.At.X >= panel.Width || met.At.Y >= panel.Height)
            {
                continue;
            }

            (nearest, at, best) = (panel, met.At, met.Distance);
        }

        // What is in front of it: solid things, not the panel's own.
        if (nearest is not null && !nearest.Component.OnTop && Blocked is { } blocked && blocked(view.Position, direction, MathF.Max(best - 0.02f, 0f), nearest.Entity))
        {
            return default;
        }

        return (nearest, at);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        foreach (ulong key in new List<ulong>(_panels.Keys))
        {
            Drop(key);
        }

        if (_ui.Renderer is { } renderer)
        {
            foreach (UiRenderer.Surface surface in _retired)
            {
                renderer.Release(surface);
            }
        }

        _retired.Clear();
        _disposed = true;
        _query.Dispose();
        if (_isGame && ReferenceEquals(_ui.Panels, this))
        {
            _ui.Panels = null;
        }
    }
}
