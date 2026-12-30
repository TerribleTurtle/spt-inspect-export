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

REPO_ROOT = Path(__file__).resolve().parent.parent
BLENDER_PARENT = REPO_ROOT / "blender"
if str(BLENDER_PARENT) not in sys.path:
    sys.path.insert(0, str(BLENDER_PARENT))

import inspect_export  # noqa: E402
from inspect_export import importer, metadata  # noqa: E402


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
