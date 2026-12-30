"""Inspect Export — Companion Blender 4.2+/5.x Extension for SPT 5.0 .glb exports."""

from dataclasses import dataclass

import bpy
from bpy.props import BoolProperty, CollectionProperty, IntProperty, PointerProperty, StringProperty

from . import importer, ui

ADDON_ID = __package__ or "inspect_export"


@dataclass(frozen=True)
class ResolvedPreferences:
    export_dir: str
    use_item_collection: bool
    show_sockets_on_import: bool


class InspectExportFileItem(bpy.types.PropertyGroup):
    name: StringProperty(name="Filename", default="")
    filepath: StringProperty(name="Filepath", subtype="FILE_PATH", default="")


class InspectExportSceneState(bpy.types.PropertyGroup):
    export_files: CollectionProperty(type=InspectExportFileItem)
    export_file_index: IntProperty(name="Export Index", default=0, min=0)


class InspectExportPreferences(bpy.types.AddonPreferences):
    bl_idname = ADDON_ID

    export_dir: StringProperty(
        name="Export Directory",
        description="Folder where the SPT InspectExport mod saves .glb files",
        subtype="DIR_PATH",
        default=importer.default_export_dir(),
    )
    use_item_collection: BoolProperty(
        name="Create Per-Item Collection",
        description="Place each imported item into its own Collection in the Outliner",
        default=True,
    )
    show_sockets_on_import: BoolProperty(
        name="Show Sockets on Import",
        description="Keep EMPTY mod_* socket axes visible after import (otherwise hidden by default)",
        default=False,
    )

    def draw(self, _context: bpy.types.Context) -> None:
        layout = self.layout
        layout.prop(self, "export_dir")
        layout.prop(self, "use_item_collection")
        layout.prop(self, "show_sockets_on_import")


def get_preferences(context: bpy.types.Context | None = None) -> ResolvedPreferences:
    """Returns installed AddonPreferences, or safe defaults when running uninstalled/headless."""
    ctx = context if context is not None else bpy.context
    prefs_root = getattr(ctx, "preferences", None)
    if prefs_root is not None:
        addon_entry = prefs_root.addons.get(ADDON_ID)
        if addon_entry is not None and addon_entry.preferences is not None:
            prefs = addon_entry.preferences
            return ResolvedPreferences(
                export_dir=str(getattr(prefs, "export_dir", importer.default_export_dir())),
                use_item_collection=bool(getattr(prefs, "use_item_collection", True)),
                show_sockets_on_import=bool(getattr(prefs, "show_sockets_on_import", False)),
            )

    return ResolvedPreferences(
        export_dir=importer.default_export_dir(),
        use_item_collection=True,
        show_sockets_on_import=False,
    )


_CORE_CLASSES = (
    InspectExportFileItem,
    InspectExportSceneState,
    InspectExportPreferences,
)


def _all_classes() -> tuple[type, ...]:
    return _CORE_CLASSES + importer.CLASSES + ui.CLASSES


def register() -> None:
    for cls in _all_classes():
        bpy.utils.register_class(cls)
    bpy.types.Scene.inspect_export = PointerProperty(type=InspectExportSceneState)


def unregister() -> None:
    if hasattr(bpy.types.Scene, "inspect_export"):
        del bpy.types.Scene.inspect_export
    for cls in reversed(_all_classes()):
        bpy.utils.unregister_class(cls)
