using System.Numerics;
using InspectExport.Core;
using SharpGLTF.Schema2;
using Xunit;

namespace InspectExport.Tests;

public sealed class SceneHierarchyNormalizerTests
{
    private const float TransformTolerance = 1e-6f;

    [Fact]
    public void GroupAttachmentSubParts_ParentsDirectModSubMeshesUnderPrimaryAndPreservesWorldPoses()
    {
        var rootExtras = new InspectExportNodeExtras("tpl_root", "id_root", "root", "root", true, "None", ["mod_scope", "mod_muzzle"]);

        var primaryTf = new LocalTransform(
            new Vector3(0.015f, -0.025f, 0.04f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.28f, -0.17f, 0.11f)),
            new Vector3(1.15f, 1.15f, 1.15f));

        var lensTf = new LocalTransform(
            new Vector3(-0.008f, 0.019f, 0.115f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.12f, 0.31f, -0.09f)),
            new Vector3(0.95f, 0.95f, 0.95f));

        var switchTf = new LocalTransform(
            new Vector3(0.032f, 0.004f, -0.022f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.45f, 0.08f, -0.33f)),
            Vector3.One);

        var aimCamTf = new LocalTransform(
            new Vector3(0f, 0.042f, -0.224f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.05f, -0.03f, 0.02f)),
            Vector3.One);

        var scopeBody = MakeMeshNode("scope_body_LOD0", primaryTf, size: 0.24f, gridSubdiv: 3);
        var scopeLens = MakeMeshNode("scope_front_lens", lensTf, size: 0.045f, gridSubdiv: 1);
        var scopeSwitch = MakeMeshNode("scope_power_switch", switchTf, size: 0.025f, gridSubdiv: 1);
        var aimCamera = new ExportNodeDescriptor(
            "mod_aim_camera",
            aimCamTf,
            Mesh: null,
            Extras: new InspectExportNodeExtras("", "", "mod_aim_camera", "root/mod_scope/mod_aim_camera", false, "None"));

        var modScope = new ExportNodeDescriptor(
            "mod_scope",
            new LocalTransform(
                new Vector3(0.004f, 0.12f, 0.08f),
                Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.1f, -0.08f, 0.04f)),
                Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl_scope", "id_scope", "mod_scope", "root/mod_scope", true, "None", ["mod_aim_camera"]),
            Children: [scopeLens, scopeSwitch, scopeBody, aimCamera]);

        var modMuzzle = new ExportNodeDescriptor(
            "mod_muzzle",
            new LocalTransform(new Vector3(0f, 0.02f, 0.55f), Quaternion.Identity, Vector3.One),
            Mesh: new ExportMeshDescriptor("muzzle_mesh", CreateGridMesh(0.07f, 1)),
            Extras: new InspectExportNodeExtras("tpl_muz", "id_muz", "mod_muzzle", "root/mod_muzzle", true, "MeshRenderer"));

        var scene = new ExportSceneDescriptor(
            "scope_grouping_test",
            new ExportNodeDescriptor("weapon_root", LocalTransform.Identity, null, rootExtras, [modScope, modMuzzle]),
            [new ExportMaterialDescriptor("default_mat")],
            rootExtras);

        byte[] ungroupedGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.Default);
        byte[] groupedGlb = GltfExportBuilder.BuildGlb(
            scene,
            new GltfExportOptions(FlattenWrappers: false, CenterOrigin: false, GroupAttachmentSubParts: true));

        using var msRaw = new MemoryStream(ungroupedGlb);
        using var msGrp = new MemoryStream(groupedGlb);
        ModelRoot rawModel = ModelRoot.ReadGLB(msRaw);
        ModelRoot grpModel = ModelRoot.ReadGLB(msGrp);

        // Smaller sub-meshes are now children of scope_body_LOD0; mod_aim_camera remains direct child of mod_scope
        Node grpScope = grpModel.LogicalNodes.Single(n => n.Name == "mod_scope");
        Node grpBody = Assert.Single(grpScope.VisualChildren, n => n.Name == "scope_body_LOD0");
        Assert.Contains(grpScope.VisualChildren, n => n.Name == "mod_aim_camera");
        Assert.DoesNotContain(grpScope.VisualChildren, n => n.Name == "scope_front_lens");
        Assert.DoesNotContain(grpScope.VisualChildren, n => n.Name == "scope_power_switch");

        Assert.Contains(grpBody.VisualChildren, n => n.Name == "scope_front_lens");
        Assert.Contains(grpBody.VisualChildren, n => n.Name == "scope_power_switch");
        Assert.DoesNotContain(grpBody.VisualChildren, n => n.Name == "mod_aim_camera");

        // Every node's world pose in glTF space must be identical within <= 1e-6
        string[] allNamedNodes = ["mod_scope", "mod_aim_camera", "mod_muzzle", "scope_body_LOD0", "scope_front_lens", "scope_power_switch"];
        foreach (string name in allNamedNodes)
        {
            Matrix4x4 rawWorld = rawModel.LogicalNodes.Single(n => n.Name == name).WorldMatrix;
            Matrix4x4 grpWorld = grpModel.LogicalNodes.Single(n => n.Name == name).WorldMatrix;
            float diff = TestHelpers.MaxMatrixElementDiff(rawWorld, grpWorld);
            Assert.True(diff <= TransformTolerance, $"World matrix drift on '{name}' = {diff:E3} > {TransformTolerance:E1}");
        }

        // Pairwise mod_* socket relative transforms remain invariant <= 1e-6
        string[] sockets = ["mod_scope", "mod_aim_camera", "mod_muzzle"];
        TestHelpers.AssertPairwiseSocketInvariance(rawModel, grpModel, sockets, TransformTolerance);
    }

    [Fact]
    public void GroupAttachmentSubParts_HandlesTarkovPrefabContainerAndModeSubContainers()
    {
        var rootExtras = new InspectExportNodeExtras("tpl_g3", "id_g3", "root", "root", true, "None", ["mod_tactical"]);

        var bodyTf = new LocalTransform(new Vector3(0.002f, -0.003f, 0.005f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.15f, 0.05f, -0.1f)), Vector3.One);
        var glassTf = new LocalTransform(new Vector3(0f, 0.015f, 0.035f), Quaternion.Identity, Vector3.One);
        var modeTf = new LocalTransform(new Vector3(0f, 0.001f, -0.01f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.08f, 0.12f, 0f)), Vector3.One);

        var body = MakeMeshNode("tactical_all_olight_baldr_pro_LOD0", bodyTf, size: 0.10f, gridSubdiv: 4);
        var glass = MakeMeshNode("flashlight_glass", glassTf, size: 0.03f, gridSubdiv: 1);
        var switch1 = MakeMeshNode("switch_001_LOD0", new LocalTransform(new Vector3(0.01f, 0f, -0.02f), Quaternion.Identity, Vector3.One), size: 0.04f, gridSubdiv: 2);
        var switch2 = MakeMeshNode("switch_type_001_LOD0", new LocalTransform(new Vector3(-0.01f, 0f, -0.02f), Quaternion.Identity, Vector3.One), size: 0.015f, gridSubdiv: 1);
        var mode001 = new ExportNodeDescriptor("mode_001", modeTf, Mesh: null, Extras: null, Children: [switch1, switch2]);

        // Tarkov instantiates a single prefab root empty inside mod_tactical
        var prefabRoot = new ExportNodeDescriptor(
            "tactical_all_olight_baldr_pro_tan",
            LocalTransform.Identity,
            Mesh: null,
            Extras: null,
            Children: [glass, mode001, body]);

        var modTactical = new ExportNodeDescriptor(
            "mod_tactical",
            new LocalTransform(new Vector3(0.019f, -0.013f, -0.028f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0f, 0f, 1.5707963f)), Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl_olight", "id_olight", "mod_tactical", "root/mod_tactical", true, "None"),
            Children: [prefabRoot]);

        var scene = new ExportSceneDescriptor(
            "olight_prefab_test",
            new ExportNodeDescriptor("weapon_root", LocalTransform.Identity, null, rootExtras, [modTactical]),
            [new ExportMaterialDescriptor("olight_mat")],
            rootExtras);

        byte[] rawGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.Default);
        byte[] readyGlb = GltfExportBuilder.BuildGlb(scene, GltfExportOptions.BlenderReady);

        using var msRaw = new MemoryStream(rawGlb);
        using var msReady = new MemoryStream(readyGlb);
        ModelRoot rawModel = ModelRoot.ReadGLB(msRaw);
        ModelRoot readyModel = ModelRoot.ReadGLB(msReady);

        Node grpPrefab = readyModel.LogicalNodes.Single(n => n.Name == "tactical_all_olight_baldr_pro_tan");
        Node grpBody = Assert.Single(grpPrefab.VisualChildren);
        Assert.Equal("tactical_all_olight_baldr_pro_LOD0", grpBody.Name);
        Assert.Contains(grpBody.VisualChildren, n => n.Name == "flashlight_glass");
        Node grpMode = Assert.Single(grpBody.VisualChildren, n => n.Name == "mode_001");
        Assert.Contains(grpMode.VisualChildren, n => n.Name == "switch_001_LOD0");
        Assert.Contains(grpMode.VisualChildren, n => n.Name == "switch_type_001_LOD0");

        // Relative transforms from mod_tactical to every sub-part mesh must match within <= 1e-6
        // (CenterOrigin only applies a global translation to root children, so relative poses inside mod_tactical are exact.)
        Assert.True(Matrix4x4.Invert(rawModel.LogicalNodes.Single(n => n.Name == "mod_tactical").WorldMatrix, out Matrix4x4 rawInvSocket));
        Assert.True(Matrix4x4.Invert(readyModel.LogicalNodes.Single(n => n.Name == "mod_tactical").WorldMatrix, out Matrix4x4 readyInvSocket));

        foreach (string partName in new[] { "tactical_all_olight_baldr_pro_LOD0", "flashlight_glass", "switch_001_LOD0", "switch_type_001_LOD0" })
        {
            Matrix4x4 relRaw = rawModel.LogicalNodes.Single(n => n.Name == partName).WorldMatrix * rawInvSocket;
            Matrix4x4 relReady = readyModel.LogicalNodes.Single(n => n.Name == partName).WorldMatrix * readyInvSocket;
            float diff = TestHelpers.MaxMatrixElementDiff(relRaw, relReady);
            Assert.True(diff <= TransformTolerance, $"Relative pose drift for '{partName}' = {diff:E3} > {TransformTolerance:E1}");
        }
    }

    [Fact]
    public void GroupAttachmentSubParts_KeepsBaseGunInternalsSeparateWhileGroupingModMagazineParts()
    {
        var rootExtras = new InspectExportNodeExtras("tpl_g3", "id_g3", "root", "root", true, "None", ["mod_magazine"]);

        var lowerBody = MakeMeshNode("weapon_hk_g3_LOD0", LocalTransform.Identity, size: 0.30f, gridSubdiv: 4);
        var boltCarrier = MakeMeshNode("weapon_bolt_carrier_LOD0", new LocalTransform(new Vector3(0f, 0.03f, -0.1f), Quaternion.Identity, Vector3.One), size: 0.18f, gridSubdiv: 2);
        var triggerGroup = MakeMeshNode("weapon_trigger_group_LOD0", new LocalTransform(new Vector3(0f, -0.02f, -0.2f), Quaternion.Identity, Vector3.One), size: 0.12f, gridSubdiv: 2);

        var magBody = MakeMeshNode("mag_body_LOD0", LocalTransform.Identity, size: 0.22f, gridSubdiv: 3);
        var magLatch = MakeMeshNode("mag_latch_LOD0", new LocalTransform(new Vector3(0f, 0.08f, -0.02f), Quaternion.Identity, Vector3.One), size: 0.03f, gridSubdiv: 1);

        var modMag = new ExportNodeDescriptor(
            "mod_magazine",
            new LocalTransform(new Vector3(0f, -0.05f, 0.02f), Quaternion.Identity, Vector3.One),
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl_mag", "id_mag", "mod_magazine", "root/mod_magazine", true, "None"),
            Children: [magLatch, magBody]);

        var scene = new ExportSceneDescriptor(
            "base_internals_separate",
            new ExportNodeDescriptor("weapon_hk_g3", LocalTransform.Identity, null, rootExtras, [lowerBody, boltCarrier, triggerGroup, modMag]),
            [new ExportMaterialDescriptor("mat")],
            rootExtras);

        ExportSceneDescriptor grouped = SceneHierarchyNormalizer.GroupAttachmentSubParts(scene);

        // Base gun internals remain direct siblings on root for exploded views
        Assert.NotNull(grouped.RootNode.Children);
        Assert.Contains(grouped.RootNode.Children, c => c.Name == "weapon_hk_g3_LOD0");
        Assert.Contains(grouped.RootNode.Children, c => c.Name == "weapon_bolt_carrier_LOD0");
        Assert.Contains(grouped.RootNode.Children, c => c.Name == "weapon_trigger_group_LOD0");
        ExportNodeDescriptor rootLower = grouped.RootNode.Children.Single(c => c.Name == "weapon_hk_g3_LOD0");
        Assert.Null(rootLower.Children);

        // mod_magazine sub-part IS parented under mag_body_LOD0
        ExportNodeDescriptor groupedMag = grouped.RootNode.Children.Single(c => c.Name == "mod_magazine");
        ExportNodeDescriptor groupedMagBody = Assert.Single(groupedMag.Children!);
        Assert.Equal("mag_body_LOD0", groupedMagBody.Name);
        ExportNodeDescriptor groupedMagLatch = Assert.Single(groupedMagBody.Children!);
        Assert.Equal("mag_latch_LOD0", groupedMagLatch.Name);
    }

    [Fact]
    public void GroupAttachmentSubParts_PicksPrimaryByScaledBoundsThenVertexCount_AndSkipsShearedReparent()
    {
        var rootExtras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "None", ["mod_tie", "mod_scale", "mod_shear"]);

        // 1) Equal bounds (0.10m), tie-break by vertex count (gridSubdiv 3 => 16 verts vs gridSubdiv 1 => 4 verts)
        var lowVertMesh = MakeMeshNode("low_vert", LocalTransform.Identity, size: 0.10f, gridSubdiv: 1);
        var highVertMesh = MakeMeshNode("high_vert", LocalTransform.Identity, size: 0.10f, gridSubdiv: 3);
        var modTie = new ExportNodeDescriptor(
            "mod_tie",
            LocalTransform.Identity,
            Extras: new InspectExportNodeExtras("t", "i", "mod_tie", "root/mod_tie", true, "None"),
            Children: [lowVertMesh, highVertMesh]);

        // 2) Scaled-down 1.0m raw mesh (scale 0.02 => 0.02m) must lose to 0.10m body mesh (scale 1.0)
        var scaledTiny = MakeMeshNode("scaled_tiny", new LocalTransform(Vector3.Zero, Quaternion.Identity, new Vector3(0.02f, 0.02f, 0.02f)), size: 1.0f, gridSubdiv: 4);
        var realBody = MakeMeshNode("real_body", LocalTransform.Identity, size: 0.10f, gridSubdiv: 1);
        var modScale = new ExportNodeDescriptor(
            "mod_scale",
            LocalTransform.Identity,
            Extras: new InspectExportNodeExtras("t", "i", "mod_scale", "root/mod_scale", true, "None"),
            Children: [scaledTiny, realBody]);

        // 3) Non-uniform primary scale + rotated sibling introduces shear => keep sibling un-reparented losslessly
        var nonUniformPrimary = MakeMeshNode("nu_body", new LocalTransform(Vector3.Zero, Quaternion.Identity, new Vector3(2f, 1f, 1f)), size: 0.20f, gridSubdiv: 2);
        var rotatedSibling = MakeMeshNode("rot_sub", new LocalTransform(new Vector3(0.05f, 0f, 0f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0f, 0f, 0.7f)), Vector3.One), size: 0.05f, gridSubdiv: 1);
        var modShear = new ExportNodeDescriptor(
            "mod_shear",
            LocalTransform.Identity,
            Extras: new InspectExportNodeExtras("t", "i", "mod_shear", "root/mod_shear", true, "None"),
            Children: [nonUniformPrimary, rotatedSibling]);

        var scene = new ExportSceneDescriptor(
            "edge_cases",
            new ExportNodeDescriptor("root", LocalTransform.Identity, null, rootExtras, [modTie, modScale, modShear]),
            [],
            rootExtras);

        ExportSceneDescriptor grouped = SceneHierarchyNormalizer.GroupAttachmentSubParts(scene);

        ExportNodeDescriptor outTie = grouped.RootNode.Children!.Single(c => c.Name == "mod_tie");
        ExportNodeDescriptor tiePrimary = Assert.Single(outTie.Children!);
        Assert.Equal("high_vert", tiePrimary.Name);
        Assert.Equal("low_vert", Assert.Single(tiePrimary.Children!).Name);

        ExportNodeDescriptor outScale = grouped.RootNode.Children!.Single(c => c.Name == "mod_scale");
        ExportNodeDescriptor scalePrimary = Assert.Single(outScale.Children!);
        Assert.Equal("real_body", scalePrimary.Name);
        Assert.Equal("scaled_tiny", Assert.Single(scalePrimary.Children!).Name);

        ExportNodeDescriptor outShear = grouped.RootNode.Children!.Single(c => c.Name == "mod_shear");
        Assert.Equal(2, outShear.Children!.Count);
        Assert.Contains(outShear.Children, c => c.Name == "nu_body");
        Assert.Contains(outShear.Children, c => c.Name == "rot_sub");
    }

    [Theory]
    [InlineData("Sphere", "Sphere", "Unlit Light Beam", "Unlit/Color2", true)]
    [InlineData("Sphere", "Sphere", "Unlit Light Beam (Instance)", "Unlit/Color2", true)]
    [InlineData("Sphere", "Sphere", "Unlit Laser Beam green", "Unlit/Color2", true)]
    [InlineData("Sphere", "sphere", "indicator red", "Unlit/Color2", true)]
    [InlineData("Sphere", "indicator", "indicator", "Unlit/Color2", true)]
    [InlineData("custom_cone", "beam_cone", "Unlit Light Beam IR", "Unlit/Color2", true)]
    [InlineData("MuzzleFlashQuad", "MuzzleFlashTest", "muzzle_mat", "Custom/Additive", true)]
    [InlineData("FlareQuad", "NewMultiFlareLight", "flare_mat", "Custom/multiFlare", true)]
    [InlineData("FlareQuad", "Flare", "flare_mat", "FX/NewFlare", true)]
    [InlineData("BeamMesh", "beam", "laser_mat", "Custom/LaserBeam", true)]
    [InlineData("VolMesh", "volumetric", "vol_mat", "Sandbox/VolumetricLight", true)]
    // Real lenses, optics, and opaque/glass weapon geometry must NEVER be skipped
    [InlineData("flashlight_glass", "flashlight_glass", "flashlight_glass", "EFT/Glass", false)]
    [InlineData("scope_glass_LOD0", "scope_glass_LOD0", "scope_glass", "Custom/OpticGlass", false)]
    [InlineData("backLens", "backLens", "back_linza", "CW FX/BackLens", false)]
    [InlineData("linza_mode_000", "linza_mode_000", "linza_mat", "CW FX/OpticSight", false)]
    [InlineData("mag_window_glass", "mag_window_glass", "mag_glass", "Transparent/DepthZwriteDithered", false)]
    [InlineData("indicator_001_lod0", "indicator_001_lod0", "indicator", "Unlit/Color2", false)]
    [InlineData("tactical_all_olight_baldr_pro_LOD0", "tactical_all_olight_baldr_pro_LOD0", "olight_mat", "p0/Reflective/Bumped Specular SMap", false)]
    public void IsVfxHelperRenderer_SkipsLightAndFlareSpheresWithoutHidingRealLenses(
        string meshName,
        string objectName,
        string materialName,
        string shaderName,
        bool expectedSkip)
    {
        bool actual = SceneHierarchyNormalizer.IsVfxHelperRenderer(
            meshName,
            objectName,
            [(materialName, shaderName)]);

        Assert.Equal(expectedSkip, actual);
    }

    [Fact]
    public void IsVfxHelperRenderer_KeepsMixedMaterialMeshAndEmptyMaterials()
    {
        Assert.False(SceneHierarchyNormalizer.IsVfxHelperRenderer("Sphere", "Sphere", []));

        // If a multi-submesh object mixes a real shader with an unlit shader, do not drop the whole mesh
        bool mixed = SceneHierarchyNormalizer.IsVfxHelperRenderer(
            "Sphere",
            "Sphere",
            [("body", "p0/Reflective/Bumped Specular SMap"), ("Unlit Light Beam", "Unlit/Color2")]);
        Assert.False(mixed);
    }

    [Fact]
    public void CenterAtOrigin_ShiftsBothRootMeshAndChildrenToCenterCombinedAabb()
    {
        var rootExtras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "MeshRenderer");
        // Root mesh spans X in [2, 4], Y in [0, 2], Z in [0, 0]
        var rootMesh = new DecodedMeshData(
            Positions: [new(2f, 0f, 0f), new(4f, 0f, 0f), new(2f, 2f, 0f)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [Vector2.Zero, Vector2.UnitX, Vector2.UnitY],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2])]);

        // Child mesh at translation (6, 4, 2) with local box [0, 2] x [0, 2] x [0, 0] -> world [6..8, 4..6, 2]
        // Combined AABB: min=(2, 0, 0), max=(8, 6, 2) -> center=(5, 3, 1)
        var childNode = MakeMeshNode(
            "child_part",
            new LocalTransform(new Vector3(6f, 4f, 2f), Quaternion.Identity, Vector3.One),
            size: 2f,
            gridSubdiv: 1);

        var scene = new ExportSceneDescriptor(
            "root_mesh_center_test",
            new ExportNodeDescriptor(
                "item_root",
                LocalTransform.Identity,
                Mesh: new ExportMeshDescriptor("root_mesh", rootMesh),
                Extras: rootExtras,
                Children: [childNode]),
            [new ExportMaterialDescriptor("mat")],
            rootExtras);

        ExportSceneDescriptor centered = SceneHierarchyNormalizer.CenterAtOrigin(scene);

        Assert.NotNull(centered.RootNode.Mesh);
        Assert.Equal(new Vector3(-3f, -3f, -1f), centered.RootNode.Mesh.Geometry.Positions[0]);
        Assert.Equal(new Vector3(-1f, -3f, -1f), centered.RootNode.Mesh.Geometry.Positions[1]);

        ExportNodeDescriptor shiftedChild = Assert.Single(centered.RootNode.Children!);
        Assert.Equal(new Vector3(1f, 1f, 1f), shiftedChild.UnityLocalTransform.Translation);

        // Verify centered GLB AABB is at (0, 0, 0)
        byte[] glb = GltfExportBuilder.BuildGlb(centered);
        using var ms = new MemoryStream(glb);
        ModelRoot model = ModelRoot.ReadGLB(ms);
        var minV = new Vector3(float.PositiveInfinity);
        var maxV = new Vector3(float.NegativeInfinity);
        foreach (Node node in model.LogicalNodes)
        {
            if (node.Mesh is null) continue;
            foreach (MeshPrimitive prim in node.Mesh.Primitives)
            {
                foreach (Vector3 pos in prim.GetVertexAccessor("POSITION").AsVector3Array())
                {
                    Vector3 w = Vector3.Transform(pos, node.WorldMatrix);
                    minV = Vector3.Min(minV, w);
                    maxV = Vector3.Max(maxV, w);
                }
            }
        }
        Assert.True(((minV + maxV) * 0.5f).Length() <= 1e-5f);
    }

    [Fact]
    public void FlattenWrappers_PreservesMeshWrappersAndSlottedWrappersAndEmptyWrappers()
    {
        var rootExtras = new InspectExportNodeExtras("tpl", "itm", "root", "root", true, "None");

        // 1) Boilerplate name WITH a Mesh must NOT be collapsed
        var meshWrapper = new ExportNodeDescriptor(
            "Weapon_root",
            LocalTransform.Identity,
            Mesh: new ExportMeshDescriptor("body_mesh", CreateGridMesh(0.1f, 1)),
            Extras: null,
            Children: [MakeMeshNode("child_of_mesh_wrapper", LocalTransform.Identity, 0.05f, 1)]);

        // 2) Boilerplate name WITH a non-empty SlotId must NOT be collapsed
        var slottedWrapper = new ExportNodeDescriptor(
            "Item_root",
            LocalTransform.Identity,
            Mesh: null,
            Extras: new InspectExportNodeExtras("tpl", "itm", "custom_slot", "root/custom_slot", true, "None"),
            Children: [MakeMeshNode("child_of_slotted_wrapper", LocalTransform.Identity, 0.05f, 1)]);

        // 3) Empty boilerplate node with no children must NOT be collapsed
        var emptyWrapper = new ExportNodeDescriptor(
            "weapon",
            LocalTransform.Identity,
            Mesh: null,
            Extras: null,
            Children: null);

        // 4) Valid boilerplate wrapper IS collapsed and its transform composes onto child
        var promotedChild = MakeMeshNode(
            "promoted_leaf",
            new LocalTransform(new Vector3(0.1f, 0f, 0f), Quaternion.Identity, Vector3.One),
            0.05f,
            1);
        var validWrapper = new ExportNodeDescriptor(
            "Weapon_root_anim",
            new LocalTransform(new Vector3(0f, 0.25f, 0f), Quaternion.Identity, Vector3.One),
            Mesh: null,
            Extras: null,
            Children: [promotedChild]);

        var scene = new ExportSceneDescriptor(
            "flatten_edges",
            new ExportNodeDescriptor(
                "item_test_container",
                LocalTransform.Identity,
                null,
                rootExtras,
                [meshWrapper, slottedWrapper, emptyWrapper, validWrapper]),
            [],
            rootExtras);

        ExportSceneDescriptor flattened = SceneHierarchyNormalizer.FlattenWrappers(scene);
        Assert.Equal("item_test", flattened.RootNode.Name);
        Assert.NotNull(flattened.RootNode.Children);

        Assert.Contains(flattened.RootNode.Children, c => c.Name == "Weapon_root");
        Assert.Contains(flattened.RootNode.Children, c => c.Name == "Item_root");
        Assert.Contains(flattened.RootNode.Children, c => c.Name == "weapon");
        Assert.DoesNotContain(flattened.RootNode.Children, c => c.Name == "Weapon_root_anim");

        ExportNodeDescriptor promoted = Assert.Single(flattened.RootNode.Children, c => c.Name == "promoted_leaf");
        Assert.Equal(new Vector3(0.1f, 0.25f, 0f), promoted.UnityLocalTransform.Translation);
    }

    private static ExportNodeDescriptor MakeMeshNode(string name, LocalTransform transform, float size, int gridSubdiv)
        => new(
            Name: name,
            UnityLocalTransform: transform,
            Mesh: new ExportMeshDescriptor(name, CreateGridMesh(size, gridSubdiv)),
            Extras: new InspectExportNodeExtras("tpl", "itm", "", "root", true, "MeshRenderer"));

    private static DecodedMeshData CreateGridMesh(float size, int subdiv)
    {
        int side = subdiv + 1;
        var positions = new Vector3[side * side];
        var normals = new Vector3[side * side];
        var uvs = new Vector2[side * side];

        for (int y = 0; y < side; y++)
        {
            for (int x = 0; x < side; x++)
            {
                int i = y * side + x;
                float u = (float)x / subdiv;
                float v = (float)y / subdiv;
                positions[i] = new Vector3(u * size, v * size, 0f);
                normals[i] = Vector3.UnitZ;
                uvs[i] = new Vector2(u, v);
            }
        }

        var indices = new List<int>(subdiv * subdiv * 6);
        for (int y = 0; y < subdiv; y++)
        {
            for (int x = 0; x < subdiv; x++)
            {
                int i0 = y * side + x;
                int i1 = i0 + 1;
                int i2 = i0 + side;
                int i3 = i2 + 1;
                indices.Add(i0);
                indices.Add(i1);
                indices.Add(i3);
                indices.Add(i0);
                indices.Add(i3);
                indices.Add(i2);
            }
        }

        return new DecodedMeshData(
            Positions: positions,
            Normals: normals,
            Uv0: uvs,
            Uv1: null,
            Colors: null,
            SubMeshes: [new SubMeshIndices(0, [.. indices])]);
    }
}
