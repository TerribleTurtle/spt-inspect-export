"""3D View sidebar UI for Inspect Export."""

import bpy

from . import metadata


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


CLASSES = (
    INSPECTEXPORT_UL_export_files,
    VIEW3D_PT_inspect_export_import,
)
