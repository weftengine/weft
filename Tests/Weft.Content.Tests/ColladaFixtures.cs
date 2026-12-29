using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Weft.Content.Tests;

/// <summary>Small COLLADA files written by hand.</summary>
internal static class ColladaFixtures
{
    private static string Document(string body) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <COLLADA xmlns="http://www.collada.org/2005/11/COLLADASchema" version="1.4.1">
        {body}
          <scene><instance_visual_scene url="#scene"/></scene>
        </COLLADA>
        """;

    private const string Positions = """
        <source id="pos"><float_array id="pos-a" count="9">0 0 0 100 0 0 0 0 200</float_array><technique_common><accessor source="#pos-a" count="3" stride="3">
          <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/></accessor></technique_common></source>
        <vertices id="verts"><input semantic="POSITION" source="#pos"/></vertices>
        """;

    /// <summary>A triangle in centimetres with Z up, with a material that has <paramref name="picture"/> as its colour.</summary>
    public static string Triangle(string picture) => Document($"""
          <asset><unit meter="0.01" name="centimeter"/><up_axis>Z_UP</up_axis></asset>
          <library_images><image id="img"><init_from>{picture}</init_from></image></library_images>
          <library_effects><effect id="fx"><profile_COMMON>
            <newparam sid="surf"><surface type="2D"><init_from>img</init_from></surface></newparam>
            <newparam sid="samp"><sampler2D><source>surf</source></sampler2D></newparam>
            <technique sid="common"><phong><diffuse><texture texture="samp" texcoord="UV"/></diffuse><shininess><float>50</float></shininess></phong></technique>
          </profile_COMMON></effect></library_effects>
          <library_materials><material id="mat" name="Paint"><instance_effect url="#fx"/></material></library_materials>
          <library_geometries><geometry id="geo" name="Tri"><mesh>
            {Positions}
            <source id="uv"><float_array id="uv-a" count="6">0 0 1 0 0 1</float_array><technique_common><accessor source="#uv-a" count="3" stride="2">
              <param name="S" type="float"/><param name="T" type="float"/></accessor></technique_common></source>
            <triangles material="m" count="1"><input semantic="VERTEX" source="#verts" offset="0"/><input semantic="TEXCOORD" source="#uv" offset="1" set="0"/><p>0 0 1 1 2 2</p></triangles>
          </mesh></geometry></library_geometries>
          <library_visual_scenes><visual_scene id="scene"><node id="thing" name="Thing">
            <instance_geometry url="#geo"><bind_material><technique_common><instance_material symbol="m" target="#mat"/></technique_common></bind_material></instance_geometry>
          </node></visual_scene></library_visual_scenes>
        """);

    /// <summary>A triangle skinned to two joints, the second a metre above the first, with a clip of one second that turns it.</summary>
    public static string SkinnedTwoJoints()
    {
        const string identity = "1 0 0 0 0 1 0 0 0 0 1 0 0 0 0 1";
        const string up = "1 0 0 0 0 1 0 1 0 0 1 0 0 0 0 1"; // rows, the translation last in each
        const string down = "1 0 0 0 0 1 0 -1 0 0 1 0 0 0 0 1";
        const string turned = "0 -1 0 0 1 0 0 1 0 0 1 0 0 0 0 1";
        return Document($"""
              <library_geometries><geometry id="geo"><mesh>
                <source id="pos"><float_array id="pos-a" count="9">0 0 0 1 0 0 0 2 0</float_array><technique_common><accessor source="#pos-a" count="3" stride="3">
                  <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/></accessor></technique_common></source>
                <vertices id="verts"><input semantic="POSITION" source="#pos"/></vertices>
                <triangles count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 1 2</p></triangles>
              </mesh></geometry></library_geometries>
              <library_controllers><controller id="ctl"><skin source="#geo">
                <bind_shape_matrix>{identity}</bind_shape_matrix>
                <source id="jn"><Name_array id="jn-a" count="2">Hip Knee</Name_array><technique_common><accessor source="#jn-a" count="2"><param name="JOINT" type="name"/></accessor></technique_common></source>
                <source id="ibm"><float_array id="ibm-a" count="32">{identity} {down}</float_array><technique_common><accessor source="#ibm-a" count="2" stride="16"><param name="TRANSFORM" type="float4x4"/></accessor></technique_common></source>
                <source id="wt"><float_array id="wt-a" count="1">1</float_array><technique_common><accessor source="#wt-a" count="1"><param name="WEIGHT" type="float"/></accessor></technique_common></source>
                <joints><input semantic="JOINT" source="#jn"/><input semantic="INV_BIND_MATRIX" source="#ibm"/></joints>
                <vertex_weights count="3"><input semantic="JOINT" source="#jn" offset="0"/><input semantic="WEIGHT" source="#wt" offset="1"/><vcount>1 1 1</vcount><v>0 0 0 0 1 0</v></vertex_weights>
              </skin></controller></library_controllers>
              <library_animations><animation id="bend" name="bend">
                <source id="time"><float_array id="time-a" count="2">0 1</float_array><technique_common><accessor source="#time-a" count="2"><param name="TIME" type="float"/></accessor></technique_common></source>
                <source id="pose"><float_array id="pose-a" count="32">{up} {turned}</float_array><technique_common><accessor source="#pose-a" count="2" stride="16"><param name="TRANSFORM" type="float4x4"/></accessor></technique_common></source>
                <source id="how"><Name_array id="how-a" count="2">LINEAR LINEAR</Name_array><technique_common><accessor source="#how-a" count="2"><param name="INTERPOLATION" type="name"/></accessor></technique_common></source>
                <sampler id="sam"><input semantic="INPUT" source="#time"/><input semantic="OUTPUT" source="#pose"/><input semantic="INTERPOLATION" source="#how"/></sampler>
                <channel source="#sam" target="Knee/transform"/>
              </animation></library_animations>
              <library_visual_scenes><visual_scene id="scene">
                <node id="Hip" sid="Hip" name="Hip" type="JOINT"><matrix sid="transform">{identity}</matrix>
                  <node id="Knee" sid="Knee" name="Knee" type="JOINT"><matrix sid="transform">{up}</matrix></node>
                </node>
                <node id="body" name="Body"><instance_controller url="#ctl"><skeleton>#Hip</skeleton></instance_controller></node>
              </visual_scene></library_visual_scenes>
            """);
    }

    /// <summary>A see-through, glowing, two-sided material, and an unlit one with the transparency of 0 that some exporters write.</summary>
    public static string TwoMaterials() => Document($"""
          <library_effects>
            <effect id="glass-fx"><profile_COMMON><technique sid="common"><lambert>
              <emission><color>1 0.5 0 1</color></emission><diffuse><color>0.2 0.4 0.6 1</color></diffuse>
              <transparent opaque="A_ONE"><color>1 1 1 1</color></transparent><transparency><float>0.5</float></transparency>
            </lambert></technique></profile_COMMON><extra><technique profile="GOOGLEEARTH"><double_sided>1</double_sided></technique></extra></effect>
            <effect id="sign-fx"><profile_COMMON><technique sid="common"><constant><emission><color>0 1 0 1</color></emission><transparency><float>0</float></transparency></constant></technique></profile_COMMON></effect>
          </library_effects>
          <library_materials><material id="glass" name="Glass"><instance_effect url="#glass-fx"/></material><material id="sign" name="Sign"><instance_effect url="#sign-fx"/></material></library_materials>
          <library_geometries><geometry id="geo"><mesh>
            {Positions}
            <triangles material="a" count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 1 2</p></triangles>
            <triangles material="b" count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 2 1</p></triangles>
          </mesh></geometry></library_geometries>
          <library_visual_scenes><visual_scene id="scene"><node id="n"><instance_geometry url="#geo"><bind_material><technique_common>
            <instance_material symbol="a" target="#glass"/><instance_material symbol="b" target="#sign"/>
          </technique_common></bind_material></instance_geometry></node></visual_scene></library_visual_scenes>
        """);

    public static string LShapedPolygon(string upAxis) => Document($"""
          <asset><up_axis>{upAxis}</up_axis></asset>
          <library_geometries><geometry id="geo"><mesh>
            <source id="pos"><float_array id="pos-a" count="18">0 0 0 0 2 0 0 2 1 0 1 1 0 1 2 0 0 2</float_array><technique_common><accessor source="#pos-a" count="6" stride="3">
              <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/></accessor></technique_common></source>
            <vertices id="verts"><input semantic="POSITION" source="#pos"/></vertices>
            <polylist count="1"><input semantic="VERTEX" source="#verts" offset="0"/><vcount>6</vcount><p>0 1 2 3 4 5</p></polylist>
          </mesh></geometry></library_geometries>
          <library_visual_scenes><visual_scene id="scene"><node id="n"><instance_geometry url="#geo"/></node></visual_scene></library_visual_scenes>
        """);

    /// <summary>A node of the library instanced twice, and turned by one full circle between two keys by a clip.</summary>
    public static string SpinningInstances() => Document($"""
          <library_geometries><geometry id="geo"><mesh>
            {Positions}
            <triangles count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 1 2</p></triangles>
          </mesh></geometry></library_geometries>
          <library_animations><animation id="a">
            <source id="time"><float_array id="time-a" count="2">0 2</float_array><technique_common><accessor source="#time-a" count="2"><param name="TIME" type="float"/></accessor></technique_common></source>
            <source id="angle"><float_array id="angle-a" count="2">0 360</float_array><technique_common><accessor source="#angle-a" count="2"><param name="ANGLE" type="float"/></accessor></technique_common></source>
            <sampler id="sam"><input semantic="INPUT" source="#time"/><input semantic="OUTPUT" source="#angle"/></sampler>
            <channel source="#sam" target="wheel/turn.ANGLE"/>
          </animation></library_animations>
          <library_animation_clips><animation_clip id="c" name="Spin"><instance_animation url="#a"/></animation_clip></library_animation_clips>
          <library_nodes><node id="wheel"><rotate sid="turn">0 1 0 0</rotate><instance_geometry url="#geo"/></node></library_nodes>
          <library_visual_scenes><visual_scene id="scene">
            <node id="left"><translate>-1 0 0</translate><instance_node url="#wheel"/></node>
            <node id="right"><translate>1 0 0</translate><instance_node url="#wheel"/></node>
          </visual_scene></library_visual_scenes>
        """);

    /// <summary>A square with a square hole, drawn as one outline that goes to the hole and back along a cut.</summary>
    public static string KeyholePolygon() => Document("""
          <library_geometries><geometry id="geo"><mesh>
            <source id="pos"><float_array id="pos-a" count="24">0 0 0 4 0 0 4 4 0 0 4 0 1 1 0 1 3 0 3 3 0 3 1 0</float_array><technique_common><accessor source="#pos-a" count="8" stride="3">
              <param name="X" type="float"/><param name="Y" type="float"/><param name="Z" type="float"/></accessor></technique_common></source>
            <vertices id="verts"><input semantic="POSITION" source="#pos"/></vertices>
            <polylist count="1"><input semantic="VERTEX" source="#verts" offset="0"/><vcount>10</vcount><p>0 1 2 3 0 4 5 6 7 4</p></polylist>
          </mesh></geometry></library_geometries>
          <library_visual_scenes><visual_scene id="scene"><node id="n"><instance_geometry url="#geo"/></node></visual_scene></library_visual_scenes>
        """);

    /// <summary>A node with one transform, named <c>part</c>, that a clip moves from the first of <paramref name="keys"/> to the second.</summary>
    public static string AnimatedTransform(string element, string sid, int stride, string keys) => Document($"""
          <library_geometries><geometry id="geo"><mesh>
            {Positions}
            <triangles count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 1 2</p></triangles>
          </mesh></geometry></library_geometries>
          <library_animations><animation id="a">
            <source id="time"><float_array id="time-a" count="2">0 1</float_array><technique_common><accessor source="#time-a" count="2"/></technique_common></source>
            <source id="values"><float_array id="values-a">{keys}</float_array><technique_common><accessor source="#values-a" count="2" stride="{stride}"/></technique_common></source>
            <sampler id="sam"><input semantic="INPUT" source="#time"/><input semantic="OUTPUT" source="#values"/></sampler>
            <channel source="#sam" target="part/{sid}"/>
          </animation></library_animations>
          <library_visual_scenes><visual_scene id="scene"><node id="part" name="Part">{element}<instance_geometry url="#geo"/></node></visual_scene></library_visual_scenes>
        """);

    /// <summary>One mesh shown by <paramref name="count"/> nodes.</summary>
    public static string Instanced(int count) => Document($"""
          <library_geometries><geometry id="geo"><mesh>
            {Positions}
            <triangles count="1"><input semantic="VERTEX" source="#verts" offset="0"/><p>0 1 2</p></triangles>
          </mesh></geometry></library_geometries>
          <library_visual_scenes><visual_scene id="scene">{Repeat("<node><instance_geometry url=\"#geo\"/></node>", count)}</visual_scene></library_visual_scenes>
        """);

    private static string Repeat(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    // Instances n1 twice, which instances n2 twice, and so on: `leaf` is in 2^levels places.
    private static string Doubled(int levels, string leaf) =>
        string.Concat(Enumerable.Range(0, levels).Select(i => string.Create(CultureInfo.InvariantCulture, $"<node id=\"n{i}\"><instance_node url=\"#n{i + 1}\"/><instance_node url=\"#n{i + 1}\"/></node>")))
        + string.Create(CultureInfo.InvariantCulture, $"<node id=\"n{levels}\">{leaf}</node>");

    private static string Source(string id, string numbers, int count, int stride) => string.Create(CultureInfo.InvariantCulture,
        $"<source id=\"{id}\"><float_array id=\"{id}-a\">{numbers}</float_array><technique_common><accessor source=\"#{id}-a\" count=\"{count}\" stride=\"{stride}\"/></technique_common></source>");

    /// <summary>Small files that would take gigabytes or hours to read: each uses one part of itself over and over.</summary>
    public static string Multiplied(string kind)
    {
        const string scene = "<library_visual_scenes><visual_scene id=\"scene\"><node id=\"top\"><instance_node url=\"#n0\"/></node></visual_scene></library_visual_scenes>";
        const string triangle = "<triangles count=\"1\"><input semantic=\"VERTEX\" source=\"#verts\" offset=\"0\"/><p>0 1 2</p></triangles>";
        string geometry = $"<library_geometries><geometry id=\"geo\"><mesh>{Positions}{triangle}</mesh></geometry></library_geometries>";
        switch (kind)
        {
            case "meshes in copied nodes":
                return Document($"{geometry}<library_nodes>{Doubled(15, Repeat("<instance_geometry url=\"#geo\"/>", 1000))}</library_nodes>{scene}");
            case "transforms in copied nodes":
                return Document($"<library_nodes>{Doubled(12, Repeat("<translate>0 0 0</translate>", 5000))}</library_nodes>{scene}");
            case "skins that share their positions":
                string positions = Source("many", Repeat("0 ", 100_000), 100_000, 1);
                string controllers = string.Concat(Enumerable.Range(0, 1000).Select(i => string.Create(CultureInfo.InvariantCulture,
                    $"<controller id=\"c{i}\"><skin source=\"#geo\"><joints><input semantic=\"JOINT\" source=\"#jn\"/><input semantic=\"INV_BIND_MATRIX\" source=\"#ibm\"/></joints>")
                    + "<vertex_weights count=\"0\"><input semantic=\"JOINT\" source=\"#jn\" offset=\"0\"/><input semantic=\"WEIGHT\" source=\"#many\" offset=\"1\"/><vcount/><v/></vertex_weights></skin></controller>"));
                string instances = string.Concat(Enumerable.Range(0, 1000).Select(i => string.Create(CultureInfo.InvariantCulture, $"<instance_controller url=\"#c{i}\"/>")));
                return Document($"""
                    <library_geometries><geometry id="geo"><mesh>{positions}<vertices id="verts"><input semantic="POSITION" source="#many"/></vertices>{triangle}</mesh></geometry></library_geometries>
                    <library_controllers><source id="jn"><Name_array id="jn-a">top</Name_array><technique_common><accessor source="#jn-a" count="1"/></technique_common></source>
                    {Source("ibm", "1 0 0 0 0 1 0 0 0 0 1 0 0 0 0 1", 1, 16)}{controllers}</library_controllers>
                    <library_visual_scenes><visual_scene id="scene"><node id="top" sid="top">{instances}</node></visual_scene></library_visual_scenes>
                    """);
            case "clips that name one animation":
                return Document($"""
                    <library_animations><animation id="a">{Repeat("<extra/>", 10_000)}</animation></library_animations>
                    <library_animation_clips><animation_clip id="c">{Repeat("<instance_animation url=\"#a\"/>", 10_000)}</animation_clip></library_animation_clips>
                    <library_visual_scenes><visual_scene id="scene"><node id="top"/></visual_scene></library_visual_scenes>
                    """);
            case "channels that share a sampler":
                return Document($"""
                    <library_animations><animation id="a">{Source("time", Repeat("0 ", 10_000), 10_000, 1)}
                    <sampler id="sam"><input semantic="INPUT" source="#time"/><input semantic="OUTPUT" source="#time"/></sampler>
                    {Repeat("<channel source=\"#sam\" target=\"top/t\"/>", 10_000)}</animation></library_animations>
                    <library_visual_scenes><visual_scene id="scene"><node id="top"/></visual_scene></library_visual_scenes>
                    """);
            case "polygon sizes read for every list":
                return Document($"""
                    <library_geometries><geometry id="geo"><mesh>{Positions}
                    <polylist count="10000"><input semantic="VERTEX" source="#verts" offset="0"/><vcount>{Repeat("0 ", 10_000)}</vcount>{Repeat("<p/>", 10_000)}</polylist>
                    </mesh></geometry></library_geometries>
                    <library_visual_scenes><visual_scene id="scene"><node id="top"><instance_geometry url="#geo"/></node></visual_scene></library_visual_scenes>
                    """);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }

    public static string Hostile(string kind)
    {
        const string scene = "<library_visual_scenes><visual_scene id=\"scene\"><node id=\"top\"><instance_node url=\"#n0\"/></node></visual_scene></library_visual_scenes>";
        switch (kind)
        {
            case "nodes that instance each other":
                return Document($"<library_nodes><node id=\"n0\"><instance_node url=\"#n1\"/></node><node id=\"n1\"><instance_node url=\"#n0\"/></node></library_nodes>{scene}");
            case "nodes that double at every level":
                string levels = string.Concat(Enumerable.Range(0, 40).Select(i => string.Create(CultureInfo.InvariantCulture, $"<node id=\"n{i}\"><instance_node url=\"#n{i + 1}\"/><instance_node url=\"#n{i + 1}\"/></node>")));
                return Document($"<library_nodes>{levels}<node id=\"n40\"/></library_nodes>{scene}");
            case "elements nested without end":
                var deep = new StringBuilder().Insert(0, "<node>", 200_000).Insert(200_000 * "<node>".Length, "</node>", 200_000);
                return Document($"<library_visual_scenes><visual_scene id=\"scene\">{deep}</visual_scene></library_visual_scenes>");
            case "controllers in a circle":
                return Document("<library_controllers><controller id=\"a\"><skin source=\"#b\"/></controller><controller id=\"b\"><skin source=\"#a\"/></controller></library_controllers>"
                    + "<library_visual_scenes><visual_scene id=\"scene\"><node id=\"top\"><instance_controller url=\"#a\"/></node></visual_scene></library_visual_scenes>");
            case "a document type with entities":
                return "<?xml version=\"1.0\"?><!DOCTYPE COLLADA [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;\">]><COLLADA>&b;</COLLADA>";
            case "effect parameters in a circle":
                return Triangle("gone.png")
                    .Replace("<init_from>img</init_from></surface>", "<init_from>samp</init_from></surface>", StringComparison.Ordinal);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
        }
    }
}
