# Inspect Export

A local 3D preview exporter for SPT 5.0 paired with a companion Blender (4.2+ / 5.3+) studio extension.

Export any weapon or item directly from your in-game preview into a self-contained `.glb` file, then open it in Blender with every attachment, internal part, material, and mounting socket neatly organized for studio renders, exploded views, reference study, and personal kitbashing.

<!-- IMAGE PLACEHOLDER: Hero Studio Render
     Suggested shot: A 16:9 Blender Cycles studio render of a fully built rifle (or split view showing in-game inspect next to the Blender render).
     Save to: docs/images/hero-studio-render.png
     Uncomment the line below when ready:
![Inspect Export studio render in Blender](docs/images/hero-studio-render.png)
-->

---

## Highlights

### In-Game SPT 5.0 Client Mod
- Native export buttons: adds an `EXPORT` button to the Inspect window caption bar (automatically spaced alongside other UI mods such as `UIFixes`) and an `EXPORT GLB` button next to `BACK` in Edit Preset and Weapon Modding.
- Clean, modular parts: groups attachment sub-parts under each primary part, keeps base weapon internals separate for exploded views, and preserves both occupied and empty `mod_*` mounting sockets with exact alignment.
- Ready-to-render materials: embeds lossless PNG textures directly inside each `.glb`, decodes normal maps and surface roughness for Blender Principled BSDF, and sets up transparent optic glass.
- Vanilla and custom mod support: works with standard SPT 5.0 items as well as custom modded weapons and attachments.

<!-- IMAGE PLACEHOLDER: In-Game Export Buttons
     Suggested shot: Screenshot of the Inspect window showing the EXPORT button (or Weapon Modding showing EXPORT GLB).
     Save to: docs/images/ingame-export-buttons.png
     Uncomment the line below when ready:
![In-game EXPORT button in the SPT 5.0 Inspect window](docs/images/ingame-export-buttons.png)
-->

### Companion Blender Extension (4.2+ / 5.3+)
- One-click import: scans your export folder from the 3D View (`N`) -> Inspect Export sidebar (or File -> Import -> Inspect Export (.glb)) and organizes each item into its own Collection.
- Exploded views and part toggles: non-destructive Explode slider plus quick visibility toggles for Internals, Attachments, Glass, and Reticles.
- Instant studio lighting and render presets: sets up a 3-point softbox rig with a camera-aligned cyclorama backdrop, automatic camera framing, and one-click 4K Cycles or 1080p EEVEE presets.
- Reversible material controls: adjust Roughness, Sharpness, Glass Clarity, and Glass Opacity across the whole weapon or an individual selected part, with instant per-slider or full resets.
- Socket browser and kitbash snapping: inspect every `mod_*` socket, safely detach parts, and snap compatible attachments onto open or occupied sockets.

<!-- IMAGE PLACEHOLDER: Blender Studio & Exploded View
     Suggested shot: Blender 3D Viewport showing the Inspect Export sidebar alongside an exploded weapon or studio lookdev scene.
     Save to: docs/images/blender-studio-overview.png
     Uncomment the line below when ready:
![Inspect Export sidebar and studio lighting in Blender](docs/images/blender-studio-overview.png)
-->

---

## Installation

### 1. SPT 5.0 Client Mod
1. Download `InspectExport-0.1.0-spt5.0.zip` from the Releases page.
2. Extract the archive into your SPT 5.0 root folder so the plugin files land in:
   ```text
   BepInEx\plugins\InspectExport\
   ```
3. Launch SPT 5.0, open any Inspect, Edit Preset, or Weapon Modding screen, wait for the 3D preview to finish loading, and click `EXPORT` or `EXPORT GLB`.

> Good to know before exporting:
> - Brief pause on complex builds: heavily modded weapons can freeze the game for roughly 5 to 10 seconds while textures are captured and compressed. This is normal; wait for the confirmation notification instead of closing the game.
> - Texture resolution follows your graphics settings: exported textures match your active in-game Texture Quality setting. Set Texture Quality to High for full-resolution exports (Medium and Low export smaller mip levels).

### 2. Companion Blender Extension (4.2+ / 5.3+)
1. Download `inspect_export-0.1.0.zip` from the Releases page.
2. In Blender, open Edit -> Preferences -> Get Extensions -> Install from Disk... and choose `inspect_export-0.1.0.zip`.
3. In the 3D Viewport, press `N` to open the sidebar, switch to the Inspect Export tab, and click Import Latest.

*(Optional: any exported `.glb` also opens directly in standard glTF 2.0 viewers or via File -> Import -> Inspect Export (.glb).)*

---

## Configuration

### In-Game Settings (`F12` Configuration Manager)

| Setting | Default | Description |
| :--- | :--- | :--- |
| `General / Export Directory` | `Downloads\InspectExport` | Output folder for exported `.glb` files. |
| `Export / Include Empty Sockets` | `true` | Preserve unoccupied `mod_*` sockets as empty nodes for Blender snapping. |
| `Export / Overwrite Existing` | `false` | Overwrite `<ItemName>.glb` instead of appending a timestamp to each export. |

### Blender Extension Preferences

Open Edit -> Preferences -> Add-ons -> Inspect Export (or click the gear icon in the sidebar header):

| Preference | Default | Description |
| :--- | :--- | :--- |
| `Export Directory` | `Downloads\InspectExport` | Folder scanned for `.glb` exports. |
| `Create Per-Item Collection` | `true` | Place each imported item in its own Collection in the Outliner. |
| `Show Sockets on Import` | `false` | Keep empty `mod_*` socket axes visible immediately after import. |

---

## Documentation

- [Blender Studio & Kitbash Guide](docs/blender-guide.md): walkthrough of every sidebar panel, studio rendering, exploded views, material tweaks, and socket snapping.
- [Technical Reference & Building from Source](docs/technical.md): export pipeline details, glTF metadata contract, build and packaging commands, and automated test suites.
- [Changelog](CHANGELOG.md): release history.

---

## Safety, Privacy & Intended Use

- 100% local, offline, and read-only: Inspect Export runs strictly on your own computer against your local SPT 5.0 installation. It makes zero network calls, collects no telemetry, requires no server mod, and never modifies game files or player profiles.
- Zero game assets included: this repository and its release archives contain only original open-source code and third-party open-source libraries.
- Personal and creative use: built for personal 3D inspection, studio renders, thumbnails, reference study, and SPT modding workflows using your own locally installed files. Do not redistribute exported game models or textures.
- Independent community project: not affiliated with or endorsed by Battlestate Games, the SPT team, BepInEx, or the Blender Foundation.

---

## Building from Source

Core unit tests run on any machine with the .NET 10 SDK (no local SPT install required). Building the client plugin requires setting `SPT_PATH` to your local SPT 5.0 root folder (or using an untracked `InspectExport.Plugin.csproj.user` file).

```powershell
# Core unit tests
dotnet test tests/InspectExport.Tests/InspectExport.Tests.csproj

# Release plugin build and archive (dist/InspectExport-0.1.0-spt5.0.zip)
$env:SPT_PATH = "<path-to-spt-5.0-root>"
dotnet build src/InspectExport.Plugin/InspectExport.Plugin.csproj -c Release -t:PackRelease

# Validate and package Blender extension (dist/inspect_export-0.1.0.zip)
blender --command extension validate blender/inspect_export
blender --command extension build --source-dir blender/inspect_export --output-dir dist
```

See [docs/technical.md](docs/technical.md) for deployment targets, headless Blender verification, and export format details.

---

## License

Licensed under the GNU General Public License v3.0 or later. See [LICENSE](LICENSE).

## How This Is Built

AI writes the code; I handle the design, testing, and maintenance.
