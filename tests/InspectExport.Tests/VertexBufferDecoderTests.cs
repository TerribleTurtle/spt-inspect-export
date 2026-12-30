using System.Buffers.Binary;
using System.Numerics;
using InspectExport.Core;
using Xunit;

namespace InspectExport.Tests;

public sealed class VertexBufferDecoderTests
{
    [Fact]
    public void Decode_MultiStreamFloat32Float16UNorm8SNorm8_UnpacksAllAttributesAndSubMeshBaseVertex()
    {
        // Stream 0 (stride 16): Position (Float32 x3, offset 0) + Color (UNorm8 x4, offset 12)
        // Stream 1 (stride 12): Normal (SNorm8 x4, offset 0) + TexCoord0 (Float16 x2, offset 4) + TexCoord1 (UNorm16 x2, offset 8)
        const int vertexCount = 4;
        var stream0 = new byte[vertexCount * 16];
        var stream1 = new byte[vertexCount * 12];

        Vector3[] expectedPos =
        [
            new(0f, 0f, 0f),
            new(1.5f, -2.25f, 3.5f),
            new(-0.5f, 0.75f, 1.25f),
            new(2f, 4f, -6f),
        ];
        byte[][] rawColors =
        [
            [255, 0, 128, 255],
            [0, 255, 64, 128],
            [51, 102, 153, 204],
            [255, 255, 255, 0],
        ];
        sbyte[][] rawNormals =
        [
            [0, 127, 0, 0],
            [-128, 0, 0, 0], // -128 must clamp to -1.0f
            [64, -64, 90, 127],
            [0, 0, -127, 0],
        ];
        Vector2[] expectedUv0 =
        [
            new(0f, 0f),
            new(0.5f, 0.25f),
            new(1f, 0.75f),
            new(0.125f, 0.875f),
        ];
        ushort[][] rawUv1 =
        [
            [0, 65535],
            [32768, 16384],
            [65535, 0],
            [13107, 52428],
        ];

        for (int i = 0; i < vertexCount; i++)
        {
            int o0 = i * 16;
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o0 + 0, 4), expectedPos[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o0 + 4, 4), expectedPos[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o0 + 8, 4), expectedPos[i].Z);
            stream0[o0 + 12] = rawColors[i][0];
            stream0[o0 + 13] = rawColors[i][1];
            stream0[o0 + 14] = rawColors[i][2];
            stream0[o0 + 15] = rawColors[i][3];

            int o1 = i * 12;
            stream1[o1 + 0] = unchecked((byte)rawNormals[i][0]);
            stream1[o1 + 1] = unchecked((byte)rawNormals[i][1]);
            stream1[o1 + 2] = unchecked((byte)rawNormals[i][2]);
            stream1[o1 + 3] = unchecked((byte)rawNormals[i][3]);
            BinaryPrimitives.WriteHalfLittleEndian(stream1.AsSpan(o1 + 4, 2), (Half)expectedUv0[i].X);
            BinaryPrimitives.WriteHalfLittleEndian(stream1.AsSpan(o1 + 6, 2), (Half)expectedUv0[i].Y);
            BinaryPrimitives.WriteUInt16LittleEndian(stream1.AsSpan(o1 + 8, 2), rawUv1[i][0]);
            BinaryPrimitives.WriteUInt16LittleEndian(stream1.AsSpan(o1 + 10, 2), rawUv1[i][1]);
        }

        // UInt16 index buffer: submesh 0 uses indices [0,1,2] baseVertex 0; submesh 1 starts at index 3 with [0,1,2] baseVertex 1 -> [1,2,3]
        var indexBytes = new byte[6 * 2];
        ushort[] rawIndices = [0, 1, 2, 0, 1, 2];
        for (int i = 0; i < rawIndices.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(i * 2, 2), rawIndices[i]);
        }

        var layout = new RawMeshBufferLayout(
            VertexCount: vertexCount,
            StreamStrides: [16, 12],
            Attributes:
            [
                new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0),
                new(MeshVertexAttribute.Color, VertexAttributeDataFormat.UNorm8, 4, Stream: 0),
                new(MeshVertexAttribute.Normal, VertexAttributeDataFormat.SNorm8, 4, Stream: 1),
                new(MeshVertexAttribute.TexCoord0, VertexAttributeDataFormat.Float16, 2, Stream: 1),
                new(MeshVertexAttribute.TexCoord1, VertexAttributeDataFormat.UNorm16, 2, Stream: 1),
            ],
            IndexFormat: MeshIndexFormat.UInt16,
            SubMeshes:
            [
                new(IndexStart: 0, IndexCount: 3, BaseVertex: 0, MaterialIndex: 0),
                new(IndexStart: 3, IndexCount: 3, BaseVertex: 1, MaterialIndex: 1),
            ]);

        DecodedMeshData decoded = VertexBufferDecoder.Decode(layout, [stream0, stream1], indexBytes);

        Assert.Equal(expectedPos, decoded.Positions);
        Assert.NotNull(decoded.Normals);
        Assert.NotNull(decoded.Uv0);
        Assert.NotNull(decoded.Uv1);
        Assert.NotNull(decoded.Colors);

        // Verify SNorm8 -128 clamped to -1.0f
        Assert.Equal(-1f, decoded.Normals[1].X);
        Assert.Equal(1f, decoded.Normals[0].Y);
        Assert.InRange(MathF.Abs(decoded.Normals[2].X - (64f / 127f)), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(decoded.Normals[2].Y - (-64f / 127f)), 0f, 1e-5f);

        // Verify Float16 UV0 and UNorm16 UV1
        for (int i = 0; i < vertexCount; i++)
        {
            Assert.InRange(MathF.Abs(decoded.Uv0[i].X - expectedUv0[i].X), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(decoded.Uv0[i].Y - expectedUv0[i].Y), 0f, 1e-3f);
            Assert.InRange(MathF.Abs(decoded.Uv1[i].X - (rawUv1[i][0] / 65535f)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(decoded.Uv1[i].Y - (rawUv1[i][1] / 65535f)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(decoded.Colors[i].X - (rawColors[i][0] / 255f)), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(decoded.Colors[i].W - (rawColors[i][3] / 255f)), 0f, 1e-5f);
        }

        // Verify submeshes with baseVertex applied
        Assert.Equal(2, decoded.SubMeshes.Length);
        Assert.Equal([0, 1, 2], decoded.SubMeshes[0].Indices);
        Assert.Equal(0, decoded.SubMeshes[0].MaterialIndex);
        Assert.Equal([1, 2, 3], decoded.SubMeshes[1].Indices);
        Assert.Equal(1, decoded.SubMeshes[1].MaterialIndex);
    }

    [Fact]
    public void Decode_SNorm16NormalsAndUInt32Indices_UnpacksAccurately()
    {
        // Stride 20: Position (Float32 x3 = 12) + Normal (SNorm16 x4 = 8)
        const int vertexCount = 3;
        var stream0 = new byte[vertexCount * 20];
        short[][] rawNormals =
        [
            [-32768, 32767, 0, 0], // -32768 must clamp to -1.0f
            [16384, -16384, 23170, 0],
            [0, 0, -32767, 0],
        ];

        for (int i = 0; i < vertexCount; i++)
        {
            int o = i * 20;
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 0, 4), i);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 4, 4), i * 2f);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 8, 4), -i);
            BinaryPrimitives.WriteInt16LittleEndian(stream0.AsSpan(o + 12, 2), rawNormals[i][0]);
            BinaryPrimitives.WriteInt16LittleEndian(stream0.AsSpan(o + 14, 2), rawNormals[i][1]);
            BinaryPrimitives.WriteInt16LittleEndian(stream0.AsSpan(o + 16, 2), rawNormals[i][2]);
            BinaryPrimitives.WriteInt16LittleEndian(stream0.AsSpan(o + 18, 2), rawNormals[i][3]);
        }

        var indexBytes = new byte[3 * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(4, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(indexBytes.AsSpan(8, 4), 0);

        var layout = new RawMeshBufferLayout(
            VertexCount: vertexCount,
            StreamStrides: [20],
            Attributes:
            [
                new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0),
                new(MeshVertexAttribute.Normal, VertexAttributeDataFormat.SNorm16, 4, Stream: 0),
            ],
            IndexFormat: MeshIndexFormat.UInt32,
            SubMeshes: [new(IndexStart: 0, IndexCount: 3, BaseVertex: 0, MaterialIndex: 0)]);

        DecodedMeshData decoded = VertexBufferDecoder.Decode(layout, [stream0], indexBytes);

        Assert.NotNull(decoded.Normals);
        Assert.Equal(-1f, decoded.Normals[0].X);
        Assert.Equal(1f, decoded.Normals[0].Y);
        Assert.InRange(MathF.Abs(decoded.Normals[1].X - (16384f / 32767f)), 0f, 1e-5f);
        Assert.Equal(-1f, decoded.Normals[2].Z);
        Assert.Equal([2, 1, 0], decoded.SubMeshes[0].Indices);
    }

    [Fact]
    public void Decode_OutOfRangeIndexWithBaseVertex_ThrowsInvalidDataException()
    {
        var stream0 = new byte[3 * 12];
        var indexBytes = new byte[3 * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(4, 2), 2);

        var layout = new RawMeshBufferLayout(
            VertexCount: 3,
            StreamStrides: [12],
            Attributes: [new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0)],
            IndexFormat: MeshIndexFormat.UInt16,
            SubMeshes: [new(IndexStart: 0, IndexCount: 3, BaseVertex: 1, MaterialIndex: 0)]);

        Assert.Throws<InvalidDataException>(() => VertexBufferDecoder.Decode(layout, [stream0], indexBytes));
    }

    [Fact]
    public void Decode_MissingPositionAttribute_ThrowsArgumentException()
    {
        var stream0 = new byte[3 * 8];
        var indexBytes = new byte[3 * 2];
        var layout = new RawMeshBufferLayout(
            VertexCount: 3,
            StreamStrides: [8],
            Attributes: [new(MeshVertexAttribute.TexCoord0, VertexAttributeDataFormat.Float32, 2, Stream: 0)],
            IndexFormat: MeshIndexFormat.UInt16,
            SubMeshes: [new(IndexStart: 0, IndexCount: 3, BaseVertex: 0, MaterialIndex: 0)]);

        Assert.Throws<ArgumentException>(() => VertexBufferDecoder.Decode(layout, [stream0], indexBytes));
    }

    [Fact]
    public void Decode_TruncatedVertexStream_ThrowsArgumentException()
    {
        var stream0 = new byte[2 * 12]; // Too short for 3 vertices
        var indexBytes = new byte[3 * 2];
        var layout = new RawMeshBufferLayout(
            VertexCount: 3,
            StreamStrides: [12],
            Attributes: [new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0)],
            IndexFormat: MeshIndexFormat.UInt16,
            SubMeshes: [new(IndexStart: 0, IndexCount: 3, BaseVertex: 0, MaterialIndex: 0)]);

        Assert.Throws<ArgumentException>(() => VertexBufferDecoder.Decode(layout, [stream0], indexBytes));
    }

    [Fact]
    public void Decode_ExplicitOffset_ReadsPaddedAndReorderedAttributes_AndRejectsOutOfStrideOffset()
    {
        // Stride 28: [0..4) padding, [4..12) UV0 Float32x2, [12..16) padding, [16..28) Position Float32x3
        const int vertexCount = 3;
        var stream0 = new byte[vertexCount * 28];
        Vector3[] expectedPos = [new(1f, 2f, 3f), new(4f, 5f, 6f), new(7f, 8f, 9f)];
        Vector2[] expectedUv = [new(0.1f, 0.2f), new(0.3f, 0.4f), new(0.5f, 0.6f)];

        for (int i = 0; i < vertexCount; i++)
        {
            int o = i * 28;
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 4, 4), expectedUv[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 8, 4), expectedUv[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 16, 4), expectedPos[i].X);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 20, 4), expectedPos[i].Y);
            BinaryPrimitives.WriteSingleLittleEndian(stream0.AsSpan(o + 24, 4), expectedPos[i].Z);
        }

        var indexBytes = new byte[3 * 2];
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(indexBytes.AsSpan(4, 2), 2);

        var layout = new RawMeshBufferLayout(
            VertexCount: vertexCount,
            StreamStrides: [28],
            Attributes:
            [
                new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0, ExplicitOffset: 16),
                new(MeshVertexAttribute.TexCoord0, VertexAttributeDataFormat.Float32, 2, Stream: 0, ExplicitOffset: 4),
            ],
            IndexFormat: MeshIndexFormat.UInt16,
            SubMeshes: [new(IndexStart: 0, IndexCount: 3, BaseVertex: 0, MaterialIndex: 0)]);

        DecodedMeshData decoded = VertexBufferDecoder.Decode(layout, [stream0], indexBytes);
        Assert.Equal(expectedPos, decoded.Positions);
        Assert.Equal(expectedUv, decoded.Uv0);

        var outOfStrideLayout = layout with
        {
            Attributes = [new(MeshVertexAttribute.Position, VertexAttributeDataFormat.Float32, 3, Stream: 0, ExplicitOffset: 20)],
        };
        Assert.Throws<ArgumentException>(() => VertexBufferDecoder.Decode(outOfStrideLayout, [stream0], indexBytes));
    }
}
