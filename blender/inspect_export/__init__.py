"""Inspect Export — Companion Blender 4.2+/5.x Extension for SPT 5.0 .glb exports."""

from dataclasses import dataclass

import bpy
from bpy.props import BoolProperty, CollectionProperty, FloatProperty, IntProperty, PointerProperty, StringProperty

from . import importer, inspection, lookdev, metadata, sockets, ui

ADDON_ID = __package__ or "inspect_export"


@dataclass(frozen=True)
class ResolvedPreferences:
    export_dir: str
    use_item_collection: bool
    show_sockets_on_import: bool


class InspectExportFileItem(bpy.types.PropertyGroup):
    name: StringProperty(name="Filename", default="")
    filepath: StringProperty(name="Filepath", subtype="FILE_PATH", default="")


class InspectExportSocketItem(bpy.types.PropertyGroup):
    object_name: StringProperty(name="Object Name", default="")
    display_name: StringProperty(name="Socket Name", default="")
    slot_path: StringProperty(name="Slot Path", default="")
    occupied: BoolProperty(name="Occupied", default=False)
    socket_type: StringProperty(name="Type", default="EMPTY")


def _get_active_explode_factor(_self: bpy.types.PropertyGroup) -> float:
    root = metadata.resolve_active_item_root(bpy.context)
    return inspection.get_item_explode_factor(root)


def _set_active_explode_factor(_self: bpy.types.PropertyGroup, value: float) -> None:
    root = metadata.resolve_active_item_root(bpy.context)
    if root is not None:
        inspection.set_item_explode_factor(bpy.context, root, value)


def _get_weapon_roughness(_self: bpy.types.PropertyGroup) -> float:
    root = metadata.resolve_active_item_root(bpy.context)
    return lookdev.get_item_material_slider(
        root,
        lookdev.PROP_ITEM_ROUGHNESS_MULT,
        lookdev.DEFAULT_ROUGHNESS_MULT,
    )


def _set_weapon_roughness(_self: bpy.types.PropertyGroup, value: float) -> None:
    root = metadata.resolve_active_item_root(bpy.context)
    if root is not None:
        lookdev.apply_weapon_roughness(root, value)


def _get_glass_transmission(_self: bpy.types.PropertyGroup) -> float:
    root = metadata.resolve_active_item_root(bpy.context)
    return lookdev.get_item_material_slider(
        root,
        lookdev.PROP_ITEM_GLASS_TRANS,
        lookdev.DEFAULT_GLASS_TRANS,
    )


def _set_glass_transmission(_self: bpy.types.PropertyGroup, value: float) -> None:
    root = metadata.resolve_active_item_root(bpy.context)
    if root is not None:
        lookdev.apply_glass_transmission(root, value)


def _get_glass_opacity(_self: bpy.types.PropertyGroup) -> float:
    root = metadata.resolve_active_item_root(bpy.context)
    return lookdev.get_item_material_slider(
        root,
        lookdev.PROP_ITEM_GLASS_OPACITY,
        lookdev.DEFAULT_GLASS_OPACITY,
    )


def _set_glass_opacity(_self: bpy.types.PropertyGroup, value: float) -> None:
    root = metadata.resolve_active_item_root(bpy.context)
    if root is not None:
        lookdev.apply_glass_opacity(root, value)


class InspectExportSceneState(bpy.types.PropertyGroup):
    export_files: CollectionProperty(type=InspectExportFileItem)
    export_file_index: IntProperty(name="Export Index", default=0, min=0)
    socket_items: CollectionProperty(type=InspectExportSocketItem)
    socket_index: IntProperty(name="Socket Index", default=0, min=0)
    socket_root_name: StringProperty(name="Socket Root", default="")
    snap_source_object: PointerProperty(
        name="Snap Source",
        description="Attachment object to snap onto the highlighted mod_* socket",
        type=bpy.types.Object,
    )
    swap_existing_occupant: BoolProperty(
        name="Swap Existing",
        description="Swap or detach an existing attachment occupying the target socket",
        default=False,
    )
    clone_mesh_socket: BoolProperty(
        name="Clone Mesh Socket on Detach",
        description="Duplicate combined MESH mod_* sockets as detached copies instead of rejecting detach",
        default=False,
    )
    explode_factor: FloatProperty(
        name="Explode",
        description="Non-destructively offset attachments and base internals outward from rest pose",
        min=0.0,
        max=1.0,
        default=0.0,
        subtype="FACTOR",
        get=_get_active_explode_factor,
        set=_set_active_explode_factor,
    )
    weapon_roughness_mult: FloatProperty(
        name="Weapon Roughness",
        description="Reversibly scale weapon material roughness (splices clamped Math node when texture-linked)",
        min=0.25,
        max=2.0,
        default=lookdev.DEFAULT_ROUGHNESS_MULT,
        get=_get_weapon_roughness,
        set=_set_weapon_roughness,
    )
    glass_transmission: FloatProperty(
        name="Glass Transmission",
        description="Reversibly adjust glass/optic Transmission Weight",
        min=0.0,
        max=1.0,
        default=lookdev.DEFAULT_GLASS_TRANS,
        subtype="FACTOR",
        get=_get_glass_transmission,
        set=_set_glass_transmission,
    )
    glass_opacity: FloatProperty(
        name="Glass Opacity",
        description="Reversibly adjust glass/optic Alpha (splices clamped Math node when texture-linked)",
        min=0.0,
        max=1.0,
        default=lookdev.DEFAULT_GLASS_OPACITY,
        subtype="FACTOR",
        get=_get_glass_opacity,
        set=_set_glass_opacity,
    )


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
    InspectExportSocketItem,
    InspectExportSceneState,
    InspectExportPreferences,
)


def _all_classes() -> tuple[type, ...]:
    return _CORE_CLASSES + importer.CLASSES + sockets.CLASSES + inspection.CLASSES + lookdev.CLASSES + ui.CLASSES


def register() -> None:
    for cls in _all_classes():
        bpy.utils.register_class(cls)
    bpy.types.Scene.inspect_export = PointerProperty(type=InspectExportSceneState)


def unregister() -> None:
    if hasattr(bpy.types.Scene, "inspect_export"):
        del bpy.types.Scene.inspect_export
    for cls in reversed(_all_classes()):
        bpy.utils.unregister_class(cls)
