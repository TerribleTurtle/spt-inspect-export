using EFT.InventoryLogic;
using InspectExport.Core;
using UnityEngine;
using UnityEngine.Rendering;
using SysQuaternion = System.Numerics.Quaternion;
using SysVector3 = System.Numerics.Vector3;

namespace InspectExport.Plugin.Extraction;

internal sealed record CollectedSceneResult(
    ExportSceneDescriptor Scene,
    int ExportedMeshCount,
    int OccupiedSocketCount,
    int EmptySocketCount,
    int SkippedRendererCount);

/// <summary>
/// Walks WeaponPreview._originalObject to build an ExportSceneDescriptor with LOD0 filtering,
/// ShadowsOnly/VFX skipping, full occupied + empty mod_* socket hierarchies, and EFT item/slot extras.
/// </summary>
internal sealed class HierarchyCollector(
    MeshExtractor meshExtractor,
    TextureExtractor textureExtractor,
    bool includeEmptySockets)
{
    private readonly MeshExtractor _meshExtractor = meshExtractor;
    private readonly TextureExtractor _textureExtractor = textureExtractor;
    private readonly bool _includeEmptySockets = includeEmptySockets;

    private int _meshCount;
    private int _occupiedSockets;
    private int _emptySockets;
    private int _skippedRenderers;

    public CollectedSceneResult Collect(GameObject rootObject, Item? rootItem, string sceneName)
    {
        HashSet<IntPtr> lodExcludedRenderers = CollectLod1PlusRenderers(rootObject);
        Dictionary<string, Slot> rootSlotMap = BuildDirectSlotMap(rootItem);

        string rootTpl = rootItem?.TemplateId.ToString() ?? string.Empty;
        string rootItemId = rootItem?.Id ?? string.Empty;
        List<string> rootChildSlots = rootSlotMap.Keys.ToList();

        var rootExtras = new InspectExportNodeExtras(
            TemplateId: rootTpl,
            ItemId: rootItemId,
            SlotId: "root",
            SlotPath: "root",
            Occupied: true,
            SourceRenderer: "None",
            ChildSlots: rootChildSlots.Count > 0 ? rootChildSlots : null);

        ExportNodeDescriptor rootNode = WalkNode(
            rootObject.transform,
            currentItem: rootItem,
            currentSlotMap: rootSlotMap,
            currentSlotPath: "root",
            lodExcludedRenderers: lodExcludedRenderers,
            isRoot: true,
            rootExtras: rootExtras)!;

        InspectExportNodeExtras resolvedRootExtras = rootNode.Extras ?? rootExtras;

        var scene = new ExportSceneDescriptor(
            SceneName: sceneName,
            RootNode: rootNode,
            Materials: _textureExtractor.Materials,
            RootExtras: resolvedRootExtras);

        return new CollectedSceneResult(
            Scene: scene,
            ExportedMeshCount: _meshCount,
            OccupiedSocketCount: _occupiedSockets,
            EmptySocketCount: _emptySockets,
            SkippedRendererCount: _skippedRenderers);
    }

    private ExportNodeDescriptor? WalkNode(
        Transform transform,
        Item? currentItem,
        Dictionary<string, Slot> currentSlotMap,
        string currentSlotPath,
        HashSet<IntPtr> lodExcludedRenderers,
        bool isRoot,
        InspectExportNodeExtras? rootExtras)
    {
        GameObject go = transform.gameObject;
        bool isSocket = !isRoot && IsModSocket(transform.name);

        if (!isRoot && !go.activeSelf && !isSocket)
        {
            return null;
        }

        // Resolve EFT Slot / attached child Item when entering a mod_* socket
        Slot? matchedSlot = null;
        Item? childItem = currentItem;
        Dictionary<string, Slot> childSlotMap = currentSlotMap;
        string nodeSlotPath = currentSlotPath;

        if (isSocket)
        {
            nodeSlotPath = $"{currentSlotPath}/{transform.name}";
            if (currentSlotMap.TryGetValue(transform.name, out matchedSlot) && matchedSlot.ContainedItem is not null)
            {
                childItem = matchedSlot.ContainedItem;
                childSlotMap = BuildDirectSlotMap(childItem);
            }
            else if (matchedSlot is not null)
            {
                childItem = null;
                childSlotMap = [];
            }
        }

        // Extract geometry on this GameObject (if active and visible LOD0)
        ExportMeshDescriptor? meshDescriptor = null;
        string sourceRenderer = "None";

        if (go.activeInHierarchy)
        {
            (meshDescriptor, sourceRenderer) = TryExtractRendererMesh(go, lodExcludedRenderers);
        }

        // Recurse into children
        var children = new List<ExportNodeDescriptor>();
        for (int i = 0; i < transform.childCount; i++)
        {
            Transform childTf = transform.GetChild(i);
            ExportNodeDescriptor? childNode = WalkNode(
                childTf,
                currentItem: childItem,
                currentSlotMap: childSlotMap,
                currentSlotPath: nodeSlotPath,
                lodExcludedRenderers: lodExcludedRenderers,
                isRoot: false,
                rootExtras: null);
            if (childNode is not null)
            {
                children.Add(childNode);
            }
        }

        bool hasGeometryOrChildren = meshDescriptor is not null || children.Count > 0;
        if (!isRoot && !hasGeometryOrChildren)
        {
            if (!isSocket || !_includeEmptySockets)
            {
                return null;
            }
        }

        InspectExportNodeExtras? nodeExtras = isRoot && rootExtras is not null
            ? rootExtras with { SourceRenderer = sourceRenderer }
            : null;
        if (isSocket)
        {
            bool occupied = (matchedSlot?.ContainedItem is not null) || children.Count > 0 || meshDescriptor is not null;
            if (occupied)
            {
                _occupiedSockets++;
            }
            else
            {
                _emptySockets++;
            }

            Item? socketItem = matchedSlot?.ContainedItem;
            List<string>? subSlots = socketItem is not null && childSlotMap.Count > 0
                ? childSlotMap.Keys.ToList()
                : null;

            nodeExtras = new InspectExportNodeExtras(
                TemplateId: socketItem?.TemplateId.ToString() ?? string.Empty,
                ItemId: socketItem?.Id ?? string.Empty,
                SlotId: matchedSlot?.ID ?? transform.name,
                SlotPath: nodeSlotPath,
                Occupied: occupied,
                SourceRenderer: sourceRenderer,
                ChildSlots: subSlots);
        }
        else if (!isRoot && meshDescriptor is not null)
        {
            nodeExtras = new InspectExportNodeExtras(
                TemplateId: currentItem?.TemplateId.ToString() ?? string.Empty,
                ItemId: currentItem?.Id ?? string.Empty,
                SlotId: string.Empty,
                SlotPath: nodeSlotPath,
                Occupied: true,
                SourceRenderer: sourceRenderer);
        }

        if (meshDescriptor is not null)
        {
            _meshCount++;
        }

        var localTransform = new LocalTransform(
            new SysVector3(transform.localPosition.x, transform.localPosition.y, transform.localPosition.z),
            new SysQuaternion(transform.localRotation.x, transform.localRotation.y, transform.localRotation.z, transform.localRotation.w),
            new SysVector3(transform.localScale.x, transform.localScale.y, transform.localScale.z));

        return new ExportNodeDescriptor(
            Name: transform.name,
            UnityLocalTransform: localTransform,
            Mesh: meshDescriptor,
            Extras: nodeExtras,
            Children: children.Count > 0 ? children : null);
    }

    private (ExportMeshDescriptor? Mesh, string SourceRenderer) TryExtractRendererMesh(
        GameObject go,
        HashSet<IntPtr> lodExcludedRenderers)
    {
        SkinnedMeshRenderer? smr = go.GetComponent<SkinnedMeshRenderer>();
        if (smr != null)
        {
            if (ShouldSkipRenderer(smr, lodExcludedRenderers))
            {
                _skippedRenderers++;
                return (null, "None");
            }

            DecodedMeshData? decoded = _meshExtractor.ExtractFromSkinnedMeshRenderer(smr);
            if (decoded is null)
            {
                return (null, "None");
            }

            DecodedMeshData remapped = RemapSubMeshMaterials(decoded, smr.sharedMaterials);
            string meshName = (smr.sharedMesh != null ? smr.sharedMesh.name : null) ?? go.name;
            return (new ExportMeshDescriptor(meshName, remapped), "SkinnedMeshRenderer");
        }

        MeshRenderer? mr = go.GetComponent<MeshRenderer>();
        if (mr != null)
        {
            if (ShouldSkipRenderer(mr, lodExcludedRenderers))
            {
                _skippedRenderers++;
                return (null, "None");
            }

            MeshFilter? mf = go.GetComponent<MeshFilter>();
            if (mf == null)
            {
                return (null, "None");
            }

            DecodedMeshData? decoded = _meshExtractor.ExtractFromMeshFilter(mf);
            if (decoded is null)
            {
                return (null, "None");
            }

            DecodedMeshData remapped = RemapSubMeshMaterials(decoded, mr.sharedMaterials);
            string meshName = (mf.sharedMesh != null ? mf.sharedMesh.name : null) ?? go.name;
            return (new ExportMeshDescriptor(meshName, remapped), "MeshRenderer");
        }

        return (null, "None");
    }

    private DecodedMeshData RemapSubMeshMaterials(
        DecodedMeshData geometry,
        Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Material>? sharedMaterials)
    {
        var remapped = new SubMeshIndices[geometry.SubMeshes.Length];
        for (int i = 0; i < geometry.SubMeshes.Length; i++)
        {
            SubMeshIndices sm = geometry.SubMeshes[i];
            Material? mat = (sharedMaterials is not null && sm.MaterialIndex >= 0 && sm.MaterialIndex < sharedMaterials.Length)
                ? sharedMaterials[sm.MaterialIndex]
                : (sharedMaterials is { Length: > 0 } ? sharedMaterials[0] : null);
            int globalMatIndex = _textureExtractor.GetOrAddMaterial(mat);
            remapped[i] = new SubMeshIndices(globalMatIndex, sm.Indices);
        }

        return geometry with { SubMeshes = remapped };
    }

    private static bool ShouldSkipRenderer(Renderer renderer, HashSet<IntPtr> lodExcludedRenderers)
    {
        if (!renderer.enabled)
        {
            return true;
        }

        if (renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
        {
            return true;
        }

        if (lodExcludedRenderers.Contains(renderer.Pointer))
        {
            return true;
        }

        // Skip non-physical VFX helper meshes (additive muzzle flashes, multi-flares, laser beams,
        // volumetric light cones, and Unity primitive flashlight/laser Unlit/Color2 glow spheres).
        var mats = renderer.sharedMaterials;
        if (mats is { Length: > 0 })
        {
            var matInfos = new List<(string? MaterialName, string? ShaderName)>(mats.Length);
            for (int i = 0; i < mats.Length; i++)
            {
                Material? m = mats[i];
                matInfos.Add((m != null ? m.name : null, m != null && m.shader != null ? m.shader.name : null));
            }

            string? meshName = null;
            SkinnedMeshRenderer? smr = renderer.TryCast<SkinnedMeshRenderer>();
            if (smr != null && smr.sharedMesh != null)
            {
                meshName = smr.sharedMesh.name;
            }
            else if (renderer.gameObject != null)
            {
                MeshFilter? mf = renderer.gameObject.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    meshName = mf.sharedMesh.name;
                }
            }

            string? objectName = renderer.gameObject != null ? renderer.gameObject.name : null;
            if (SceneHierarchyNormalizer.IsVfxHelperRenderer(meshName, objectName, matInfos))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<IntPtr> CollectLod1PlusRenderers(GameObject rootObject)
    {
        var excluded = new HashSet<IntPtr>();
        var lodGroups = rootObject.GetComponentsInChildren<LODGroup>(true);
        if (lodGroups is null)
        {
            return excluded;
        }

        for (int g = 0; g < lodGroups.Length; g++)
        {
            LODGroup? lg = lodGroups[g];
            if (lg == null)
            {
                continue;
            }

            var lods = lg.GetLODs();
            if (lods is null || lods.Length <= 1)
            {
                continue;
            }

            var lod0Set = new HashSet<IntPtr>();
            var lod0Renderers = lods[0].renderers;
            if (lod0Renderers is not null)
            {
                for (int r = 0; r < lod0Renderers.Length; r++)
                {
                    if (lod0Renderers[r] != null)
                    {
                        lod0Set.Add(lod0Renderers[r].Pointer);
                    }
                }
            }

            for (int li = 1; li < lods.Length; li++)
            {
                var rList = lods[li].renderers;
                if (rList is null)
                {
                    continue;
                }

                for (int r = 0; r < rList.Length; r++)
                {
                    Renderer? rend = rList[r];
                    if (rend != null && !lod0Set.Contains(rend.Pointer))
                    {
                        excluded.Add(rend.Pointer);
                    }
                }
            }
        }

        return excluded;
    }

    private static Dictionary<string, Slot> BuildDirectSlotMap(Item? item)
    {
        var map = new Dictionary<string, Slot>(StringComparer.OrdinalIgnoreCase);
        CompoundItem? compound = item?.TryCast<CompoundItem>();
        if (compound?.Slots is null)
        {
            return map;
        }

        for (int i = 0; i < compound.Slots.Length; i++)
        {
            Slot? slot = compound.Slots[i];
            if (slot is not null && !string.IsNullOrEmpty(slot.ID))
            {
                map[slot.ID] = slot;
            }
        }

        return map;
    }

    private static bool IsModSocket(string name)
        => name.StartsWith("mod_", StringComparison.OrdinalIgnoreCase);
}
