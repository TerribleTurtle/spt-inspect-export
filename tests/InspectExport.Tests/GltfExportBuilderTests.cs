using System.Numerics;
using System.Text.Json.Nodes;
using InspectExport.Core;
using SharpGLTF.Schema2;
using Xunit;

namespace InspectExport.Tests;

public sealed class GltfExportBuilderTests
{
    private const float Tolerance = 1e-4f;

    [Fact]
    public void BuildGlb_NormalizesRootPreservesEmptySocketsWiresPbrAndValidatesExtrasContract()
    {
        ExportSceneDescriptor scene = CreateSyntheticWeaponScene();

        byte[] glbBytes = GltfExportBuilder.BuildGlb(scene);
        Assert.True(glbBytes.Length > 0);

        // Optionally emit fixture for headless Blender verification when requested by test harness
        string? outputPath = Environment.GetEnvironmentVariable("INSPECT_EXPORT_WRITE_TEST_GLB");
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllBytes(outputPath, glbBytes);
        }

        using var ms = new MemoryStream(glbBytes);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        // Never write asset.extras (Blender drops it)
        Assert.Null(model.Asset.Extras);

        // Scene extras carry root inspectExport metadata
        Scene gltfScene = Assert.Single(model.LogicalScenes);
        AssertInspectExportExtras(gltfScene.Extras, expectedSlotId: "", expectedOccupied: true);

        // Root node normalized to identity transform despite non-identity Unity input transform
        Node rootNode = Assert.Single(gltfScene.VisualChildren);
        Assert.Equal("weapon_ak74n_root", rootNode.Name);
        Assert.Equal(Vector3.Zero, rootNode.LocalTransform.Translation);
        Assert.Equal(Quaternion.Identity, rootNode.LocalTransform.Rotation);
        Assert.Equal(Vector3.One, rootNode.LocalTransform.Scale);
        AssertInspectExportExtras(rootNode.Extras, expectedSlotId: "", expectedOccupied: true);

        // Verify occupied mod_barrel, grandchild mod_muzzle, and empty mod_scope socket are all preserved
        Node barrelNode = Assert.Single(rootNode.VisualChildren, n => n.Name == "mod_barrel");
        Node scopeSocket = Assert.Single(rootNode.VisualChildren, n => n.Name == "mod_scope");
        Node muzzleNode = Assert.Single(barrelNode.VisualChildren, n => n.Name == "mod_muzzle");

        Assert.NotNull(barrelNode.Mesh);
        Assert.Null(scopeSocket.Mesh);
        Assert.NotNull(muzzleNode.Mesh);

        // Verify exact S*M*S transform on mod_scope empty socket
        LocalTransform expectedScopeGltf = CoordTransform.MirrorTransform(SyntheticScopeUnityTransform);
        AssertVectorsClose(expectedScopeGltf.Translation, scopeSocket.LocalTransform.Translation, Tolerance);
        AssertQuaternionsClose(expectedScopeGltf.Rotation, scopeSocket.LocalTransform.Rotation, Tolerance);
        AssertVectorsClose(expectedScopeGltf.Scale, scopeSocket.LocalTransform.Scale, Tolerance);

        // Verify extras on occupied and empty sockets
        AssertInspectExportExtras(barrelNode.Extras, expectedSlotId: "mod_barrel", expectedOccupied: true);
        AssertInspectExportExtras(scopeSocket.Extras, expectedSlotId: "mod_scope", expectedOccupied: false);
        AssertInspectExportExtras(muzzleNode.Extras, expectedSlotId: "mod_muzzle", expectedOccupied: true);

        // Verify materials: opaque weapon material (default AlphaMode.OPAQUE) + blend optic glass
        Material weaponMat = Assert.Single(model.LogicalMaterials, m => m.Name == "ak74n_receiver_mat");
        Assert.Equal(AlphaMode.OPAQUE, weaponMat.Alpha);
        Assert.NotNull(weaponMat.FindChannel("BaseColor")?.Texture);
        Assert.NotNull(weaponMat.FindChannel("MetallicRoughness")?.Texture);
        Assert.NotNull(weaponMat.FindChannel("Normal")?.Texture);
        Assert.NotNull(weaponMat.Extras);
        JsonObject matExtra = Assert.IsType<JsonObject>(weaponMat.Extras["inspectExport"]);
        Assert.Equal("p0/Reflective/Bumped Specular SMap", matExtra["shaderName"]!.GetValue<string>());

        Material glassMat = Assert.Single(model.LogicalMaterials, m => m.Name == "optic_glass_mat");
        Assert.Equal(AlphaMode.BLEND, glassMat.Alpha);

        // Verify UV flip, mirror-X positions, and flipped winding on root receiver mesh
        Assert.NotNull(rootNode.Mesh);
        MeshPrimitive prim = Assert.Single(rootNode.Mesh.Primitives);
        IList<Vector3> positions = prim.GetVertexAccessor("POSITION").AsVector3Array();
        IList<Vector3> normals = prim.GetVertexAccessor("NORMAL").AsVector3Array();
        IList<Vector2> uvs = prim.GetVertexAccessor("TEXCOORD_0").AsVector2Array();
        IList<uint> indices = prim.GetIndexAccessor().AsIndicesArray();

        Assert.Equal(4, positions.Count);
        Assert.Equal(6, indices.Count);
        // Unity receiver quad has X in [0, +0.25]; mirrored glTF positions must have X in [-0.25, 0]
        Assert.Contains(positions, p => MathF.Abs(p.X - (-0.25f)) < Tolerance);
        Assert.All(positions, p => Assert.InRange(p.X, -0.25f - Tolerance, Tolerance));
        // Unity UV V in {0.2, 0.85} must be flipped to {0.8, 0.15} in glTF
        Assert.Contains(uvs, uv => MathF.Abs(uv.X - 0.1f) < Tolerance && MathF.Abs(uv.Y - 0.8f) < Tolerance);
        Assert.Contains(uvs, uv => MathF.Abs(uv.X - 0.9f) < Tolerance && MathF.Abs(uv.Y - 0.15f) < Tolerance);
        // Verify flipped winding produces outward-facing cross products aligned with mirrored normals
        for (int t = 0; t < indices.Count; t += 3)
        {
            Vector3 p0 = positions[(int)indices[t]];
            Vector3 p1 = positions[(int)indices[t + 1]];
            Vector3 p2 = positions[(int)indices[t + 2]];
            Vector3 faceNormal = Vector3.Cross(p1 - p0, p2 - p0);
            Assert.True(Vector3.Dot(faceNormal, normals[(int)indices[t]]) > 0f);
        }
    }

    [Fact]
    public void ValidateHomogeneousJson_RejectsMixedTypeArrays()
    {
        var mixed = new JsonObject
        {
            ["inspectExport"] = new JsonObject
            {
                ["badArray"] = new JsonArray(1, "two"),
            },
        };

        Assert.Throws<InvalidOperationException>(() => GltfExportBuilder.ValidateBlenderSafeExtras(mixed));
    }

    [Fact]
    public void ValidateHomogeneousJson_RejectsNullValuesAndNestedContainersInArrays()
    {
        var withNull = new JsonObject { ["bad"] = null };
        Assert.Throws<InvalidOperationException>(() => GltfExportBuilder.ValidateBlenderSafeExtras(withNull));

        var nestedArr = new JsonObject { ["bad"] = new JsonArray(new JsonObject { ["k"] = 1 }) };
        Assert.Throws<InvalidOperationException>(() => GltfExportBuilder.ValidateBlenderSafeExtras(nestedArr));
    }

    [Fact]
    public void BuildGlb_AllowsThreeOrMoreDuplicateModSocketNamesAcrossHierarchy()
    {
        var rootExtras = new InspectExportNodeExtras("tpl_root", "id_root", "root", "root", true, "None");
        ExportNodeDescriptor MakeSocket(string slotPath, ExportNodeDescriptor? child = null) =>
            new(
                Name: "mod_muzzle",
                UnityLocalTransform: LocalTransform.Identity,
                Mesh: null,
                Extras: new InspectExportNodeExtras("", "", "mod_muzzle", slotPath, child is not null, "None"),
                Children: child is not null ? [child] : null);

        var nestedMuzzle3 = MakeSocket("root/mod_muzzle/mod_muzzle/mod_muzzle");
        var nestedMuzzle2 = MakeSocket("root/mod_muzzle/mod_muzzle", nestedMuzzle3);
        var nestedMuzzle1 = MakeSocket("root/mod_muzzle", nestedMuzzle2);

        var scene = new ExportSceneDescriptor(
            "duplicate_sockets",
            new ExportNodeDescriptor("weapon_root", LocalTransform.Identity, null, rootExtras, [nestedMuzzle1]),
            [],
            rootExtras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        Assert.True(glb.Length > 100);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);
        Assert.Equal(3, model.LogicalNodes.Count(n => n.Name == "mod_muzzle"));
    }

    [Fact]
    public void BuildGlb_HandlesNullNormalsUv1AndVertexColors_AndRejectsMismatchedMaterialFloatArrays()
    {
        var geo = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Normals: null,
            Uv0: [new(0, 0), new(1, 0), new(0, 1)],
            Uv1: [new(0.2f, 0.3f), new(0.8f, 0.3f), new(0.2f, 0.9f)],
            Colors: [new(1, 0, 0, 1), new(0, 1, 0, 1), new(0, 0, 1, 1)],
            SubMeshes: [new(0, [0, 1, 2])]);

        var extras = new InspectExportNodeExtras("tpl", "itm", "", "", true, "MeshRenderer");
        var scene = new ExportSceneDescriptor(
            "color_uv2_scene",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("mesh", geo), extras),
            [new ExportMaterialDescriptor("mat")],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);
        MeshPrimitive prim = Assert.Single(model.LogicalMeshes[0].Primitives);
        Assert.NotNull(prim.GetVertexAccessor("NORMAL"));
        Assert.NotNull(prim.GetVertexAccessor("TEXCOORD_0"));
        Assert.NotNull(prim.GetVertexAccessor("TEXCOORD_1"));
        Assert.NotNull(prim.GetVertexAccessor("COLOR_0"));

        var badMatScene = scene with
        {
            Materials =
            [
                new ExportMaterialDescriptor(
                    "bad_mat",
                    Extras: new InspectExportMaterialExtras("Shader", 2000, [], ["_A", "_B"], [1.0])),
            ],
        };
        Assert.Throws<ArgumentException>(() => GltfExportBuilder.BuildGlb(badMatScene));
    }

    [Fact]
    public void BuildGlb_BlenderReady_StripsVertexColorsSoBlackVertexColorsDoNotCrushAlbedo()
    {
        var geo = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(0, 1)],
            Uv1: [new(0.2f, 0.3f), new(0.8f, 0.3f), new(0.2f, 0.9f)],
            Colors: [new(0, 0, 0, 1), new(0, 0, 0, 1), new(0, 0, 0, 1)],
            SubMeshes: [new(0, [0, 1, 2])]);

        var extras = new InspectExportNodeExtras("tpl", "itm", "", "", true, "MeshRenderer");
        var scene = new ExportSceneDescriptor(
            "howa_type20_black_vcolor",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("reciever_type20", geo), extras),
            [new ExportMaterialDescriptor("reciever_mat")],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.BlenderReady);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);
        MeshPrimitive prim = Assert.Single(model.LogicalMeshes[0].Primitives);
        Assert.NotNull(prim.GetVertexAccessor("TEXCOORD_0"));
        Assert.NotNull(prim.GetVertexAccessor("TEXCOORD_1"));
        Assert.Null(prim.GetVertexAccessor("COLOR_0"));
    }

    [Fact]
    public void BuildGlb_WiresKhrMaterialsSpecularTransmissionAndIor()
    {
        var geo = CreateUnitQuadMesh(materialIndex: 0, size: 0.2f);
        var geoGlass = CreateUnitQuadMesh(materialIndex: 1, size: 0.1f);
        var extras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "MeshRenderer");

        var weaponMat = new ExportMaterialDescriptor(
            Name: "eft_polymer_mat",
            AlphaMode: MaterialAlphaMode.Opaque,
            MetallicFactor: 0f,
            RoughnessFactor: 0.62f,
            SpecularFactor: 0.45f,
            SpecularColorFactor: new Vector3(0.75f, 0.72f, 0.70f));

        var glassMat = new ExportMaterialDescriptor(
            Name: "eft_optic_lens_mat",
            AlphaMode: MaterialAlphaMode.Blend,
            BaseColorFactor: new Vector4(0.9f, 0.95f, 1f, 0.15f),
            MetallicFactor: 0f,
            RoughnessFactor: 0.05f,
            SpecularFactor: 0.8f,
            SpecularColorFactor: new Vector3(0.9f, 0.95f, 1f),
            TransmissionFactor: 0.92f,
            IndexOfRefraction: 1.52f);

        var glassChild = new ExportNodeDescriptor(
            "optic_lens",
            LocalTransform.Identity,
            new ExportMeshDescriptor("lens_mesh", geoGlass),
            extras);

        var scene = new ExportSceneDescriptor(
            "pbr_extensions_test",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("body_mesh", geo), extras, [glassChild]),
            [weaponMat, glassMat],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        Assert.Contains("KHR_materials_specular", model.ExtensionsUsed);
        Assert.Contains("KHR_materials_transmission", model.ExtensionsUsed);
        Assert.Contains("KHR_materials_ior", model.ExtensionsUsed);

        Material mat0 = Assert.Single(model.LogicalMaterials, m => m.Name == "eft_polymer_mat");
        MaterialChannel? specFactorCh = mat0.FindChannel("SpecularFactor");
        MaterialChannel? specColorCh = mat0.FindChannel("SpecularColor");
        Assert.NotNull(specFactorCh);
        Assert.NotNull(specColorCh);
        Assert.InRange(MathF.Abs(specFactorCh.Value.GetFactor("SpecularFactor") - 0.45f), 0f, 1e-4f);
        AssertVectorsClose(new Vector3(0.75f, 0.72f, 0.70f), new Vector3(specColorCh.Value.Color.X, specColorCh.Value.Color.Y, specColorCh.Value.Color.Z), 1e-4f);

        Material mat1 = Assert.Single(model.LogicalMaterials, m => m.Name == "eft_optic_lens_mat");
        MaterialChannel? transCh = mat1.FindChannel("Transmission");
        Assert.NotNull(transCh);
        Assert.InRange(MathF.Abs(transCh.Value.GetFactor("TransmissionFactor") - 0.92f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(mat1.IndexOfRefraction - 1.52f), 0f, 1e-4f);
    }

    [Fact]
    public void BuildGlb_BlenderReady_FlattensWrappersCentersAabbAndPreservesPairwiseModSocketTransforms()
    {
        var rootExtras = new InspectExportNodeExtras("tpl_g3", "id_g3", "root", "root", true, "None", ["mod_reciever", "mod_magazine", "mod_stock"]);

        // 8x8 synthetic textures encoded as lossless RGB24 PNGs
        var albedoRaw = new byte[8 * 8 * 4];
        var bumpRaw = new byte[8 * 8 * 4];
        var specRaw = new byte[8 * 8 * 4];
        for (int i = 0; i < 64; i++)
        {
            int o = i * 4;
            albedoRaw[o + 0] = 95;
            albedoRaw[o + 1] = 100;
            albedoRaw[o + 2] = 108;
            albedoRaw[o + 3] = 150;
            // BC7-swizzled DXT5nm normal (R=254, G=128, B=128, A=140)
            bumpRaw[o + 0] = 254;
            bumpRaw[o + 1] = 128;
            bumpRaw[o + 2] = 128;
            bumpRaw[o + 3] = 140;
            // _SpecMap.r = 90 (gunmetal gloss)
            specRaw[o + 0] = 90;
            specRaw[o + 1] = 255;
            specRaw[o + 2] = 0;
            specRaw[o + 3] = 255;
        }
        var albedoImg = new RgbaImage(8, 8, albedoRaw);
        var bumpImg = new RgbaImage(8, 8, bumpRaw);
        var specImg = new RgbaImage(8, 8, specRaw);

        byte[] bcPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.FlipRowsVertical(albedoImg.Pixels, 8, 8), 8, 8);
        byte[] normPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.UnpackNormalMap(bumpImg, NormalMapEncoding.UnityAgOrRg, flipVertical: true), 8, 8);
        byte[] mrPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.PackFromEftSMap(specImg, specularness: 1.12f, flipVertical: true), 8, 8);

        var mat = new ExportMaterialDescriptor(
            Name: "g3_mat",
            AlphaMode: MaterialAlphaMode.Opaque,
            BaseColorFactor: new Vector4(0.8f, 0.8f, 0.8f, 1f),
            MetallicFactor: 1f,
            RoughnessFactor: 1f,
            BaseColorPng: bcPng,
            MetallicRoughnessPng: mrPng,
            NormalPng: normPng,
            SpecularFactor: TextureChannelPacker.ComputeEftSpecularFactor(150f / 255f, 1.0f, 1.1f),
            SpecularColorFactor: new Vector3(0.75f, 0.75f, 0.75f),
            Extras: new InspectExportMaterialExtras(
                ShaderName: "p0/Reflective/Bumped Specular SMap",
                RenderQueue: 2000,
                TexturePropertyNames: ["_MainTex", "_BumpMap", "_SpecMap"],
                FloatPropertyNames: ["_Specularness", "_Glossness"],
                FloatPropertyValues: [1.12, 1.0]));

        var glassMat = new ExportMaterialDescriptor(
            Name: "g3_optic_glass_mat",
            AlphaMode: MaterialAlphaMode.Blend,
            BaseColorFactor: new Vector4(0.85f, 0.92f, 1f, 0.15f),
            MetallicFactor: 0f,
            RoughnessFactor: 0.05f,
            SpecularFactor: 0.85f,
            SpecularColorFactor: new Vector3(0.9f, 0.95f, 1f),
            TransmissionFactor: 0.92f,
            IndexOfRefraction: 1.52f,
            Extras: new InspectExportMaterialExtras(
                ShaderName: "Custom/OpticGlass",
                RenderQueue: 3000,
                TexturePropertyNames: [],
                FloatPropertyNames: ["_Shininess"],
                FloatPropertyValues: [0.08]));

        var aimCamera = new ExportNodeDescriptor(
            "mod_aim_camera",
            new LocalTransform(new Vector3(0.0f, 0.013f, -0.244f), Quaternion.Identity, Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("", "", "mod_aim_camera", "root/mod_reciever/mod_sight_rear/mod_aim_camera", false, "None"));

        var sightRear = new ExportNodeDescriptor(
            "mod_sight_rear",
            new LocalTransform(new Vector3(0.0f, 0.143f, 0.095f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.12f, -0.05f, 0.03f)), Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl_sight", "id_sight", "mod_sight_rear", "root/mod_reciever/mod_sight_rear", true, "None", ["mod_aim_camera"]),
            Children:
            [
                new ExportNodeDescriptor(
                    "sight_rear_g3_drum",
                    LocalTransform.Identity,
                    Mesh: new ExportMeshDescriptor("sight_mesh", CreateUnitQuadMesh(1, 0.04f)),
                    Extras: new InspectExportNodeExtras("tpl_sight", "id_sight", "", "root/mod_reciever/mod_sight_rear", true, "MeshRenderer"),
                    Children: [aimCamera]),
            ]);

        var muzzle = new ExportNodeDescriptor(
            "mod_muzzle",
            new LocalTransform(new Vector3(0.0f, -0.545f, 0.054f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.2f, 0.1f, 0.35f)), Vector3.One),
            Mesh: new ExportMeshDescriptor("muzzle_mesh", CreateUnitQuadMesh(0, 0.08f)),
            Extras: new InspectExportNodeExtras("tpl_muz", "id_muz", "mod_muzzle", "root/mod_reciever/mod_muzzle", true, "MeshRenderer"));

        var receiver = new ExportNodeDescriptor(
            "mod_reciever",
            new LocalTransform(new Vector3(0.0f, -0.413f, -0.057f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.05f, 0.18f, -0.07f)), Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl_rec", "id_rec", "mod_reciever", "root/mod_reciever", true, "None", ["mod_muzzle", "mod_sight_rear"]),
            Children:
            [
                new ExportNodeDescriptor(
                    "reciever_g3_upper",
                    LocalTransform.Identity,
                    Mesh: new ExportMeshDescriptor("rec_mesh", CreateUnitQuadMesh(0, 0.3f)),
                    Extras: new InspectExportNodeExtras("tpl_rec", "id_rec", "", "root/mod_reciever", true, "MeshRenderer"),
                    Children: [muzzle, sightRear]),
            ]);

        var magazine = new ExportNodeDescriptor(
            "mod_magazine",
            new LocalTransform(new Vector3(0.0f, -0.498f, -0.015f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.0f, -0.1f, 0.0f)), Vector3.One),
            Mesh: new ExportMeshDescriptor("mag_mesh", CreateUnitQuadMesh(0, 0.15f)),
            Extras: new InspectExportNodeExtras("tpl_mag", "id_mag", "mod_magazine", "root/mod_magazine", true, "MeshRenderer"));

        // Wrap in Tarkov boilerplate hierarchy: _container -> _model.generated(Clone) -> Weapon_root -> Weapon_root_anim -> weapon
        var weaponWrapper = new ExportNodeDescriptor("weapon", LocalTransform.Identity, null, null, [receiver, magazine]);
        var animWrapper = new ExportNodeDescriptor("Weapon_root_anim", LocalTransform.Identity, null, null, [weaponWrapper]);
        var weaponRootWrapper = new ExportNodeDescriptor(
            "Weapon_root",
            new LocalTransform(new Vector3(-0.133f, -0.058f, -0.010f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.4f, -0.25f, 0.15f)), Vector3.One),
            null,
            null,
            [animWrapper]);
        var generatedWrapper = new ExportNodeDescriptor("weapon_hk_g3_model.generated(Clone)", LocalTransform.Identity, null, null, [weaponRootWrapper]);
        var containerRoot = new ExportNodeDescriptor("weapon_hk_g3_container", LocalTransform.Identity, null, rootExtras, [generatedWrapper]);

        var scene = new ExportSceneDescriptor("weapon_hk_g3", containerRoot, [mat, glassMat], rootExtras);

        byte[] rawGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.Default);
        byte[] readyGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.BlenderReady);

        string? benchGlbPath = Environment.GetEnvironmentVariable("INSPECT_EXPORT_WRITE_BENCH_GLB");
        if (!string.IsNullOrWhiteSpace(benchGlbPath))
        {
            string? dir = Path.GetDirectoryName(benchGlbPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(benchGlbPath, readyGlb);
        }

        string? benchBasePath = Environment.GetEnvironmentVariable("INSPECT_EXPORT_WRITE_BENCH_BASELINE_GLB");
        if (!string.IsNullOrWhiteSpace(benchBasePath))
        {
            string? dir = Path.GetDirectoryName(benchBasePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(benchBasePath, rawGlb);
        }

        using var msRaw = new MemoryStream(rawGlb);
        using var msReady = new MemoryStream(readyGlb);
        ModelRoot rawModel = ModelRoot.ReadGLB(msRaw);
        ModelRoot readyModel = ModelRoot.ReadGLB(msReady);

        // Root name stripped of _container and stays at identity TRS
        Node readyRoot = Assert.Single(readyModel.LogicalScenes[0].VisualChildren);
        Assert.Equal("weapon_hk_g3", readyRoot.Name);
        Assert.Equal(Vector3.Zero, readyRoot.LocalTransform.Translation);
        Assert.Equal(Quaternion.Identity, readyRoot.LocalTransform.Rotation);
        Assert.Equal(Vector3.One, readyRoot.LocalTransform.Scale);

        // Boilerplate wrappers collapsed (0 remain)
        string[] forbidden = ["weapon_hk_g3_model.generated(Clone)", "Weapon_root", "Weapon_root_anim", "weapon"];
        foreach (string wrapperName in forbidden)
        {
            Assert.DoesNotContain(readyModel.LogicalNodes, n => n.Name.Equals(wrapperName, StringComparison.OrdinalIgnoreCase));
        }

        // All mod_* sockets (occupied + empty) and part nodes preserved
        string[] expectedSockets = ["mod_reciever", "mod_magazine", "mod_muzzle", "mod_sight_rear", "mod_aim_camera"];
        foreach (string sock in expectedSockets)
        {
            Assert.Contains(readyModel.LogicalNodes, n => n.Name == sock);
        }
        Assert.Contains(readyModel.LogicalNodes, n => n.Name == "reciever_g3_upper");
        Assert.Contains(readyModel.LogicalNodes, n => n.Name == "sight_rear_g3_drum");

        // World-space AABB centered at (0, 0, 0) within 1e-5
        var minV = new Vector3(float.PositiveInfinity);
        var maxV = new Vector3(float.NegativeInfinity);
        foreach (Node node in readyModel.LogicalNodes)
        {
            if (node.Mesh is null) continue;
            Matrix4x4 world = node.WorldMatrix;
            foreach (MeshPrimitive prim in node.Mesh.Primitives)
            {
                foreach (Vector3 pos in prim.GetVertexAccessor("POSITION").AsVector3Array())
                {
                    Vector3 w = Vector3.Transform(pos, world);
                    minV = Vector3.Min(minV, w);
                    maxV = Vector3.Max(maxV, w);
                }
            }
        }
        Vector3 aabbCenter = (minV + maxV) * 0.5f;
        Assert.True(aabbCenter.Length() <= 1e-5f, $"Expected centered AABB within 1e-5, got {aabbCenter} (len={aabbCenter.Length()})");

        // Pairwise mod_* relative transform invariance <= 1e-6 across EVERY pair (A, B)
        TestHelpers.AssertPairwiseSocketInvariance(rawModel, readyModel, expectedSockets);
    }

    [Fact]
    public void BuildGlb_RespectsEmissiveFactorSuppressionAndNullDefault()
    {
        var geo = CreateUnitQuadMesh(materialIndex: 0, size: 0.1f);
        var geo2 = CreateUnitQuadMesh(materialIndex: 1, size: 0.1f);
        var extras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "MeshRenderer");

        byte[] emissivePng = TextureChannelPacker.EncodePngRgb24FromRgba(
            [255, 64, 32, 255],
            width: 1,
            height: 1);

        var suppressedMat = new ExportMaterialDescriptor(
            Name: "emissive_suppressed_mat",
            EmissivePng: emissivePng,
            EmissiveFactor: Vector3.Zero);

        var defaultOneMat = new ExportMaterialDescriptor(
            Name: "emissive_default_one_mat",
            EmissivePng: emissivePng,
            EmissiveFactor: null);

        var child = new ExportNodeDescriptor(
            "child_emissive",
            LocalTransform.Identity,
            new ExportMeshDescriptor("mesh2", geo2),
            extras);

        var scene = new ExportSceneDescriptor(
            "emissive_contract_test",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("mesh1", geo), extras, [child]),
            [suppressedMat, defaultOneMat],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        Material matSuppressed = Assert.Single(model.LogicalMaterials, m => m.Name == "emissive_suppressed_mat");
        MaterialChannel? suppressedCh = matSuppressed.FindChannel("Emissive");
        Assert.Null(suppressedCh?.Texture);
        if (suppressedCh is MaterialChannel sc)
        {
            Assert.Equal(Vector3.Zero, new Vector3(sc.Color.X, sc.Color.Y, sc.Color.Z));
        }

        Material matDefaultOne = Assert.Single(model.LogicalMaterials, m => m.Name == "emissive_default_one_mat");
        MaterialChannel? defaultCh = matDefaultOne.FindChannel("Emissive");
        Assert.NotNull(defaultCh);
        Assert.NotNull(defaultCh.Value.Texture);
        AssertVectorsClose(Vector3.One, new Vector3(defaultCh.Value.Color.X, defaultCh.Value.Color.Y, defaultCh.Value.Color.Z), Tolerance);
    }

    [Fact]
    public void BuildGlb_WiresAlphaMaskCutoffDoubleSidedAndOutOfRangeMaterialFallback()
    {
        var maskedGeo = CreateUnitQuadMesh(materialIndex: 0, size: 0.1f);
        var fallbackGeo = new DecodedMeshData(
            Positions: maskedGeo.Positions,
            Normals: maskedGeo.Normals,
            Uv0: maskedGeo.Uv0,
            Uv1: null,
            Colors: null,
            SubMeshes:
            [
                new SubMeshIndices(-1, [0, 1, 2]),
                new SubMeshIndices(99, [0, 2, 3]),
            ]);

        var extras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "MeshRenderer");
        var maskedMat = new ExportMaterialDescriptor(
            Name: "foliage_mask_mat",
            AlphaMode: MaterialAlphaMode.Mask,
            AlphaCutoff: 0.35f,
            DoubleSided: true);

        var child = new ExportNodeDescriptor(
            "fallback_part",
            LocalTransform.Identity,
            new ExportMeshDescriptor("fallback_mesh", fallbackGeo),
            extras);

        var scene = new ExportSceneDescriptor(
            "mask_and_fallback_test",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("masked_mesh", maskedGeo), extras, [child]),
            [maskedMat],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        Material mat = Assert.Single(model.LogicalMaterials, m => m.Name == "foliage_mask_mat");
        Assert.Equal(AlphaMode.MASK, mat.Alpha);
        Assert.InRange(MathF.Abs(mat.AlphaCutoff - 0.35f), 0f, Tolerance);
        Assert.True(mat.DoubleSided);

        Material fallback = Assert.Single(model.LogicalMaterials, m => m.Name == "inspect_export_default");
        Node fallbackNode = Assert.Single(model.LogicalNodes, n => n.Name == "fallback_part");
        Assert.NotNull(fallbackNode.Mesh);
        Assert.All(fallbackNode.Mesh.Primitives, p => Assert.Equal(fallback, p.Material));
    }

    [Fact]
    public void BuildGlb_ExportProfiles_BlenderStudioRecordsOriginOffsetAndKeepsNonBlackVertexColors_PreserveUnityLayoutKeepsPivotAndWrappers()
    {
        var nonBlackGeo = new DecodedMeshData(
            Positions: [new(1f, 2f, 3f), new(2f, 2f, 3f), new(1f, 3f, 3f)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(0, 1)],
            Uv1: null,
            Colors: [new(0.8f, 0.2f, 0.1f, 1f), new(0.1f, 0.9f, 0.2f, 1f), new(0.2f, 0.3f, 0.9f, 1f)],
            SubMeshes: [new(0, [0, 1, 2])]);

        var rootExtras = new InspectExportNodeExtras("tpl_optic", "id_optic", "root", "root", true, "None");
        var bodyNode = new ExportNodeDescriptor(
            "optic_body_LOD0",
            LocalTransform.Identity,
            new ExportMeshDescriptor("optic_body_LOD0", nonBlackGeo),
            new InspectExportNodeExtras("tpl_optic", "id_optic", "", "root", true, "MeshRenderer"));
        var wrapperNode = new ExportNodeDescriptor("Weapon_root", LocalTransform.Identity, null, null, [bodyNode]);
        var rootNode = new ExportNodeDescriptor("optic_container", LocalTransform.Identity, null, rootExtras, [wrapperNode]);
        var scene = new ExportSceneDescriptor("optic_profile_test", rootNode, [new ExportMaterialDescriptor("mat0")], rootExtras);

        // 1) BlenderStudio: flattens Weapon_root, centers AABB, records originOffset, preserves non-black COLOR_0
        byte[] studioGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.ForProfile(ExportProfile.BlenderStudio));
        using (var ms = new MemoryStream(studioGlb))
        {
            ModelRoot model = ModelRoot.ReadGLB(ms);
            Assert.DoesNotContain(model.LogicalNodes, n => n.Name == "Weapon_root");
            Node root = Assert.Single(model.LogicalScenes[0].VisualChildren);
            JsonObject ie = Assert.IsType<JsonObject>(root.Extras["inspectExport"]);
            JsonArray originOffset = Assert.IsType<JsonArray>(ie["originOffset"]);
            Assert.Equal(3, originOffset.Count);
            // Unity AABB center is (1.5, 2.5, 3.0) -> -center is (-1.5, -2.5, -3.0) -> MirrorPosition gives (+1.5, -2.5, -3.0)
            Assert.InRange(MathF.Abs((float)originOffset[0]!.GetValue<double>() - 1.5f), 0f, 1e-4f);
            Assert.InRange(MathF.Abs((float)originOffset[1]!.GetValue<double>() - (-2.5f)), 0f, 1e-4f);
            Assert.InRange(MathF.Abs((float)originOffset[2]!.GetValue<double>() - (-3.0f)), 0f, 1e-4f);

            MeshPrimitive prim = Assert.Single(model.LogicalMeshes[0].Primitives);
            Assert.NotNull(prim.GetVertexAccessor("COLOR_0"));
        }

        // 2) PreserveUnityLayout: keeps Weapon_root, preserves Unity (0,0,0) pivot (no originOffset), keeps vertex colors
        byte[] unityGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.ForProfile(ExportProfile.PreserveUnityLayout));
        using (var ms = new MemoryStream(unityGlb))
        {
            ModelRoot model = ModelRoot.ReadGLB(ms);
            Assert.Contains(model.LogicalNodes, n => n.Name == "Weapon_root");
            Node root = Assert.Single(model.LogicalScenes[0].VisualChildren);
            JsonObject ie = Assert.IsType<JsonObject>(root.Extras["inspectExport"]);
            Assert.Null(ie["originOffset"]);

            Node body = Assert.Single(model.LogicalNodes, n => n.Name == "optic_body_LOD0");
            IList<Vector3> positions = body.Mesh.Primitives[0].GetVertexAccessor("POSITION").AsVector3Array();
            // Original Unity vertex (1, 2, 3) mirrored without centering -> (-1, 2, 3)
            Assert.Contains(positions, p => MathF.Abs(p.X - (-1f)) < 1e-4f && MathF.Abs(p.Y - 2f) < 1e-4f && MathF.Abs(p.Z - 3f) < 1e-4f);
            Assert.NotNull(body.Mesh.Primitives[0].GetVertexAccessor("COLOR_0"));
        }
    }

    [Fact]
    public void BuildGlb_WiresKhrTextureTransformVFlip_KhrMaterialsUnlit_AndHdrEmissiveStrength()
    {
        var geo0 = CreateUnitQuadMesh(materialIndex: 0, size: 0.1f);
        var geo1 = CreateUnitQuadMesh(materialIndex: 1, size: 0.1f);
        var extras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "MeshRenderer");
        byte[] png = TextureChannelPacker.EncodePngRgb24FromRgba([200, 100, 50, 255], 1, 1);

        // Unity UV offset=(0.1, 0.2), scale=(2.0, 3.0) -> glTF V-flipped offset=(0.1, 1 - 0.2 - 3.0) = (0.1, -2.2), scale=(2.0, 3.0)
        var uvTransform = new TextureUvTransform(OffsetX: 0.1f, OffsetY: 0.2f, ScaleX: 2.0f, ScaleY: 3.0f);
        var pbrMat = new ExportMaterialDescriptor(
            Name: "tiled_hdr_mat",
            BaseColorPng: png,
            NormalPng: png,
            NormalScale: 0f,
            EmissivePng: png,
            EmissiveFactor: new Vector3(1f, 0.5f, 0.25f),
            EmissiveStrength: 3.5f,
            TextureTransform: uvTransform);

        var unlitMat = new ExportMaterialDescriptor(
            Name: "tritium_unlit_mat",
            BaseColorFactor: new Vector4(0.1f, 1f, 0.2f, 1f),
            BaseColorPng: png,
            IsUnlit: true,
            TextureTransform: uvTransform);

        var child = new ExportNodeDescriptor("unlit_part", LocalTransform.Identity, new ExportMeshDescriptor("m1", geo1), extras);
        var scene = new ExportSceneDescriptor(
            "shader_extensions_test",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor("m0", geo0), extras, [child]),
            [pbrMat, unlitMat],
            extras);

        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        Assert.Contains("KHR_texture_transform", model.ExtensionsUsed);
        Assert.Contains("KHR_materials_unlit", model.ExtensionsUsed);
        Assert.Contains("KHR_materials_emissive_strength", model.ExtensionsUsed);

        Material mat0 = Assert.Single(model.LogicalMaterials, m => m.Name == "tiled_hdr_mat");
        TextureTransform? bcTf = mat0.FindChannel("BaseColor")?.TextureTransform;
        Assert.NotNull(bcTf);
        Assert.InRange(MathF.Abs(bcTf.Offset.X - 0.1f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(bcTf.Offset.Y - (-2.2f)), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(bcTf.Scale.X - 2.0f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(bcTf.Scale.Y - 3.0f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(mat0.FindChannel("Normal")!.Value.GetFactor("NormalScale") - 0f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(mat0.FindChannel("Emissive")!.Value.GetFactor("EmissiveStrength") - 3.5f), 0f, 1e-4f);

        Material mat1 = Assert.Single(model.LogicalMaterials, m => m.Name == "tritium_unlit_mat");
        Assert.True(mat1.Unlit);
        Assert.NotNull(mat1.FindChannel("BaseColor")?.TextureTransform);
    }

    private static readonly LocalTransform SyntheticScopeUnityTransform = new(
        new Vector3(0.02f, 0.14f, 0.25f),
        Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.35f, -0.2f, 0.1f)),
        new Vector3(1f, 1f, 1f));

    private static readonly LocalTransform SyntheticBarrelUnityTransform = new(
        new Vector3(-0.01f, 0.05f, 0.42f),
        Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.15f, 0.25f, -0.05f)),
        new Vector3(1f, 1f, 1f));

    private static readonly LocalTransform SyntheticMuzzleUnityTransform = new(
        new Vector3(0.0f, 0.01f, 0.31f),
        Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.0f, 0.0f, 0.45f)),
        new Vector3(1.1f, 0.9f, 1.0f));

    private static ExportSceneDescriptor CreateSyntheticWeaponScene()
    {
        // 4x4 synthetic EFT textures (Unity bottom-up)
        var albedoRaw = new byte[4 * 4 * 4];
        var dxt5nmRaw = new byte[4 * 4 * 4];
        var specRaw = new byte[4 * 4 * 4];
        for (int i = 0; i < 16; i++)
        {
            int o = i * 4;
            albedoRaw[o + 0] = 65;
            albedoRaw[o + 1] = 70;
            albedoRaw[o + 2] = 78;
            albedoRaw[o + 3] = 180; // EFT gloss stored in _MainTex.a

            // DXT5nm slightly tilted normal (R=255, G=128, A=160)
            dxt5nmRaw[o + 0] = 255;
            dxt5nmRaw[o + 1] = 128;
            dxt5nmRaw[o + 2] = 0;
            dxt5nmRaw[o + 3] = 160;

            // Specular map
            specRaw[o + 0] = 210;
            specRaw[o + 1] = 210;
            specRaw[o + 2] = 210;
            specRaw[o + 3] = 255;
        }

        var albedoImg = new RgbaImage(4, 4, albedoRaw);
        var normalImg = new RgbaImage(4, 4, dxt5nmRaw);
        var specImg = new RgbaImage(4, 4, specRaw);

        byte[] baseColorPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.FlipRowsVertical(albedoImg.Pixels, 4, 4), 4, 4);
        byte[] mrPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.PackFromEftSMap(specImg, specularness: 1f, flipVertical: true), 4, 4);
        byte[] normalPng = TextureChannelPacker.EncodePngRgb24FromRgba(
            TextureChannelPacker.UnpackNormalMap(normalImg, NormalMapEncoding.UnityAgOrRg, flipVertical: true), 4, 4);

        var weaponMaterial = new ExportMaterialDescriptor(
            Name: "ak74n_receiver_mat",
            AlphaMode: MaterialAlphaMode.Opaque,
            BaseColorPng: baseColorPng,
            MetallicRoughnessPng: mrPng,
            NormalPng: normalPng,
            Extras: new InspectExportMaterialExtras(
                ShaderName: "p0/Reflective/Bumped Specular SMap",
                RenderQueue: 2000,
                TexturePropertyNames: ["_MainTex", "_BumpMap", "_SpecMap"],
                FloatPropertyNames: ["_Glossiness", "_SpecVals"],
                FloatPropertyValues: [0.85, 1.0]));

        var glassMaterial = new ExportMaterialDescriptor(
            Name: "optic_glass_mat",
            AlphaMode: MaterialAlphaMode.Blend,
            BaseColorFactor: new Vector4(0.75f, 0.9f, 1.0f, 0.35f),
            MetallicFactor: 0.0f,
            RoughnessFactor: 0.08f,
            Extras: new InspectExportMaterialExtras(
                ShaderName: "EFT/OpticGlass",
                RenderQueue: 3000,
                TexturePropertyNames: [],
                FloatPropertyNames: ["_Opacity"],
                FloatPropertyValues: [0.35]));

        DecodedMeshData receiverMesh = CreateUnitQuadMesh(materialIndex: 0, size: 0.25f);
        DecodedMeshData barrelMesh = CreateUnitQuadMesh(materialIndex: 0, size: 0.12f);
        DecodedMeshData muzzleMesh = CreateUnitQuadMesh(materialIndex: 1, size: 0.06f);

        var muzzleNode = new ExportNodeDescriptor(
            Name: "mod_muzzle",
            UnityLocalTransform: SyntheticMuzzleUnityTransform,
            Mesh: new ExportMeshDescriptor("muzzle_brake_mesh", muzzleMesh),
            Extras: new InspectExportNodeExtras(
                TemplateId: "5649aa744bdc2ded0b8b457e",
                ItemId: "item_muzzle_001",
                SlotId: "mod_muzzle",
                SlotPath: "mod_barrel/mod_muzzle",
                Occupied: true,
                SourceRenderer: "MeshRenderer",
                ChildSlots: []));

        var barrelNode = new ExportNodeDescriptor(
            Name: "mod_barrel",
            UnityLocalTransform: SyntheticBarrelUnityTransform,
            Mesh: new ExportMeshDescriptor("ak74_barrel_mesh", barrelMesh),
            Extras: new InspectExportNodeExtras(
                TemplateId: "5649ad3f4bdc2df8348b4585",
                ItemId: "item_barrel_001",
                SlotId: "mod_barrel",
                SlotPath: "mod_barrel",
                Occupied: true,
                SourceRenderer: "MeshRenderer",
                ChildSlots: ["mod_muzzle"]),
            Children: [muzzleNode]);

        var scopeSocket = new ExportNodeDescriptor(
            Name: "mod_scope",
            UnityLocalTransform: SyntheticScopeUnityTransform,
            Mesh: null,
            Extras: new InspectExportNodeExtras(
                TemplateId: "",
                ItemId: "",
                SlotId: "mod_scope",
                SlotPath: "mod_scope",
                Occupied: false,
                SourceRenderer: "None",
                ChildSlots: []));

        var rootExtras = new InspectExportNodeExtras(
            TemplateId: "5644bd2b4bdc2d3b4c8b4572",
            ItemId: "item_ak74n_root",
            SlotId: "",
            SlotPath: "",
            Occupied: true,
            SourceRenderer: "MeshRenderer",
            ChildSlots: ["mod_barrel", "mod_scope"]);

        // Deliberately non-identity Unity root transform — GltfExportBuilder must normalize to identity
        var rootNode = new ExportNodeDescriptor(
            Name: "weapon_ak74n_root",
            UnityLocalTransform: new LocalTransform(
                new Vector3(12.3f, -4.5f, 8.9f),
                Quaternion.CreateFromYawPitchRoll(1.2f, -0.7f, 0.4f),
                new Vector3(2f, 2f, 2f)),
            Mesh: new ExportMeshDescriptor("ak74n_receiver_mesh", receiverMesh),
            Extras: rootExtras,
            Children: [barrelNode, scopeSocket]);

        return new ExportSceneDescriptor(
            SceneName: "weapon_ak74n",
            RootNode: rootNode,
            Materials: [weaponMaterial, glassMaterial],
            RootExtras: rootExtras);
    }

    private static DecodedMeshData CreateUnitQuadMesh(int materialIndex, float size)
    {
        return new DecodedMeshData(
            Positions:
            [
                new(0f, 0f, 0f),
                new(size, 0f, 0f),
                new(size, size, 0f),
                new(0f, size, 0f),
            ],
            Normals:
            [
                new(0f, 0f, 1f),
                new(0f, 0f, 1f),
                new(0f, 0f, 1f),
                new(0f, 0f, 1f),
            ],
            Uv0:
            [
                new(0.1f, 0.2f),
                new(0.9f, 0.2f),
                new(0.9f, 0.85f),
                new(0.1f, 0.85f),
            ],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(materialIndex, [0, 1, 2, 0, 2, 3])]);
    }

    private static void AssertInspectExportExtras(JsonNode? extras, string expectedSlotId, bool expectedOccupied)
    {
        Assert.NotNull(extras);
        JsonObject ie = Assert.IsType<JsonObject>(extras["inspectExport"]);
        Assert.Equal(1, ie["schemaVersion"]!.GetValue<int>());
        Assert.Equal("gltf-rh-mirror-x", ie["coordSystem"]!.GetValue<string>());
        Assert.NotNull(ie["templateId"]);
        Assert.NotNull(ie["itemId"]);
        Assert.Equal(expectedSlotId, ie["slotId"]!.GetValue<string>());
        Assert.NotNull(ie["slotPath"]);
        Assert.Equal(expectedOccupied, ie["occupied"]!.GetValue<bool>());
        Assert.NotNull(ie["sourceRenderer"]);
    }

    private static void AssertVectorsClose(Vector3 expected, Vector3 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
    }

    private static void AssertQuaternionsClose(Quaternion expected, Quaternion actual, float tol)
    {
        // Quaternions q and -q represent the same rotation
        float dot = MathF.Abs(Quaternion.Dot(Quaternion.Normalize(expected), Quaternion.Normalize(actual)));
        Assert.InRange(1f - dot, 0f, tol);
    }
}
