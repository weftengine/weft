using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Weft.Content.Assets;
using Weft.Content.Graphs;
using Weft.Core.Assets;

namespace Weft.Content.Materials;

/// <summary>
/// The default texture of one <c>texture.sample</c> node of a compiled graph: the node samples the material's texture in <paramref name="Slot"/>, and when the material has none there, this one is used.
/// </summary>
/// <param name="NodeId">The id of the node.</param>
/// <param name="Slot">The slot the node samples (one of <see cref="MaterialGraphCompiler.SampledSlots"/>; a node that names another slot samples <c>baseColor</c>).</param>
/// <param name="Texture">The texture the node names.</param>
public sealed record MaterialGraphTexture(string NodeId, string Slot, AssetRef Texture);

/// <summary>Result of compiling a <c>material</c> <see cref="GraphDocument"/> to Slang.</summary>
/// <param name="Success">True when compilation succeeded with no errors.</param>
/// <param name="SlangSource">Generated Slang source code (empty on failure).</param>
/// <param name="Diagnostics">Error messages when <see cref="Success"/> is false.</param>
/// <param name="Textures">The textures named by the <c>texture.sample</c> nodes that the generated code contains (those that lead to the output), in the graph's node order; empty on failure.</param>
public sealed record MaterialGraphCompileResult(bool Success, string SlangSource, IReadOnlyList<string> Diagnostics, IReadOnlyList<MaterialGraphTexture> Textures);

/// <summary>Compiles a <c>material</c> <see cref="GraphDocument"/> into a deterministic Slang shader module.</summary>
public static class MaterialGraphCompiler
{
    /// <summary>
    /// The texture slots a <c>texture.sample</c> node can sample, with the bindless index and the sampler of the slot in the shader's <c>Material</c>. The node's <c>slot</c> property names one;
    /// a missing or unknown name means <c>baseColor</c>.
    /// </summary>
    private static readonly (string Slot, string Texture, string Sampler)[] s_slots =
    [
        ("baseColor", "material.textures0.x", "material.samplers0.x"),
        ("metallicRoughness", "material.textures0.y", "material.samplers0.y"),
        ("normal", "material.textures0.z", "material.samplers0.z"),
        ("occlusion", "material.textures0.w", "material.samplers0.w"),
        ("emissive", "material.textures1.x", "material.samplers1.x"),
    ];

    /// <summary>The names of the slots a <c>texture.sample</c> node can sample.</summary>
    public static IReadOnlyList<string> SampledSlots { get; } = [.. Array.ConvertAll(s_slots, s => s.Slot)];

    private static (string Slot, string Texture, string Sampler) SlotOf(GraphNode node)
    {
        string name = node.FindProperty("slot")?.Value ?? "baseColor";
        foreach ((string Slot, string Texture, string Sampler) slot in s_slots)
        {
            if (slot.Slot == name)
            {
                return slot;
            }
        }

        return s_slots[0];
    }

    /// <summary>Compiles <paramref name="graph"/> to Slang.</summary>
    public static MaterialGraphCompileResult Compile(GraphDocument graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var diagnostics = new List<string>();

        if (graph.Format != AssetFormats.VisualShader)
        {
            diagnostics.Add($"Expected a visual shader ({AssetFormats.VisualShader.Extension}), found {graph.Format.Label.ToLowerInvariant()} ({graph.Format.Extension}).");
            return new MaterialGraphCompileResult(false, "", diagnostics, []);
        }

        if (graph.HasCycle())
        {
            diagnostics.Add("The visual shader contains a cycle.");
            return new MaterialGraphCompileResult(false, "", diagnostics, []);
        }

        GraphNode? outputNode = null;
        int outputCount = 0;
        foreach (GraphNode node in graph.Nodes)
        {
            if (node.Type == MaterialGraphRegistry.SurfaceOutput)
            {
                outputNode = node;
                outputCount++;
            }
        }

        if (outputCount == 0 || outputNode is null)
        {
            diagnostics.Add($"The visual shader has no '{MaterialGraphRegistry.SurfaceOutput}' node.");
            return new MaterialGraphCompileResult(false, "", diagnostics, []);
        }

        if (outputCount > 1)
        {
            diagnostics.Add($"The visual shader has {outputCount} '{MaterialGraphRegistry.SurfaceOutput}' nodes; expected exactly 1.");
            return new MaterialGraphCompileResult(false, "", diagnostics, []);
        }

        var incomingByPin = new Dictionary<(string NodeId, string PinName), GraphLink>();
        foreach (GraphLink link in graph.Links)
        {
            incomingByPin[(link.ToNode, link.ToPin)] = link;
        }

        // Reverse-DFS topological sort from output.surface
        var order = new List<GraphNode>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(GraphNode node)
        {
            if (!visited.Add(node.Id))
            {
                return;
            }

            if (MaterialGraphRegistry.Find(node.Type) is not { } def)
            {
                diagnostics.Add($"Node '{node.Id}' has unknown type '{node.Type}'.");
                return;
            }

            foreach (MaterialPinDef pin in def.Pins)
            {
                if (pin.Direction != GraphPinDirection.In)
                {
                    continue;
                }

                if (incomingByPin.TryGetValue((node.Id, pin.Name), out GraphLink? link)
                    && graph.FindNode(link.FromNode) is { } upstream)
                {
                    Visit(upstream);
                }
            }

            order.Add(node);
        }

        Visit(outputNode);
        if (diagnostics.Count > 0)
        {
            return new MaterialGraphCompileResult(false, "", diagnostics, []);
        }

        var sb = new StringBuilder();
        sb.AppendLine("// Generated by Weft MaterialGraphCompiler.");
        sb.AppendLine("#include \"common.slang\"");
        sb.AppendLine();
        sb.AppendLine("MaterialGraphOutput evaluateMaterialGraph(Material material, float3 worldPos, float3 worldNormal, float3 viewDir, float2 uv0, float2 uv1)");
        sb.AppendLine("{");

        // What the variables of each node are named after. Two ids can be the same once what a variable's name cannot hold is taken out ("mix.1" and "mix-1"): the later one gets a number.
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (GraphNode node in order)
        {
            string name = Identifier(node.Id);
            for (int i = 2; !taken.Add(name); i++)
            {
                name = Identifier(node.Id) + "_" + i.ToString(CultureInfo.InvariantCulture);
            }

            names[node.Id] = name;
        }

        string VarName(string nodeId, string pinName) => $"n_{names[nodeId]}_{Identifier(pinName)}";

        string InputExpr(GraphNode node, MaterialPinDef pin)
        {
            if (!incomingByPin.TryGetValue((node.Id, pin.Name), out GraphLink? link))
            {
                return UnconnectedExpr(node, pin);
            }

            GraphNode? fromNode = graph.FindNode(link.FromNode);
            MaterialNodeDef? fromDef = fromNode is not null ? MaterialGraphRegistry.Find(fromNode.Type) : null;
            MaterialPinDef? fromPin = null;
            if (fromDef is not null)
            {
                foreach (MaterialPinDef p in fromDef.Pins)
                {
                    if (p.Direction == GraphPinDirection.Out && p.Name == link.FromPin)
                    {
                        fromPin = p;
                        break;
                    }
                }
            }

            if (fromPin is null)
            {
                return UnconnectedExpr(node, pin);
            }

            string raw = VarName(link.FromNode, link.FromPin);
            return MaterialGraphRegistry.ConvertExpression(raw, fromPin.Type, pin.Type);
        }

        foreach (GraphNode node in order)
        {
            if (node.Type == MaterialGraphRegistry.SurfaceOutput)
            {
                MaterialNodeDef outDef = MaterialGraphRegistry.Find(MaterialGraphRegistry.SurfaceOutput)!;
                sb.AppendLine("    MaterialGraphOutput output;");
                foreach (MaterialPinDef pin in outDef.Pins)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"    output.{pin.Name} = {InputExpr(node, pin)};");
                }

                sb.AppendLine("    return output;");
                continue;
            }

            EmitNode(sb, node, InputExpr, VarName);
        }

        sb.AppendLine("}");

        var textures = new List<MaterialGraphTexture>();
        foreach (GraphNode node in graph.Nodes)
        {
            if (node.Type == "texture.sample" && visited.Contains(node.Id) && node.FindProperty("texture") is { IsRef: true, Ref.IsEmpty: false } texture)
            {
                textures.Add(new MaterialGraphTexture(node.Id, SlotOf(node).Slot, texture.Ref));
            }
        }

        // The same text on every system: its hash is what a compiled shader is found by, and a game may be exported on Windows and played on Linux.
        return new MaterialGraphCompileResult(true, sb.ToString().ReplaceLineEndings("\n"), [], textures);
    }

    // What an input pin with no link is: the value the author gave it (the node's property "default.<pin>", read as many numbers as the pin's type has, the pin's own default for a missing or unreadable one), or the pin's default.
    private static string UnconnectedExpr(GraphNode node, MaterialPinDef pin)
    {
        if (pin.DefaultNumbers is not { } defaults || node.FindProperty(MaterialGraphRegistry.DefaultPropertyPrefix + pin.Name) is not { IsRef: false } property)
        {
            return pin.DefaultExpression;
        }

        string[] parts = property.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        float[] values = [.. defaults];
        for (int i = 0; i < Math.Min(values.Length, parts.Length); i++)
        {
            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) && float.IsFinite(parsed))
            {
                values[i] = parsed;
            }
        }

        string joined = string.Join(", ", Array.ConvertAll(values, Fmt));
        return pin.Type switch
        {
            MaterialValueType.Vec2 => $"float2({joined})",
            MaterialValueType.Vec3 => $"float3({joined})",
            MaterialValueType.Vec4 => $"float4({joined})",
            _ => joined,
        };
    }

    private static void EmitNode(StringBuilder sb, GraphNode node, Func<GraphNode, MaterialPinDef, string> inputExpr, Func<string, string, string> varName)
    {
        MaterialNodeDef def = MaterialGraphRegistry.Find(node.Type)!;
        MaterialPinDef In(string name)
        {
            foreach (MaterialPinDef p in def.Pins)
            {
                if (p.Direction == GraphPinDirection.In && p.Name == name)
                {
                    return p;
                }
            }

            throw new InvalidOperationException($"Missing input pin '{name}' on '{node.Type}'.");
        }

        switch (node.Type)
        {
            case "const.float":
            {
                float v = ParseFloat(node.FindProperty("value")?.Value, 0.5f);
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "value")} = {Fmt(v)};");
                break;
            }
            case "const.vec2":
            {
                float[] c = ParseFloats(node.FindProperty("value")?.Value, 2, 0f);
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float2 {varName(node.Id, "value")} = float2({Fmt(c[0])}, {Fmt(c[1])});");
                break;
            }
            case "const.vec3":
            {
                float[] c = ParseFloats(node.FindProperty("value")?.Value, 3, 0f);
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "value")} = float3({Fmt(c[0])}, {Fmt(c[1])}, {Fmt(c[2])});");
                break;
            }
            case "const.color":
            {
                float[] c = ParseFloats(node.FindProperty("value")?.Value, 4, 1f);
                string rgba = varName(node.Id, "rgba");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float4 {rgba} = float4({Fmt(c[0])}, {Fmt(c[1])}, {Fmt(c[2])}, {Fmt(c[3])});");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "rgb")} = {rgba}.rgb;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "a")} = {rgba}.a;");
                break;
            }
            case "input.uv":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float2 {varName(node.Id, "uv")} = uv0;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float2 {varName(node.Id, "uv1")} = uv1;");
                break;
            case "input.worldPos":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "pos")} = worldPos;");
                break;
            case "input.normal":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "normal")} = worldNormal;");
                break;
            case "input.viewDir":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "viewDir")} = viewDir;");
                break;
            case "texture.sample":
            {
                string uv = inputExpr(node, In("uv"));
                (_, string tex, string samp) = SlotOf(node);
                string rgba = varName(node.Id, "rgba");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float4 {rgba} = gTextures[{tex}].Sample(gSamplers[{samp}], {uv});");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "rgb")} = {rgba}.rgb;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "r")} = {rgba}.r;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "g")} = {rgba}.g;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "b")} = {rgba}.b;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "a")} = {rgba}.a;");
                break;
            }
            case "math.add":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = ({inputExpr(node, In("a"))}) + ({inputExpr(node, In("b"))});");
                break;
            case "math.sub":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = ({inputExpr(node, In("a"))}) - ({inputExpr(node, In("b"))});");
                break;
            case "math.mul":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = ({inputExpr(node, In("a"))}) * ({inputExpr(node, In("b"))});");
                break;
            case "math.div":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = ({inputExpr(node, In("a"))}) / max({inputExpr(node, In("b"))}, float3(1e-5, 1e-5, 1e-5));");
                break;
            case "math.lerp":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = lerp({inputExpr(node, In("a"))}, {inputExpr(node, In("b"))}, {inputExpr(node, In("t"))});");
                break;
            case "math.clamp":
            {
                string mn = inputExpr(node, In("min"));
                string mx = inputExpr(node, In("max"));
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = clamp({inputExpr(node, In("x"))}, float3({mn}, {mn}, {mn}), float3({mx}, {mx}, {mx}));");
                break;
            }
            case "math.saturate":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = saturate({inputExpr(node, In("x"))});");
                break;
            case "math.pow":
            {
                string exp = inputExpr(node, In("exp"));
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = pow(max({inputExpr(node, In("base"))}, float3(0.0, 0.0, 0.0)), float3({exp}, {exp}, {exp}));");
                break;
            }
            case "math.dot":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "result")} = dot({inputExpr(node, In("a"))}, {inputExpr(node, In("b"))});");
                break;
            case "math.normalize":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "result")} = normalize({inputExpr(node, In("v"))});");
                break;
            case "math.oneMinus":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "result")} = 1.0 - ({inputExpr(node, In("x"))});");
                break;
            case "math.fresnel":
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "result")} = pow(saturate(1.0 - saturate(dot(worldNormal, viewDir))), {inputExpr(node, In("power"))});");
                break;
            case "math.split":
            {
                string v = varName(node.Id, "_v");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float4 {v} = {inputExpr(node, In("v"))};");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "x")} = {v}.x;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "y")} = {v}.y;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "z")} = {v}.z;");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float {varName(node.Id, "w")} = {v}.w;");
                break;
            }
            case "math.combine":
            {
                string xyzw = varName(node.Id, "xyzw");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float4 {xyzw} = float4({inputExpr(node, In("x"))}, {inputExpr(node, In("y"))}, {inputExpr(node, In("z"))}, {inputExpr(node, In("w"))});");
                sb.AppendLine(CultureInfo.InvariantCulture, $"    float3 {varName(node.Id, "xyz")} = {xyzw}.xyz;");
                break;
            }
        }
    }

    private static string Identifier(string name) => string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c == '_' ? c : '_'));

    private static float ParseFloat(string? text, float fallback) =>
        float.TryParse(text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v) ? v : fallback;

    private static float[] ParseFloats(string? text, int count, float fallback)
    {
        float[] result = new float[count];
        Array.Fill(result, fallback);
        if (string.IsNullOrWhiteSpace(text))
        {
            return result;
        }

        string[] parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < Math.Min(count, parts.Length); i++)
        {
            if (float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float v) && float.IsFinite(v))
            {
                result[i] = v;
            }
        }

        return result;
    }

    private static string Fmt(float v) => v.ToString("0.0#####", CultureInfo.InvariantCulture);
}
