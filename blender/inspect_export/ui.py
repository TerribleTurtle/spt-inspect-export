"""3D View sidebar UI for Inspect Export."""

import bpy

from . import inspection, metadata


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


class VIEW3D_PT_inspect_export_import(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_import"
    bl_label = "Import"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    def draw(self, context: bpy.types.Context) -> None:
        from . import get_preferences

        layout = self.layout
        state = context.scene.inspect_export
        prefs = get_preferences(context)

        active_root = metadata.resolve_active_item_root(context)
        box = layout.box()
        if active_root is not None:
            extras = metadata.get_inspect_export_extras(active_root)
            tpl_id = metadata.get_extra_str(extras, "templateId")
            box.label(text=f"Item: {metadata.strip_blender_dup_suffix(active_root.name)}", icon="OUTLINER_OB_EMPTY")
            if tpl_id:
                box.label(text=f"Template: {tpl_id}")
        else:
            box.label(text="No InspectExport item selected", icon="INFO")

        row = layout.row(align=True)
        row.operator("inspect_export.import_latest", icon="IMPORT")
        row.operator("inspect_export.refresh_exports", text="", icon="FILE_REFRESH")

        layout.label(text=prefs.export_dir, icon="FILE_FOLDER")
        layout.template_list(
            "INSPECTEXPORT_UL_export_files",
            "",
            state,
            "export_files",
            state,
            "export_file_index",
            rows=4,
        )

        row2 = layout.row(align=True)
        row2.operator("inspect_export.import_selected", icon="CHECKMARK")
        row2.operator("inspect_export.import_file", text="Browse...", icon="FILEBROWSER")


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
        display_name = str(getattr(item, "display_name", ""))
        slot_path = str(getattr(item, "slot_path", ""))
        sock_type = str(getattr(item, "socket_type", "EMPTY"))
        suffix = " [MESH]" if sock_type == "MESH" else ""

        if self.layout_type in {"DEFAULT", "COMPACT"}:
            split = layout.split(factor=0.45)
            split.label(text=f"{display_name}{suffix}", icon=icon_name)
            split.label(text=slot_path)
        elif self.layout_type == "GRID":
            layout.alignment = "CENTER"
            layout.label(text="", icon=icon_name)


class VIEW3D_PT_inspect_export_sockets(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_sockets"
    bl_label = "Sockets & Kitbash"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)

        if active_root is None:
            layout.label(text="Select an InspectExport item", icon="INFO")
            return

        row = layout.row(align=True)
        row.operator("inspect_export.refresh_sockets", icon="FILE_REFRESH")
        row.operator("inspect_export.toggle_sockets", text="Show/Hide Sockets", icon="EMPTY_AXIS")

        if state.socket_root_name != active_root.name:
            layout.label(text="Click Refresh to sync sockets for active item", icon="ERROR")

        layout.template_list(
            "INSPECTEXPORT_UL_sockets",
            "",
            state,
            "socket_items",
            state,
            "socket_index",
            rows=5,
        )

        row2 = layout.row(align=True)
        row2.operator("inspect_export.select_socket", icon="RESTRICT_SELECT_OFF")
        detach_op = row2.operator("inspect_export.detach_attachment", icon="UNLINKED")
        detach_op.clone_mesh_socket = state.clone_mesh_socket
        layout.prop(state, "clone_mesh_socket")

        box = layout.box()
        box.label(text="Kitbash Snap", icon="SNAP_ON")
        box.prop(state, "snap_source_object", text="Attachment")
        box.prop(state, "swap_existing_occupant")
        box.operator("inspect_export.snap_attachment", icon="SNAP_ON")


class VIEW3D_PT_inspect_export_inspect(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_inspect"
    bl_label = "Explode & Visibility"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)

        if active_root is None:
            layout.label(text="Select an InspectExport item", icon="INFO")
            return

        box = layout.box()
        box.label(text="Exploded View", icon="MOD_EXPLODE")
        row = box.row(align=True)
        row.prop(state, "explode_factor", slider=True)
        row.operator("inspect_export.reset_explode", text="", icon="LOOP_BACK")

        vis_box = layout.box()
        vis_box.label(text="Part Visibility", icon="HIDE_OFF")
        categories = (
            ("BASE_INTERNALS", "Base Internals"),
            ("GLASS", "Glass / Lenses"),
            ("RETICLES", "Reticles"),
            ("EMPTY_SOCKETS", "Empty Sockets"),
        )
        for cat_id, label in categories:
            objs = inspection.get_category_objects(active_root, cat_id)
            hidden = bool(objs) and all(obj.hide_viewport for obj in objs)
            icon = "HIDE_ON" if hidden else "HIDE_OFF"
            op = vis_box.operator(
                "inspect_export.toggle_visibility",
                text=f"{label} ({len(objs)})",
                icon=icon,
                depress=hidden,
            )
            op.category = cat_id
            op.action = "TOGGLE"

        vis_box.operator("inspect_export.show_all_meshes", icon="RESTRICT_VIEW_OFF")


class VIEW3D_PT_inspect_export_lookdev(bpy.types.Panel):
    bl_idname = "VIEW3D_PT_inspect_export_lookdev"
    bl_label = "Studio & Materials"
    bl_space_type = "VIEW_3D"
    bl_region_type = "UI"
    bl_category = "Inspect Export"

    def draw(self, context: bpy.types.Context) -> None:
        layout = self.layout
        state = context.scene.inspect_export
        active_root = metadata.resolve_active_item_root(context)

        studio_box = layout.box()
        studio_box.label(text="Studio Rig", icon="LIGHT_AREA")
        row = studio_box.row(align=True)
        row.operator("inspect_export.setup_studio", icon="WORLD")
        row.operator("inspect_export.frame_active_item", text="Frame Item", icon="CAMERA_DATA")
        preset_row = studio_box.row(align=True)
        op_4k = preset_row.operator("inspect_export.apply_render_preset", text="4K Cycles", icon="RENDER_STILL")
        op_4k.preset = "SHOWCASE_4K"
        op_fast = preset_row.operator("inspect_export.apply_render_preset", text="1080p EEVEE", icon="SHADING_RENDERED")
        op_fast.preset = "FAST_PREVIEW"

        mat_box = layout.box()
        mat_box.label(text="Reversible Material Tweaks", icon="MATERIAL")
        if active_root is None:
            mat_box.label(text="Select an InspectExport item", icon="INFO")
            return

        mat_box.prop(state, "weapon_roughness_mult", slider=True)
        mat_box.prop(state, "glass_transmission", slider=True)
        mat_box.prop(state, "glass_opacity", slider=True)
        mat_box.operator("inspect_export.reset_materials", icon="LOOP_BACK")


CLASSES = (
    INSPECTEXPORT_UL_export_files,
    INSPECTEXPORT_UL_sockets,
    VIEW3D_PT_inspect_export_import,
    VIEW3D_PT_inspect_export_sockets,
    VIEW3D_PT_inspect_export_inspect,
    VIEW3D_PT_inspect_export_lookdev,
)
