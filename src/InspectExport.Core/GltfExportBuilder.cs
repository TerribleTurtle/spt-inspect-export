using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SharpGLTF.Geometry;
using SharpGLTF.Geometry.VertexTypes;
using SharpGLTF.Materials;
using SharpGLTF.Memory;
using SharpGLTF.Scenes;
using SharpGLTF.Schema2;
using SharpGLTF.Transforms;
using ToolkitAlphaMode = SharpGLTF.Materials.AlphaMode;

namespace InspectExport.Core;

public enum MaterialAlphaMode
{
    Opaque,
    Mask,
    Blend,
}

public enum ExportProfile
{
    /// <summary>
    /// Centers the item at (0,0,0), flattens boilerplate Tarkov wrappers, groups attachment sub-parts
    /// under primary body meshes, and strips uniform near-black vertex color streams.
    /// </summary>
    BlenderStudio,

    /// <summary>
    /// Preserves the original Unity (0,0,0) mounting pivot, Unity hierarchy/wrapper structure,
    /// sibling layout, and vertex colors for mod authoring and prefab round-trips.
    /// </summary>
    PreserveUnityLayout,
}

public enum VertexColorMode
{
    Preserve,
    StripUniformBlack,
    StripAll,
}

public readonly record struct TextureUvTransform(
    float OffsetX,
    float OffsetY,
    float ScaleX,
    float ScaleY)
{
    public bool IsIdentity =>
        MathF.Abs(OffsetX) < 1e-6f
        && MathF.Abs(OffsetY) < 1e-6f
        && MathF.Abs(ScaleX - 1f) < 1e-6f
        && MathF.Abs(ScaleY - 1f) < 1e-6f;

    /// <summary>
    /// Converts Unity bottom-left UV offset/scale to glTF top-left KHR_texture_transform offset
    /// matching our UV V-flip (v' = 1 - v) and vertical texture row flip.
    /// </summary>
    public Vector2 ToGltfOffset() => new(OffsetX, 1f - OffsetY - ScaleY);

    public Vector2 ToGltfScale() => new(ScaleX, ScaleY);
}

public sealed record InspectExportNodeExtras(
    string TemplateId,
    string ItemId,
    string SlotId,
    string SlotPath,
    bool Occupied,
    string SourceRenderer,
    IReadOnlyList<string>? ChildSlots = null,
    IReadOnlyList<float>? OriginOffset = null);

public sealed record InspectExportMaterialExtras(
    string ShaderName,
    int RenderQueue,
    IReadOnlyList<string> TexturePropertyNames,
    IReadOnlyList<string> FloatPropertyNames,
    IReadOnlyList<double> FloatPropertyValues);

public sealed record ExportMaterialDescriptor(
    string Name,
    MaterialAlphaMode AlphaMode = MaterialAlphaMode.Opaque,
    float AlphaCutoff = 0.5f,
    bool DoubleSided = false,
    Vector4? BaseColorFactor = null,
    float MetallicFactor = 1f,
    float RoughnessFactor = 1f,
    byte[]? BaseColorPng = null,
    byte[]? MetallicRoughnessPng = null,
    byte[]? NormalPng = null,
    float NormalScale = 1f,
    byte[]? EmissivePng = null,
    Vector3? EmissiveFactor = null,
    InspectExportMaterialExtras? Extras = null,
    float? SpecularFactor = null,
    Vector3? SpecularColorFactor = null,
    float? TransmissionFactor = null,
    float? IndexOfRefraction = null,
    float EmissiveStrength = 1f,
    bool IsUnlit = false,
    TextureUvTransform? TextureTransform = null);

public sealed record GltfExportOptions(
    bool FlattenWrappers = false,
    bool CenterOrigin = false,
    bool GroupAttachmentSubParts = false,
    VertexColorMode VertexColors = VertexColorMode.Preserve)
{
    public static readonly GltfExportOptions Default = new(
        FlattenWrappers: false,
        CenterOrigin: false,
        GroupAttachmentSubParts: false,
        VertexColors: VertexColorMode.Preserve);

    public static readonly GltfExportOptions BlenderReady = new(
        FlattenWrappers: true,
        CenterOrigin: true,
        GroupAttachmentSubParts: true,
        VertexColors: VertexColorMode.StripUniformBlack);

    public static readonly GltfExportOptions PreserveUnityLayout = new(
        FlattenWrappers: false,
        CenterOrigin: false,
        GroupAttachmentSubParts: false,
        VertexColors: VertexColorMode.Preserve);

    public static GltfExportOptions ForProfile(ExportProfile profile) => profile switch
    {
        ExportProfile.BlenderStudio => BlenderReady,
        ExportProfile.PreserveUnityLayout => PreserveUnityLayout,
        _ => BlenderReady,
    };
}

public sealed record ExportMeshDescriptor(
    string Name,
    DecodedMeshData Geometry);

public sealed record ExportNodeDescriptor(
    string Name,
    LocalTransform UnityLocalTransform,
    ExportMeshDescriptor? Mesh = null,
    InspectExportNodeExtras? Extras = null,
    IReadOnlyList<ExportNodeDescriptor>? Children = null);

public sealed record ExportSceneDescriptor(
    string SceneName,
    ExportNodeDescriptor RootNode,
    IReadOnlyList<ExportMaterialDescriptor> Materials,
    InspectExportNodeExtras RootExtras);

/// <summary>
/// Builds a self-contained glTF 2.0 binary (.glb) from Unity-space descriptors,
/// applying mirror-X transforms, UV V-flips, winding flips, root identity normalization,
/// and Phase 2 Blender-safe extras.inspectExport metadata.
/// </summary>
public static class GltfExportBuilder
{
    public const int SchemaVersion = 1;
    public const string CoordinateSystemId = "gltf-rh-mirror-x";

    public static byte[] BuildGlb(ExportSceneDescriptor sceneDescriptor)
        => BuildGlb(sceneDescriptor, GltfExportOptions.Default);

    public static byte[] BuildGlb(ExportSceneDescriptor sceneDescriptor, GltfExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(sceneDescriptor);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sceneDescriptor.RootNode);
        ArgumentNullException.ThrowIfNull(sceneDescriptor.Materials);
        ArgumentNullException.ThrowIfNull(sceneDescriptor.RootExtras);

        ExportSceneDescriptor workingScene = sceneDescriptor;
        if (options.FlattenWrappers)
        {
            workingScene = SceneHierarchyNormalizer.FlattenWrappers(workingScene);
        }

        if (options.GroupAttachmentSubParts)
        {
            workingScene = SceneHierarchyNormalizer.GroupAttachmentSubParts(workingScene);
        }

        if (options.CenterOrigin)
        {
            workingScene = SceneHierarchyNormalizer.CenterAtOrigin(workingScene);
        }

        var sceneBuilder = new SceneBuilder(workingScene.SceneName);
        JsonObject sceneExtras = BuildNodeExtrasJson(workingScene.RootExtras);
        ValidateBlenderSafeExtras(sceneExtras);
        sceneBuilder.Extras = sceneExtras;

        MaterialBuilder[] materials = BuildMaterials(workingScene.Materials);
        MaterialBuilder fallbackMaterial = new MaterialBuilder("inspect_export_default")
            .WithMetallicRoughnessShader()
            .WithAlpha(ToolkitAlphaMode.OPAQUE)
            .WithBaseColor(Vector4.One)
            .WithMetallicRoughness(0f, 0.8f);

        // Root node is always normalized to identity TRS per Phase 1 contract and always carries root extras
        NodeBuilder rootNodeBuilder = CreateNodeBuilder(
            workingScene.RootNode,
            parent: null,
            forceIdentityTransform: true,
            fallbackExtras: workingScene.RootExtras);
        AttachNodeAndChildren(
            sceneBuilder,
            workingScene.RootNode,
            rootNodeBuilder,
            materials,
            fallbackMaterial,
            options.VertexColors);

        var gltfSettings = SceneBuilderSchema2Settings.Default;
        gltfSettings.AllowArmatureDuplicatedNames = true;
        ModelRoot model = sceneBuilder.ToGltf2(gltfSettings);
        model.Asset.Generator = "InspectExport";
        model.Asset.Extras = null; // Never emit asset.extras (dropped by Blender)

        using var ms = new MemoryStream();
        model.WriteGLB(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Validates that a JSON extras tree contains only Blender IDPropertyGroup-safe values
    /// (no nulls, no mixed-type arrays, and no arrays of objects/arrays).
    /// </summary>
    public static void ValidateBlenderSafeExtras(JsonNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        ValidateNodeRecursive(node, path: "$");
    }

    private static void ValidateNodeRecursive(JsonNode node, string path)
    {
        if (node is JsonObject obj)
        {
            foreach (KeyValuePair<string, JsonNode?> kvp in obj)
            {
                if (kvp.Value is null)
                {
                    throw new InvalidOperationException(
                        $"Null JSON value at '{path}.{kvp.Key}' is not safe for Blender IDPropertyGroup extras.");
                }
                ValidateNodeRecursive(kvp.Value, $"{path}.{kvp.Key}");
            }
            return;
        }

        if (node is JsonArray arr)
        {
            string? expectedKind = null;
            for (int i = 0; i < arr.Count; i++)
            {
                JsonNode? elem = arr[i];
                if (elem is null)
                {
                    throw new InvalidOperationException(
                        $"Null array element at '{path}[{i}]' is not safe for Blender IDPropertyGroup extras.");
                }

                if (elem is JsonObject or JsonArray)
                {
                    throw new InvalidOperationException(
                        $"Nested container at '{path}[{i}]' is not safe for Blender IDPropertyGroup arrays.");
                }

                JsonValueKind kind = elem.GetValueKind();
                string normalizedKind = kind switch
                {
                    JsonValueKind.True or JsonValueKind.False => "bool",
                    JsonValueKind.Number => "number",
                    JsonValueKind.String => "string",
                    _ => kind.ToString(),
                };

                if (expectedKind is null)
                {
                    expectedKind = normalizedKind;
                }
                else if (expectedKind != normalizedKind)
                {
                    throw new InvalidOperationException(
                        $"Mixed-type JSON array at '{path}' (expected '{expectedKind}', found '{normalizedKind}' at index {i}) corrupts Blender IDPropertyGroup.");
                }
            }
        }
    }

    private static MaterialBuilder[] BuildMaterials(IReadOnlyList<ExportMaterialDescriptor> descriptors)
    {
        var result = new MaterialBuilder[descriptors.Count];
        for (int i = 0; i < descriptors.Count; i++)
        {
            ExportMaterialDescriptor desc = descriptors[i];
            TextureUvTransform? uvTransform = desc.TextureTransform is TextureUvTransform tf && !tf.IsIdentity
                ? tf
                : null;

            MaterialBuilder mat = new MaterialBuilder(desc.Name);
            if (desc.IsUnlit)
            {
                mat.WithUnlitShader();
            }
            else
            {
                mat.WithMetallicRoughnessShader();
            }

            mat.WithAlpha(MapAlphaMode(desc.AlphaMode), desc.AlphaCutoff)
                .WithDoubleSide(desc.DoubleSided);

            Vector4 baseColorFactor = desc.BaseColorFactor ?? Vector4.One;
            if (desc.BaseColorPng is not null)
            {
                mat.WithBaseColor(ImageBuilder.From(new MemoryImage(desc.BaseColorPng), $"{desc.Name}_baseColor"), baseColorFactor);
                ApplyTextureTransform(mat, KnownChannel.BaseColor, uvTransform);
            }
            else
            {
                mat.WithBaseColor(baseColorFactor);
            }

            if (!desc.IsUnlit)
            {
                if (desc.MetallicRoughnessPng is not null)
                {
                    mat.WithMetallicRoughness(
                        ImageBuilder.From(new MemoryImage(desc.MetallicRoughnessPng), $"{desc.Name}_metallicRoughness"),
                        desc.MetallicFactor,
                        desc.RoughnessFactor);
                    ApplyTextureTransform(mat, KnownChannel.MetallicRoughness, uvTransform);
                }
                else
                {
                    mat.WithMetallicRoughness(desc.MetallicFactor, desc.RoughnessFactor);
                }

                if (desc.NormalPng is not null)
                {
                    float normalScale = float.IsFinite(desc.NormalScale) && desc.NormalScale >= 0f ? desc.NormalScale : 1f;
                    mat.WithNormal(ImageBuilder.From(new MemoryImage(desc.NormalPng), $"{desc.Name}_normal"), normalScale);
                    ApplyTextureTransform(mat, KnownChannel.Normal, uvTransform);
                }

                float emissiveStrength = float.IsFinite(desc.EmissiveStrength) && desc.EmissiveStrength > 0f
                    ? desc.EmissiveStrength
                    : 1f;

                if (desc.EmissivePng is not null)
                {
                    Vector3 emissiveFactor = desc.EmissiveFactor ?? Vector3.One;
                    if (emissiveFactor != Vector3.Zero)
                    {
                        mat.WithEmissive(
                            ImageBuilder.From(new MemoryImage(desc.EmissivePng), $"{desc.Name}_emissive"),
                            emissiveFactor,
                            emissiveStrength);
                        ApplyTextureTransform(mat, KnownChannel.Emissive, uvTransform);
                    }
                }
                else if (desc.EmissiveFactor is Vector3 emissiveFactor && emissiveFactor != Vector3.Zero)
                {
                    mat.WithEmissive(emissiveFactor, emissiveStrength);
                }

                if (desc.SpecularFactor is float specFactor && float.IsFinite(specFactor))
                {
                    mat.WithSpecularFactor(null, Math.Clamp(specFactor, 0f, 1f));
                }

                if (desc.SpecularColorFactor is Vector3 specColor)
                {
                    var clampedSpecColor = new Vector3(
                        float.IsFinite(specColor.X) ? Math.Clamp(specColor.X, 0f, 1f) : 1f,
                        float.IsFinite(specColor.Y) ? Math.Clamp(specColor.Y, 0f, 1f) : 1f,
                        float.IsFinite(specColor.Z) ? Math.Clamp(specColor.Z, 0f, 1f) : 1f);
                    mat.WithSpecularColor(null, clampedSpecColor);
                }

                if (desc.TransmissionFactor is float transmission && float.IsFinite(transmission) && transmission > 0f)
                {
                    mat.WithTransmission(null, Math.Clamp(transmission, 0f, 1f));
                }

                if (desc.IndexOfRefraction is float ior && float.IsFinite(ior) && ior >= 1f)
                {
                    mat.IndexOfRefraction = ior;
                }
            }

            if (desc.Extras is not null)
            {
                JsonObject matExtras = BuildMaterialExtrasJson(desc.Extras);
                ValidateBlenderSafeExtras(matExtras);
                mat.Extras = matExtras;
            }

            result[i] = mat;
        }

        return result;
    }

    private static void ApplyTextureTransform(MaterialBuilder mat, KnownChannel channel, TextureUvTransform? uvTransform)
    {
        if (uvTransform is not TextureUvTransform tf)
        {
            return;
        }

        ChannelBuilder? ch = mat.GetChannel(channel);
        ch?.Texture?.WithTransform(tf.ToGltfOffset(), tf.ToGltfScale());
    }

    private static ToolkitAlphaMode MapAlphaMode(MaterialAlphaMode mode) => mode switch
    {
        MaterialAlphaMode.Opaque => ToolkitAlphaMode.OPAQUE,
        MaterialAlphaMode.Mask => ToolkitAlphaMode.MASK,
        MaterialAlphaMode.Blend => ToolkitAlphaMode.BLEND,
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported alpha mode."),
    };

    private static NodeBuilder CreateNodeBuilder(
        ExportNodeDescriptor descriptor,
        NodeBuilder? parent,
        bool forceIdentityTransform,
        InspectExportNodeExtras? fallbackExtras = null)
    {
        NodeBuilder node = parent is null ? new NodeBuilder(descriptor.Name) : parent.CreateNode(descriptor.Name);

        LocalTransform gltfTransform = forceIdentityTransform
            ? LocalTransform.Identity
            : CoordTransform.MirrorTransform(descriptor.UnityLocalTransform);

        node.LocalTransform = new AffineTransform(
            gltfTransform.Scale,
            gltfTransform.Rotation,
            gltfTransform.Translation);

        InspectExportNodeExtras? nodeExtras = descriptor.Extras ?? fallbackExtras;
        if (nodeExtras is not null)
        {
            JsonObject extras = BuildNodeExtrasJson(nodeExtras);
            ValidateBlenderSafeExtras(extras);
            node.Extras = extras;
        }

        return node;
    }

    private static void AttachNodeAndChildren(
        SceneBuilder sceneBuilder,
        ExportNodeDescriptor descriptor,
        NodeBuilder nodeBuilder,
        MaterialBuilder[] materials,
        MaterialBuilder fallbackMaterial,
        VertexColorMode vertexColorMode)
    {
        if (descriptor.Mesh is not null)
        {
            IMeshBuilder<MaterialBuilder> mesh = BuildMesh(descriptor.Mesh, materials, fallbackMaterial, vertexColorMode);
            sceneBuilder.AddRigidMesh(mesh, nodeBuilder);
        }
        else
        {
            sceneBuilder.AddNode(nodeBuilder);
        }

        if (descriptor.Children is null)
        {
            return;
        }

        foreach (ExportNodeDescriptor childDesc in descriptor.Children)
        {
            NodeBuilder childBuilder = CreateNodeBuilder(childDesc, parent: nodeBuilder, forceIdentityTransform: false);
            AttachNodeAndChildren(sceneBuilder, childDesc, childBuilder, materials, fallbackMaterial, vertexColorMode);
        }
    }

    private static IMeshBuilder<MaterialBuilder> BuildMesh(
        ExportMeshDescriptor meshDesc,
        MaterialBuilder[] materials,
        MaterialBuilder fallbackMaterial,
        VertexColorMode vertexColorMode)
    {
        DecodedMeshData geo = meshDesc.Geometry;
        bool hasUv1 = geo.Uv1 is not null;
        bool hasColor = ShouldIncludeVertexColors(geo.Colors, vertexColorMode);

        if (hasColor && hasUv1)
        {
            return BuildMeshTyped(meshDesc, materials, fallbackMaterial, (i, g) =>
                new VertexColor1Texture2(
                    ClampColor(g.Colors![i]),
                    GetFlippedUv(g.Uv0, i),
                    GetFlippedUv(g.Uv1, i)));
        }

        if (hasColor)
        {
            return BuildMeshTyped(meshDesc, materials, fallbackMaterial, (i, g) =>
                new VertexColor1Texture1(
                    ClampColor(g.Colors![i]),
                    GetFlippedUv(g.Uv0, i)));
        }

        if (hasUv1)
        {
            return BuildMeshTyped(meshDesc, materials, fallbackMaterial, (i, g) =>
                new VertexTexture2(
                    GetFlippedUv(g.Uv0, i),
                    GetFlippedUv(g.Uv1, i)));
        }

        return BuildMeshTyped(meshDesc, materials, fallbackMaterial, (i, g) =>
            new VertexTexture1(GetFlippedUv(g.Uv0, i)));
    }

    private static MeshBuilder<VertexPositionNormal, TMaterial, VertexEmpty> BuildMeshTyped<TMaterial>(
        ExportMeshDescriptor meshDesc,
        MaterialBuilder[] materials,
        MaterialBuilder fallbackMaterial,
        Func<int, DecodedMeshData, TMaterial> materialVertexFactory)
        where TMaterial : struct, IVertexMaterial
    {
        DecodedMeshData geo = meshDesc.Geometry;
        var mesh = new MeshBuilder<VertexPositionNormal, TMaterial, VertexEmpty>(meshDesc.Name);

        var positions = new Vector3[geo.Positions.Length];
        for (int i = 0; i < geo.Positions.Length; i++)
        {
            positions[i] = CoordTransform.MirrorPosition(geo.Positions[i]);
        }

        Vector3[]? normals = null;
        if (geo.Normals is not null)
        {
            normals = new Vector3[geo.Normals.Length];
            for (int i = 0; i < geo.Normals.Length; i++)
            {
                Vector3 mirrored = CoordTransform.MirrorNormal(geo.Normals[i]);
                normals[i] = mirrored.LengthSquared() > 1e-12f ? Vector3.Normalize(mirrored) : Vector3.UnitY;
            }
        }

        foreach (SubMeshIndices subMesh in geo.SubMeshes)
        {
            MaterialBuilder mat = (subMesh.MaterialIndex >= 0 && subMesh.MaterialIndex < materials.Length)
                ? materials[subMesh.MaterialIndex]
                : fallbackMaterial;

            PrimitiveBuilder<MaterialBuilder, VertexPositionNormal, TMaterial, VertexEmpty> prim = mesh.UsePrimitive(mat);

            int[] idx = subMesh.Indices;
            if (idx.Length % 3 != 0)
            {
                throw new ArgumentException($"Submesh indices length ({idx.Length}) must be a multiple of 3.");
            }

            for (int t = 0; t < idx.Length; t += 3)
            {
                // Flip triangle winding (i0, i1, i2) -> (i0, i2, i1) to match mirror-X handedness change
                var (i0, i1, i2) = CoordTransform.FlipTriangleWinding(idx[t], idx[t + 1], idx[t + 2]);

                Vector3 p0 = positions[i0];
                Vector3 p1 = positions[i1];
                Vector3 p2 = positions[i2];

                Vector3 n0, n1, n2;
                if (normals is not null)
                {
                    n0 = normals[i0];
                    n1 = normals[i1];
                    n2 = normals[i2];
                }
                else
                {
                    Vector3 faceNormal = Vector3.Cross(p1 - p0, p2 - p0);
                    faceNormal = faceNormal.LengthSquared() > 1e-12f ? Vector3.Normalize(faceNormal) : Vector3.UnitY;
                    n0 = n1 = n2 = faceNormal;
                }

                var v0 = new VertexBuilder<VertexPositionNormal, TMaterial, VertexEmpty>(
                    new VertexPositionNormal(p0, n0), materialVertexFactory(i0, geo));
                var v1 = new VertexBuilder<VertexPositionNormal, TMaterial, VertexEmpty>(
                    new VertexPositionNormal(p1, n1), materialVertexFactory(i1, geo));
                var v2 = new VertexBuilder<VertexPositionNormal, TMaterial, VertexEmpty>(
                    new VertexPositionNormal(p2, n2), materialVertexFactory(i2, geo));

                prim.AddTriangle(v0, v1, v2);
            }
        }

        return mesh;
    }

    private static Vector2 GetFlippedUv(Vector2[]? uvs, int index)
    {
        if (uvs is null)
        {
            return Vector2.Zero;
        }

        Vector2 uv = CoordTransform.FlipUv(uvs[index]);
        return new Vector2(float.IsFinite(uv.X) ? uv.X : 0f, float.IsFinite(uv.Y) ? uv.Y : 0f);
    }

    internal static bool ShouldIncludeVertexColors(Vector4[]? colors, VertexColorMode mode)
    {
        if (colors is null || colors.Length == 0)
        {
            return false;
        }

        if (mode == VertexColorMode.Preserve)
        {
            return true;
        }

        if (mode == VertexColorMode.StripAll)
        {
            return false;
        }

        // StripUniformBlack: strip only when every vertex color RGB is near-black (<= 0.01),
        // e.g. Howa Type 20 black vertex color streams that otherwise crush albedo to black in Blender.
        const float BlackThreshold = 0.01f;
        for (int i = 0; i < colors.Length; i++)
        {
            Vector4 c = colors[i];
            if ((float.IsFinite(c.X) && c.X > BlackThreshold)
                || (float.IsFinite(c.Y) && c.Y > BlackThreshold)
                || (float.IsFinite(c.Z) && c.Z > BlackThreshold))
            {
                return true;
            }
        }

        return false;
    }

    private static Vector4 ClampColor(Vector4 c) => new(
        float.IsFinite(c.X) ? Math.Clamp(c.X, 0f, 1f) : 1f,
        float.IsFinite(c.Y) ? Math.Clamp(c.Y, 0f, 1f) : 1f,
        float.IsFinite(c.Z) ? Math.Clamp(c.Z, 0f, 1f) : 1f,
        float.IsFinite(c.W) ? Math.Clamp(c.W, 0f, 1f) : 1f);

    private static JsonObject BuildNodeExtrasJson(InspectExportNodeExtras extras)
    {
        var inner = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["coordSystem"] = CoordinateSystemId,
            ["templateId"] = extras.TemplateId,
            ["itemId"] = extras.ItemId,
            ["slotId"] = extras.SlotId,
            ["slotPath"] = extras.SlotPath,
            ["occupied"] = extras.Occupied,
            ["sourceRenderer"] = extras.SourceRenderer,
        };

        if (extras.ChildSlots is not null && extras.ChildSlots.Count > 0)
        {
            var slots = new JsonArray();
            foreach (string slot in extras.ChildSlots)
            {
                slots.Add(slot);
            }
            inner["childSlots"] = slots;
        }

        if (extras.OriginOffset is not null && extras.OriginOffset.Count == 3)
        {
            var offsetArr = new JsonArray();
            for (int i = 0; i < 3; i++)
            {
                float v = extras.OriginOffset[i];
                offsetArr.Add(float.IsFinite(v) ? v : 0f);
            }
            inner["originOffset"] = offsetArr;
        }

        return new JsonObject { ["inspectExport"] = inner };
    }

    private static JsonObject BuildMaterialExtrasJson(InspectExportMaterialExtras extras)
    {
        if (extras.FloatPropertyNames.Count != extras.FloatPropertyValues.Count)
        {
            throw new ArgumentException(
                $"Material '{extras.ShaderName}' FloatPropertyNames count ({extras.FloatPropertyNames.Count}) " +
                $"must match FloatPropertyValues count ({extras.FloatPropertyValues.Count}).");
        }

        var inner = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["shaderName"] = extras.ShaderName,
            ["renderQueue"] = extras.RenderQueue,
        };

        if (extras.TexturePropertyNames.Count > 0)
        {
            var texProps = new JsonArray();
            foreach (string name in extras.TexturePropertyNames)
            {
                texProps.Add(name);
            }
            inner["textureProperties"] = texProps;
        }

        if (extras.FloatPropertyNames.Count > 0)
        {
            var floatNames = new JsonArray();
            foreach (string name in extras.FloatPropertyNames)
            {
                floatNames.Add(name);
            }
            inner["floatPropertyNames"] = floatNames;
        }

        if (extras.FloatPropertyValues.Count > 0)
        {
            var floatValues = new JsonArray();
            foreach (double value in extras.FloatPropertyValues)
            {
                floatValues.Add(value);
            }
            inner["floatPropertyValues"] = floatValues;
        }

        return new JsonObject { ["inspectExport"] = inner };
    }
}
