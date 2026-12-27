# Localization

Weft stores localized strings in `.wloc` XML tables (`StringTable` / `StringTables`) and exposes runtime lookup to Luau scripts via the `loc` global (`LocalizationLibrary`).

## Runtime API (`loc`)

- `loc.language`: active language tag (e.g. `"en"`, `"fr-CA"`). Setting it emits `loc.language_changed(language)`.
- `loc:tr(id)`: looks up `id` along the fallback chain (`fr-CA` -> `fr` -> default language), returning `id` if missing.
- `loc:tr_plural(id, count)`: selects the CLDR plural category (`zero`, `one`, `two`, `few`, `many`, `other`) of the number in the language the text was found in, and formats `{count}`. An entry without that form shows its `other` form.
- `loc:tr_format(id, key, value)`: formats `{key}` with `value` (escaped braces `{{` / `}}` are preserved as `{` / `}`).
- `loc:has(id)`, `loc:language_count()`, `loc:language_at(index)`.
