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
        Assert.False(mesh.IsReadable);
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
}
