# Backlog

Planned features and research spikes for Inspect Export.

---

## Up Next

### 1. In-Game All-Items Browser & Exporter
A hotkey-triggered in-game popup window for finding, previewing, and exporting any Tarkov item—including items that are banned from the Flea Market, quest-only, boss/event-only, unexamined, or added by custom SPT mods—without needing to own them in your stash.

- **Search & filter:** Search across `EFT.ItemFactory.ItemTemplates` by localized name, short name, handbook category, or MongoId template ID.
- **Previews:** Display native 2D item icons (`ItemViewFactory.LoadItemIcon`) and open Tarkov's real 3D Inspect window (`ItemUiContext.Instance.Inspect`) on demand.
- **Export flow:** Reuse the existing `EXPORT` button inside the native Inspect window and evaluate an optional direct one-click `EXPORT GLB` path from the browser popup.
- **Constraints:** Strictly client-side, read-only (never mutates stash, profile, or flea state), IL2CPP-safe, and compatible with `UIFixes` and `F12` Configuration Manager keybinds.

---

## Future R&D

### 2. In-Raid World Prop & Foliage Picker / Inspector
An offline-raid picker for selecting and exporting world scenery—such as shrubbery/foliage and smaller map infrastructure (fences, crates, lampposts, signs, sandbags)—directly from loaded maps.

- **Workflow:** Walk or freecam to a prop in an offline raid, press a hotkey to raycast-select the object, step up/down its transform hierarchy to frame the whole prop, and export to `.glb`.
- **Key technical hurdles to prototype first:**
  1. **Scene asset mesh reading:** Map geometry lives in compiled Unity scene archives (`EscapeFromTarkov_Data/sharedassets*.assets` + `.resS`) rather than standalone `.bundle` files; requires scene-asset parsing or GPU mesh readback for non-readable meshes.
  2. **Static batching & instanced foliage:** Unity statically batches many world props into combined chunks and renders some vegetation via Terrain/GPU instancing; needs clean filtering or unbatching so individual props export cleanly.
  3. **Foliage & environment shaders:** Shrubbery uses alpha-cutout, double-sided leaf cards, and vertex tinting rather than weapon PBR shaders; `TextureExtractor` will need dedicated foliage material conversion rules.
