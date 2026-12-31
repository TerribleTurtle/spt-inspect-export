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

TESTS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TESTS_DIR.parent
BLENDER_PARENT = REPO_ROOT / "blender"
if str(TESTS_DIR) not in sys.path:
    sys.path.insert(0, str(TESTS_DIR))
if str(BLENDER_PARENT) not in sys.path:
    sys.path.insert(0, str(BLENDER_PARENT))

from _blender_glb_helpers import assert_matrices_close  # noqa: E402
import inspect_export  # noqa: E402
from inspect_export import importer, inspection, lookdev, metadata, sockets  # noqa: E402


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
    assert_matrices_close("detached sight world", saved_sight_world, sight_mesh.matrix_world, tol=1e-5)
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
    assert not metadata.is_item_root_candidate(cloned)
    assert cloned not in metadata.list_scene_item_roots(bpy.context)
    assert_matrices_close("cloned mesh socket world", mag_world, cloned.matrix_world, tol=1e-5)
    assert mag_sock.parent is not None, "Original MESH socket must still remain intact after clone"

    # Snap detached sight onto AK-74N's empty mod_scope socket -> exact world match & Collection sync
    ak_scope = next(s for s in metadata.iter_item_sockets(ak_root) if metadata.strip_blender_dup_suffix(s.name) == "mod_scope")
    ok, snap_msg = sockets.snap_attachment_to_socket(bpy.context, sight_mesh, ak_scope, swap_existing=False)
    assert ok, f"Expected snap success: {snap_msg}"
    assert sight_mesh.parent == ak_scope
    assert_matrices_close("snapped matrix_parent_inverse", Matrix.Identity(4), sight_mesh.matrix_parent_inverse, tol=1e-5)
    assert_matrices_close("snapped matrix_basis", Matrix.Identity(4), sight_mesh.matrix_basis, tol=1e-5)
    assert_matrices_close("snapped world == target socket", ak_scope.matrix_world, sight_mesh.matrix_world, tol=1e-5)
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

    # MESH-typed socket must reject snapping (both swap_existing=False and True)
    mesh_snap_ok, mesh_snap_msg = sockets.snap_attachment_to_socket(bpy.context, sight_mesh, mag_sock, swap_existing=False)
    assert not mesh_snap_ok and "MESH-typed" in mesh_snap_msg
    mesh_snap_swap_ok, _ = sockets.snap_attachment_to_socket(bpy.context, sight_mesh, mag_sock, swap_existing=True)
    assert not mesh_snap_swap_ok


def test_wave_2_2_operator_guards_multiscene_and_stale_list(ak_glb: Path, g3_glb: Path) -> None:
    reset_scene()
    # Create an unlinked orphan object in bpy.data.objects (outside active ViewLayer) to verify zero RuntimeError
    orphan = bpy.data.objects.new("orphan_outside_viewlayer", None)
    assert orphan.name not in bpy.context.view_layer.objects

    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    ak_root = importer.import_glb_file(bpy.context, str(ak_glb), use_item_collection=True, show_sockets=False)

    # socket_items currently points to ak_root (stale for g3_root).
    # Selecting g3_root and clicking Detach must sync & cancel cleanly rather than detaching from ak_root!
    metadata.select_only_object(bpy.context, g3_root)
    res_stale = bpy.ops.inspect_export.detach_attachment()
    assert "CANCELLED" in res_stale
    assert bpy.context.scene.inspect_export.socket_root_name == g3_root.name

    # Selecting mounted sight_rear_g3_drum (which has slotId == "") and invoking the operator must detach sight_rear_g3_drum,
    # NOT fall back to index 0 (mod_reciever)! Even when sight_rear_g3_drum is hidden in viewport!
    sight_mesh = next(
        o for o in metadata.iter_subtree(g3_root)
        if metadata.strip_blender_dup_suffix(o.name) == "sight_rear_g3_drum"
    )
    reciever_mesh = next(
        o for o in metadata.iter_subtree(g3_root)
        if metadata.strip_blender_dup_suffix(o.name) == "reciever_g3_upper"
    )
    sight_mesh.hide_viewport = True
    bpy.context.view_layer.objects.active = sight_mesh
    res_detach = bpy.ops.inspect_export.detach_attachment()
    assert "FINISHED" in res_detach
    assert sight_mesh.parent is None, "Operator must detach the active mounted mesh, not fallback socket 0"
    assert sight_mesh.hide_viewport is False, "Detached object must be safely unhidden when selected"
    assert reciever_mesh.parent is not None, "Upper receiver must remain mounted in mod_reciever"

    # Select socket operator must also succeed without crashing on orphan_outside_viewlayer
    bpy.context.scene.inspect_export.socket_index = 0
    metadata.select_only_object(bpy.context, g3_root)
    res_sel = bpy.ops.inspect_export.select_socket()
    assert "FINISHED" in res_sel
    assert ak_root.parent is None

    # Excluding target_root's collection from active ViewLayer must not raise RuntimeError in _resolve_snap_attachment
    g3_col = g3_root.users_collection[0]
    g3_layer_col = next(
        lc for lc in bpy.context.view_layer.layer_collection.children if lc.collection == g3_col
    )
    g3_empty_sock = next(
        s for s in metadata.iter_item_sockets(g3_root)
        if s.type == "EMPTY" and not metadata.is_socket_occupied_live(s)
    )
    loose_att = bpy.data.objects.new("loose_snap_attachment", None)
    bpy.context.scene.collection.objects.link(loose_att)
    g3_layer_col.exclude = True
    bpy.context.view_layer.update()
    try:
        assert g3_root.name not in bpy.context.view_layer.objects
        metadata.select_only_object(bpy.context, ak_root)
        loose_att.select_set(True)
        cand, err = sockets._resolve_snap_attachment(bpy.context, g3_empty_sock)
        assert cand == loose_att and err == "", f"Expected loose_att candidate, got {cand!r}, err={err!r}"
    finally:
        g3_layer_col.exclude = False
        bpy.context.view_layer.update()
        bpy.data.objects.remove(loose_att, do_unlink=True)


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

    # Add realistic G3-like root receiver housing (smaller than a long bolt_carrier rod!) + internals + reticle + DepthZwrite glass
    weapon_mat = next(m for m in bpy.data.materials if metadata.strip_blender_dup_suffix(m.name) == "g3_mat")
    primary_body = _create_box_mesh_object("weapon_hk_g3_LOD0", size=0.20, loc=Vector((0.0, 0.0, 0.0)), mat=weapon_mat)
    bolt_carrier_parent = bpy.data.objects.new("weapon_bolt_carrier", None)
    col.objects.link(bolt_carrier_parent)
    bolt_carrier_parent.parent = g3_root
    # Deliberately LARGER diagonal than primary_body (like real HK G3 bolt carrier rod vs SEF lower!)
    bolt_carrier = _create_box_mesh_object("weapon_hk_g3_bolt_carrier_LOD0", size=0.45, loc=Vector((0.0, 0.05, 0.02)), mat=weapon_mat)
    col.objects.link(bolt_carrier)
    bolt_carrier.parent = bolt_carrier_parent

    reticle_mat = bpy.data.materials.new("test_reticle_mat")
    reticle_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Custom/OpticSight", "renderQueue": 3000}
    reticle_obj = _create_box_mesh_object("optic_reticle_quad", size=0.02, loc=Vector((0.0, 0.1, 0.1)), mat=reticle_mat)

    dzw_mat = bpy.data.materials.new("test_dzw_mag_mat")
    dzw_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Transparent/DepthZwriteDithered", "renderQueue": 3000}
    dzw_obj = _create_box_mesh_object("mag_window_clear", size=0.04, loc=Vector((0.0, -0.1, -0.05)), mat=dzw_mat)

    for obj in (primary_body, reticle_obj, dzw_obj):
        col.objects.link(obj)
        obj.parent = g3_root
    bpy.context.view_layer.update()

    # 1. Base Internals: hides bolt_carrier EVEN THOUGH it is longer than primary_body, keeping primary_body visible
    base_internals = inspection.find_base_internals(g3_root)
    assert bolt_carrier in base_internals and primary_body not in base_internals
    vis, _ = inspection.set_category_visibility(g3_root, "BASE_INTERNALS", action="HIDE")
    assert vis is False
    assert bolt_carrier.hide_viewport is True
    assert primary_body.hide_viewport is False

    # 1b. Attachments: hides mounted mod_* meshes while leaving primary_body visible
    att_meshes = inspection.find_attachment_meshes(g3_root)
    assert len(att_meshes) >= 3 and primary_body not in att_meshes
    vis, _ = inspection.set_category_visibility(g3_root, "ATTACHMENTS", action="HIDE")
    assert vis is False and all(o.hide_viewport for o in att_meshes)
    assert primary_body.hide_viewport is False
    inspection.set_category_visibility(g3_root, "ATTACHMENTS", action="SHOW")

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

    # Verify cached category lookup matches uncached results exactly
    for cat_id in ("BASE_INTERNALS", "ATTACHMENTS", "GLASS", "RETICLES"):
        assert inspection.get_cached_category_objects(g3_root, cat_id) == inspection.get_category_objects(g3_root, cat_id)

    # Show all meshes restores mesh visibility cleanly
    inspection.show_all_meshes(g3_root)
    assert bolt_carrier.hide_viewport is False
    assert dzw_obj.hide_viewport is False
    assert reticle_obj.hide_viewport is False


def test_wave_2_4_studio_idempotency_and_analytical_framing(g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    bpy.context.view_layer.objects.active = g3_root

    # Setup studio twice — must be strictly idempotent (zero duplicate lights/backdrops/cameras)
    studio_col_1 = lookdev.setup_studio(bpy.context, g3_root)
    obj_count_1 = len(bpy.data.objects)
    studio_objs_1 = sorted(o.name for o in studio_col_1.objects)
    assert len(studio_objs_1) == 5, f"Expected 3 lights + backdrop + camera, got {studio_objs_1}"

    studio_col_2 = lookdev.setup_studio(bpy.context, g3_root)
    assert studio_col_2 == studio_col_1
    assert len(bpy.data.objects) == obj_count_1, "Second setup_studio call created duplicate objects"
    assert sorted(o.name for o in studio_col_2.objects) == studio_objs_1

    # Verify cyclorama backdrop is non-selectable and rotated to face the camera cleanly
    backdrop = lookdev._find_studio_object("backdrop")
    assert backdrop is not None
    assert backdrop.hide_select is True, "Backdrop must be non-selectable to prevent accidental viewport misclicks"
    backdrop_wall_dir = (backdrop.matrix_world.to_3x3() @ Vector((0.0, 1.0, 0.0))).normalized()
    cam_forward_xy = Vector((-lookdev.STUDIO_VIEW_DIR.x, -lookdev.STUDIO_VIEW_DIR.y, 0.0)).normalized()
    assert backdrop_wall_dir.dot(cam_forward_xy) > 0.999, (
        f"Backdrop wall must align with camera forward XY: wall={backdrop_wall_dir}, cam={cam_forward_xy}"
    )

    # Clicking camera / empty space must still resolve the weapon via persistent active_item_name fallback
    cam_obj = bpy.context.scene.camera
    assert cam_obj is not None
    metadata.select_only_object(bpy.context, cam_obj)
    assert metadata.resolve_active_item_root(bpy.context) == g3_root

    # Detach while camera is active must fall back cleanly to the highlighted UIList socket (mod_sight_rear)
    sight_idx = next(
        i for i, item in enumerate(bpy.context.scene.inspect_export.socket_items)
        if item.display_name == "mod_sight_rear"
    )
    bpy.context.scene.inspect_export.socket_index = sight_idx
    res_cam_detach = bpy.ops.inspect_export.detach_attachment()
    assert "FINISHED" in res_cam_detach, "Detach while camera is active must fall back to highlighted socket"

    # Headless viewport/render operators must disable cleanly via poll() outside GUI 3D View
    assert not bpy.ops.inspect_export.set_viewport_shading.poll()
    assert not bpy.ops.inspect_export.focus_viewport.poll()
    assert not bpy.ops.inspect_export.render_still.poll()
    assert "FINISHED" in bpy.ops.inspect_export.toggle_camera_view()

    # Select Weapon highlights root (active) + visible meshes (never crashing on H-hidden meshes)
    mag_obj = next(o for o in metadata.iter_subtree(g3_root) if metadata.strip_blender_dup_suffix(o.name) == "mod_magazine")
    mag_obj.hide_set(True)
    res_select = bpy.ops.inspect_export.select_item_root()
    assert "FINISHED" in res_select
    assert bpy.context.view_layer.objects.active == g3_root
    assert len(bpy.context.selected_objects) >= 2
    assert mag_obj not in bpy.context.selected_objects, "H-hidden mesh must be skipped cleanly"
    mag_obj.hide_set(False)

    # Whole-weapon selection must never allow snapping a weapon's own mesh into its own socket
    g3_empty_sock = next(s for s in metadata.iter_item_sockets(g3_root) if s.type == "EMPTY" and not metadata.is_socket_occupied_live(s))
    att_cand, _ = sockets._resolve_snap_attachment(bpy.context, g3_empty_sock)
    assert att_cand is None, f"Whole-weapon selection must not yield self-mesh snap candidate: {att_cand}"

    # active_item_selector always stays synced with active weapon when 2 items exist
    g3_dup = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    assert bpy.context.scene.inspect_export.active_item_selector == g3_dup.name
    bpy.context.scene.inspect_export.active_item_selector = g3_root.name
    assert bpy.context.view_layer.objects.active == g3_root
    assert bpy.context.scene.inspect_export.active_item_selector == g3_root.name

    # Panel poll() hides item-only panels on an empty scene and enables them once imported
    assert inspect_export.ui.VIEW3D_PT_inspect_export_inspect.poll(bpy.context) is True
    assert not bpy.ops.inspect_export.reset_explode.poll(), "reset_explode must disable at rest pose"
    assert not bpy.ops.inspect_export.reset_materials.poll(), "reset_materials must disable when unmodified"

    # Verify 4K Cycles and 1080p EEVEE render presets
    summary_4k = lookdev.apply_render_preset(bpy.context, "SHOWCASE_4K")
    assert "4K Cycles" in summary_4k
    assert bpy.context.scene.render.engine == "CYCLES"
    assert bpy.context.scene.render.resolution_x == 3840
    assert bpy.context.scene.render.resolution_y == 2160
    assert bpy.context.scene.cycles.samples == 128
    assert bpy.context.scene.cycles.use_adaptive_sampling is True
    assert bpy.context.scene.cycles.use_denoising is True
    assert abs(bpy.context.scene.cycles.filter_width - 1.0) < 1e-6
    assert bpy.context.scene.view_settings.view_transform == "AgX"

    summary_fast = lookdev.apply_render_preset(bpy.context, "FAST_PREVIEW")
    assert "1080p EEVEE" in summary_fast
    assert bpy.context.scene.render.engine in ("BLENDER_EEVEE", "BLENDER_EEVEE_NEXT")
    assert bpy.context.scene.render.engine == lookdev._resolve_eevee_engine_id(bpy.context.scene)
    assert bpy.context.scene.render.resolution_x == 1920
    assert bpy.context.scene.render.resolution_y == 1080

    # Verify all 8 world AABB corners project cleanly inside camera frustum NDC [-1, 1] x [-1, 1]
    cam = bpy.context.scene.camera
    assert cam is not None and cam.type == "CAMERA"
    bounds = metadata.compute_subtree_world_aabb(g3_root)
    assert bounds is not None
    min_v, max_v = bounds
    cam_inv = metadata.compute_world_matrix(cam).inverted()
    tan_x, tan_y = lookdev._compute_camera_tan_half_fov(bpy.context.scene, cam.data)

    for cx in (min_v.x, max_v.x):
        for cy in (min_v.y, max_v.y):
            for cz in (min_v.z, max_v.z):
                p_cam = cam_inv @ Vector((cx, cy, cz))
                assert p_cam.z < -1e-4, f"AABB corner behind camera: {p_cam}"
                ndc_x = p_cam.x / (-p_cam.z * tan_x)
                ndc_y = p_cam.y / (-p_cam.z * tan_y)
                assert abs(ndc_x) < 0.95 and abs(ndc_y) < 0.95, (
                    f"AABB corner outside camera frame: ndc=({ndc_x:.3f}, {ndc_y:.3f})"
                )


def test_wave_2_4_reversible_material_helpers(g3_glb: Path) -> None:
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    col = g3_root.users_collection[0]

    # Add a synthetic DepthZwrite material with a LINKED Alpha socket (Image Texture.Alpha -> BSDF.Alpha)
    dzw_mat = bpy.data.materials.new("test_dzw_linked_alpha")
    dzw_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Transparent/DepthZwriteDithered", "renderQueue": 3000}
    tree = lookdev._ensure_node_tree(dzw_mat)
    assert tree is not None
    dzw_bsdf = next(n for n in tree.nodes if n.type == "BSDF_PRINCIPLED")
    tex_node = tree.nodes.new(type="ShaderNodeTexImage")
    tree.links.new(tex_node.outputs["Alpha"], dzw_bsdf.inputs["Alpha"])
    dzw_obj = _create_box_mesh_object("dzw_mag_panel", size=0.05, loc=Vector((0.0, 0.0, 0.0)), mat=dzw_mat)
    col.objects.link(dzw_obj)
    dzw_obj.parent = g3_root

    weapon_mat = next(m for m in bpy.data.materials if metadata.strip_blender_dup_suffix(m.name) == "g3_mat")
    glass_mat = next(m for m in bpy.data.materials if metadata.strip_blender_dup_suffix(m.name) == "g3_optic_glass_mat")

    weapon_bsdf = next(n for n in weapon_mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    glass_bsdf = next(n for n in glass_mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")

    # Capture original links & defaults before tweaking
    assert weapon_bsdf.inputs["Roughness"].is_linked, "Expected linked Roughness on g3_mat (from MetallicRoughness PNG)"
    orig_weapon_rough_from = (
        weapon_bsdf.inputs["Roughness"].links[0].from_node.name,
        weapon_bsdf.inputs["Roughness"].links[0].from_socket.identifier,
    )
    orig_glass_trans = float(glass_bsdf.inputs["Transmission Weight"].default_value)
    orig_glass_alpha = float(glass_bsdf.inputs["Alpha"].default_value)
    orig_dzw_alpha_from = (
        dzw_bsdf.inputs["Alpha"].links[0].from_node.name,
        dzw_bsdf.inputs["Alpha"].links[0].from_socket.identifier,
    )

    # Clicking per-slider reset on an UNMODIFIED material must be a strict no-op (never dirties PROP_ORIG_MAT)
    bpy.context.view_layer.objects.active = g3_root
    assert not bpy.ops.inspect_export.reset_materials.poll()
    bpy.ops.inspect_export.reset_material_prop(prop_id="ROUGHNESS")
    bpy.ops.inspect_export.reset_material_prop(prop_id="GLASS_OPACITY")
    assert not bpy.ops.inspect_export.reset_materials.poll(), "Resetting untouched slider must not dirty materials"

    # Apply tweaks via active-item UI properties (twice to verify helper node reuse, not duplication)
    bpy.context.scene.inspect_export.material_target_scope = "ITEM"
    weapon_nm = weapon_bsdf.inputs["Normal"].links[0].from_node
    orig_nm_strength = float(weapon_nm.inputs["Strength"].default_value)

    bpy.context.scene.inspect_export.weapon_roughness_mult = 1.4
    bpy.context.scene.inspect_export.weapon_roughness_mult = 0.75
    bpy.context.scene.inspect_export.detail_sharpness = 1.8
    bpy.context.scene.inspect_export.glass_transmission = 0.5
    bpy.context.scene.inspect_export.glass_opacity = 0.4

    # Weapon Roughness must have spliced exactly 1 tagged clamped MULTIPLY Math node + scaled Normal Map Strength
    weapon_helpers = [n for n in weapon_mat.node_tree.nodes if lookdev.PROP_HELPER_TAG in n]
    assert len(weapon_helpers) == 1
    assert weapon_bsdf.inputs["Roughness"].links[0].from_node == weapon_helpers[0]
    assert weapon_helpers[0].type == "MATH" and weapon_helpers[0].operation == "MULTIPLY"
    assert weapon_helpers[0].use_clamp is True
    assert abs(float(weapon_helpers[0].inputs[1].default_value) - 0.75) < 1e-6
    assert abs(float(weapon_nm.inputs["Strength"].default_value) - orig_nm_strength * 1.8) < 1e-5

    # Unlinked OpticGlass updated default_values; linked DepthZwrite Alpha spliced a tagged Math node
    assert abs(float(glass_bsdf.inputs["Transmission Weight"].default_value) - 0.5) < 1e-6
    assert abs(float(glass_bsdf.inputs["Alpha"].default_value) - 0.4) < 1e-6
    dzw_helpers = [n for n in dzw_mat.node_tree.nodes if lookdev.PROP_HELPER_TAG in n]
    assert len(dzw_helpers) == 1
    assert dzw_bsdf.inputs["Alpha"].links[0].from_node == dzw_helpers[0]
    assert abs(float(dzw_helpers[0].inputs[1].default_value) - 0.4) < 1e-6

    # Verify per-slider reset restores ONLY that property from snapshot and cleans helper node + PROP_ORIG_MAT when empty
    assert bpy.ops.inspect_export.reset_materials.poll() is True
    res_reset_one = bpy.ops.inspect_export.reset_material_prop(prop_id="SHARPNESS")
    assert "FINISHED" in res_reset_one
    assert abs(float(weapon_nm.inputs["Strength"].default_value) - orig_nm_strength) < 1e-6
    assert lookdev.PROP_ORIG_MAT in weapon_mat, "weapon_mat still has modified ROUGHNESS"

    bpy.ops.inspect_export.reset_material_prop(prop_id="ROUGHNESS")
    assert lookdev.PROP_ORIG_MAT not in weapon_mat, "Resetting last tweaked weapon property must remove PROP_ORIG_MAT"
    assert not any(lookdev.PROP_HELPER_TAG in n for n in weapon_mat.node_tree.nodes)
    assert (
        weapon_bsdf.inputs["Roughness"].links[0].from_node.name,
        weapon_bsdf.inputs["Roughness"].links[0].from_socket.identifier,
    ) == orig_weapon_rough_from

    # Re-apply roughness briefly so full reset_item_materials below tests restoring all 3 materials together
    bpy.context.scene.inspect_export.weapon_roughness_mult = 0.8

    # Reset Materials must delete all helper nodes and restore exact original links & defaults
    restored = lookdev.reset_item_materials(g3_root)
    assert restored == 3
    for mat in (weapon_mat, glass_mat, dzw_mat):
        assert lookdev.PROP_ORIG_MAT not in mat
        assert not any(lookdev.PROP_HELPER_TAG in n for n in mat.node_tree.nodes)

    assert weapon_bsdf.inputs["Roughness"].is_linked
    assert (
        weapon_bsdf.inputs["Roughness"].links[0].from_node.name,
        weapon_bsdf.inputs["Roughness"].links[0].from_socket.identifier,
    ) == orig_weapon_rough_from
    assert abs(float(weapon_nm.inputs["Strength"].default_value) - orig_nm_strength) < 1e-6
    assert abs(float(glass_bsdf.inputs["Transmission Weight"].default_value) - orig_glass_trans) < 1e-6
    assert abs(float(glass_bsdf.inputs["Alpha"].default_value) - orig_glass_alpha) < 1e-6
    assert dzw_bsdf.inputs["Alpha"].is_linked
    assert (
        dzw_bsdf.inputs["Alpha"].links[0].from_node.name,
        dzw_bsdf.inputs["Alpha"].links[0].from_socket.identifier,
    ) == orig_dzw_alpha_from


    # Verify PART -> ITEM -> PART slider readout sync (stored on Material, zero stale cache!)
    bpy.context.scene.inspect_export.material_target_scope = "PART"
    metadata.select_only_object(bpy.context, dzw_obj)
    bpy.context.scene.inspect_export.glass_opacity = 0.25
    assert abs(bpy.context.scene.inspect_export.glass_opacity - 0.25) < 1e-6
    dzw_helpers_after = [n for n in dzw_mat.node_tree.nodes if lookdev.PROP_HELPER_TAG in n]
    assert len(dzw_helpers_after) == 1
    assert abs(float(dzw_helpers_after[0].inputs[1].default_value) - 0.25) < 1e-6
    assert abs(float(glass_bsdf.inputs["Alpha"].default_value) - orig_glass_alpha) < 1e-6, (
        "Selected Part scope must not alter unrelated materials on other parts"
    )
    bpy.context.scene.inspect_export.material_target_scope = "ITEM"
    bpy.context.scene.inspect_export.glass_opacity = 0.6
    bpy.context.scene.inspect_export.material_target_scope = "PART"
    assert abs(bpy.context.scene.inspect_export.glass_opacity - 0.6) < 1e-6, (
        "PART slider must reflect live value written during ITEM scope"
    )
    assert lookdev.reset_item_materials(g3_root) == 2
    assert lookdev.PROP_ORIG_MAT not in dzw_mat
    # Verify Selected Part scope isolates SHARED materials onto per-object clones so sibling parts stay untouched!
    rec_mesh = next(o for o in metadata.iter_subtree(g3_root) if metadata.strip_blender_dup_suffix(o.name) == "reciever_g3_upper")
    mag_mesh = next(o for o in metadata.iter_subtree(g3_root) if metadata.strip_blender_dup_suffix(o.name) == "mod_magazine")
    assert rec_mesh.material_slots[0].material == mag_mesh.material_slots[0].material == weapon_mat

    bpy.context.scene.inspect_export.material_target_scope = "PART"
    metadata.select_only_object(bpy.context, rec_mesh)
    bpy.context.scene.inspect_export.weapon_roughness_mult = 0.45
    assert rec_mesh.material_slots[0].material != mag_mesh.material_slots[0].material, (
        "Selected Part tweak on a shared material must isolate onto a per-object clone"
    )
    assert mag_mesh.material_slots[0].material == weapon_mat
    assert lookdev.PROP_ORIG_MAT not in weapon_mat, "Sibling shared material must remain untouched"
    assert abs(bpy.context.scene.inspect_export.weapon_roughness_mult - 0.45) < 1e-6

    # Reset All Materials must restore original shared material link and prune the clone
    assert lookdev.has_modified_materials(g3_root) is True
    lookdev.reset_item_materials(g3_root)
    assert rec_mesh.material_slots[0].material == weapon_mat
    assert rec_mesh.material_slots[0].link == "DATA"
    assert lookdev.PROP_ORIG_PART_MATS not in rec_mesh
    assert not lookdev.has_modified_materials(g3_root)

    # Whole-weapon (ITEM) per-slider reset must also restore unmodified PART-scope clones
    bpy.context.scene.inspect_export.material_target_scope = "PART"
    metadata.select_only_object(bpy.context, rec_mesh)
    bpy.context.scene.inspect_export.weapon_roughness_mult = 0.55
    assert rec_mesh.material_slots[0].material != weapon_mat
    assert lookdev.PROP_ORIG_PART_MATS in rec_mesh
    assert lookdev.has_modified_materials(g3_root) is True

    lookdev.reset_single_material_property(g3_root, "ROUGHNESS", part_only=None)
    assert rec_mesh.material_slots[0].material == weapon_mat
    assert rec_mesh.material_slots[0].link == "DATA"
    assert lookdev.PROP_ORIG_PART_MATS not in rec_mesh
    assert not lookdev.has_modified_materials(g3_root)

    # Detail Sharpness must never dirty or isolate normal-map-less weapon materials (ITEM or PART scope)
    no_nm_mat = bpy.data.materials.new("test_weapon_no_normal_map")
    no_nm_mat["inspectExport"] = {
        "schemaVersion": 1,
        "shaderName": "p0/Reflective/Bumped Specular SMap",
        "renderQueue": 2000,
    }
    lookdev._ensure_node_tree(no_nm_mat)
    no_nm_root = bpy.data.objects.new("test_no_nm_root", None)
    no_nm_root["inspectExport"] = {
        "schemaVersion": 1,
        "coordSystem": "gltf-rh-mirror-x",
        "templateId": "test_tpl",
        "itemId": "test_item_no_nm",
        "slotId": "",
        "slotPath": "root",
        "occupied": True,
        "sourceRenderer": "None",
    }
    col.objects.link(no_nm_root)
    no_nm_part_a = _create_box_mesh_object("no_nm_part_a", size=0.1, loc=Vector((0.0, 0.0, 0.0)), mat=no_nm_mat)
    no_nm_part_b = _create_box_mesh_object("no_nm_part_b", size=0.1, loc=Vector((0.2, 0.0, 0.0)), mat=no_nm_mat)
    for part_obj in (no_nm_part_a, no_nm_part_b):
        col.objects.link(part_obj)
        part_obj.parent = no_nm_root

    assert lookdev.apply_detail_sharpness(no_nm_root, 1.8, part_only=None) == 0
    assert lookdev.apply_detail_sharpness(no_nm_root, 1.8, part_only=no_nm_part_a) == 0
    assert lookdev.PROP_ORIG_MAT not in no_nm_mat
    assert lookdev.PROP_ORIG_PART_MATS not in no_nm_part_a
    assert no_nm_part_a.material_slots[0].material == no_nm_mat
    assert not lookdev.has_modified_materials(no_nm_root)

    bpy.context.scene.inspect_export.material_target_scope = "ITEM"


def test_strip_vertex_color_multipliers() -> None:
    """Verifies glTF COLOR_0 Attribute -> Mix Vertex Color nodes on Base Color are cleanly bypassed."""
    reset_scene()
    col = bpy.context.scene.collection

    mat = bpy.data.materials.new("howa_type20_receiver_mat")
    if mat.node_tree is None and hasattr(mat, "use_nodes"):
        mat.use_nodes = True
    tree = mat.node_tree
    assert tree is not None
    bsdf = next(n for n in tree.nodes if n.type == "BSDF_PRINCIPLED")

    # Reconstruct exact Blender 4.2/5.x glTF importer graph:
    # BASE COLOR (TEX_IMAGE) -> Mix Vertex Color (MIX RGBA MULTIPLY) + ATTRIBUTE -> Color Factor (MIX RGBA MULTIPLY) -> BSDF
    tex_node = tree.nodes.new("ShaderNodeTexImage")
    tex_node.label = "BASE COLOR"
    attr_node = tree.nodes.new("ShaderNodeAttribute")
    attr_node.attribute_name = "COLOR_0"

    mix_vcol = tree.nodes.new("ShaderNodeMix")
    mix_vcol.data_type = "RGBA"
    mix_vcol.blend_type = "MULTIPLY"
    mix_vcol.inputs["Factor"].default_value = 1.0
    vcol_rgba_in = [inp for inp in mix_vcol.inputs if inp.type == "RGBA"]
    vcol_rgba_out = [out for out in mix_vcol.outputs if out.type == "RGBA"][0]

    mix_factor = tree.nodes.new("ShaderNodeMix")
    mix_factor.data_type = "RGBA"
    mix_factor.blend_type = "MULTIPLY"
    mix_factor.inputs["Factor"].default_value = 1.0
    factor_rgba_in = [inp for inp in mix_factor.inputs if inp.type == "RGBA"]
    factor_rgba_out = [out for out in mix_factor.outputs if out.type == "RGBA"][0]
    factor_rgba_in[1].default_value = (1.0, 1.0, 1.0, 1.0)

    tree.links.new(tex_node.outputs["Color"], vcol_rgba_in[0])
    tree.links.new(attr_node.outputs["Color"], vcol_rgba_in[1])
    tree.links.new(vcol_rgba_out, factor_rgba_in[0])
    tree.links.new(factor_rgba_out, bsdf.inputs["Base Color"])

    mesh_obj = _create_box_mesh_object("reciever_type20_howa", size=0.1, loc=Vector((0.0, 0.0, 0.0)), mat=mat)
    col.objects.link(mesh_obj)

    removed = importer.strip_vertex_color_multipliers([mesh_obj])
    assert removed == 1, f"Expected 1 stripped vertex-color multiply chain, got {removed}"
    assert not any(n.type == "ATTRIBUTE" for n in tree.nodes), "Orphaned ATTRIBUTE node must be removed"
    assert bsdf.inputs["Base Color"].is_linked
    assert bsdf.inputs["Base Color"].links[0].from_node == mix_factor
    assert factor_rgba_in[0].is_linked
    assert factor_rgba_in[0].links[0].from_node == tex_node, "BASE COLOR must feed directly into Color Factor"

    # Idempotent second run must be a no-op
    assert importer.strip_vertex_color_multipliers([mesh_obj]) == 0


def test_wave_3_hardening_regressions(g3_glb: Path, ak_glb: Path) -> None:
    """Covers Wave 3 UX/shading/socket/visibility fixes without touching legacy assertions."""
    reset_scene()
    col = bpy.context.scene.collection

    # 1. Windows Known Folder default_export_dir returns a valid InspectExport path cleanly
    export_dir = importer.default_export_dir()
    assert export_dir.endswith("InspectExport")

    # 2. Smart COLOR_0 stripping: preserve non-black COLOR_0, strip uniform near-black COLOR_0
    def _build_vcol_mat_and_mesh(name: str, rgba: tuple[float, float, float, float]) -> tuple[bpy.types.Object, bpy.types.Material]:
        mat = bpy.data.materials.new(f"{name}_mat")
        tree = lookdev._ensure_node_tree(mat)
        assert tree is not None
        bsdf = next(n for n in tree.nodes if n.type == "BSDF_PRINCIPLED")
        tex = tree.nodes.new("ShaderNodeTexImage")
        attr = tree.nodes.new("ShaderNodeAttribute")
        attr.attribute_name = "COLOR_0"
        mix = tree.nodes.new("ShaderNodeMix")
        mix.data_type = "RGBA"
        mix.blend_type = "MULTIPLY"
        rgba_in = [inp for inp in mix.inputs if inp.type == "RGBA"]
        rgba_out = [out for out in mix.outputs if out.type == "RGBA"][0]
        tree.links.new(tex.outputs["Color"], rgba_in[0])
        tree.links.new(attr.outputs["Color"], rgba_in[1])
        tree.links.new(rgba_out, bsdf.inputs["Base Color"])

        obj = _create_box_mesh_object(name, size=0.1, loc=Vector((0.0, 0.0, 0.0)), mat=mat)
        col.objects.link(obj)
        color_attr = obj.data.color_attributes.new(name="COLOR_0", type="FLOAT_COLOR", domain="CORNER")
        for elem in color_attr.data:
            elem.color = rgba
        return obj, mat

    colored_obj, colored_mat = _build_vcol_mat_and_mesh("custom_vcol_mesh", (0.8, 0.25, 0.1, 1.0))
    black_obj, black_mat = _build_vcol_mat_and_mesh("uniform_black_mesh", (0.0, 0.0, 0.0, 1.0))
    stripped = importer.strip_vertex_color_multipliers([colored_obj, black_obj])
    assert stripped == 1, f"Expected only uniform-black COLOR_0 to be stripped, got {stripped}"
    assert any(n.type == "ATTRIBUTE" for n in colored_mat.node_tree.nodes), "Non-black COLOR_0 must be preserved"
    assert not any(n.type == "ATTRIBUTE" for n in black_mat.node_tree.nodes), "Uniform-black COLOR_0 must be stripped"

    # 3. EEVEE raytraced glass on import + 1080p EEVEE preset
    reset_scene()
    g3_root = importer.import_glb_file(bpy.context, str(g3_glb), use_item_collection=True, show_sockets=False)
    g3_col = g3_root.users_collection[0]
    glass_mat = next(m for m in bpy.data.materials if metadata.strip_blender_dup_suffix(m.name) == "g3_optic_glass_mat")
    if hasattr(glass_mat, "use_raytrace_refraction"):
        assert glass_mat.use_raytrace_refraction is True
    lookdev.apply_render_preset(bpy.context, "FAST_PREVIEW")
    if hasattr(bpy.context.scene.eevee, "use_raytracing"):
        assert bpy.context.scene.eevee.use_raytracing is True

    # 4. Detail Sharpness with non-normal-mapped first weapon material must NOT snap back to 1.0
    no_nm_mat = bpy.data.materials.new("aaa_first_no_nm_mat")
    no_nm_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "p0/Reflective/Bumped Specular SMap", "renderQueue": 2000}
    lookdev._ensure_node_tree(no_nm_mat)
    first_part = _create_box_mesh_object("aaa_first_weapon_part", size=0.05, loc=Vector((0.0, 0.0, 0.0)), mat=no_nm_mat)
    g3_col.objects.link(first_part)
    first_part.parent = g3_root
    bpy.context.view_layer.objects.active = g3_root
    bpy.context.scene.inspect_export.material_target_scope = "ITEM"
    bpy.context.scene.inspect_export.detail_sharpness = 1.75
    assert abs(bpy.context.scene.inspect_export.detail_sharpness - 1.75) < 1e-5, (
        f"Detail Sharpness snapped back when first material lacked Normal Map: {bpy.context.scene.inspect_export.detail_sharpness}"
    )
    lookdev.reset_item_materials(g3_root)

    # 5. Linked-alpha Glass Opacity reads 1.0 baseline (not 0.15) & unlinked glass reads live BSDF default
    linked_glass_mat = bpy.data.materials.new("aaa_linked_alpha_glass")
    linked_glass_mat["inspectExport"] = {"schemaVersion": 1, "shaderName": "Transparent/DepthZwriteDithered", "renderQueue": 3000}
    ltree = lookdev._ensure_node_tree(linked_glass_mat)
    assert ltree is not None
    lbsdf = next(n for n in ltree.nodes if n.type == "BSDF_PRINCIPLED")
    ltex = ltree.nodes.new("ShaderNodeTexImage")
    ltree.links.new(ltex.outputs["Alpha"], lbsdf.inputs["Alpha"])
    linked_glass_obj = _create_box_mesh_object("aaa_linked_glass_obj", size=0.04, loc=Vector((0.0, 0.0, 0.0)), mat=linked_glass_mat)
    g3_col.objects.link(linked_glass_obj)
    linked_glass_obj.parent = g3_root
    bpy.context.scene.inspect_export.material_target_scope = "PART"
    metadata.select_only_object(bpy.context, linked_glass_obj)
    assert abs(bpy.context.scene.inspect_export.glass_opacity - 1.0) < 1e-6, (
        f"Linked Alpha glass must report 1.0 multiplier baseline, got {bpy.context.scene.inspect_export.glass_opacity}"
    )

    unlinked_glass_obj = next(
        o for o in metadata.iter_subtree(g3_root)
        if any(s.material == glass_mat for s in o.material_slots)
    )
    metadata.select_only_object(bpy.context, unlinked_glass_obj)
    g_bsdf = next(n for n in glass_mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
    g_bsdf.inputs["Alpha"].default_value = 0.72
    assert abs(bpy.context.scene.inspect_export.glass_opacity - 0.72) < 1e-5
    bpy.context.scene.inspect_export.material_target_scope = "ITEM"

    # 6. Frame Camera re-syncs studio backdrop without resetting custom light energy
    lookdev.setup_studio(bpy.context, g3_root)
    key_light = lookdev._find_studio_object("key_light")
    backdrop = lookdev._find_studio_object("backdrop")
    assert key_light is not None and backdrop is not None
    key_light.data.energy = 777.0
    g3_root.location = Vector((3.0, -2.0, 1.5))
    bpy.context.view_layer.update()
    metadata.select_only_object(bpy.context, g3_root)
    res_frame = bpy.ops.inspect_export.frame_active_item()
    assert "FINISHED" in res_frame
    assert abs(key_light.data.energy - 777.0) < 1e-5, "Frame Camera must not overwrite user-tuned light energy"
    moved_bounds = metadata.compute_subtree_world_aabb(g3_root)
    assert moved_bounds is not None
    moved_center = (moved_bounds[0] + moved_bounds[1]) * 0.5
    assert abs(backdrop.location.x - moved_center.x) < 1e-4 and abs(backdrop.location.y - moved_center.y) < 1e-4
    g3_root.location = Vector((0.0, 0.0, 0.0))
    bpy.context.view_layer.update()

    # 7. Non-destructive Cycles GPU preference handling (preserves existing user compute_device_type & device .use)
    class _FakeDev:
        def __init__(self, dev_type: str, use: bool) -> None:
            self.type = dev_type
            self.use = use

    class _FakeCyclesPrefs:
        def __init__(self) -> None:
            self.compute_device_type = "CUDA"
            self.devices = [_FakeDev("CUDA", True), _FakeDev("CUDA", False), _FakeDev("CPU", False)]
            self.refreshed = False

        def refresh_devices(self) -> None:
            self.refreshed = True

    class _FakeAddon:
        def __init__(self, prefs: object) -> None:
            self.preferences = prefs

    class _FakePrefsRoot:
        def __init__(self, prefs: object) -> None:
            self.addons = {"cycles": _FakeAddon(prefs)}

    class _FakeCtx:
        def __init__(self, prefs: object) -> None:
            self.preferences = _FakePrefsRoot(prefs)

    fake_cp = _FakeCyclesPrefs()
    chosen_backend = lookdev._configure_cycles_gpu_if_available(_FakeCtx(fake_cp))
    assert chosen_backend == "CUDA" and fake_cp.refreshed is True
    assert fake_cp.devices[0].use is True and fake_cp.devices[1].use is False, (
        "Must preserve user's per-device GPU toggle instead of overwriting all devices"
    )

    # 8. MESH-typed mod_* socket with child sub-part: Explode, direct & child Detach, recursive clone transforms
    mag_sock = next(s for s in metadata.iter_item_sockets(g3_root) if metadata.strip_blender_dup_suffix(s.name) == "mod_magazine")
    assert mag_sock.type == "MESH"
    mag_latch = _create_box_mesh_object("mag_floorplate_subpart", size=0.03, loc=Vector((0.02, -0.01, -0.04)))
    g3_col.objects.link(mag_latch)
    mag_latch.parent = mag_sock
    mag_latch.matrix_parent_inverse = Matrix.Translation(Vector((0.005, 0.0, 0.0)))
    bpy.context.view_layer.update()

    # Explode must move mag_sock itself (carrying mag_latch rigidly, preserving relative transform!)
    targets = inspection._collect_explodable_targets(g3_root)
    assert mag_sock in targets and mag_latch not in targets
    rel_before = mag_sock.matrix_world.inverted() @ mag_latch.matrix_world
    inspection.set_item_explode_factor(bpy.context, g3_root, 0.75)
    rel_after = mag_sock.matrix_world.inverted() @ mag_latch.matrix_world
    assert_matrices_close("MESH socket child relative pose during explode", rel_before, rel_after, tol=1e-5)
    inspection.reset_item_explode(g3_root, context=bpy.context)

    # Direct AND child-click detach must both resolve ("mesh_socket") so clicking child cannot rip it off
    att_d, sock_d, rsn_d = sockets.resolve_detach_target(mag_sock)
    assert att_d is None and sock_d == mag_sock and rsn_d == "mesh_socket"
    att_c, sock_c, rsn_c = sockets.resolve_detach_target(mag_latch)
    assert att_c is None and sock_c == mag_sock and rsn_c == "mesh_socket"
    assert sockets.detach_attachment(bpy.context, mag_latch, clone_mesh_socket=False)[0] is None
    assert mag_latch.parent == mag_sock

    # Clone Mesh Socket recursively clones mag_latch with exact world matrix & linked collection
    orig_latch_world = metadata.compute_world_matrix(mag_latch)
    cloned_mag, _ = sockets.detach_attachment(bpy.context, mag_latch, clone_mesh_socket=True)
    assert cloned_mag is not None and len(cloned_mag.children) == 1
    cloned_latch = cloned_mag.children[0]
    assert cloned_latch.users_collection[0] == g3_col
    assert_matrices_close("recursively cloned MESH socket child world", orig_latch_world, cloned_latch.matrix_world, tol=1e-5)

    # 9. Snap Attachment -> Part picker climbs mounted sub-parts AND preserves standalone fallback
    sight_mesh = next(o for o in metadata.iter_subtree(g3_root) if metadata.strip_blender_dup_suffix(o.name) == "sight_rear_g3_drum")
    sight_sub = _create_box_mesh_object("sight_screw_sub", size=0.01, loc=Vector((0.0, 0.0, 0.01)))
    g3_col.objects.link(sight_sub)
    sight_sub.parent = sight_mesh
    bpy.context.view_layer.update()

    empty_sock = next(s for s in metadata.iter_item_sockets(g3_root) if s.type == "EMPTY" and not metadata.is_socket_occupied_live(s))
    bpy.context.scene.inspect_export.snap_source_object = sight_sub
    picked_att, err = sockets._resolve_snap_attachment(bpy.context, empty_sock)
    assert picked_att == sight_mesh and err == "", f"Picker must climb sub-part to attachment root, got {picked_att}"

    bpy.context.scene.inspect_export.snap_source_object = cloned_mag
    picked_standalone, err = sockets._resolve_snap_attachment(bpy.context, empty_sock)
    assert picked_standalone == cloned_mag and err == ""

    # Picker must REJECT child sub-part of a MESH-typed socket (cannot rip child off MESH socket!)
    bpy.context.scene.inspect_export.snap_source_object = mag_latch
    rejected_mesh_child, err_mesh_child = sockets._resolve_snap_attachment(bpy.context, empty_sock)
    assert rejected_mesh_child is None and "MESH-typed" in err_mesh_child
    bpy.context.scene.inspect_export.snap_source_object = None

    # Glass shader classification symmetry with C# Wave 2 (ScopeLens/Lens -> glass, OpticSight/Collimator -> reticle)
    assert inspection.is_glass_shader("CW FX/BackLens") is True
    assert inspection.is_glass_shader("Custom/ScopeLens") is True
    assert inspection.is_glass_shader("Custom/CollimatorLens") is False

    # 10. H-key ViewLayer hide_set recovery + excluded collection safety guard
    sight_mesh.hide_set(True)
    assert inspection.is_object_hidden(sight_mesh, bpy.context.view_layer) is True
    vis, _ = inspection.set_category_visibility(g3_root, "GLASS", action="TOGGLE", view_layer=bpy.context.view_layer)
    assert vis is True and sight_mesh.hide_get() is False, "First toggle click must unhide H-key hidden glass"
    sight_mesh.hide_set(True)
    inspection.show_all_meshes(g3_root, view_layer=bpy.context.view_layer)
    assert sight_mesh.hide_get() is False, "show_all_meshes must unhide H-key hidden meshes"

    g3_layer_col = next(lc for lc in bpy.context.view_layer.layer_collection.children if lc.collection == g3_col)
    g3_layer_col.exclude = True
    bpy.context.view_layer.update()
    try:
        # Must not raise RuntimeError on excluded collection objects
        inspection.show_all_meshes(g3_root, view_layer=bpy.context.view_layer)
        inspection.set_category_visibility(g3_root, "GLASS", action="TOGGLE", view_layer=bpy.context.view_layer)
    finally:
        g3_layer_col.exclude = False
        bpy.context.view_layer.update()

    # 11. Turntable-parented weapon root stays discoverable while socket-nested weapon stays excluded
    ak_root = importer.import_glb_file(bpy.context, str(ak_glb), use_item_collection=True, show_sockets=False)
    turntable = bpy.data.objects.new("Turntable_Empty", None)
    bpy.context.scene.collection.objects.link(turntable)
    g3_root.parent = turntable
    bpy.context.view_layer.update()
    roots = metadata.list_scene_item_roots(bpy.context)
    assert g3_root in roots and ak_root in roots, f"Turntable-parented root must be listed: {roots}"

    # Nesting ak_root inside a mod_* socket excludes it from top-level item roots
    ak_root.parent = empty_sock
    bpy.context.view_layer.update()
    roots_nested = metadata.list_scene_item_roots(bpy.context)
    assert g3_root in roots_nested and ak_root not in roots_nested, (
        f"Socket-nested item must be excluded from top-level roots: {roots_nested}"
    )


def test_ui_performance_and_cache_invalidation() -> None:
    """Reproduces the 0.2.0 sidebar UI hover + object-move FPS drop and guards cache invalidation."""
    reset_scene()
    scene = bpy.context.scene

    # Build a realistic scene: 1 weapon (~151 objects, 15 weapon mats, 3 glass mats) + 1,000 unrelated scene props
    col = bpy.data.collections.new("perf_weapon")
    scene.collection.children.link(col)

    root = bpy.data.objects.new("perf_weapon_m4a1", None)
    root["inspectExport"] = {"schemaVersion": 1, "slotId": "", "slotPath": "root"}
    col.objects.link(root)

    weapon_mats: list[bpy.types.Material] = []
    for i in range(15):
        m = bpy.data.materials.new(f"perf_weapon_mat_{i}")
        m["inspectExport"] = {"schemaVersion": 1, "shaderName": "p0/Reflective/Bumped Specular SMap"}
        tree = lookdev._ensure_node_tree(m)
        assert tree is not None
        bsdf = next(n for n in tree.nodes if n.type == "BSDF_PRINCIPLED")
        nm = tree.nodes.new("ShaderNodeNormalMap")
        tree.links.new(nm.outputs["Normal"], bsdf.inputs["Normal"])
        weapon_mats.append(m)

    glass_mats: list[bpy.types.Material] = []
    for i in range(3):
        m = bpy.data.materials.new(f"perf_glass_mat_{i}")
        m["inspectExport"] = {"schemaVersion": 1, "shaderName": "Custom/OpticGlass"}
        lookdev._ensure_node_tree(m)
        glass_mats.append(m)

    base_mesh = bpy.data.meshes.new("perf_part_mesh")
    base_mesh.from_pydata([(0.0, 0.0, 0.0), (0.1, 0.0, 0.0), (0.0, 0.1, 0.0)], [], [(0, 1, 2)])
    base_mesh.materials.append(weapon_mats[0])

    for i in range(50):
        sock = bpy.data.objects.new(f"mod_slot_{i:02d}", None)
        sock["inspectExport"] = {"schemaVersion": 1, "slotId": f"mod_slot_{i:02d}"}
        col.objects.link(sock)
        sock.parent = root
        for j in range(2):
            md = base_mesh.copy()
            md.materials[0] = glass_mats[i % 3] if (i < 3 and j == 1) else weapon_mats[(i + j) % len(weapon_mats)]
            part = bpy.data.objects.new(f"perf_part_{i:02d}_{j}", md)
            col.objects.link(part)
            part.parent = sock

    bg_col = bpy.data.collections.new("perf_scene_props")
    scene.collection.children.link(bg_col)
    moved_prop = bpy.data.objects.new("perf_moved_prop", None)
    bg_col.objects.link(moved_prop)
    for i in range(999):
        o = bpy.data.objects.new(f"perf_bg_prop_{i:04d}", None)
        bg_col.objects.link(o)

    bpy.context.view_layer.update()
    metadata.remember_active_item(bpy.context, root)
    metadata.select_only_object(bpy.context, moved_prop)
    bpy.context.view_layer.update()

    # 1. Single-pass iter_subtree must be O(N), not O(K * N)
    t0 = time.perf_counter()
    subtree_objs = list(metadata.iter_subtree(root))
    subtree_ms = (time.perf_counter() - t0) * 1000.0
    assert len(subtree_objs) == 151
    assert subtree_ms < 8.0, f"iter_subtree(root) too slow ({subtree_ms:.2f} ms); likely still O(K*N) via .children"

    def _simulate_sidebar_frame() -> None:
        # Panel 1: Item & Import
        r = metadata.resolve_active_item_root(bpy.context)
        assert r == root
        _ = metadata.list_scene_item_roots(bpy.context)
        _ = bpy.ops.inspect_export.select_item_root.poll()
        # Panel 2: Explode & Visibility
        assert inspect_export.ui.VIEW3D_PT_inspect_export_inspect.poll(bpy.context) is True
        _ = scene.inspect_export.explode_factor
        _ = bpy.ops.inspect_export.reset_explode.poll()
        for cat_id in ("BASE_INTERNALS", "ATTACHMENTS", "GLASS", "RETICLES"):
            objs = inspection.get_cached_category_objects(r, cat_id)
            _ = bool(objs) and all(inspection.is_object_hidden(o, bpy.context.view_layer) for o in objs)
        _ = bpy.ops.inspect_export.show_all_meshes.poll()
        # Panel 3: Studio & Materials
        assert inspect_export.ui.VIEW3D_PT_inspect_export_lookdev.poll(bpy.context) is True
        _ = bpy.ops.inspect_export.frame_active_item.poll()
        part = lookdev.resolve_material_scope_target(bpy.context, r)
        summary = lookdev.get_cached_material_summary(r, part_only=part)
        wm = summary.weapon_mats
        gm = summary.glass_mats
        if wm:
            _ = scene.inspect_export.weapon_roughness_mult
            if any(lookdev.has_normal_map_node(m) for m in wm):
                _ = scene.inspect_export.detail_sharpness
        if gm:
            _ = scene.inspect_export.glass_transmission
            _ = scene.inspect_export.glass_opacity
        _ = bpy.ops.inspect_export.reset_materials.poll()
        # Panel 4: Sockets & Kitbash
        assert inspect_export.ui.VIEW3D_PT_inspect_export_sockets.poll(bpy.context) is True
        empties = metadata.get_cached_empty_sockets(r)
        _ = bool(empties) and all(s.hide_viewport for s in empties)

    # Warm up once (simulates panel already open on screen)
    _simulate_sidebar_frame()
    gen_warm = metadata._CACHE_GENERATION

    # 2. Cursor hover over UI (20 redraws) must stay well under 2.0 ms/frame with zero cache churn
    t_hover = time.perf_counter()
    for _ in range(20):
        _simulate_sidebar_frame()
    hover_ms = (time.perf_counter() - t_hover) / 20.0 * 1000.0
    assert metadata._CACHE_GENERATION == gen_warm, "Sidebar hover redraws must not invalidate UI cache"
    assert hover_ms < 2.0, f"Sidebar redraw on hover too slow: {hover_ms:.2f} ms/frame (expected < 2.0 ms)"

    # 3. Moving an unrelated scene object (20 drag frames + view_layer.update) must keep cache warm & fast!
    t_drag = time.perf_counter()
    for i in range(20):
        moved_prop.location.x = float(i) * 0.05
        bpy.context.view_layer.update()
        _simulate_sidebar_frame()
    drag_ms = (time.perf_counter() - t_drag) / 20.0 * 1000.0
    assert metadata._CACHE_GENERATION == gen_warm, "Moving an unrelated scene object must not invalidate UI cache"
    assert drag_ms < 3.0, f"Sidebar redraw while moving scene object too slow: {drag_ms:.2f} ms/frame (expected < 3.0 ms)"

    # 4. Moving the weapon root itself (151 objects transforming) must also keep cache warm!
    t_root_drag = time.perf_counter()
    for i in range(10):
        root.location.z = float(i) * 0.02
        bpy.context.view_layer.update()
        _simulate_sidebar_frame()
    root_drag_ms = (time.perf_counter() - t_root_drag) / 10.0 * 1000.0
    assert metadata._CACHE_GENERATION == gen_warm, "Moving the weapon root must not invalidate UI cache"
    assert root_drag_ms < 4.0, f"Sidebar redraw while moving weapon root too slow: {root_drag_ms:.2f} ms/frame"

    # 5. Structural mutations MUST invalidate caches immediately
    # 5a. Adding a new root item appears in list_scene_item_roots
    root2 = bpy.data.objects.new("perf_weapon_ak", None)
    root2["inspectExport"] = {"schemaVersion": 1, "slotId": "", "slotPath": "root"}
    col.objects.link(root2)
    bpy.context.view_layer.update()
    assert metadata._CACHE_GENERATION > gen_warm, "Adding an object must invalidate UI cache"
    assert root2 in metadata.list_scene_item_roots(bpy.context)

    # 5b. Reparenting root2 inside a mod_* socket removes it from top-level roots
    gen_before_reparent = metadata._CACHE_GENERATION
    first_sock = bpy.data.objects["mod_slot_00"]
    root2.parent = first_sock
    bpy.context.view_layer.update()
    assert metadata._CACHE_GENERATION > gen_before_reparent, "Reparenting must invalidate UI cache"
    assert root2 not in metadata.list_scene_item_roots(bpy.context)

    # 5c. Removing a socket updates cached empty sockets & attachment counts
    removed_sock = bpy.data.objects["mod_slot_49"]
    bpy.data.objects.remove(removed_sock, do_unlink=True)
    bpy.context.view_layer.update()
    assert len(metadata.get_cached_empty_sockets(root)) == 49

    # 5d. Material tweaks & reset update reset_materials.poll() live
    assert bpy.ops.inspect_export.reset_materials.poll() is False
    lookdev.apply_weapon_roughness(root, 0.7)
    assert bpy.ops.inspect_export.reset_materials.poll() is True
    lookdev.reset_item_materials(root)
    assert bpy.ops.inspect_export.reset_materials.poll() is False

    # 5e. Orphan (unlinked) object must not crash is_object_hidden
    orphan = bpy.data.objects.new("perf_orphan_obj", None)
    assert inspection.is_object_hidden(orphan, bpy.context.view_layer) is False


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
                ("wave_2_2_operator_guards_multiscene_and_stale_list", lambda: test_wave_2_2_operator_guards_multiscene_and_stale_list(ak_glb, g3_glb)),
                ("wave_2_3_exploded_view_and_blend_reload", lambda: test_wave_2_3_exploded_view_and_blend_reload(temp_dir, g3_glb)),
                ("wave_2_3_visibility_toggles", lambda: test_wave_2_3_visibility_toggles(g3_glb)),
                ("wave_2_4_studio_idempotency_and_analytical_framing", lambda: test_wave_2_4_studio_idempotency_and_analytical_framing(g3_glb)),
                ("wave_2_4_reversible_material_helpers", lambda: test_wave_2_4_reversible_material_helpers(g3_glb)),
                ("strip_vertex_color_multipliers", lambda: test_strip_vertex_color_multipliers()),
                ("wave_3_hardening_regressions", lambda: test_wave_3_hardening_regressions(g3_glb, ak_glb)),
                ("ui_performance_and_cache_invalidation", lambda: test_ui_performance_and_cache_invalidation()),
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
