using System.Numerics;

namespace InspectExport.Core;

/// <summary>
/// Post-processes Unity-space ExportSceneDescriptors for Blender readiness:
/// collapses Tarkov boilerplate wrapper empties, groups attachment sub-parts under each
/// mod's primary body mesh, classifies light/flare VFX helper renderers, and centers the
/// combined mesh AABB at (0, 0, 0) while keeping every mod_* socket's pairwise relative
/// transform strictly invariant.
/// </summary>
public static class SceneHierarchyNormalizer
{
    private const float DecomposeResidualTolerance = 1e-6f;
    private const float BoundsTieTolerance = 1e-4f;

    public static ExportSceneDescriptor FlattenWrappers(ExportSceneDescriptor scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        ExportNodeDescriptor root = scene.RootNode;
        string cleanRootName = CleanRootName(root.Name);
        IReadOnlyList<ExportNodeDescriptor>? flattenedChildren = FlattenChildren(root.Children);

        ExportNodeDescriptor newRoot = root with
        {
            Name = cleanRootName,
            Children = flattenedChildren is { Count: > 0 } ? flattenedChildren : null,
        };

        return scene with { RootNode = newRoot };
    }

    /// <summary>
    /// Inside any occupied mod_* socket (or its single non-socket prefab container), parents
    /// smaller sibling sub-meshes and non-socket sub-part containers (switches, lenses, reticles,
    /// mag latches) under that mod's primary body mesh while recomposing local transforms as
    /// M_sub * inv(M_primary) so world poses remain identical. Base weapon root internals and
    /// all mod_* sockets are kept separate and transform-invariant.
    /// </summary>
    public static ExportSceneDescriptor GroupAttachmentSubParts(ExportSceneDescriptor scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        ExportNodeDescriptor newRoot = GroupNodeRecursive(scene.RootNode, isRoot: true);
        return scene with { RootNode = newRoot };
    }

    /// <summary>
    /// Identifies non-physical VFX helper renderers (additive muzzle flashes, multi-flare quads,
    /// volumetric light cones, laser beam helpers, and Unity primitive light/laser glow spheres
    /// such as Olight/Surefire Unlit/Color2 Sphere meshes) without matching real glass lenses.
    /// </summary>
    public static bool IsVfxHelperRenderer(
        string? meshName,
        string? objectName,
        IReadOnlyList<(string? MaterialName, string? ShaderName)> materials)
    {
        ArgumentNullException.ThrowIfNull(materials);
        if (materials.Count == 0)
        {
            return false;
        }

        bool isPrimitiveSphere =
            string.Equals(meshName, "Sphere", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrEmpty(meshName)
                && string.Equals(objectName, "Sphere", StringComparison.OrdinalIgnoreCase));

        for (int i = 0; i < materials.Count; i++)
        {
            (string? materialName, string? shaderName) = materials[i];
            if (!IsVfxHelperMaterial(shaderName, materialName, isPrimitiveSphere))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsVfxHelperMaterial(string? shaderName, string? materialName, bool isPrimitiveSphere)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        if (shaderName.Contains("Additive", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Flare", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("LaserBeam", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("LaserPoint", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("VolumetricLight", StringComparison.OrdinalIgnoreCase)
            || shaderName.Equals("Unlit/DrawNothing", StringComparison.OrdinalIgnoreCase)
            || shaderName.Equals("Unlit/HoboCullingDebugVision", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase))
        {
            if (isPrimitiveSphere)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(materialName)
                && (materialName.Contains("Light Beam", StringComparison.OrdinalIgnoreCase)
                    || materialName.Contains("Laser Beam", StringComparison.OrdinalIgnoreCase)
                    || materialName.Contains("Flare", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    public static ExportSceneDescriptor CenterAtOrigin(ExportSceneDescriptor scene)
    {
        ArgumentNullException.ThrowIfNull(scene);

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool hasVertices = false;

        // Root is always normalized to Identity TRS in GltfExportBuilder, so compute world AABB in root space.
        AccumulateAabb(scene.RootNode, Matrix4x4.Identity, isRoot: true, ref min, ref max, ref hasVertices);
        if (!hasVertices)
        {
            return scene;
        }

        Vector3 center = (min + max) * 0.5f;
        if (center.LengthSquared() <= 1e-14f)
        {
            return scene;
        }

        ExportNodeDescriptor root = scene.RootNode;
        ExportMeshDescriptor? shiftedRootMesh = root.Mesh is not null
            ? ShiftMeshPositions(root.Mesh, -center)
            : null;

        IReadOnlyList<ExportNodeDescriptor>? shiftedChildren = null;
        if (root.Children is { Count: > 0 })
        {
            var list = new List<ExportNodeDescriptor>(root.Children.Count);
            foreach (ExportNodeDescriptor child in root.Children)
            {
                LocalTransform shiftedTf = child.UnityLocalTransform with
                {
                    Translation = child.UnityLocalTransform.Translation - center,
                };
                list.Add(child with { UnityLocalTransform = shiftedTf });
            }
            shiftedChildren = list;
        }

        Vector3 gltfShift = CoordTransform.MirrorPosition(-center);
        float[] originOffset = [gltfShift.X, gltfShift.Y, gltfShift.Z];
        InspectExportNodeExtras updatedRootExtras = scene.RootExtras with { OriginOffset = originOffset };
        InspectExportNodeExtras? updatedNodeExtras = root.Extras is not null
            ? root.Extras with { OriginOffset = originOffset }
            : null;

        return scene with
        {
            RootExtras = updatedRootExtras,
            RootNode = root with
            {
                Mesh = shiftedRootMesh,
                Extras = updatedNodeExtras,
                Children = shiftedChildren,
            },
        };
    }

    public static bool IsBoilerplateWrapperName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (name.StartsWith("mod_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.EndsWith("_container", StringComparison.OrdinalIgnoreCase)
            || name.Contains(".generated(Clone)", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_model(Clone)", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Weapon_root", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Weapon_root_anim", StringComparison.OrdinalIgnoreCase)
            || name.Equals("weapon", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Item_root", StringComparison.OrdinalIgnoreCase)
            || name.Equals("root_anim", StringComparison.OrdinalIgnoreCase);
    }

    public static string CleanRootName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "item";
        }

        string cleaned = name;
        if (cleaned.EndsWith("_container", StringComparison.OrdinalIgnoreCase) && cleaned.Length > "_container".Length)
        {
            cleaned = cleaned[..^"_container".Length];
        }

        if (cleaned.EndsWith("_model.generated(Clone)", StringComparison.OrdinalIgnoreCase) && cleaned.Length > "_model.generated(Clone)".Length)
        {
            cleaned = cleaned[..^"_model.generated(Clone)".Length];
        }
        else if (cleaned.EndsWith(".generated(Clone)", StringComparison.OrdinalIgnoreCase) && cleaned.Length > ".generated(Clone)".Length)
        {
            cleaned = cleaned[..^".generated(Clone)".Length];
        }
        else if (cleaned.EndsWith("(Clone)", StringComparison.OrdinalIgnoreCase) && cleaned.Length > "(Clone)".Length)
        {
            cleaned = cleaned[..^"(Clone)".Length];
        }

        return string.IsNullOrWhiteSpace(cleaned) ? name : cleaned;
    }

    private static List<ExportNodeDescriptor>? FlattenChildren(IReadOnlyList<ExportNodeDescriptor>? children)
    {
        if (children is null || children.Count == 0)
        {
            return null;
        }

        var result = new List<ExportNodeDescriptor>(children.Count);
        foreach (ExportNodeDescriptor child in children)
        {
            List<ExportNodeDescriptor>? flattenedGrandchildren = FlattenChildren(child.Children);
            ExportNodeDescriptor updatedChild = child with
            {
                Children = flattenedGrandchildren is { Count: > 0 } ? flattenedGrandchildren : null,
            };

            if (CanCollapseWrapper(updatedChild) && TryPromoteChildren(updatedChild.UnityLocalTransform, updatedChild.Children!, out List<ExportNodeDescriptor> promoted))
            {
                result.AddRange(promoted);
            }
            else
            {
                result.Add(updatedChild);
            }
        }

        return result;
    }

    private static bool CanCollapseWrapper(ExportNodeDescriptor node)
    {
        if (node.Mesh is not null)
        {
            return false;
        }

        if (node.Children is null || node.Children.Count == 0)
        {
            return false;
        }

        if (node.Extras is not null && !string.IsNullOrEmpty(node.Extras.SlotId))
        {
            return false;
        }

        return IsBoilerplateWrapperName(node.Name);
    }

    private static bool TryPromoteChildren(
        LocalTransform wrapperTransform,
        IReadOnlyList<ExportNodeDescriptor> children,
        out List<ExportNodeDescriptor> promoted)
    {
        promoted = [];
        Matrix4x4 wrapperMatrix = CoordTransform.ComposeMatrix(wrapperTransform);
        var list = new List<ExportNodeDescriptor>(children.Count);

        foreach (ExportNodeDescriptor child in children)
        {
            // Row-vector composition: p_parent = p_local * M_child * M_wrapper
            Matrix4x4 combined = CoordTransform.ComposeMatrix(child.UnityLocalTransform) * wrapperMatrix;
            if (!Matrix4x4.Decompose(combined, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
            {
                return false;
            }

            var decomposed = new LocalTransform(translation, CoordTransform.NormalizeSafe(rotation), scale);
            Matrix4x4 recomposed = CoordTransform.ComposeMatrix(decomposed);
            if (MaxMatrixDiff(combined, recomposed) > DecomposeResidualTolerance)
            {
                return false;
            }

            list.Add(child with { UnityLocalTransform = decomposed });
        }

        promoted = list;
        return true;
    }

    private static void AccumulateAabb(
        ExportNodeDescriptor node,
        Matrix4x4 parentWorld,
        bool isRoot,
        ref Vector3 min,
        ref Vector3 max,
        ref bool hasVertices)
    {
        Matrix4x4 world = isRoot
            ? Matrix4x4.Identity
            : CoordTransform.ComposeMatrix(node.UnityLocalTransform) * parentWorld;

        if (node.Mesh is not null)
        {
            Vector3[] positions = node.Mesh.Geometry.Positions;
            for (int i = 0; i < positions.Length; i++)
            {
                Vector3 p = positions[i];
                if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
                {
                    continue;
                }

                Vector3 w = Vector3.Transform(p, world);
                min = Vector3.Min(min, w);
                max = Vector3.Max(max, w);
                hasVertices = true;
            }
        }

        if (node.Children is null)
        {
            return;
        }

        foreach (ExportNodeDescriptor child in node.Children)
        {
            AccumulateAabb(child, world, isRoot: false, ref min, ref max, ref hasVertices);
        }
    }

    private static ExportMeshDescriptor ShiftMeshPositions(ExportMeshDescriptor mesh, Vector3 delta)
    {
        Vector3[] src = mesh.Geometry.Positions;
        var shifted = new Vector3[src.Length];
        for (int i = 0; i < src.Length; i++)
        {
            shifted[i] = src[i] + delta;
        }

        return mesh with { Geometry = mesh.Geometry with { Positions = shifted } };
    }

    private static ExportNodeDescriptor GroupNodeRecursive(ExportNodeDescriptor node, bool isRoot)
    {
        if (node.Children is null || node.Children.Count == 0)
        {
            return node;
        }

        var processedChildren = new List<ExportNodeDescriptor>(node.Children.Count);
        for (int i = 0; i < node.Children.Count; i++)
        {
            processedChildren.Add(GroupNodeRecursive(node.Children[i], isRoot: false));
        }

        ExportNodeDescriptor updated = node with { Children = processedChildren };
        if (!isRoot && IsModSocket(updated) && updated.Mesh is null)
        {
            updated = GroupInsideModContainerChain(updated);
        }

        return updated;
    }

    private static ExportNodeDescriptor GroupInsideModContainerChain(ExportNodeDescriptor container)
    {
        if (container.Children is null || container.Children.Count == 0)
        {
            return container;
        }

        // Real Tarkov mods instantiate a single non-socket prefab container under mod_*
        // (e.g., mod_tactical -> tactical_all_olight_baldr_pro_tan -> [body, glass, mode_001]).
        if (container.Children.Count == 1)
        {
            ExportNodeDescriptor soleChild = container.Children[0];
            if (soleChild.Mesh is null && !IsModSocket(soleChild))
            {
                ExportNodeDescriptor groupedChild = GroupInsideModContainerChain(soleChild);
                return ReferenceEquals(groupedChild, soleChild)
                    ? container
                    : container with { Children = [groupedChild] };
            }
        }

        return GroupSiblingsInContainer(container);
    }

    private static ExportNodeDescriptor GroupSiblingsInContainer(ExportNodeDescriptor container)
    {
        if (container.Children is null || container.Children.Count < 2)
        {
            return container;
        }

        int primaryIndex = -1;
        (float Diagonal, int VertexCount) bestMetric = (-1f, -1);
        int reparentableCount = 0;

        for (int i = 0; i < container.Children.Count; i++)
        {
            ExportNodeDescriptor child = container.Children[i];
            if (IsModSocket(child))
            {
                continue;
            }

            if (child.Mesh is not null)
            {
                (float Diagonal, int VertexCount) metric = MeasureDirectMesh(child.Mesh, child.UnityLocalTransform);
                if (primaryIndex < 0 || IsBetterPrimary(metric, bestMetric))
                {
                    primaryIndex = i;
                    bestMetric = metric;
                }
                reparentableCount++;
            }
            else if (!ContainsModSocketDescendant(child) && HasMeshDescendant(child))
            {
                reparentableCount++;
            }
        }

        // Need a primary direct mesh plus at least one sibling sub-part to parent under it.
        if (primaryIndex < 0 || reparentableCount < 2)
        {
            return container;
        }

        ExportNodeDescriptor primary = container.Children[primaryIndex];
        Matrix4x4 primaryMatrix = CoordTransform.ComposeMatrix(primary.UnityLocalTransform);
        if (!Matrix4x4.Invert(primaryMatrix, out Matrix4x4 invPrimary))
        {
            return container;
        }

        var reparented = new List<ExportNodeDescriptor>();
        var keptTopLevel = new List<ExportNodeDescriptor>(container.Children.Count);

        for (int i = 0; i < container.Children.Count; i++)
        {
            ExportNodeDescriptor child = container.Children[i];
            if (i == primaryIndex)
            {
                keptTopLevel.Add(primary);
                continue;
            }

            bool isSubPart = !IsModSocket(child)
                && ((child.Mesh is not null && !ContainsModSocketDescendant(child))
                    || (child.Mesh is null && !ContainsModSocketDescendant(child) && HasMeshDescendant(child)));

            if (!isSubPart)
            {
                keptTopLevel.Add(child);
                continue;
            }

            // Row-vector transform equivalence: p_container = p_local * M_sub_new * M_primary = p_local * M_sub
            // => M_sub_new = M_sub * inv(M_primary)
            Matrix4x4 relative = CoordTransform.ComposeMatrix(child.UnityLocalTransform) * invPrimary;
            if (Matrix4x4.Decompose(relative, out Vector3 scale, out Quaternion rotation, out Vector3 translation))
            {
                var recomposed = new LocalTransform(translation, CoordTransform.NormalizeSafe(rotation), scale);
                if (MaxMatrixDiff(relative, CoordTransform.ComposeMatrix(recomposed)) <= DecomposeResidualTolerance)
                {
                    reparented.Add(child with { UnityLocalTransform = recomposed });
                    continue;
                }
            }

            // Preserve sibling untouched if shear prevents lossless TRS decomposition.
            keptTopLevel.Add(child);
        }

        if (reparented.Count == 0)
        {
            return container;
        }

        var mergedPrimaryChildren = new List<ExportNodeDescriptor>((primary.Children?.Count ?? 0) + reparented.Count);
        if (primary.Children is not null)
        {
            mergedPrimaryChildren.AddRange(primary.Children);
        }
        mergedPrimaryChildren.AddRange(reparented);

        ExportNodeDescriptor updatedPrimary = primary with { Children = mergedPrimaryChildren };
        int primaryPosInKept = keptTopLevel.IndexOf(primary);
        keptTopLevel[primaryPosInKept] = updatedPrimary;

        return container with { Children = keptTopLevel };
    }

    private static (float Diagonal, int VertexCount) MeasureDirectMesh(ExportMeshDescriptor mesh, LocalTransform localTransform)
    {
        Vector3[] positions = mesh.Geometry.Positions;
        if (positions.Length == 0)
        {
            return (0f, 0);
        }

        Matrix4x4 localMatrix = CoordTransform.ComposeMatrix(localTransform);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool hasFinite = false;

        for (int i = 0; i < positions.Length; i++)
        {
            Vector3 p = positions[i];
            if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z))
            {
                continue;
            }

            Vector3 transformed = Vector3.Transform(p, localMatrix);
            min = Vector3.Min(min, transformed);
            max = Vector3.Max(max, transformed);
            hasFinite = true;
        }

        float diagonal = hasFinite ? (max - min).Length() : 0f;
        return (diagonal, positions.Length);
    }

    private static bool IsBetterPrimary(
        (float Diagonal, int VertexCount) candidate,
        (float Diagonal, int VertexCount) currentBest)
    {
        float diff = candidate.Diagonal - currentBest.Diagonal;
        if (MathF.Abs(diff) > BoundsTieTolerance)
        {
            return diff > 0f;
        }

        return candidate.VertexCount > currentBest.VertexCount;
    }

    private static bool IsModSocket(ExportNodeDescriptor node)
        => node.Name.StartsWith("mod_", StringComparison.OrdinalIgnoreCase)
            || (node.Extras is not null
                && !string.IsNullOrEmpty(node.Extras.SlotId)
                && !node.Extras.SlotId.Equals("root", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsModSocketDescendant(ExportNodeDescriptor node)
    {
        if (node.Children is null)
        {
            return false;
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            ExportNodeDescriptor child = node.Children[i];
            if (IsModSocket(child) || ContainsModSocketDescendant(child))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMeshDescendant(ExportNodeDescriptor node)
    {
        if (node.Children is null)
        {
            return false;
        }

        for (int i = 0; i < node.Children.Count; i++)
        {
            ExportNodeDescriptor child = node.Children[i];
            if (child.Mesh is not null || HasMeshDescendant(child))
            {
                return true;
            }
        }

        return false;
    }

    private static float MaxMatrixDiff(Matrix4x4 a, Matrix4x4 b)
    {
        float max = 0f;
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                float d = MathF.Abs(a[r, c] - b[r, c]);
                if (d > max)
                {
                    max = d;
                }
            }
        }
        return max;
    }
}
