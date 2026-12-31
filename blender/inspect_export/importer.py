"""Quick GLB importer, export folder scanner, per-item Collections, and EMPTY socket styling."""

import array
import ctypes
import sys
import uuid
from pathlib import Path

import bpy
from bpy.props import StringProperty
from bpy_extras.io_utils import ImportHelper

from . import metadata

SOCKET_EMPTY_DISPLAY_TYPE = "PLAIN_AXES"
SOCKET_EMPTY_DISPLAY_SIZE = 0.015

_FOLDERID_DOWNLOADS_BYTES = uuid.UUID("374DE290-123F-4565-9164-39C4925E467B").bytes_le


def _get_windows_downloads_dir() -> Path | None:
    """Queries Windows Known Folder FOLDERID_Downloads via SHGetKnownFolderPath."""
    if sys.platform != "win32":
        return None

    out_path = ctypes.c_void_p()
    ole32 = None
    try:
        shell32 = ctypes.WinDLL("shell32")
        ole32 = ctypes.WinDLL("ole32")
        sh_get = shell32.SHGetKnownFolderPath
        sh_get.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p)]
        sh_get.restype = ctypes.c_long
        ole32.CoTaskMemFree.argtypes = [ctypes.c_void_p]
        ole32.CoTaskMemFree.restype = None

        guid_buf = ctypes.create_string_buffer(_FOLDERID_DOWNLOADS_BYTES, 16)
        hr = sh_get(ctypes.byref(guid_buf), 0, None, ctypes.byref(out_path))
        if hr == 0 and out_path.value:
            resolved = ctypes.wstring_at(out_path.value)
            if resolved:
                return Path(resolved)
    except (OSError, AttributeError, ValueError):
        return None
    finally:
        if out_path.value and ole32 is not None:
            ole32.CoTaskMemFree(out_path)
    return None


def default_export_dir() -> str:
    downloads = _get_windows_downloads_dir()
    if downloads is not None:
        return str(downloads / "InspectExport")
    return str(Path.home() / "Downloads" / "InspectExport")


def list_glb_exports(directory: str) -> list[Path]:
    """Lists .glb files in directory sorted newest mtime first, then filename descending."""
    if not directory:
        return []

    folder = Path(bpy.path.abspath(directory)).expanduser()
    if not folder.is_dir():
        return []

    entries: list[tuple[float, str, Path]] = []
    for path in folder.iterdir():
        if path.is_file() and path.suffix.lower() == ".glb":
            try:
                mtime = path.stat().st_mtime
            except OSError:
                continue
            entries.append((mtime, path.name.lower(), path))

    entries.sort(key=lambda item: (item[0], item[1]), reverse=True)
    return [item[2] for item in entries]


def refresh_export_file_list(context: bpy.types.Context, directory: str) -> int:
    """Refreshes scene.inspect_export.export_files from disk."""
    state = context.scene.inspect_export
    files = list_glb_exports(directory)
    state.export_files.clear()
    for path in files:
        entry = state.export_files.add()
        entry.name = path.name
        entry.filepath = str(path)

    if state.export_file_index >= len(state.export_files):
        state.export_file_index = max(0, len(state.export_files) - 1)
    return len(files)


def style_socket_empties(root: bpy.types.Object, show_sockets: bool) -> int:
    """Styles and hides/shows EMPTY mod_* sockets only; never touches MESH sockets."""
    styled = 0
    for sock in metadata.iter_item_sockets(root):
        if sock.type != "EMPTY":
            continue
        sock.empty_display_type = SOCKET_EMPTY_DISPLAY_TYPE
        sock.empty_display_size = SOCKET_EMPTY_DISPLAY_SIZE
        sock.hide_viewport = not show_sockets
        sock.hide_render = True
        styled += 1
    return styled


def move_objects_to_collection(objects: list[bpy.types.Object], target_col: bpy.types.Collection) -> None:
    """Moves objects cleanly into target_col, unlinking them from all other collections."""
    for obj in objects:
        for existing in list(obj.users_collection):
            if existing != target_col:
                existing.objects.unlink(obj)
        if obj.name not in target_col.objects:
            target_col.objects.link(obj)


def _pick_imported_root(new_objects: list[bpy.types.Object]) -> bpy.types.Object | None:
    top_level = [obj for obj in new_objects if obj.parent is None]
    for obj in top_level:
        if metadata.is_item_root_candidate(obj):
            return obj
    for obj in top_level:
        if metadata.get_inspect_export_extras(obj) is not None:
            return obj
    return top_level[0] if top_level else (new_objects[0] if new_objects else None)


def _is_vertex_color_node(node: bpy.types.Node) -> bool:
    return node.type in {"ATTRIBUTE", "VERTEX_COLOR"}


def _is_multiply_color_mix(node: bpy.types.Node) -> bool:
    if node.type == "MIX":
        return getattr(node, "data_type", "") == "RGBA" and getattr(node, "blend_type", "") == "MULTIPLY"
    return node.type == "MIX_RGB" and getattr(node, "blend_type", "") == "MULTIPLY"


def _node_has_outgoing_links(node: bpy.types.Node) -> bool:
    return any(bool(out.links) for out in node.outputs)


def _get_vertex_color_attr_name(node: bpy.types.Node) -> str:
    if node.type == "ATTRIBUTE":
        return str(getattr(node, "attribute_name", "") or "COLOR_0")
    if node.type == "VERTEX_COLOR":
        return str(getattr(node, "layer_name", "") or "COLOR_0")
    return "COLOR_0"


def _mesh_has_non_black_vertex_colors(mesh: bpy.types.Mesh, attr_name: str, threshold: float = 0.01) -> bool:
    """True when mesh carries the named color attribute and at least one RGB channel exceeds threshold.

    Missing or empty attributes evaluate to (0, 0, 0) in Blender shaders and therefore return False.
    """
    attr = None
    color_attrs = getattr(mesh, "color_attributes", None)
    if color_attrs is not None:
        attr = color_attrs.get(attr_name)
    if attr is None and hasattr(mesh, "attributes"):
        attr = mesh.attributes.get(attr_name)
    if attr is None or len(attr.data) == 0:
        return False

    count = len(attr.data)
    try:
        buf = array.array("f", [0.0]) * (count * 4)
        attr.data.foreach_get("color", buf)
        for i in range(0, len(buf), 4):
            if buf[i] > threshold or buf[i + 1] > threshold or buf[i + 2] > threshold:
                return True
        return False
    except (TypeError, ValueError, RuntimeError):
        for elem in attr.data:
            col = getattr(elem, "color", None)
            if col is not None and len(col) >= 3:
                if col[0] > threshold or col[1] > threshold or col[2] > threshold:
                    return True
        return False


def strip_vertex_color_multipliers(objects: list[bpy.types.Object]) -> int:
    """Bypasses glTF COLOR_0 Attribute -> Mix (Multiply) nodes on Principled BSDF Base Color
    ONLY when every mesh using that material has uniform near-black (or absent) COLOR_0.

    Preserves legitimate non-black custom-shader vertex colors while still fixing legacy
    v0.2.0 / Howa Type 20 black vertex-color streams that would otherwise crush albedo to black.
    """
    mat_meshes: dict[int, tuple[bpy.types.Material, list[bpy.types.Mesh]]] = {}
    for obj in objects:
        if obj.type != "MESH" or obj.data is None:
            continue
        for slot in obj.material_slots:
            mat = slot.material
            if mat is None:
                continue
            ptr = mat.as_pointer()
            entry = mat_meshes.get(ptr)
            if entry is None:
                mat_meshes[ptr] = (mat, [obj.data])
            else:
                entry[1].append(obj.data)

    stripped = 0
    for mat, meshes in mat_meshes.values():
        tree = mat.node_tree
        if tree is None:
            continue
        bsdf = next((n for n in tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if bsdf is None or "Base Color" not in bsdf.inputs:
            continue

        queue: list[bpy.types.NodeSocket] = [bsdf.inputs["Base Color"]]
        visited_nodes: set[int] = set()
        while queue:
            sock = queue.pop(0)
            if not sock.is_linked or not sock.links:
                continue
            link = sock.links[0]
            src_node = link.from_node
            if src_node is None or src_node.as_pointer() in visited_nodes:
                continue
            visited_nodes.add(src_node.as_pointer())

            if _is_vertex_color_node(src_node):
                attr_name = _get_vertex_color_attr_name(src_node)
                if any(_mesh_has_non_black_vertex_colors(m, attr_name) for m in meshes):
                    continue
                tree.links.remove(link)
                if not _node_has_outgoing_links(src_node):
                    tree.nodes.remove(src_node)
                stripped += 1
                continue

            if _is_multiply_color_mix(src_node):
                rgba_inputs = [inp for inp in src_node.inputs if inp.type == "RGBA"]
                if len(rgba_inputs) == 2:
                    a_sock, b_sock = rgba_inputs
                    a_vcol = a_sock.is_linked and _is_vertex_color_node(a_sock.links[0].from_node)
                    b_vcol = b_sock.is_linked and _is_vertex_color_node(b_sock.links[0].from_node)
                    if a_vcol != b_vcol:
                        vcol_node = a_sock.links[0].from_node if a_vcol else b_sock.links[0].from_node
                        attr_name = _get_vertex_color_attr_name(vcol_node)
                        if any(_mesh_has_non_black_vertex_colors(m, attr_name) for m in meshes):
                            continue

                        keep_sock = b_sock if a_vcol else a_sock
                        upstream_sock = keep_sock.links[0].from_socket if (keep_sock.is_linked and keep_sock.links) else None
                        fallback_color = tuple(keep_sock.default_value) if upstream_sock is None else None

                        rgba_outputs = [out for out in src_node.outputs if out.type == "RGBA"]
                        downstream_targets: list[bpy.types.NodeSocket] = []
                        for out in rgba_outputs:
                            for out_link in list(out.links):
                                downstream_targets.append(out_link.to_socket)
                                tree.links.remove(out_link)

                        for target_sock in downstream_targets:
                            if upstream_sock is not None:
                                tree.links.new(upstream_sock, target_sock)
                            elif fallback_color is not None and hasattr(target_sock, "default_value"):
                                target_sock.default_value = fallback_color

                        tree.nodes.remove(src_node)
                        if vcol_node is not None and not _node_has_outgoing_links(vcol_node):
                            tree.nodes.remove(vcol_node)
                        stripped += 1
                        if upstream_sock is not None:
                            queue.extend(downstream_targets)
                        continue

                queue.extend(rgba_inputs)

    return stripped


def configure_eevee_glass_materials(objects: list[bpy.types.Object]) -> int:
    """Enables EEVEE raytraced refraction on imported glass materials so OPAQUE transmissive lenses stay transparent."""
    from . import lookdev

    seen_mats: set[int] = set()
    configured = 0
    for obj in objects:
        if obj.type != "MESH" or obj.data is None:
            continue
        for slot in obj.material_slots:
            mat = slot.material
            if mat is None or mat.as_pointer() in seen_mats:
                continue
            seen_mats.add(mat.as_pointer())
            if not lookdev.is_glass_material(mat):
                continue

            if hasattr(mat, "use_raytrace_refraction"):
                mat.use_raytrace_refraction = True
                configured += 1
            elif hasattr(mat, "use_screen_refraction"):
                mat.use_screen_refraction = True
                configured += 1
    return configured


def import_glb_file(
    context: bpy.types.Context,
    filepath: str,
    *,
    use_item_collection: bool,
    show_sockets: bool,
) -> bpy.types.Object:
    """Imports a GLB into Blender, optionally isolates it in a per-item Collection, and styles sockets."""
    resolved_path = Path(bpy.path.abspath(filepath)).expanduser().resolve()
    if not resolved_path.is_file():
        raise FileNotFoundError(f"GLB file not found: {resolved_path}")

    before_ptrs = {obj.as_pointer() for obj in bpy.data.objects}
    result = bpy.ops.import_scene.gltf(filepath=str(resolved_path))
    if "FINISHED" not in result:
        raise RuntimeError(f"glTF import did not finish for '{resolved_path.name}': {result}")

    new_objects = [obj for obj in bpy.data.objects if obj.as_pointer() not in before_ptrs]
    root = _pick_imported_root(new_objects)
    if root is None:
        raise RuntimeError(f"glTF import produced no objects for '{resolved_path.name}'")

    strip_vertex_color_multipliers(new_objects)
    configure_eevee_glass_materials(new_objects)

    if use_item_collection:
        col_name = metadata.strip_blender_dup_suffix(root.name) or resolved_path.stem
        item_col = bpy.data.collections.new(col_name)
        context.scene.collection.children.link(item_col)
        move_objects_to_collection(new_objects, item_col)

    style_socket_empties(root, show_sockets=show_sockets)

    state = getattr(context.scene, "inspect_export", None)
    if state is not None:
        state.active_item_name = root.name

    metadata.select_only_object(context, root)
    context.view_layer.update()

    from . import inspection, sockets

    inspection.invalidate_ui_cache()
    sockets.sync_socket_list(context, root)
    return root


class INSPECTEXPORT_OT_select_item_root(bpy.types.Operator):
    bl_idname = "inspect_export.select_item_root"
    bl_label = "Select Weapon"
    bl_description = "Highlight the entire weapon (root active for G move / R rotate)"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        if metadata.resolve_active_item_root(context) is None:
            cls.poll_message_set("Import an InspectExport weapon or item first")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "No imported InspectExport item found in scene")
            return {"CANCELLED"}

        metadata.remember_active_item(context, root)
        count = metadata.select_item_hierarchy(context, root)
        from . import sockets

        sockets.sync_socket_list(context, root)
        self.report({"INFO"}, f"Selected '{metadata.strip_blender_dup_suffix(root.name)}' ({count} object(s))")
        return {"FINISHED"}


class INSPECTEXPORT_OT_focus_viewport(bpy.types.Operator):
    bl_idname = "inspect_export.focus_viewport"
    bl_label = "Center View"
    bl_description = "Center and zoom your 3D Viewport orbit pivot onto the active weapon"

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        if metadata.resolve_active_item_root(context) is None:
            cls.poll_message_set("Import an InspectExport weapon or item first")
            return False
        if metadata.get_view3d_region_data(context) is None:
            cls.poll_message_set("Requires an interactive 3D Viewport")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        region_3d = metadata.get_view3d_region_data(context)
        if root is None or region_3d is None:
            self.report({"WARNING"}, "Requires an active item in a 3D Viewport")
            return {"CANCELLED"}

        bounds = metadata.compute_subtree_world_aabb(root)
        if bounds is None:
            self.report({"WARNING"}, "Active item has no mesh geometry to focus")
            return {"CANCELLED"}

        min_v, max_v = bounds
        center = (min_v + max_v) * 0.5
        radius = max((max_v - min_v).length * 0.5, 0.12)
        if region_3d.view_perspective == "CAMERA":
            region_3d.view_perspective = "PERSP"
        region_3d.view_location = center
        region_3d.view_distance = max(radius * 2.6, 0.35)
        self.report({"INFO"}, f"Centered 3D view on {metadata.strip_blender_dup_suffix(root.name)}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_open_preferences(bpy.types.Operator):
    bl_idname = "inspect_export.open_preferences"
    bl_label = "Extension Preferences"
    bl_description = "Open Inspect Export preferences (export directory, collection & socket defaults)"

    def execute(self, _context: bpy.types.Context) -> set[str]:
        from . import ADDON_ID

        if bpy.app.background:
            self.report({"WARNING"}, "Preferences window requires the Blender GUI")
            return {"CANCELLED"}
        bpy.ops.preferences.addon_show(module=ADDON_ID)
        return {"FINISHED"}


class INSPECTEXPORT_OT_refresh_exports(bpy.types.Operator):
    bl_idname = "inspect_export.refresh_exports"
    bl_label = "Refresh Exports"
    bl_description = "Scan the configured InspectExport folder for .glb files"

    def execute(self, context: bpy.types.Context) -> set[str]:
        from . import get_preferences

        prefs = get_preferences(context)
        count = refresh_export_file_list(context, prefs.export_dir)
        self.report({"INFO"}, f"Found {count} GLB export(s)")
        return {"FINISHED"}


class INSPECTEXPORT_OT_import_latest(bpy.types.Operator):
    bl_idname = "inspect_export.import_latest"
    bl_label = "Import Latest"
    bl_description = "Import the most recently exported .glb from the configured export folder"
    bl_options = {"REGISTER", "UNDO"}

    def execute(self, context: bpy.types.Context) -> set[str]:
        from . import get_preferences

        prefs = get_preferences(context)
        files = list_glb_exports(prefs.export_dir)
        refresh_export_file_list(context, prefs.export_dir)
        if not files:
            self.report({"WARNING"}, f"No .glb exports found in {prefs.export_dir}")
            return {"CANCELLED"}

        latest = files[0]
        try:
            root = import_glb_file(
                context,
                str(latest),
                use_item_collection=prefs.use_item_collection,
                show_sockets=prefs.show_sockets_on_import,
            )
        except Exception as exc:  # noqa: BLE001 - Blender operator boundary reports error cleanly
            self.report({"ERROR"}, f"Import failed: {exc}")
            return {"CANCELLED"}

        self.report({"INFO"}, f"Imported {root.name} from {latest.name}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_import_selected(bpy.types.Operator):
    bl_idname = "inspect_export.import_selected"
    bl_label = "Import Selected"
    bl_description = "Import the highlighted .glb export from the list"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        state = getattr(context.scene, "inspect_export", None)
        if state is None or not state.export_files or not (0 <= state.export_file_index < len(state.export_files)):
            cls.poll_message_set("Refresh and select a .glb file in Export Folder first")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        from . import get_preferences

        state = context.scene.inspect_export
        if not state.export_files or not (0 <= state.export_file_index < len(state.export_files)):
            self.report({"WARNING"}, "Select a .glb file from the export list first")
            return {"CANCELLED"}

        selected_item = state.export_files[state.export_file_index]
        prefs = get_preferences(context)
        try:
            root = import_glb_file(
                context,
                selected_item.filepath,
                use_item_collection=prefs.use_item_collection,
                show_sockets=prefs.show_sockets_on_import,
            )
        except Exception as exc:  # noqa: BLE001 - Blender operator boundary reports error cleanly
            self.report({"ERROR"}, f"Import failed: {exc}")
            return {"CANCELLED"}

        self.report({"INFO"}, f"Imported {root.name}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_import_file(bpy.types.Operator, ImportHelper):
    bl_idname = "inspect_export.import_file"
    bl_label = "Import GLB File"
    bl_description = "Browse and import any InspectExport .glb file"
    bl_options = {"REGISTER", "UNDO"}

    filename_ext = ".glb"
    filter_glob: StringProperty(default="*.glb;*.gltf", options={"HIDDEN"})

    def execute(self, context: bpy.types.Context) -> set[str]:
        from . import get_preferences

        prefs = get_preferences(context)
        try:
            root = import_glb_file(
                context,
                self.filepath,
                use_item_collection=prefs.use_item_collection,
                show_sockets=prefs.show_sockets_on_import,
            )
        except Exception as exc:  # noqa: BLE001 - Blender operator boundary reports error cleanly
            self.report({"ERROR"}, f"Import failed: {exc}")
            return {"CANCELLED"}

        self.report({"INFO"}, f"Imported {root.name}")
        return {"FINISHED"}


def menu_func_import(self: bpy.types.Menu, _context: bpy.types.Context) -> None:
    self.layout.operator("inspect_export.import_file", text="Inspect Export (.glb)")


CLASSES = (
    INSPECTEXPORT_OT_select_item_root,
    INSPECTEXPORT_OT_focus_viewport,
    INSPECTEXPORT_OT_open_preferences,
    INSPECTEXPORT_OT_refresh_exports,
    INSPECTEXPORT_OT_import_latest,
    INSPECTEXPORT_OT_import_selected,
    INSPECTEXPORT_OT_import_file,
)
