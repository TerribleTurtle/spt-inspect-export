"""Shared headless Blender GLB verification and math helpers for test scripts."""

from __future__ import annotations

import json
import math
import re
import struct
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path
from typing import cast

import bpy
from mathutils import Matrix, Quaternion, Vector

# Blender glTF importer converts Y-up RH glTF -> Z-up RH Blender via +90 deg around X:
# (x, y, z)_gltf -> (x, -z, y)_blender
GLTF_TO_BLENDER = Matrix(
    (
        (1.0, 0.0, 0.0, 0.0),
        (0.0, 0.0, -1.0, 0.0),
        (0.0, 1.0, 0.0, 0.0),
        (0.0, 0.0, 0.0, 1.0),
    )
)
BLENDER_TO_GLTF = GLTF_TO_BLENDER.inverted()
MIRROR_X = Matrix.Diagonal((-1.0, 1.0, 1.0, 1.0))

REQUIRED_NODE_EXTRA_KEYS = (
    "schemaVersion",
    "coordSystem",
    "templateId",
    "itemId",
    "slotId",
    "slotPath",
    "occupied",
    "sourceRenderer",
)

_BLENDER_DUP_SUFFIX_RE = re.compile(r"\.\d{3,}$")


@dataclass(frozen=True)
class VerifiedMaterialInfo:
    name: str
    material: bpy.types.Material
    principled: bpy.types.Node
    roughness_images: list[bpy.types.ShaderNodeTexImage]
    normal_images: list[bpy.types.ShaderNodeTexImage]
    extras: Mapping[str, object] | None


def strip_blender_dup_suffix(name: str) -> str:
    """Strips Blender's automatic .001 / .0001 duplicate suffix from an object or material name."""
    if not name:
        return ""
    return _BLENDER_DUP_SUFFIX_RE.sub("", name)


def parse_glb_chunks(glb_path: Path) -> tuple[dict[str, object], bytes]:
    raw = glb_path.read_bytes()
    if len(raw) < 20 or raw[:4] != b"glTF":
        raise AssertionError(f"Not a valid GLB file: {glb_path}")
    _, version, total_len = struct.unpack_from("<4sII", raw, 0)
    if version != 2 or total_len != len(raw):
        raise AssertionError(f"Unexpected GLB header version={version}, len={total_len} vs {len(raw)}")
    jlen, jtype = struct.unpack_from("<I4s", raw, 12)
    if jtype != b"JSON":
        raise AssertionError(f"First GLB chunk is {jtype!r}, expected b'JSON'")
    gltf = json.loads(raw[20 : 20 + jlen].decode("utf-8"))
    if not isinstance(gltf, dict):
        raise AssertionError("GLB JSON root must be an object")

    bin_chunk = b""
    bin_header_off = 20 + jlen
    if bin_header_off + 8 <= len(raw):
        blen, btype = struct.unpack_from("<I4s", raw, bin_header_off)
        if btype == b"BIN\x00":
            bin_chunk = raw[bin_header_off + 8 : bin_header_off + 8 + blen]
    return cast(dict[str, object], gltf), bin_chunk


def read_glb_json(glb_path: Path) -> dict[str, object]:
    gltf, _ = parse_glb_chunks(glb_path)
    return gltf


def compose_trs_column_matrix(
    t: tuple[float, float, float],
    q_xyzw: tuple[float, float, float, float],
    s: tuple[float, float, float],
) -> Matrix:
    """Builds standard column-vector matrix T * R * S."""
    qx, qy, qz, qw = q_xyzw
    rot = Quaternion((qw, qx, qy, qz)).normalized().to_matrix().to_4x4()
    trans = Matrix.Translation(Vector(t))
    scale = Matrix.Diagonal((s[0], s[1], s[2], 1.0))
    return trans @ rot @ scale


def gltf_node_local_matrix(node_def: Mapping[str, object]) -> Matrix:
    if "matrix" in node_def:
        vals = [float(v) for v in cast(Sequence[float], node_def["matrix"])]
        # glTF stores column-major 16 floats
        return Matrix(
            (
                (vals[0], vals[4], vals[8], vals[12]),
                (vals[1], vals[5], vals[9], vals[13]),
                (vals[2], vals[6], vals[10], vals[14]),
                (vals[3], vals[7], vals[11], vals[15]),
            )
        )
    raw_t = cast(Sequence[float], node_def.get("translation", (0.0, 0.0, 0.0)))
    raw_q = cast(Sequence[float], node_def.get("rotation", (0.0, 0.0, 0.0, 1.0)))
    raw_s = cast(Sequence[float], node_def.get("scale", (1.0, 1.0, 1.0)))
    return compose_trs_column_matrix(
        (float(raw_t[0]), float(raw_t[1]), float(raw_t[2])),
        (float(raw_q[0]), float(raw_q[1]), float(raw_q[2]), float(raw_q[3])),
        (float(raw_s[0]), float(raw_s[1]), float(raw_s[2])),
    )


def max_matrix_diff(a: Matrix, b: Matrix) -> float:
    return max(abs(a[r][c] - b[r][c]) for r in range(4) for c in range(4))


def assert_matrices_close(label: str, expected: Matrix, actual: Matrix, tol: float = 1e-4) -> None:
    diff = max_matrix_diff(expected, actual)
    if diff > tol:
        raise AssertionError(
            f"Matrix mismatch for {label} (max diff {diff:.6e} > {tol}):\n"
            f"Expected:\n{expected}\nActual:\n{actual}"
        )


def walk_upstream_image_nodes(socket: bpy.types.NodeSocket) -> list[bpy.types.ShaderNodeTexImage]:
    found: list[bpy.types.ShaderNodeTexImage] = []
    visited: set[bpy.types.Node] = set()
    stack = [link.from_node for link in socket.links]
    while stack:
        node = stack.pop()
        if node in visited:
            continue
        visited.add(node)
        if node.type == "TEX_IMAGE":
            found.append(node)
            continue
        for inp in node.inputs:
            for link in inp.links:
                stack.append(link.from_node)
    return found


def verify_extras_idproperty(
    label: str,
    container: bpy.types.ID,
    require_node_fields: bool = True,
) -> Mapping[str, object]:
    if "inspectExport" not in container:
        raise AssertionError(f"{label} is missing 'inspectExport' custom property")
    prop = container["inspectExport"]
    prop_type = type(prop).__name__
    if prop_type != "IDPropertyGroup":
        raise AssertionError(
            f"{label}['inspectExport'] must be IDPropertyGroup, got {prop_type} (value={prop!r}) — "
            "likely corrupted by mixed-type JSON arrays or null values."
        )

    prop_map = cast(Mapping[str, object], prop)
    if prop_map.get("schemaVersion") != 1:
        raise AssertionError(f"{label}: expected schemaVersion == 1, got {prop_map.get('schemaVersion')!r}")

    if require_node_fields:
        for key in REQUIRED_NODE_EXTRA_KEYS:
            if key not in prop_map:
                raise AssertionError(f"{label}: missing required inspectExport key '{key}'")
        if prop_map["coordSystem"] != "gltf-rh-mirror-x":
            raise AssertionError(f"{label}: unexpected coordSystem {prop_map['coordSystem']!r}")
        if not isinstance(prop_map["occupied"], (bool, int)):
            raise AssertionError(f"{label}: occupied must be bool/int, got {type(prop_map['occupied']).__name__}")
        if "childSlots" in prop_map:
            slots = prop_map["childSlots"]
            if isinstance(slots, str):
                raise AssertionError(f"{label}: childSlots was corrupted into a string: {slots!r}")
            slot_list = list(cast(Sequence[object], slots))
            if not all(isinstance(s, str) for s in slot_list):
                raise AssertionError(f"{label}: childSlots elements must all be str, got {slot_list!r}")

    return prop_map


def verify_material_pbr_wiring(
    mat_def: Mapping[str, object],
    mats_by_name: Mapping[str, bpy.types.Material],
) -> VerifiedMaterialInfo:
    name = str(mat_def["name"])
    if name not in mats_by_name:
        raise AssertionError(f"Expected imported material '{name}' not found in bpy.data.materials")
    mat = mats_by_name[name]
    if mat.node_tree is None:
        raise AssertionError(f"Material '{name}' has no shader node tree")

    principled = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
    if principled is None:
        raise AssertionError(f"Material '{name}' has no Principled BSDF node")

    pbr = cast(Mapping[str, object], mat_def.get("pbrMetallicRoughness", {}))
    if "baseColorTexture" in pbr:
        bc_images = walk_upstream_image_nodes(principled.inputs["Base Color"])
        if not bc_images:
            raise AssertionError(f"Material '{name}' has baseColorTexture in glTF but none wired to Base Color")
        for tex_node in bc_images:
            if tex_node.image is None or tex_node.image.size[0] <= 0 or tex_node.image.size[1] <= 0:
                raise AssertionError(f"Material '{name}' Base Color image failed to load")
            cs = tex_node.image.colorspace_settings.name
            if cs != "sRGB":
                raise AssertionError(f"Material '{name}' Base Color image expected sRGB colorspace, got '{cs}'")

    rough_images: list[bpy.types.ShaderNodeTexImage] = []
    if "metallicRoughnessTexture" in pbr:
        rough_images = walk_upstream_image_nodes(principled.inputs["Roughness"])
        metal_images = walk_upstream_image_nodes(principled.inputs["Metallic"])
        if not rough_images or not metal_images:
            raise AssertionError(
                f"Material '{name}' has metallicRoughnessTexture in glTF but Roughness/Metallic sockets are not wired"
            )
        for tex_node in rough_images + metal_images:
            if tex_node.image is None or tex_node.image.size[0] <= 0 or tex_node.image.size[1] <= 0:
                raise AssertionError(f"Material '{name}' MetallicRoughness image failed to load")
            cs = tex_node.image.colorspace_settings.name
            if cs != "Non-Color":
                raise AssertionError(
                    f"Material '{name}' MetallicRoughness image must use 'Non-Color', got '{cs}'"
                )

    norm_images: list[bpy.types.ShaderNodeTexImage] = []
    if "normalTexture" in mat_def:
        normal_input = principled.inputs["Normal"]
        if not normal_input.links or normal_input.links[0].from_node.type != "NORMAL_MAP":
            raise AssertionError(f"Material '{name}' Normal socket must be driven by a NORMAL_MAP node")
        norm_images = walk_upstream_image_nodes(normal_input)
        if not norm_images:
            raise AssertionError(f"Material '{name}' Normal Map node has no upstream Image Texture")
        for tex_node in norm_images:
            if tex_node.image is None or tex_node.image.size[0] <= 0 or tex_node.image.size[1] <= 0:
                raise AssertionError(f"Material '{name}' Normal image failed to load")
            cs = tex_node.image.colorspace_settings.name
            if cs != "Non-Color":
                raise AssertionError(f"Material '{name}' Normal image must use 'Non-Color', got '{cs}'")

    alpha_mode = str(mat_def.get("alphaMode", "OPAQUE"))
    if alpha_mode == "OPAQUE" and principled.inputs["Alpha"].is_linked:
        raise AssertionError(f"Opaque material '{name}' must not link a texture into Principled BSDF Alpha")

    mat_extras = mat_def.get("extras")
    extras_prop: Mapping[str, object] | None = None
    if isinstance(mat_extras, Mapping) and "inspectExport" in mat_extras:
        extras_prop = verify_extras_idproperty(f"material '{name}'", mat, require_node_fields=False)

    return VerifiedMaterialInfo(
        name=name,
        material=mat,
        principled=principled,
        roughness_images=rough_images,
        normal_images=norm_images,
        extras=extras_prop,
    )


def verify_uvs(allow_tiled_uvs: bool) -> int:
    mesh_objects = [obj for obj in bpy.data.objects if obj.type == "MESH"]
    if not mesh_objects:
        raise AssertionError("No MESH objects were imported from GLB")

    checked_uv_count = 0
    for obj in mesh_objects:
        mesh = obj.data
        if len(mesh.vertices) == 0 or len(mesh.polygons) == 0:
            raise AssertionError(f"Mesh object '{obj.name}' has empty geometry")
        if not mesh.uv_layers:
            raise AssertionError(f"Mesh object '{obj.name}' has no UV layers")

        for uv_layer in mesh.uv_layers:
            for loop_uv in uv_layer.data:
                u, v = loop_uv.uv.x, loop_uv.uv.y
                if not (math.isfinite(u) and math.isfinite(v)):
                    raise AssertionError(f"Mesh '{obj.name}' UV '{uv_layer.name}' has non-finite value ({u}, {v})")
                if not allow_tiled_uvs and not (-1e-4 <= u <= 1.0 + 1e-4 and -1e-4 <= v <= 1.0 + 1e-4):
                    raise AssertionError(
                        f"Mesh '{obj.name}' UV '{uv_layer.name}' out of [0,1] bounds: ({u:.5f}, {v:.5f})"
                    )
                checked_uv_count += 1

    if checked_uv_count == 0:
        raise AssertionError("No UV loop coordinates were verified")
    return checked_uv_count


def verify_scene_and_asset_extras(gltf_json: Mapping[str, object]) -> tuple[Sequence[Mapping[str, object]], Sequence[int]]:
    asset_def = cast(Mapping[str, object], gltf_json.get("asset", {}))
    asset_extras = asset_def.get("extras")
    if asset_extras is not None:
        raise AssertionError(f"asset.extras must not be set (Blender drops it), found: {asset_extras!r}")

    verify_extras_idproperty("scene", bpy.context.scene, require_node_fields=True)

    nodes = cast(Sequence[Mapping[str, object]], gltf_json.get("nodes", ()))
    scenes = cast(Sequence[Mapping[str, object]], gltf_json.get("scenes", ()))
    if not scenes or not scenes[0].get("nodes"):
        raise AssertionError("GLB default scene has no root nodes")

    return nodes, cast(Sequence[int], scenes[0]["nodes"])


def resolve_gltf_child_object(
    name: str,
    parent_obj: bpy.types.Object | None,
    objs_by_name: Mapping[str, bpy.types.Object],
    claimed: set[bpy.types.Object] | None = None,
) -> bpy.types.Object:
    candidates = parent_obj.children if parent_obj is not None else [o for o in bpy.data.objects if o.parent is None]
    for candidate in candidates:
        if (claimed is None or candidate not in claimed) and (
            candidate.name == name or candidate.name.startswith(f"{name}.")
        ):
            if claimed is not None:
                claimed.add(candidate)
            return candidate
    if name in objs_by_name and (claimed is None or objs_by_name[name] not in claimed):
        if claimed is not None:
            claimed.add(objs_by_name[name])
        return objs_by_name[name]
    raise AssertionError(f"GLB node '{name}' missing from Blender scene (empty socket dropped?)")
