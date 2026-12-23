using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Weft.Content;
using Weft.Content.Animation;
using Weft.Content.Assets;
using Weft.Content.Curves;
using Weft.Content.Data;
using Weft.Content.Import;
using Weft.Content.Localization;
using Weft.Content.Models;
using Weft.Content.PhysicsMaterials;
using Weft.Content.Xml;
using Weft.Core.Assets;
using Weft.Core.Logging;
using Weft.Core.Numerics;
using Weft.Ecs;
using Weft.Physics;
using Weft.Reflection;
using Weft.Scripting;

namespace Weft.Host;

/// <summary>
/// Asset identity for scripts, as the global <c>assets</c>: an asset is named by its path (<c>res://models/car.glb</c>), which people read, and has a UID (<c>uid://4k2m9x7q1w3ze</c>), which stays the same when
/// the file is renamed or moved. A reference is the text <c>path|uid://…</c>; a path alone and a <c>uid://…</c> alone are also references. <c>models.load</c> and the other loaders take a path or a <c>uid://</c> directly.
/// </summary>
[WeftClass(Name = "AssetLibrary")]
public sealed partial class AssetLibrary : EngineObject, ICurveSource
{
    private readonly AssetDatabase _assets;
    private readonly Func<SchemaSet?>? _schemas;

    /// <param name="assets">Which file has which UID, over the game's files.</param>
    /// <param name="schemas">Gives the schemas of the packages, which declare the types of data assets (asked at every <c>load_data</c>, so a reload of the definitions shows); none: <c>load_data</c> refuses everything.</param>
    public AssetLibrary(AssetDatabase assets, Func<SchemaSet?>? schemas = null)
    {
        _assets = assets;
        _schemas = schemas;
    }

    /// <summary>
    /// The file a path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) means, as a path: the path itself when that file exists, otherwise the file that has the UID, otherwise nil. A UID found
    /// this way for a path that no longer leads anywhere means the file was moved.
    /// </summary>
    /// <param name="text">A path, a <c>uid://</c> or a reference.</param>
    [Method]
    public string? Resolve(string text)
    {
        if (!AssetRef.TryParse(text, out AssetRef reference))
        {
            throw new ValueException($"'{text}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        return reference.IsEmpty ? null : _assets.Resolve(reference);
    }

    /// <summary>The UID of the asset at <paramref name="path"/> as <c>uid://…</c>, or nil when the file does not exist or has none (an asset gets its UID when the project is imported).</summary>
    /// <param name="path">The path of the asset.</param>
    [Method]
    public string? UidOf(string path) => _assets.UidOf(path) is { IsNone: false } uid ? uid.ToString() : null;

    /// <summary>The reference to the asset at <paramref name="path"/>, <c>path|uid://…</c>, or just the path when it has no UID: what to store where a script keeps a model or a picture across runs.</summary>
    /// <param name="path">The path of the asset.</param>
    [Method]
    public string RefOf(string path) => _assets.RefOf(path).ToString();

    /// <summary>
    /// A typed data asset (<c>.wdat</c>) as a new table: the record its type's schema describes, with numbers as numbers, booleans, strings, <c>vector</c>s for <c>vector3</c> fields, lists (a child element that may
    /// repeat) and tables for the nested records, and the defaults of what the file leaves out. A field of the schema type <c>assetref</c> is the reference as a string, which <c>assets:resolve</c> and the loaders take.
    /// Raises an error when the file does not exist, is not a data asset, or does not match its type's schema (the message names the file and line); wrap the call in <c>pcall</c> to handle it.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a <c>.wdat</c> file.</param>
    [Method]
    public ScriptTable LoadData(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _assets.Resolve(parsed) ?? throw new ValueException($"the data asset {reference} does not exist");
        if (!AssetFormats.Data.Matches(path))
        {
            throw new ValueException($"{path} is not a data asset: its name ends in {AssetFormats.Data.Extension}");
        }

        try
        {
            return Table(DataAsset.Load(_assets.Files, path, _schemas?.Invoke()).Value);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }
    }

    /// <summary>
    /// The curve of a <c>.wcur</c> asset, for <c>assets:load_curve(reference)</c>, which returns it as a <c>Curve</c> object (<c>curve:evaluate(t)</c>; <c>tween</c> takes one as its <c>ease</c> option). The file
    /// is read again at each call, so a curve that was edited shows the next time it is loaded; a script that wants a curve often keeps the object.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a <c>.wcur</c> file.</param>
    /// <exception cref="ValueException">The reference is not valid, names no file or one that is not a curve, or the document breaks a rule of the format.</exception>
    public Curve LoadCurve(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _assets.Resolve(parsed) ?? throw new ValueException($"the curve asset {reference} does not exist");
        if (!AssetFormats.Curve.Matches(path))
        {
            throw new ValueException($"{path} is not a curve asset: its name ends in {AssetFormats.Curve.Extension}");
        }

        try
        {
            return CurveAsset.Load(_assets.Files, path).Curve;
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }
    }

    /// <summary>
    /// A string table (<c>.wloc</c>) as a new table of its texts: each id is the key and its text the value, as the file writes it (the placeholders, <c>{name}</c>, are still in it; filling them in is the job of
    /// the code that shows the text). An entry with plural forms has its <c>other</c> form as its text here. The table is the one file, as it is: tables of the same language from other packages are not merged in
    /// (that is for the game's own text lookup). Raises an error when the file does not exist, is not a <c>.wloc</c>, or breaks a rule of the format (the message names the file and line); wrap the call in <c>pcall</c>
    /// to handle it.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a <c>.wloc</c> file.</param>
    [Method]
    public ScriptTable LoadStrings(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _assets.Resolve(parsed) ?? throw new ValueException($"the string table {reference} does not exist");
        if (!AssetFormats.Strings.Matches(path))
        {
            throw new ValueException($"{path} is not a string table: its name ends in {AssetFormats.Strings.Extension}");
        }

        StringTable strings;
        try
        {
            strings = StringTable.Load(_assets.Files, path);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }

        var table = new ScriptRecord();
        foreach (StringEntry entry in strings.Entries)
        {
            table.With(entry.Id, Value.String(entry.Text));
        }

        return table;
    }

    /// <summary>
    /// A physics material from a <c>.wphy</c> asset, for <c>assets:load_physics_material(reference)</c>: the friction, restitution, density and surface name of the document with its parents laid under it. Give it to a
    /// <c>BodyDesc</c> as <c>desc.material</c> and the bodies made from the description take its values (a value the description sets itself wins). The file and its parents are read again at each call, so a material
    /// that was edited shows the next time it is loaded; bodies that already exist keep what they were made with. Raises an error when the file does not exist, is not a <c>.wphy</c>, or breaks a rule of the format
    /// (the message names the file); wrap the call in <c>pcall</c> to handle it.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a <c>.wphy</c> file.</param>
    [Method]
    public PhysicsMaterial LoadPhysicsMaterial(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _assets.Resolve(parsed) ?? throw new ValueException($"the physics material {reference} does not exist");
        if (!AssetFormats.PhysicsMaterial.Matches(path))
        {
            throw new ValueException($"{path} is not a physics material: its name ends in {AssetFormats.PhysicsMaterial.Extension}");
        }

        try
        {
            ResolvedPhysicsMaterial resolved = PhysicsMaterialAsset.Load(_assets.Files, path).Resolve(_assets, path);
            return new PhysicsMaterial(resolved.Friction, resolved.Restitution, resolved.Density, resolved.Surface);
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }
    }

    /// <summary>
    /// The physics shape of a model, for <c>assets:load_physics_shape(reference)</c>: the collision shape the model was imported with (its <c>&lt;Collision kind="…"/&gt;</c> setting in its <c>.wimp</c> file) as a
    /// <c>PhysicsShape</c> to give to a <c>BodyDesc</c>. <c>box</c> and <c>convex_hull</c> are one convex shape, <c>decomposed</c> is several convex hulls in one shape (the one for a dynamic body of a concave model), and
    /// <c>mesh</c> is the triangles themselves, for static and kinematic bodies only (<c>physics:add_body</c> refuses it for a dynamic one). The shape is in the model's own space, so it lines up with the model drawn at the same
    /// transform. The same model gives the same shape object every time: a hundred crates share one. A model imported again shows after the game reloads. Raises an error when the model does not exist, was not imported, or
    /// was imported without a collision setting (the message says how to give it one); wrap the call in <c>pcall</c> to handle it.
    /// </summary>
    /// <param name="reference">A path, a <c>uid://</c> or a reference (<c>path|uid://…</c>) to a model (<c>.glb</c>, <c>.gltf</c>).</param>
    [Method]
    public PhysicsShape LoadPhysicsShape(string reference)
    {
        if (!AssetRef.TryParse(reference, out AssetRef parsed) || parsed.IsEmpty)
        {
            throw new ValueException($"'{reference}' is not an asset reference: expected a path, a uid:// or path|uid://");
        }

        string path = _assets.Resolve(parsed) ?? throw new ValueException($"the model {reference} does not exist");
        if (_shapes.TryGetValue(path, out PhysicsShape? cached) && !cached.IsDestroyed)
        {
            return cached;
        }

        try
        {
            ModelCollision collision = new ContentLoader(_assets.Files).LoadModelCollision(path);
            if (collision.Kind == CollisionKind.None)
            {
                throw new ValueException($"the model {path} has no collision shape: add <Collision kind=\"box\"/> (or \"convex_hull\", \"decomposed\", \"mesh\") to {path}.wimp and import it again");
            }

            PhysicsShape shape = ModelPhysics.CreateShape(collision);
            shape.Adopt(); // the library keeps it for the next crate: a script letting go of it must not destroy it
            _shapes[path] = shape;
            return shape;
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException)
        {
            throw new ValueException(e.Message);
        }
    }

    /// <summary>
    /// The ragdoll a model was imported with (its <c>&lt;Ragdoll/&gt;</c> setting) as the parts the physics world makes bodies of, with each joint's bind pose from <paramref name="skin"/>; null when the model has none or cannot be read.
    /// The same model gives the same template every time.
    /// </summary>
    /// <param name="path">The model's path.</param>
    /// <param name="skin">The first skin of the model: its joints are what the parts name.</param>
    internal RagdollTemplate? LoadRagdollTemplate(string path, SkinData skin)
    {
        if (_ragdolls.TryGetValue(path, out RagdollTemplate? cached))
        {
            return cached;
        }

        RagdollTemplate? template = null;
        try
        {
            ModelRagdoll ragdoll = new ContentLoader(_assets.Files).LoadModelRagdoll(path);
            if (!ragdoll.IsEmpty)
            {
                template = ModelPhysics.CreateRagdoll(ragdoll, skin);
            }
        }
        catch (Exception e) when (e is ContentException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warn("Physics", $"the ragdoll of the model {path} is not used: {e.Message}");
        }

        _ragdolls[path] = template;
        return template;
    }

    private readonly Dictionary<string, RagdollTemplate?> _ragdolls = new(StringComparer.Ordinal);

    /// <summary>The shapes <see cref="LoadPhysicsShape"/> made, by the path of their model.</summary>
    private readonly Dictionary<string, PhysicsShape> _shapes = new(StringComparer.Ordinal);

    /// <summary>The paths of the physics materials that colliders named in this run: a collider's material number is the place of its path here, plus one.</summary>
    private readonly List<string> _physicsMaterialPaths = [];

    /// <summary>The file of the physics material that the number <paramref name="handle"/> names (<c>Collider.Material</c>), or null for 0 and a number nobody was given.</summary>
    internal string? PhysicsMaterialPath(uint handle) => handle != 0 && handle <= _physicsMaterialPaths.Count ? _physicsMaterialPaths[(int)handle - 1] : null;

    /// <summary>The number of the physics material at <paramref name="path"/> in this run, giving it one the first time.</summary>
    internal uint PhysicsMaterialHandle(string path)
    {
        int index = _physicsMaterialPaths.IndexOf(path);
        if (index < 0)
        {
            _physicsMaterialPaths.Add(path);
            index = _physicsMaterialPaths.Count - 1;
        }

        return (uint)index + 1;
    }

    /// <summary>
    /// Makes <paramref name="world"/> save and load the <c>physicsmaterial</c> fields of its components (<c>Collider.Material</c>) as the path and UID of a <c>.wphy</c> file, which is what a scene holds; a number
    /// is only this run's. Every world that shows or edits a scene of this session needs it, so that one number means one file in all of them.
    /// </summary>
    internal void RegisterPhysicsMaterialType(World world)
    {
        world.RegisterAssetType(
            "physicsmaterial",
            handle => PhysicsMaterialPath(handle) is { } path ? _assets.RefOf(path) : null,
            reference => _assets.Resolve(reference) is { } path && AssetFormats.PhysicsMaterial.Matches(path) ? PhysicsMaterialHandle(path) : 0);
    }

    protected override void OnDestroyed()
    {
        foreach (PhysicsShape shape in _shapes.Values)
        {
            shape.Destroy();
        }

        _shapes.Clear();
    }

    private static ScriptRecord Table(DefRecord record)
    {
        var table = new ScriptRecord();
        foreach (KeyValuePair<string, DefValue> member in record.Members)
        {
            table.With(member.Key, ToValue(member.Value));
        }

        return table;
    }

    private static Value ToValue(DefValue value) => value switch
    {
        DefText text => Value.String(text.Value),
        DefNumber number => Value.Float(number.Value),
        DefBool flag => Value.Bool(flag.Value),
        DefVector vector => Value.Vector(new Vector3((float)vector.X, (float)vector.Y, (float)vector.Z)),
        DefList list => Value.List([.. list.Items.Select(ToValue)]),
        DefRecord record => Value.Table(Table(record)),
        _ => default,
    };
}
