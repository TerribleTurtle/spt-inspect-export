"""Headless Blender 4.2+/5.3+ test suite for the Inspect Export companion Extension.

Usage:
    blender.exe --background --factory-startup --python tests/test_blender_addon.py
"""

from __future__ import annotations

import os
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import bpy
from mathutils import Matrix, Vector

REPO_ROOT = Path(__file__).resolve().parent.parent
BLENDER_PARENT = REPO_ROOT / "blender"
if str(BLENDER_PARENT) not in sys.path:
    sys.path.insert(0, str(BLENDER_PARENT))

import inspect_export  # noqa: E402
from inspect_export import importer, metadata, sockets  # noqa: E402


def bootstrap_glb_fixtures(temp_dir: Path) -> tuple[Path, Path]:
    """Generates real C# GLB fixtures into temp_dir via dotnet test (zero repo mutations)."""
    ak_glb = temp_dir / "weapon_ak74n.glb"
    g3_glb = temp_dir / "weapon_hk_g3.glb"

    env = os.environ.copy()
    env["INSPECT_EXPORT_WRITE_TEST_GLB"] = str(ak_glb)
    env["INSPECT_EXPORT_WRITE_BENCH_GLB"] = str(g3_glb)

    proc = subprocess.run(
        [
            "dotnet",
            "test",
            str(REPO_ROOT / "tests" / "InspectExport.Tests" / "InspectExport.Tests.csproj"),
            "--filter",
            "FullyQualifiedName~GltfExportBuilderTests",
            "--verbosity",
            "minimal",
        ],
        cwd=str(REPO_ROOT),
        env=env,
        capture_output=True,
        text=True,
        check=False,
    )
    if proc.returncode != 0:
        raise AssertionError(
            f"dotnet test fixture bootstrap failed (exit {proc.returncode}):\n"
            f"STDOUT:\n{proc.stdout}\nSTDERR:\n{proc.stderr}"
        )

    if not ak_glb.is_file() or not g3_glb.is_file():
        raise AssertionError(f"Expected generated fixtures in {temp_dir}, got {list(temp_dir.iterdir())}")

    # Ensure deterministic newest ordering (g3 newest, ak older)
    now = time.time()
    os.utime(ak_glb, (now - 10.0, now - 10.0))
    os.utime(g3_glb, (now, now))
    return ak_glb, g3_glb


def reset_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def test_wave_2_1_registration_and_preferences() -> None:
    reset_scene()
    prefs = inspect_export.get_preferences(bpy.context)
    assert prefs.use_item_collection is True
    assert prefs.show_sockets_on_import is False
    assert prefs.export_dir.endswith("InspectExport")

    # Verify clean unregister -> re-register round-trip
    inspect_export.unregister()
    assert not hasattr(bpy.types.Scene, "inspect_export")
    inspect_export.register()
    assert hasattr(bpy.types.Scene, "inspect_export")


def test_wave_2_1_metadata_and_folder_scan(temp_dir: Path, ak_glb: Path, g3_glb: Path) -> None:
    assert metadata.strip_blender_dup_suffix("mod_scope.001") == "mod_scope"
    assert metadata.strip_blender_dup_suffix("weapon_hk_g3.012") == "weapon_hk_g3"
    assert metadata.strip_blender_dup_suffix("mod_barrel") == "mod_barrel"

    listed = importer.list_glb_exports(str(temp_dir))
    assert [p.name for p in listed] == [g3_glb.name, ak_glb.name], f"Unexpected order: {listed}"

    reset_scene()
    count = importer.refresh_export_file_list(bpy.context, str(temp_dir))
    assert count == 2
    assert bpy.context.scene.inspect_export.export_files[0].name == g3_glb.name


def test_wave_2_1_import_collection_and_socket_styling(ak_glb: Path, g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(
        bpy.context,
        str(g3_glb),
        use_item_collection=True,
        show_sockets=False,
    )
    assert metadata.strip_blender_dup_suffix(g3_root.name) == "weapon_hk_g3"
    assert g3_root.users_collection[0].name == "weapon_hk_g3"

    g3_sockets = metadata.iter_item_sockets(g3_root)
    socket_names = {metadata.strip_blender_dup_suffix(s.name): s for s in g3_sockets}
    assert {"mod_reciever", "mod_magazine", "mod_muzzle", "mod_sight_rear", "mod_aim_camera"} <= set(socket_names)

    # EMPTY sockets styled and hidden; MESH sockets remain visible
    aim_cam = socket_names["mod_aim_camera"]
    assert aim_cam.type == "EMPTY"
    assert aim_cam.empty_display_type == "PLAIN_AXES"
    assert abs(aim_cam.empty_display_size - 0.015) < 1e-6
    assert aim_cam.hide_viewport is True
    assert aim_cam.hide_render is True
    assert metadata.is_socket_occupied_live(aim_cam) is False

    reciever_sock = socket_names["mod_reciever"]
    assert reciever_sock.type == "EMPTY"
    assert reciever_sock.hide_viewport is True
    assert metadata.is_socket_occupied_live(reciever_sock) is True

    mag_sock = socket_names["mod_magazine"]
    assert mag_sock.type == "MESH"
    assert mag_sock.hide_viewport is False, "MESH-typed mod_* socket must never be hidden by EMPTY gizmo styling"

    # Double-import same GLB + second GLB to test .001 suffix handling and ancestor-walk isolation
    g3_root_dup = importer.import_glb_file(
        bpy.context,
        str(g3_glb),
        use_item_collection=True,
        show_sockets=False,
    )
    ak_root = importer.import_glb_file(
        bpy.context,
        str(ak_glb),
        use_item_collection=True,
        show_sockets=False,
    )

    assert g3_root != g3_root_dup
    assert metadata.strip_blender_dup_suffix(g3_root_dup.name) == "weapon_hk_g3"
    assert g3_root.users_collection[0] != g3_root_dup.users_collection[0]

    # Ancestor walk from deep children must isolate each imported item independently of scene['inspectExport']
    g3_first_aim = next(s for s in metadata.iter_item_sockets(g3_root) if metadata.strip_blender_dup_suffix(s.name) == "mod_aim_camera")
    g3_dup_aim = next(s for s in metadata.iter_item_sockets(g3_root_dup) if metadata.strip_blender_dup_suffix(s.name) == "mod_aim_camera")
    ak_scope = next(s for s in metadata.iter_item_sockets(ak_root) if metadata.strip_blender_dup_suffix(s.name) == "mod_scope")

    assert metadata.resolve_item_root(g3_first_aim) == g3_root
    assert metadata.resolve_item_root(g3_dup_aim) == g3_root_dup
    assert metadata.resolve_item_root(ak_scope) == ak_root
    assert metadata.compute_live_slot_path(g3_dup_aim, g3_root_dup) == "root/mod_reciever/mod_sight_rear/mod_aim_camera"
    assert ak_scope.type == "EMPTY" and ak_scope.hide_viewport is True


def assert_matrices_close(label: str, expected: Matrix, actual: Matrix, tol: float = 1e-5) -> None:
    max_diff = max(abs(expected[r][c] - actual[r][c]) for r in range(4) for c in range(4))
    if max_diff > tol:
        raise AssertionError(f"{label}: matrix mismatch (max_diff={max_diff:.6e} > {tol})\n{expected}\nvs\n{actual}")


def test_wave_2_2_socket_browser_detach_and_snap(ak_glb: Path, g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    ak_root = importer.import_glb_file(bpy.context, str(ak_glb), use_item_collection=True, show_sockets=False)

    # Sync socket list on G3 and verify live occupancy & paths
    count = sockets.sync_socket_list(bpy.context, g3_root)
    assert count >= 5
    items_by_name = {item.display_name: item for item in bpy.context.scene.inspect_export.socket_items}
    assert items_by_name["mod_sight_rear"].occupied is True
    assert items_by_name["mod_aim_camera"].occupied is False
    assert items_by_name["mod_aim_camera"].slot_path == "root/mod_reciever/mod_sight_rear/mod_aim_camera"
    assert items_by_name["mod_magazine"].socket_type == "MESH"

    # Toggle EMPTY sockets on/off without ever hiding MESH sockets
    g3_sockets = {metadata.strip_blender_dup_suffix(s.name): s for s in metadata.iter_item_sockets(g3_root)}
    visible, affected = sockets.toggle_empty_sockets(g3_root, action="SHOW")
    assert visible is True and affected >= 3
    assert g3_sockets["mod_aim_camera"].hide_viewport is False
    assert g3_sockets["mod_magazine"].hide_viewport is False

    visible, _ = sockets.toggle_empty_sockets(g3_root, action="HIDE")
    assert visible is False
    assert g3_sockets["mod_aim_camera"].hide_viewport is True
    assert g3_sockets["mod_magazine"].hide_viewport is False

    # Add an unannotated prefab wrapper + child sub-part under mod_sight_rear to test deep wrapper walk
    sight_sock = g3_sockets["mod_sight_rear"]
    sight_mesh = metadata.get_socket_direct_occupants(sight_sock)[0]
    sub_child = bpy.data.objects.new("sight_sub_screw", None)
    g3_root.users_collection[0].objects.link(sub_child)
    sub_child.parent = sight_mesh
    sub_child.location = Vector((0.01, 0.02, 0.03))
    bpy.context.view_layer.update()

    # Detach from nested child should climb to sight_mesh, preserve exact world matrix, and mark mod_sight_rear empty
    saved_sight_world = sight_mesh.matrix_world.copy()
    detached, msg = sockets.detach_attachment(bpy.context, sub_child)
    assert detached == sight_mesh, f"Expected sight_mesh, got {detached} ({msg})"
    assert sight_mesh.parent is None
    assert_matrices_close("detached sight world", saved_sight_world, sight_mesh.matrix_world)
    assert metadata.is_socket_occupied_live(sight_sock) is False

    # Live socket browser must immediately reflect mod_sight_rear unoccupied (ignoring stale extras['occupied']=True)
    items_by_name = {item.display_name: item for item in bpy.context.scene.inspect_export.socket_items}
    assert items_by_name["mod_sight_rear"].occupied is False

    # MESH-typed socket detach: reject by default, clone safely when clone_mesh_socket=True
    mag_sock = g3_sockets["mod_magazine"]
    mag_world = mag_sock.matrix_world.copy()
    rejected, reject_msg = sockets.detach_attachment(bpy.context, mag_sock, clone_mesh_socket=False)
    assert rejected is None and "MESH-typed" in reject_msg
    assert mag_sock.parent is not None, "Original MESH socket must remain parented"

    cloned, _ = sockets.detach_attachment(bpy.context, mag_sock, clone_mesh_socket=True)
    assert cloned is not None and cloned != mag_sock
    assert cloned.parent is None
    assert not metadata.is_mod_socket(cloned)
    assert_matrices_close("cloned mesh socket world", mag_world, cloned.matrix_world)
    assert mag_sock.parent is not None, "Original MESH socket must still remain intact after clone"

    # Snap detached sight onto AK-74N's empty mod_scope socket -> exact world match & Collection sync
    ak_scope = next(s for s in metadata.iter_item_sockets(ak_root) if metadata.strip_blender_dup_suffix(s.name) == "mod_scope")
    ok, snap_msg = sockets.snap_attachment_to_socket(bpy.context, sight_mesh, ak_scope, swap_existing=False)
    assert ok, f"Expected snap success: {snap_msg}"
    assert sight_mesh.parent == ak_scope
    assert_matrices_close("snapped matrix_parent_inverse", Matrix.Identity(4), sight_mesh.matrix_parent_inverse)
    assert_matrices_close("snapped matrix_basis", Matrix.Identity(4), sight_mesh.matrix_basis)
    assert_matrices_close("snapped world == target socket", ak_scope.matrix_world, sight_mesh.matrix_world)
    assert sight_mesh.users_collection[0] == ak_scope.users_collection[0]
    assert metadata.is_socket_occupied_live(ak_scope) is True

    # Live slotPath of sight's child socket (mod_aim_camera) now reflects its new parent under AK-74N
    aim_cam = g3_sockets["mod_aim_camera"]
    assert metadata.compute_live_slot_path(aim_cam, ak_root) == "root/mod_scope/mod_aim_camera"

    # Parent-cycle guard: snapping sight_mesh onto its own child socket mod_aim_camera must fail
    cycle_ok, cycle_msg = sockets.snap_attachment_to_socket(bpy.context, sight_mesh, aim_cam)
    assert not cycle_ok and "cycle" in cycle_msg.lower()

    # Occupied socket guard without swap vs with swap_existing=True
    occ_ok, _ = sockets.snap_attachment_to_socket(bpy.context, cloned, ak_scope, swap_existing=False)
    assert not occ_ok

    swap_ok, swap_msg = sockets.snap_attachment_to_socket(bpy.context, cloned, ak_scope, swap_existing=True)
    assert swap_ok, f"Expected swap success: {swap_msg}"
    assert cloned.parent == ak_scope
    assert sight_mesh.parent is None


def main() -> int:
    inspect_export.register()
    try:
        with tempfile.TemporaryDirectory(prefix="inspect_export_test_") as tmp:
            temp_dir = Path(tmp)
            ak_glb, g3_glb = bootstrap_glb_fixtures(temp_dir)

            tests = [
                ("wave_2_1_registration_and_preferences", lambda: test_wave_2_1_registration_and_preferences()),
                ("wave_2_1_metadata_and_folder_scan", lambda: test_wave_2_1_metadata_and_folder_scan(temp_dir, ak_glb, g3_glb)),
                ("wave_2_1_import_collection_and_socket_styling", lambda: test_wave_2_1_import_collection_and_socket_styling(ak_glb, g3_glb)),
                ("wave_2_2_socket_browser_detach_and_snap", lambda: test_wave_2_2_socket_browser_detach_and_snap(ak_glb, g3_glb)),
            ]
            for name, fn in tests:
                fn()
                print(f"PASS: {name}")
    finally:
        inspect_export.unregister()

    print(f"ALL BLENDER ADDON TESTS PASSED ({bpy.app.version_string.strip()})")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except Exception as exc:  # noqa: BLE001 - top-level test runner boundary
        import traceback

        traceback.print_exc()
        print(f"FAIL: {exc}", file=sys.stderr)
        sys.exit(1)
