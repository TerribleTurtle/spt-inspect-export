using System.Numerics;

namespace InspectExport.Core;

/// <summary>
/// Post-processes Unity-space ExportSceneDescriptors for Blender readiness:
/// collapses Tarkov boilerplate wrapper empties and centers the combined mesh AABB at (0, 0, 0)
/// while keeping every mod_* socket's pairwise relative transform strictly invariant.
/// </summary>
public static class SceneHierarchyNormalizer
{
    private const float DecomposeResidualTolerance = 1e-6f;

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

        return scene with
        {
            RootNode = root with
            {
                Mesh = shiftedRootMesh,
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

            if (CanCollapseWrapper(updatedChild) && TryPromoteChildren(updatedChild, out List<ExportNodeDescriptor> promoted))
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

    private static bool TryPromoteChildren(ExportNodeDescriptor wrapper, out List<ExportNodeDescriptor> promoted)
    {
        promoted = [];
        if (wrapper.Children is null || wrapper.Children.Count == 0)
        {
            return false;
        }

        Matrix4x4 wrapperMatrix = CoordTransform.ComposeMatrix(wrapper.UnityLocalTransform);
        var list = new List<ExportNodeDescriptor>(wrapper.Children.Count);

        foreach (ExportNodeDescriptor child in wrapper.Children)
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
