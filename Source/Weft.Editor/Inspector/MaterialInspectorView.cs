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

        Section(ui, "material", "Material", open: true, () => DrawDocumentSection(ui, model, catalog, assets, navigateToAsset));
        Section(ui, "surface", "Surface", open: true, () => DrawSurfaceSection(ui, model));
        Section(ui, "textures", "Textures", open: true, () => DrawTexturesSection(ui, model, catalog, assets, navigateToAsset));
        DrawAdvancedLayers(ui, model, catalog, assets, navigateToAsset);

        ui.EndDisabled();
    }

    private static void Section(IInspectorUi ui, string id, string title, bool open, Action draw)
    {
        if (ui.BeginSection(id, title, open))
        {
            draw();
            ui.EndSection();
        }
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
        AssetFileFields.Slot(ui, "Shader", model.Shader, ShaderPicker(catalog), assets, overridden: false, model.SetShader, () => model.SetShader(default), navigateToAsset);
        AssetFileFields.Slot(ui, "Parent", model.Parent, catalog.PickerFor("material"), assets, overridden: false, model.SetParent, () => model.SetParent(default), navigateToAsset);

        bool alphaOverridden = model.HasParent && model.IsAlphaModeOverridden;
        AssetFileFields.Begin(ui, alphaOverridden, alphaOverridden || (!model.HasParent && model.AlphaMode != AlphaMode.Opaque));
        int modeIndex = (int)model.AlphaMode;
        int picked = ui.Combo("Alpha mode", s_alphaModes[Math.Clamp(modeIndex, 0, s_alphaModes.Length - 1)], s_alphaModes, modeIndex);
        AssetFileFields.End(ui, "alphaMode", alphaOverridden, model.ResetAlphaMode);
        if (picked >= 0 && picked != modeIndex)
        {
            model.SetAlphaMode((AlphaMode)picked);
        }

        if (model.AlphaMode == AlphaMode.Mask)
        {
            bool ownCutoff = model.IsAlphaCutoffOverridden;
            DrawFloat(ui, model, "Alpha cutoff", "alphaCutoff_attr", model.AlphaCutoff, 0.01, 0, 1, model.HasParent && ownCutoff, model.SetAlphaCutoff, model.ResetAlphaCutoff, ownCutoff && (model.HasParent || model.AlphaCutoff != MaterialAsset.DefaultAlphaCutoff));
        }

        bool doubleOverridden = model.HasParent && model.IsDoubleSidedOverridden;
        AssetFileFields.Begin(ui, doubleOverridden, doubleOverridden || (!model.HasParent && model.DoubleSided));
        bool doubleSided = model.DoubleSided;
        if (ui.Toggle("Double sided", ref doubleSided, mixed: false))
        {
            model.SetDoubleSided(doubleSided);
        }

        AssetFileFields.End(ui, "doubleSided", doubleOverridden, model.ResetDoubleSided);
    }

    private static void DrawSurfaceSection(IInspectorUi ui, MaterialInspectorModel model)
    {
        Vector4 baseColor = model.GetColor4("baseColor", Vector4.One);
        var rgb = new Vector3(baseColor.X, baseColor.Y, baseColor.Z);

        // The colour and its alpha are one parameter of the file, and two fields here: each is marked and put back on its own.
        bool own = model.HasParent && model.HasOwnParameter("baseColor");
        Vector4 inherited = own ? model.InheritedColor4("baseColor", Vector4.One) : model.HasParent ? baseColor : Vector4.One;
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

        AssetFileFields.Color(ui, model, "Base color", "baseColor", rgb, own && (same || rgb != inheritedRgb), value => Set(new Vector4(value, baseColor.W)), () => PutBack(new Vector4(inheritedRgb, baseColor.W)), (own && same) || rgb != inheritedRgb);
        DrawFloat(ui, model, "Alpha", "baseColor_alpha", baseColor.W, 0.01, 0, 1, own && (same || baseColor.W != inherited.W), a => Set(new Vector4(rgb, a)), () => PutBack(new Vector4(rgb, inherited.W)), (own && same) || baseColor.W != inherited.W);

        bool hasMrTex = !model.GetTexture("metallicRoughness").IsEmpty;
        DrawParamFloat(ui, model, "Metallic", "metallic", hasMrTex ? 1f : 0f, 0.01, 0, 1, v => model.SetFloat("metallic", v));
        DrawParamFloat(ui, model, "Roughness", "roughness", hasMrTex ? 1f : 0.5f, 0.01, 0, 1, v => model.SetFloat("roughness", v));
        DrawParamFloat(ui, model, "Normal scale", "normalScale", 1f, 0.02, 0, 4, v => model.SetFloat("normalScale", v));
        DrawParamFloat(ui, model, "Occlusion strength", "occlusionStrength", 1f, 0.01, 0, 1, v => model.SetFloat("occlusionStrength", v));

        DrawColor(ui, model, "Emissive", "emissive", Vector3.Zero, rgb => model.SetVec3("emissive", rgb));

        DrawParamBool(ui, model, "Unlit", "unlit", v => model.SetBool("unlit", v));
    }

    private static void DrawTexturesSection(
        IInspectorUi ui,
        MaterialInspectorModel model,
        AssetCatalog catalog,
        AssetDatabase? assets,
        Action<string>? navigateToAsset)
    {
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

        Section(ui, "clearcoat", "Clearcoat", open: false, () =>
        {
            DrawParamFloat(ui, model, "Clearcoat", "clearcoat", 0f, 0.01, 0, 1, v => model.SetFloat("clearcoat", v));
            DrawParamFloat(ui, model, "Clearcoat roughness", "clearcoatRoughness", 0f, 0.01, 0, 1, v => model.SetFloat("clearcoatRoughness", v));
            DrawParamFloat(ui, model, "Clearcoat normal scale", "clearcoatNormalScale", 1f, 0.02, 0, 4, v => model.SetFloat("clearcoatNormalScale", v));
            DrawTextureSlot(ui, model, "Clearcoat map", "clearcoat", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Clearcoat roughness map", "clearcoatRoughness", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Clearcoat normal map", "clearcoatNormal", texturePicker, assets, navigateToAsset);
        });

        Section(ui, "sheen", "Sheen", open: false, () =>
        {
            DrawColor(ui, model, "Sheen color", "sheenColor", Vector3.Zero, rgb => model.SetVec3("sheenColor", rgb));
            DrawParamFloat(ui, model, "Sheen roughness", "sheenRoughness", 0f, 0.01, 0, 1, v => model.SetFloat("sheenRoughness", v));
            DrawTextureSlot(ui, model, "Sheen color map", "sheenColor", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Sheen roughness map", "sheenRoughness", texturePicker, assets, navigateToAsset);
        });

        Section(ui, "specular", "Specular & IOR", open: false, () =>
        {
            DrawParamFloat(ui, model, "Specular", "specular", 1f, 0.01, 0, 1, v => model.SetFloat("specular", v));
            DrawColor(ui, model, "Specular color", "specularColor", Vector3.One, rgb => model.SetVec3("specularColor", rgb));
            DrawParamFloat(ui, model, "IOR", "ior", 1.5f, 0.01, 1, 3, v => model.SetFloat("ior", v));
            DrawTextureSlot(ui, model, "Specular map", "specular", texturePicker, assets, navigateToAsset);
            DrawTextureSlot(ui, model, "Specular color map", "specularColor", texturePicker, assets, navigateToAsset);
        });

        Section(ui, "anisotropy", "Anisotropy", open: false, () =>
        {
            DrawParamFloat(ui, model, "Strength", "anisotropyStrength", 0f, 0.01, 0, 1, v => model.SetFloat("anisotropyStrength", v));
            DrawParamFloat(ui, model, "Rotation", "anisotropyRotation", 0f, 1, -360, 360, v => model.SetFloat("anisotropyRotation", v), degrees: true);
            DrawTextureSlot(ui, model, "Anisotropy map", "anisotropy", texturePicker, assets, navigateToAsset);
        });
    }

    private static void DrawParamFloat(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        float usual,
        double speed,
        double min,
        double max,
        Action<float> apply,
        bool degrees = false)
    {
        // An angle is in radians in the file, and in degrees here.
        float value = model.GetFloat(paramName, usual);
        bool own = model.HasOwnParameter(paramName);
        AssetFileFields.Float(
            ui,
            model,
            label,
            paramName,
            degrees ? float.RadiansToDegrees(value) : value,
            speed,
            min,
            max,
            degrees ? "%.1f°" : "%.3f",
            model.HasParent && own,
            v => apply(degrees ? float.DegreesToRadians(v) : v),
            () => model.ResetParameter(paramName),
            own && (model.HasParent || value != usual));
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
        Action reset,
        bool? changed = null) =>
        AssetFileFields.Float(ui, model, label, id, value, speed, min, max, "%.3f", overridden, apply, reset, changed);

    private static void DrawColor(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        Vector3 usual,
        Action<Vector3> apply)
    {
        Vector3 value = model.GetColor3(paramName, usual);
        bool own = model.HasOwnParameter(paramName);
        AssetFileFields.Color(ui, model, label, paramName, value, model.HasParent && own, apply, () => model.ResetParameter(paramName), own && (model.HasParent || value != usual));
    }

    private static void DrawParamBool(
        IInspectorUi ui,
        MaterialInspectorModel model,
        string label,
        string paramName,
        Action<bool> apply)
    {
        bool value = model.GetBool(paramName, false);
        bool own = model.HasOwnParameter(paramName);
        bool overridden = model.HasParent && own;
        bool changed = own && (model.HasParent || value);
        AssetFileFields.Begin(ui, overridden, changed);
        bool current = value;
        if (ui.Toggle(label, ref current, mixed: false))
        {
            apply(current);
        }

        AssetFileFields.End(ui, paramName, overridden, () => model.ResetParameter(paramName));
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
        AssetFileFields.Slot(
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
}
