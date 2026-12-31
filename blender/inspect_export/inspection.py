"""Non-destructive per-item exploded view and deterministic part visibility toggles."""

from collections.abc import Mapping, Sequence

import bpy
from bpy.props import EnumProperty
from mathutils import Vector

from . import metadata

PROP_EXPLODE_FACTOR = "ie_explode_factor"
PROP_REST_LOC = "ie_rest_loc"
PROP_EXPLODE_VEC = "ie_explode_vec"
EXPLODE_EPS = 1e-6

_BOUNDS_TIE_TOL = 1e-4
_INTERNAL_NAME_KEYWORDS = (
    "internal",
    "bolt",
    "trigger",
    "hammer",
    "selector",
    "ejector",
    "firing_pin",
    "fire_pin",
    "spring",
    "chamber",
    "piston",
    "carrier",
    "catch",
    "latch",
)
_FALLBACK_AXES = (
    Vector((0.0, 0.0, 1.0)),
    Vector((0.0, -1.0, 0.0)),
    Vector((1.0, 0.0, 0.0)),
    Vector((0.0, 1.0, 0.0)),
    Vector((-1.0, 0.0, 0.0)),
    Vector((0.0, 0.0, -1.0)),
)


def is_glass_shader(shader_name: str) -> bool:
    if is_reticle_shader(shader_name):
        return False
    lower = shader_name.lower()
    return ("glass" in lower) or ("depthzwrite" in lower) or ("lens" in lower)


def is_reticle_shader(shader_name: str) -> bool:
    lower = shader_name.lower()
    return ("opticsight" in lower) or ("collimator" in lower)


def _assigned_materials(obj: bpy.types.Object) -> list[bpy.types.Material]:
    if obj.type != "MESH" or obj.data is None:
        return []
    return [mat for mat in obj.data.materials if mat is not None]


def _measure_mesh_priority(obj: bpy.types.Object) -> tuple[float, int]:
    bounds = metadata.compute_object_world_aabb(obj)
    diag = (bounds[1] - bounds[0]).length if bounds is not None else 0.0
    vert_count = len(obj.data.vertices) if (obj.type == "MESH" and obj.data is not None) else 0
    return (diag, vert_count)


def _has_internal_keyword(text: str) -> bool:
    lower = text.lower()
    return any(kw in lower for kw in _INTERNAL_NAME_KEYWORDS)


def _is_internal_named(obj: bpy.types.Object, root: bpy.types.Object) -> bool:
    """True if obj, any intermediate container up to root, or any assigned material indicates an internal part."""
    cur: bpy.types.Object | None = obj
    visited: set[int] = set()
    while cur is not None and cur != root:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)
        if _has_internal_keyword(metadata.strip_blender_dup_suffix(cur.name)):
            return True
        cur = cur.parent

    for mat in _assigned_materials(obj):
        if _has_internal_keyword(metadata.strip_blender_dup_suffix(mat.name)):
            return True
    return False


def _measure_primary_body_priority(obj: bpy.types.Object, root: bpy.types.Object) -> tuple[int, float, int]:
    """Ranks root-level base meshes so the real receiver housing beats longer internal rods (e.g. G3 bolt carrier)."""
    diag, vert_count = _measure_mesh_priority(obj)
    is_internal = _is_internal_named(obj, root)
    is_direct = obj == root or obj.parent == root
    clean_root = metadata.strip_blender_dup_suffix(root.name).lower()
    clean_obj = metadata.strip_blender_dup_suffix(obj.name).lower()
    matches_root = len(clean_root) >= 4 and clean_obj.startswith(clean_root)

    if not is_internal and matches_root and is_direct:
        tier = 3
    elif not is_internal and is_direct:
        tier = 2
    elif not is_internal:
        tier = 1
    else:
        tier = 0
    return (tier, diag, vert_count)


def _is_better_primary_body(candidate: tuple[int, float, int], best: tuple[int, float, int]) -> bool:
    if candidate[0] != best[0]:
        return candidate[0] > best[0]
    diff = candidate[1] - best[1]
    if abs(diff) > _BOUNDS_TIE_TOL:
        return diff > 0.0
    return candidate[2] > best[2]


def find_base_internals(
    root: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> list[bpy.types.Object]:
    """Returns root-level non-socket internal meshes excluding the primary root body housing."""
    cmap = children_map if children_map is not None else metadata.build_children_map()
    base_meshes: list[bpy.types.Object] = []
    stack: list[bpy.types.Object] = [root]
    visited: set[int] = set()

    while stack:
        current = stack.pop()
        ptr = current.as_pointer()
        if ptr in visited:
            continue
        visited.add(ptr)

        if current != root and metadata.is_mod_socket(current):
            continue

        if current.type == "MESH" and current.data is not None and len(current.data.vertices) > 0:
            base_meshes.append(current)

        raw_children = cmap.get(ptr)
        if raw_children:
            for child in reversed(sorted(raw_children, key=lambda o: o.name)):
                if not metadata.is_mod_socket(child):
                    stack.append(child)

    if len(base_meshes) <= 1:
        return []

    primary_idx = 0
    best_metric = _measure_primary_body_priority(base_meshes[0], root)
    for idx in range(1, len(base_meshes)):
        metric = _measure_primary_body_priority(base_meshes[idx], root)
        if _is_better_primary_body(metric, best_metric):
            best_metric = metric
            primary_idx = idx

    return [obj for idx, obj in enumerate(base_meshes) if idx != primary_idx]


def find_attachment_meshes(
    root: bpy.types.Object,
    *,
    children_map: Mapping[int, list[bpy.types.Object]] | None = None,
) -> list[bpy.types.Object]:
    """Returns all MESH objects mounted inside any mod_* socket under root in a single O(N) pass."""
    cmap = children_map if children_map is not None else metadata.build_children_map()
    result: list[bpy.types.Object] = []
    stack: list[tuple[bpy.types.Object, bool]] = [(root, False)]
    visited: set[int] = set()

    while stack:
        current, in_socket = stack.pop()
        ptr = current.as_pointer()
        if ptr in visited:
            continue
        visited.add(ptr)

        now_in_socket = in_socket or (current != root and metadata.is_mod_socket(current))
        if now_in_socket and current.type == "MESH" and current.data is not None and len(current.data.vertices) > 0:
            result.append(current)

        raw_children = cmap.get(ptr)
        if raw_children:
            for child in reversed(sorted(raw_children, key=lambda o: o.name)):
                stack.append((child, now_in_socket))

    return result


def find_glass_objects(
    root: bpy.types.Object,
    *,
    subtree: Sequence[bpy.types.Object] | None = None,
) -> list[bpy.types.Object]:
    """Mesh objects whose assigned materials all match Glass / DepthZwrite / BackLens."""
    result: list[bpy.types.Object] = []
    nodes = subtree if subtree is not None else metadata.iter_subtree(root)
    for obj in nodes:
        mats = _assigned_materials(obj)
        if mats and all(is_glass_shader(metadata.get_material_shader_name(m)) for m in mats):
            result.append(obj)
    return result


def find_reticle_objects(
    root: bpy.types.Object,
    *,
    subtree: Sequence[bpy.types.Object] | None = None,
) -> list[bpy.types.Object]:
    """Mesh objects whose assigned materials all match OpticSight / Collimator."""
    result: list[bpy.types.Object] = []
    nodes = subtree if subtree is not None else metadata.iter_subtree(root)
    for obj in nodes:
        mats = _assigned_materials(obj)
        if mats and all(is_reticle_shader(metadata.get_material_shader_name(m)) for m in mats):
            result.append(obj)
    return result


_CATEGORY_OBJECT_CACHE: dict[tuple[int, int, int, int], dict[str, tuple[bpy.types.Object, ...]]] = {}


def _clear_category_cache() -> None:
    _CATEGORY_OBJECT_CACHE.clear()


metadata.register_cache_invalidator(_clear_category_cache)


def invalidate_ui_cache() -> None:
    """Clears all lightweight Panel.draw() caches after hierarchy/import mutations."""
    metadata.invalidate_ui_cache()


def register_handlers() -> None:
    metadata.register_handlers()


def unregister_handlers() -> None:
    metadata.unregister_handlers()


def get_cached_category_objects(root: bpy.types.Object, category: str) -> list[bpy.types.Object]:
    """Fast Panel.draw()-safe lookup of category objects (cleared on lifecycle/structural updates)."""
    cache_key = metadata.get_cache_stamp(root.as_pointer())
    entry = _CATEGORY_OBJECT_CACHE.get(cache_key)
    if entry is not None:
        objs = entry.get(category)
        if objs is None:
            return get_category_objects(root, category)
        if metadata.are_valid_ids(objs):
            return list(objs)
        metadata.invalidate_ui_cache()
        cache_key = metadata.get_cache_stamp(root.as_pointer())

    if len(_CATEGORY_OBJECT_CACHE) > 16:
        _CATEGORY_OBJECT_CACHE.clear()

    cmap = metadata.build_children_map()
    subtree = tuple(metadata.iter_subtree(root, children_map=cmap))
    entry = {
        "BASE_INTERNALS": tuple(find_base_internals(root, children_map=cmap)),
        "ATTACHMENTS": tuple(find_attachment_meshes(root, children_map=cmap)),
        "GLASS": tuple(find_glass_objects(root, subtree=subtree)),
        "RETICLES": tuple(find_reticle_objects(root, subtree=subtree)),
    }
    _CATEGORY_OBJECT_CACHE[cache_key] = entry

    objs = entry.get(category)
    if objs is None:
        return get_category_objects(root, category)
    return list(objs)


def get_category_objects(root: bpy.types.Object, category: str) -> list[bpy.types.Object]:
    if category == "BASE_INTERNALS":
        return find_base_internals(root)
    if category == "ATTACHMENTS":
        return find_attachment_meshes(root)
    if category == "GLASS":
        return find_glass_objects(root)
    if category == "RETICLES":
        return find_reticle_objects(root)
    raise ValueError(f"Unknown visibility category: {category!r}")


def is_object_hidden(obj: bpy.types.Object, view_layer: bpy.types.ViewLayer | None = None) -> bool:
    """True when obj is hidden either globally (hide_viewport) or via Blender's H-key ViewLayer state."""
    if obj.hide_viewport:
        return True
    vl = view_layer if view_layer is not None else getattr(bpy.context, "view_layer", None)
    if vl is not None:
        try:
            if obj.hide_get(view_layer=vl):
                return True
        except RuntimeError:
            return False
    return False


def _set_object_visibility(
    obj: bpy.types.Object,
    visible: bool,
    view_layer: bpy.types.ViewLayer | None = None,
) -> None:
    obj.hide_viewport = not visible
    obj.hide_render = not visible
    vl = view_layer if view_layer is not None else getattr(bpy.context, "view_layer", None)
    if vl is not None and obj.name in vl.objects:
        obj.hide_set(not visible, view_layer=vl)


def set_category_visibility(
    root: bpy.types.Object,
    category: str,
    action: str = "TOGGLE",
    view_layer: bpy.types.ViewLayer | None = None,
) -> tuple[bool, int]:
    """Shows, hides, or toggles a deterministic part visibility category.

    Handles both hide_viewport and Blender's H-key ViewLayer hide_set state safely.
    Returns (new_visible_state, affected_count).
    """
    objs = get_category_objects(root, category)
    if not objs:
        return (True, 0)

    vl = view_layer if view_layer is not None else getattr(bpy.context, "view_layer", None)
    if action == "SHOW":
        target_visible = True
    elif action == "HIDE":
        target_visible = False
    else:
        any_hidden = any(is_object_hidden(obj, vl) for obj in objs)
        target_visible = any_hidden

    for obj in objs:
        _set_object_visibility(obj, target_visible, vl)

    return (target_visible, len(objs))


def show_all_meshes(root: bpy.types.Object, view_layer: bpy.types.ViewLayer | None = None) -> int:
    """Restores viewport, ViewLayer (H-key), and render visibility on all MESH objects under root."""
    vl = view_layer if view_layer is not None else getattr(bpy.context, "view_layer", None)
    count = 0
    for obj in metadata.iter_subtree(root):
        if obj.type == "MESH":
            _set_object_visibility(obj, True, vl)
            count += 1
    return count


def _count_socket_depth(obj: bpy.types.Object, root: bpy.types.Object) -> int:
    depth = 0
    cur = obj.parent
    visited: set[int] = set()
    while cur is not None and cur != root:
        ptr = cur.as_pointer()
        if ptr in visited:
            break
        visited.add(ptr)
        if metadata.is_mod_socket(cur):
            depth += 1
        cur = cur.parent
    return depth


def _collect_explodable_targets(root: bpy.types.Object) -> list[bpy.types.Object]:
    """Collects attachments and base internals that participate in exploded views."""
    targets: list[bpy.types.Object] = []
    seen: set[int] = set()

    def _add(obj: bpy.types.Object) -> None:
        if obj == root:
            return
        ptr = obj.as_pointer()
        if ptr not in seen:
            seen.add(ptr)
            targets.append(obj)

    cmap = metadata.build_children_map()
    for internal_obj in find_base_internals(root, children_map=cmap):
        _add(internal_obj)

    for sock in metadata.iter_item_sockets(root, children_map=cmap):
        if sock.type == "MESH":
            _add(sock)
            continue
        occupants = metadata.get_socket_direct_occupants(sock, children_map=cmap)
        for occ in occupants:
            _add(occ)

    return targets


def _compute_part_world_center(obj: bpy.types.Object) -> Vector:
    bounds = metadata.compute_subtree_world_aabb(obj)
    if bounds is not None:
        return (bounds[0] + bounds[1]) * 0.5
    return metadata.compute_world_matrix(obj).translation.copy()


def _snapshot_explode_vectors_at_rest(root: bpy.types.Object, targets: list[bpy.types.Object]) -> None:
    """Snapshots rest local location and parent-local outward explode vectors before displacement."""
    if not targets:
        return

    item_bounds = metadata.compute_subtree_world_aabb(root)
    if item_bounds is not None:
        item_center = (item_bounds[0] + item_bounds[1]) * 0.5
        item_diag = (item_bounds[1] - item_bounds[0]).length
    else:
        item_center = metadata.compute_world_matrix(root).translation.copy()
        item_diag = 0.5

    base_dist = min(max(item_diag * 0.35, 0.12), 0.45)

    # Compute all snapshots while all objects are still at rest so parent transforms are exact
    snapshots: list[tuple[bpy.types.Object, list[float], list[float]]] = []
    for idx, obj in enumerate(targets):
        if PROP_REST_LOC in obj and PROP_EXPLODE_VEC in obj:
            continue

        part_center = _compute_part_world_center(obj)
        world_delta = part_center - item_center
        if world_delta.length > 1e-5:
            world_dir = world_delta.normalized()
        else:
            world_dir = _FALLBACK_AXES[idx % len(_FALLBACK_AXES)].copy()

        depth = _count_socket_depth(obj, root)
        world_vec = world_dir * (base_dist * (1.0 + 0.15 * depth))

        if obj.parent is not None:
            parent_to_world = metadata.compute_world_matrix(obj.parent) @ obj.matrix_parent_inverse
            rot_scale = parent_to_world.to_3x3()
            if abs(rot_scale.determinant()) > 1e-12:
                local_vec = parent_to_world.inverted().to_3x3() @ world_vec
            else:
                local_vec = world_vec.copy()
        else:
            local_vec = world_vec.copy()

        rest_loc = [float(obj.location.x), float(obj.location.y), float(obj.location.z)]
        explode_vec = [float(local_vec.x), float(local_vec.y), float(local_vec.z)]
        snapshots.append((obj, rest_loc, explode_vec))

    for obj, rest_loc, explode_vec in snapshots:
        obj[PROP_REST_LOC] = rest_loc
        obj[PROP_EXPLODE_VEC] = explode_vec


def get_item_explode_factor(root: bpy.types.Object | None) -> float:
    if root is None or PROP_EXPLODE_FACTOR not in root:
        return 0.0
    try:
        return max(0.0, min(1.0, float(root[PROP_EXPLODE_FACTOR])))
    except (TypeError, ValueError):
        return 0.0


def reset_item_explode(root: bpy.types.Object | None, context: bpy.types.Context | None = None) -> int:
    """Restores all snapshotted rest locations under root and deletes explode custom properties."""
    if root is None:
        return 0

    restored = 0
    for obj in metadata.iter_subtree(root):
        if PROP_REST_LOC in obj:
            raw_loc = obj[PROP_REST_LOC]
            if len(raw_loc) == 3:
                obj.location = Vector((float(raw_loc[0]), float(raw_loc[1]), float(raw_loc[2])))
                restored += 1
            del obj[PROP_REST_LOC]
        if PROP_EXPLODE_VEC in obj:
            del obj[PROP_EXPLODE_VEC]

    root[PROP_EXPLODE_FACTOR] = 0.0
    if context is not None and getattr(context, "view_layer", None) is not None:
        context.view_layer.update()
    return restored


def set_item_explode_factor(
    context: bpy.types.Context | None,
    root: bpy.types.Object | None,
    factor: float,
) -> float:
    """Applies a non-destructive exploded view factor (0.0..1.0) on root."""
    if root is None:
        return 0.0

    clamped = max(0.0, min(1.0, float(factor)))
    if clamped <= EXPLODE_EPS:
        reset_item_explode(root, context=context)
        return 0.0

    if context is not None and getattr(context, "view_layer", None) is not None:
        context.view_layer.update()

    targets = _collect_explodable_targets(root)
    _snapshot_explode_vectors_at_rest(root, targets)

    for obj in metadata.iter_subtree(root):
        if PROP_REST_LOC not in obj or PROP_EXPLODE_VEC not in obj:
            continue
        raw_rest = obj[PROP_REST_LOC]
        raw_vec = obj[PROP_EXPLODE_VEC]
        if len(raw_rest) != 3 or len(raw_vec) != 3:
            continue
        rest = Vector((float(raw_rest[0]), float(raw_rest[1]), float(raw_rest[2])))
        vec = Vector((float(raw_vec[0]), float(raw_vec[1]), float(raw_vec[2])))
        obj.location = rest + vec * clamped

    root[PROP_EXPLODE_FACTOR] = clamped
    metadata.remember_active_item(context, root)
    if context is not None and getattr(context, "view_layer", None) is not None:
        context.view_layer.update()
    return clamped


class INSPECTEXPORT_OT_reset_explode(bpy.types.Operator):
    bl_idname = "inspect_export.reset_explode"
    bl_label = "Reset Explode"
    bl_description = "Restore all exploded parts to their exact rest transforms and clear snapshots"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            cls.poll_message_set("Import an InspectExport item first")
            return False
        if get_item_explode_factor(root) <= EXPLODE_EPS:
            cls.poll_message_set("Item is already at rest pose")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        restored = reset_item_explode(root, context=context)
        self.report({"INFO"}, f"Reset explode on {metadata.strip_blender_dup_suffix(root.name)} ({restored} part(s))")
        return {"FINISHED"}


class INSPECTEXPORT_OT_toggle_visibility(bpy.types.Operator):
    bl_idname = "inspect_export.toggle_visibility"
    bl_label = "Toggle Part Visibility"
    bl_description = "Toggle viewport visibility for a category of weapon/item parts"
    bl_options = {"REGISTER", "UNDO"}

    category: EnumProperty(
        name="Category",
        items=(
            ("BASE_INTERNALS", "Internals", "Base weapon internal parts (bolt, carrier, trigger group, hammer)"),
            ("ATTACHMENTS", "Attachments", "Mounted mod_* attachment meshes"),
            ("GLASS", "Glass/Lenses", "Optic glass, DepthZwrite, and back-lens meshes"),
            ("RETICLES", "Reticles", "OpticSight and Collimator reticle meshes"),
        ),
        default="BASE_INTERNALS",
    )
    action: EnumProperty(
        name="Action",
        items=(
            ("TOGGLE", "Toggle", "Toggle category visibility"),
            ("SHOW", "Show", "Show category"),
            ("HIDE", "Hide", "Hide category"),
        ),
        default="TOGGLE",
    )

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        metadata.remember_active_item(context, root)
        visible, count = set_category_visibility(root, self.category, action=self.action, view_layer=context.view_layer)
        if count == 0:
            self.report({"INFO"}, f"No matching objects for {self.category.replace('_', ' ').title()}")
            return {"FINISHED"}

        state_word = "Shown" if visible else "Hidden"
        self.report({"INFO"}, f"{state_word} {count} object(s) in {self.category.replace('_', ' ').title()}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_show_all_meshes(bpy.types.Operator):
    bl_idname = "inspect_export.show_all_meshes"
    bl_label = "Show All Meshes"
    bl_description = "Unhide every mesh object on the active InspectExport item"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            cls.poll_message_set("Import an InspectExport item first")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        count = show_all_meshes(root, view_layer=context.view_layer)
        self.report({"INFO"}, f"Unhid {count} mesh object(s)")
        return {"FINISHED"}


CLASSES = (
    INSPECTEXPORT_OT_reset_explode,
    INSPECTEXPORT_OT_toggle_visibility,
    INSPECTEXPORT_OT_show_all_meshes,
)
