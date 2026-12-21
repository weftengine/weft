# Editor extensions

The editor is a CoreCLR program that a C# extension can add to. Games define their components in Luau and get the editor's default widgets for them; the one place a custom drawer can live is the editor itself. The editor from a user's side is in [The editor](../../manual/editor/index.md).

## Custom inspectors

An editor extension (C# only: the editor is the one place a drawer can live; games define components in scripts and get the defaults) registers drawers on `InspectorDrawers` before the inspector first draws:

```csharp
// One field: a drawer gets the field, its bytes (write the new value back into them and return true), whether the selected entities disagree, and the widgets.
InspectorDrawers.RegisterField("Health", "Current", (in FieldEdit edit) =>
{
    int current = MemoryMarshal.Read<int>(edit.Bytes);
    var value = new double[] { current };
    if (!edit.Ui.Drag(edit.Label, value, 1, 0, 100, "%.0f", edit.Mixed))
    {
        return false;
    }

    int next = (int)value[0];
    MemoryMarshal.Write(edit.Bytes, in next);
    return true;
});

InspectorDrawers.RegisterAssetType("texture", (in FieldEdit edit) => BuiltInDrawers.AssetReference(in edit));   // every AssetRef field of that asset type
InspectorDrawers.RegisterComponent("Health", (in ComponentEdit edit) => false);                          // the whole component, in place of its fields
```

`FieldEdit.Ui` is an `IInspectorUi`: the widgets (drag fields, checkbox, combo, colour, entity reference, asset reference) with the mixed flag, which `ImGuiInspectorUi` draws with ImGui and the tests answer with a fake, so a drawer is tested with no window. The built-in drawers
(`BuiltInDrawers.Numbers`, `EntityReference`, `AssetReference`, `Enum`, `Color`) are public, to call for part of a field. `FieldEdit.Entity` is the active entity, for a drawer that looks something up in the world. A package or an extension that adds a kind of asset registers it with `AssetKinds.Register("prefab", [".wprf"], "Prefab")` (in `Weft.Host.Editing`): its files are then listed
for every field of that asset type, which gets the picker unless a drawer is registered for it. A component drawer gets the whole value and a mixed flag for each field; only the fields whose bytes it changed are written to the selected entities.

A class of objects (see [Engine objects](../../manual/editor/play-and-project.md#engine-objects)) has its own hook, `RegisterClass`. The drawer gets the object, its class, the widgets and the inspector that is drawing it; `edit.DrawProperties()` draws the default look, so a
drawer can add its own widgets before or after it, or draw something else altogether. A drawer registered for a class also draws its subclasses, unless they have one of their own:

```csharp
InspectorDrawers.RegisterClass("PhysicsWorld", (in ObjectEdit edit) =>
{
    edit.Ui.Text("Bodies in this world: see the Physics shapes in the Debug menu.");
    return edit.DrawProperties();                                              // the usual list of properties after it
});

InspectorDrawers.RegisterMultiline("Note", "text");                             // the string property `text` of the class `Note` gets a box of several lines
```

A write that a custom drawer makes goes through `edit.Inspector.SetProperty(target, property, before, after, path)`, which makes it one undo step of the window's history and reports a setter that refuses.
