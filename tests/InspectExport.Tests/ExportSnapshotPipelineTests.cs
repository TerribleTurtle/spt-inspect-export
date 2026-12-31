using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json.Nodes;
using InspectExport.Core;
using SharpGLTF.Schema2;
using Xunit;
using Xunit.Abstractions;

namespace InspectExport.Tests;

public sealed class ExportSnapshotPipelineTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Fact]
    public void CompileToGlb_FastAndCompact_HaveZeroPixelDiffIdenticalMetadataAndSocketInvariance()
    {
        CapturedSceneSnapshot snapshot = CreateFullFeatureWeaponSnapshot(texSize: 64);

        CompiledGlbResult fastParallel = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Fast, MaxDegreeOfParallelism: 4));

        string? fastGlbOut = Environment.GetEnvironmentVariable("INSPECT_EXPORT_WRITE_FAST_PIPELINE_GLB");
        if (!string.IsNullOrWhiteSpace(fastGlbOut))
        {
            string? dir = Path.GetDirectoryName(fastGlbOut);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllBytes(fastGlbOut, fastParallel.GlbBytes);
        }

        CompiledGlbResult fastSingle = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Fast, MaxDegreeOfParallelism: 1));

        CompiledGlbResult compactParallel = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Compact, MaxDegreeOfParallelism: 4));

        // Deterministic output regardless of worker thread count
        Assert.Equal(fastSingle.GlbBytes, fastParallel.GlbBytes);
        Assert.Equal(fastParallel.SceneResult.ExportedMeshCount, compactParallel.SceneResult.ExportedMeshCount);
        Assert.Equal(fastParallel.SceneResult.UniquePngEncodeCount, compactParallel.SceneResult.UniquePngEncodeCount);
        Assert.Equal(fastParallel.SceneResult.PngCacheHits, compactParallel.SceneResult.PngCacheHits);

        using var msFast = new MemoryStream(fastParallel.GlbBytes);
        using var msCompact = new MemoryStream(compactParallel.GlbBytes);
        ModelRoot fastModel = ModelRoot.ReadGLB(msFast);
        ModelRoot compactModel = ModelRoot.ReadGLB(msCompact);

        // Preserve Blender metadata contract (schemaVersion: 1, no asset.extras, StripVertexColors)
        Assert.Null(fastModel.Asset.Extras);
        Assert.Null(compactModel.Asset.Extras);
        Assert.Equal(1, fastModel.LogicalScenes[0].Extras["inspectExport"]!["schemaVersion"]!.GetValue<int>());
        Assert.Equal(1, compactModel.LogicalScenes[0].Extras["inspectExport"]!["schemaVersion"]!.GetValue<int>());

        foreach (Mesh mesh in fastModel.LogicalMeshes)
        {
            foreach (MeshPrimitive prim in mesh.Primitives)
            {
                Assert.Null(prim.GetVertexAccessor("COLOR_0"));
            }
        }

        // Exact image count and pixel-for-pixel lossless parity (max_abs_diff == 0) across all embedded PNGs
        Assert.Equal(compactModel.LogicalImages.Count, fastModel.LogicalImages.Count);
        Assert.True(fastModel.LogicalImages.Count >= 10);
        for (int i = 0; i < fastModel.LogicalImages.Count; i++)
        {
            byte[] fastPng = fastModel.LogicalImages[i].Content.Content.ToArray();
            byte[] compactPng = compactModel.LogicalImages[i].Content.Content.ToArray();
            (int fw, int fh, byte fct, byte[] fastRgba) = DecodePngToRgba(fastPng);
            (int cw, int ch, byte cct, byte[] compactRgba) = DecodePngToRgba(compactPng);

            Assert.Equal(cw, fw);
            Assert.Equal(ch, fh);
            Assert.Equal(cct, fct);
            Assert.Equal(compactRgba, fastRgba);
        }

        // Verify PBR extensions and material parity (SMap, Cutout, DepthZwrite, MetallicGloss, Glass, Reticle, Legacy, Standard)
        Assert.Contains("KHR_materials_specular", fastModel.ExtensionsUsed);
        Assert.Contains("KHR_materials_transmission", fastModel.ExtensionsUsed);
        Assert.Contains("KHR_materials_ior", fastModel.ExtensionsUsed);

        Material glassMat = Assert.Single(fastModel.LogicalMaterials, m => m.Name == "optic_glass");
        Assert.Equal(AlphaMode.BLEND, glassMat.Alpha);
        Assert.InRange(MathF.Abs(glassMat.IndexOfRefraction - 1.52f), 0f, 1e-4f);
        // Dark _SpecColor fell back to _ReflectColor
        MaterialChannel? glassSpecColor = glassMat.FindChannel("SpecularColor");
        Assert.NotNull(glassSpecColor);
        Assert.InRange(glassSpecColor.Value.Color.X, 0.79f, 0.81f);

        Material reticleMat = Assert.Single(fastModel.LogicalMaterials, m => m.Name == "optic_reticle");
        MaterialChannel? reticleEmissive = reticleMat.FindChannel("Emissive");
        Assert.NotNull(reticleEmissive);
        Assert.NotNull(reticleEmissive.Value.Texture);

        Material maskMat = Assert.Single(fastModel.LogicalMaterials, m => m.Name == "smap_cutout");
        Assert.Equal(AlphaMode.MASK, maskMat.Alpha);
        Assert.NotNull(maskMat.FindChannel("BaseColor")?.Texture);

        // Pairwise mod_* socket invariance <= 1e-6 between Fast and Compact (and against un-normalized baseline)
        CompiledGlbResult rawBaseline = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Fast, MaxDegreeOfParallelism: 2, GltfOptions: GltfExportOptions.Default));
        using var msRaw = new MemoryStream(rawBaseline.GlbBytes);
        ModelRoot rawModel = ModelRoot.ReadGLB(msRaw);

        string[] sockets = ["mod_reciever", "mod_scope", "mod_muzzle", "mod_tactical"];
        TestHelpers.AssertPairwiseSocketInvariance(rawModel, fastModel, sockets);
        TestHelpers.AssertPairwiseSocketInvariance(fastModel, compactModel, sockets);
    }

    [Fact]
    public void CompileScene_DeduplicatesSharedTexturesAndTracksPngCacheHits()
    {
        var sharedAlbedo = new CapturedTextureRef(1001, MakeSolidRgba(16, 16, 120, 110, 100, 180));
        var sharedNormal = new CapturedTextureRef(1002, MakeSolidRgba(16, 16, 255, 128, 128, 150));
        var sharedSpec = new CapturedTextureRef(1003, MakeSolidRgba(16, 16, 90, 255, 0, 255));

        var mat1 = new CapturedMaterialSnapshot(
            Name: "mat_a",
            IsEftSMap: true,
            Specularness: 1.0f,
            Glossness: 0.9f,
            MainTexture: sharedAlbedo,
            BumpTexture: sharedNormal,
            SpecMapTexture: sharedSpec);

        var mat2 = new CapturedMaterialSnapshot(
            Name: "mat_b",
            IsEftSMap: true,
            Specularness: 1.0f,
            Glossness: 0.9f,
            MainTexture: sharedAlbedo,
            BumpTexture: sharedNormal,
            SpecMapTexture: sharedSpec);

        var twoSubMeshQuad = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(0.2f, 0, 0), new(0.2f, 0.2f, 0), new(0, 0.2f, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2]), new(1, [0, 2, 3])]);

        var extras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "MeshRenderer");
        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("mesh", CapturedMeshSource.Immediate(twoSubMeshQuad), [0, 1]),
            Extras: extras);

        var snapshot = new CapturedSceneSnapshot("dedup_test", root, [mat1, mat2], extras);
        CompiledSceneResult compiled = ExportSnapshotPipeline.CompileScene(snapshot);

        Assert.Equal(3, compiled.UniquePngEncodeCount);
        Assert.Equal(3, compiled.PngCacheHits);
        Assert.Equal(2, compiled.Scene.Materials.Count);
        Assert.Same(compiled.Scene.Materials[0].BaseColorPng, compiled.Scene.Materials[1].BaseColorPng);
        Assert.Same(compiled.Scene.Materials[0].NormalPng, compiled.Scene.Materials[1].NormalPng);
        Assert.Same(compiled.Scene.Materials[0].MetallicRoughnessPng, compiled.Scene.Materials[1].MetallicRoughnessPng);
    }

    [Fact]
    public void CompileScene_ResolvesDeferredMeshesDeduplicatesQueriesRemapsMaterialsAndPrunesFailedLeaves()
    {
        var queryGood = new DeferredBundleMeshQuery(5001, "receiver_mesh", 4, 2, 3);
        var queryMissing = new DeferredBundleMeshQuery(5002, "missing_mesh", 4, 1, 3);

        var multiSubMeshGeo = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2]), new(5, [0, 2, 3])]); // submesh 1 has out-of-range index 5 -> fallback to index 0

        int goodResolveCalls = 0;
        int missingResolveCalls = 0;
        DecodedMeshData? Resolver(DeferredBundleMeshQuery q)
        {
            if (q.MeshCacheKey == queryGood.MeshCacheKey)
            {
                goodResolveCalls++;
                return multiSubMeshGeo;
            }

            if (q.MeshCacheKey == queryMissing.MeshCacheKey)
            {
                missingResolveCalls++;
                return null;
            }

            return null;
        }

        var rootExtras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "None");
        var goodNode1 = new CapturedNodeSnapshot(
            "part_a",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("receiver_mesh", CapturedMeshSource.Deferred(queryGood), [1]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var goodNode2 = new CapturedNodeSnapshot(
            "part_b",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("receiver_mesh", CapturedMeshSource.Deferred(queryGood), []), // empty shared mats -> -1
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var doomedLeaf = new CapturedNodeSnapshot(
            "missing_leaf",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("missing_mesh", CapturedMeshSource.Deferred(queryMissing), [0]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var doomedParent = new CapturedNodeSnapshot(
            "doomed_wrapper",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Children: [doomedLeaf]);

        var emptyAfterFailSocket = new CapturedNodeSnapshot(
            "mod_laser",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("missing_mesh", CapturedMeshSource.Deferred(queryMissing), [0]),
            Extras: new InspectExportNodeExtras("", "", "mod_laser", "root/mod_laser", true, "MeshRenderer"));

        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Extras: rootExtras,
            Children: [goodNode1, goodNode2, doomedParent, emptyAfterFailSocket]);

        var mat0 = new CapturedMaterialSnapshot("mat0");
        var mat1 = new CapturedMaterialSnapshot("mat1");

        // Case 1: IncludeEmptySockets = true -> emptyAfterFailSocket is preserved as Occupied=false; doomedParent pruned
        CompiledSceneResult withSockets = ExportSnapshotPipeline.CompileScene(
            new CapturedSceneSnapshot("deferred_test", root, [mat0, mat1], rootExtras, IncludeEmptySockets: true),
            Resolver);

        Assert.Equal(1, goodResolveCalls);
        Assert.Equal(1, missingResolveCalls);
        Assert.Equal(2, withSockets.ExportedMeshCount);
        Assert.Equal(1, withSockets.FailedMeshCount);
        Assert.Equal(0, withSockets.OccupiedSocketCount);
        Assert.Equal(1, withSockets.EmptySocketCount);

        IReadOnlyList<ExportNodeDescriptor> rootChildren = withSockets.Scene.RootNode.Children!;
        Assert.DoesNotContain(rootChildren, n => n.Name == "doomed_wrapper");
        ExportNodeDescriptor partA = Assert.Single(rootChildren, n => n.Name == "part_a");
        Assert.Equal([1, 1], partA.Mesh!.Geometry.SubMeshes.Select(s => s.MaterialIndex).ToArray());
        ExportNodeDescriptor partB = Assert.Single(rootChildren, n => n.Name == "part_b");
        Assert.Equal([-1, -1], partB.Mesh!.Geometry.SubMeshes.Select(s => s.MaterialIndex).ToArray());
        ExportNodeDescriptor modLaser = Assert.Single(rootChildren, n => n.Name == "mod_laser");
        Assert.Null(modLaser.Mesh);
        Assert.False(modLaser.Extras!.Occupied);
        Assert.Equal("None", modLaser.Extras.SourceRenderer);

        // Case 2: IncludeEmptySockets = false -> emptyAfterFailSocket is also pruned
        CompiledSceneResult withoutSockets = ExportSnapshotPipeline.CompileScene(
            new CapturedSceneSnapshot("deferred_test_no_empty", root, [mat0, mat1], rootExtras, IncludeEmptySockets: false),
            Resolver);
        Assert.DoesNotContain(withoutSockets.Scene.RootNode.Children!, n => n.Name == "mod_laser");
        Assert.Equal(0, withoutSockets.EmptySocketCount);
    }

    [Fact]
    public void CompileToGlb_ZeroResolvedMeshes_ReturnsEmptyPayloadWithoutEncodingTextures()
    {
        var extras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "None");
        var missingQuery = new DeferredBundleMeshQuery(9001, "missing", 10, 1, 3);
        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("missing", CapturedMeshSource.Deferred(missingQuery), [0]),
            Extras: extras);

        var mat = new CapturedMaterialSnapshot(
            "unused_mat",
            MainTexture: new CapturedTextureRef(1, MakeSolidRgba(32, 32, 100, 100, 100, 255)));

        CompiledGlbResult result = ExportSnapshotPipeline.CompileToGlb(
            new CapturedSceneSnapshot("empty", root, [mat], extras),
            deferredMeshResolver: _ => null);

        Assert.Empty(result.GlbBytes);
        Assert.Equal(0, result.SceneResult.ExportedMeshCount);
        Assert.Equal(1, result.SceneResult.FailedMeshCount);
        Assert.Equal(0, result.SceneResult.UniquePngEncodeCount);
    }

    [Fact]
    public void ComputeDefaultParallelism_LeavesHeadroomAndClampsRange()
    {
        Assert.Equal(1, ExportPipelineOptions.ComputeDefaultParallelism(1));
        Assert.Equal(1, ExportPipelineOptions.ComputeDefaultParallelism(2));
        Assert.Equal(3, ExportPipelineOptions.ComputeDefaultParallelism(4));
        Assert.Equal(7, ExportPipelineOptions.ComputeDefaultParallelism(8));
        Assert.Equal(8, ExportPipelineOptions.ComputeDefaultParallelism(16));
        Assert.Equal(8, ExportPipelineOptions.ComputeDefaultParallelism(24));
    }

    [Fact]
    public void CompileScene_SkipsPngEncodingForUnreferencedMaterialsFromFailedDeferredMeshes()
    {
        var unusedTex = new CapturedTextureRef(7001, MakeSolidRgba(32, 32, 200, 100, 50, 255));
        var usedTex = new CapturedTextureRef(7002, MakeSolidRgba(32, 32, 10, 20, 30, 255));

        var failedOnlyMat = new CapturedMaterialSnapshot("failed_only", MainTexture: unusedTex);
        var survivingMat = new CapturedMaterialSnapshot("surviving", MainTexture: usedTex);

        var rootExtras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "None");
        var failedNode = new CapturedNodeSnapshot(
            "failed_part",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("missing", CapturedMeshSource.Deferred(new DeferredBundleMeshQuery(8001, "missing", 4, 1, 3)), [0]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));
        var survivingNode = new CapturedNodeSnapshot(
            "surviving_part",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("ok", CapturedMeshSource.Immediate(CreateQuad(0)), [1]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Extras: rootExtras,
            Children: [failedNode, survivingNode]);

        CompiledSceneResult compiled = ExportSnapshotPipeline.CompileScene(
            new CapturedSceneSnapshot("skip_unused_mat", root, [failedOnlyMat, survivingMat], rootExtras),
            deferredMeshResolver: _ => null);

        Assert.Equal(1, compiled.ExportedMeshCount);
        Assert.Equal(1, compiled.FailedMeshCount);
        Assert.Equal(1, compiled.UniquePngEncodeCount);
        Assert.Null(compiled.Scene.Materials[0].BaseColorPng);
        Assert.NotNull(compiled.Scene.Materials[1].BaseColorPng);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void CompileScene_ParallelExecution_UnwrapsExceptionsIdenticallyToSingleThreaded(int parallelism)
    {
        var validTex = new CapturedTextureRef(9001, MakeSolidRgba(8, 8, 100, 120, 140, 255));
        var wrongSizeMask = new CapturedTextureRef(9002, MakeSolidRgba(4, 4, 255, 255, 255, 255));

        var matOk = new CapturedMaterialSnapshot("ok_mat", MainTexture: validTex);
        var matBad = new CapturedMaterialSnapshot(
            "bad_mat",
            ApplyBaseTint: true,
            BaseTintLinear: new Vector3(0.5f, 0.5f, 0.5f),
            MainTexture: new CapturedTextureRef(9003, MakeSolidRgba(8, 8, 100, 120, 140, 255)),
            TintMaskTexture: wrongSizeMask);

        var twoSubMeshQuad = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2]), new(1, [0, 2, 3])]);

        var extras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "MeshRenderer");
        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("mesh", CapturedMeshSource.Immediate(twoSubMeshQuad), [0, 1]),
            Extras: extras);

        var snapshot = new CapturedSceneSnapshot("ex_parity", root, [matOk, matBad], extras);

        // Must throw ArgumentException directly (never AggregateException) in both 1T and parallel modes.
        Assert.Throws<ArgumentException>(() =>
            ExportSnapshotPipeline.CompileScene(
                snapshot,
                options: new ExportPipelineOptions(PngCompressionMode.Fast, MaxDegreeOfParallelism: parallelism)));
    }

    [Theory]
    [InlineData(PngCompressionMode.Fast)]
    [InlineData(PngCompressionMode.Compact)]
    public void CompileScene_ScanlineStreamedPngEncoding_IsByteIdenticalToTwoStepPackAndEncode(PngCompressionMode mode)
    {
        const int w = 23;
        const int h = 19;
        var albedo = MakeSyntheticPatternRgba(w, h, seed: 101);
        var tintMask = MakeSyntheticSpecRgba(w, h, seed: 102);
        var bump = MakeSyntheticNormalRgba(w, h, seed: 103);
        var spec = MakeSyntheticSpecRgba(w, h, seed: 104);
        var dzwSpec = MakeSyntheticPatternRgba(w, h, seed: 105);
        var mg = MakeSyntheticPatternRgba(w, h, seed: 106);

        var matTintedOpaque = new CapturedMaterialSnapshot(
            Name: "tinted_opaque",
            AlphaMode: MaterialAlphaMode.Opaque,
            BaseColorFactor: new Vector4(0.85f, 0.9f, 0.95f, 1f),
            IsEftSMap: true,
            ApplyBaseTint: true,
            BaseTintLinear: new Vector3(0.4f, 0.3f, 0.2f),
            Specularness: 1.15f,
            MainTexture: new CapturedTextureRef(1, albedo),
            TintMaskTexture: new CapturedTextureRef(2, tintMask),
            BumpTexture: new CapturedTextureRef(3, bump),
            SpecMapTexture: new CapturedTextureRef(4, spec));

        var matCutout = new CapturedMaterialSnapshot(
            Name: "smap_cutout",
            AlphaMode: MaterialAlphaMode.Mask,
            IsEftSMap: true,
            MainTexture: new CapturedTextureRef(1, albedo),
            AlignedSpecAlphaTexture: new CapturedTextureRef(4, spec));

        var matDzw = new CapturedMaterialSnapshot(
            Name: "dzw",
            AlphaMode: MaterialAlphaMode.Blend,
            IsDepthZwrite: true,
            OpacityScale: 0.65f,
            Glossness: 1.2f,
            MainTexture: new CapturedTextureRef(1, albedo),
            DepthZwriteSpecTexture: new CapturedTextureRef(5, dzwSpec));

        var matMg = new CapturedMaterialSnapshot(
            Name: "mg",
            AlphaMode: MaterialAlphaMode.Opaque,
            GlossMapScale: 0.8f,
            MetallicGlossTexture: new CapturedTextureRef(6, mg));

        var fourSubMeshQuad = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2]), new(1, [0, 1, 2]), new(2, [0, 1, 2]), new(3, [0, 1, 2])]);

        var extras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "MeshRenderer");
        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("mesh", CapturedMeshSource.Immediate(fourSubMeshQuad), [0, 1, 2, 3]),
            Extras: extras);

        CompiledSceneResult compiled = ExportSnapshotPipeline.CompileScene(
            new CapturedSceneSnapshot("parity", root, [matTintedOpaque, matCutout, matDzw, matMg], extras),
            options: new ExportPipelineOptions(mode, MaxDegreeOfParallelism: 2));

        // 0a: Tinted Opaque BaseColor
        byte[] expectedTinted = TextureChannelPacker.ApplyBaseTint(
            albedo, tintMask, new Vector3(0.85f, 0.9f, 0.95f), new Vector3(0.4f, 0.3f, 0.2f), stripAlpha: false, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgb24FromRgba(expectedTinted, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[0].BaseColorPng);

        // 0b: Normal Map
        byte[] expectedNorm = TextureChannelPacker.UnpackNormalMap(bump, NormalMapEncoding.UnityAgOrRg, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgb24FromRgba(expectedNorm, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[0].NormalPng);

        // 0c: EFT SMap MetallicRoughness
        byte[] expectedSmap = TextureChannelPacker.PackFromEftSMap(spec, specularness: 1.15f, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgb24FromRgba(expectedSmap, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[0].MetallicRoughnessPng);

        // 1: EFT SMap Cutout BaseColor (alpha replaced from _SpecMap.g)
        byte[] expectedCutout = TextureChannelPacker.ReplaceAlphaFromChannel(albedo, spec, sourceChannel: 1, alphaScale: 1f, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgba8Optimized(expectedCutout, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[1].BaseColorPng);

        // 2a: DepthZwrite Scaled Alpha BaseColor
        byte[] expectedDzwBc = TextureChannelPacker.ScaleAlpha(albedo, alphaScale: 0.65f, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgba8Optimized(expectedDzwBc, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[2].BaseColorPng);

        // 2b: DepthZwrite MetallicRoughness
        byte[] expectedDzwMr = TextureChannelPacker.PackFromEftDepthZwrite(dzwSpec, glossness: 1.2f, minRoughness: 0.05f, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgb24FromRgba(expectedDzwMr, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[2].MetallicRoughnessPng);

        // 3: MetallicGloss MetallicRoughness
        byte[] expectedMg = TextureChannelPacker.PackFromMetallicGlossMap(mg, glossScale: 0.8f, flipVertical: true);
        Assert.Equal(
            TextureChannelPacker.EncodePngRgb24FromRgba(expectedMg, w, h, mode, flipVertical: false),
            compiled.Scene.Materials[3].MetallicRoughnessPng);
    }

    [Fact]
    public void CompileScene_MeanAlphaDeduplication_DistinguishesSameKeyWithDifferentDimensions()
    {
        var texSmall = new CapturedTextureRef(42, MakeSolidRgba(4, 4, 128, 128, 128, 0));   // mean alpha = 0
        var texLarge = new CapturedTextureRef(42, MakeSolidRgba(8, 8, 128, 128, 128, 255)); // mean alpha = 1

        var matSmall = new CapturedMaterialSnapshot("smap_small", IsEftSMap: true, Glossness: 1f, MainTexture: texSmall);
        var matLarge = new CapturedMaterialSnapshot("smap_large", IsEftSMap: true, Glossness: 1f, MainTexture: texLarge);

        var twoSubMeshQuad = new DecodedMeshData(
            Positions: [new(0, 0, 0), new(1, 0, 0), new(1, 1, 0), new(0, 1, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0, 0), new(1, 0), new(1, 1), new(0, 1)],
            Uv1: null,
            Colors: null,
            SubMeshes: [new(0, [0, 1, 2]), new(1, [0, 2, 3])]);

        var extras = new InspectExportNodeExtras("tpl", "id", "root", "root", true, "MeshRenderer");
        var root = new CapturedNodeSnapshot(
            "root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("mesh", CapturedMeshSource.Immediate(twoSubMeshQuad), [0, 1]),
            Extras: extras);

        CompiledSceneResult compiled = ExportSnapshotPipeline.CompileScene(
            new CapturedSceneSnapshot("mean_alpha_dims", root, [matSmall, matLarge], extras));

        Assert.Equal(0f, compiled.Scene.Materials[0].SpecularFactor!.Value, precision: 4);
        Assert.Equal(0.55f, compiled.Scene.Materials[1].SpecularFactor!.Value, precision: 4);
    }

    [Fact]
    public void CompileToGlb_OpticGlassReticleDepthZwriteAndNonModSlots_FollowPhysicalContracts()
    {
        // Shader classification regression for CW FX/BackLens, ScopeLens, and Unlit/*
        Assert.True(ExportSnapshotPipeline.IsGlassOrOpticLensShader("CW FX/BackLens"));
        Assert.True(ExportSnapshotPipeline.IsGlassOrOpticLensShader("Custom/ScopeLens"));
        Assert.True(ExportSnapshotPipeline.IsGlassOrOpticLensShader("EFT/OpticGlass"));
        Assert.False(ExportSnapshotPipeline.IsGlassOrOpticLensShader("p0/Reflective/Bumped Specular SMap"));
        Assert.True(ExportSnapshotPipeline.IsUnlitShader("Unlit/Texture"));
        Assert.True(ExportSnapshotPipeline.IsUnlitShader("Universal Render Pipeline/Unlit"));

        // Reticle _MarkTex with uniformly opaque alpha=255 (RGB silhouette on black background):
        // pixel (0,0) is black (0,0,0,255) -> alpha must become 0; pixel (1,0) is red (255,0,0,255) -> alpha must stay 255
        var reticleOpaqueAlphaPixels = new byte[]
        {
            0, 0, 0, 255,       255, 0, 0, 255,
            0, 0, 0, 255,       255, 0, 0, 255,
        };
        var reticleMarkTex = new CapturedTextureRef(501, new RgbaImage(2, 2, reticleOpaqueAlphaPixels));
        var magTex = new CapturedTextureRef(502, MakeSolidRgba(2, 2, 80, 80, 80, 255));
        var smapMainWithGlossAlpha = new CapturedTextureRef(503, MakeSolidRgba(2, 2, 120, 120, 120, 40));

        var materials = new List<CapturedMaterialSnapshot>
        {
            // 0: Physical glass lens (Opaque + Alpha 1.0 + Transmission 0.92 + IOR 1.52)
            new(
                Name: "back_lens_glass",
                AlphaMode: MaterialAlphaMode.Opaque,
                BaseColorFactor: new Vector4(0.9f, 0.95f, 1f, 0.15f),
                IsGlassOrOptic: true),
            // 1: Reticle (Blend, NO Transmission/IOR, BaseColor alpha from _MarkTex luma, EmissiveStrength >= 1.5)
            new(
                Name: "scope_reticle",
                AlphaMode: MaterialAlphaMode.Blend,
                BaseColorFactor: new Vector4(1f, 0.1f, 0.1f, 1f),
                IsReticle: true,
                HasReticleMarkTexture: true,
                EmissiveFactor: Vector3.Zero,
                EmissiveTexture: reticleMarkTex),
            // 2: Windowed magazine (DepthZwriteDithered: NO uniform transmissionFactor)
            new(
                Name: "pmag_window",
                AlphaMode: MaterialAlphaMode.Blend,
                IsDepthZwrite: true,
                OpacityScale: 0.8f,
                MainTexture: magTex),
            // 3: SMap Mask material with missing _SpecMap: must NOT leak _MainTex.a (40) into transparency
            new(
                Name: "smap_missing_spec",
                AlphaMode: MaterialAlphaMode.Mask,
                IsEftSMap: true,
                NormalScale: 0f,
                MainTexture: smapMainWithGlossAlpha),
        };

        var rootExtras = new InspectExportNodeExtras("tpl_armor", "id_armor", "root", "root", true, "None", ["Front_plate", "patron_in_weapon"]);
        var quad0 = CreateQuad(0);
        var quad1 = CreateQuad(1);
        var quad2 = CreateQuad(2);
        var quad3 = CreateQuad(3);

        var frontPlateSocket = new CapturedNodeSnapshot(
            "Front_plate",
            new LocalTransform(new Vector3(0f, 0.1f, 0.05f), Quaternion.Identity, Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: true,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("plate_mesh", CapturedMeshSource.Immediate(quad0), [0]),
            Extras: new InspectExportNodeExtras("tpl_plate", "id_plate", "Front_plate", "root/Front_plate", true, "MeshRenderer"));

        var emptyChamberSocket = new CapturedNodeSnapshot(
            "patron_in_weapon",
            new LocalTransform(new Vector3(0f, 0.05f, 0.1f), Quaternion.Identity, Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Extras: new InspectExportNodeExtras("", "", "patron_in_weapon", "root/patron_in_weapon", false, "None"));

        var reticleNode = new CapturedNodeSnapshot(
            "reticle_plane",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("reticle_mesh", CapturedMeshSource.Immediate(quad1), [1]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var magNode = new CapturedNodeSnapshot(
            "mag_body",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("mag_mesh", CapturedMeshSource.Immediate(quad2), [2]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var smapNode = new CapturedNodeSnapshot(
            "smap_part",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("smap_mesh", CapturedMeshSource.Immediate(quad3), [3]),
            Extras: new InspectExportNodeExtras("tpl", "id", "", "root", true, "MeshRenderer"));

        var root = new CapturedNodeSnapshot(
            "armor_root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Extras: rootExtras,
            Children: [frontPlateSocket, emptyChamberSocket, reticleNode, magNode, smapNode]);

        CompiledGlbResult compiled = ExportSnapshotPipeline.CompileToGlb(
            new CapturedSceneSnapshot("wave2_contracts", root, materials, rootExtras, IncludeEmptySockets: true));

        Assert.Equal(1, compiled.SceneResult.OccupiedSocketCount);
        Assert.Equal(1, compiled.SceneResult.EmptySocketCount);
        Assert.Equal(0f, compiled.SceneResult.Scene.Materials[3].NormalScale);

        using var ms = new MemoryStream(compiled.GlbBytes);
        ModelRoot model = ModelRoot.ReadGLB(ms);

        // Non-mod_ sockets preserved (occupied Front_plate + empty patron_in_weapon)
        Node plate = Assert.Single(model.LogicalNodes, n => n.Name == "Front_plate");
        Assert.Equal("Front_plate", plate.Extras["inspectExport"]!["slotId"]!.GetValue<string>());
        Node chamber = Assert.Single(model.LogicalNodes, n => n.Name == "patron_in_weapon");
        Assert.Equal("patron_in_weapon", chamber.Extras["inspectExport"]!["slotId"]!.GetValue<string>());
        Assert.False(chamber.Extras["inspectExport"]!["occupied"]!.GetValue<bool>());

        // 0: Glass lens -> OPAQUE, Alpha=1.0, Transmission=0.92, IOR=1.52
        Material glass = Assert.Single(model.LogicalMaterials, m => m.Name == "back_lens_glass");
        Assert.Equal(AlphaMode.OPAQUE, glass.Alpha);
        Assert.InRange(MathF.Abs(glass.FindChannel("BaseColor")!.Value.Color.W - 1f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(glass.FindChannel("Transmission")!.Value.GetFactor("TransmissionFactor") - 0.92f), 0f, 1e-4f);
        Assert.InRange(MathF.Abs(glass.IndexOfRefraction - 1.52f), 0f, 1e-4f);

        // 1: Reticle -> BLEND, NO Transmission, BaseColor PNG has 0 alpha on black pixels and 255 on red pixels, EmissiveStrength >= 1.5
        Material reticle = Assert.Single(model.LogicalMaterials, m => m.Name == "scope_reticle");
        Assert.Equal(AlphaMode.BLEND, reticle.Alpha);
        Assert.Null(reticle.FindChannel("Transmission"));
        Assert.True(reticle.FindChannel("Emissive")!.Value.GetFactor("EmissiveStrength") >= 1.5f);
        byte[] reticleBcPng = reticle.FindChannel("BaseColor")!.Value.Texture.PrimaryImage.Content.Content.ToArray();
        (_, _, byte retColorType, byte[] retRgba) = DecodePngToRgba(reticleBcPng);
        Assert.Equal(6, retColorType); // RGBA8
        Assert.Equal(0, retRgba[3]);   // black pixel -> alpha 0
        Assert.Equal(255, retRgba[7]); // red reticle pixel -> alpha 255

        // 2: DepthZwrite windowed mag -> BLEND, NO Transmission
        Material pmag = Assert.Single(model.LogicalMaterials, m => m.Name == "pmag_window");
        Assert.Equal(AlphaMode.BLEND, pmag.Alpha);
        Assert.Null(pmag.FindChannel("Transmission"));

        // 3: SMap missing _SpecMap -> RGB24 PNG (colorType 2, alpha=255), never leaking _MainTex.a=40
        Material smapNoSpec = Assert.Single(model.LogicalMaterials, m => m.Name == "smap_missing_spec");
        byte[] smapBcPng = smapNoSpec.FindChannel("BaseColor")!.Value.Texture.PrimaryImage.Content.Content.ToArray();
        (_, _, byte smapColorType, byte[] smapRgba) = DecodePngToRgba(smapBcPng);
        Assert.Equal(2, smapColorType); // RGB24 (opaque alpha)
        Assert.Equal(255, smapRgba[3]);
    }

    [Fact]
    public void Benchmark_ParallelFastAndCompactEncoding_MeasuresBeforeAndAfterTimings()
    {
        // 4 materials x 3 maps = 12 unique 1024x1024 textures (realistic mid/large modded weapon subset)
        const int texSize = 1024;
        var materials = new List<CapturedMaterialSnapshot>(4);
        var children = new List<CapturedNodeSnapshot>(4);
        for (int m = 0; m < 4; m++)
        {
            materials.Add(new CapturedMaterialSnapshot(
                Name: $"weapon_part_mat_{m}",
                AlphaMode: MaterialAlphaMode.Opaque,
                IsEftSMap: true,
                Specularness: 1.1f,
                Glossness: 0.95f,
                MainTexture: new CapturedTextureRef(100 + m * 3, MakeSyntheticPatternRgba(texSize, texSize, seed: 10 + m)),
                BumpTexture: new CapturedTextureRef(101 + m * 3, MakeSyntheticNormalRgba(texSize, texSize, seed: 20 + m)),
                SpecMapTexture: new CapturedTextureRef(102 + m * 3, MakeSyntheticSpecRgba(texSize, texSize, seed: 30 + m))));

            children.Add(new CapturedNodeSnapshot(
                Name: $"mod_part_{m}",
                UnityLocalTransform: new LocalTransform(new Vector3(0f, m * 0.1f, 0f), Quaternion.Identity, Vector3.One),
                IsRoot: false,
                IsSocket: true,
                HasContainedSlotItem: true,
                SourceRenderer: "MeshRenderer",
                Mesh: new CapturedMeshSnapshot($"mesh_{m}", CapturedMeshSource.Immediate(CreateQuad(m)), [m]),
                Extras: new InspectExportNodeExtras($"tpl_{m}", $"id_{m}", $"mod_part_{m}", $"root/mod_part_{m}", true, "MeshRenderer")));
        }

        var rootExtras = new InspectExportNodeExtras("tpl_root", "id_root", "root", "root", true, "None");
        var root = new CapturedNodeSnapshot(
            "weapon_bench_root",
            LocalTransform.Identity,
            IsRoot: true,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "None",
            Extras: rootExtras,
            Children: children);
        var snapshot = new CapturedSceneSnapshot("weapon_bench", root, materials, rootExtras);

        // Warmup JIT on a tiny compile
        _ = ExportSnapshotPipeline.CompileToGlb(CreateFullFeatureWeaponSnapshot(texSize: 8));

        var swBaseline = Stopwatch.StartNew();
        CompiledGlbResult baseline = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Compact, MaxDegreeOfParallelism: 1));
        swBaseline.Stop();

        var swCompactPar = Stopwatch.StartNew();
        CompiledGlbResult compactParallel = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Compact, MaxDegreeOfParallelism: 0));
        swCompactPar.Stop();

        var swFastPar = Stopwatch.StartNew();
        CompiledGlbResult fastParallel = ExportSnapshotPipeline.CompileToGlb(
            snapshot,
            options: new ExportPipelineOptions(PngCompressionMode.Fast, MaxDegreeOfParallelism: 0));
        swFastPar.Stop();

        _output.WriteLine(
            $"12x 1024x1024 textures | " +
            $"Baseline (1T Compact): encode={baseline.MaterialEncodeMs} ms, total={swBaseline.ElapsedMilliseconds} ms, size={baseline.GlbBytes.Length / 1024} KB | " +
            $"Parallel Compact: encode={compactParallel.MaterialEncodeMs} ms, total={swCompactPar.ElapsedMilliseconds} ms, size={compactParallel.GlbBytes.Length / 1024} KB | " +
            $"Parallel Fast: encode={fastParallel.MaterialEncodeMs} ms, total={swFastPar.ElapsedMilliseconds} ms, size={fastParallel.GlbBytes.Length / 1024} KB");

        Assert.Equal(12, fastParallel.SceneResult.UniquePngEncodeCount);
        Assert.Equal(baseline.GlbBytes.Length, compactParallel.GlbBytes.Length);
        Assert.True(
            fastParallel.MaterialEncodeMs < baseline.MaterialEncodeMs,
            $"Expected Parallel Fast ({fastParallel.MaterialEncodeMs} ms) to encode faster than 1T Compact baseline ({baseline.MaterialEncodeMs} ms).");
    }

    private static CapturedSceneSnapshot CreateFullFeatureWeaponSnapshot(int texSize)
    {
        var albedo1 = new CapturedTextureRef(1, MakeSyntheticPatternRgba(texSize, texSize, seed: 1));
        var bump1 = new CapturedTextureRef(2, MakeSyntheticNormalRgba(texSize, texSize, seed: 2));
        var spec1 = new CapturedTextureRef(3, MakeSyntheticSpecRgba(texSize, texSize, seed: 3));
        var tintMask = new CapturedTextureRef(4, MakeSyntheticSpecRgba(texSize, texSize, seed: 4));
        var dzwSpec = new CapturedTextureRef(5, MakeSyntheticPatternRgba(texSize, texSize, seed: 5));
        var mgTex = new CapturedTextureRef(6, MakeSyntheticPatternRgba(texSize, texSize, seed: 6));
        var emissiveTex = new CapturedTextureRef(7, MakeSyntheticPatternRgba(texSize, texSize, seed: 7));

        var materials = new List<CapturedMaterialSnapshot>
        {
            // 0: EFT SMap + BaseTint + TintMask
            new(
                Name: "smap_tinted",
                AlphaMode: MaterialAlphaMode.Opaque,
                BaseColorFactor: new Vector4(0.9f, 0.9f, 0.9f, 1f),
                IsEftSMap: true,
                ApplyBaseTint: true,
                BaseTintLinear: new Vector3(0.4f, 0.35f, 0.25f),
                Specularness: 1.12f,
                Glossness: 1.0f,
                SpecularColorFactor: new Vector3(0.75f, 0.75f, 0.75f),
                MainTexture: albedo1,
                SpecMapTexture: spec1,
                TintMaskTexture: tintMask,
                BumpTexture: bump1,
                Extras: new InspectExportMaterialExtras("p0/Reflective/Bumped Specular SMap", 2000, ["_MainTex", "_BumpMap", "_SpecMap", "_TintMask"], ["_Specularness"], [1.12])),
            // 1: EFT SMap Cutout (alpha from _SpecMap.g)
            new(
                Name: "smap_cutout",
                AlphaMode: MaterialAlphaMode.Mask,
                AlphaCutoff: 0.4f,
                DoubleSided: true,
                IsEftSMap: true,
                Specularness: 0.9f,
                MainTexture: albedo1,
                SpecMapTexture: spec1,
                AlignedSpecAlphaTexture: spec1,
                BumpTexture: bump1),
            // 2: EFT DepthZwrite (windowed mag / clear polymer)
            new(
                Name: "mag_depth_zwrite",
                AlphaMode: MaterialAlphaMode.Blend,
                IsDepthZwrite: true,
                OpacityScale: 0.65f,
                Glossness: 1.1f,
                SpecPower: 0.6f,
                MainTexture: albedo1,
                DepthZwriteSpecTexture: dzwSpec),
            // 3: Unity Standard MetallicGlossMap
            new(
                Name: "standard_mg",
                AlphaMode: MaterialAlphaMode.Opaque,
                GlossMapScale: 0.8f,
                MainTexture: albedo1,
                MetallicGlossTexture: mgTex),
            // 4: Optic glass (dark _SpecColor falls back to _ReflectColor)
            new(
                Name: "optic_glass",
                AlphaMode: MaterialAlphaMode.Blend,
                BaseColorFactor: new Vector4(0.85f, 0.92f, 1f, 0.95f),
                IsGlassOrOptic: true,
                SpecularColorFactor: new Vector3(0.01f, 0.01f, 0.01f),
                ReflectColorLinear: new Vector3(0.8f, 0.85f, 0.9f)),
            // 5: Reticle with _MarkTex fallback
            new(
                Name: "optic_reticle",
                AlphaMode: MaterialAlphaMode.Blend,
                BaseColorFactor: new Vector4(1f, 0.1f, 0.1f, 1f),
                IsReticle: true,
                HasReticleMarkTexture: true,
                EmissiveFactor: Vector3.Zero,
                EmissiveTexture: emissiveTex),
            // 6: EFT Legacy Bumped Specular
            new(
                Name: "legacy_spec",
                AlphaMode: MaterialAlphaMode.Opaque,
                IsEftLegacySpec: true,
                Shininess: 0.12f,
                SpecPower: 0.9f,
                MainTexture: albedo1),
            // 7: Generic Standard fallback + emissive
            new(
                Name: "generic_emissive",
                AlphaMode: MaterialAlphaMode.Opaque,
                FallbackMetallic: 0.2f,
                FallbackRoughness: 0.5f,
                EmissiveFactor: new Vector3(0.5f, 1.0f, 0.2f),
                EmissiveTexture: emissiveTex),
        };

        var rootExtras = new InspectExportNodeExtras("tpl_root", "id_root", "root", "root", true, "None", ["mod_reciever", "mod_scope", "mod_tactical"]);

        var muzzle = new CapturedNodeSnapshot(
            "mod_muzzle",
            new LocalTransform(new Vector3(0f, -0.54f, 0.05f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-0.2f, 0.1f, 0.35f)), Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: true,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("muzzle_mesh", CapturedMeshSource.Immediate(CreateQuad(1, withBlackVertexColors: true)), [1]),
            Extras: new InspectExportNodeExtras("tpl_muz", "id_muz", "mod_muzzle", "root/mod_reciever/mod_muzzle", true, "MeshRenderer"));

        var receiverBody = new CapturedNodeSnapshot(
            "reciever_body",
            LocalTransform.Identity,
            IsRoot: false,
            IsSocket: false,
            HasContainedSlotItem: false,
            SourceRenderer: "MeshRenderer",
            Mesh: new CapturedMeshSnapshot("rec_mesh", CapturedMeshSource.Immediate(CreateQuad(0, withBlackVertexColors: true)), [0]),
            Extras: new InspectExportNodeExtras("tpl_rec", "id_rec", "", "root/mod_reciever", true, "MeshRenderer"),
            Children: [muzzle]);

        var receiverSocket = new CapturedNodeSnapshot(
            "mod_reciever",
            new LocalTransform(new Vector3(0f, -0.41f, -0.05f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.05f, 0.18f, -0.07f)), Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: true,
            SourceRenderer: "None",
            Extras: new InspectExportNodeExtras("tpl_rec", "id_rec", "mod_reciever", "root/mod_reciever", true, "None", ["mod_muzzle"]),
            Children: [receiverBody]);

        var scopeSocket = new CapturedNodeSnapshot(
            "mod_scope",
            new LocalTransform(new Vector3(0f, 0.12f, 0.08f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.12f, -0.05f, 0.03f)), Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: true,
            SourceRenderer: "None",
            Extras: new InspectExportNodeExtras("tpl_scope", "id_scope", "mod_scope", "root/mod_scope", true, "None"),
            Children:
            [
                new CapturedNodeSnapshot(
                    "scope_body",
                    LocalTransform.Identity,
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("scope_body_mesh", CapturedMeshSource.Immediate(CreateQuad(0)), [2]),
                    Extras: new InspectExportNodeExtras("tpl_scope", "id_scope", "", "root/mod_scope", true, "MeshRenderer")),
                new CapturedNodeSnapshot(
                    "scope_lens",
                    new LocalTransform(new Vector3(0f, 0.02f, 0f), Quaternion.Identity, Vector3.One),
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("scope_lens_mesh", CapturedMeshSource.Immediate(CreateQuad(0, size: 0.05f)), [4]),
                    Extras: new InspectExportNodeExtras("tpl_scope", "id_scope", "", "root/mod_scope", true, "MeshRenderer")),
                new CapturedNodeSnapshot(
                    "scope_reticle",
                    new LocalTransform(new Vector3(0f, 0.01f, 0f), Quaternion.Identity, Vector3.One),
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("scope_reticle_mesh", CapturedMeshSource.Immediate(CreateQuad(0, size: 0.03f)), [5]),
                    Extras: new InspectExportNodeExtras("tpl_scope", "id_scope", "", "root/mod_scope", true, "MeshRenderer")),
            ]);

        var extraParts = new CapturedNodeSnapshot(
            "mod_tactical",
            new LocalTransform(new Vector3(0.04f, -0.2f, 0.02f), Quaternion.Identity, Vector3.One),
            IsRoot: false,
            IsSocket: true,
            HasContainedSlotItem: true,
            SourceRenderer: "None",
            Extras: new InspectExportNodeExtras("tpl_tac", "id_tac", "mod_tactical", "root/mod_tactical", true, "None"),
            Children:
            [
                new CapturedNodeSnapshot(
                    "tac_body",
                    LocalTransform.Identity,
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("tac_mesh", CapturedMeshSource.Immediate(CreateQuad(0)), [3]),
                    Extras: new InspectExportNodeExtras("tpl_tac", "id_tac", "", "root/mod_tactical", true, "MeshRenderer")),
                new CapturedNodeSnapshot(
                    "tac_switch",
                    new LocalTransform(new Vector3(0.01f, 0f, 0f), Quaternion.Identity, Vector3.One),
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("tac_switch_mesh", CapturedMeshSource.Immediate(CreateQuad(0, size: 0.04f)), [6]),
                    Extras: new InspectExportNodeExtras("tpl_tac", "id_tac", "", "root/mod_tactical", true, "MeshRenderer")),
                new CapturedNodeSnapshot(
                    "tac_led",
                    new LocalTransform(new Vector3(-0.01f, 0f, 0f), Quaternion.Identity, Vector3.One),
                    IsRoot: false,
                    IsSocket: false,
                    HasContainedSlotItem: false,
                    SourceRenderer: "MeshRenderer",
                    Mesh: new CapturedMeshSnapshot("tac_led_mesh", CapturedMeshSource.Immediate(CreateQuad(0, size: 0.02f)), [7]),
                    Extras: new InspectExportNodeExtras("tpl_tac", "id_tac", "", "root/mod_tactical", true, "MeshRenderer")),
            ]);

        // Tarkov boilerplate wrappers to exercise FlattenWrappers + GroupAttachmentSubParts + CenterAtOrigin
        var weaponWrapper = new CapturedNodeSnapshot("weapon", LocalTransform.Identity, false, false, false, "None", Children: [receiverSocket, scopeSocket, extraParts]);
        var animWrapper = new CapturedNodeSnapshot("Weapon_root_anim", LocalTransform.Identity, false, false, false, "None", Children: [weaponWrapper]);
        var rootWrapper = new CapturedNodeSnapshot(
            "Weapon_root",
            new LocalTransform(new Vector3(-0.13f, -0.05f, -0.01f), Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.4f, -0.25f, 0.15f)), Vector3.One),
            false, false, false, "None",
            Children: [animWrapper]);
        var genWrapper = new CapturedNodeSnapshot("weapon_m4a1_model.generated(Clone)", LocalTransform.Identity, false, false, false, "None", Children: [rootWrapper]);
        var containerRoot = new CapturedNodeSnapshot("weapon_m4a1_container", LocalTransform.Identity, true, false, false, "None", Extras: rootExtras, Children: [genWrapper]);

        return new CapturedSceneSnapshot("weapon_m4a1", containerRoot, materials, rootExtras);
    }

    private static DecodedMeshData CreateQuad(int subMeshMaterialIndex, float size = 0.2f, bool withBlackVertexColors = false) =>
        new(
            Positions: [new(0, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0)],
            Normals: [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ],
            Uv0: [new(0.1f, 0.2f), new(0.9f, 0.2f), new(0.9f, 0.8f), new(0.1f, 0.8f)],
            Uv1: null,
            Colors: withBlackVertexColors ? [new(0, 0, 0, 1), new(0, 0, 0, 1), new(0, 0, 0, 1), new(0, 0, 0, 1)] : null,
            SubMeshes: [new(subMeshMaterialIndex, [0, 1, 2, 0, 2, 3])]);

    private static RgbaImage MakeSolidRgba(int w, int h, byte r, byte g, byte b, byte a)
    {
        var px = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            px[i * 4 + 0] = r;
            px[i * 4 + 1] = g;
            px[i * 4 + 2] = b;
            px[i * 4 + 3] = a;
        }
        return new RgbaImage(w, h, px);
    }

    private static RgbaImage MakeSyntheticPatternRgba(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                int panel = ((x >> 6) ^ (y >> 6)) & 3;
                int grain = rng.Next(9) - 4;
                data[o + 0] = (byte)Math.Clamp(50 + panel * 15 + grain, 0, 255);
                data[o + 1] = (byte)Math.Clamp(55 + panel * 12 + grain, 0, 255);
                data[o + 2] = (byte)Math.Clamp(60 + panel * 10 + grain, 0, 255);
                data[o + 3] = (byte)Math.Clamp(160 + grain * 3, 0, 255);
            }
        }
        return new RgbaImage(w, h, data);
    }

    private static RgbaImage MakeSyntheticNormalRgba(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                data[o + 0] = 255;
                data[o + 1] = (byte)Math.Clamp(128 + (rng.Next(5) - 2), 0, 255);
                data[o + 2] = 128;
                data[o + 3] = (byte)Math.Clamp(128 + (rng.Next(5) - 2), 0, 255);
            }
        }
        return new RgbaImage(w, h, data);
    }

    private static RgbaImage MakeSyntheticSpecRgba(int w, int h, int seed)
    {
        var rng = new Random(seed);
        var data = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                data[o + 0] = (byte)Math.Clamp(80 + (((x >> 5) + (y >> 5)) & 3) * 20 + rng.Next(5), 0, 255);
                data[o + 1] = (byte)((x + y) % 2 == 0 ? 255 : 180);
                data[o + 2] = 0;
                data[o + 3] = 255;
            }
        }
        return new RgbaImage(w, h, data);
    }

    private static (int Width, int Height, byte ColorType, byte[] Rgba) DecodePngToRgba(byte[] png)
    {
        int offset = 8;
        int width = 0;
        int height = 0;
        byte colorType = 0;
        using var idat = new MemoryStream();
        while (offset < png.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            string type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, (int)len);
            if (type == "IHDR")
            {
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                colorType = data[9];
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            offset += 12 + (int)len;
        }

        int bpp = colorType == 2 ? 3 : colorType == 6 ? 4 : throw new InvalidDataException($"Unexpected color type {colorType}");
        int rowBytes = width * bpp;
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var rawMs = new MemoryStream();
        zlib.CopyTo(rawMs);
        byte[] raw = rawMs.ToArray();

        var recon = new byte[height * rowBytes];
        for (int y = 0; y < height; y++)
        {
            byte filter = raw[y * (1 + rowBytes)];
            int srcRow = y * (1 + rowBytes) + 1;
            int dstRow = y * rowBytes;
            for (int x = 0; x < rowBytes; x++)
            {
                byte cur = raw[srcRow + x];
                byte a = x >= bpp ? recon[dstRow + x - bpp] : (byte)0;
                byte b = y > 0 ? recon[dstRow - rowBytes + x] : (byte)0;
                byte c = (x >= bpp && y > 0) ? recon[dstRow - rowBytes + x - bpp] : (byte)0;
                recon[dstRow + x] = filter switch
                {
                    0 => cur,
                    1 => (byte)(cur + a),
                    2 => (byte)(cur + b),
                    3 => (byte)(cur + ((a + b) >> 1)),
                    4 => (byte)(cur + PaethPredictor(a, b, c)),
                    _ => throw new InvalidDataException($"Unsupported PNG filter {filter}"),
                };
            }
        }

        if (bpp == 4) return (width, height, colorType, recon);
        var rgbaOut = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgbaOut[i * 4 + 0] = recon[i * 3 + 0];
            rgbaOut[i * 4 + 1] = recon[i * 3 + 1];
            rgbaOut[i * 4 + 2] = recon[i * 3 + 2];
            rgbaOut[i * 4 + 3] = 255;
        }
        return (width, height, colorType, rgbaOut);
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
