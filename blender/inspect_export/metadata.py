"""Typed readers and live hierarchy helpers for InspectExport glTF extras (schemaVersion: 1)."""

from __future__ import annotations

import re
from collections.abc import Callable, Iterator, Mapping

import bpy
from bpy.app.handlers import persistent
from mathutils import Matrix, Vector

SUPPORTED_SCHEMA_VERSION = 1

_BLENDER_DUP_SUFFIX_RE = re.compile(r"\.\d{3,}$")

_CACHE_GENERATION = 0
_CACHE_INVALIDATORS: list[Callable[[], None]] = []
_SCENE_ROOTS_CACHE: dict[
    tuple[int, int, int, int],
    tuple[tuple[bpy.types.Object, ...], dict[str, bpy.types.Object]],
] = {}
_SUBTREE_CACHE: dict[tuple[int, int, int, int], tuple[bpy.types.Object, ...]] = {}
_EMPTY_SOCKETS_CACHE: dict[tuple[int, int, int, int], tuple[bpy.types.Object, ...]] = {}


def register_cache_invalidator(callback: Callable[[], None]) -> None:
    """Registers a module-level UI cache clear callback triggered on structural scene changes."""
    if callback not in _CACHE_INVALIDATORS:
        _CACHE_INVALIDATORS.append(callback)


def invalidate_ui_cache() -> None:
    """Clears all structural UI caches across modules and bumps the cache generation."""
    global _CACHE_GENERATION
    _CACHE_GENERATION += 1
    _SCENE_ROOTS_CACHE.clear()
    _SUBTREE_CACHE.clear()
    _EMPTY_SOCKETS_CACHE.clear()
    for clear_fn in _CACHE_INVALIDATORS:
        clear_fn()


def get_cache_stamp(scope_ptr: int = 0) -> tuple[int, int, int, int]:
    """Returns a fast structural cache stamp (generation, scope_ptr, obj_count, mat_count)."""
    return (_CACHE_GENERATION, scope_ptr, len(bpy.data.objects), len(bpy.data.materials))


def _is_non_structural_depsgraph_update(depsgraph: object) -> bool:
    """True when depsgraph updates are pure object transforms or armature posing (no hierarchy/material edits)."""
    updates = getattr(depsgraph, "updates", None)
    if not updates:
        return False
    for upd in updates:
        id_block = getattr(upd, "id", None)
        if isinstance(id_block, bpy.types.Object):
            if getattr(upd, "is_updated_shading", False):
                return False
            if not getattr(upd, "is_updated_transform", False) and not getattr(upd, "is_updated_geometry", False):
                return False
            continue
        if isinstance(id_block, bpy.types.Armature):
            continue
        return False
    return True


@persistent
def _on_scene_lifecycle_change(_a: object = None, _b: object = None) -> None:
    invalidate_ui_cache()


@persistent
def _on_depsgraph_update(_scene: object = None, depsgraph: object = None) -> None:
    if depsgraph is None or not _is_non_structural_depsgraph_update(depsgraph):
        invalidate_ui_cache()


def register_handlers() -> None:
    for handler_list in (
        bpy.app.handlers.load_pre,
        bpy.app.handlers.load_post,
        bpy.app.handlers.undo_pre,
        bpy.app.handlers.undo_post,
        bpy.app.handlers.redo_pre,
        bpy.app.handlers.redo_post,
    ):
        if _on_scene_lifecycle_change not in handler_list:
            handler_list.append(_on_scene_lifecycle_change)
    if _on_depsgraph_update not in bpy.app.handlers.depsgraph_update_post:
        bpy.app.handlers.depsgraph_update_post.append(_on_depsgraph_update)


def unregister_handlers() -> None:
    for handler_list in (
        bpy.app.handlers.load_pre,
        bpy.app.handlers.load_post,
        bpy.app.handlers.undo_pre,
        bpy.app.handlers.undo_post,
        bpy.app.handlers.redo_pre,
        bpy.app.handlers.redo_post,
    ):
        if _on_scene_lifecycle_change in handler_list:
            handler_list.remove(_on_scene_lifecycle_change)
    if _on_depsgraph_update in bpy.app.handlers.depsgraph_update_post:
        bpy.app.handlers.depsgraph_update_post.remove(_on_depsgraph_update)
    invalidate_ui_cache()


def are_valid_ids(items: tuple[bpy.types.ID, ...]) -> bool:
    """Fast guard verifying cached RNA references have not been freed."""
    try:
        for item in items:
            _ = item.as_pointer()
        return True
    except ReferenceError:
        return False


def build_children_map() -> dict[int, list[bpy.types.Object]]:
    """Builds parent-pointer -> children list in one O(N) pass (avoids O(N) Object.children scans)."""
    children_by_parent: dict[int, list[bpy.types.Object]] = {}
    for obj in bpy.data.objects:
        parent = obj.parent
        if parent is not None:
            children_by_parent.setdefault(parent.as_pointer(), []).append(obj)
    return children_by_parent


def strip_blender_dup_suffix(name: str) -> str:
    """Strips Blender's automatic .001 / .002 duplicate suffix from an object or material name."""
    if not name:
        return ""
    return _BLENDER_DUP_SUFFIX_RE.sub("", name)


def get_inspect_export_extras(id_block: bpy.types.ID | bpy.types.Object | None) -> Mapping[str, object] | None:
    """Returns the validated schemaVersion=1 inspectExport IDPropertyGroup mapping, or None."""
    if id_block is None or "inspectExport" not in id_block:
        return None

    prop = id_block["inspectExport"]
    if not hasattr(prop, "get") or not hasattr(prop, "keys"):
        return None

    schema_version = prop.get("schemaVersion")
    if schema_version != SUPPORTED_SCHEMA_VERSION:
        return None

    return prop


def get_extra_str(extras: Mapping[str, object] | None, key: str, default: str = "") -> str:
    if extras is None:
        return default
    value = extras.get(key)
    return value if isinstance(value, str) else default


def get_view3d_region_data(context: bpy.types.Context | None) -> bpy.types.RegionView3D | None:
    """Returns active RegionView3D even when called from a VIEW_3D UI sidebar region."""
    if context is None:
        return None
    r3d = getattr(context, "region_data", None)
    if r3d is not None:
        return r3d
    space = getattr(context, "space_data", None)
    if space is not None and space.type == "VIEW_3D":
        return getattr(space, "region_3d", None)
    return None


def select_only_object(context: bpy.types.Context, obj: bpy.types.Object) -> None:
    """Safely deselects active ViewLayer selection and selects obj without crashing on unlinked/hidden objects."""
    for selected in list(context.selected_objects):
        selected.select_set(False)
    if obj.hide_viewport:
        obj.hide_viewport = False
    if obj.name in context.view_layer.objects:
        obj.hide_set(False)
        if obj.visible_get(view_layer=context.view_layer):
            obj.select_set(True)
        context.view_layer.objects.active = obj


def select_item_hierarchy(context: bpy.types.Context, root: bpy.types.Object) -> int:
    """Selects root (as active) plus all visible mesh parts so the whole weapon highlights cleanly."""
    for selected in list(context.selected_objects):
        selected.select_set(False)

    selected_count = 0
    view_layer = context.view_layer
    view_objs = view_layer.objects
    for obj in iter_subtree(root):
        if obj == root:
            if obj.hide_viewport:
                obj.hide_viewport = False
            if obj.name in view_objs:
                obj.hide_set(False)
                if obj.visible_get(view_layer=view_layer):
                    obj.select_set(True)
                    selected_count += 1
        elif obj.type == "MESH" and obj.name in view_objs and obj.visible_get(view_layer=view_layer):
            obj.select_set(True)
            selected_count += 1

    if root.name in view_objs:
        view_objs.active = root
    return selected_count


def get_material_shader_name(mat: bpy.types.Material | None) -> str:
    """Reads the original EFT/Unity shaderName from mat['inspectExport'], or empty string."""
    extras = get_inspect_export_extras(mat)
    return get_extra_str(extras, "shaderName")


def is_mod_socket(obj: bpy.types.Object) -> bool:
    """True when obj represents a mod_* attachment socket (by cleaned name or extras.slotId)."""
    clean_name = strip_blender_dup_suffix(obj.name).lower()
    if clean_name.startswith("mod_"):
        return True

    extras = get_inspect_export_extras(obj)
    slot_id = get_extra_str(extras, "slotId").strip().lower()
    return bool(slot_id) and slot_id != "root"


def is_item_root_candidate(obj: bpy.types.Object) -> bool:
    """True when obj carries top-level (non-socket, non-subpart) root inspectExport metadata."""
    extras = get_inspect_export_extras(obj)
    if extras is None:
        return False

    if is_mod_socket(obj):
        return False

    slot_id = get_extra_str(extras, "slotId").strip().lower()
    slot_path = get_extra_str(extras, "slotPath").strip().lower()
    return slot_id in ("", "root") and slot_path in ("", "root")


def resolve_item_root(obj: bpy.types.Object | None) -> bpy.types.Object | None:
    """Resolves the owning item root by walking ancestors upward from obj.

    Never reads bpy.context.scene['inspectExport'], so multi-item scenes stay isolated.
    """
    best_root: bpy.types.Object | None = None
    highest_with_extras: bpy.types.Object | None = None
    visited: set[int] = set()

    cur = obj
    while cur is not None:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)

        if is_item_root_candidate(cur):
            best_root = cur
        if get_inspect_export_extras(cur) is not None:
            highest_with_extras = cur

        cur = cur.parent

    return best_root if best_root is not None else highest_with_extras


def _is_top_level_scene_item_root(obj: bpy.types.Object) -> bool:
    """True when obj is an item root with no item-root or mod_* socket ancestors.

    Allows parenting a weapon root to non-item helpers (e.g., turntable or rig Empties)
    while excluding items snapped inside another item's mod_* socket.
    """
    if not is_item_root_candidate(obj):
        return False

    visited: set[int] = {obj.as_pointer()}
    cur = obj.parent
    while cur is not None:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)
        if is_item_root_candidate(cur) or is_mod_socket(cur):
            return False
        cur = cur.parent
    return True


def _get_cached_scene_roots_entry(
    context: bpy.types.Context | None,
) -> tuple[tuple[bpy.types.Object, ...], dict[str, bpy.types.Object]]:
    if context is None or getattr(context, "scene", None) is None:
        return ((), {})

    scene = context.scene
    stamp = get_cache_stamp(scene.as_pointer())
    cached = _SCENE_ROOTS_CACHE.get(stamp)
    if cached is not None:
        if are_valid_ids(cached[0]):
            return cached
        invalidate_ui_cache()
        stamp = get_cache_stamp(scene.as_pointer())

    if len(_SCENE_ROOTS_CACHE) > 8:
        _SCENE_ROOTS_CACHE.clear()

    roots = [obj for obj in scene.objects if _is_top_level_scene_item_root(obj)]
    roots.sort(key=lambda o: o.name)
    roots_tuple = tuple(roots)
    entry = (roots_tuple, {o.name: o for o in roots_tuple})
    _SCENE_ROOTS_CACHE[stamp] = entry
    return entry


def list_scene_item_roots(context: bpy.types.Context | None) -> list[bpy.types.Object]:
    """Returns all top-level InspectExport item roots in the active scene, sorted by name."""
    roots_tuple, _ = _get_cached_scene_roots_entry(context)
    return list(roots_tuple)


def remember_active_item(context: bpy.types.Context | None, root: bpy.types.Object | None) -> None:
    """Records root as the last active InspectExport item so clicking lights/camera never jumps weapons."""
    if context is None or root is None:
        return
    scene = getattr(context, "scene", None)
    state = getattr(scene, "inspect_export", None) if scene is not None else None
    if state is not None and is_item_root_candidate(root):
        state.active_item_name = root.name


def resolve_active_item_root(context: bpy.types.Context | None) -> bpy.types.Object | None:
    """Resolves the active InspectExport item root with persistent fallback.

    Checks active object -> selected objects -> remembered active_item_name -> first scene item
    so clicking lights, camera, or empty space never blanks out the sidebar.
    """
    if context is None:
        return None

    active = getattr(context, "active_object", None)
    if active is None and getattr(context, "view_layer", None) is not None:
        active = context.view_layer.objects.active

    active_resolved = resolve_item_root(active)
    if active_resolved is not None and is_item_root_candidate(active_resolved):
        return active_resolved

    selected = getattr(context, "selected_objects", None) or ()
    for candidate in selected:
        if candidate == active:
            continue
        root = resolve_item_root(candidate)
        if root is not None and is_item_root_candidate(root):
            return root

    roots_tuple, roots_by_name = _get_cached_scene_roots_entry(context)

    scene = getattr(context, "scene", None)
    if scene is not None:
        state = getattr(scene, "inspect_export", None)
        remembered_name = str(getattr(state, "active_item_name", "")) if state is not None else ""
        if remembered_name:
            remembered = roots_by_name.get(remembered_name)
            if remembered is None:
                remembered = scene.objects.get(remembered_name)
            if remembered is not None and is_item_root_candidate(remembered):
                return remembered

    if roots_tuple:
        return roots_tuple[0]

    return active_resolved


def iter_subtree(
    root: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> Iterator[bpy.types.Object]:
    """Deterministic pre-order traversal of root and all descendants in O(N) time."""
    cmap = children_map if children_map is not None else build_children_map()
    stack: list[bpy.types.Object] = [root]
    visited: set[int] = set()

    while stack:
        current = stack.pop()
        ptr = current.as_pointer()
        if ptr in visited:
            continue
        visited.add(ptr)
        yield current

        raw_children = cmap.get(ptr)
        if raw_children:
            children = sorted(raw_children, key=lambda child: child.name)
            for child in reversed(children):
                stack.append(child)


def get_cached_subtree(root: bpy.types.Object) -> tuple[bpy.types.Object, ...]:
    """Cached Panel.draw()-safe pre-order tuple of root and all descendants."""
    key = get_cache_stamp(root.as_pointer())
    cached = _SUBTREE_CACHE.get(key)
    if cached is not None:
        if are_valid_ids(cached):
            return cached
        invalidate_ui_cache()
        key = get_cache_stamp(root.as_pointer())

    if len(_SUBTREE_CACHE) > 16:
        _SUBTREE_CACHE.clear()

    subtree = tuple(iter_subtree(root))
    _SUBTREE_CACHE[key] = subtree
    return subtree


def iter_item_sockets(
    root: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> list[bpy.types.Object]:
    """Returns all mod_* socket descendants under root in deterministic pre-order."""
    return [obj for obj in iter_subtree(root, children_map=children_map) if obj != root and is_mod_socket(obj)]


def get_cached_empty_sockets(root: bpy.types.Object) -> tuple[bpy.types.Object, ...]:
    """Cached Panel.draw()-safe tuple of EMPTY mod_* sockets under root."""
    key = get_cache_stamp(root.as_pointer())
    cached = _EMPTY_SOCKETS_CACHE.get(key)
    if cached is not None:
        if are_valid_ids(cached):
            return cached
        invalidate_ui_cache()
        key = get_cache_stamp(root.as_pointer())

    if len(_EMPTY_SOCKETS_CACHE) > 16:
        _EMPTY_SOCKETS_CACHE.clear()

    empties = tuple(
        obj for obj in get_cached_subtree(root)
        if obj != root and obj.type == "EMPTY" and is_mod_socket(obj)
    )
    _EMPTY_SOCKETS_CACHE[key] = empties
    return empties


def compute_live_slot_path(socket_obj: bpy.types.Object, root: bpy.types.Object) -> str:
    """Computes live root/mod_a/mod_b path from current Blender hierarchy."""
    segments: list[str] = []
    visited: set[int] = set()
    cur: bpy.types.Object | None = socket_obj

    while cur is not None:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)

        if cur == root:
            break
        if is_mod_socket(cur):
            segments.append(strip_blender_dup_suffix(cur.name))
        cur = cur.parent

    segments.reverse()
    if not segments:
        return "root"
    return "root/" + "/".join(segments)


def is_socket_occupied_live(
    socket_obj: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> bool:
    """Live hierarchy occupancy check (ignores stale import-time extras['occupied'])."""
    if socket_obj.type == "MESH":
        return True

    cmap = children_map if children_map is not None else build_children_map()
    for desc in iter_subtree(socket_obj, children_map=cmap):
        if desc == socket_obj:
            continue
        if desc.parent == socket_obj and not is_mod_socket(desc):
            return True
        if desc.type == "MESH":
            return True

    return False


def get_socket_direct_occupants(
    socket_obj: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> list[bpy.types.Object]:
    """Returns direct non-socket children mounted inside socket_obj."""
    raw_children = (
        children_map.get(socket_obj.as_pointer(), ())
        if children_map is not None
        else socket_obj.children
    )
    return [
        child
        for child in sorted(raw_children, key=lambda o: o.name)
        if not is_mod_socket(child)
    ]


def format_socket_display_name(socket_obj: bpy.types.Object) -> str:
    return strip_blender_dup_suffix(socket_obj.name)


def format_socket_short_label(socket_obj: bpy.types.Object) -> str:
    """Human-friendly socket label (strips duplicate suffix and leading mod_ prefix)."""
    clean = strip_blender_dup_suffix(socket_obj.name)
    if clean.lower().startswith("mod_") and len(clean) > 4:
        return clean[4:].replace("_", " ")
    return clean


def compute_world_matrix(obj: bpy.types.Object) -> Matrix:
    """Computes exact world matrix from local basis + parent_inverse, immune to hide_viewport culling."""
    chain: list[bpy.types.Object] = []
    visited: set[int] = set()
    cur: bpy.types.Object | None = obj

    while cur is not None:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)
        chain.append(cur)
        cur = cur.parent

    world = Matrix.Identity(4)
    for node in reversed(chain):
        if node.parent is not None:
            world = world @ node.matrix_parent_inverse @ node.matrix_basis
        else:
            world = world @ node.matrix_basis
    return world


def compute_object_world_aabb(obj: bpy.types.Object) -> tuple[Vector, Vector] | None:
    """Returns (min_corner, max_corner) in world space for a non-empty MESH object."""
    if obj.type != "MESH" or obj.data is None or len(obj.data.vertices) == 0:
        return None

    min_v = Vector((float("inf"), float("inf"), float("inf")))
    max_v = Vector((float("-inf"), float("-inf"), float("-inf")))
    mw = compute_world_matrix(obj)
    for corner in obj.bound_box:
        world_pt = mw @ Vector(corner)
        min_v.x = min(min_v.x, world_pt.x)
        min_v.y = min(min_v.y, world_pt.y)
        min_v.z = min(min_v.z, world_pt.z)
        max_v.x = max(max_v.x, world_pt.x)
        max_v.y = max(max_v.y, world_pt.y)
        max_v.z = max(max_v.z, world_pt.z)

    return (min_v, max_v)


def compute_subtree_world_aabb(root: bpy.types.Object) -> tuple[Vector, Vector] | None:
    """Returns combined world-space (min_v, max_v) across all non-empty MESH descendants."""
    min_v = Vector((float("inf"), float("inf"), float("inf")))
    max_v = Vector((float("-inf"), float("-inf"), float("-inf")))
    found = False

    for obj in iter_subtree(root):
        bounds = compute_object_world_aabb(obj)
        if bounds is None:
            continue
        o_min, o_max = bounds
        min_v.x = min(min_v.x, o_min.x)
        min_v.y = min(min_v.y, o_min.y)
        min_v.z = min(min_v.z, o_min.z)
        max_v.x = max(max_v.x, o_max.x)
        max_v.y = max(max_v.y, o_max.y)
        max_v.z = max(max_v.z, o_max.z)
        found = True

    return (min_v, max_v) if found else None
