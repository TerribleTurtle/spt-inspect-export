"""Quick GLB importer, export folder scanner, per-item Collections, and EMPTY socket styling."""

from pathlib import Path

import bpy
from bpy.props import StringProperty
from bpy_extras.io_utils import ImportHelper

from . import metadata

SOCKET_EMPTY_DISPLAY_TYPE = "PLAIN_AXES"
SOCKET_EMPTY_DISPLAY_SIZE = 0.015


def default_export_dir() -> str:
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
