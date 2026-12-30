"""Quantitative headless Blender 5.3+ benchmark & verifier for InspectExport .glb outputs.

Measures:
  1. GLB total bytes, PNG payload bytes/ratio, and RGB24 vs RGBA8 color types
  2. World-space mesh AABB origin offset (asserts <= 1e-4 m by default)
  3. Tarkov boilerplate wrapper empty count (asserts == 0 by default)
  4. mod_* socket counts and pairwise relative transform invariance (<= 1e-6)
  5. Principled BSDF wiring (sRGB albedo, Non-Color MR/Normal, unpacked normal sanity,
     dielectric guard, KHR_materials_specular, glass/optic/DepthZwrite transmission & roughness,
     IDPropertyGroup inspectExport extras)
  6. Neutral-studio orthographic side-view render metrics (coverage, luminance, clipping)

Usage:
    blender.exe --background --factory-startup --python tests/benchmark_glb_blender.py -- <glb_path>
        [--allow-tiled-uvs] [--allow-uncentered] [--allow-wrappers]
        [--compare-baseline <old.glb>] [--render-out <out.png>] [--json-out <out.json>] [--no-render]
"""

from __future__ import annotations

import array
import json
import math
import sys
import tempfile
from collections.abc import Mapping, Sequence
from pathlib import Path
from typing import cast

import bpy
from mathutils import Matrix, Vector

TESTS_DIR = Path(__file__).resolve().parent
if str(TESTS_DIR) not in sys.path:
    sys.path.insert(0, str(TESTS_DIR))

from _blender_glb_helpers import (  # noqa: E402
    BLENDER_TO_GLTF,
    GLTF_TO_BLENDER,
    gltf_node_local_matrix,
    max_matrix_diff,
    parse_glb_chunks,
    resolve_gltf_child_object,
    strip_blender_dup_suffix,
    verify_extras_idproperty,
    verify_material_pbr_wiring,
    verify_scene_and_asset_extras,
    verify_uvs,
)

ORIGIN_OFFSET_TOL = 1e-4
MATRIX_WORLD_TOL = 1e-4
PAIRWISE_SOCKET_TOL = 1e-6

BOILERPLATE_EXACT_NAMES = frozenset(
    {
        "weapon_root",
        "weapon_root_anim",
        "weapon",
        "item_root",
        "root_anim",
    }
)


def is_boilerplate_wrapper_name(name: str) -> bool:
    base = strip_blender_dup_suffix(name)
    lower = base.lower()
    if lower.startswith("mod_"):
        return False
    return (
        lower.endswith("_container")
        or ".generated(clone)" in lower
        or lower.endswith("_model(clone)")
        or lower in BOILERPLATE_EXACT_NAMES
    )


def analyze_png_payload(gltf: Mapping[str, object], bin_chunk: bytes, glb_bytes: int) -> dict[str, object]:
    buffer_views = cast(Sequence[Mapping[str, object]], gltf.get("bufferViews", ()))
    images = cast(Sequence[Mapping[str, object]], gltf.get("images", ()))
    png_bytes = 0
    rgb24_count = 0
    rgba8_count = 0
    other_count = 0

    for img in images:
        bv_idx = img.get("bufferView")
        if not isinstance(bv_idx, int):
            continue
        bv = buffer_views[bv_idx]
        byte_offset = int(cast(int, bv.get("byteOffset", 0)))
        byte_len = int(cast(int, bv["byteLength"]))
        png_bytes += byte_len
        data = bin_chunk[byte_offset : byte_offset + byte_len]
        if len(data) >= 26 and data[:8] == b"\x89PNG\r\n\x1a\n" and data[12:16] == b"IHDR":
            color_type = data[25]
            if color_type == 2:
                rgb24_count += 1
            elif color_type == 6:
                rgba8_count += 1
            else:
                other_count += 1
        else:
            other_count += 1

    return {
        "glb_bytes": glb_bytes,
        "glb_mb": round(glb_bytes / (1024 * 1024), 3),
        "png_count": len(images),
        "png_bytes": png_bytes,
        "png_mb": round(png_bytes / (1024 * 1024), 3),
        "png_payload_ratio": round(png_bytes / glb_bytes, 4) if glb_bytes > 0 else 0.0,
        "rgb24_count": rgb24_count,
        "rgba8_count": rgba8_count,
        "other_image_count": other_count,
    }


def compute_exact_mesh_aabb() -> tuple[Vector, Vector, int]:
    min_v = Vector((math.inf, math.inf, math.inf))
    max_v = Vector((-math.inf, -math.inf, -math.inf))
    vert_count = 0
    for obj in bpy.data.objects:
        if obj.type != "MESH":
            continue
        mesh = obj.data
        mw = obj.matrix_world
        for v in mesh.vertices:
            w = mw @ v.co
            if w.x < min_v.x:
                min_v.x = w.x
            if w.y < min_v.y:
                min_v.y = w.y
            if w.z < min_v.z:
                min_v.z = w.z
            if w.x > max_v.x:
                max_v.x = w.x
            if w.y > max_v.y:
                max_v.y = w.y
            if w.z > max_v.z:
                max_v.z = w.z
            vert_count += 1
    if vert_count == 0:
        raise AssertionError("No mesh vertices found in imported scene")
    return min_v, max_v, vert_count


def sample_image_channel_means(image: bpy.types.Image, max_samples: int = 2048) -> tuple[float, float, float, float]:
    w, h = image.size[0], image.size[1]
    if w <= 0 or h <= 0:
        raise AssertionError(f"Image '{image.name}' has invalid dimensions {w}x{h}")
    total_px = w * h
    buf = array.array("f", [0.0]) * (total_px * 4)
    image.pixels.foreach_get(buf)
    step = max(1, total_px // max_samples)
    sr = sg = sb = sa = 0.0
    count = 0
    for idx in range(0, total_px, step):
        base = idx * 4
        sr += buf[base]
        sg += buf[base + 1]
        sb += buf[base + 2]
        sa += buf[base + 3]
        count += 1
    return (sr / count, sg / count, sb / count, sa / count)


def verify_and_measure_materials(gltf: Mapping[str, object]) -> dict[str, object]:
    mats_by_name = {m.name: m for m in bpy.data.materials}
    materials_list = cast(Sequence[Mapping[str, object]], gltf.get("materials", ()))

    khr_specular_count = 0
    khr_transmission_count = 0
    khr_ior_count = 0
    normal_maps_checked = 0
    corrupted_normal_maps: list[str] = []
    metallic_eft_specular_violations: list[str] = []
    glass_materials_checked = 0
    glass_opaque_wall_violations: list[str] = []
    roughness_means: list[float] = []

    for mat_def in materials_list:
        info = verify_material_pbr_wiring(mat_def, mats_by_name)
        name = info.name
        principled = info.principled

        exts = cast(Mapping[str, object], mat_def.get("extensions", {}))
        if "KHR_materials_specular" in exts:
            khr_specular_count += 1
            spec_level = principled.inputs.get("Specular IOR Level")
            spec_tint = principled.inputs.get("Specular Tint")
            if spec_level is None or spec_tint is None:
                raise AssertionError(f"Material '{name}': Blender Principled BSDF missing Specular inputs")
        if "KHR_materials_transmission" in exts:
            khr_transmission_count += 1
        if "KHR_materials_ior" in exts:
            khr_ior_count += 1

        shader_name = str(info.extras.get("shaderName", "")) if info.extras is not None else ""
        is_eft_specular = "bumped specular" in shader_name.lower()

        if info.roughness_images:
            _, mean_g, mean_b, _ = sample_image_channel_means(info.roughness_images[0].image)
            roughness_means.append(mean_g)
            if is_eft_specular and mean_b > 0.05:
                metallic_eft_specular_violations.append(f"{name}(mean_metallic={mean_b:.3f})")
        else:
            r_val = float(principled.inputs["Roughness"].default_value)
            m_val = float(principled.inputs["Metallic"].default_value)
            roughness_means.append(r_val)
            if is_eft_specular and m_val > 0.05:
                metallic_eft_specular_violations.append(f"{name}(metallic={m_val:.3f})")

        if info.normal_images:
            mean_r, mean_g, mean_b, _ = sample_image_channel_means(info.normal_images[0].image)
            normal_maps_checked += 1
            # Tangent-space unpacked normals have Z (B channel) predominantly near +1.0 (> 0.70);
            # un-unpacked DXT5nm/BC7 normals have R ~= 0.99 and B ~= G ~= 0.50.
            if mean_b < 0.70 or (mean_r > 0.95 and abs(mean_g - mean_b) < 0.05):
                corrupted_normal_maps.append(f"{name}(rgb={mean_r:.2f},{mean_g:.2f},{mean_b:.2f})")

        # Glass / optic / DepthZwrite translucency & low roughness check
        shader_low = shader_name.lower()
        if any(k in shader_low for k in ("glass", "opticsight", "collimator", "depthzwrite")):
            glass_materials_checked += 1
            trans_w = float(principled.inputs["Transmission Weight"].default_value)
            alpha_in = principled.inputs["Alpha"]
            alpha_linked = alpha_in.is_linked
            alpha_val = float(alpha_in.default_value)
            if trans_w < 0.5 and not alpha_linked and alpha_val > 0.9:
                glass_opaque_wall_violations.append(f"{name}(trans={trans_w:.2f},alpha={alpha_val:.2f})")

    if corrupted_normal_maps:
        raise AssertionError(f"Corrupted/un-unpacked normal maps detected: {corrupted_normal_maps}")
    if metallic_eft_specular_violations:
        raise AssertionError(f"EFT legacy specular materials rendered metallic: {metallic_eft_specular_violations}")
    if glass_opaque_wall_violations:
        raise AssertionError(f"Glass/optic materials rendered as opaque walls: {glass_opaque_wall_violations}")

    return {
        "material_count": len(materials_list),
        "khr_materials_specular_count": khr_specular_count,
        "khr_materials_transmission_count": khr_transmission_count,
        "khr_materials_ior_count": khr_ior_count,
        "normal_maps_checked": normal_maps_checked,
        "glass_materials_checked": glass_materials_checked,
        "mean_roughness": round(sum(roughness_means) / len(roughness_means), 4) if roughness_means else 0.0,
    }


def collect_hierarchy_and_sockets(gltf: Mapping[str, object]) -> tuple[dict[str, object], dict[str, Matrix]]:
    nodes, root_indices = verify_scene_and_asset_extras(gltf)
    objs_by_name = {obj.name: obj for obj in bpy.data.objects}
    claimed: set[bpy.types.Object] = set()

    analytical_mod_sockets: dict[str, Matrix] = {}
    blender_mod_sockets: dict[str, Matrix] = {}
    occupied_sockets = 0
    empty_sockets = 0
    skinned_sources = 0
    mesh_sources = 0
    max_node_world_err = 0.0

    def walk(node_idx: int, parent_gltf_world: Matrix, parent_obj: bpy.types.Object | None, path_prefix: str) -> None:
        nonlocal occupied_sockets, empty_sockets, skinned_sources, mesh_sources, max_node_world_err
        node_def = nodes[node_idx]
        name = str(node_def["name"])
        obj = resolve_gltf_child_object(name, parent_obj, objs_by_name, claimed)

        local_gltf = gltf_node_local_matrix(node_def)
        world_gltf = parent_gltf_world @ local_gltf
        expected_blender_world = GLTF_TO_BLENDER @ world_gltf @ BLENDER_TO_GLTF
        err = max_matrix_diff(expected_blender_world, obj.matrix_world)
        if err > max_node_world_err:
            max_node_world_err = err
        if err > MATRIX_WORLD_TOL:
            raise AssertionError(f"Node '{name}' matrix_world mismatch ({err:.6f} > {MATRIX_WORLD_TOL})")

        node_extras = node_def.get("extras")
        slot_key = f"{path_prefix}/{name}"
        if isinstance(node_extras, Mapping) and "inspectExport" in node_extras:
            prop = verify_extras_idproperty(f"object '{name}'", obj, require_node_fields=True)
            src_rend = str(prop.get("sourceRenderer", "None"))
            if src_rend == "SkinnedMeshRenderer":
                skinned_sources += 1
            elif src_rend == "MeshRenderer":
                mesh_sources += 1
            slot_path = str(prop.get("slotPath", ""))
            if name.lower().startswith("mod_"):
                if bool(prop.get("occupied", False)):
                    occupied_sockets += 1
                else:
                    empty_sockets += 1
                key = slot_path if slot_path else slot_key
                # Disambiguate if duplicate slotPath exists
                unique_key = key
                dup = 1
                while unique_key in blender_mod_sockets:
                    dup += 1
                    unique_key = f"{key}#{dup}"
                analytical_mod_sockets[unique_key] = expected_blender_world.copy()
                blender_mod_sockets[unique_key] = obj.matrix_world.copy()

        for child_idx in cast(Sequence[int], node_def.get("children", ())):
            walk(child_idx, world_gltf, obj, slot_key)

    for r_idx in root_indices:
        walk(r_idx, Matrix.Identity(4), None, "")

    # Self-consistency check on pairwise mod_* relative transforms (glTF analytical vs Blender imported)
    max_self_pairwise_err = 0.0
    socket_keys = list(blender_mod_sockets.keys())
    for a in socket_keys:
        inv_a_bl = blender_mod_sockets[a].inverted()
        inv_a_an = analytical_mod_sockets[a].inverted()
        for b in socket_keys:
            diff = max_matrix_diff(inv_a_bl @ blender_mod_sockets[b], inv_a_an @ analytical_mod_sockets[b])
            if diff > max_self_pairwise_err:
                max_self_pairwise_err = diff

    if max_self_pairwise_err > PAIRWISE_SOCKET_TOL:
        raise AssertionError(
            f"Pairwise mod_* relative transform self-check drift {max_self_pairwise_err:.3e} > {PAIRWISE_SOCKET_TOL}"
        )

    # Count Tarkov boilerplate wrapper empties (non-root, empty, non-mod_*)
    wrapper_names: list[str] = []
    for obj in bpy.data.objects:
        if obj.parent is None or obj.type != "EMPTY":
            continue
        if "inspectExport" in obj and str(obj["inspectExport"].get("slotId", "")):
            continue
        if is_boilerplate_wrapper_name(obj.name):
            wrapper_names.append(obj.name)

    mesh_objs = [o for o in bpy.data.objects if o.type == "MESH"]
    empty_objs = [o for o in bpy.data.objects if o.type == "EMPTY"]

    metrics: dict[str, object] = {
        "object_count": len(bpy.data.objects),
        "mesh_object_count": len(mesh_objs),
        "empty_object_count": len(empty_objs),
        "skinned_mesh_renderer_count": skinned_sources,
        "mesh_renderer_count": mesh_sources,
        "boilerplate_wrapper_count": len(wrapper_names),
        "boilerplate_wrapper_names": wrapper_names,
        "mod_socket_count": len(blender_mod_sockets),
        "occupied_socket_count": occupied_sockets,
        "empty_socket_count": empty_sockets,
        "max_node_world_err": float(f"{max_node_world_err:.3e}"),
        "max_self_pairwise_socket_err": float(f"{max_self_pairwise_err:.3e}"),
    }
    return metrics, blender_mod_sockets


def render_neutral_studio_side_view(min_v: Vector, max_v: Vector, render_out: Path | None) -> dict[str, object]:
    scene = bpy.context.scene
    # Use Cycles CPU for deterministic headless rendering without GPU/OpenGL context issues
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 16
    scene.cycles.use_denoising = False
    scene.cycles.max_bounces = 4
    scene.cycles.diffuse_bounces = 2
    scene.cycles.glossy_bounces = 2
    scene.cycles.transmission_bounces = 4
    scene.cycles.transparent_max_bounces = 4

    scene.render.resolution_x = 640
    scene.render.resolution_y = 360
    scene.render.resolution_percentage = 100
    scene.render.film_transparent = True
    scene.render.image_settings.file_format = "PNG"
    scene.render.image_settings.color_mode = "RGBA"
    scene.view_settings.view_transform = "AgX"

    # Neutral mid-gray studio world
    world = bpy.data.worlds.new("NeutralStudioWorld")
    if world.node_tree is None and hasattr(world, "use_nodes"):
        world.use_nodes = True
    scene.world = world
    if world.node_tree is not None:
        bg = world.node_tree.nodes.get("Background")
        if bg is not None:
            bg.inputs["Color"].default_value = (0.22, 0.22, 0.22, 1.0)
            bg.inputs["Strength"].default_value = 0.8

    center = (min_v + max_v) * 0.5
    size = max_v - min_v
    radius = max(size.length * 0.5, 0.05)

    # Pick broadside axis: if Y span >= X span, view along +X looking at YZ plane; else view along -Y looking at XZ plane
    if size.y >= size.x:
        cam_dir = Vector((1.0, 0.0, 0.0))
        horiz_span = size.y
    else:
        cam_dir = Vector((0.0, -1.0, 0.0))
        horiz_span = size.x
    vert_span = size.z

    cam_data = bpy.data.cameras.new("StudioSideCam")
    cam_data.type = "ORTHO"
    aspect = scene.render.resolution_x / scene.render.resolution_y
    cam_data.ortho_scale = max(horiz_span, vert_span * aspect) * 1.18
    cam_data.clip_start = 0.001
    cam_data.clip_end = max(radius * 20.0, 20.0)
    cam_obj = bpy.data.objects.new("StudioSideCam", cam_data)
    scene.collection.objects.link(cam_obj)
    cam_obj.location = center + cam_dir * (radius * 4.0)
    cam_obj.rotation_euler = (center - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
    scene.camera = cam_obj

    # Neutral 3-point soft area studio lighting scaled by model radius^2 for constant irradiance
    def add_area_light(name: str, rel_pos: Vector, energy_scale: float, size_scale: float) -> None:
        ldata = bpy.data.lights.new(name, type="AREA")
        ldata.energy = energy_scale * (radius * radius)
        ldata.size = radius * size_scale
        ldata.color = (1.0, 1.0, 1.0)
        lobj = bpy.data.objects.new(name, ldata)
        scene.collection.objects.link(lobj)
        lobj.location = center + rel_pos * (radius * 3.0)
        lobj.rotation_euler = (center - lobj.location).to_track_quat("-Z", "Y").to_euler()

    side_right = cam_dir.cross(Vector((0.0, 0.0, 1.0))).normalized()
    add_area_light("KeyLight", (cam_dir * 0.8 + side_right * 0.6 + Vector((0.0, 0.0, 0.9))).normalized(), 85.0, 2.0)
    add_area_light("FillLight", (cam_dir * 0.9 - side_right * 0.7 + Vector((0.0, 0.0, 0.2))).normalized(), 35.0, 2.5)
    add_area_light("RimLight", (-cam_dir * 0.7 + Vector((0.0, 0.0, 1.0))).normalized(), 45.0, 1.8)

    cleanup_tmp = False
    if render_out is None:
        tmp = tempfile.NamedTemporaryFile(prefix="inspect_export_bench_", suffix=".png", delete=False)
        tmp.close()
        out_path = Path(tmp.name)
        cleanup_tmp = True
    else:
        out_path = render_out.resolve()
        out_path.parent.mkdir(parents=True, exist_ok=True)

    scene.render.filepath = str(out_path)
    bpy.ops.render.render(write_still=True)

    img = bpy.data.images.load(str(out_path))
    w, h = img.size[0], img.size[1]
    total_px = w * h
    pixels = array.array("f", [0.0]) * (total_px * 4)
    img.pixels.foreach_get(pixels)

    lumas: list[float] = []
    sum_r = sum_g = sum_b = 0.0
    crushed = 0
    clipped = 0
    for i in range(0, len(pixels), 4):
        a = pixels[i + 3]
        if a <= 0.5:
            continue
        r, g, b = pixels[i], pixels[i + 1], pixels[i + 2]
        luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
        lumas.append(luma)
        sum_r += r
        sum_g += g
        sum_b += b
        if luma < 0.02:
            crushed += 1
        if luma > 0.98:
            clipped += 1

    bpy.data.images.remove(img)
    if cleanup_tmp and out_path.exists():
        out_path.unlink()

    if not lumas:
        raise AssertionError("Neutral-studio side render captured 0 foreground pixels")

    lumas.sort()
    n = len(lumas)
    coverage_pct = (n / total_px) * 100.0
    mean_luma = sum(lumas) / n
    median_luma = lumas[n // 2]
    p95_luma = lumas[min(n - 1, int(n * 0.95))]
    crushed_pct = (crushed / n) * 100.0
    clipped_pct = (clipped / n) * 100.0

    if coverage_pct < 0.5:
        raise AssertionError(f"Side render foreground coverage too small ({coverage_pct:.2f}%)")
    if mean_luma < 0.02:
        raise AssertionError(f"Side render appears pitch black (mean_luma={mean_luma:.4f})")
    if clipped_pct > 25.0:
        raise AssertionError(f"Side render appears blown out (clipped_white={clipped_pct:.2f}%)")

    return {
        "render_path": None if cleanup_tmp else str(out_path),
        "resolution": [w, h],
        "foreground_coverage_pct": round(coverage_pct, 2),
        "mean_luminance": round(mean_luma, 4),
        "median_luminance": round(median_luma, 4),
        "p95_luminance": round(p95_luma, 4),
        "crushed_black_pct": round(crushed_pct, 2),
        "clipped_white_pct": round(clipped_pct, 2),
        "mean_rgb": [round(sum_r / n, 4), round(sum_g / n, 4), round(sum_b / n, 4)],
    }


def compare_pairwise_sockets_against_baseline(
    baseline_glb: Path,
    candidate_sockets: Mapping[str, Matrix],
) -> dict[str, object]:
    base_gltf, _ = parse_glb_chunks(baseline_glb)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    res = bpy.ops.import_scene.gltf(filepath=str(baseline_glb))
    if "FINISHED" not in res:
        raise AssertionError(f"Baseline GLB import failed: {res}")
    bpy.context.view_layer.update()
    _, base_sockets = collect_hierarchy_and_sockets(base_gltf)

    base_keys = set(base_sockets.keys())
    cand_keys = set(candidate_sockets.keys())
    if base_keys != cand_keys:
        missing = sorted(base_keys - cand_keys)
        extra = sorted(cand_keys - base_keys)
        raise AssertionError(
            f"mod_* socket set mismatch vs baseline (missing={missing}, extra={extra})"
        )
    shared = sorted(base_keys)

    max_diff = 0.0
    worst_pair = ("", "")
    for a in shared:
        inv_a_base = base_sockets[a].inverted()
        inv_a_cand = candidate_sockets[a].inverted()
        for b in shared:
            diff = max_matrix_diff(inv_a_base @ base_sockets[b], inv_a_cand @ candidate_sockets[b])
            if diff > max_diff:
                max_diff = diff
                worst_pair = (a, b)

    if max_diff > PAIRWISE_SOCKET_TOL:
        raise AssertionError(
            f"Baseline pairwise mod_* socket drift ({worst_pair[0]} -> {worst_pair[1]}) = "
            f"{max_diff:.3e} > {PAIRWISE_SOCKET_TOL}"
        )

    base_bytes = baseline_glb.stat().st_size
    return {
        "baseline_file": baseline_glb.name,
        "baseline_bytes": base_bytes,
        "shared_socket_count": len(shared),
        "max_pairwise_socket_diff": float(f"{max_diff:.3e}"),
        "worst_pair": list(worst_pair),
    }


def parse_args(argv: Sequence[str]) -> dict[str, object]:
    if "--" not in argv:
        raise SystemExit(
            "Usage: blender --background --factory-startup --python tests/benchmark_glb_blender.py -- <glb_path> "
            "[--allow-tiled-uvs] [--allow-uncentered] [--allow-wrappers] [--compare-baseline <old.glb>] "
            "[--render-out <png>] [--json-out <json>] [--no-render]"
        )
    raw = list(argv[argv.index("--") + 1 :])
    opts: dict[str, object] = {
        "allow_tiled_uvs": False,
        "allow_uncentered": False,
        "allow_wrappers": False,
        "no_render": False,
        "compare_baseline": None,
        "render_out": None,
        "json_out": None,
        "glb_path": None,
    }
    i = 0
    while i < len(raw):
        tok = raw[i]
        if tok == "--allow-tiled-uvs":
            opts["allow_tiled_uvs"] = True
        elif tok == "--allow-uncentered":
            opts["allow_uncentered"] = True
        elif tok == "--allow-wrappers":
            opts["allow_wrappers"] = True
        elif tok == "--no-render":
            opts["no_render"] = True
        elif tok == "--compare-baseline":
            i += 1
            opts["compare_baseline"] = Path(raw[i]).resolve()
        elif tok == "--render-out":
            i += 1
            opts["render_out"] = Path(raw[i]).resolve()
        elif tok == "--json-out":
            i += 1
            opts["json_out"] = Path(raw[i]).resolve()
        elif tok.startswith("--"):
            raise SystemExit(f"Unknown option: {tok}")
        else:
            if opts["glb_path"] is not None:
                raise SystemExit(f"Unexpected extra positional argument: {tok}")
            opts["glb_path"] = Path(tok).resolve()
        i += 1
    if opts["glb_path"] is None:
        raise SystemExit("Missing required <glb_path> argument")
    return opts


def main() -> int:
    opts = parse_args(sys.argv)
    glb_path = cast(Path, opts["glb_path"])
    if not glb_path.is_file():
        print(f"GLB file not found: {glb_path}", file=sys.stderr)
        return 2

    gltf, bin_chunk = parse_glb_chunks(glb_path)
    size_metrics = analyze_png_payload(gltf, bin_chunk, glb_path.stat().st_size)

    bpy.ops.wm.read_factory_settings(use_empty=True)
    result = bpy.ops.import_scene.gltf(filepath=str(glb_path))
    if "FINISHED" not in result:
        raise AssertionError(f"Blender glTF import did not finish: {result}")
    bpy.context.view_layer.update()

    uv_loops_checked = verify_uvs(allow_tiled_uvs=bool(opts["allow_tiled_uvs"]))
    material_metrics = verify_and_measure_materials(gltf)
    hierarchy_metrics, mod_sockets = collect_hierarchy_and_sockets(gltf)

    if not bool(opts["allow_wrappers"]) and cast(int, hierarchy_metrics["boilerplate_wrapper_count"]) != 0:
        raise AssertionError(
            f"Found {hierarchy_metrics['boilerplate_wrapper_count']} Tarkov boilerplate wrapper empties: "
            f"{hierarchy_metrics['boilerplate_wrapper_names']}"
        )

    min_v, max_v, vert_count = compute_exact_mesh_aabb()
    center = (min_v + max_v) * 0.5
    size = max_v - min_v
    origin_offset = float(center.length)

    if not bool(opts["allow_uncentered"]) and origin_offset > ORIGIN_OFFSET_TOL:
        raise AssertionError(
            f"Model AABB center offset {origin_offset:.6f} m > {ORIGIN_OFFSET_TOL} m "
            f"(center={tuple(round(c, 5) for c in center)})"
        )

    aabb_metrics = {
        "vertex_count": vert_count,
        "uv_loops_checked": uv_loops_checked,
        "min": [round(min_v.x, 5), round(min_v.y, 5), round(min_v.z, 5)],
        "max": [round(max_v.x, 5), round(max_v.y, 5), round(max_v.z, 5)],
        "center": [round(center.x, 5), round(center.y, 5), round(center.z, 5)],
        "size": [round(size.x, 5), round(size.y, 5), round(size.z, 5)],
        "origin_offset_m": float(f"{origin_offset:.6f}"),
    }

    render_metrics: dict[str, object] | None = None
    if not bool(opts["no_render"]):
        render_metrics = render_neutral_studio_side_view(min_v, max_v, cast(Path | None, opts["render_out"]))

    baseline_metrics: dict[str, object] | None = None
    baseline_path = cast(Path | None, opts["compare_baseline"])
    if baseline_path is not None:
        if not baseline_path.is_file():
            raise AssertionError(f"Baseline GLB not found: {baseline_path}")
        baseline_metrics = compare_pairwise_sockets_against_baseline(baseline_path, mod_sockets)
        base_bytes = cast(int, baseline_metrics["baseline_bytes"])
        cand_bytes = cast(int, size_metrics["glb_bytes"])
        baseline_metrics["size_reduction_pct"] = round((1.0 - cand_bytes / base_bytes) * 100.0, 2) if base_bytes > 0 else 0.0

    report = {
        "file": glb_path.name,
        "blender_version": bpy.app.version_string.strip(),
        "size": size_metrics,
        "aabb": aabb_metrics,
        "hierarchy": hierarchy_metrics,
        "materials": material_metrics,
        "render": render_metrics,
        "baseline_comparison": baseline_metrics,
    }

    json_out = cast(Path | None, opts["json_out"])
    if json_out is not None:
        json_out.parent.mkdir(parents=True, exist_ok=True)
        json_out.write_text(json.dumps(report, indent=2), encoding="utf-8")

    print("BENCHMARK_JSON_START")
    print(json.dumps(report, indent=2))
    print("BENCHMARK_JSON_END")
    print(
        f"PASS: Benchmarked {glb_path.name} in Blender {report['blender_version']} | "
        f"{size_metrics['glb_mb']} MB (PNG={size_metrics['png_payload_ratio']*100:.1f}%, "
        f"RGB24={size_metrics['rgb24_count']}/RGBA8={size_metrics['rgba8_count']}) | "
        f"origin_offset={origin_offset:.6f}m | wrappers={hierarchy_metrics['boilerplate_wrapper_count']} | "
        f"sockets={hierarchy_metrics['mod_socket_count']} (pairwise_err={hierarchy_metrics['max_self_pairwise_socket_err']:.2e}) | "
        f"mats={material_metrics['material_count']} (specExt={material_metrics['khr_materials_specular_count']}, "
        f"transExt={material_metrics['khr_materials_transmission_count']})"
    )
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:  # noqa: BLE001 - top-level CLI boundary logs failure and exits non-zero
        print(f"FAIL: {exc}", file=sys.stderr)
        sys.exit(1)
