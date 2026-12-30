# Inspect Export

Client-side SPT 5.0 BepInEx mod and companion Blender 4.2+/5.3+ Extension for exporting and inspecting 3D items as self-contained `.glb` files.

## SPT 5.0 Exporter Features

- **Target environment:** SPT 5.0 (`net10.0`, `BepInEx.Unity.IL2CPP`, EFT `1.3.5.1`, Unity `6000.5.7f1`) and Blender `4.2+` / `5.3+`.
- **In-game export buttons:**
  - **Inspect window:** `EXPORT` button in the caption bar (positioned dynamically to the left of sibling buttons, including `UIFixes` resize/snap buttons, with zero overlap).
  - **Edit Preset & Weapon Modding screens:** `EXPORT GLB` button beside `BACK`.
- **Geometry & hierarchy:** Hybrid live preview + pure C# Unity `6000.5.7f1` `.bundle` mesh reader (supports vanilla and custom SPT mods), forces LOD0, skips `ShadowsOnly` and non-physical flashlight/laser VFX helper renderers, bakes `SkinnedMeshRenderer` gear to posed meshes, collapses Tarkov boilerplate wrappers, parents attachment sub-parts under each mod's primary mesh (keeping base weapon internals separate for exploded views), centers the root AABB at `(0, 0, 0)`, converts Unity coordinates/UVs to glTF right-handed (`mirror-X`, `v' = 1 - v`), and preserves both occupied and empty `mod_*` attachment sockets with exact pairwise relative transforms.
- **Textures & materials:** Captures GPU textures via format-aware `RenderTexture` blits, unpacks DXT5nm/BC5/BC7-swizzled normal maps, maps EFT specular/gloss/tint shaders into Blender Principled BSDF (`KHR_materials_specular`, Blinn-Phong-to-GGX roughness, clean glass/optic `KHR_materials_transmission` + `KHR_materials_ior`), and embeds lossless RGB24/RGBA8 PNGs directly inside each `.glb`.
- **Metadata contract:** Stores item, slot (`slotId`, `slotPath`, `occupied`), and EFT shader metadata in root/node/material `extras.inspectExport` (`schemaVersion: 1`) using Blender-safe homogeneous arrays.

## Companion Blender Extension (`4.2+` / `5.3+`)

- **Item & Quick Importer:** Scans `Downloads\InspectExport` in the `3D View -> N-panel -> Inspect Export` sidebar (and **File -> Import -> Inspect Export (.glb)**), supports one-click **Import Latest** / **Import Selected** / **Browse...**, auto-creates per-item Collections, styles `EMPTY` `mod_*` sockets cleanly (`PLAIN_AXES`, `0.015m`, hidden by default) without hiding `MESH` sockets, and keeps your weapon active with **Select Weapon**, **Center View**, a multi-item dropdown, and a **Solid / Mat / Render / Camera** quick bar.
- **Exploded View & Part Visibility:** Per-item non-destructive **Explode** slider (`0.0..1.0`) persisting rest snapshots across `.blend` reloads (accurate under rotated `mod_*` parents) plus deterministic toggles for **Internals** (bolt, carrier, trigger pack), **Attachments**, **Glass**, and **Reticles**.
- **Studio Lookdev & Reversible Materials:** Idempotent `InspectExport_Studio` 3-point softbox lighting, camera-aligned non-selectable cyclorama backdrop, analytical **Frame Camera**, one-click **4K Cycles** (auto-GPU, 128 adaptive denoised samples, sharp filter, AgX) / **1080p EEVEE** presets + **Render Image (F12)**, and **Whole Weapon / Selected Part** sliders for **Roughness**, **Detail Sharpness** (Normal Map strength), **Glass Clarity**, and **Glass Opacity** (automatically isolating shared materials per object in Selected Part mode) with per-slider and full **Reset All Materials**.
- **Socket Browser & Kitbash Snapping:** Collapsible panel listing all `mod_*` sockets with live hierarchy-derived occupancy and slot paths, **Show/Hide Sockets**, safe **Detach** (prefab wrapper walk, explode auto-reset, `MESH`-socket protection + optional clone), and **Snap to Socket** (cycle guard, Collection sync, optional occupant swap).

## Install & Usage

### SPT 5.0 Mod
1. Download or build `InspectExport-<Version>-spt5.0.zip` and extract it into your SPT 5.0 root folder (so the DLLs land in `BepInEx\plugins\InspectExport\`).
2. Launch SPT 5.0 and open any **Inspect**, **Edit Preset**, or **Weapon Modding** window.
3. Click **EXPORT** / **EXPORT GLB** once the 3D preview finishes loading.

> **Good to know before exporting:**
> - **Brief freeze on large items:** Exporting heavily modded weapons can freeze the game for roughly 5–10 seconds while textures are captured and PNG-compressed — this is normal, so wait for the export confirmation toast instead of closing the game.
> - **Export quality follows your Graphics settings:** Textures are captured at your active EFT **Texture Quality** setting. Set **Texture Quality** to **High** in game settings for full-resolution exports (Medium/Low export lower mipmap resolutions).

### Companion Blender Extension (`4.2+` / `5.3+`)
1. Download or build `dist/inspect_export-0.1.0.zip`.
2. In Blender, open **Edit -> Preferences -> Get Extensions -> Install from Disk...** and select `inspect_export-0.1.0.zip`.
3. Open the 3D Viewport sidebar (`N`), switch to the **Inspect Export** tab, and click **Import Latest** (or use **File -> Import -> Inspect Export (.glb)**).

### Configuration (`F12` Configuration Manager)

| Setting | Default | Description |
| :--- | :--- | :--- |
| `General / Export Directory` | `Downloads\InspectExport` | Output folder for exported `.glb` files. |
| `Export / Include Empty Sockets` | `true` | Keep unoccupied `mod_*` sockets as empty glTF nodes for Blender snapping. |
| `Export / Overwrite Existing` | `false` | Overwrite `<ItemName>.glb` instead of appending a timestamp. |

## Development

- Strictly client-side (no server mod required).
- Local SPT assembly paths are resolved via the `SPT_PATH` environment variable or an untracked `src/InspectExport.Plugin/InspectExport.Plugin.csproj.user` file defining `<SPTPath>`. Game DLLs and hardcoded local paths are never committed.

```powershell
# Run core unit tests (no local SPT install required)
dotnet test tests/InspectExport.Tests/InspectExport.Tests.csproj

# Build Release plugin (or run `dotnet test InspectExport.sln` once SPT_PATH is configured)
$env:SPT_PATH = "<path-to-spt-5.0-root>"
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release --no-incremental

# Deploy directly to your local SPT 5.0 install
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:DeployToSpt

# Package release zip to dist/InspectExport-<Version>-spt5.0.zip
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:PackRelease
```

Blender extension validation, packaging, and headless verification (resolve `blender.exe` via `PATH` or `$env:BLENDER_PATH`):

```powershell
$blender = if ($env:BLENDER_PATH) { $env:BLENDER_PATH } else { "blender.exe" }

# Validate and package Blender 4.2+/5.3+ Extension to dist/inspect_export-0.1.0.zip
& $blender --command extension validate blender/inspect_export
& $blender --command extension build --source-dir blender/inspect_export --output-dir dist

# Run full headless Blender addon test suite (bootstraps real C# .glb fixtures)
& $blender --background --factory-startup --python tests/test_blender_addon.py

# Verify or benchmark an individual exported .glb
& $blender --background --factory-startup --python tests/verify_glb_blender.py -- "<path-to-file.glb>" --allow-tiled-uvs
& $blender --background --factory-startup --python tests/benchmark_glb_blender.py -- "<path-to-file.glb>"
```

## License

Licensed under the GNU General Public License v3.0 or later — see [LICENSE](LICENSE).

## How this is built

AI writes the code; I handle the design, testing, and maintenance.
