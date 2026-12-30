using System.Collections.Generic;

namespace Weft.Editor.Assets;

/// <summary>A kind of file the asset browser can be narrowed to.</summary>
public enum BrowserKind
{
    /// <summary>Models.</summary>
    Models,

    /// <summary>Materials, material graphs and shaders.</summary>
    Materials,

    /// <summary>Textures.</summary>
    Textures,

    /// <summary>Scenes and terrains.</summary>
    Scenes,

    /// <summary>Prefabs.</summary>
    Prefabs,

    /// <summary>Animation graphs and skeletons.</summary>
    Animation,

    /// <summary>Particle effects.</summary>
    Effects,

    /// <summary>Sounds and sound events.</summary>
    Sounds,

    /// <summary>Scripts (Luau and JavaScript).</summary>
    Scripts,

    /// <summary>Data, curves, texts and documents.</summary>
    Data,
}

/// <summary>What each <see cref="BrowserKind"/> has in it.</summary>
public static class BrowserKinds
{
    /// <summary>The kinds in the order of the menu, each with an icon of its files.</summary>
    public static IReadOnlyList<(BrowserKind Kind, BrowserIcon Icon)> All { get; } =
    [
        (BrowserKind.Models, BrowserIcon.Model),
        (BrowserKind.Materials, BrowserIcon.Material),
        (BrowserKind.Textures, BrowserIcon.Texture),
        (BrowserKind.Scenes, BrowserIcon.Scene),
        (BrowserKind.Prefabs, BrowserIcon.Prefab),
        (BrowserKind.Animation, BrowserIcon.AnimationGraph),
        (BrowserKind.Effects, BrowserIcon.Effect),
        (BrowserKind.Sounds, BrowserIcon.Sound),
        (BrowserKind.Scripts, BrowserIcon.Script),
        (BrowserKind.Data, BrowserIcon.Data),
    ];

    /// <summary>A file with this icon is of the kind.</summary>
    public static bool Has(BrowserKind kind, BrowserIcon icon) => kind switch
    {
        BrowserKind.Models => icon == BrowserIcon.Model,
        BrowserKind.Materials => icon is BrowserIcon.Material or BrowserIcon.VisualShader or BrowserIcon.Shader,
        BrowserKind.Textures => icon == BrowserIcon.Texture,
        BrowserKind.Scenes => icon is BrowserIcon.Scene or BrowserIcon.Terrain,
        BrowserKind.Prefabs => icon == BrowserIcon.Prefab,
        BrowserKind.Animation => icon is BrowserIcon.AnimationGraph or BrowserIcon.Skeleton,
        BrowserKind.Effects => icon == BrowserIcon.Effect,
        BrowserKind.Sounds => icon is BrowserIcon.Sound or BrowserIcon.SoundEvent,
        BrowserKind.Scripts => icon == BrowserIcon.Script,
        _ => icon is BrowserIcon.Data or BrowserIcon.Curve or BrowserIcon.Strings or BrowserIcon.PhysicsMaterial or BrowserIcon.Document or BrowserIcon.Manifest or BrowserIcon.Font,
    };
}
