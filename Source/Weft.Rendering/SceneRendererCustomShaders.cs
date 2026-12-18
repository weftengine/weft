namespace Weft.Rendering;

public sealed partial class SceneRenderer
{
    /// <summary>How many custom material shaders (<c>Docs/manual/graphics/custom-material-shaders.md</c>) materials of this renderer hold at the moment: a shader is built once for all the materials that use it, and let go of with the last of them.</summary>
    public int CustomShaderCount => _customShaders.Count;
}
