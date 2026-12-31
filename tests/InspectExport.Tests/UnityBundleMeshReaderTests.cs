using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InspectExport.Core;
using Xunit;

namespace InspectExport.Tests;

public class UnityBundleMeshReaderTests
{
    [Fact]
    public void DecompressLz4Block_DecodesLiteralsAndOverlappingMatch()
    {
        // "ABCDABCDABCD": 4 literals "ABCD", match offset=4, matchLen=8 (4 + 4)
        byte[] compressed = [0x44, (byte)'A', (byte)'B', (byte)'C', (byte)'D', 0x04, 0x00];
        byte[] result = UnityBundleMeshReader.DecompressLz4Block(compressed, 12);
        Assert.Equal("ABCDABCDABCD", Encoding.ASCII.GetString(result));
    }

    [Fact]
    public void ReadMeshes_ParsesSyntheticV23BundleWithInlineVertexDataAndChannelFlags()
    {
        // Build a synthetic Unity 6000.5 v23 UnityFS bundle with 1 triangle:
        // Stream 0: Position Float32x3 (off 0), Normal Float16x4 with upper-nibble flag 0x34 (off 12), UV0 Float32x2 (off 20) => stride 28
        byte[] vb = new byte[3 * 28];
        WriteVertex(vb, 0, new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 0f));
        WriteVertex(vb, 1, new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(1f, 0f));
        WriteVertex(vb, 2, new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 1f));

        byte[] ib = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(4, 2), 2);

        byte[] bundle = BuildSyntheticV23Bundle(
            meshName: "synthetic_part_LOD0",
            vertexCount: 3,
            vertexBytes: vb,
            indexBytes: ib,
            useResS: false,
            lz4Compress: false);

        IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshes(bundle);
        Assert.Single(meshes);

        ParsedBundleMesh mesh = meshes[0];
        Assert.Equal("synthetic_part_LOD0", mesh.Name);
        Assert.Equal(3, mesh.VertexCount);
        Assert.Equal(1, mesh.SubMeshCount);
        Assert.Equal(3, mesh.FirstSubMeshIndexCount);
        Assert.Equal(new Vector3(1f, 0f, 0f), mesh.Geometry.Positions[1]);
        Assert.NotNull(mesh.Geometry.Normals);
        Assert.Equal(1f, mesh.Geometry.Normals![0].Z, precision: 3);
        Assert.NotNull(mesh.Geometry.Uv0);
        Assert.Equal(new Vector2(0f, 1f), mesh.Geometry.Uv0![2]);
        Assert.Equal([0, 1, 2], mesh.Geometry.SubMeshes[0].Indices);
    }

    [Fact]
    public void ReadMeshes_ParsesSyntheticV23BundleWithResSAndLz4Compression()
    {
        byte[] vb = new byte[3 * 28];
        WriteVertex(vb, 0, new Vector3(-0.5f, 0.25f, 0.1f), new Vector3(0f, 1f, 0f), new Vector2(0.25f, 0.75f));
        WriteVertex(vb, 1, new Vector3(0.5f, 0.25f, 0.1f), new Vector3(0f, 1f, 0f), new Vector2(0.75f, 0.75f));
        WriteVertex(vb, 2, new Vector3(0f, 0.75f, 0.1f), new Vector3(0f, 1f, 0f), new Vector2(0.5f, 0.25f));

        byte[] ib = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(4, 2), 2);

        byte[] bundle = BuildSyntheticV23Bundle(
            meshName: "streamed_lz4_LOD0",
            vertexCount: 3,
            vertexBytes: vb,
            indexBytes: ib,
            useResS: true,
            lz4Compress: true);

        IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshes(bundle);
        Assert.Single(meshes);
        Assert.Equal("streamed_lz4_LOD0", meshes[0].Name);
        Assert.Equal(new Vector3(-0.5f, 0.25f, 0.1f), meshes[0].Geometry.Positions[0]);

        // Round-trip directly into GltfExportBuilder
        var rootExtras = new InspectExportNodeExtras("tpl_test", "item_test", "root", "root", true, "MeshRenderer");
        var scene = new ExportSceneDescriptor(
            "bundle_roundtrip",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor(meshes[0].Name, meshes[0].Geometry)),
            [new ExportMaterialDescriptor("mat0")],
            rootExtras);
        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        Assert.True(glb.Length > 200);
        Assert.Equal("glTF", Encoding.ASCII.GetString(glb, 0, 4));
    }

    [Fact]
    public void ReadMeshes_RejectsInvalidSignature()
    {
        byte[] bad = Encoding.ASCII.GetBytes("NotUnityFS\0extra");
        Assert.Throws<InvalidDataException>(() => UnityBundleMeshReader.ReadMeshes(bad));
    }

    [Fact]
    public void LzmaDecoder_DecodesRealPythonLzma1Vectors_IncludingWraparoundLongMatchesAndNonZeroLpPb()
    {
        // Vector 1: Unity default lc=3, lp=0, pb=2, dictSize=4096, uncompressed=12000 (> dictSize wraparound)
        byte[] expected1 = BuildDeterministicLzmaTestPayload(12000);
        byte[] comp1 = Convert.FromBase64String(
            "XQAQAAAAJJuKZyJYV71udJZMcW21w67Py8QaMAlgqF6Lwjba1sHfVO6PwsF3UzQDoegHjz3JF5PNfWnd4W3tJGRt9N2kZN9R1nslqPk3QpbpDsGOy6gZzALV0EXMqVY1y43zRCIHQ9oQ/9bADlBrmNcp2Ky9a8jSZrLaHxpcbpXbysptGufoY5CPh/JM1/z1ys7Ze3Co6pFWyEJDTVur2UakL3aOabtR+XzeUSnDbCXWKaYp7f3hC95nFpX1pVi4OTOV3etrLxwlPY8VD6tBSpgA0i/n7746Gunz696JXRkBqC8alMcdZ9mi9uDHYmPuaW/G7EvVzRQHcEO6kRzbA92WfWyQ8Kk77GzdY/txtGWLNrDwI4sxbeVvnev1/q6CpZGrDT1vxnQgTdrJjnkgFMOcmajTsS8OVoiNRn6ii8Dtncvz4U7XZUA1dPhz6ahT83KQZjrRuRc6X175/ycien8eBKplAJx+/r/5B62CGvEN/fUza1GvVatwxlqbmUB8qFL5Qe+9QaOK2x6B23M12p14plZfbKdIV/QItfNO0NlAFODvGQQSrLt13lZa5tBiMZMv2fyexXyb0s+QzH/2EcSN2grvyHHOzdonSUsYVPDSEeIgxA8dpWmw9rSL+TIGTaNApCuABilRMWmc/DrTBMgrC0cbFPNrIavjnZSGkN8hLcsX4RbIaaQQ99LUmgo27qiPQ41BOqUuvtqEaGY8z7AFrA/jZk0Y6eLh5hVj3Kyod16kukZmoIMCS2/Wn9qvGaJ71lEpFYHKtOWdPQpd1Zm/1H4WbLX/MmZGHLuOWN08oApV8CtsNMx8JKcy627/UJKWNfQO3fdTHjw/b61H5mdnAIL9XGwoREg9EgkKgoNIM2vSDg/IikLydM9ETP//upsDVg==");
        byte[] actual1 = LzmaDecoder.Decompress(comp1, expected1.Length);
        Assert.Equal(expected1, actual1);

        // Vector 2: Non-zero lp/pb (lc=2, lp=2, pb=1, dictSize=8192, uncompressed=4096)
        byte[] expected2 = BuildDeterministicLzmaTestPayload(4096);
        byte[] comp2 = Convert.FromBase64String(
            "QQAgAAAAJJuK2nVSBZJ5aKzgbG+FKOj0JD5ZNgynirmnGTgyKuBxH+nZAEQ8VzJJj8N8/oYX8uuzqeFFPx7c+ehT/MwM8/WFRDVBdi6FIfwh2ft0VACtXskhCJJkx0SbnxoaQXoITy9AiBXg8etVSJ+ZXdhaXCHFCvOi1HgmC/CIk7s54qlyHiAw44n4l9hR5w6UENu2DAqHfTj3+0TqahTo0SCc9nbcaS0tp+uUTk4zGFSJpwQzMztmFIFBVfzOdBeA+LNjcOSQsimXY8LIjfzigFuViKXX0uiPYkOlseDHCAEKL42nb20E6Ll++3pT6w==");
        byte[] actual2 = LzmaDecoder.Decompress(comp2, expected2.Length);
        Assert.Equal(expected2, actual2);

        // Vector 3: Tiny 172-byte header with 8 MB dictSize (verifies 5-byte UnityFS props framing & zero 8 MB alloc)
        byte[] expected3 = [.. Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("UnityFS_Header_Small_Block_", 4))), .. Enumerable.Range(0, 64).Select(i => (byte)i)];
        byte[] comp3 = Convert.FromBase64String(
            "XQAAgAAAKpuJJ3hhJfTE6kbtafv4WP+rhiu5bIiGLmyACQFwMX/BbwKOA3vyXZbj9BlzM9DDV8euvKDEM4HjNJLxS6gApN9FO6icwmeruOOPQKGUb8WfldB6EaB3QQqjvWNWBf/6gqAA");
        byte[] actual3 = LzmaDecoder.Decompress(comp3, expected3.Length);
        Assert.Equal(expected3, actual3);
    }

    [Fact]
    public void LzmaDecoder_RejectsMalformedOrTruncatedStreams()
    {
        Assert.Throws<InvalidDataException>(() => LzmaDecoder.Decompress([0x5D, 0x00], 10));
        Assert.Throws<InvalidDataException>(() => LzmaDecoder.Decompress([0xFF, 0x00, 0x10, 0x00, 0x00, 0x00, 0, 0, 0, 0], 10));
        // Invalid non-zero leading range coder byte
        Assert.Throws<InvalidDataException>(() => LzmaDecoder.Decompress([0x5D, 0x00, 0x10, 0x00, 0x00, 0x01, 0, 0, 0, 0], 10));
        // Truncated valid vector
        byte[] comp3 = Convert.FromBase64String(
            "XQAAgAAAKpuJJ3hhJfTE6kbtafv4WP+rhiu5bIiGLmyACQFwMX/BbwKOA3vyXZbj9BlzM9DDV8euvKDEM4HjNJLxS6gApN9FO6icwmeruOOPQKGUb8WfldB6EaB3QQqjvWNWBf/6gqAA");
        Assert.Throws<InvalidDataException>(() => LzmaDecoder.Decompress(comp3.AsSpan(0, 20), 172));
    }

    [Fact]
    public void ReadMeshes_ParsesLzmaCompressedUnityFsBundle()
    {
        // Complete synthetic UnityFS v8 bundle where both blocksInfo (flag 0x41) and data block (flag 1)
        // are compressed with real Python stdlib lzma (FORMAT_RAW, FILTER_LZMA1, 5-byte UnityFS props).
        byte[] lzmaBundle = Convert.FromBase64String(
            "VW5pdHlGUwAAAAAINS54LngANjAwMC41LjdmMQAAAAAAAAAAAAAAACsAAAA/AAAAQQAAAAAAAAAAAAAAAAAAAF0AEAAAAABm2meQNIdoYKDTU1/nQ8U8a3H0SG1kSc26xFi5+FP///aPsABdABAAAAAAbAFD+nDRliJL9jkheCYYuJU8pDIyyBgt/FARVfeG1EPC/sReKQFGrXR5zZnbqObnbkznAYbcfcQWX093diX3fRw6tWaYyLjiJyerqy3tH5MQQcHXFcM41I8/Co8laieNf/6dWRBxgSxcCpIX5S+8rg89FbAmDAYUm7McWIXVheSI0hbz/0fvkwHHkcIhyA/Tb286Ji/k8nKANgyRlFWOVQK3wP4yt4AdfJkfpQRoKmopMCa0NZ2Ep71/M/r/APhzvr6CDTEqZkbyky7eDyrg8i7ZraIhcpjU6vh6Yp9kfdrrs+GyipGvdUqtD5LJd9YB4knOybXcyauk8tLyB6GCwSCh0Px33o7aq8sN7gel/5lNFxVDWeLWfLGWrTV870aNhe20TrXzFWCDBODpJmB+jFxXp62rpp27Hi4d9Bykna3A14vkObOdA7Lvq6XiygfSMM5n1kLTD3W2ImGqowTrMifpSmytXM3QMyX1kgyaJbRHj9JmKzWHH84OBATf+/gpCOXh3ate/Kjzjg6XU845UXXS/IS26/sh049vLEj+hI6VXfXasEHzwjb2B9kEJlWtntW5VsASepY6xNT+7/hZ");

        var warnings = new List<string>();
        IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshes(lzmaBundle, warnings.Add);

        Assert.Empty(warnings);
        ParsedBundleMesh mesh = Assert.Single(meshes);
        Assert.Equal("lzma_bundle_LOD0", mesh.Name);
        Assert.Equal(3, mesh.VertexCount);
        Assert.Equal(new Vector3(2f, 0f, 0f), mesh.Geometry.Positions[1]);
        Assert.Equal(new Vector3(0f, 3f, 0f), mesh.Geometry.Positions[2]);
    }

    [Fact]
    public void ReadMeshes_IsolatesCorruptMeshAndSkipsNonSerializedSidecarNodes()
    {
        byte[] vb = new byte[3 * 28];
        WriteVertex(vb, 0, new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 0f));
        WriteVertex(vb, 1, new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(1f, 0f));
        WriteVertex(vb, 2, new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 1f));

        byte[] ib = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(ib.AsSpan(4, 2), 2);

        // Build a bundle with 2 meshes (mesh 0 has out-of-bounds stream offset -> throws; mesh 1 is valid)
        // plus an arbitrary non-SerializedFile sidecar node (flags == 0) containing garbage bytes.
        byte[] bundle = BuildSyntheticMultiMeshBundle(
            [
                new SyntheticMeshSpec("broken_mesh", 3, vb, ib, UseResS: true, StreamOffset: 999999),
                new SyntheticMeshSpec("valid_mesh_LOD0", 3, vb, ib, UseResS: false, StreamOffset: 0),
            ],
            resSBytes: [.. new byte[16], .. vb],
            includeGarbageSidecarNode: true);

        var warnings = new List<string>();
        IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshes(bundle, warnings.Add);

        ParsedBundleMesh surviving = Assert.Single(meshes);
        Assert.Equal("valid_mesh_LOD0", surviving.Name);
        Assert.Contains(warnings, w => w.Contains("broken_mesh", StringComparison.Ordinal));
    }

    [Fact]
    public void ReadMeshes_EmitsActionableWarningsForUnsupportedFormatsAndSkipReasons()
    {
        byte[] vb = new byte[3 * 28];
        WriteVertex(vb, 0, new Vector3(0f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 0f));
        WriteVertex(vb, 1, new Vector3(1f, 0f, 0f), new Vector3(0f, 0f, 1f), new Vector2(1f, 0f));
        WriteVertex(vb, 2, new Vector3(0f, 1f, 0f), new Vector3(0f, 0f, 1f), new Vector2(0f, 1f));
        byte[] ib = [0, 0, 1, 0, 2, 0];

        // 1) sfVersion < 22 (v21)
        var v21Warnings = new List<string>();
        byte[] v21Bundle = BuildSyntheticSingleSfHeaderBundle(sfVersion: 21, enableTypeTree: true);
        Assert.Empty(UnityBundleMeshReader.ReadMeshes(v21Bundle, v21Warnings.Add));
        Assert.Contains(v21Warnings, w => w.Contains("version 21", StringComparison.OrdinalIgnoreCase));

        // 2) Stripped TypeTree (!enableTypeTree)
        var strippedWarnings = new List<string>();
        byte[] strippedBundle = BuildSyntheticSingleSfHeaderBundle(sfVersion: 23, enableTypeTree: false);
        Assert.Empty(UnityBundleMeshReader.ReadMeshes(strippedBundle, strippedWarnings.Add));
        Assert.Contains(strippedWarnings, w => w.Contains("TypeTree", StringComparison.OrdinalIgnoreCase));

        // 3) m_MeshCompression != 0
        var compWarnings = new List<string>();
        byte[] compressedMeshBundle = BuildSyntheticMultiMeshBundle(
            [new SyntheticMeshSpec("compressed_mesh", 3, vb, ib, UseResS: false, StreamOffset: 0, MeshCompression: 1)],
            resSBytes: null,
            includeGarbageSidecarNode: false);
        Assert.Empty(UnityBundleMeshReader.ReadMeshes(compressedMeshBundle, compWarnings.Add));
        Assert.Contains(compWarnings, w => w.Contains("m_MeshCompression=1", StringComparison.Ordinal));

        // 4) Missing .resS streaming node
        var missingResWarnings = new List<string>();
        byte[] missingResBundle = BuildSyntheticMultiMeshBundle(
            [new SyntheticMeshSpec("missing_ress_mesh", 3, vb, ib, UseResS: true, StreamOffset: 0)],
            resSBytes: null,
            includeGarbageSidecarNode: false);
        Assert.Empty(UnityBundleMeshReader.ReadMeshes(missingResBundle, missingResWarnings.Add));
        Assert.Contains(missingResWarnings, w => w.Contains("CAB-test.resS", StringComparison.Ordinal));
    }

    [Fact]
    public void BundleHelpers_NormalizePathsMeshNamesAndFallbackFiltering()
    {
        // file:// URI decoding (including %20 spaces and Windows drive letter)
        string? decoded = UnityBundleMeshReader.NormalizeBundlePath("file:///C:/SPT%205.0/SPT_Runtime/user/cache/bundles/my%20mod.bundle");
        Assert.NotNull(decoded);
        Assert.Contains("SPT 5.0", decoded);
        Assert.Contains("my mod.bundle", decoded);
        Assert.DoesNotContain("file:", decoded, StringComparison.OrdinalIgnoreCase);

        // " (Instance)" mesh name normalization + exact vs weak match distinction
        Assert.Equal("scope_lens_LOD0", UnityBundleMeshReader.NormalizeMeshName("scope_lens_LOD0 (Instance)"));
        Assert.Equal("scope_lens_LOD0", UnityBundleMeshReader.NormalizeMeshName("scope_lens_LOD0 (Instance) (Instance)"));

        var dummyGeom = new DecodedMeshData([Vector3.Zero, Vector3.UnitX, Vector3.UnitY], null, null, null, null, [new SubMeshIndices(0, [0, 1, 2])]);
        var weakMesh = new ParsedBundleMesh("shared_bolt_LOD0", 3, 1, 99, dummyGeom);
        var exactMesh = new ParsedBundleMesh("shared_bolt_LOD0", 3, 1, 3, dummyGeom);

        ParsedBundleMesh? primaryMatch = UnityBundleMeshReader.FindBestMeshMatch([weakMesh], "shared_bolt_LOD0 (Instance)", 3, 1, 3, out bool primaryExact);
        Assert.NotNull(primaryMatch);
        Assert.False(primaryExact);

        ParsedBundleMesh? fallbackMatch = UnityBundleMeshReader.FindBestMeshMatch([exactMesh], "shared_bolt_LOD0 (Instance)", 3, 1, 3, out bool fallbackExact);
        Assert.Same(exactMesh, fallbackMatch);
        Assert.True(fallbackExact);

        // Fallback-only non-item prefix filtering
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("maps/customs.bundle"));
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("assets/content/locations/bigmap/bigmap.bundle"));
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("assets/content/audio/weapons/ak.bundle"));
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("assets/content/ui/icons.bundle"));
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("hideout/generator.bundle"));
        Assert.True(UnityBundleMeshReader.IsNonItemFallbackBundle("scenes/menu.bundle"));
        Assert.False(UnityBundleMeshReader.IsNonItemFallbackBundle("assets/content/weapons/m4a1/client_assets.bundle"));
        Assert.False(UnityBundleMeshReader.IsNonItemFallbackBundle("assets/content/items/mods/scopes/vudu.bundle"));
    }

    [Fact]
    public void ReadMeshes_RealLocalEftBundles_WhenPresent_ParseAndEmitValidGlb()
    {
        string? sptPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (string.IsNullOrWhiteSpace(sptPath))
        {
            return;
        }

        string streamingRoot = Path.Combine(sptPath, "EscapeFromTarkov_Data", "StreamingAssets", "Windows");
        string spearBundle = Path.Combine(streamingRoot, "assets", "content", "weapons", "spear", "client_assets.bundle");
        string ammoBundle = Path.Combine(streamingRoot, "assets", "content", "items", "ammo", "boxes", "item_ammo_box_12_70.bundle");
        if (!File.Exists(spearBundle) || !File.Exists(ammoBundle))
        {
            return;
        }

        IReadOnlyList<ParsedBundleMesh> spearMeshes = UnityBundleMeshReader.ReadMeshesFromFile(spearBundle);
        Assert.Equal(19, spearMeshes.Count);
        Assert.Contains(spearMeshes, m => m.Name == "spear_charge_handle_LOD0" && m.VertexCount == 554);

        IReadOnlyList<ParsedBundleMesh> ammoMeshes = UnityBundleMeshReader.ReadMeshesFromFile(ammoBundle);
        Assert.Equal(5, ammoMeshes.Count);
        ParsedBundleMesh ammoLod0 = Assert.Single(ammoMeshes, m => m.Name == "Item_ammo_box_12_70_LOD0");
        Assert.Equal(441, ammoLod0.VertexCount);
        Assert.True(ammoLod0.Geometry.Positions.All(p => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)));

        var rootExtras = new InspectExportNodeExtras("5656eb674bdc2d35148b457c", "test_ammo", "root", "root", true, "MeshRenderer");
        var scene = new ExportSceneDescriptor(
            "ammo_real",
            new ExportNodeDescriptor("root", LocalTransform.Identity, new ExportMeshDescriptor(ammoLod0.Name, ammoLod0.Geometry)),
            [new ExportMaterialDescriptor("ammo_mat")],
            rootExtras);
        byte[] glb = GltfExportBuilder.BuildGlb(scene);
        Assert.True(glb.Length > 1000);

        // Stress-test ALL meshes of real M4A1 + SPEAR bundles through GltfExportBuilder
        string m4Bundle = Path.Combine(streamingRoot, "assets", "content", "weapons", "m4a1", "client_assets.bundle");
        if (File.Exists(m4Bundle))
        {
            IReadOnlyList<ParsedBundleMesh> m4Meshes = UnityBundleMeshReader.ReadMeshesFromFile(m4Bundle);
            Assert.NotEmpty(m4Meshes);
            var children = m4Meshes.Select((m, idx) => new ExportNodeDescriptor(
                Name: $"mod_part_{idx}",
                UnityLocalTransform: new LocalTransform(new Vector3(0.01f * idx, 0f, 0f), Quaternion.Identity, Vector3.One),
                Mesh: new ExportMeshDescriptor(m.Name, m.Geometry),
                Extras: new InspectExportNodeExtras("tpl", $"id_{idx}", $"mod_part_{idx}", $"root/mod_part_{idx}", true, "MeshRenderer"))).ToList();
            var m4Scene = new ExportSceneDescriptor(
                "m4a1_all",
                new ExportNodeDescriptor("weapon_colt_m4a1", LocalTransform.Identity, null, rootExtras, children),
                [new ExportMaterialDescriptor("mat0"), new ExportMaterialDescriptor("mat1")],
                rootExtras);
            byte[] m4Glb = GltfExportBuilder.BuildGlb(m4Scene);
            Assert.True(m4Glb.Length > 10000);
        }
    }

    private static void WriteVertex(byte[] vb, int index, Vector3 pos, Vector3 normal, Vector2 uv)
    {
        int o = index * 28;
        BinaryPrimitives.WriteSingleLittleEndian(vb.AsSpan(o + 0, 4), pos.X);
        BinaryPrimitives.WriteSingleLittleEndian(vb.AsSpan(o + 4, 4), pos.Y);
        BinaryPrimitives.WriteSingleLittleEndian(vb.AsSpan(o + 8, 4), pos.Z);
        BinaryPrimitives.WriteHalfLittleEndian(vb.AsSpan(o + 12, 2), (Half)normal.X);
        BinaryPrimitives.WriteHalfLittleEndian(vb.AsSpan(o + 14, 2), (Half)normal.Y);
        BinaryPrimitives.WriteHalfLittleEndian(vb.AsSpan(o + 16, 2), (Half)normal.Z);
        BinaryPrimitives.WriteHalfLittleEndian(vb.AsSpan(o + 18, 2), (Half)1f);
        BinaryPrimitives.WriteSingleLittleEndian(vb.AsSpan(o + 20, 4), uv.X);
        BinaryPrimitives.WriteSingleLittleEndian(vb.AsSpan(o + 24, 4), uv.Y);
    }

    private static byte[] BuildSyntheticV23Bundle(
        string meshName,
        int vertexCount,
        byte[] vertexBytes,
        byte[] indexBytes,
        bool useResS,
        bool lz4Compress)
    {
        // Build mhtt TypeTree for minimal Mesh
        var strBuf = new MemoryStream();
        uint AddStr(string s)
        {
            uint off = (uint)strBuf.Position;
            strBuf.Write(Encoding.UTF8.GetBytes(s));
            strBuf.WriteByte(0);
            return off;
        }

        var ttNodes = new List<(byte lv, byte fl, uint nameOff, int bsz, uint meta)>();
        void AddNode(byte lv, byte fl, string name, int bsz, uint meta) => ttNodes.Add((lv, fl, AddStr(name), bsz, meta));

        AddNode(0, 0, "Base", -1, 0);
        AddNode(1, 0, "m_Name", -1, 0x4000);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", 1, 0);
        AddNode(1, 0, "m_SubMeshes", -1, 0);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", -1, 0);
        AddNode(4, 0, "firstByte", 4, 0);
        AddNode(4, 0, "indexCount", 4, 0);
        AddNode(4, 0, "topology", 4, 0);
        AddNode(4, 0, "baseVertex", 4, 0);
        AddNode(1, 0, "m_MeshCompression", 1, 0);
        AddNode(1, 0, "m_IsReadable", 1, 0x4000);
        AddNode(1, 0, "m_IndexFormat", 4, 0);
        AddNode(1, 0, "m_IndexBuffer", -1, 0);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", 1, 0);
        AddNode(1, 0, "m_VertexData", -1, 0x4000);
        AddNode(2, 0, "m_VertexCount", 4, 0);
        AddNode(2, 0, "m_Channels", -1, 0);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 4, 0);
        AddNode(5, 0, "stream", 1, 0);
        AddNode(5, 0, "offset", 1, 0);
        AddNode(5, 0, "format", 1, 0);
        AddNode(5, 0, "dimension", 1, 0);
        AddNode(2, 0, "m_DataSize", -1, 0x4000);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 1, 0);
        AddNode(1, 0, "m_StreamData", -1, 0);
        AddNode(2, 0, "offset", 8, 0);
        AddNode(2, 0, "size", 4, 0);
        AddNode(2, 0, "path", -1, 0x4000);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 1, 0);

        byte[] strBytes = strBuf.ToArray();
        byte[] mhtt = new byte[16 + ttNodes.Count * 32 + strBytes.Length];
        "mhtt"u8.CopyTo(mhtt);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(4, 4), 23);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(8, 4), (uint)ttNodes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(12, 4), (uint)strBytes.Length);
        for (int i = 0; i < ttNodes.Count; i++)
        {
            int o = 16 + i * 32;
            mhtt[o + 2] = ttNodes[i].lv;
            mhtt[o + 3] = ttNodes[i].fl;
            BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(o + 8, 4), ttNodes[i].nameOff);
            BinaryPrimitives.WriteInt32LittleEndian(mhtt.AsSpan(o + 12, 4), ttNodes[i].bsz);
            BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(o + 20, 4), ttNodes[i].meta);
        }
        strBytes.CopyTo(mhtt.AsSpan(16 + ttNodes.Count * 32));

        // Serialize Mesh object bytes
        using var objMs = new MemoryStream();
        void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); objMs.Write(b); }
        void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); objMs.Write(b); }
        void WriteU64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); objMs.Write(b); }
        void Align4() { while ((objMs.Position & 3) != 0) objMs.WriteByte(0); }
        void WriteStr(string s) { byte[] b = Encoding.UTF8.GetBytes(s); WriteI32(b.Length); objMs.Write(b); Align4(); }

        WriteStr(meshName);
        WriteI32(1); // 1 submesh
        WriteU32(0); // firstByte
        WriteU32((uint)(indexBytes.Length / 2)); // indexCount
        WriteI32(0); // Triangles
        WriteU32(0); // baseVertex
        objMs.WriteByte(0); // m_MeshCompression
        objMs.WriteByte(0); // m_IsReadable = false
        Align4();
        WriteI32(0); // m_IndexFormat = UInt16
        WriteI32(indexBytes.Length);
        objMs.Write(indexBytes);
        Align4();
        WriteU32((uint)vertexCount);
        WriteI32(5); // 5 channels: Pos, Norm, Tan(0), Col(0), UV0
        objMs.Write([0, 0, 0, 3]);     // ch0: Position Float32x3 @ 0
        objMs.Write([0, 12, 1, 0x34]); // ch1: Normal Float16x4 with upper-nibble flag 0x30 @ 12
        objMs.Write([0, 0, 0, 0]);     // ch2: unused
        objMs.Write([0, 0, 0, 0]);     // ch3: unused
        objMs.Write([0, 20, 0, 2]);    // ch4: UV0 Float32x2 @ 20
        Align4();
        byte[] inlineVb = useResS ? [] : vertexBytes;
        WriteI32(inlineVb.Length);
        objMs.Write(inlineVb);
        Align4();
        WriteU64(useResS ? 16UL : 0UL); // stream offset (non-zero to test slicing!)
        WriteU32(useResS ? (uint)vertexBytes.Length : 0u);
        WriteStr(useResS ? "archive:/CAB-test/CAB-test.resS" : string.Empty);

        byte[] objBytes = objMs.ToArray();

        // Build SerializedFile v23
        using var metaMs = new MemoryStream();
        metaMs.Write(Encoding.ASCII.GetBytes("6000.5.7f1\0"));
        Span<byte> b4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 19); metaMs.Write(b4); // targetPlatform
        metaMs.WriteByte(1); // enableTypeTree
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 1); metaMs.Write(b4); // typeCount
        BinaryPrimitives.WriteInt32LittleEndian(b4, 43); metaMs.Write(b4); // Mesh classId
        metaMs.WriteByte(0); // stripped
        Span<byte> b2 = stackalloc byte[2];
        BinaryPrimitives.WriteInt16LittleEndian(b2, -1); metaMs.Write(b2); // scriptTypeIndex
        metaMs.Write(new byte[16]); // old hash
        metaMs.Write(new byte[16]); // v23 extra hash
        BinaryPrimitives.WriteUInt32LittleEndian(b4, (uint)mhtt.Length); metaMs.Write(b4);
        metaMs.Write(mhtt);
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 0); metaMs.Write(b4); // depCount
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 1); metaMs.Write(b4); // objCount
        while ((metaMs.Position & 3) != 0) metaMs.WriteByte(0);
        Span<byte> b8 = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b8, 1001); metaMs.Write(b8); // pathId
        BinaryPrimitives.WriteUInt64LittleEndian(b8, 0); metaMs.Write(b8);   // byteStart
        BinaryPrimitives.WriteUInt32LittleEndian(b4, (uint)objBytes.Length); metaMs.Write(b4);
        BinaryPrimitives.WriteInt32LittleEndian(b4, 0); metaMs.Write(b4);    // typeIdx

        byte[] metaBytes = metaMs.ToArray();
        int dataOffset = (48 + metaBytes.Length + 15) & ~15;
        byte[] sfBytes = new byte[dataOffset + objBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(8, 4), 23);
        sfBytes[16] = 0; // little-endian
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(24, 8), (ulong)sfBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(32, 8), (ulong)dataOffset);
        metaBytes.CopyTo(sfBytes.AsSpan(48));
        objBytes.CopyTo(sfBytes.AsSpan(dataOffset));

        // Build UnityFS stream (sf + optional .resS with 16-byte prefix)
        byte[] resSBytes = useResS ? [.. new byte[16], .. vertexBytes] : [];
        int resSOffset = (sfBytes.Length + 15) & ~15;
        byte[] combinedStream = useResS ? new byte[resSOffset + resSBytes.Length] : sfBytes;
        if (useResS)
        {
            sfBytes.CopyTo(combinedStream.AsSpan(0));
            resSBytes.CopyTo(combinedStream.AsSpan(resSOffset));
        }

        byte[] blockPayload = lz4Compress ? EncodeLz4LiteralOnly(combinedStream) : combinedStream;
        ushort blockFlags = lz4Compress ? (ushort)2 : (ushort)0;

        // Build blocks+directory info
        using var infoMs = new MemoryStream();
        infoMs.Write(new byte[16]); // hash
        WriteU32BE(infoMs, 1); // blockCount
        WriteU32BE(infoMs, (uint)combinedStream.Length);
        WriteU32BE(infoMs, (uint)blockPayload.Length);
        WriteU16BE(infoMs, blockFlags);
        WriteU32BE(infoMs, useResS ? 2u : 1u); // nodeCount
        WriteU64BE(infoMs, 0);
        WriteU64BE(infoMs, (ulong)sfBytes.Length);
        WriteU32BE(infoMs, 4);
        infoMs.Write(Encoding.ASCII.GetBytes("CAB-test\0"));
        if (useResS)
        {
            WriteU64BE(infoMs, (ulong)resSOffset);
            WriteU64BE(infoMs, (ulong)resSBytes.Length);
            WriteU32BE(infoMs, 0);
            infoMs.Write(Encoding.ASCII.GetBytes("CAB-test.resS\0"));
        }

        byte[] rawInfo = infoMs.ToArray();
        byte[] infoPayload = lz4Compress ? EncodeLz4LiteralOnly(rawInfo) : rawInfo;

        using var bundleMs = new MemoryStream();
        bundleMs.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
        WriteU32BE(bundleMs, 8);
        bundleMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
        bundleMs.Write(Encoding.ASCII.GetBytes("6000.5.7f1\0"));
        WriteU64BE(bundleMs, 0); // size placeholder
        WriteU32BE(bundleMs, (uint)infoPayload.Length);
        WriteU32BE(bundleMs, (uint)rawInfo.Length);
        WriteU32BE(bundleMs, lz4Compress ? 0x42u : 0x40u);
        while ((bundleMs.Position & 15) != 0) bundleMs.WriteByte(0);
        bundleMs.Write(infoPayload);
        bundleMs.Write(blockPayload);
        return bundleMs.ToArray();
    }

    private static byte[] EncodeLz4LiteralOnly(byte[] input)
    {
        using var ms = new MemoryStream();
        int len = input.Length;
        if (len < 15)
        {
            ms.WriteByte((byte)(len << 4));
        }
        else
        {
            ms.WriteByte(0xF0);
            int rem = len - 15;
            while (rem >= 255)
            {
                ms.WriteByte(255);
                rem -= 255;
            }
            ms.WriteByte((byte)rem);
        }
        ms.Write(input);
        return ms.ToArray();
    }

    private static void WriteU16BE(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, v); s.Write(b); }
    private static void WriteU32BE(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); s.Write(b); }
    private static void WriteU64BE(Stream s, ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); s.Write(b); }

    private static byte[] BuildDeterministicLzmaTestPayload(int length)
    {
        var outBytes = new List<byte>(length + 256);
        byte[] longPattern = Encoding.ASCII.GetBytes("InspectExport_LZMA1_LongMatch_");
        for (int i = 0; i < 12; i++)
        {
            outBytes.AddRange(longPattern);
        }

        byte[][] blocks =
        [
            Encoding.ASCII.GetBytes("ALPHA_0123456789_A!"),
            Encoding.ASCII.GetBytes("BRAVO_9876543210_B?"),
            Encoding.ASCII.GetBytes("CHARLIE_ABCDEFGH_C#"),
            Encoding.ASCII.GetBytes("DELTA_ZYXWVUTSRQ_D$"),
        ];
        for (int i = 0; i < 60; i++)
        {
            outBytes.AddRange(blocks[i % 4]);
            outBytes.Add((byte)((i * 37) & 0xFF));
            outBytes.AddRange(blocks[(i + 1) % 4]);
            outBytes.AddRange(blocks[(i + 2) % 4]);
            outBytes.AddRange(blocks[(i + 3) % 4]);
        }

        for (int i = 0; i < 256; i++)
        {
            outBytes.Add((byte)i);
        }

        int step = 0;
        while (outBytes.Count < length)
        {
            if (step % 3 == 0)
            {
                outBytes.AddRange(blocks[step % 4]);
                for (int k = 0; k < 16; k++)
                {
                    outBytes.Add((byte)((step * 17 + k) & 0xFF));
                }
            }
            else if (step % 3 == 1)
            {
                int off = Math.Max(0, outBytes.Count - 3500);
                int take = Math.Min(64, outBytes.Count - off);
                for (int k = 0; k < take; k++)
                {
                    outBytes.Add(outBytes[off + k]);
                }
            }
            else
            {
                int off = Math.Max(0, outBytes.Count - 129);
                int take = Math.Min(48, outBytes.Count - off);
                for (int k = 0; k < take; k++)
                {
                    outBytes.Add(outBytes[off + k]);
                }
            }

            step++;
        }

        return outBytes.GetRange(0, length).ToArray();
    }

    private sealed record SyntheticMeshSpec(
        string MeshName,
        int VertexCount,
        byte[] VertexBytes,
        byte[] IndexBytes,
        bool UseResS,
        ulong StreamOffset,
        byte MeshCompression = 0);

    private static byte[] BuildSyntheticMultiMeshBundle(
        IReadOnlyList<SyntheticMeshSpec> specs,
        byte[]? resSBytes,
        bool includeGarbageSidecarNode)
    {
        var strBuf = new MemoryStream();
        uint AddStr(string s)
        {
            uint off = (uint)strBuf.Position;
            strBuf.Write(Encoding.UTF8.GetBytes(s));
            strBuf.WriteByte(0);
            return off;
        }

        var ttNodes = new List<(byte lv, byte fl, uint nameOff, int bsz, uint meta)>();
        void AddNode(byte lv, byte fl, string name, int bsz, uint meta) => ttNodes.Add((lv, fl, AddStr(name), bsz, meta));

        AddNode(0, 0, "Base", -1, 0);
        AddNode(1, 0, "m_Name", -1, 0x4000);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", 1, 0);
        AddNode(1, 0, "m_SubMeshes", -1, 0);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", -1, 0);
        AddNode(4, 0, "firstByte", 4, 0);
        AddNode(4, 0, "indexCount", 4, 0);
        AddNode(4, 0, "topology", 4, 0);
        AddNode(4, 0, "baseVertex", 4, 0);
        AddNode(1, 0, "m_MeshCompression", 1, 0);
        AddNode(1, 0, "m_IsReadable", 1, 0x4000);
        AddNode(1, 0, "m_IndexFormat", 4, 0);
        AddNode(1, 0, "m_IndexBuffer", -1, 0);
        AddNode(2, 1, "Array", -1, 0x4000);
        AddNode(3, 0, "size", 4, 0);
        AddNode(3, 0, "data", 1, 0);
        AddNode(1, 0, "m_VertexData", -1, 0x4000);
        AddNode(2, 0, "m_VertexCount", 4, 0);
        AddNode(2, 0, "m_Channels", -1, 0);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 4, 0);
        AddNode(5, 0, "stream", 1, 0);
        AddNode(5, 0, "offset", 1, 0);
        AddNode(5, 0, "format", 1, 0);
        AddNode(5, 0, "dimension", 1, 0);
        AddNode(2, 0, "m_DataSize", -1, 0x4000);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 1, 0);
        AddNode(1, 0, "m_StreamData", -1, 0);
        AddNode(2, 0, "offset", 8, 0);
        AddNode(2, 0, "size", 4, 0);
        AddNode(2, 0, "path", -1, 0x4000);
        AddNode(3, 1, "Array", -1, 0x4000);
        AddNode(4, 0, "size", 4, 0);
        AddNode(4, 0, "data", 1, 0);

        byte[] strBytes = strBuf.ToArray();
        byte[] mhtt = new byte[16 + ttNodes.Count * 32 + strBytes.Length];
        "mhtt"u8.CopyTo(mhtt);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(4, 4), 23);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(8, 4), (uint)ttNodes.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(12, 4), (uint)strBytes.Length);
        for (int i = 0; i < ttNodes.Count; i++)
        {
            int o = 16 + i * 32;
            mhtt[o + 2] = ttNodes[i].lv;
            mhtt[o + 3] = ttNodes[i].fl;
            BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(o + 8, 4), ttNodes[i].nameOff);
            BinaryPrimitives.WriteInt32LittleEndian(mhtt.AsSpan(o + 12, 4), ttNodes[i].bsz);
            BinaryPrimitives.WriteUInt32LittleEndian(mhtt.AsSpan(o + 20, 4), ttNodes[i].meta);
        }
        strBytes.CopyTo(mhtt.AsSpan(16 + ttNodes.Count * 32));

        var encodedObjs = new List<byte[]>(specs.Count);
        foreach (SyntheticMeshSpec spec in specs)
        {
            using var objMs = new MemoryStream();
            void WriteI32(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, v); objMs.Write(b); }
            void WriteU32(uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); objMs.Write(b); }
            void WriteU64(ulong v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, v); objMs.Write(b); }
            void Align4() { while ((objMs.Position & 3) != 0) objMs.WriteByte(0); }
            void WriteStr(string s) { byte[] b = Encoding.UTF8.GetBytes(s); WriteI32(b.Length); objMs.Write(b); Align4(); }

            WriteStr(spec.MeshName);
            WriteI32(1);
            WriteU32(0);
            WriteU32((uint)(spec.IndexBytes.Length / 2));
            WriteI32(0);
            WriteU32(0);
            objMs.WriteByte(spec.MeshCompression);
            objMs.WriteByte(0);
            Align4();
            WriteI32(0);
            WriteI32(spec.IndexBytes.Length);
            objMs.Write(spec.IndexBytes);
            Align4();
            WriteU32((uint)spec.VertexCount);
            WriteI32(5);
            objMs.Write([0, 0, 0, 3]);
            objMs.Write([0, 12, 1, 0x34]);
            objMs.Write([0, 0, 0, 0]);
            objMs.Write([0, 0, 0, 0]);
            objMs.Write([0, 20, 0, 2]);
            Align4();
            byte[] inlineVb = spec.UseResS ? [] : spec.VertexBytes;
            WriteI32(inlineVb.Length);
            objMs.Write(inlineVb);
            Align4();
            WriteU64(spec.UseResS ? spec.StreamOffset : 0UL);
            WriteU32(spec.UseResS ? (uint)spec.VertexBytes.Length : 0u);
            WriteStr(spec.UseResS ? "archive:/CAB-test/CAB-test.resS" : string.Empty);
            encodedObjs.Add(objMs.ToArray());
        }

        using var metaMs = new MemoryStream();
        metaMs.Write(Encoding.ASCII.GetBytes("6000.5.7f1\0"));
        Span<byte> b4 = stackalloc byte[4];
        Span<byte> b2 = stackalloc byte[2];
        Span<byte> b8 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 19); metaMs.Write(b4);
        metaMs.WriteByte(1); // enableTypeTree
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 1); metaMs.Write(b4);
        BinaryPrimitives.WriteInt32LittleEndian(b4, 43); metaMs.Write(b4);
        metaMs.WriteByte(0);
        BinaryPrimitives.WriteInt16LittleEndian(b2, -1); metaMs.Write(b2);
        metaMs.Write(new byte[16]);
        metaMs.Write(new byte[16]);
        BinaryPrimitives.WriteUInt32LittleEndian(b4, (uint)mhtt.Length); metaMs.Write(b4);
        metaMs.Write(mhtt);
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 0); metaMs.Write(b4);
        BinaryPrimitives.WriteUInt32LittleEndian(b4, (uint)encodedObjs.Count); metaMs.Write(b4);

        using var objDataMs = new MemoryStream();
        for (int i = 0; i < encodedObjs.Count; i++)
        {
            while ((metaMs.Position & 3) != 0) metaMs.WriteByte(0);
            ulong byteStart = (ulong)objDataMs.Position;
            objDataMs.Write(encodedObjs[i]);
            while ((objDataMs.Position & 7) != 0) objDataMs.WriteByte(0);

            BinaryPrimitives.WriteInt64LittleEndian(b8, 2000 + i); metaMs.Write(b8);
            BinaryPrimitives.WriteUInt64LittleEndian(b8, byteStart); metaMs.Write(b8);
            BinaryPrimitives.WriteUInt32LittleEndian(b4, (uint)encodedObjs[i].Length); metaMs.Write(b4);
            BinaryPrimitives.WriteInt32LittleEndian(b4, 0); metaMs.Write(b4);
        }

        byte[] metaBytes = metaMs.ToArray();
        byte[] objDataBytes = objDataMs.ToArray();
        int dataOffset = (48 + metaBytes.Length + 15) & ~15;
        byte[] sfBytes = new byte[dataOffset + objDataBytes.Length];
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(8, 4), 23);
        sfBytes[16] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(24, 8), (ulong)sfBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(32, 8), (ulong)dataOffset);
        metaBytes.CopyTo(sfBytes.AsSpan(48));
        objDataBytes.CopyTo(sfBytes.AsSpan(dataOffset));

        var nodes = new List<(string Name, uint Flags, byte[] Data)> { ("CAB-test", 4u, sfBytes) };
        if (resSBytes is not null)
        {
            nodes.Add(("CAB-test.resS", 0u, resSBytes));
        }

        if (includeGarbageSidecarNode)
        {
            // Non-SerializedFile sidecar with flags=0 and garbage data (would throw if parsed as SerializedFile)
            nodes.Add(("sidecar_metadata.bin", 0u, [0xFF, 0xFE, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x17, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0xDE, 0xAD]));
        }

        return PackUnityFsBundle(nodes);
    }

    private static byte[] BuildSyntheticSingleSfHeaderBundle(uint sfVersion, bool enableTypeTree)
    {
        using var metaMs = new MemoryStream();
        metaMs.Write(Encoding.ASCII.GetBytes("2019.4.39f1\0"));
        Span<byte> b4 = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 19); metaMs.Write(b4);
        metaMs.WriteByte(enableTypeTree ? (byte)1 : (byte)0);
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 0); metaMs.Write(b4); // typeCount
        BinaryPrimitives.WriteUInt32LittleEndian(b4, 0); metaMs.Write(b4); // objCount

        byte[] metaBytes = metaMs.ToArray();
        int dataOffset = (48 + metaBytes.Length + 15) & ~15;
        byte[] sfBytes = new byte[dataOffset];
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(8, 4), sfVersion);
        sfBytes[16] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(sfBytes.AsSpan(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(24, 8), (ulong)sfBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(sfBytes.AsSpan(32, 8), (ulong)dataOffset);
        metaBytes.CopyTo(sfBytes.AsSpan(48));

        return PackUnityFsBundle([("CAB-legacy", 4u, sfBytes)]);
    }

    private static byte[] PackUnityFsBundle(IReadOnlyList<(string Name, uint Flags, byte[] Data)> nodes)
    {
        using var streamMs = new MemoryStream();
        var entries = new List<(ulong Offset, ulong Size, uint Flags, string Name)>(nodes.Count);
        foreach ((string name, uint flags, byte[] data) in nodes)
        {
            while ((streamMs.Position & 15) != 0) streamMs.WriteByte(0);
            ulong off = (ulong)streamMs.Position;
            streamMs.Write(data);
            entries.Add((off, (ulong)data.Length, flags, name));
        }

        byte[] combinedStream = streamMs.ToArray();
        using var infoMs = new MemoryStream();
        infoMs.Write(new byte[16]); // hash
        WriteU32BE(infoMs, 1);
        WriteU32BE(infoMs, (uint)combinedStream.Length);
        WriteU32BE(infoMs, (uint)combinedStream.Length);
        WriteU16BE(infoMs, 0);
        WriteU32BE(infoMs, (uint)entries.Count);
        foreach ((ulong off, ulong sz, uint fl, string nm) in entries)
        {
            WriteU64BE(infoMs, off);
            WriteU64BE(infoMs, sz);
            WriteU32BE(infoMs, fl);
            infoMs.Write(Encoding.ASCII.GetBytes(nm));
            infoMs.WriteByte(0);
        }

        byte[] rawInfo = infoMs.ToArray();
        using var bundleMs = new MemoryStream();
        bundleMs.Write(Encoding.ASCII.GetBytes("UnityFS\0"));
        WriteU32BE(bundleMs, 8);
        bundleMs.Write(Encoding.ASCII.GetBytes("5.x.x\0"));
        bundleMs.Write(Encoding.ASCII.GetBytes("6000.5.7f1\0"));
        WriteU64BE(bundleMs, 0);
        WriteU32BE(bundleMs, (uint)rawInfo.Length);
        WriteU32BE(bundleMs, (uint)rawInfo.Length);
        WriteU32BE(bundleMs, 0x40u);
        while ((bundleMs.Position & 15) != 0) bundleMs.WriteByte(0);
        bundleMs.Write(rawInfo);
        bundleMs.Write(combinedStream);
        return bundleMs.ToArray();
    }
}
