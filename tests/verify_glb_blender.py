"""Headless Blender 5.3+ verification script for InspectExport .glb outputs.

Usage:
    blender.exe --background --factory-startup --python tests/verify_glb_blender.py -- <path-to.glb> [--allow-tiled-uvs]
"""

from __future__ import annotations

import json
import math
import struct
import sys
from collections.abc import Mapping, Sequence
from pathlib import Path
from typing import cast

import bpy
from mathutils import Matrix, Quaternion, Vector

TOLERANCE = 1e-4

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


def unity_ypr_to_quat_xyzw(yaw: float, pitch: float, roll: float) -> tuple[float, float, float, float]:
    """Matches System.Numerics.Quaternion.CreateFromYawPitchRoll(yaw, pitch, roll)."""
    half_roll = roll * 0.5
    sr, cr = math.sin(half_roll), math.cos(half_roll)
    half_pitch = pitch * 0.5
    sp, cp = math.sin(half_pitch), math.cos(half_pitch)
    half_yaw = yaw * 0.5
    sy, cy = math.sin(half_yaw), math.cos(half_yaw)

    x = cy * sp * cr + sy * cp * sr
    y = sy * cp * cr - cy * sp * sr
    z = cy * cp * sr - sy * sp * cr
    w = cy * cp * cr + sy * sp * sr
    norm = math.sqrt(x * x + y * y + z * z + w * w)
    return (x / norm, y / norm, z / norm, w / norm)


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


def read_glb_json(glb_path: Path) -> dict[str, object]:
    raw = glb_path.read_bytes()
    if len(raw) < 20 or raw[:4] != b"glTF":
        raise AssertionError(f"Not a valid GLB file: {glb_path}")
    _, version, total_len = struct.unpack_from("<4sII", raw, 0)
    if version != 2 or total_len != len(raw):
        raise AssertionError(f"Unexpected GLB header version={version}, len={total_len} vs {len(raw)}")
    chunk_len, chunk_type = struct.unpack_from("<I4s", raw, 12)
    if chunk_type != b"JSON":
        raise AssertionError(f"First GLB chunk is {chunk_type!r}, expected b'JSON'")
    parsed = json.loads(raw[20 : 20 + chunk_len].decode("utf-8"))
    if not isinstance(parsed, dict):
        raise AssertionError("GLB JSON root must be an object")
    return cast(dict[str, object], parsed)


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
    t = (float(raw_t[0]), float(raw_t[1]), float(raw_t[2]))
    q = (float(raw_q[0]), float(raw_q[1]), float(raw_q[2]), float(raw_q[3]))
    s = (float(raw_s[0]), float(raw_s[1]), float(raw_s[2]))
    return compose_trs_column_matrix(t, q, s)


def assert_matrices_close(label: str, expected: Matrix, actual: Matrix, tol: float = TOLERANCE) -> None:
    max_diff = 0.0
    for r in range(4):
        for c in range(4):
            diff = abs(expected[r][c] - actual[r][c])
            if diff > max_diff:
                max_diff = diff
    if max_diff > tol:
        raise AssertionError(
            f"Matrix mismatch for {label} (max diff {max_diff:.6f} > {tol}):\n"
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


def verify_extras_idproperty(label: str, container: bpy.types.ID, require_node_fields: bool = True) -> Mapping[str, object]:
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


def verify_materials(gltf_json: Mapping[str, object]) -> None:
    mats_by_name = {m.name: m for m in bpy.data.materials}
    saw_mr_non_color = False
    saw_normal_non_color = False

    materials_list = cast(Sequence[Mapping[str, object]], gltf_json.get("materials", ()))
    for mat_def in materials_list:
        name = str(mat_def["name"])
        if name not in mats_by_name:
            raise AssertionError(f"Expected imported material '{name}' not found in bpy.data.materials")
        mat = mats_by_name[name]
        if mat.node_tree is None:
            raise AssertionError(f"Material '{name}' has no shader node tree")

        principled = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if principled is None:
            raise AssertionError(f"Material '{name}' has no Principled BSDF node")

        # Verify Base Color texture (if present in glTF)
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

        # Verify MetallicRoughness Non-Color wiring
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
            saw_mr_non_color = True

        # Verify Normal map Non-Color wiring + Normal Map node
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
            saw_normal_non_color = True

        # Verify OPAQUE materials do not drive Principled BSDF Alpha
        alpha_mode = str(mat_def.get("alphaMode", "OPAQUE"))
        if alpha_mode == "OPAQUE" and principled.inputs["Alpha"].is_linked:
            raise AssertionError(f"Opaque material '{name}' must not link a texture into Principled BSDF Alpha")

        # Verify material extras if present in glTF
        mat_extras = mat_def.get("extras")
        if isinstance(mat_extras, Mapping) and "inspectExport" in mat_extras:
            mat_prop = verify_extras_idproperty(f"material '{name}'", mat, require_node_fields=False)
            if "shaderName" not in mat_prop:
                raise AssertionError(f"Material '{name}' inspectExport missing shaderName")
            if "floatPropertyValues" in mat_prop:
                vals = mat_prop["floatPropertyValues"]
                if isinstance(vals, str):
                    raise AssertionError(f"Material '{name}' floatPropertyValues corrupted to string: {vals!r}")

    if not saw_mr_non_color:
        raise AssertionError("No material with Non-Color MetallicRoughness wiring was verified")
    if not saw_normal_non_color:
        raise AssertionError("No material with Non-Color Normal map wiring was verified")


def verify_uvs(allow_tiled_uvs: bool) -> None:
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


def verify_hierarchy_and_matrices(gltf_json: Mapping[str, object]) -> None:
    # Verify asset.extras was NOT written (Blender ignores/drops it)
    asset_def = cast(Mapping[str, object], gltf_json.get("asset", {}))
    asset_extras = asset_def.get("extras")
    if asset_extras is not None:
        raise AssertionError(f"asset.extras must not be set (Blender drops it), found: {asset_extras!r}")

    # Verify scene extras
    verify_extras_idproperty("scene", bpy.context.scene, require_node_fields=True)

    nodes = cast(Sequence[Mapping[str, object]], gltf_json.get("nodes", ()))
    scenes = cast(Sequence[Mapping[str, object]], gltf_json.get("scenes", ()))
    if not scenes or not scenes[0].get("nodes"):
        raise AssertionError("GLB default scene has no root nodes")

    objs_by_name = {obj.name: obj for obj in bpy.data.objects}

    def resolve_child_object(name: str, parent_obj: bpy.types.Object | None) -> bpy.types.Object:
        candidates = parent_obj.children if parent_obj is not None else [o for o in bpy.data.objects if o.parent is None]
        for candidate in candidates:
            if candidate.name == name or candidate.name.startswith(f"{name}."):
                return candidate
        if name in objs_by_name:
            return objs_by_name[name]
        raise AssertionError(f"GLB node '{name}' missing from Blender scene (empty socket dropped?)")

    # Recursively compute expected glTF world matrices and verify Blender's imported matrix_world
    def check_node(node_idx: int, parent_gltf_world: Matrix, parent_obj: bpy.types.Object | None) -> None:
        node_def = nodes[node_idx]
        name = str(node_def["name"])
        obj = resolve_child_object(name, parent_obj)

        local_gltf = gltf_node_local_matrix(node_def)
        world_gltf = parent_gltf_world @ local_gltf

        # Blender glTF importer maps glTF world matrix M_gltf -> GLTF_TO_BLENDER @ M_gltf @ BLENDER_TO_GLTF
        # so that mesh coordinates and child sockets remain in Blender's Z-up RH frame.
        expected_blender_world = GLTF_TO_BLENDER @ world_gltf @ BLENDER_TO_GLTF
        assert_matrices_close(f"node '{name}' matrix_world (glTF->Blender)", expected_blender_world, obj.matrix_world)

        node_extras = node_def.get("extras")
        if isinstance(node_extras, Mapping) and "inspectExport" in node_extras:
            verify_extras_idproperty(f"object '{name}'", obj, require_node_fields=True)

        for child_idx in cast(Sequence[int], node_def.get("children", ())):
            check_node(child_idx, world_gltf, obj)

    root_indices = cast(Sequence[int], scenes[0]["nodes"])
    for r_idx in root_indices:
        check_node(r_idx, Matrix.Identity(4), None)

    # For the canonical synthetic weapon fixture, verify exact analytical S * M_unity * S matrices from Unity LH inputs
    root_obj = objs_by_name.get("weapon_ak74n_root")
    if root_obj is not None and root_obj["inspectExport"].get("itemId") == "item_ak74n_root":
        unity_local = {
            "weapon_ak74n_root": compose_trs_column_matrix((0.0, 0.0, 0.0), (0.0, 0.0, 0.0, 1.0), (1.0, 1.0, 1.0)),
            "mod_barrel": compose_trs_column_matrix(
                (-0.01, 0.05, 0.42), unity_ypr_to_quat_xyzw(-0.15, 0.25, -0.05), (1.0, 1.0, 1.0)
            ),
            "mod_scope": compose_trs_column_matrix(
                (0.02, 0.14, 0.25), unity_ypr_to_quat_xyzw(0.35, -0.20, 0.10), (1.0, 1.0, 1.0)
            ),
            "mod_muzzle": compose_trs_column_matrix(
                (0.0, 0.01, 0.31), unity_ypr_to_quat_xyzw(0.0, 0.0, 0.45), (1.1, 0.9, 1.0)
            ),
        }

        expected_unity_world = {
            "weapon_ak74n_root": unity_local["weapon_ak74n_root"],
            "mod_barrel": unity_local["weapon_ak74n_root"] @ unity_local["mod_barrel"],
            "mod_scope": unity_local["weapon_ak74n_root"] @ unity_local["mod_scope"],
            "mod_muzzle": unity_local["weapon_ak74n_root"] @ unity_local["mod_barrel"] @ unity_local["mod_muzzle"],
        }

        for name, m_unity_world in expected_unity_world.items():
            m_gltf_world = MIRROR_X @ m_unity_world @ MIRROR_X
            expected_blender_world = GLTF_TO_BLENDER @ m_gltf_world @ BLENDER_TO_GLTF
            assert_matrices_close(
                f"synthetic socket '{name}' S*M_unity*S matrix_world",
                expected_blender_world,
                objs_by_name[name].matrix_world,
            )

        # Explicitly verify mod_scope is an EMPTY socket with occupied == False
        scope_obj = objs_by_name["mod_scope"]
        if scope_obj.type != "EMPTY":
            raise AssertionError(f"Expected empty socket 'mod_scope' to import as EMPTY, got {scope_obj.type}")
        if bool(scope_obj["inspectExport"]["occupied"]):
            raise AssertionError("Expected empty socket 'mod_scope' occupied == False")

        # Verify UV V-flip round-trip: glTF stores (u, 1 - v), Blender flips back to original Unity (u, v)
        expected_uvs = {(0.1, 0.2), (0.9, 0.2), (0.9, 0.85), (0.1, 0.85)}
        root_uvs = {
            (round(loop_uv.uv.x, 4), round(loop_uv.uv.y, 4))
            for loop_uv in root_obj.data.uv_layers[0].data
        }
        if root_uvs != expected_uvs:
            raise AssertionError(f"Synthetic root UV round-trip mismatch: expected {expected_uvs}, got {root_uvs}")


def main() -> int:
    if "--" not in sys.argv:
        print("Usage: blender --background --factory-startup --python tests/verify_glb_blender.py -- <glb_path>", file=sys.stderr)
        return 2

    args = sys.argv[sys.argv.index("--") + 1 :]
    allow_tiled_uvs = "--allow-tiled-uvs" in args
    positional = [a for a in args if not a.startswith("--")]
    if len(positional) != 1:
        print(f"Expected exactly 1 GLB path argument, got: {positional}", file=sys.stderr)
        return 2

    glb_path = Path(positional[0]).resolve()
    if not glb_path.is_file():
        print(f"GLB file not found: {glb_path}", file=sys.stderr)
        return 2

    gltf_json = read_glb_json(glb_path)

    bpy.ops.wm.read_factory_settings(use_empty=True)
    result = bpy.ops.import_scene.gltf(filepath=str(glb_path))
    if "FINISHED" not in result:
        raise AssertionError(f"Blender glTF import did not finish: {result}")

    bpy.context.view_layer.update()

    verify_uvs(allow_tiled_uvs=allow_tiled_uvs)
    verify_materials(gltf_json)
    verify_hierarchy_and_matrices(gltf_json)

    print(
        f"PASS: Verified {glb_path.name} in Blender {bpy.app.version_string.strip()} "
        f"({len(bpy.data.objects)} objects, {len(bpy.data.meshes)} meshes, {len(bpy.data.materials)} materials)"
    )
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:  # noqa: BLE001 - top-level CLI boundary logs failure and exits non-zero
        print(f"FAIL: {exc}", file=sys.stderr)
        sys.exit(1)
