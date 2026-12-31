"""Live mod_* socket browser, attachment detaching, and kitbash snapping."""

import bpy
from bpy.props import BoolProperty, EnumProperty
from mathutils import Matrix

from . import importer, inspection, metadata


def sync_socket_list(context: bpy.types.Context, root: bpy.types.Object | None = None) -> int:
    """Populates scene.inspect_export.socket_items from live hierarchy under root."""
    state = context.scene.inspect_export
    target_root = root if root is not None else metadata.resolve_active_item_root(context)
    previous_obj_name = ""
    if 0 <= state.socket_index < len(state.socket_items):
        previous_obj_name = state.socket_items[state.socket_index].object_name

    state.socket_items.clear()
    if target_root is None:
        state.socket_root_name = ""
        state.socket_index = 0
        return 0

    state.socket_root_name = target_root.name
    cmap = metadata.build_children_map()
    sockets = metadata.iter_item_sockets(target_root, children_map=cmap)
    restored_index = 0

    for idx, sock in enumerate(sockets):
        entry = state.socket_items.add()
        entry.object_name = sock.name
        entry.display_name = metadata.format_socket_display_name(sock)
        entry.short_label = metadata.format_socket_short_label(sock)
        entry.slot_path = metadata.compute_live_slot_path(sock, target_root)
        entry.occupied = metadata.is_socket_occupied_live(sock, children_map=cmap)
        entry.socket_type = sock.type
        if sock.name == previous_obj_name:
            restored_index = idx

    state.socket_index = restored_index if sockets else 0
    return len(sockets)


def get_active_listed_socket(context: bpy.types.Context) -> bpy.types.Object | None:
    state = context.scene.inspect_export
    if not (0 <= state.socket_index < len(state.socket_items)):
        return None
    obj_name = state.socket_items[state.socket_index].object_name
    return bpy.data.objects.get(obj_name)


def toggle_empty_sockets(root: bpy.types.Object, action: str = "TOGGLE") -> tuple[bool, int]:
    """Shows, hides, or toggles EMPTY mod_* sockets strictly (never touches MESH sockets).

    Returns (new_visible_state, affected_count).
    """
    empties = [sock for sock in metadata.iter_item_sockets(root) if sock.type == "EMPTY"]
    if not empties:
        return (False, 0)

    if action == "SHOW":
        target_visible = True
    elif action == "HIDE":
        target_visible = False
    else:
        any_hidden = any(sock.hide_viewport for sock in empties)
        target_visible = any_hidden

    for sock in empties:
        sock.empty_display_type = importer.SOCKET_EMPTY_DISPLAY_TYPE
        sock.empty_display_size = importer.SOCKET_EMPTY_DISPLAY_SIZE
        sock.hide_viewport = not target_visible
        sock.hide_render = True

    return (target_visible, len(empties))


def is_ancestor_or_self(candidate_ancestor: bpy.types.Object, node: bpy.types.Object) -> bool:
    """True if candidate_ancestor is node itself or appears in node's parent chain."""
    target_ptr = candidate_ancestor.as_pointer()
    visited: set[int] = set()
    cur: bpy.types.Object | None = node

    while cur is not None:
        ptr = cur.as_pointer()
        if ptr == target_ptr:
            return True
        if ptr in visited:
            break
        visited.add(ptr)
        cur = cur.parent

    return False


def resolve_detach_target(obj: bpy.types.Object | None) -> tuple[bpy.types.Object | None, bpy.types.Object | None, str]:
    """Resolves the detachable attachment root and its owning mod_* socket.

    Walks upward through unannotated prefab wrappers and grouped sub-parts until reaching
    the direct child of a mod_* socket. Returns (attachment, parent_socket, reason_code).
    """
    if obj is None:
        return (None, None, "no_selection")

    if metadata.is_mod_socket(obj):
        if obj.type == "MESH":
            return (None, obj, "mesh_socket")
        occupants = metadata.get_socket_direct_occupants(obj)
        if occupants:
            return (occupants[0], obj, "")
        return (None, obj, "empty_socket")

    visited: set[int] = set()
    cur: bpy.types.Object | None = obj
    while cur is not None:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)

        parent = cur.parent
        if parent is not None and metadata.is_mod_socket(parent):
            if parent.type == "MESH":
                return (None, parent, "mesh_socket")
            return (cur, parent, "")
        cur = parent

    return (None, None, "not_mounted")


def _clone_descendants_recursive(
    orig_parent: bpy.types.Object,
    cloned_parent: bpy.types.Object,
    target_col: bpy.types.Collection,
    visited: set[int],
    children_map: dict[int, list[bpy.types.Object]],
) -> None:
    for orig_child in sorted(children_map.get(orig_parent.as_pointer(), ()), key=lambda o: o.name):
        ptr = orig_child.as_pointer()
        if ptr in visited:
            continue
        visited.add(ptr)

        child_clone = orig_child.copy()
        child_clone.data = orig_child.data
        target_col.objects.link(child_clone)
        child_clone.parent = cloned_parent
        child_clone.matrix_parent_inverse = orig_child.matrix_parent_inverse.copy()
        child_clone.matrix_basis = orig_child.matrix_basis.copy()
        _clone_descendants_recursive(orig_child, child_clone, target_col, visited, children_map)


def _clone_mesh_socket_safely(
    context: bpy.types.Context,
    socket_obj: bpy.types.Object,
) -> bpy.types.Object:
    """Duplicates a MESH-typed mod_* socket (and any child sub-parts) as a standalone non-socket object."""
    saved_world = metadata.compute_world_matrix(socket_obj)
    clone = socket_obj.copy()
    clone.data = socket_obj.data

    clean_base = metadata.strip_blender_dup_suffix(socket_obj.name)
    if clean_base.lower().startswith("mod_"):
        clean_base = clean_base[4:] or "attachment"
    clone.name = f"{clean_base}_detached"

    # Strip socket ownership metadata so the detached clone is a standalone attachment, not a socket
    if "inspectExport" in clone:
        orig_extras = metadata.get_inspect_export_extras(socket_obj)
        if orig_extras is not None:
            clone["inspectExport"] = {
                "schemaVersion": metadata.SUPPORTED_SCHEMA_VERSION,
                "coordSystem": metadata.get_extra_str(orig_extras, "coordSystem", "gltf-rh-mirror-x"),
                "templateId": metadata.get_extra_str(orig_extras, "templateId"),
                "itemId": metadata.get_extra_str(orig_extras, "itemId"),
                "slotId": "",
                "slotPath": "detached",
                "occupied": True,
                "sourceRenderer": metadata.get_extra_str(orig_extras, "sourceRenderer", "MeshRenderer"),
            }
        else:
            del clone["inspectExport"]

    target_col = socket_obj.users_collection[0] if socket_obj.users_collection else context.scene.collection
    target_col.objects.link(clone)
    clone.parent = None
    clone.matrix_parent_inverse = Matrix.Identity(4)
    clone.matrix_world = saved_world

    children_map = metadata.build_children_map()
    _clone_descendants_recursive(socket_obj, clone, target_col, visited={socket_obj.as_pointer()}, children_map=children_map)
    context.view_layer.update()
    metadata.invalidate_ui_cache()
    return clone


def detach_attachment(
    context: bpy.types.Context,
    obj: bpy.types.Object | None,
    *,
    clone_mesh_socket: bool = False,
) -> tuple[bpy.types.Object | None, str]:
    """Detaches an attachment from its mod_* socket while preserving world transform.

    Auto-resets explode offsets before reparenting and protects MESH-typed sockets from
    destructive unparenting unless clone_mesh_socket=True.
    """
    attachment, parent_socket, reason = resolve_detach_target(obj)

    if reason == "mesh_socket" and parent_socket is not None:
        if not clone_mesh_socket:
            return (
                None,
                f"'{parent_socket.name}' is a MESH-typed mod_* socket; enable Clone Mesh Socket to detach a copy without removing the socket.",
            )
        root = metadata.resolve_item_root(parent_socket)
        inspection.reset_item_explode(root)
        context.view_layer.update()
        clone = _clone_mesh_socket_safely(context, parent_socket)
        if root is not None:
            sync_socket_list(context, root)
        return (clone, f"Cloned MESH socket '{parent_socket.name}' as '{clone.name}'")

    if attachment is None or parent_socket is None:
        messages = {
            "no_selection": "Select an attachment or occupied mod_* socket first",
            "empty_socket": "Selected mod_* socket is already empty",
            "not_mounted": "Selected object is not mounted inside a mod_* socket",
        }
        return (None, messages.get(reason, "Could not resolve a detachable attachment"))

    root = metadata.resolve_item_root(parent_socket)
    inspection.reset_item_explode(root)
    context.view_layer.update()

    saved_world = metadata.compute_world_matrix(attachment)
    attachment.parent = None
    attachment.matrix_parent_inverse = Matrix.Identity(4)
    attachment.matrix_world = saved_world
    context.view_layer.update()

    if root is not None:
        inspection.invalidate_ui_cache()
        sync_socket_list(context, root)

    return (attachment, f"Detached '{attachment.name}' from '{metadata.format_socket_display_name(parent_socket)}'")


def _resolve_snap_attachment(
    context: bpy.types.Context,
    target_socket: bpy.types.Object,
) -> tuple[bpy.types.Object | None, str]:
    """Resolves explicit snap source: PointerProperty picker first, else single non-active selected object."""
    state = context.scene.inspect_export
    picked = state.snap_source_object
    if picked is not None:
        resolved_att, parent_sock, reason = resolve_detach_target(picked)
        if resolved_att is not None and reason == "":
            return (resolved_att, "")
        if reason == "not_mounted":
            return (picked, "")
        if reason == "mesh_socket" and parent_sock is not None:
            return (
                None,
                f"'{parent_sock.name}' is a MESH-typed mod_* socket; enable Clone Mesh Socket and detach a copy before snapping",
            )
        if reason == "empty_socket" and parent_sock is not None:
            return (None, f"Cannot snap empty mod_* socket '{parent_sock.name}'")
        return (None, f"Cannot snap '{picked.name}'")

    active = context.active_object
    target_root = metadata.resolve_item_root(target_socket)
    target_root_selected = (
        target_root is not None
        and target_root.name in context.view_layer.objects
        and target_root.select_get()
    )
    candidates: list[bpy.types.Object] = []
    for obj in context.selected_objects:
        if obj == active or obj == target_socket or obj == target_root:
            continue
        same_weapon = target_root is not None and metadata.resolve_item_root(obj) == target_root
        if same_weapon:
            # Skip meshes selected as part of whole-weapon Select Weapon highlight, and never snap unmounted base meshes
            if target_root_selected:
                continue
            resolved_att, _, reason = resolve_detach_target(obj)
            if resolved_att is None or reason != "":
                continue
        candidates.append(obj)

    if len(candidates) == 1:
        cand = candidates[0]
        # If the user selected a sub-part inside a mounted attachment, climb to its attachment root
        resolved_att, parent_sock, reason = resolve_detach_target(cand)
        if resolved_att is not None and reason == "":
            return (resolved_att, "")
        if reason == "not_mounted":
            return (cand, "")
        if reason == "mesh_socket" and parent_sock is not None:
            return (
                None,
                f"'{parent_sock.name}' is a MESH-typed mod_* socket; enable Clone Mesh Socket and detach a copy before snapping",
            )
        if reason == "empty_socket" and parent_sock is not None:
            return (None, f"Cannot snap empty mod_* socket '{parent_sock.name}'")
        return (None, f"Cannot snap '{cand.name}'")

    if len(candidates) > 1:
        return (None, "Select exactly one attachment (or assign Snap Source picker)")
    return (None, "Assign Snap Source or select the attachment object alongside the active item")


def snap_attachment_to_socket(
    context: bpy.types.Context,
    attachment: bpy.types.Object,
    target_socket: bpy.types.Object,
    *,
    swap_existing: bool = False,
) -> tuple[bool, str]:
    """Parents attachment onto target_socket with identity parent-inverse and basis matrices."""
    if not metadata.is_mod_socket(target_socket):
        return (False, f"'{target_socket.name}' is not a mod_* socket")
    if target_socket.type == "MESH":
        return (
            False,
            f"Cannot snap onto MESH-typed socket '{metadata.format_socket_display_name(target_socket)}' (socket is occupied by its own mesh)",
        )
    if attachment == target_socket:
        return (False, "Cannot snap a socket onto itself")
    if metadata.is_mod_socket(attachment):
        return (False, f"Cannot snap mod_* socket '{attachment.name}' directly; detach or clone its attachment first")
    if is_ancestor_or_self(attachment, target_socket):
        return (False, f"Cannot snap '{attachment.name}' onto its own descendant '{target_socket.name}' (parent cycle)")

    src_root = metadata.resolve_item_root(attachment)
    dst_root = metadata.resolve_item_root(target_socket)
    inspection.reset_item_explode(src_root)
    if dst_root is not None and dst_root != src_root:
        inspection.reset_item_explode(dst_root)
    context.view_layer.update()

    prev_socket = (
        attachment.parent
        if attachment.parent is not None and metadata.is_mod_socket(attachment.parent)
        else None
    )

    existing_occupants = [
        occ for occ in metadata.get_socket_direct_occupants(target_socket) if occ != attachment
    ]
    if existing_occupants and not swap_existing:
        return (
            False,
            f"Socket '{metadata.format_socket_display_name(target_socket)}' is already occupied; enable Swap Existing or detach first",
        )

    if existing_occupants and swap_existing:
        can_swap_into_prev = (
            len(existing_occupants) == 1
            and prev_socket is not None
            and prev_socket != target_socket
            and not is_ancestor_or_self(existing_occupants[0], prev_socket)
        )
        for occ in existing_occupants:
            saved_occ_world = metadata.compute_world_matrix(occ)
            if can_swap_into_prev and prev_socket is not None:
                occ.parent = prev_socket
                occ.matrix_parent_inverse = Matrix.Identity(4)
                occ.matrix_basis = Matrix.Identity(4)
                if prev_socket.users_collection:
                    importer.move_objects_to_collection(
                        list(metadata.iter_subtree(occ)),
                        prev_socket.users_collection[0],
                    )
            else:
                occ.parent = None
                occ.matrix_parent_inverse = Matrix.Identity(4)
                occ.matrix_world = saved_occ_world

    attachment.parent = target_socket
    attachment.matrix_parent_inverse = Matrix.Identity(4)
    attachment.matrix_basis = Matrix.Identity(4)

    if target_socket.users_collection:
        importer.move_objects_to_collection(
            list(metadata.iter_subtree(attachment)),
            target_socket.users_collection[0],
        )

    context.view_layer.update()
    inspection.invalidate_ui_cache()
    if dst_root is not None:
        sync_socket_list(context, dst_root)

    return (True, f"Snapped '{attachment.name}' to '{metadata.format_socket_display_name(target_socket)}'")


class INSPECTEXPORT_OT_refresh_sockets(bpy.types.Operator):
    bl_idname = "inspect_export.refresh_sockets"
    bl_label = "Refresh Sockets"
    bl_description = "Scan active item hierarchy for live mod_* sockets"

    def execute(self, context: bpy.types.Context) -> set[str]:
        active_root = metadata.resolve_active_item_root(context)
        if active_root is not None:
            metadata.remember_active_item(context, active_root)
        count = sync_socket_list(context, active_root)
        if active_root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}
        self.report({"INFO"}, f"Found {count} mod_* socket(s) on {metadata.strip_blender_dup_suffix(active_root.name)}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_select_socket(bpy.types.Operator):
    bl_idname = "inspect_export.select_socket"
    bl_label = "Select Socket"
    bl_description = "Select the highlighted mod_* socket in the viewport"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        state = getattr(context.scene, "inspect_export", None)
        if state is None or not state.socket_items:
            cls.poll_message_set("No sockets listed; click Refresh first")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        if active_root is not None and state.socket_root_name != active_root.name:
            sync_socket_list(context, active_root)
            self.report({"WARNING"}, f"Synced sockets for '{metadata.strip_blender_dup_suffix(active_root.name)}'; highlight a socket and retry")
            return {"CANCELLED"}

        sock = get_active_listed_socket(context)
        if sock is None:
            self.report({"WARNING"}, "No socket selected in the Socket Browser")
            return {"CANCELLED"}

        metadata.select_only_object(context, sock)
        return {"FINISHED"}


class INSPECTEXPORT_OT_toggle_sockets(bpy.types.Operator):
    bl_idname = "inspect_export.toggle_sockets"
    bl_label = "Show/Hide Sockets"
    bl_description = "Toggle viewport visibility of EMPTY mod_* sockets (never hides MESH sockets)"
    bl_options = {"REGISTER", "UNDO"}

    action: EnumProperty(
        name="Action",
        items=(
            ("TOGGLE", "Toggle", "Toggle EMPTY socket visibility"),
            ("SHOW", "Show", "Show all EMPTY sockets"),
            ("HIDE", "Hide", "Hide all EMPTY sockets"),
        ),
        default="TOGGLE",
    )

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        metadata.remember_active_item(context, root)
        visible, count = toggle_empty_sockets(root, action=self.action)
        state_word = "Shown" if visible else "Hidden"
        self.report({"INFO"}, f"{state_word} {count} EMPTY mod_* socket(s)")
        return {"FINISHED"}


class INSPECTEXPORT_OT_detach_attachment(bpy.types.Operator):
    bl_idname = "inspect_export.detach_attachment"
    bl_label = "Detach Attachment"
    bl_description = "Unparent the selected attachment (or highlighted socket's attachment) keeping world transform"
    bl_options = {"REGISTER", "UNDO"}

    clone_mesh_socket: BoolProperty(
        name="Clone Mesh Socket",
        description="If targeting a combined MESH mod_* socket, duplicate it as a detached object instead of failing",
        default=False,
    )

    def execute(self, context: bpy.types.Context) -> set[str]:
        state = context.scene.inspect_export
        target = context.active_object
        active_root = metadata.resolve_active_item_root(context)

        # Only fall back to the highlighted UIList socket when no mounted part on active_root is selected
        # (i.e. nothing selected, root itself selected, or a non-weapon object like a studio light/camera)
        if target is None or (
            active_root is not None
            and (target == active_root or metadata.resolve_item_root(target) != active_root)
        ):
            if active_root is not None and state.socket_root_name != active_root.name:
                sync_socket_list(context, active_root)
                self.report(
                    {"WARNING"},
                    f"Synced sockets for '{metadata.strip_blender_dup_suffix(active_root.name)}'; highlight a socket and click Detach again",
                )
                return {"CANCELLED"}
            listed = get_active_listed_socket(context)
            if listed is not None:
                target = listed

        if active_root is not None:
            metadata.remember_active_item(context, active_root)

        detached, message = detach_attachment(
            context,
            target,
            clone_mesh_socket=self.clone_mesh_socket,
        )
        if detached is None:
            self.report({"WARNING"}, message)
            return {"CANCELLED"}

        metadata.select_only_object(context, detached)
        self.report({"INFO"}, message)
        return {"FINISHED"}


class INSPECTEXPORT_OT_snap_attachment(bpy.types.Operator):
    bl_idname = "inspect_export.snap_attachment"
    bl_label = "Snap to Socket"
    bl_description = "Snap the chosen attachment object cleanly onto the highlighted mod_* socket"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        state = getattr(context.scene, "inspect_export", None)
        if metadata.resolve_active_item_root(context) is None or state is None or not state.socket_items:
            cls.poll_message_set("Highlight a target mod_* socket in the list first")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        if active_root is not None and state.socket_root_name != active_root.name:
            sync_socket_list(context, active_root)
            self.report(
                {"WARNING"},
                f"Synced sockets for '{metadata.strip_blender_dup_suffix(active_root.name)}'; highlight a target socket and click Snap again",
            )
            return {"CANCELLED"}

        target_socket = get_active_listed_socket(context)
        if target_socket is None:
            self.report({"WARNING"}, "Highlight a target mod_* socket in the Socket Browser first")
            return {"CANCELLED"}

        attachment, err = _resolve_snap_attachment(context, target_socket)
        if attachment is None:
            self.report({"WARNING"}, err)
            return {"CANCELLED"}

        ok, message = snap_attachment_to_socket(
            context,
            attachment,
            target_socket,
            swap_existing=state.swap_existing_occupant,
        )
        if not ok:
            self.report({"WARNING"}, message)
            return {"CANCELLED"}

        self.report({"INFO"}, message)
        return {"FINISHED"}


CLASSES = (
    INSPECTEXPORT_OT_refresh_sockets,
    INSPECTEXPORT_OT_select_socket,
    INSPECTEXPORT_OT_toggle_sockets,
    INSPECTEXPORT_OT_detach_attachment,
    INSPECTEXPORT_OT_snap_attachment,
)
