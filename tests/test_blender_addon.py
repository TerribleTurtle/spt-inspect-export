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
from inspect_export import importer, inspection, metadata, sockets  # noqa: E402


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


def _create_box_mesh_object(name: str, size: float, loc: Vector, mat: bpy.types.Material | None = None) -> bpy.types.Object:
    mesh = bpy.data.meshes.new(f"{name}_mesh")
    half = size * 0.5
    verts = [
        (-half, -half, -half),
        (half, -half, -half),
        (half, half, -half),
        (-half, half, -half),
        (-half, -half, half),
        (half, -half, half),
        (half, half, half),
        (-half, half, half),
    ]
    faces = [
        (0, 1, 2, 3),
        (4, 5, 6, 7),
        (0, 1, 5, 4),
        (2, 3, 7, 6),
        (1, 2, 6, 5),
        (0, 3, 7, 4),
    ]
    mesh.from_pydata(verts, [], faces)
    mesh.update()
    if mat is not None:
        mesh.materials.append(mat)
    obj = bpy.data.objects.new(name, mesh)
    obj.location = loc
    return obj


def test_wave_2_3_exploded_view_and_blend_reload(temp_dir: Path, g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    bpy.context.view_layer.update()

    # Record exact rest world matrices for every object in the weapon hierarchy
    rest_worlds = {obj.name: obj.matrix_world.copy() for obj in metadata.iter_subtree(g3_root)}
    sight_mesh = next(
        obj for obj in metadata.iter_subtree(g3_root)
        if metadata.strip_blender_dup_suffix(obj.name) == "sight_rear_g3_drum"
    )
    sight_parent = sight_mesh.parent
    assert sight_parent is not None and metadata.is_mod_socket(sight_parent)
    # Verify rotated parent precondition (non-identity rotation matrix on mod_sight_rear)
    rot_diff = max(abs(sight_parent.matrix_world.to_3x3()[r][c] - (1.0 if r == c else 0.0)) for r in range(3) for c in range(3))
    assert rot_diff > 0.05, "Expected rotated mod_sight_rear parent to exercise parent-local vector transform"

    # Explode via scene UI proxy property to 0.5 -> 1.0
    bpy.context.view_layer.objects.active = g3_root
    bpy.context.scene.inspect_export.explode_factor = 0.5
    assert abs(bpy.context.scene.inspect_export.explode_factor - 0.5) < 1e-6
    assert abs(float(g3_root[inspection.PROP_EXPLODE_FACTOR]) - 0.5) < 1e-6
    assert inspection.PROP_REST_LOC in sight_mesh and inspection.PROP_EXPLODE_VEC in sight_mesh

    pos_half = sight_mesh.matrix_world.translation.copy()
    disp_half = pos_half - rest_worlds[sight_mesh.name].translation
    assert disp_half.length > 0.02, f"Expected noticeable world displacement at 0.5, got {disp_half.length}"

    bpy.context.scene.inspect_export.explode_factor = 1.0
    pos_full = sight_mesh.matrix_world.translation.copy()
    disp_full = pos_full - rest_worlds[sight_mesh.name].translation
    # Linear scaling in world space despite rotated mod_reciever -> mod_sight_rear chain
    assert (disp_full - disp_half * 2.0).length < 1e-5, (
        f"Expected exact linear world displacement across rotated parents: full={disp_full}, 2*half={disp_half * 2.0}"
    )

    # Persist exploded state to .blend, reload, and verify exact reset to rest pose
    g3_root_name = g3_root.name
    sight_mesh_name = sight_mesh.name
    blend_path = temp_dir / "exploded_roundtrip.blend"
    bpy.ops.wm.save_as_mainfile(filepath=str(blend_path))
    bpy.ops.wm.open_mainfile(filepath=str(blend_path))

    reloaded_root = bpy.data.objects[g3_root_name]
    assert abs(inspection.get_item_explode_factor(reloaded_root) - 1.0) < 1e-6
    inspection.reset_item_explode(reloaded_root, context=bpy.context)
    assert abs(inspection.get_item_explode_factor(reloaded_root)) < 1e-6

    for obj in metadata.iter_subtree(reloaded_root):
        assert inspection.PROP_REST_LOC not in obj, f"Stale ie_rest_loc left on {obj.name}"
        assert inspection.PROP_EXPLODE_VEC not in obj, f"Stale ie_explode_vec left on {obj.name}"
        assert_matrices_close(
            f"restored {obj.name} analytical world after .blend reload",
            rest_worlds[obj.name],
            metadata.compute_world_matrix(obj),
            tol=1e-6,
        )
        if not obj.hide_viewport:
            assert_matrices_close(
                f"restored {obj.name} matrix_world after .blend reload",
                rest_worlds[obj.name],
                obj.matrix_world,
                tol=1e-6,
            )

    # Detach while exploded must auto-reset explode before detaching so world pose is rest pose
    bpy.context.view_layer.objects.active = reloaded_root
    inspection.set_item_explode_factor(bpy.context, reloaded_root, 0.8)
    reloaded_sight = bpy.data.objects[sight_mesh_name]
    detached, _ = sockets.detach_attachment(bpy.context, reloaded_sight)
    assert detached == reloaded_sight
    assert abs(inspection.get_item_explode_factor(reloaded_root)) < 1e-6
    assert_matrices_close("detached sight after explode auto-reset", rest_worlds[sight_mesh_name], reloaded_sight.matrix_world, tol=1e-5)


def test_wave_2_3_visibility_toggles(g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=True)
    col = g3_root.users_collection[0]

    # Add synthetic base weapon body + smaller base internal + reticle + DepthZwrite glass mesh
    weapon_mat = next(m for m in bpy.data.materials if metadata.strip_blender_dup_suffix(m.name) == "g3_mat")
    primary_body = _create_box_mesh_object("g3_receiver_body", size=0.40, loc=Vector((0.0, 0.0, 0.0)), mat=weapon_mat)
    bolt_carrier = _create_box_mesh_object("g3_bolt_carrier", size=0.08, loc=Vector((0.0, 0.05, 0.02)), mat=weapon_mat)

    reticle_mat = bpy.data.materials.new("test_reticle_mat")
    reticle_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Custom/OpticSight", "renderQueue": 3000}
    reticle_obj = _create_box_mesh_object("optic_reticle_quad", size=0.02, loc=Vector((0.0, 0.1, 0.1)), mat=reticle_mat)

    dzw_mat = bpy.data.materials.new("test_dzw_mag_mat")
    dzw_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Transparent/DepthZwriteDithered", "renderQueue": 3000}
    dzw_obj = _create_box_mesh_object("mag_window_clear", size=0.04, loc=Vector((0.0, -0.1, -0.05)), mat=dzw_mat)

    for obj in (primary_body, bolt_carrier, reticle_obj, dzw_obj):
        col.objects.link(obj)
        obj.parent = g3_root
    bpy.context.view_layer.update()

    # 1. Base Internals: hides bolt_carrier (and smaller root meshes) while keeping primary_body visible
    base_internals = inspection.find_base_internals(g3_root)
    assert bolt_carrier in base_internals and primary_body not in base_internals
    vis, _ = inspection.set_category_visibility(g3_root, "BASE_INTERNALS", action="HIDE")
    assert vis is False
    assert bolt_carrier.hide_viewport is True
    assert primary_body.hide_viewport is False

    # 2. Glass / Lenses: hides Custom/OpticGlass (sight_rear_g3_drum) and DepthZwrite (mag_window_clear)
    glass_objs = inspection.find_glass_objects(g3_root)
    assert dzw_obj in glass_objs
    assert any(metadata.strip_blender_dup_suffix(o.name) == "sight_rear_g3_drum" for o in glass_objs)
    vis, _ = inspection.set_category_visibility(g3_root, "GLASS", action="HIDE")
    assert vis is False and all(o.hide_viewport for o in glass_objs)

    # 3. Reticles: hides OpticSight reticle mesh only
    reticles = inspection.find_reticle_objects(g3_root)
    assert reticles == [reticle_obj]
    vis, _ = inspection.set_category_visibility(g3_root, "RETICLES", action="HIDE")
    assert vis is False and reticle_obj.hide_viewport is True

    # 4. Empty Sockets: hides unoccupied EMPTY mod_aim_camera, leaves occupied mod_reciever visible
    empty_socks = inspection.find_empty_socket_objects(g3_root)
    assert any(metadata.strip_blender_dup_suffix(o.name) == "mod_aim_camera" for o in empty_socks)
    assert all(metadata.strip_blender_dup_suffix(o.name) != "mod_reciever" for o in empty_socks)
    vis, _ = inspection.set_category_visibility(g3_root, "EMPTY_SOCKETS", action="HIDE")
    assert vis is False and all(o.hide_viewport for o in empty_socks)

    # Show all meshes restores mesh visibility cleanly
    inspection.show_all_meshes(g3_root)
    assert bolt_carrier.hide_viewport is False
    assert dzw_obj.hide_viewport is False
    assert reticle_obj.hide_viewport is False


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
                ("wave_2_3_exploded_view_and_blend_reload", lambda: test_wave_2_3_exploded_view_and_blend_reload(temp_dir, g3_glb)),
                ("wave_2_3_visibility_toggles", lambda: test_wave_2_3_visibility_toggles(g3_glb)),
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
