using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Weft.Content.FileSystem;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Interop;
using Weft.Native.RmlUi;
using Weft.Reflection;

namespace Weft.UI;

internal sealed unsafe class UiPanelRegistry(UiSystem ui, VirtualFileSystem files, ContentLoader content)
{
    private const string EntityAttribute = "weft-entity";

    private readonly Dictionary<string, uint> _panelIds = new(StringComparer.Ordinal);
    private readonly List<string> _panelPaths = [];
    private ArContext* _loadingContext;
    private Entity _loadingEntity;
    private ulong _contextNumber;

    public ArContext* LoadingContext => _loadingContext;

    public uint LoadPanel(string path)
    {
        string canonical = VfsPath.Normalize(content.ResolveAssetPath(path));
        ui.EnsureCallerCanRead(canonical);
        if (_panelIds.TryGetValue(canonical, out uint id))
        {
            return id;
        }

        if (!files.FileExists(canonical))
        {
            throw new FileNotFoundException($"There is no document at {path}.");
        }

        _panelPaths.Add(canonical);
        id = (uint)_panelPaths.Count;
        _panelIds[canonical] = id;
        return id;
    }

    public string? PanelPathOf(uint id) => id > 0 && id <= _panelPaths.Count ? _panelPaths[(int)id - 1] : null;

    public ArContext* CreateContext(int width, int height)
    {
        fixed (byte* name = Utf8.ToZeroTerminated($"panel-{++_contextNumber}"))
        {
            return Rml.ContextCreate(name, width, height);
        }
    }

    public ulong LoadDocument(ArContext* context, string path, Entity entity, bool runScripts, UiScriptHost scripts, out HashSet<string> dependencies)
    {
        object? caller = runScripts && scripts.ScriptEnvironments is { } environments ? environments.OwnerOfFile(path) ?? UiScriptHost.s_nobody : null;
        ArContext* before = _loadingContext;
        bool beforeSuspended = scripts.ScriptsSuspended;
        scripts.ScriptsSuspended = !runScripts;
        Entity beforeEntity = _loadingEntity;
        HashSet<string>? previousDeps = ui._loadingDependencies;
        dependencies = UiSystem.NewDependencies(path);
        ui._loadingDependencies = dependencies;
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

                ui.IncrementDocumentsLoaded();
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
            ui._loadingDependencies = previousDeps;
            _loadingContext = before;
            scripts.ScriptsSuspended = beforeSuspended;
            _loadingEntity = beforeEntity;
        }
    }

    public Entity PanelEntityOf(ulong documentHandle)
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
                text = UiSystem.ElementTextOrNull(document, (e, b, c) => Rml.ElementGetAttribute(e, (byte*)attribute, b, c));
            }

            return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ? new Entity(id) : default;
        }
        finally
        {
            Rml.ElementRelease(document);
        }
    }
}
