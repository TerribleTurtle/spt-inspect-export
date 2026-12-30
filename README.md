# Inspect Export

Client-side SPT 5.0 BepInEx mod (and planned companion Blender addon) for exporting inspected 3D items to self-contained `.glb` files.

## Features (Phase 1 — SPT 5.0 `.glb` Exporter)

- **Target environment:** SPT 5.0 (`net10.0`, `BepInEx.Unity.IL2CPP`, EFT `1.3.5.1`, Unity `6000.5.7f1`) and Blender `5.3+`.
- **In-game export triggers:**
  - **Inspect window:** `EXPORT` button in the caption bar (positioned dynamically to the left of sibling buttons, including `UIFixes` resize/snap buttons, with zero overlap).
  - **Edit Preset & Weapon Modding screens:** `EXPORT GLB` button beside `BACK`.
  - **Hotkey:** `F9` (configurable via `F12` Configuration Manager; suppressed while typing in text inputs) targeting the most recently active 3D preview.
- **Geometry & hierarchy:** Hybrid live preview + pure C# Unity `6000.5.7f1` `.bundle` mesh reader (supports vanilla and custom SPT mods), forces LOD0, skips `ShadowsOnly` and non-physical flashlight/laser VFX helper renderers, bakes `SkinnedMeshRenderer` gear to posed meshes, collapses Tarkov boilerplate wrappers, parents attachment sub-parts under each mod's primary mesh (keeping base weapon internals separate for exploded views), centers the root AABB at `(0, 0, 0)`, converts Unity coordinates/UVs to glTF right-handed (`mirror-X`, `v' = 1 - v`), and preserves both occupied and empty `mod_*` attachment sockets with exact pairwise relative transforms.
- **Textures & materials:** Captures GPU textures via format-aware `RenderTexture` blits, unpacks DXT5nm/BC5/BC7-swizzled normal maps, maps EFT specular/gloss/tint shaders into Blender Principled BSDF (`KHR_materials_specular`, Blinn-Phong-to-GGX roughness, clean glass/optic `KHR_materials_transmission` + `KHR_materials_ior`), and embeds lossless RGB24/RGBA8 PNGs directly inside each `.glb`.
- **Phase 2 metadata contract:** Stores item, slot (`slotId`, `slotPath`, `occupied`), and EFT shader metadata in root/node/material `extras.inspectExport` (`schemaVersion: 1`) using Blender-safe homogeneous arrays.

## Install & Usage

1. Download or build `InspectExport-<Version>-spt5.0.zip` and extract it into your SPT 5.0 root folder (so the DLLs land in `BepInEx\plugins\InspectExport\`).
2. Launch SPT 5.0 and open any **Inspect**, **Edit Preset**, or **Weapon Modding** window.
3. Click **EXPORT** / **EXPORT GLB** or press **F9** once the 3D preview finishes loading.
4. Import the generated `.glb` from `Downloads\InspectExport\` directly into Blender (`File -> Import -> glTF 2.0`).

### Configuration (`F12` Configuration Manager)

| Setting | Default | Description |
| :--- | :--- | :--- |
| `General / Export Hotkey` | `F9` | Hotkey to export the active inspected or modded 3D preview. |
| `General / Export Directory` | `Downloads\InspectExport` | Output folder for exported `.glb` files. |
| `Export / Include Empty Sockets` | `true` | Keep unoccupied `mod_*` sockets as empty glTF nodes for Blender snapping. |
| `Export / Overwrite Existing` | `false` | Overwrite `<ItemName>.glb` instead of appending a timestamp. |

## Development

- Strictly client-side (no server mod required).
- Local SPT assembly paths are resolved via the `SPT_PATH` environment variable or an untracked `src/InspectExport.Plugin/InspectExport.Plugin.csproj.user` file defining `<SPTPath>`. Game DLLs and hardcoded local paths are never committed.

```powershell
# Run core unit tests
dotnet test InspectExport.sln

# Build Release plugin
$env:SPT_PATH = "<path-to-spt-5.0-root>"
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release --no-incremental

# Deploy directly to your local SPT 5.0 install
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:DeployToSpt

# Package release zip to dist/InspectExport-<Version>-spt5.0.zip
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:PackRelease
```

Optional headless Blender verification for exported `.glb` files:

```powershell
blender.exe --background --factory-startup --python tests/verify_glb_blender.py -- "<path-to-file.glb>" --allow-tiled-uvs
blender.exe --background --factory-startup --python tests/benchmark_glb_blender.py -- "<path-to-file.glb>"
```

## How this is built

AI writes the code; I handle the design, testing, and maintenance.
