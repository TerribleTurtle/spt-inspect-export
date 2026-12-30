# Blender Studio & Kitbash Guide

The companion Inspect Export Blender extension supports Blender 4.2+ through 5.3+ and lives in the 3D Viewport sidebar (press `N` -> Inspect Export).

<!-- IMAGE PLACEHOLDER: Sidebar Panel Overview
     Suggested shot: Cropped screenshot of the Blender 3D Viewport N-panel showing the Inspect Export tab.
     Save to: docs/images/blender-sidebar-panels.png
     Uncomment the line below when ready:
![Inspect Export sidebar panels in Blender](docs/images/blender-sidebar-panels.png)
-->

---

## 1. Item & Import

- Import Latest / Browse...: imports the newest `.glb` from your configured export folder or opens the file browser.
- Export Folder (collapsible): lists every `.glb` in your export directory (newest first) with Import Selected and a refresh button.
- Active Item Switcher: when multiple exported items are in the scene, switch which item the sidebar controls target from the top dropdown.
- Quick Controls:
  - Select Weapon highlights the full item hierarchy.
  - Center View frames the active item in the 3D Viewport.
  - Solid / Mat / Render / Camera switches viewport shading or toggles the active studio camera.

Each imported item is placed in its own Outliner Collection by default. Empty `mod_*` socket helpers are scaled to `0.015m` plain axes and hidden on import so your viewport stays clean until you need them.

---

## 2. Explode & Visibility

- Explode (`0.0` to `1.0`): non-destructively fans attachments and base weapon internals outward from their rest positions. Rest poses are saved inside the `.blend` file so you can close, reopen, and reset cleanly at any time.
- Category Toggles: show or hide detected parts by group, with live part counts:
  - Internals (bolt, carrier, trigger pack, and internal mechanisms)
  - Attachments (optics, mounts, rails, grips, magazines, muzzle devices, tactical devices)
  - Glass (optic lenses and transparent housings)
  - Reticles (emissive reticle planes)
- Show All Parts: restores viewport visibility across every mesh on the active item.

<!-- IMAGE PLACEHOLDER: Exploded View Example
     Suggested shot: Side-by-side or single studio shot of an assembled weapon vs. exploded view.
     Save to: docs/images/blender-exploded-view.png
     Uncomment the line below when ready:
![Non-destructive exploded view in Blender](docs/images/blender-exploded-view.png)
-->

---

## 3. Studio & Materials

### Studio & Render
- Setup Studio: creates (or refreshes) the `InspectExport_Studio` Collection containing a neutral 3-point softbox lighting rig, a camera-aligned non-selectable cyclorama backdrop, and a studio camera.
- Frame Camera: analytically frames the active item inside the studio camera based on its bounding box.
- 4K Cycles: configures Cycles (auto-selecting GPU when available) at `3840x2160`, 128 adaptive denoised samples, sharp pixel filter, and AgX color management.
- 1080p EEVEE: configures EEVEE (`BLENDER_EEVEE_NEXT` on 4.2-4.5, `BLENDER_EEVEE` on 5.x) at `1920x1080` for fast lookdev previews.
- Render Image (`F12`): launches a still render directly from the sidebar.

<!-- IMAGE PLACEHOLDER: Studio Render Example
     Suggested shot: Clean 4K Cycles render produced using the built-in Studio preset.
     Save to: docs/images/blender-4k-cycles-render.png
     Uncomment the line below when ready:
![Example 4K Cycles studio render using Inspect Export](docs/images/blender-4k-cycles-render.png)
-->

### Surface & Materials
Switch Apply To between Whole Weapon and Selected Part. In Selected Part mode, shared materials are automatically isolated for the selected mesh so you can dial in one receiver, suppressor, or optic lens without altering the rest of the build.

| Slider | Range | Effect |
| :--- | :--- | :--- |
| Roughness | `0.25-2.0` | Scales surface roughness (`< 1.0` for glossier metal, `1.0` original, `> 1.0` matte). |
| Sharpness | `0.0-2.5` | Scales normal-map strength for crisper engravings, wear, and knurling. |
| Clarity (Glass) | `0.0-1.0` | Controls glass `Transmission Weight`. |
| Opacity (Glass) | `0.0-1.0` | Controls glass `Alpha` without breaking linked texture nodes. |

Every slider has an individual reset button, and Reset All Materials restores the original imported materials and removes any temporary per-part clones.

---

## 4. Sockets & Kitbash

Open the collapsible Sockets & Kitbash panel to inspect or swap attachments between exported weapons:

- Refresh / Show Sockets: rebuilds the live socket list from the current Outliner hierarchy and toggles visibility of empty `mod_*` axes.
- Socket List: displays every socket's short name, occupied status, mesh-socket tag (`[Mesh]`), and full slot path.
- Select / Detach: selects the highlighted socket or safely detaches its mounted attachment. If the item is exploded, Detach resets the explode offset first so coordinates stay exact. Combined mesh sockets are protected by default; enable Clone Mesh Socket if you want a detached duplicate instead.
- Snap Attachment: pick any attachment object under Part, optionally enable Swap Existing if the target socket is already occupied, and click Snap Attachment to align and parent it directly onto the selected socket (with hierarchy cycle protection and automatic Collection syncing).

<!-- IMAGE PLACEHOLDER: Socket Browser & Kitbash Snapping
     Suggested shot: Screenshot showing visible mod_* socket axes and swapping an optic or muzzle device between two exports.
     Save to: docs/images/blender-sockets-kitbash.png
     Uncomment the line below when ready:
![Socket browser and kitbash snapping in Blender](docs/images/blender-sockets-kitbash.png)
-->

---

## Tips for Best Results

- Use High Texture Quality in SPT: the exporter reads textures at your active graphics quality setting. Switching to High before exporting gives noticeably cleaner engravings and wear details in 4K renders.
- Check Camera View (`Numpad 0`) before rendering: after moving or rotating an item, click Frame Camera again to re-center the shot and keep the backdrop aligned.
- Combining items from multiple exports: import two different `.glb` files into the same scene, detach an attachment from one, select an empty socket on the other, and use Snap Attachment to kitbash builds accurately.
