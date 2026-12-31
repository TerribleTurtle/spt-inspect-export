# Changelog

All notable changes to Inspect Export are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.3.0] - 2026-12-31

Eliminates Blender sidebar hover and viewport-drag frame drops, adds LZMA1 bundle decoding and export profiles for Unity/Blender workflows, and hardens optics, sockets, and material controls.

### SPT 5.0 Client Mod
- Added an `F12` `Export / Export Profile` setting supporting `BlenderStudio` (default, centered origin with `originOffset`, flattened boilerplate wrappers, grouped sub-parts, uniform-black vertex color stripping) and `PreserveUnityLayout` (keeps Unity `(0,0,0)` mounting pivot, raw hierarchy, and vertex colors).
- Added native LZMA1 decompression (`LzmaDecoder`), per-bundle fault isolation, SPT 5.0 mod bundle path discovery, and partial-failure toast/log diagnostics when reading custom or compressed `.bundle` archives.
- Improved physical optics, reticle/lens classification, non-`mod_*` slot handling, and custom shader material/texture extraction fidelity.
- Resolved Windows Downloads path via Known Folder (`SHGetKnownFolderPath`) so redirected Downloads folders work automatically.

### Companion Blender Extension (4.2+ / 5.3+)
- Fixed severe viewport FPS drops when hovering the Inspect Export sidebar or moving any object in the scene while the sidebar is visible: replaced `O(K * N)` `Object.children` walks with single-pass parent maps, cached scene roots, subtrees, category objects, materials, and empty sockets across transform/pose updates, and replaced linear `view_layer.objects` / `bpy.data.objects.get` redraw lookups.
- Improved EEVEE raytraced glass setup on import and in the `1080p EEVEE` preset, smart `COLOR_0` vertex-color stripping (preserving non-black custom vertex colors), and live slider synchronization for `Detail Sharpness` and linked-alpha `Glass Opacity`.
- Hardened `MESH`-typed `mod_*` socket handling across explode, detach, recursive child cloning, and snap picker validation, plus `H`-key ViewLayer visibility recovery and non-destructive Cycles GPU device detection.
- Added Windows Known Folder detection for the default export directory preference.

## [0.2.0] - 2026-12-30

Replaces the blocking export freeze with a non-blocking background pipeline and parallel texture encoding, cutting heavy weapon stalls from 5-10 seconds down to a brief ~0.3-0.6s hitch with 100% lossless Blender parity.

### SPT 5.0 Client Mod
- Split export into a short Unity main-thread snapshot pass and a background worker pass for `.bundle` parsing, parallel PNG encoding, `.glb` assembly, and atomic file writes, allowing you to close the Inspect window immediately after clicking `EXPORT`.
- Added thread-safe main-thread toast dispatch (`MainThreadDispatcher`), a re-entry lock to prevent overlapping exports, and per-export scratch `Texture2D` reuse during GPU readback.
- Optimized PNG encoding with single-stream scanline packing and parallel workers across CPU cores, cutting total export times 4x-5x while keeping output pixel-for-pixel identical.
- Added an `F12` Configuration Manager setting (`Export / Texture Compression`) with `Compact` (default, smallest `.glb` files) and `Fast` (lowest background CPU time) lossless presets.

### Companion Blender Extension (4.2+ / 5.3+)
- Bumped extension version to `0.2.0` to stay aligned with the SPT client mod package (fully compatible with all `0.1.x` and `0.2.0` `.glb` exports).

## [0.1.1] - 2026-12-30

Fixes blacked-out textures on weapons whose game meshes include black vertex colors (such as the Howa Type 20).

### SPT 5.0 Client Mod
- Stripped Unity vertex colors (`COLOR_0`) from Blender-ready `.glb` exports so game meshes with black `(0, 0, 0)` vertex color streams no longer darken base color textures in Blender or other glTF 2.0 viewers.
- Updated the `[BepInPlugin]` display name to `TerribleTurtle-InspectExport`.

### Companion Blender Extension (4.2+ / 5.3+)
- Added automatic cleanup on `.glb` import that bypasses glTF `Attribute -> Mix (Multiply)` vertex-color nodes on `Principled BSDF.Base Color`, fixing already-exported `0.1.0` `.glb` files without manual shader edits.

## [0.1.0] - 2026-12-30

Initial public release of the SPT 5.0 client exporter and companion Blender (4.2+ / 5.3+) studio extension.

### SPT 5.0 Client Mod
- Added native `EXPORT` button in the Inspect window caption bar with dynamic sibling layout tracking (compatible with `UIFixes`).
- Added `EXPORT GLB` button alongside `BACK` on the Edit Preset and Weapon Modding screens.
- Added hybrid live-preview and local `.bundle` LOD0 mesh export supporting vanilla SPT 5.0 items and custom modded weapons, attachments, and posed `SkinnedMeshRenderer` gear.
- Added automated hierarchy cleanup that groups attachment sub-parts under each primary part, keeps base weapon internals separate for exploded views, filters shadow-only and non-physical flashlight/laser helper meshes, and preserves occupied and empty `mod_*` sockets.
- Added GPU texture capture, normal-map channel decoding, Principled BSDF and glass material conversion, and self-contained `.glb` packaging with embedded PNG textures and `extras.inspectExport` metadata (`schemaVersion: 1`).
- Added `F12` BepInEx Configuration Manager settings for export directory, empty socket inclusion, and file overwrite behavior.

### Companion Blender Extension (4.2+ / 5.3+)
- Added the Item & Import sidebar panel and File -> Import -> Inspect Export (.glb) menu entry with export folder scanning, one-click Import Latest, per-item Collections, multi-item switching, and a viewport shading quick bar.
- Added the Explode & Visibility panel with a non-destructive per-item Explode slider (persisted across `.blend` reloads) and category toggles for Internals, Attachments, Glass, and Reticles.
- Added the Studio & Materials panel with an idempotent 3-point softbox lighting rig, camera-aligned cyclorama backdrop, analytical Frame Camera, 4K Cycles and 1080p EEVEE (portable across Blender 4.2-4.5 and 5.x) render presets, and reversible whole-weapon or per-part sliders for Roughness, Sharpness, Glass Clarity, and Glass Opacity.
- Added the Sockets & Kitbash panel with live socket occupancy tracking, Show/Hide Sockets, safe Detach (with mesh-socket protection and optional clone), and Snap Attachment with cycle protection and optional occupant swap.
