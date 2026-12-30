"""Headless Blender 5.3+ verification script for InspectExport .glb outputs.

Usage:
    blender.exe --background --factory-startup --python tests/verify_glb_blender.py -- <path-to.glb> [--allow-tiled-uvs]
"""

from __future__ import annotations

import math
import sys
from collections.abc import Mapping, Sequence
from pathlib import Path
from typing import cast

import bpy
from mathutils import Matrix

TESTS_DIR = Path(__file__).resolve().parent
if str(TESTS_DIR) not in sys.path:
    sys.path.insert(0, str(TESTS_DIR))

from _blender_glb_helpers import (  # noqa: E402
    BLENDER_TO_GLTF,
    GLTF_TO_BLENDER,
    MIRROR_X,
    assert_matrices_close,
    compose_trs_column_matrix,
    gltf_node_local_matrix,
    read_glb_json,
    resolve_gltf_child_object,
    verify_extras_idproperty,
    verify_material_pbr_wiring,
    verify_scene_and_asset_extras,
    verify_uvs,
)

TOLERANCE = 1e-4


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


def verify_materials(gltf_json: Mapping[str, object]) -> None:
    mats_by_name = {m.name: m for m in bpy.data.materials}
    saw_mr_non_color = False
    saw_normal_non_color = False

    materials_list = cast(Sequence[Mapping[str, object]], gltf_json.get("materials", ()))
    for mat_def in materials_list:
        info = verify_material_pbr_wiring(mat_def, mats_by_name)
        if info.roughness_images:
            saw_mr_non_color = True
        if info.normal_images:
            saw_normal_non_color = True

        if info.extras is not None:
            if "shaderName" not in info.extras:
                raise AssertionError(f"Material '{info.name}' inspectExport missing shaderName")
            if "floatPropertyValues" in info.extras:
                vals = info.extras["floatPropertyValues"]
                if isinstance(vals, str):
                    raise AssertionError(f"Material '{info.name}' floatPropertyValues corrupted to string: {vals!r}")

    if not saw_mr_non_color:
        raise AssertionError("No material with Non-Color MetallicRoughness wiring was verified")
    if not saw_normal_non_color:
        raise AssertionError("No material with Non-Color Normal map wiring was verified")


def verify_hierarchy_and_matrices(gltf_json: Mapping[str, object]) -> None:
    nodes, root_indices = verify_scene_and_asset_extras(gltf_json)
    objs_by_name = {obj.name: obj for obj in bpy.data.objects}

    # Recursively compute expected glTF world matrices and verify Blender's imported matrix_world
    def check_node(node_idx: int, parent_gltf_world: Matrix, parent_obj: bpy.types.Object | None) -> None:
        node_def = nodes[node_idx]
        name = str(node_def["name"])
        obj = resolve_gltf_child_object(name, parent_obj, objs_by_name)

        local_gltf = gltf_node_local_matrix(node_def)
        world_gltf = parent_gltf_world @ local_gltf

        # Blender glTF importer maps glTF world matrix M_gltf -> GLTF_TO_BLENDER @ M_gltf @ BLENDER_TO_GLTF
        # so that mesh coordinates and child sockets remain in Blender's Z-up RH frame.
        expected_blender_world = GLTF_TO_BLENDER @ world_gltf @ BLENDER_TO_GLTF
        assert_matrices_close(
            f"node '{name}' matrix_world (glTF->Blender)",
            expected_blender_world,
            obj.matrix_world,
            tol=TOLERANCE,
        )

        node_extras = node_def.get("extras")
        if isinstance(node_extras, Mapping) and "inspectExport" in node_extras:
            verify_extras_idproperty(f"object '{name}'", obj, require_node_fields=True)

        for child_idx in cast(Sequence[int], node_def.get("children", ())):
            check_node(child_idx, world_gltf, obj)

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
