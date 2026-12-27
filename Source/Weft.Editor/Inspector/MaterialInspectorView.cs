using System;
using System.Numerics;
using Weft.Content;
using Weft.Content.Assets;
using Weft.Content.FileSystem;
using Weft.Content.Materials;
using Weft.Core.Assets;
using Weft.Editor.Assets;

namespace Weft.Editor.Inspector;

/// <summary>
/// Draws the <c>.wmat</c> material inspector through <see cref="IInspectorUi"/> so tests can drive it without ImGui.
/// </summary>
public static class MaterialInspectorView
{
    private static readonly string[] s_alphaModes = ["Opaque", "Mask", "Blend"];

    /// <summary>Draws the material editor for <paramref name="model"/>.</summary>
    public static void Draw(
        IInspectorUi ui,
        MaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset = null)
    {
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(catalog);

        if (model.LoadProblem is { } loadProblem)
        {
            ui.ErrorText(loadProblem);
            if (ui.Button("Reload"))
            {
                model.Reload();
            }

            return;
        }

        if (model.ReadOnly)
        {
            ui.Text("This material is read-only (in a package or mod).");
        }

        if (model.SaveProblem is { } saveProblem)
        {
            ui.ErrorText(saveProblem);
            if (model.HasPendingEdit && ui.Button("Write it again"))
            {
                model.Commit();
            }
        }

        ui.BeginDisabled(model.ReadOnly);

        DrawDocumentSection(ui, model, catalog, assets, navigateToAsset);
        DrawSurfaceSection(ui, model);
        DrawTexturesSection(ui, model, catalog, assets, navigateToAsset);
        DrawAdvancedLayers(ui, model, catalog, assets, navigateToAsset);

        ui.EndDisabled();
    }

    /// <summary>The picker of a material's shader: Slang files and visual shaders (an animation graph is no shader).</summary>
    public static AssetPicker ShaderPicker(AssetCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.PickerFor(["shader", "visualshader"], "material_shader", label: "Shader");
    }

    private static void DrawDocumentSection(
        IInspectorUi ui,
        MaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
        ui.Heading("Material");

        DrawAssetSlot(ui, "Shader", model.Shader, ShaderPicker(catalog), assets, overridden: false, model.SetShader, () => model.SetShader(default), navigateToAsset);
        DrawAssetSlot(ui, "Parent", model.Parent, catalog.PickerFor("material"), assets, overridden: false, model.SetParent, () => model.SetParent(default), navigateToAsset);

        bool alphaOverridden = model.HasParent && model.IsAlphaModeOverridden;
        ui.BeginOverridden(alphaOverridden);
        int modeIndex = (int)model.AlphaMode;
        int picked = ui.Combo("Alpha mode", s_alphaModes[Math.Clamp(modeIndex, 0, s_alphaModes.Length - 1)], s_alphaModes, modeIndex);
        ui.EndOverridden(alphaOverridden);
        if (picked >= 0 && picked != modeIndex)
        {
            model.SetAlphaMode((AlphaMode)picked);
        }

        AssetFileFields.Reset(ui, "alphaMode", alphaOverridden, model.ResetAlphaMode);

        if (model.AlphaMode == AlphaMode.Mask)
        {
            DrawFloat(ui, model, "Alpha cutoff", "alphaCutoff_attr", model.AlphaCutoff, 0.01, 0, 1, model.IsAlphaCutoffOverridden, model.SetAlphaCutoff, model.ResetAlphaCutoff);
        }

        bool doubleOverridden = model.HasParent && model.IsDoubleSidedOverridden;
        ui.BeginOverridden(doubleOverridden);
        bool doubleSided = model.DoubleSided;
        if (ui.Toggle("Double sided", ref doubleSided, mixed: false))
        {
            model.SetDoubleSided(doubleSided);
        }

        ui.EndOverridden(doubleOverridden);
        AssetFileFields.Reset(ui, "doubleSided", doubleOverridden, model.ResetDoubleSided);
    }

    private static void DrawSurfaceSection(IInspectorUi ui, MaterialInspectorModel model)
    {
        ui.Heading("Surface");

        Vector4 baseColor = model.GetColor4("baseColor", Vector4.One);
        var rgb = new Vector3(baseColor.X, baseColor.Y, baseColor.Z);

        // The colour and its alpha are one parameter of the file, and two fields here: each is marked and put back on its own.
        bool own = model.HasParent && model.HasOwnParameter("baseColor");
        Vector4 inherited = own ? model.InheritedColor4("baseColor", Vector4.One) : baseColor;
        var inheritedRgb = new Vector3(inherited.X, inherited.Y, inherited.Z);
        bool same = baseColor == inherited;
        void Set(Vector4 value) => model.SetColor("baseColor", value);
        void PutBack(Vector4 value)
        {
            if (value == inherited)
            {
                model.ResetParameter("baseColor");
            }
            else
            {
                Set(value);
            }
        }

        AssetFileFields.Color(ui, model, "Base color", "baseColor", rgb, own && (same || rgb != inheritedRgb), value => Set(new Vector4(value, baseColor.W)), () => PutBack(new Vector4(inheritedRgb, baseColor.W)));
        DrawFloat(ui, model, "Alpha", "baseColor_alpha", baseColor.W, 0.01, 0, 1, own && (same || baseColor.W != inherited.W), a => Set(new Vector4(rgb, a)), () => PutBack(new Vector4(rgb, inherited.W)));

        bool hasMrTex = !model.GetTexture("metallicRoughness").IsEmpty;
        DrawParamFloat(ui, model, "Metallic", "metallic", model.GetFloat("metallic", hasMrTex ? 1f : 0f), 0.01, 0, 1, v => model.SetFloat("metallic", v));
        DrawParamFloat(ui, model, "Roughness", "roughness", model.GetFloat("roughness", hasMrTex ? 1f : 0.5f), 0.01, 0, 1, v => model.SetFloat("roughness", v));
        DrawParamFloat(ui, model, "Normal scale", "normalScale", model.GetFloat("normalScale", 1f), 0.02, 0, 4, v => model.SetFloat("normalScale", v));
        DrawParamFloat(ui, model, "Occlusion strength", "occlusionStrength", model.GetFloat("occlusionStrength", 1f), 0.01, 0, 1, v => model.SetFloat("occlusionStrength", v));

        Vector3 emissive = model.GetColor3("emissive", Vector3.Zero);
        DrawColor(ui, model, "Emissive", "emissive", emissive, rgb => model.SetVec3("emissive", rgb));

        DrawParamBool(ui, model, "Unlit", "unlit", model.GetBool("unlit", false), v => model.SetBool("unlit", v));
    }

    private static void DrawTexturesSection(
        IInspectorUi ui,
        MaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
        ui.Heading("Textures");
        AssetPicker picker = catalog.PickerFor("texture");
        DrawTextureSlot(ui, model, "Base color map", "baseColor", picker, assets, navigateToAsset);
        DrawTextureSlot(ui, model, "Metallic roughness", "metallicRoughness", picker, assets, navigateToAsset);
        DrawTextureSlot(ui, model, "Normal map", "normal", picker, assets, navigateToAsset);
        DrawTextureSlot(ui, model, "Occlusion map", "occlusion", picker, assets, navigateToAsset);
        DrawTextureSlot(ui, model, "Emissive map", "emissive", picker, assets, navigateToAsset);
    }

    private static void DrawAdvancedLayers(
        IInspectorUi ui,
        MaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
        AssetPicker texturePicker = catalog.PickerFor("texture");

        if (ui.BeginNode("clearcoat", "Clearcoat"))
        {
            DrawParamFloat(ui, model, "Clearcoat", "clearcoat", model.GetFloat("clearcoat", 0f), 0.01, 0, 1, v => model.SetFloat("clearcoat", v));
            DrawParamFloat(ui, model, "Clearcoat roughness", "clearcoatRoughness", model.GetFloat("clearcoatRoughness", 0f), 0.01, 0, 1, v => model.SetFloat("clearcoatRoughness", v));
            DrawParamFloat(ui, model, "Clearcoat normal scale", "clearcoatNormalScale", model.GetFloat("clearcoatNormalScale", 1f), 0.02, 0, 4, v => model.SetFloat("clearcoatNormalScale", v));
            DrawTextureSlot(ui, model, "Clearcoat map", "clearcoat", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Clearcoat roughness map", "clearcoatRoughness", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Clearcoat normal map", "clearcoatNormal", texturePicker, assets, navigateToAsset);
            ui.EndNode();
        }

        if (ui.BeginNode("sheen", "Sheen"))
        {
            DrawColor(ui, model, "Sheen color", "sheenColor", model.GetColor3("sheenColor", Vector3.Zero), rgb => model.SetVec3("sheenColor", rgb));
            DrawParamFloat(ui, model, "Sheen roughness", "sheenRoughness", model.GetFloat("sheenRoughness", 0f), 0.01, 0, 1, v => model.SetFloat("sheenRoughness", v));
            DrawTextureSlot(ui, model, "Sheen color map", "sheenColor", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Sheen roughness map", "sheenRoughness", texturePicker, assets, navigateToAsset);
            ui.EndNode();
        }

        if (ui.BeginNode("specular", "Specular & IOR"))
        {
            DrawParamFloat(ui, model, "Specular", "specular", model.GetFloat("specular", 1f), 0.01, 0, 1, v => model.SetFloat("specular", v));
            DrawColor(ui, model, "Specular color", "specularColor", model.GetColor3("specularColor", Vector3.One), rgb => model.SetVec3("specularColor", rgb));
            DrawParamFloat(ui, model, "IOR", "ior", model.GetFloat("ior", 1.5f), 0.01, 1, 3, v => model.SetFloat("ior", v));
            DrawTextureSlot(ui, model, "Specular map", "specular", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Specular color map", "specularColor", texturePicker, assets, navigateToAsset);
            ui.EndNode();
        }

        if (ui.BeginNode("anisotropy", "Anisotropy"))
        {
            DrawParamFloat(ui, model, "Strength", "anisotropyStrength", model.GetFloat("anisotropyStrength", 0f), 0.01, 0, 1, v => model.SetFloat("anisotropyStrength", v));
            DrawParamFloat(ui, model, "Rotation", "anisotropyRotation", model.GetFloat("anisotropyRotation", 0f), 0.02, -6.2831855, 6.2831855, v => model.SetFloat("anisotropyRotation", v));
            DrawTextureSlot(ui, model, "Anisotropy map", "anisotropy", texturePicker, assets, navigateToAsset);
            ui.EndNode();
        }
    }

    private static void DrawParamFloat(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        float value,
        double speed,
        double min,
        double max,
        Action<float> apply)
    {
        bool overridden = model.HasParent && model.HasOwnParameter(paramName);
        DrawFloat(ui, model, label, paramName, value, speed, min, max, overridden, apply, () => model.ResetParameter(paramName));
    }

    private static void DrawFloat(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string id,
        float value,
        double speed,
        double min,
        double max,
        bool overridden,
        Action<float> apply,
        Action reset) =>
        AssetFileFields.Float(ui, model, label, id, value, speed, min, max, "%.3f", overridden, apply, reset);

    private static void DrawColor(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        Vector3 value,
        Action<Vector3> apply) =>
        AssetFileFields.Color(ui, model, label, paramName, value, model.HasParent && model.HasOwnParameter(paramName), apply, () => model.ResetParameter(paramName));

    private static void DrawParamBool(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        bool value,
        Action<bool> apply)
    {
        bool overridden = model.HasParent && model.HasOwnParameter(paramName);
        ui.BeginOverridden(overridden);
        bool current = value;
        if (ui.Toggle(label, ref current, mixed: false))
        {
            apply(current);
        }

        ui.EndOverridden(overridden);
        AssetFileFields.Reset(ui, paramName, overridden, () => model.ResetParameter(paramName));
    }

    private static void DrawTextureSlot(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string slotName,
        AssetPicker picker,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
        bool overridden = model.HasParent && model.HasOwnTexture(slotName);
        DrawAssetSlot(
            ui,
            label,
            model.GetTexture(slotName),
            picker,
            assets,
            overridden,
            r => model.SetTexture(slotName, r),
            () => model.ResetTexture(slotName),
            navigateToAsset);
    }

    private static void DrawAssetSlot(
        IInspectorUi ui,
        string label,
        AssetRef reference,
        AssetPicker picker,
        AssetDatabase? assets,
        bool overridden,
        Action<AssetRef> setRef,
        Action resetRef,
        Action<string>? navigateToAsset)
    {
        string? resolved = !reference.IsEmpty ? assets?.Resolve(reference) : null;
        bool broken = !reference.IsEmpty && resolved is null;
        string text = reference.IsEmpty
            ? "None"
            : resolved is not null
                ? VfsPath.FileName(resolved)
                : reference.ToString();
        string? detail = resolved is not null ? resolved : (broken ? $"Missing: {reference}" : null);
        var view = new AssetFieldView(text, detail, broken, Mixed: false, CanShow: resolved is not null);

        ui.BeginOverridden(overridden);
        AssetFieldResult result = ui.AssetReference(label, view, picker);
        ui.EndOverridden(overridden);

        switch (result.Action)
        {
            case AssetFieldAction.Pick or AssetFieldAction.Drop when result.Path is { } pickedPath:
                AssetRef nextRef = assets?.RefOf(pickedPath) ?? AssetRef.FromPath(pickedPath);
                setRef(nextRef);
                break;
            case AssetFieldAction.Clear:
                resetRef();
                break;
            case AssetFieldAction.Show when resolved is not null:
                navigateToAsset?.Invoke(resolved);
                break;
        }

        AssetFileFields.Reset(ui, label, overridden, resetRef);
    }
}
