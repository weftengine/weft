# Definitions and schemas

Game data—items, vehicles, recipes, crops—is authored as XML **definitions** validated against XSD **schemas**. Packages load in dependency order (base game first, then mods), allowing mods to add, patch, or remove definitions while surfacing file-and-line diagnostics for any mistake.

## Definitions

A definition is an XML element with an `id` attribute; its element name is its **type**. A file contains either a single root definition or a wrapper element listing multiple definitions. Within each package content folder, `.xml` files load sorted by filename, then subfolders recursively.

```xml
<!-- mod://base/data/crates.xml -->
<Crates>
  <Crate id="wooden" weight="12.5">
    <Tag>fragile</Tag>
    <Tag>stackable</Tag>
  </Crate>
  <Crate id="steel" weight="80"/>
</Crates>
```

### Overriding, patching, and removing

| Syntax in a later file | Behavior |
| --- | --- |
| `<Crate id="x" …/>` | **Replaces** the existing definition in place (logs a warning naming both files). |
| `<Crate id="x" patch="true" …/>` | **Patches** the definition: merges attributes, replaces text, and merges/adds/removes child elements. |
| `<Crate id="x" remove="true"/>` | **Removes** the definition. |

**Patch merge rules:** Children match existing children by name + `id`, or by name + ordinal position when un-id'd (the 2nd `<Tag>` in a patch targets the 2nd `<Tag>` even if the 1st had `remove="true"`). Unmatched children append at the end (or use `append="true"`). `patch`, `remove`, and `append` attributes are stripped after merging. Patching or removing a missing `id` logs a warning and does nothing.

```xml
<Crate id="wooden" patch="true" weight="14">
  <Tag remove="true"/>
  <Tag append="true">reinforced</Tag>
</Crate>
```

**Validation problems:** Schema violations, malformed XML, and definitions missing `id` are reported as **errors** (definitions still load with fallback text values so one mistake does not crash the game); replacements, no-op patches, and untyped definitions are **warnings**. Every diagnostic records file, line, path, and message.

## Schemas (`.xsd`)

Packages provide `.xsd` schemas (supporting `xs:include` relative to the schema file, no XML namespaces). Unsupported XSD features report an explicit error rather than silently skipping checks.

- **Supported structure:** `element` (`ref`, `minOccurs`, `maxOccurs`), `attribute` (`type`, `default`, `fixed`, `use`), `complexType` (`sequence`, `choice`, `all`, `group`, `attributeGroup`, `complexContent`/`simpleContent` extensions, `any`, `anyAttribute`), `simpleType` restrictions (`enumeration`, numeric bounds, `pattern`, length facets, `list`), and `annotation` (`documentation`, `appinfo`). Limits: 4000 elements and attributes in a type, 1000 elements filled in by `defaults`, and 5 s for all slow `pattern` checks together.
- **Built-in types:** `string`, `token`, `ID`, `date`, `boolean`, `decimal`, `float`, `double`, ranged integers (`int`, `long`, `byte`, `unsignedByte`, `positiveInteger`, …), plus engine types **`vector3`** (`"1 2.5 -3"` or `"1, 2.5, -3"`, decoded as a Luau `vector`) and **`assetref`** (path, `uid://…`, or `path|uid://…`; see [Assets](assets.md)).
- **Unordered children:** Child element order is never enforced; only occurrence counts are validated.

### Decoding rules and `appinfo` conventions

- Complex types decode into tables of typed attributes (with schema defaults applied) and child fields (`{ id = "wooden", weight = 12.5, Tag = { "fragile", "stackable" } }`). Repeatable children decode as lists; wrapper elements containing a single repeatable child unwrap directly into that list. All numbers decode as IEEE doubles (exact integers up to $2^{53}$).
- `simpleContent` decodes as `{ value = ..., <attrs> }` (or just the value if no attributes exist).
- **`xs:annotation/xs:appinfo` tags:**
  - `map`: decodes `<entry key="wheat" value="2.5"/>` containers into keyed tables (`{ wheat = 2.5 }`; duplicate keys error).
  - `defaults`: populates omitted optional child elements with their defaults (and omitted lists as `{}`). An element cannot fill in another of its own type this way: the tree would have no end.
- **Open elements (`xs:any`):** Allows mods to attach new child types. If a global element named `<openElement>.<child>` exists in any schema (e.g., `components.motor`), the child validates against it; otherwise it decodes generically.

## Single-record data assets (`.wdat`)

Use `.wdat` instead of definitions when a record is a standalone asset referenced by UID (e.g., an enemy config pointed to by a scene). Its root element matches a global schema type, requires no `id`, is never patched, and loads via `assets:load_data(ref)` ([File formats](formats.md#implemented-formats)).

## From Luau

Definition tables returned by `defs` are **deeply read-only** and shared across scripts (copy before mutating).

```lua
local crate = defs.get("Crate", "wooden") -- read-only table or nil
for _, c in defs.all("Crate") do print(c.id) end
local types = defs.types()                -- e.g., { "Barrel", "Crate" }

for _, s in defs.sources("Crate", "wooden") do
	print(s.package, s.path, s.line, s.role) -- "definition" | "replacement" | "patch"
end
for _, p in defs.problems() do
	print(p.severity, p.file, p.line, p.message)
end

-- Low-level XML (max 128 nesting depth)
local node = xml.decode('<Crate id="a"><Tag>x</Tag></Crate>') -- { name, attrs, order, children, text, line }
local text = xml.encode(node)
local file, err = xml.load("mod://core/data/crates.xml")      -- works on both plain & cooked XML
```

## Cooked definitions

Packing with `--cooked` ([Packs](../packages/packs.md)) compiles base-package definition `.xml` files into binary [cooked XML](import.md#cooking) at their original paths (preserving line numbers for diagnostics; `mod.wmod` and `.xsd` remain text, and mod files are never cooked so mods can still patch cooked base definitions). Always use `defs` or `xml.load`—not `fs.read_text` + `xml.decode`—to read XML files that may be cooked.
