# Changelog

All notable changes to Inspect Export are documented in this file.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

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
