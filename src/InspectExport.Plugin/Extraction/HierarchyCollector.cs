using EFT.InventoryLogic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using InspectExport.Core;
using UnityEngine;
using UnityEngine.Rendering;
using SysQuaternion = System.Numerics.Quaternion;
using SysVector3 = System.Numerics.Vector3;

namespace InspectExport.Plugin.Extraction;

/// <summary>
/// Walks WeaponPreview._originalObject on the Unity main thread to capture a pure-C#
/// CapturedSceneSnapshot with LOD0 filtering, ShadowsOnly/VFX skipping, full occupied + empty
/// mod_* socket hierarchies, and EFT item/slot extras. Zero PNG encoding or .bundle disk I/O runs here.
/// </summary>
internal sealed class HierarchyCollector(
    MeshExtractor meshExtractor,
    TextureExtractor textureExtractor,
    bool includeEmptySockets)
{
    private readonly MeshExtractor _meshExtractor = meshExtractor;
    private readonly TextureExtractor _textureExtractor = textureExtractor;
    private readonly bool _includeEmptySockets = includeEmptySockets;

    private int _skippedRenderers;

    public CapturedSceneSnapshot CaptureSnapshot(GameObject rootObject, Item? rootItem, string sceneName)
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

        CapturedNodeSnapshot rootNode = WalkNode(
            rootObject.transform,
            currentItem: rootItem,
            currentSlotMap: rootSlotMap,
            currentSlotPath: "root",
            lodExcludedRenderers: lodExcludedRenderers,
            isRoot: true,
            rootExtras: rootExtras)!;

        InspectExportNodeExtras resolvedRootExtras = rootNode.Extras ?? rootExtras;

        return new CapturedSceneSnapshot(
            SceneName: sceneName,
            RootNode: rootNode,
            Materials: _textureExtractor.MaterialSnapshots.ToArray(),
            RootExtras: resolvedRootExtras,
            IncludeEmptySockets: _includeEmptySockets,
            SkippedRendererCount: _skippedRenderers,
            ImmediateFailedMeshCount: _meshExtractor.FailedCount);
    }

    private CapturedNodeSnapshot? WalkNode(
        Transform transform,
        Item? currentItem,
        Dictionary<string, Slot> currentSlotMap,
        string currentSlotPath,
        HashSet<IntPtr> lodExcludedRenderers,
        bool isRoot,
        InspectExportNodeExtras? rootExtras)
    {
        GameObject go = transform.gameObject;
        bool isSocket = !isRoot && (IsModSocket(transform.name) || currentSlotMap.ContainsKey(transform.name));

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

        // Capture geometry source + material snapshots on this GameObject (if active and visible LOD0)
        CapturedMeshSnapshot? meshSnapshot = null;
        string sourceRenderer = "None";

        if (go.activeInHierarchy)
        {
            (meshSnapshot, sourceRenderer) = TryCaptureRendererMesh(go, lodExcludedRenderers);
        }

        // Recurse into children
        var children = new List<CapturedNodeSnapshot>();
        for (int i = 0; i < transform.childCount; i++)
        {
            Transform childTf = transform.GetChild(i);
            CapturedNodeSnapshot? childNode = WalkNode(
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

        bool hasGeometryOrChildren = meshSnapshot is not null || children.Count > 0;
        if (!isRoot && !hasGeometryOrChildren)
        {
            if (!isSocket || !_includeEmptySockets)
            {
                return null;
            }
        }

        bool hasContainedSlotItem = matchedSlot?.ContainedItem is not null;
        InspectExportNodeExtras? nodeExtras = isRoot && rootExtras is not null
            ? rootExtras with { SourceRenderer = sourceRenderer }
            : null;

        if (isSocket)
        {
            bool occupied = hasContainedSlotItem || children.Count > 0 || meshSnapshot is not null;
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
        else if (!isRoot && meshSnapshot is not null)
        {
            nodeExtras = new InspectExportNodeExtras(
                TemplateId: currentItem?.TemplateId.ToString() ?? string.Empty,
                ItemId: currentItem?.Id ?? string.Empty,
                SlotId: string.Empty,
                SlotPath: nodeSlotPath,
                Occupied: true,
                SourceRenderer: sourceRenderer);
        }

        var localTransform = new LocalTransform(
            new SysVector3(transform.localPosition.x, transform.localPosition.y, transform.localPosition.z),
            new SysQuaternion(transform.localRotation.x, transform.localRotation.y, transform.localRotation.z, transform.localRotation.w),
            new SysVector3(transform.localScale.x, transform.localScale.y, transform.localScale.z));

        return new CapturedNodeSnapshot(
            Name: transform.name,
            UnityLocalTransform: localTransform,
            IsRoot: isRoot,
            IsSocket: isSocket,
            HasContainedSlotItem: hasContainedSlotItem,
            SourceRenderer: sourceRenderer,
            Mesh: meshSnapshot,
            Extras: nodeExtras,
            Children: children.Count > 0 ? children : null);
    }

    private (CapturedMeshSnapshot? Mesh, string SourceRenderer) TryCaptureRendererMesh(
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

            CapturedMeshSource? meshSource = _meshExtractor.CaptureFromSkinnedMeshRenderer(smr, out bool usedBindPoseFallback);
            if (meshSource is null)
            {
                return (null, "None");
            }

            int[] materialIndices = CaptureSharedMaterials(smr.sharedMaterials, meshSource);
            string meshName = (smr.sharedMesh != null ? smr.sharedMesh.name : null) ?? go.name;
            string sourceRenderer = usedBindPoseFallback
                ? "SkinnedMeshRenderer (BindPoseFallback)"
                : "SkinnedMeshRenderer";
            return (new CapturedMeshSnapshot(meshName, meshSource, materialIndices), sourceRenderer);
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

            CapturedMeshSource? meshSource = _meshExtractor.CaptureFromMeshFilter(mf);
            if (meshSource is null)
            {
                return (null, "None");
            }

            int[] materialIndices = CaptureSharedMaterials(mr.sharedMaterials, meshSource);
            string meshName = (mf.sharedMesh != null ? mf.sharedMesh.name : null) ?? go.name;
            return (new CapturedMeshSnapshot(meshName, meshSource, materialIndices), "MeshRenderer");
        }

        return (null, "None");
    }

    private int[] CaptureSharedMaterials(
        Il2CppReferenceArray<Material>? sharedMaterials,
        CapturedMeshSource meshSource)
    {
        if (sharedMaterials is null || sharedMaterials.Length == 0)
        {
            return [];
        }

        if (meshSource.ImmediateGeometry is DecodedMeshData geo)
        {
            var indices = new int[sharedMaterials.Length];
            Array.Fill(indices, -1);
            for (int i = 0; i < geo.SubMeshes.Length; i++)
            {
                int slot = geo.SubMeshes[i].MaterialIndex;
                int targetSlot = (slot >= 0 && slot < sharedMaterials.Length) ? slot : 0;
                if (indices[targetSlot] < 0)
                {
                    indices[targetSlot] = _textureExtractor.GetOrAddMaterial(sharedMaterials[targetSlot]);
                }
            }
            return indices;
        }

        int reachableCount = meshSource.DeferredQuery is DeferredBundleMeshQuery query
            ? Math.Min(sharedMaterials.Length, Math.Max(1, query.SubMeshCount))
            : sharedMaterials.Length;

        var deferredIndices = new int[reachableCount];
        for (int i = 0; i < reachableCount; i++)
        {
            deferredIndices[i] = _textureExtractor.GetOrAddMaterial(sharedMaterials[i]);
        }

        return deferredIndices;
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
        if (item is null)
        {
            return map;
        }

        AddSlotArrayToMap(item.TryCast<CompoundItem>()?.Slots, map);
        AddSlotArrayToMap(item.TryCast<Weapon>()?.Chambers, map);
        AddSlotArrayToMap(item.TryCast<CylinderMagazine>()?.Camoras, map);
        return map;
    }

    private static void AddSlotArrayToMap(Il2CppReferenceArray<Slot>? slots, Dictionary<string, Slot> map)
    {
        if (slots is null)
        {
            return;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            Slot? slot = slots[i];
            if (slot is not null && !string.IsNullOrEmpty(slot.ID))
            {
                map[slot.ID] = slot;
            }
        }
    }

    private static bool IsModSocket(string name)
        => name.StartsWith("mod_", StringComparison.OrdinalIgnoreCase);
}
