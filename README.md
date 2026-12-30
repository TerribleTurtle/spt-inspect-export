# Inspect Export

Client-side SPT 5.0 BepInEx mod (and planned companion Blender addon) for exporting inspected 3D items to self-contained `.glb` files.

## Phase 1 Scope (SPT 5.0 `.glb` Exporter Mod)

- **Target environment:** SPT 5.0 (`net10.0`, `BepInEx.Unity.IL2CPP`, EFT `1.3.5.1`, Unity `6000.5.7f1`) and Blender `5.3+`.
- **Triggers:** Configurable hotkey (`F9` default) and UI buttons in Inspect (`ItemSpecificationPanel`), Edit Build (`EditBuildScreen`), and Weapon Modding (`WeaponModdingScreen`).
- **Geometry & hierarchy:** Forces LOD0, skips `ShadowsOnly` renderers, bakes `SkinnedMeshRenderer` gear to clean posed meshes, converts Unity left-handed coordinates/UVs to glTF right-handed (`mirror-X`, `v' = 1 - v`), and preserves both occupied and empty `mod_*` attachment sockets so parts snap across exported builds in Blender.
- **Textures & materials:** Captures GPU textures via format-aware `RenderTexture` blits, unpacks DXT5nm/BC5 normal maps, maps EFT specular/gloss channels into Blender Principled BSDF PBR inputs, and embeds PNG textures directly inside each `.glb`.
- **Phase 2 metadata contract:** Stores item, slot (`slotId`, `slotPath`, `occupied`), and EFT shader metadata in root/node/material `extras.inspectExport` (`schemaVersion: 1`) using Blender-safe homogeneous arrays.
- **Output:** Saves self-contained `.glb` files to `Downloads\InspectExport` by default (configurable via F12 Configuration Manager).

## Development

- Strictly client-side (no server mod required).
- Local SPT assembly paths are resolved via the `SPT_PATH` environment variable or untracked `*.user` MSBuild files; game DLLs and hardcoded paths are never committed.

## How this is built

AI writes the code; I handle the design, testing, and maintenance.
