"""3D View sidebar UI for Inspect Export — aligned with Blender 4.2/5.x Human Interface Guidelines."""

import bpy

from . import inspection, lookdev, metadata


class INSPECTEXPORT_UL_export_files(bpy.types.UIList):
    bl_idname = "INSPECTEXPORT_UL_export_files"

    def draw_item(
        self,
        _context: bpy.types.Context,
        layout: bpy.types.UILayout,
        _data: object,
        item: object,
        _icon: int,
        _active_data: object,
        _active_propname: str,
        _index: int = 0,
    ) -> None:
        if self.layout_type in {"DEFAULT", "COMPACT"}:
            layout.label(text=getattr(item, "name", ""), icon="FILE_3D")
        elif self.layout_type == "GRID":
            layout.alignment = "CENTER"
            layout.label(text="", icon="FILE_3D")


class INSPECTEXPORT_UL_sockets(bpy.types.UIList):
    bl_idname = "INSPECTEXPORT_UL_sockets"

    def draw_item(
        self,
        _context: bpy.types.Context,
        layout: bpy.types.UILayout,
        _data: object,
        item: object,
        _icon: int,
        _active_data: object,
        _active_propname: str,
        _index: int = 0,
    ) -> None:
        occupied = bool(getattr(item, "occupied", False))
        icon_name = "RADIOBUT_ON" if occupied else "RADIOBUT_OFF"
        short_label = str(getattr(item, "short_label", "")) or str(getattr(item, "display_name", ""))
        sock_type = str(getattr(item, "socket_type", "EMPTY"))
        suffix = " [Mesh]" if sock_type == "MESH" else ""

        if self.layout_type in {"DEFAULT", "COMPACT"}:
            layout.label(text=f"{short_label}{suffix}", icon=icon_name)
        elif self.layout_type == "GRID":
            layout.alignment = "CENTER"
            layout.label(text="", icon=icon_name)


class VIEW3D_PT_inspect_export_import(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_import"
    bl_label = "Item & Import"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    def draw_header(self, _context: bpy.types.Context) -> None:
        self.layout.operator("inspect_export.open_preferences", text="", icon="PREFERENCES", emboss=False)

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        scene_roots = metadata.list_scene_item_roots(context)

        item_box = layout.box()
        if active_root is not None:
            if len(scene_roots) > 1:
                item_box.prop(state, "active_item_selector", text="")
            else:
                clean_name = metadata.strip_blender_dup_suffix(active_root.name)
                item_box.label(text=clean_name, icon="OBJECT_DATA")

            actions = item_box.row(align=True)
            actions.operator("inspect_export.select_item_root", text="Select Weapon", icon="RESTRICT_SELECT_OFF")
            actions.operator("inspect_export.focus_viewport", text="Center View", icon="VIEW_ZOOM")

            # Slim always-accessible View quick bar
            space = getattr(context, "space_data", None)
            cur_shading = space.shading.type if (space is not None and space.type == "VIEW_3D") else ""
            view_row = item_box.row(align=True)
            for mode_id, label in (("SOLID", "Solid"), ("MATERIAL", "Mat"), ("RENDERED", "Render")):
                op = view_row.operator(
                    "inspect_export.set_viewport_shading",
                    text=label,
                    depress=(cur_shading == mode_id),
                )
                op.mode = mode_id
            view_row.operator("inspect_export.toggle_camera_view", text="", icon="VIEW_CAMERA")
        else:
            item_box.label(text="Import a weapon or item to start", icon="INFO")

        row = layout.row(align=True)
        row.operator("inspect_export.import_latest", icon="IMPORT")
        row.operator("inspect_export.import_file", text="Browse...", icon="FILEBROWSER")


class VIEW3D_PT_inspect_export_export_folder(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_export_folder"
    bl_label = "Export Folder"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"
    bl_parent_id = "VIEW3D_PT_inspect_export_import"
    bl_options = {"DEFAULT_CLOSED"}

    def draw_header(self, context: bpy.types.Context) -> None:
        count = len(context.scene.inspect_export.export_files)
        if count > 0:
            self.layout.label(text=f"({count})")

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export

        layout.template_list(
            "INSPECTEXPORT_UL_export_files",
            "",
            state,
            "export_files",
            state,
            "export_file_index",
            rows=3,
        )
        row = layout.row(align=True)
        row.operator("inspect_export.import_selected", icon="CHECKMARK")
        row.operator("inspect_export.refresh_exports", text="", icon="FILE_REFRESH")


class VIEW3D_PT_inspect_export_inspect(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_inspect"
    bl_label = "Explode & Visibility"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        return metadata.resolve_active_item_root(context) is not None

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        if active_root is None:
            return

        row = layout.row(align=True)
        row.prop(state, "explode_factor", slider=True)
        row.operator("inspect_export.reset_explode", text="", icon="LOOP_BACK")

        grid = layout.grid_flow(row_major=True, columns=2, even_columns=True, align=True)
        categories = (
            ("BASE_INTERNALS", "Internals"),
            ("GLASS", "Glass"),
            ("RETICLES", "Reticles"),
            ("EMPTY_SOCKETS", "Empty Slots"),
        )
        for cat_id, label in categories:
            objs = inspection.get_cached_category_objects(active_root, cat_id)
            hidden = bool(objs) and all(obj.hide_viewport for obj in objs)
            icon = "HIDE_ON" if hidden else "HIDE_OFF"
            op = grid.operator(
                "inspect_export.toggle_visibility",
                text=f"{label} ({len(objs)})",
                icon=icon,
                depress=hidden,
            )
            op.category = cat_id
            op.action = "TOGGLE"

        layout.operator("inspect_export.show_all_meshes", text="Show All Parts", icon="RESTRICT_VIEW_OFF")


class VIEW3D_PT_inspect_export_lookdev(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_lookdev"
    bl_label = "Studio & Materials"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        return metadata.resolve_active_item_root(context) is not None

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        if active_root is None:
            return

        studio_box = layout.box()
        studio_box.label(text="Studio & Render", icon="LIGHT_AREA")

        row = studio_box.row(align=True)
        row.operator("inspect_export.setup_studio", icon="WORLD")
        row.operator("inspect_export.frame_active_item", text="Frame Camera", icon="CAMERA_DATA")

        preset_row = studio_box.row(align=True)
        op_4k = preset_row.operator("inspect_export.apply_render_preset", text="4K Cycles", icon="RENDER_STILL")
        op_4k.preset = "SHOWCASE_4K"
        op_fast = preset_row.operator("inspect_export.apply_render_preset", text="1080p EEVEE", icon="SHADING_RENDERED")
        op_fast.preset = "FAST_PREVIEW"

        studio_box.operator("inspect_export.render_still", text="Render Image (F12)", icon="OUTPUT")

        mat_box = layout.box()
        mat_box.label(text="Surface & Materials", icon="MATERIAL")

        scope_row = mat_box.row(align=True)
        scope_row.prop(state, "material_target_scope", expand=True)

        part_target = lookdev.resolve_material_scope_target(context, active_root)
        target_mats = lookdev.collect_item_materials(active_root, part_only=part_target)
        weapon_mats = [m for m in target_mats if lookdev.is_weapon_material(m)]
        glass_mats = [m for m in target_mats if lookdev.is_glass_material(m)]

        if state.material_target_scope == "PART":
            if part_target is not None:
                shared_count = lookdev.count_parts_sharing_materials(active_root, part_target)
                suffix = f" ({shared_count} parts share mat)" if shared_count > 1 else ""
                mat_box.label(
                    text=f"{metadata.strip_blender_dup_suffix(part_target.name)}{suffix}",
                    icon="MESH_DATA",
                )
            else:
                mat_box.label(text="Click a mesh part (currently editing whole weapon)", icon="INFO")

        sliders = mat_box.column(align=True)
        sliders.use_property_split = True
        sliders.use_property_decorate = False

        if weapon_mats:
            r_row = sliders.row(align=True)
            r_row.prop(state, "weapon_roughness_mult", text="Roughness", slider=True)
            r_row.operator("inspect_export.reset_material_prop", text="", icon="LOOP_BACK").prop_id = "ROUGHNESS"

            s_row = sliders.row(align=True)
            s_row.prop(state, "detail_sharpness", text="Sharpness", slider=True)
            s_row.operator("inspect_export.reset_material_prop", text="", icon="LOOP_BACK").prop_id = "SHARPNESS"

        if glass_mats:
            mat_box.separator()
            mat_box.label(text=f"Glass ({len(glass_mats)})", icon="MOD_OPACITY")
            g_sliders = mat_box.column(align=True)
            g_sliders.use_property_split = True
            g_sliders.use_property_decorate = False

            t_row = g_sliders.row(align=True)
            t_row.prop(state, "glass_transmission", text="Clarity", slider=True)
            t_row.operator("inspect_export.reset_material_prop", text="", icon="LOOP_BACK").prop_id = "GLASS_TRANS"

            o_row = g_sliders.row(align=True)
            o_row.prop(state, "glass_opacity", text="Opacity", slider=True)
            o_row.operator("inspect_export.reset_material_prop", text="", icon="LOOP_BACK").prop_id = "GLASS_OPACITY"

        if not weapon_mats and not glass_mats:
            mat_box.label(text="No adjustable weapon or glass materials on selection", icon="INFO")

        mat_box.operator("inspect_export.reset_materials", text="Reset All Materials", icon="LOOP_BACK")


class VIEW3D_PT_inspect_export_sockets(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_sockets"
    bl_label = "Sockets & Kitbash"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"
    bl_options = {"DEFAULT_CLOSED"}

    @classmethod
    def poll(cls, context: bpy.types.Context) -> bool:
        return metadata.resolve_active_item_root(context) is not None

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)
        if active_root is None:
            return

        empties = [s for s in metadata.iter_item_sockets(active_root) if s.type == "EMPTY"]
        sockets_hidden = bool(empties) and all(s.hide_viewport for s in empties)
        sock_btn_text = "Show Sockets" if sockets_hidden else "Hide Sockets"

        row = layout.row(align=True)
        row.operator("inspect_export.refresh_sockets", text="Refresh", icon="FILE_REFRESH")
        row.operator("inspect_export.toggle_sockets", text=sock_btn_text, icon="EMPTY_AXIS")

        if state.socket_root_name != active_root.name:
            layout.label(text="Click Refresh to sync sockets", icon="ERROR")

        layout.template_list(
            "INSPECTEXPORT_UL_sockets",
            "",
            state,
            "socket_items",
            state,
            "socket_index",
            rows=5,
        )

        is_mesh_socket_active = False
        if 0 <= state.socket_index < len(state.socket_items):
            active_item = state.socket_items[state.socket_index]
            layout.label(text=active_item.slot_path, icon="OUTLINER_OB_EMPTY")
            is_mesh_socket_active = active_item.socket_type == "MESH"

        row2 = layout.row(align=True)
        row2.operator("inspect_export.select_socket", text="Select", icon="RESTRICT_SELECT_OFF")
        detach_op = row2.operator("inspect_export.detach_attachment", text="Detach", icon="UNLINKED")
        detach_op.clone_mesh_socket = state.clone_mesh_socket

        active_obj = context.active_object
        if is_mesh_socket_active or (active_obj is not None and active_obj.type == "MESH" and metadata.is_mod_socket(active_obj)):
            layout.prop(state, "clone_mesh_socket", text="Clone Mesh Socket")

        snap_box = layout.box()
        snap_box.label(text="Snap Attachment", icon="SNAP_ON")
        snap_box.prop(state, "snap_source_object", text="Part")
        snap_box.prop(state, "swap_existing_occupant")
        snap_box.operator("inspect_export.snap_attachment", icon="SNAP_ON")


CLASSES = (
    INSPECTEXPORT_UL_export_files,
    INSPECTEXPORT_UL_sockets,
    VIEW3D_PT_inspect_export_import,
    VIEW3D_PT_inspect_export_export_folder,
    VIEW3D_PT_inspect_export_inspect,
    VIEW3D_PT_inspect_export_lookdev,
    VIEW3D_PT_inspect_export_sockets,
)
