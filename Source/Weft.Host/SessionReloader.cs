using System;
using System.Collections.Generic;
using Weft.Content;
using Weft.Content.Import;
using Weft.Core.Logging;
using Weft.Ecs;
using Weft.Rendering;
using Weft.Scripting;
using Weft.UI;

namespace Weft.Host;

internal static class SessionReloader
{
    public static void Attach(
        HotReloader reloader,
        ContentLoader content,
        ModelLibrary models,
        EnvironmentLibrary environments,
        TextureLibrary textures,
        EffectLibrary effects,
        TerrainLibrary terrain,
        MaterialLibrary materials,
        World world,
        UiSystem ui,
        Action<EffectLibrary, string> reloadEffect,
        Action<TerrainLibrary, string> reloadTerrain,
        Action<World, IReadOnlyList<string>> reloadPrefabs)
    {
        reloader.AssetsChanged += paths =>
        {
            content.Refresh();
            foreach (string changed in paths)
            {
                try
                {
                    if (models.Reload(changed))
                    {
                        Log.Info("HotReload", $"model {changed} reloaded");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error("HotReload", $"model {changed} not reloaded, the old one stays: {e.Message}");
                }

                try
                {
                    if (environments.Reload(changed))
                    {
                        Log.Info("HotReload", $"environment map {changed} reloaded");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error("HotReload", $"environment map {changed} not reloaded, the old one stays: {e.Message}");
                }

                try
                {
                    if (textures.Reload(changed))
                    {
                        Log.Info("HotReload", $"texture {changed} reloaded");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error("HotReload", $"texture {changed} not reloaded, the old one stays: {e.Message}");
                }

                reloadEffect(effects, changed);
                reloadTerrain(terrain, changed);
                try
                {
                    int updatedMaterials = materials.ReloadByTexture(changed);
                    if (updatedMaterials > 0)
                    {
                        Log.Info("HotReload", $"reloaded {updatedMaterials} material(s) using {changed}");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error("HotReload", $"material texture {changed} not reloaded, the old one stays: {e.Message}");
                }
            }
        };

        reloader.DocumentsChanged += paths =>
        {
            content.Refresh();
            reloadPrefabs(world, paths);
            foreach (string changed in paths)
            {
                reloadEffect(effects, changed);
                reloadTerrain(terrain, changed);
                if (models.Skeletons.Reload(changed))
                {
                    Log.Info("HotReload", $"skeleton {changed} reloaded");
                }

                if (models.AnimationGraphs.Reload(changed))
                {
                    Log.Info("HotReload", $"animation graph {changed} reloaded");
                }

                try
                {
                    if (materials.Reload(changed))
                    {
                        Log.Info("HotReload", $"material {changed} reloaded");
                    }
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Log.Error("HotReload", $"material {changed} not reloaded, the old one stays: {e.Message}");
                }
            }
        };

        reloader.PagesChanged += ui.ReloadPages;
        Log.Info("Runtime", "Watching for changes: scripts that were required, UI pages, definitions and assets are reloaded when their files change.");
    }
}
