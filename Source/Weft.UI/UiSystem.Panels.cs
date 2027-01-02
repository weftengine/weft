using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Weft.Content.FileSystem;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

// What the system does for the panels in the world (UiPanels): their documents' ids, contexts of their own, and the script's side of them.
public sealed unsafe partial class UiSystem
{
    private const string EntityAttribute = "weft-entity";

    private readonly Dictionary<string, uint> _panelIds = new(StringComparer.Ordinal);
    private readonly List<string> _panelPaths = [];
    private ArContext* _loadingContext; // the context of the panel whose document is loading: where its scripts open data models
    private Entity _loadingEntity;
    private ulong _contextNumber;

    /// <summary>The panels of the game's world, when a host made them.</summary>
    public UiPanels? Panels { get; internal set; }

    /// <summary>
    /// The id of the document at <paramref name="path"/> (<c>res://ui/screen.html</c>, or its <c>uid://…</c>) for <see cref="UiPanel.Document"/>: the same for every call with that path. 0 when there is no such file.
    /// </summary>
    [Method]
    public uint LoadPanel(string path)
    {
        string canonical = VfsPath.Normalize(_content.ResolveAssetPath(path));
        EnsureCallerCanRead(canonical);
        if (_panelIds.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!_files.FileExists(canonical))
        {
            throw new FileNotFoundException($"There is no document at {path}.");
        }

        _panelPaths.Add(canonical);
        id = (uint)_panelPaths.Count;
        _panelIds[canonical] = id;
        return id;
    }

    /// <summary>The path of the document with the id <paramref name="id"/> (<see cref="LoadPanel"/>), or null for an id there is none of: what a scene saves instead of the number.</summary>
    public string? PanelPathOf(uint id) => id > 0 && id <= _panelPaths.Count ? _panelPaths[(int)id - 1] : null;

    /// <summary>The document of the entity's <see cref="UiPanel"/>, loaded now if it was not yet; null when the entity has none or it does not load.</summary>
    [Method]
    public UiElement? PanelDocument(Entity entity)
    {
        // A component holds a number, which any script can write: the elements are handed out to who may read the file.
        if (Panels?.PathOf(entity) is { } path)
        {
            EnsureCallerCanRead(path);
        }

        return Panels?.DocumentOf(entity);
    }

    /// <summary>The entity of the interactive panel that is pointed at and within reach, or none.</summary>
    [Property]
    public Entity AimedPanel => Panels?.Aimed ?? default;

    /// <summary>
    /// Panels in the world are pointed at with the middle of the screen (a first-person game whose camera follows the mouse), not with the mouse pointer. False by default.
    /// </summary>
    [Property]
    public bool AimFromCenter { get; set; }

    /// <summary>True while the pointer is on an element of a panel in the world: a click is the panel's, not the game's.</summary>
    [Property]
    public bool WantsPanelPointer => Panels?.WantsPointer ?? false;

    /// <summary>
    /// Presses or releases what is pointed at on the panel in the world, for a key or a gamepad button (the mouse's buttons do this by themselves). <paramref name="button"/> is 0 left, 1 right, 2 middle.
    /// True when a panel got it.
    /// </summary>
    [Method]
    public bool PressPanel(bool down, int button = 0) => Panels is { } panels && !panels.Button(button, down, 0, blocked: false);

    /// <summary>Where a data model that names no entity goes: the panel whose document is loading, or the screen.</summary>
    private ArContext* ModelContext => _loadingContext != null ? _loadingContext : Context;

    internal ArContext* CreatePanelContext(int width, int height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        fixed (byte* name = Utf8.ToZeroTerminated($"panel-{++_contextNumber}"))
        {
            return Rml.ContextCreate(name, width, height);
        }
    }

    /// <summary>Closes the data models of a panel's context, then the context with its documents.</summary>
    internal void DestroyPanelContext(ArContext* context)
    {
        if (_disposed)
        {
            return;
        }

        foreach (UiDataModel model in new List<UiDataModel>(_models.Values))
        {
            if (model.Context == (nint)context)
            {
                model.Close();
            }
        }

        Rml.ContextDestroy(context);
        if (_elementsDirty)
        {
            SweepElements();
        }
    }

    /// <summary>
    /// Loads and shows the document of a panel into the panel's context. Its scripts run as the package that has the file, and see the panel's entity as <c>entity</c>. 0 when it does not load.
    /// </summary>
    internal ulong LoadPanelDocument(ArContext* context, string path, Entity entity, bool runScripts, out HashSet<string> dependencies)
    {
        // With no game running (an editor) no script runs, and the document is read as the host reads.
        object? caller = runScripts && ScriptEnvironments is { } environments ? environments.OwnerOfFile(path) ?? s_nobody : null;
        ArContext* before = _loadingContext;
        bool beforeOff = _scriptsOff;
        _scriptsOff = !runScripts;
        Entity beforeEntity = _loadingEntity;
        HashSet<string>? previousDeps = _loadingDependencies;
        dependencies = NewDependencies(path);
        _loadingDependencies = dependencies;
        _loadingContext = context;
        _loadingEntity = entity;
        try
        {
            using (ScriptCaller.Enter(caller))
            {
                ulong document;
                fixed (byte* p = Utf8.ToZeroTerminated(path))
                {
                    document = Rml.ContextLoadDocument(context, p);
                }

                if (document == 0)
                {
                    return 0;
                }

                DocumentsLoaded++;
                fixed (byte* name = Utf8.ToZeroTerminated(EntityAttribute))
                fixed (byte* value = Utf8.ToZeroTerminated(entity.Id.ToString(CultureInfo.InvariantCulture)))
                {
                    Rml.ElementSetAttribute(document, name, value);
                }

                Rml.DocumentShow(document);
                return document;
            }
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Log.Error("UI", $"the panel's document {path} did not load: {failure.Message}");
            return 0;
        }
        finally
        {
            _loadingDependencies = previousDeps;
            _loadingContext = before;
            _scriptsOff = beforeOff;
            _loadingEntity = beforeEntity;
        }
    }

    /// <summary>The entity whose panel has the document <paramref name="documentHandle"/> belongs to, or none.</summary>
    private Entity PanelEntityOf(ulong documentHandle)
    {
        if (!_loadingEntity.IsNull)
        {
            return _loadingEntity;
        }

        ulong document = Rml.ElementDocument(documentHandle);
        try
        {
            string? text;
            fixed (byte* name = Utf8.ToZeroTerminated(EntityAttribute))
            {
                nint attribute = (nint)name;
                text = ElementTextOrNull(document, (e, b, c) => Rml.ElementGetAttribute(e, (byte*)attribute, b, c));
            }

            return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? new Entity(id) : default;
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }
}
