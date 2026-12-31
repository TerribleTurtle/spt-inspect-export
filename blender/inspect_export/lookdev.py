"""Idempotent studio lookdev rig, analytical AABB framing, and reversible material helpers."""

import json
import math
from collections.abc import Callable
from dataclasses import dataclass

import bpy
from bpy.props import EnumProperty
from mathutils import Vector

from . import importer, inspection, metadata

STUDIO_COLLECTION_NAME = "InspectExport_Studio"
STUDIO_BACKDROP_MESH_NAME = "InspectExport_Backdrop_Mesh"
STUDIO_BACKDROP_MAT_NAME = "InspectExport_Backdrop_Mat"
STUDIO_WORLD_NAME = "InspectExport_Studio_World"

STUDIO_VIEW_DIR = Vector((0.72, -1.0, 0.34)).normalized()

PROP_STUDIO_ROLE = "ie_studio_role"
PROP_ORIG_MAT = "ie_orig_mat"
PROP_HELPER_TAG = "ie_mat_helper"
PROP_ORIG_PART_MATS = "ie_orig_part_mats"
PROP_PART_MAT_CLONE = "ie_part_mat_clone"

PROP_ITEM_ROUGHNESS_MULT = "ie_mat_roughness_mult"
PROP_ITEM_DETAIL_SHARPNESS = "ie_mat_detail_sharpness"
PROP_ITEM_GLASS_TRANS = "ie_mat_glass_transmission"
PROP_ITEM_GLASS_OPACITY = "ie_mat_glass_opacity"

DEFAULT_ROUGHNESS_MULT = 1.0
DEFAULT_DETAIL_SHARPNESS = 1.0
DEFAULT_GLASS_TRANS = 0.92
DEFAULT_GLASS_OPACITY = 0.15

_TRACKED_BSDF_SOCKETS = ("Roughness", "Transmission Weight", "Alpha")


def _ensure_node_tree(id_block: bpy.types.Material | bpy.types.World) -> bpy.types.NodeTree | None:
    """Returns node_tree without touching deprecated use_nodes when node_tree already exists."""
    if id_block.node_tree is None and hasattr(id_block, "use_nodes"):
        id_block.use_nodes = True
    return id_block.node_tree


def _find_principled_bsdf(mat: bpy.types.Material) -> bpy.types.Node | None:
    tree = mat.node_tree
    if tree is None:
        return None
    return next((n for n in tree.nodes if n.type == "BSDF_PRINCIPLED"), None)


def _find_normal_map_node(mat: bpy.types.Material) -> bpy.types.Node | None:
    bsdf = _find_principled_bsdf(mat)
    if bsdf is None or "Normal" not in bsdf.inputs:
        return None
    normal_input = bsdf.inputs["Normal"]
    if not normal_input.is_linked or not normal_input.links:
        return None
    nm = normal_input.links[0].from_node
    if nm.type == "NORMAL_MAP" and "Strength" in nm.inputs:
        return nm
    return None


def has_principled_bsdf(mat: bpy.types.Material) -> bool:
    return _find_principled_bsdf(mat) is not None


def has_normal_map_node(mat: bpy.types.Material) -> bool:
    return _find_normal_map_node(mat) is not None


def _get_or_create_studio_collection(context: bpy.types.Context) -> bpy.types.Collection:
    col = bpy.data.collections.get(STUDIO_COLLECTION_NAME)
    if col is None:
        col = bpy.data.collections.new(STUDIO_COLLECTION_NAME)
    if col.name not in context.scene.collection.children:
        context.scene.collection.children.link(col)
    return col


def _find_studio_object(role: str) -> bpy.types.Object | None:
    for obj in bpy.data.objects:
        if obj.get(PROP_STUDIO_ROLE) == role:
            return obj
    return None


def _upsert_area_light(
    studio_col: bpy.types.Collection,
    role: str,
    name: str,
    location: Vector,
    target: Vector,
    energy: float,
    size_x: float,
    size_y: float,
    color: tuple[float, float, float],
) -> bpy.types.Object:
    obj = _find_studio_object(role)
    if obj is None or obj.type != "LIGHT":
        light_data = bpy.data.lights.new(name=f"{name}_Data", type="AREA")
        obj = bpy.data.objects.new(name=name, object_data=light_data)
        obj[PROP_STUDIO_ROLE] = role
    else:
        light_data = obj.data
        light_data.type = "AREA"

    light_data.shape = "RECTANGLE"
    light_data.size = max(0.05, size_x)
    light_data.size_y = max(0.05, size_y)
    light_data.energy = max(1.0, energy)
    light_data.color = color

    obj.location = location
    direction = target - location
    if direction.length > 1e-6:
        obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()

    importer.move_objects_to_collection([obj], studio_col)
    return obj


def _get_or_create_backdrop_material() -> bpy.types.Material:
    mat = bpy.data.materials.get(STUDIO_BACKDROP_MAT_NAME)
    if mat is None:
        mat = bpy.data.materials.new(name=STUDIO_BACKDROP_MAT_NAME)
    tree = _ensure_node_tree(mat)
    if tree is not None:
        bsdf = _find_principled_bsdf(mat)
        if bsdf is not None:
            bsdf.inputs["Base Color"].default_value = (0.14, 0.15, 0.17, 1.0)
            bsdf.inputs["Roughness"].default_value = 0.85
            if "Specular IOR Level" in bsdf.inputs:
                bsdf.inputs["Specular IOR Level"].default_value = 0.2
    return mat


def _build_cyclorama_mesh(mesh: bpy.types.Mesh) -> None:
    """Builds a wide unit-scale studio floor + smooth curved backdrop riser along +Y."""
    half_w = 2.6
    front_y = -2.2
    curve_start_y = 0.45
    curve_radius = 0.85
    top_z = 2.6
    segments = 8

    profile_yz: list[tuple[float, float]] = [(front_y, 0.0), (curve_start_y, 0.0)]
    for i in range(1, segments + 1):
        angle = (math.pi * 0.5) * (i / segments)
        y = curve_start_y + math.sin(angle) * curve_radius
        z = curve_radius - math.cos(angle) * curve_radius
        profile_yz.append((y, z))
    profile_yz.append((curve_start_y + curve_radius, top_z))

    verts: list[tuple[float, float, float]] = []
    for y, z in profile_yz:
        verts.append((-half_w, y, z))
        verts.append((half_w, y, z))

    faces: list[tuple[int, int, int, int]] = []
    for i in range(len(profile_yz) - 1):
        a = i * 2
        b = a + 1
        c = a + 3
        d = a + 2
        faces.append((a, b, c, d))

    mesh.clear_geometry()
    mesh.from_pydata(verts, [], faces)
    mesh.update()
    for poly in mesh.polygons:
        poly.use_smooth = True


def _sync_backdrop_transform(
    backdrop: bpy.types.Object,
    center: Vector,
    floor_z: float,
    radius: float,
) -> None:
    # Rotate local +Y curved riser to sit squarely behind the subject along camera forward XY
    look_x = -STUDIO_VIEW_DIR.x
    look_y = -STUDIO_VIEW_DIR.y
    backdrop_yaw = math.atan2(-look_x, look_y)

    scale = max(radius * 4.5, 1.5)
    backdrop.location = Vector((center.x, center.y, floor_z - 0.002))
    backdrop.rotation_euler = (0.0, 0.0, backdrop_yaw)
    backdrop.scale = Vector((scale, scale, scale))


def _upsert_backdrop(
    studio_col: bpy.types.Collection,
    center: Vector,
    floor_z: float,
    radius: float,
) -> bpy.types.Object:
    obj = _find_studio_object("backdrop")
    if obj is None or obj.type != "MESH":
        mesh = bpy.data.meshes.get(STUDIO_BACKDROP_MESH_NAME) or bpy.data.meshes.new(STUDIO_BACKDROP_MESH_NAME)
        _build_cyclorama_mesh(mesh)
        obj = bpy.data.objects.new(name="InspectExport_Backdrop", object_data=mesh)
        obj[PROP_STUDIO_ROLE] = "backdrop"
    elif isinstance(obj.data, bpy.types.Mesh):
        _build_cyclorama_mesh(obj.data)

    mat = _get_or_create_backdrop_material()
    if obj.data.materials:
        obj.data.materials[0] = mat
    else:
        obj.data.materials.append(mat)

    _sync_backdrop_transform(obj, center=center, floor_z=floor_z, radius=radius)
    obj.hide_select = True
    importer.move_objects_to_collection([obj], studio_col)
    return obj


def _upsert_studio_world(context: bpy.types.Context) -> bpy.types.World:
    world = bpy.data.worlds.get(STUDIO_WORLD_NAME)
    if world is None:
        world = bpy.data.worlds.new(name=STUDIO_WORLD_NAME)
    tree = _ensure_node_tree(world)
    if tree is not None:
        bg = next((n for n in tree.nodes if n.type == "BACKGROUND"), None)
        if bg is not None:
            bg.inputs["Color"].default_value = (0.05, 0.055, 0.065, 1.0)
            bg.inputs["Strength"].default_value = 0.35
    context.scene.world = world
    return world


def _upsert_studio_camera(studio_col: bpy.types.Collection) -> bpy.types.Object:
    obj = _find_studio_object("camera")
    if obj is None or obj.type != "CAMERA":
        cam_data = bpy.data.cameras.new(name="InspectExport_Camera_Data")
        obj = bpy.data.objects.new(name="InspectExport_Camera", object_data=cam_data)
        obj[PROP_STUDIO_ROLE] = "camera"
    else:
        cam_data = obj.data

    cam_data.lens = 50.0
    cam_data.sensor_width = 36.0
    importer.move_objects_to_collection([obj], studio_col)
    return obj


def _compute_camera_tan_half_fov(
    scene: bpy.types.Scene,
    cam_data: bpy.types.Camera,
) -> tuple[float, float]:
    res_x = max(1, scene.render.resolution_x)
    res_y = max(1, scene.render.resolution_y)
    px_x = max(1e-6, scene.render.pixel_aspect_x)
    px_y = max(1e-6, scene.render.pixel_aspect_y)
    aspect = (res_x * px_x) / (res_y * px_y)

    lens = max(1e-3, float(cam_data.lens))
    sensor_fit = cam_data.sensor_fit
    if sensor_fit == "VERTICAL" or (sensor_fit == "AUTO" and aspect < 1.0):
        tan_y = (float(cam_data.sensor_height) * 0.5) / lens
        tan_x = tan_y * aspect
    else:
        tan_x = (float(cam_data.sensor_width) * 0.5) / lens
        tan_y = tan_x / aspect

    return (max(tan_x, 1e-4), max(tan_y, 1e-4))


def frame_active_item(
    context: bpy.types.Context,
    root: bpy.types.Object | None,
    camera: bpy.types.Object | None = None,
    *,
    padding: float = 1.25,
) -> bool:
    """Analytically frames root's world AABB in camera without calling bpy.ops.view3d.*."""
    cam_obj = camera if camera is not None else context.scene.camera
    if cam_obj is None or cam_obj.type != "CAMERA" or root is None:
        return False

    bounds = metadata.compute_subtree_world_aabb(root)
    if bounds is None:
        return False

    min_v, max_v = bounds
    center = (min_v + max_v) * 0.5
    corners = (
        Vector((min_v.x, min_v.y, min_v.z)),
        Vector((max_v.x, min_v.y, min_v.z)),
        Vector((min_v.x, max_v.y, min_v.z)),
        Vector((max_v.x, max_v.y, min_v.z)),
        Vector((min_v.x, min_v.y, max_v.z)),
        Vector((max_v.x, min_v.y, max_v.z)),
        Vector((min_v.x, max_v.y, max_v.z)),
        Vector((max_v.x, max_v.y, max_v.z)),
    )

    view_dir = STUDIO_VIEW_DIR
    rot_quat = (-view_dir).to_track_quat("-Z", "Y")
    cam_right = rot_quat @ Vector((1.0, 0.0, 0.0))
    cam_up = rot_quat @ Vector((0.0, 1.0, 0.0))
    cam_back = rot_quat @ Vector((0.0, 0.0, 1.0))

    tan_x, tan_y = _compute_camera_tan_half_fov(context.scene, cam_obj.data)
    safe_padding = max(1.05, float(padding))

    required_dist = 0.05
    for corner in corners:
        rel = corner - center
        x = abs(rel.dot(cam_right))
        y = abs(rel.dot(cam_up))
        z = rel.dot(cam_back)
        needed = z + max(x / tan_x, y / tan_y) * safe_padding
        if needed > required_dist:
            required_dist = needed

    cam_obj.location = center + cam_back * required_dist
    cam_obj.rotation_euler = rot_quat.to_euler()
    cam_obj.data.clip_start = max(0.005, required_dist * 0.02)
    cam_obj.data.clip_end = max(100.0, required_dist * 25.0)
    context.view_layer.update()
    return True


def setup_studio(context: bpy.types.Context, root: bpy.types.Object | None = None) -> bpy.types.Collection:
    """Idempotently creates/updates the 3-point InspectExport_Studio rig and frames root."""
    target_root = root if root is not None else metadata.resolve_active_item_root(context)
    bounds = metadata.compute_subtree_world_aabb(target_root) if target_root is not None else None
    if bounds is not None:
        min_v, max_v = bounds
        center = (min_v + max_v) * 0.5
        radius = max((max_v - min_v).length * 0.5, 0.25)
        floor_z = min_v.z
    else:
        center = Vector((0.0, 0.0, 0.0))
        radius = 0.5
        floor_z = -0.25

    studio_col = _get_or_create_studio_collection(context)
    _upsert_studio_world(context)

    energy_scale = max(radius * radius, 0.15)
    _upsert_area_light(
        studio_col,
        role="key_light",
        name="InspectExport_KeyLight",
        location=center + Vector((1.6, -1.8, 1.4)) * radius,
        target=center,
        energy=80.0 * energy_scale,
        size_x=1.6 * radius,
        size_y=1.0 * radius,
        color=(1.0, 0.96, 0.91),
    )
    _upsert_area_light(
        studio_col,
        role="fill_light",
        name="InspectExport_FillLight",
        location=center + Vector((-1.9, -1.3, 0.8)) * radius,
        target=center,
        energy=35.0 * energy_scale,
        size_x=2.0 * radius,
        size_y=1.2 * radius,
        color=(0.90, 0.95, 1.0),
    )
    _upsert_area_light(
        studio_col,
        role="rim_light",
        name="InspectExport_RimLight",
        location=center + Vector((-0.6, 2.0, 1.5)) * radius,
        target=center,
        energy=65.0 * energy_scale,
        size_x=1.8 * radius,
        size_y=0.8 * radius,
        color=(0.97, 0.98, 1.0),
    )
    _upsert_backdrop(studio_col, center=center, floor_z=floor_z, radius=radius)

    cam_obj = _upsert_studio_camera(studio_col)
    context.scene.camera = cam_obj
    if target_root is not None:
        metadata.remember_active_item(context, target_root)
        frame_active_item(context, target_root, camera=cam_obj)
    else:
        cam_obj.location = center + Vector((1.2, -1.6, 0.6))
        cam_obj.rotation_euler = (center - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
        context.view_layer.update()

    return studio_col


def _refresh_cycles_devices(cp: object) -> None:
    if hasattr(cp, "refresh_devices"):
        cp.refresh_devices()
    elif hasattr(cp, "get_devices"):
        cp.get_devices()


def _configure_cycles_gpu_if_available(context: bpy.types.Context) -> str:
    """Enables the fastest available Cycles GPU backend only when none is configured yet.

    Respects existing user compute_device_type and per-device toggles without overwriting them.
    """
    prefs_root = getattr(context, "preferences", None)
    cycles_addon = prefs_root.addons.get("cycles") if prefs_root is not None else None
    if cycles_addon is None or cycles_addon.preferences is None:
        return "CPU"

    cp = cycles_addon.preferences
    current_type = str(getattr(cp, "compute_device_type", "NONE"))
    if current_type != "NONE":
        _refresh_cycles_devices(cp)
        enabled_devs = [d for d in cp.devices if d.type == current_type and getattr(d, "use", False)]
        return current_type if enabled_devs else "CPU"

    for backend in ("OPTIX", "CUDA", "METAL", "HIP", "ONEAPI"):
        try:
            cp.compute_device_type = backend
        except TypeError:
            continue
        _refresh_cycles_devices(cp)
        gpu_devs = [d for d in cp.devices if d.type == backend]
        if gpu_devs:
            for dev in cp.devices:
                dev.use = dev.type == backend
            return backend

    cp.compute_device_type = "NONE"
    return "CPU"


def _apply_agx_look(scene: bpy.types.Scene, look_name: str) -> None:
    try:
        scene.view_settings.view_transform = "AgX"
        scene.view_settings.look = look_name
    except TypeError:
        # Custom OCIO configs may omit AgX looks; leave existing view settings intact
        pass


def _resolve_eevee_engine_id(scene: bpy.types.Scene) -> str:
    engine_prop = scene.render.bl_rna.properties.get("engine")
    if engine_prop is not None:
        enum_ids = {item.identifier for item in engine_prop.enum_items}
        if "BLENDER_EEVEE" in enum_ids:
            return "BLENDER_EEVEE"
        if "BLENDER_EEVEE_NEXT" in enum_ids:
            return "BLENDER_EEVEE_NEXT"
    return "BLENDER_EEVEE_NEXT" if bpy.app.version < (5, 0, 0) else "BLENDER_EEVEE"


def apply_render_preset(context: bpy.types.Context, preset: str) -> str:
    """Applies a portable 4K Cycles showcase or 1080p EEVEE preview render preset."""
    scene = context.scene
    if preset == "SHOWCASE_4K":
        scene.render.engine = "CYCLES"
        scene.render.resolution_x = 3840
        scene.render.resolution_y = 2160
        scene.render.resolution_percentage = 100

        backend = _configure_cycles_gpu_if_available(context)
        scene.cycles.device = "GPU" if backend != "CPU" else "CPU"
        scene.cycles.samples = 128
        scene.cycles.use_adaptive_sampling = True
        scene.cycles.adaptive_threshold = 0.01
        scene.cycles.use_denoising = True
        if hasattr(scene.cycles, "filter_width"):
            scene.cycles.filter_width = 1.0
        _apply_agx_look(scene, "AgX - Medium High Contrast")
        return f"4K Cycles ({backend}, 128 adaptive samples, denoised, AgX)"

    if preset == "FAST_PREVIEW":
        scene.render.engine = _resolve_eevee_engine_id(scene)
        scene.render.resolution_x = 1920
        scene.render.resolution_y = 1080
        scene.render.resolution_percentage = 100
        eevee = getattr(scene, "eevee", None)
        if eevee is not None and hasattr(eevee, "use_raytracing"):
            eevee.use_raytracing = True
        importer.configure_eevee_glass_materials(list(scene.objects))
        _apply_agx_look(scene, "AgX - Medium High Contrast")
        return "1080p EEVEE Fast Preview (AgX)"

    raise ValueError(f"Unknown render preset: {preset!r}")


# --- Reversible Material Helpers ---


@dataclass(frozen=True)
class MaterialScopeSummary:
    all_mats: tuple[bpy.types.Material, ...]
    weapon_mats: tuple[bpy.types.Material, ...]
    glass_mats: tuple[bpy.types.Material, ...]


_EMPTY_MATERIAL_SUMMARY = MaterialScopeSummary(all_mats=(), weapon_mats=(), glass_mats=())
_MATERIAL_SUMMARY_CACHE: dict[tuple[int, int, int, int, int], MaterialScopeSummary] = {}


def _clear_material_cache() -> None:
    _MATERIAL_SUMMARY_CACHE.clear()


metadata.register_cache_invalidator(_clear_material_cache)


def get_cached_material_summary(
    root: bpy.types.Object | None,
    *,
    part_only: bpy.types.Object | None = None,
) -> MaterialScopeSummary:
    """Fast Panel.draw()-safe cached weapon/glass material classification for root or a single part."""
    if root is None and (part_only is None or part_only.type != "MESH"):
        return _EMPTY_MATERIAL_SUMMARY

    root_ptr = root.as_pointer() if root is not None else 0
    part_ptr = part_only.as_pointer() if (part_only is not None and part_only.type == "MESH") else 0
    cache_key = (part_ptr, *metadata.get_cache_stamp(root_ptr))

    cached = _MATERIAL_SUMMARY_CACHE.get(cache_key)
    if cached is not None:
        if metadata.are_valid_ids(cached.all_mats):
            return cached
        metadata.invalidate_ui_cache()
        cache_key = (part_ptr, *metadata.get_cache_stamp(root_ptr))

    if len(_MATERIAL_SUMMARY_CACHE) > 32:
        _MATERIAL_SUMMARY_CACHE.clear()

    if part_only is not None and part_only.type == "MESH":
        objs: tuple[bpy.types.Object, ...] = (part_only,)
    elif root is not None:
        objs = metadata.get_cached_subtree(root)
    else:
        objs = ()

    seen: set[int] = set()
    all_mats: list[bpy.types.Material] = []
    weapon_mats: list[bpy.types.Material] = []
    glass_mats: list[bpy.types.Material] = []
    for obj in objs:
        if obj.type != "MESH":
            continue
        for slot in obj.material_slots:
            mat = slot.material
            if mat is None:
                continue
            ptr = mat.as_pointer()
            if ptr in seen:
                continue
            seen.add(ptr)
            all_mats.append(mat)
            if is_weapon_material(mat):
                weapon_mats.append(mat)
            elif is_glass_material(mat):
                glass_mats.append(mat)

    summary = MaterialScopeSummary(
        all_mats=tuple(all_mats),
        weapon_mats=tuple(weapon_mats),
        glass_mats=tuple(glass_mats),
    )
    _MATERIAL_SUMMARY_CACHE[cache_key] = summary
    return summary


def collect_item_materials(
    root: bpy.types.Object | None,
    *,
    part_only: bpy.types.Object | None = None,
) -> list[bpy.types.Material]:
    """Collects unique non-None materials assigned to root's subtree (or a single selected mesh)."""
    return list(get_cached_material_summary(root, part_only=part_only).all_mats)


def _is_material_shared_with_other_objects(mat: bpy.types.Material, part: bpy.types.Object) -> bool:
    mat_ptr = mat.as_pointer()
    part_ptr = part.as_pointer()
    for obj in bpy.data.objects:
        if obj.type != "MESH" or obj.as_pointer() == part_ptr:
            continue
        if any(slot.material is not None and slot.material.as_pointer() == mat_ptr for slot in obj.material_slots):
            return True
    return False


def _ensure_isolated_part_materials(
    part: bpy.types.Object | None,
    *,
    is_glass: bool,
    require_normal_map: bool = False,
) -> None:
    """Clones shared materials onto per-object slots so Selected Part tweaks never mutate sibling parts."""
    if part is None or part.type != "MESH":
        return

    orig_map: dict[str, dict[str, str]] = {}
    if PROP_ORIG_PART_MATS in part and isinstance(part[PROP_ORIG_PART_MATS], str):
        parsed = json.loads(part[PROP_ORIG_PART_MATS])
        if isinstance(parsed, dict):
            orig_map = parsed

    changed = False
    for idx, slot in enumerate(part.material_slots):
        mat = slot.material
        if mat is None:
            continue
        matches = is_glass_material(mat) if is_glass else is_weapon_material(mat)
        if not matches:
            continue
        if require_normal_map and _find_normal_map_node(mat) is None:
            continue
        if mat.get(PROP_PART_MAT_CLONE) == part.name:
            continue
        if not _is_material_shared_with_other_objects(mat, part):
            continue

        key = str(idx)
        if key not in orig_map:
            orig_map[key] = {"mat": mat.name, "link": str(slot.link)}

        cloned = mat.copy()
        cloned.name = f"{metadata.strip_blender_dup_suffix(mat.name)}__{metadata.strip_blender_dup_suffix(part.name)}"
        cloned[PROP_PART_MAT_CLONE] = part.name
        slot.link = "OBJECT"
        slot.material = cloned
        changed = True

    if changed:
        part[PROP_ORIG_PART_MATS] = json.dumps(orig_map)
        metadata.invalidate_ui_cache()


def _restore_part_isolated_materials(part: bpy.types.Object, *, only_unmodified_clones: bool) -> int:
    """Restores per-object isolated material clones back to their original shared material slots."""
    if PROP_ORIG_PART_MATS not in part or not isinstance(part[PROP_ORIG_PART_MATS], str):
        return 0

    orig_map = json.loads(part[PROP_ORIG_PART_MATS])
    if not isinstance(orig_map, dict):
        del part[PROP_ORIG_PART_MATS]
        return 0

    restored = 0
    remaining: dict[str, dict[str, str]] = {}
    clones_to_prune: list[bpy.types.Material] = []

    for idx_str, info in orig_map.items():
        if not isinstance(info, dict):
            continue
        idx = int(idx_str)
        if not (0 <= idx < len(part.material_slots)):
            continue
        slot = part.material_slots[idx]
        cur_mat = slot.material
        if only_unmodified_clones and cur_mat is not None and any(k in cur_mat for k in _ALL_MAT_SLIDER_KEYS):
            remaining[idx_str] = info
            continue

        orig_mat = bpy.data.materials.get(str(info.get("mat", "")))
        orig_link = str(info.get("link", "DATA"))
        if cur_mat is not None and cur_mat.get(PROP_PART_MAT_CLONE) == part.name:
            clones_to_prune.append(cur_mat)
        slot.link = orig_link if orig_link in ("DATA", "OBJECT") else "DATA"
        if orig_mat is not None:
            slot.material = orig_mat
        restored += 1

    if remaining:
        part[PROP_ORIG_PART_MATS] = json.dumps(remaining)
    else:
        del part[PROP_ORIG_PART_MATS]

    for clone_mat in clones_to_prune:
        if clone_mat.users == 0:
            bpy.data.materials.remove(clone_mat)

    if restored > 0:
        metadata.invalidate_ui_cache()

    return restored


def resolve_material_scope_target(
    context: bpy.types.Context | None,
    root: bpy.types.Object | None,
) -> bpy.types.Object | None:
    """Returns the selected MESH part when scope is PART, or None to edit the whole item."""
    if context is None or root is None:
        return None
    state = getattr(context.scene, "inspect_export", None)
    if state is None or getattr(state, "material_target_scope", "ITEM") != "PART":
        return None
    active = getattr(context, "active_object", None)
    if active is None or active.type != "MESH":
        return None
    if metadata.resolve_item_root(active) != root:
        return None
    return active


def is_glass_material(mat: bpy.types.Material) -> bool:
    return inspection.is_glass_shader(metadata.get_material_shader_name(mat))


def is_weapon_material(mat: bpy.types.Material) -> bool:
    if metadata.get_inspect_export_extras(mat) is None:
        return False
    shader = metadata.get_material_shader_name(mat)
    return not inspection.is_glass_shader(shader) and not inspection.is_reticle_shader(shader)


def _snapshot_material_if_needed(mat: bpy.types.Material) -> dict[str, dict[str, object]] | None:
    if PROP_ORIG_MAT in mat:
        raw = mat[PROP_ORIG_MAT]
        if isinstance(raw, str):
            parsed = json.loads(raw)
            if isinstance(parsed, dict):
                return parsed

    bsdf = _find_principled_bsdf(mat)
    if bsdf is None:
        return None

    snapshot: dict[str, dict[str, object]] = {}
    for sock_name in _TRACKED_BSDF_SOCKETS:
        if sock_name not in bsdf.inputs:
            continue
        sock = bsdf.inputs[sock_name]
        link_info: dict[str, str] | None = None
        if sock.is_linked and sock.links:
            link = sock.links[0]
            link_info = {
                "from_node": link.from_node.name,
                "from_socket": link.from_socket.name,
                "from_socket_id": link.from_socket.identifier,
            }
        snapshot[sock_name] = {
            "default_value": float(sock.default_value),
            "link": link_info,
        }

    nm = _find_normal_map_node(mat)
    if nm is not None:
        snapshot["_normal_map"] = {
            "node": nm.name,
            "strength": float(nm.inputs["Strength"].default_value),
        }

    mat[PROP_ORIG_MAT] = json.dumps(snapshot)
    return snapshot


def _resolve_output_socket(node: bpy.types.Node, socket_id: str, socket_name: str) -> bpy.types.NodeSocket | None:
    for out_sock in node.outputs:
        if out_sock.identifier == socket_id:
            return out_sock
    return node.outputs.get(socket_name)


def _find_helper_node(tree: bpy.types.NodeTree, helper_role: str) -> bpy.types.Node | None:
    for node in tree.nodes:
        if node.get(PROP_HELPER_TAG) == helper_role:
            return node
    return None


def _apply_socket_adjustment(
    mat: bpy.types.Material,
    socket_name: str,
    helper_role: str,
    value: float,
    *,
    unlinked_multiply: bool,
) -> bool:
    tree = mat.node_tree
    bsdf = _find_principled_bsdf(mat)
    if tree is None or bsdf is None or socket_name not in bsdf.inputs:
        return False

    snapshot = _snapshot_material_if_needed(mat)
    if snapshot is None or socket_name not in snapshot:
        return False

    sock_info = snapshot[socket_name]
    bsdf_input = bsdf.inputs[socket_name]
    link_info = sock_info.get("link")

    if isinstance(link_info, dict):
        math_node = _find_helper_node(tree, helper_role)
        if math_node is None:
            from_node = tree.nodes.get(str(link_info["from_node"]))
            if from_node is None:
                return False
            from_sock = _resolve_output_socket(
                from_node,
                str(link_info.get("from_socket_id", "")),
                str(link_info["from_socket"]),
            )
            if from_sock is None:
                return False

            math_node = tree.nodes.new(type="ShaderNodeMath")
            math_node.name = f"IE_{helper_role}"
            math_node.label = f"IE {helper_role}"
            math_node.operation = "MULTIPLY"
            math_node.use_clamp = True
            math_node[PROP_HELPER_TAG] = helper_role
            math_node.location = (bsdf.location.x - 200.0, bsdf.location.y - 120.0)

            for existing_link in list(bsdf_input.links):
                tree.links.remove(existing_link)
            tree.links.new(from_sock, math_node.inputs[0])
            tree.links.new(math_node.outputs[0], bsdf_input)

        math_node.operation = "MULTIPLY"
        math_node.use_clamp = True
        math_node.inputs[1].default_value = max(0.0, float(value))
        return True

    orig_default = float(sock_info["default_value"])
    if unlinked_multiply:
        bsdf_input.default_value = max(0.0, min(1.0, orig_default * float(value)))
    else:
        bsdf_input.default_value = max(0.0, min(1.0, float(value)))
    return True


def apply_weapon_roughness(
    root: bpy.types.Object | None,
    multiplier: float,
    *,
    part_only: bpy.types.Object | None = None,
) -> int:
    if root is None:
        return 0
    _ensure_isolated_part_materials(part_only, is_glass=False)
    clamped = max(0.1, min(3.0, float(multiplier)))
    updated = 0
    for mat in collect_item_materials(root, part_only=part_only):
        if not is_weapon_material(mat):
            continue
        if _apply_socket_adjustment(
            mat,
            "Roughness",
            "weapon_roughness_mult",
            clamped,
            unlinked_multiply=True,
        ):
            mat[PROP_ITEM_ROUGHNESS_MULT] = clamped
            updated += 1
    return updated


def apply_detail_sharpness(
    root: bpy.types.Object | None,
    strength_mult: float,
    *,
    part_only: bpy.types.Object | None = None,
) -> int:
    """Reversibly scales Normal Map Strength on weapon materials to sharpen or soften surface detail."""
    if root is None:
        return 0
    _ensure_isolated_part_materials(part_only, is_glass=False, require_normal_map=True)
    clamped = max(0.0, min(2.5, float(strength_mult)))
    updated = 0
    for mat in collect_item_materials(root, part_only=part_only):
        if not is_weapon_material(mat) or mat.node_tree is None:
            continue
        if _find_normal_map_node(mat) is None:
            continue
        snapshot = _snapshot_material_if_needed(mat)
        if snapshot is None or "_normal_map" not in snapshot:
            continue
        nm_info = snapshot["_normal_map"]
        nm_node = mat.node_tree.nodes.get(str(nm_info.get("node", "")))
        if nm_node is None or "Strength" not in nm_node.inputs:
            continue
        orig_strength = float(nm_info.get("strength", 1.0))
        nm_node.inputs["Strength"].default_value = max(0.0, orig_strength * clamped)
        mat[PROP_ITEM_DETAIL_SHARPNESS] = clamped
        updated += 1
    return updated


def apply_glass_transmission(
    root: bpy.types.Object | None,
    transmission: float,
    *,
    part_only: bpy.types.Object | None = None,
) -> int:
    if root is None:
        return 0
    _ensure_isolated_part_materials(part_only, is_glass=True)
    clamped = max(0.0, min(1.0, float(transmission)))
    updated = 0
    for mat in collect_item_materials(root, part_only=part_only):
        if not is_glass_material(mat):
            continue
        if _apply_socket_adjustment(
            mat,
            "Transmission Weight",
            "glass_transmission",
            clamped,
            unlinked_multiply=False,
        ):
            mat[PROP_ITEM_GLASS_TRANS] = clamped
            updated += 1
    return updated


def apply_glass_opacity(
    root: bpy.types.Object | None,
    opacity: float,
    *,
    part_only: bpy.types.Object | None = None,
) -> int:
    if root is None:
        return 0
    _ensure_isolated_part_materials(part_only, is_glass=True)
    clamped = max(0.0, min(1.0, float(opacity)))
    updated = 0
    for mat in collect_item_materials(root, part_only=part_only):
        if not is_glass_material(mat):
            continue
        if _apply_socket_adjustment(
            mat,
            "Alpha",
            "glass_opacity",
            clamped,
            unlinked_multiply=False,
        ):
            mat[PROP_ITEM_GLASS_OPACITY] = clamped
            updated += 1
    return updated


def get_scope_material_slider(
    root: bpy.types.Object | None,
    prop_key: str,
    default: float,
    *,
    is_glass: bool,
    part_only: bpy.types.Object | None = None,
    predicate: Callable[[bpy.types.Material], bool] | None = None,
    bsdf_socket_name: str | None = None,
) -> float:
    """Reads live slider value directly from the first matching material in scope so PART/ITEM never desync.

    When predicate is supplied, skips materials that the corresponding setter would skip (e.g. normal-map-less
    materials for Detail Sharpness). When bsdf_socket_name is supplied and no slider property is stored yet,
    returns 1.0 for linked sockets (multiplier baseline) or the live BSDF socket default instead of a hardcoded default.
    """
    summary = get_cached_material_summary(root, part_only=part_only)
    target_mats = summary.glass_mats if is_glass else summary.weapon_mats
    for mat in target_mats:
        if predicate is not None and not predicate(mat):
            continue
        if prop_key in mat:
            try:
                return float(mat[prop_key])
            except (TypeError, ValueError):
                return default
        if bsdf_socket_name is not None:
            bsdf = _find_principled_bsdf(mat)
            if bsdf is not None and bsdf_socket_name in bsdf.inputs:
                sock = bsdf.inputs[bsdf_socket_name]
                if sock.is_linked:
                    return 1.0
                return max(0.0, min(1.0, float(sock.default_value)))
        return default
    return default


def has_modified_materials(root: bpy.types.Object | None) -> bool:
    """True if any material assigned to root currently carries reversible lookdev edits."""
    if root is None:
        return False
    if any(PROP_ORIG_PART_MATS in obj for obj in metadata.get_cached_subtree(root)):
        return True
    return any(PROP_ORIG_MAT in mat for mat in get_cached_material_summary(root).all_mats)


_SINGLE_PROP_RESET_MAP: dict[str, tuple[str, str | None, str, bool]] = {
    "ROUGHNESS": ("Roughness", "weapon_roughness_mult", PROP_ITEM_ROUGHNESS_MULT, False),
    "SHARPNESS": ("_normal_map", None, PROP_ITEM_DETAIL_SHARPNESS, False),
    "GLASS_TRANS": ("Transmission Weight", "glass_transmission", PROP_ITEM_GLASS_TRANS, True),
    "GLASS_OPACITY": ("Alpha", "glass_opacity", PROP_ITEM_GLASS_OPACITY, True),
}

_ALL_MAT_SLIDER_KEYS = (
    PROP_ITEM_ROUGHNESS_MULT,
    PROP_ITEM_DETAIL_SHARPNESS,
    PROP_ITEM_GLASS_TRANS,
    PROP_ITEM_GLASS_OPACITY,
)


def _restore_socket_from_snapshot(
    tree: bpy.types.NodeTree,
    bsdf: bpy.types.Node,
    sock_name: str,
    sock_info: object,
) -> None:
    if not isinstance(sock_info, dict):
        return
    if sock_name == "_normal_map":
        nm_node = tree.nodes.get(str(sock_info.get("node", "")))
        if nm_node is not None and "Strength" in nm_node.inputs:
            nm_node.inputs["Strength"].default_value = float(sock_info.get("strength", 1.0))
        return
    if sock_name not in bsdf.inputs:
        return
    bsdf_input = bsdf.inputs[sock_name]
    for existing_link in list(bsdf_input.links):
        tree.links.remove(existing_link)
    bsdf_input.default_value = float(sock_info["default_value"])

    link_info = sock_info.get("link")
    if isinstance(link_info, dict):
        from_node = tree.nodes.get(str(link_info["from_node"]))
        if from_node is not None:
            from_sock = _resolve_output_socket(
                from_node,
                str(link_info.get("from_socket_id", "")),
                str(link_info["from_socket"]),
            )
            if from_sock is not None:
                tree.links.new(from_sock, bsdf_input)


def reset_single_material_property(
    root: bpy.types.Object | None,
    prop_id: str,
    *,
    part_only: bpy.types.Object | None = None,
) -> int:
    """Restores one slider property from mat['ie_orig_mat'] without touching unmodified materials."""
    if root is None:
        return 0
    spec = _SINGLE_PROP_RESET_MAP.get(prop_id)
    if spec is None:
        raise ValueError(f"Unknown material property id: {prop_id!r}")

    sock_name, helper_role, mat_prop_key, is_glass = spec
    restored = 0
    for mat in collect_item_materials(root, part_only=part_only):
        matches = is_glass_material(mat) if is_glass else is_weapon_material(mat)
        if not matches or PROP_ORIG_MAT not in mat or mat_prop_key not in mat:
            continue

        raw = mat[PROP_ORIG_MAT]
        if not isinstance(raw, str):
            continue
        snapshot = json.loads(raw)
        tree = mat.node_tree
        bsdf = _find_principled_bsdf(mat)
        if tree is not None and bsdf is not None and isinstance(snapshot, dict):
            if helper_role is not None:
                for node in list(tree.nodes):
                    if node.get(PROP_HELPER_TAG) == helper_role:
                        tree.nodes.remove(node)
            if sock_name in snapshot:
                _restore_socket_from_snapshot(tree, bsdf, sock_name, snapshot[sock_name])
            restored += 1

        del mat[mat_prop_key]
        if not any(k in mat for k in _ALL_MAT_SLIDER_KEYS):
            del mat[PROP_ORIG_MAT]

    if part_only is not None:
        _restore_part_isolated_materials(part_only, only_unmodified_clones=True)
    else:
        for obj in metadata.iter_subtree(root):
            if PROP_ORIG_PART_MATS in obj:
                _restore_part_isolated_materials(obj, only_unmodified_clones=True)

    return restored


def reset_item_materials(root: bpy.types.Object | None) -> int:
    """Restores isolated per-part clones, deletes helper math nodes, and restores original links & defaults."""
    if root is None:
        return 0

    restored = 0
    for obj in metadata.iter_subtree(root):
        if PROP_ORIG_PART_MATS in obj:
            restored += _restore_part_isolated_materials(obj, only_unmodified_clones=False)

    for mat in collect_item_materials(root):
        if PROP_ORIG_MAT not in mat:
            continue
        raw = mat[PROP_ORIG_MAT]
        if not isinstance(raw, str):
            del mat[PROP_ORIG_MAT]
            continue

        snapshot = json.loads(raw)
        tree = mat.node_tree
        bsdf = _find_principled_bsdf(mat)
        if tree is not None and bsdf is not None and isinstance(snapshot, dict):
            for node in list(tree.nodes):
                if PROP_HELPER_TAG in node:
                    tree.nodes.remove(node)

            for sock_name, sock_info in snapshot.items():
                _restore_socket_from_snapshot(tree, bsdf, sock_name, sock_info)
            restored += 1

        del mat[PROP_ORIG_MAT]
        for key in _ALL_MAT_SLIDER_KEYS:
            if key in mat:
                del mat[key]

    return restored


class INSPECTEXPORT_OT_setup_studio(bpy.types.Operator):
    bl_idname = "inspect_export.setup_studio"
    bl_label = "Setup Studio"
    bl_description = "Create or update the idempotent 3-point InspectExport_Studio lighting rig and camera"
    bl_options = {"REGISTER", "UNDO"}

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        setup_studio(context, root)
        self.report({"INFO"}, "Updated InspectExport_Studio rig and camera")
        return {"FINISHED"}


class INSPECTEXPORT_OT_frame_active_item(bpy.types.Operator):
    bl_idname = "inspect_export.frame_active_item"
    bl_label = "Frame Camera"
    bl_description = "Analytically position the render camera to frame the active item"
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
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        cam = context.scene.camera or _find_studio_object("camera")
        if cam is None:
            setup_studio(context, root)
            self.report({"INFO"}, "Created studio camera and framed active item")
            return {"FINISHED"}

        context.scene.camera = cam
        if not frame_active_item(context, root, camera=cam):
            self.report({"WARNING"}, "Active item has no mesh geometry to frame")
            return {"CANCELLED"}

        backdrop = _find_studio_object("backdrop")
        if backdrop is not None:
            bounds = metadata.compute_subtree_world_aabb(root)
            if bounds is not None:
                min_v, max_v = bounds
                center = (min_v + max_v) * 0.5
                radius = max((max_v - min_v).length * 0.5, 0.25)
                _sync_backdrop_transform(backdrop, center=center, floor_z=min_v.z, radius=radius)
                context.view_layer.update()

        self.report({"INFO"}, f"Framed {metadata.strip_blender_dup_suffix(root.name)}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_reset_materials(bpy.types.Operator):
    bl_idname = "inspect_export.reset_materials"
    bl_label = "Reset All Materials"
    bl_description = "Remove helper math nodes and restore exact original material links and values"
    bl_options = {"REGISTER", "UNDO"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            cls.poll_message_set("Import an InspectExport item first")
            return False
        if not has_modified_materials(root):
            cls.poll_message_set("No material tweaks to reset")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            self.report({"WARNING"}, "Select an InspectExport item first")
            return {"CANCELLED"}

        count = reset_item_materials(root)
        self.report({"INFO"}, f"Restored {count} material(s)")
        return {"FINISHED"}


class INSPECTEXPORT_OT_reset_material_prop(bpy.types.Operator):
    bl_idname = "inspect_export.reset_material_prop"
    bl_label = "Reset Slider"
    bl_description = "Reset this material slider back to its neutral default"
    bl_options = {"REGISTER", "UNDO"}

    prop_id: EnumProperty(
        name="Property",
        items=(
            ("ROUGHNESS", "Roughness", "Reset weapon roughness multiplier to 1.0"),
            ("SHARPNESS", "Detail Sharpness", "Reset normal-map detail sharpness to 1.0"),
            ("GLASS_TRANS", "Glass Clarity", "Reset glass transmission to default"),
            ("GLASS_OPACITY", "Glass Opacity", "Reset glass opacity to default"),
        ),
        default="ROUGHNESS",
    )

    def execute(self, context: bpy.types.Context) -> set[str]:
        root = metadata.resolve_active_item_root(context)
        if root is None:
            return {"CANCELLED"}
        part = resolve_material_scope_target(context, root)
        reset_single_material_property(root, self.prop_id, part_only=part)
        return {"FINISHED"}


class INSPECTEXPORT_OT_apply_render_preset(bpy.types.Operator):
    bl_idname = "inspect_export.apply_render_preset"
    bl_label = "Apply Render Preset"
    bl_description = "Configure resolution, render engine, sampling, denoising, and AgX color management"
    bl_options = {"REGISTER", "UNDO"}

    preset: EnumProperty(
        name="Preset",
        items=(
            ("SHOWCASE_4K", "4K Cycles", "3840x2160 Cycles (auto GPU, 128 adaptive samples, denoised, AgX)"),
            ("FAST_PREVIEW", "1080p EEVEE", "1920x1080 EEVEE fast interactive preview"),
        ),
        default="SHOWCASE_4K",
    )

    def execute(self, context: bpy.types.Context) -> set[str]:
        summary = apply_render_preset(context, self.preset)
        self.report({"INFO"}, f"Applied render preset: {summary}")
        return {"FINISHED"}


class INSPECTEXPORT_OT_set_viewport_shading(bpy.types.Operator):
    bl_idname = "inspect_export.set_viewport_shading"
    bl_label = "Viewport Shading"
    bl_description = "Switch 3D Viewport display between Solid, Material Preview, and Rendered"

    mode: EnumProperty(
        name="Mode",
        items=(
            ("SOLID", "Solid", "Fast untextured solid shading"),
            ("MATERIAL", "Material", "Textured material preview"),
            ("RENDERED", "Rendered", "Live studio lighting preview"),
        ),
        default="RENDERED",
    )

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        space = getattr(context, "space_data", None)
        if space is None or space.type != "VIEW_3D":
            cls.poll_message_set("Requires an active 3D Viewport")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        space = getattr(context, "space_data", None)
        if space is not None and space.type == "VIEW_3D":
            space.shading.type = self.mode
            return {"FINISHED"}
        self.report({"WARNING"}, "Open a 3D Viewport to change viewport shading")
        return {"CANCELLED"}


class INSPECTEXPORT_OT_toggle_camera_view(bpy.types.Operator):
    bl_idname = "inspect_export.toggle_camera_view"
    bl_label = "Camera View"
    bl_description = "Look through the studio camera (or return to free orbit)"
    bl_options = {"REGISTER", "UNDO"}

    def execute(self, context: bpy.types.Context) -> set[str]:
        cam = context.scene.camera or _find_studio_object("camera")
        if cam is None:
            root = metadata.resolve_active_item_root(context)
            setup_studio(context, root)
            cam = context.scene.camera
        elif context.scene.camera != cam:
            context.scene.camera = cam

        region_3d = metadata.get_view3d_region_data(context)
        if region_3d is not None:
            region_3d.view_perspective = "PERSP" if region_3d.view_perspective == "CAMERA" else "CAMERA"
        return {"FINISHED"}


class INSPECTEXPORT_OT_render_still(bpy.types.Operator):
    bl_idname = "inspect_export.render_still"
    bl_label = "Render Image (F12)"
    bl_description = "Render a crisp still image through the studio camera"

    @classmethod
    def poll(cls, _context: bpy.types.Context) -> bool:
        if bpy.app.background:
            cls.poll_message_set("Interactive Render Image requires the Blender GUI")
            return False
        if not bpy.ops.render.render.poll():
            cls.poll_message_set("Render operator is unavailable in the current context")
            return False
        return True

    def execute(self, context: bpy.types.Context) -> set[str]:
        if context.scene.camera is None:
            root = metadata.resolve_active_item_root(context)
            setup_studio(context, root)
        bpy.ops.render.render("INVOKE_DEFAULT")
        return {"FINISHED"}


CLASSES = (
    INSPECTEXPORT_OT_setup_studio,
    INSPECTEXPORT_OT_frame_active_item,
    INSPECTEXPORT_OT_apply_render_preset,
    INSPECTEXPORT_OT_set_viewport_shading,
    INSPECTEXPORT_OT_toggle_camera_view,
    INSPECTEXPORT_OT_render_still,
    INSPECTEXPORT_OT_reset_materials,
    INSPECTEXPORT_OT_reset_material_prop,
)
