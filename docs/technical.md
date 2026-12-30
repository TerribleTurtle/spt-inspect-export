# Technical Reference & Building from Source

Architecture notes, glTF metadata contract, and local build and verification instructions for contributors and mod developers.

---

## Architecture Overview

Inspect Export is split into three focused components:

1. `src/InspectExport.Core` (`net10.0`, zero Unity/SPT dependencies):
   - Pure C# Unity `6000.5.7f1` `.bundle` mesh reader (`UnityBundleMeshReader`, `VertexBufferDecoder`).
   - Coordinate and UV conversion (`CoordTransform`), hierarchy normalization (`SceneHierarchyNormalizer`), normal/specular texture packing (`TextureChannelPacker`), glTF 2.0 `.glb` serialization via `SharpGLTF.Toolkit` (`GltfExportBuilder`), and UI button layout math (`UiButtonPlacement`).
   - Fully unit-tested on any clean clone without a local SPT installation.
2. `src/InspectExport.Plugin` (`net10.0`, `BepInEx.Unity.IL2CPP`):
   - Client-side BepInEx plugin (`com.terribleturtle.inspectexport`) targeting SPT 5.0 (`BepInEx.Unity.IL2CPP`).
   - Injects `EXPORT` into `ItemSpecificationPanel` and `EXPORT GLB` into `EditBuildScreen` and `WeaponModdingScreen` while dynamically tracking sibling button layout (coexisting with `UIFixes`).
   - Captures live preview hierarchy, reads LOD0 geometry, blits GPU textures via format-aware `RenderTexture` passes, and writes atomic `.glb` files to disk.
3. `blender/inspect_export` (Blender 4.2+ / 5.3+ Extension):
   - Pure Python `bpy` extension (`inspect_export`) consuming `extras.inspectExport` metadata for quick importing, non-destructive exploded views, studio lookdev, reversible materials, and socket kitbashing.

---

## Export & Metadata Contract

- Coordinate system: Unity left-handed to glTF right-handed via mirror-X similarity (`S = diag(-1, 1, 1)`) with UV flip (`v' = 1 - v`).
- Scene layout: root bounding box centered at `(0, 0, 0)`; `AllowArmatureDuplicatedNames = true`; `ShadowsOnly` and non-physical flashlight/laser helper renderers filtered out; `SkinnedMeshRenderer` gear baked to posed meshes.
- Hierarchy and sockets: attachment sub-parts are grouped under each attachment's primary mesh while base weapon internals stay separate for exploded views. Pairwise relative transforms between `mod_*` sockets are preserved within `<= 1e-6`.
- Textures and materials: lossless RGB24/RGBA8 PNGs embedded directly in the `.glb`; DXT5nm/BC5/BC7-swizzled normal maps decoded; specular/gloss/tint shaders converted to Principled BSDF (`KHR_materials_specular`, Blinn-Phong to GGX roughness, and `KHR_materials_transmission` + `KHR_materials_ior` for optics/glass).
- Custom metadata (`extras.inspectExport`): stored on root, node, and material `extras` (`schemaVersion: 1`, strictly homogeneous arrays for Blender compatibility, never on `asset.extras`) with item, slot (`slotId`, `slotPath`, `occupied`), and source shader metadata.

---

## Building from Source

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/)
- Local SPT 5.0 installation (required only to build `InspectExport.Plugin`, not to run `InspectExport.Tests`)
- Blender 4.2+ or 5.3+ (optional, for packaging and running the Blender extension test suite)

### Configuring Local SPT Paths

`InspectExport.Plugin` resolves local SPT assemblies via the `SPT_PATH` environment variable or an untracked `src/InspectExport.Plugin/InspectExport.Plugin.csproj.user` file:

```xml
<Project>
  <PropertyGroup>
    <SPTPath>C:\path\to\your\SPT5</SPTPath>
  </PropertyGroup>
</Project>
```

Game DLLs and hardcoded local paths are never committed to the repository.

### Build, Deploy & Package Commands

```powershell
# 1. Run core unit tests (works on any clean clone without SPT installed)
dotnet test tests/InspectExport.Tests/InspectExport.Tests.csproj

# 2. Build the Release client plugin
$env:SPT_PATH = "<path-to-spt-5.0-root>"
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release --no-incremental

# 3. Deploy directly to your local SPT 5.0 install (BepInEx\plugins\InspectExport\)
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:DeployToSpt

# 4. Package deterministic release zip -> dist/InspectExport-<Version>-spt5.0.zip
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:PackRelease
```

### Blender Extension Validation & Verification

Resolve `blender.exe` from `PATH` or set `$env:BLENDER_PATH`:

```powershell
$blender = if ($env:BLENDER_PATH) { $env:BLENDER_PATH } else { "blender.exe" }

# Validate manifest and build extension package -> dist/inspect_export-0.1.0.zip
& $blender --command extension validate blender/inspect_export
& $blender --command extension build --source-dir blender/inspect_export --output-dir dist

# Run full headless Blender addon test suite (generates real C# .glb fixtures)
& $blender --background --factory-startup --python tests/test_blender_addon.py

# Verify or benchmark any individual exported .glb
& $blender --background --factory-startup --python tests/verify_glb_blender.py -- "<path-to-file.glb>" --allow-tiled-uvs
& $blender --background --factory-startup --python tests/benchmark_glb_blender.py -- "<path-to-file.glb>"
```
