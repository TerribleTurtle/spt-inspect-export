using System.Buffers.Binary;
using System.Numerics;

namespace InspectExport.Core;

public enum MeshVertexAttribute
{
    Position,
    Normal,
    Tangent,
    Color,
    TexCoord0,
    TexCoord1,
    TexCoord2,
    TexCoord3,
    BlendWeight,
    BlendIndices,
}

public enum VertexAttributeDataFormat
{
    Float32,
    Float16,
    UNorm8,
    SNorm8,
    UNorm16,
    SNorm16,
    UInt8,
    SInt8,
    UInt16,
    SInt16,
    UInt32,
    SInt32,
}

public enum MeshIndexFormat
{
    UInt16,
    UInt32,
}

public sealed record VertexAttributeLayout(
    MeshVertexAttribute Attribute,
    VertexAttributeDataFormat Format,
    int Dimension,
    int Stream,
    int? ExplicitOffset = null);

public sealed record SubMeshBufferRange(
    int IndexStart,
    int IndexCount,
    int BaseVertex,
    int MaterialIndex);

public sealed record RawMeshBufferLayout(
    int VertexCount,
    IReadOnlyList<int> StreamStrides,
    IReadOnlyList<VertexAttributeLayout> Attributes,
    MeshIndexFormat IndexFormat,
    IReadOnlyList<SubMeshBufferRange> SubMeshes);

public sealed record SubMeshIndices(int MaterialIndex, int[] Indices);

/// <summary>
/// Decoded mesh vertex and index arrays in Unity left-handed coordinate space.
/// </summary>
public sealed record DecodedMeshData(
    Vector3[] Positions,
    Vector3[]? Normals,
    Vector2[]? Uv0,
    Vector2[]? Uv1,
    Vector4[]? Colors,
    SubMeshIndices[] SubMeshes);

/// <summary>
/// Unpacks raw GPU vertex streams and index buffers into typed CPU arrays.
/// </summary>
public static class VertexBufferDecoder
{
    public static DecodedMeshData Decode(
        RawMeshBufferLayout layout,
        IReadOnlyList<byte[]> vertexStreams,
        ReadOnlySpan<byte> indexBytes)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(vertexStreams);

        if (layout.VertexCount <= 0)
        {
            throw new ArgumentException("VertexCount must be positive.", nameof(layout));
        }

        if (layout.StreamStrides.Count == 0)
        {
            throw new ArgumentException("At least one vertex stream stride is required.", nameof(layout));
        }

        if (vertexStreams.Count < layout.StreamStrides.Count)
        {
            throw new ArgumentException(
                $"Expected at least {layout.StreamStrides.Count} vertex streams, got {vertexStreams.Count}.",
                nameof(vertexStreams));
        }

        var resolved = ResolveAttributeOffsets(layout, vertexStreams);

        if (!resolved.TryGetValue(MeshVertexAttribute.Position, out ResolvedAttribute posAttr))
        {
            throw new ArgumentException("Vertex layout must contain a Position attribute.", nameof(layout));
        }

        if (posAttr.Dimension < 3)
        {
            throw new ArgumentException(
                $"Position attribute requires at least 3 components, got {posAttr.Dimension}.",
                nameof(layout));
        }

        int vertexCount = layout.VertexCount;
        var positions = DecodeVector3(posAttr, vertexStreams[posAttr.Stream], layout.StreamStrides[posAttr.Stream], vertexCount);

        Vector3[]? normals = null;
        if (resolved.TryGetValue(MeshVertexAttribute.Normal, out ResolvedAttribute normAttr))
        {
            if (normAttr.Dimension < 3)
            {
                throw new ArgumentException($"Normal attribute requires at least 3 components, got {normAttr.Dimension}.", nameof(layout));
            }
            normals = DecodeVector3(normAttr, vertexStreams[normAttr.Stream], layout.StreamStrides[normAttr.Stream], vertexCount);
        }

        Vector2[]? uv0 = null;
        if (resolved.TryGetValue(MeshVertexAttribute.TexCoord0, out ResolvedAttribute uv0Attr))
        {
            if (uv0Attr.Dimension < 2)
            {
                throw new ArgumentException($"TexCoord0 attribute requires at least 2 components, got {uv0Attr.Dimension}.", nameof(layout));
            }
            uv0 = DecodeVector2(uv0Attr, vertexStreams[uv0Attr.Stream], layout.StreamStrides[uv0Attr.Stream], vertexCount);
        }

        Vector2[]? uv1 = null;
        if (resolved.TryGetValue(MeshVertexAttribute.TexCoord1, out ResolvedAttribute uv1Attr))
        {
            if (uv1Attr.Dimension < 2)
            {
                throw new ArgumentException($"TexCoord1 attribute requires at least 2 components, got {uv1Attr.Dimension}.", nameof(layout));
            }
            uv1 = DecodeVector2(uv1Attr, vertexStreams[uv1Attr.Stream], layout.StreamStrides[uv1Attr.Stream], vertexCount);
        }

        Vector4[]? colors = null;
        if (resolved.TryGetValue(MeshVertexAttribute.Color, out ResolvedAttribute colorAttr))
        {
            if (colorAttr.Dimension < 3)
            {
                throw new ArgumentException($"Color attribute requires at least 3 components, got {colorAttr.Dimension}.", nameof(layout));
            }
            colors = DecodeVector4(colorAttr, vertexStreams[colorAttr.Stream], layout.StreamStrides[colorAttr.Stream], vertexCount, defaultW: 1f);
        }

        SubMeshIndices[] subMeshes = DecodeSubMeshes(layout, indexBytes);

        return new DecodedMeshData(positions, normals, uv0, uv1, colors, subMeshes);
    }

    public static int GetComponentByteSize(VertexAttributeDataFormat format) => format switch
    {
        VertexAttributeDataFormat.Float32 or VertexAttributeDataFormat.UInt32 or VertexAttributeDataFormat.SInt32 => 4,
        VertexAttributeDataFormat.Float16 or VertexAttributeDataFormat.UNorm16 or VertexAttributeDataFormat.SNorm16
            or VertexAttributeDataFormat.UInt16 or VertexAttributeDataFormat.SInt16 => 2,
        VertexAttributeDataFormat.UNorm8 or VertexAttributeDataFormat.SNorm8
            or VertexAttributeDataFormat.UInt8 or VertexAttributeDataFormat.SInt8 => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported vertex attribute format."),
    };

    private static Dictionary<MeshVertexAttribute, ResolvedAttribute> ResolveAttributeOffsets(
        RawMeshBufferLayout layout,
        IReadOnlyList<byte[]> vertexStreams)
    {
        var cursors = new int[layout.StreamStrides.Count];
        var usedStreams = new bool[layout.StreamStrides.Count];
        var resolved = new Dictionary<MeshVertexAttribute, ResolvedAttribute>();

        foreach (VertexAttributeLayout attr in layout.Attributes)
        {
            if (attr.Stream < 0 || attr.Stream >= layout.StreamStrides.Count)
            {
                throw new ArgumentException(
                    $"Attribute {attr.Attribute} references invalid stream {attr.Stream}.",
                    nameof(layout));
            }

            if (attr.Dimension is < 1 or > 4)
            {
                throw new ArgumentException(
                    $"Attribute {attr.Attribute} has invalid dimension {attr.Dimension} (expected 1..4).",
                    nameof(layout));
            }

            int compSize = GetComponentByteSize(attr.Format);
            int byteSize = attr.Dimension * compSize;
            int offset = attr.ExplicitOffset ?? cursors[attr.Stream];
            int stride = layout.StreamStrides[attr.Stream];

            if (stride <= 0 || offset < 0 || (long)offset + byteSize > stride)
            {
                throw new ArgumentException(
                    $"Attribute {attr.Attribute} (offset {offset}, size {byteSize}) exceeds stream {attr.Stream} stride ({stride}).",
                    nameof(layout));
            }

            if (!resolved.TryAdd(attr.Attribute, new ResolvedAttribute(attr.Format, attr.Dimension, attr.Stream, offset, compSize)))
            {
                throw new ArgumentException(
                    $"Duplicate vertex attribute {attr.Attribute} in layout.",
                    nameof(layout));
            }

            cursors[attr.Stream] = Math.Max(cursors[attr.Stream], offset + byteSize);
            usedStreams[attr.Stream] = true;
        }

        for (int s = 0; s < usedStreams.Length; s++)
        {
            if (!usedStreams[s])
            {
                continue;
            }

            long requiredBytes = (long)layout.VertexCount * layout.StreamStrides[s];
            if (vertexStreams[s] is null || vertexStreams[s].Length < requiredBytes)
            {
                throw new ArgumentException(
                    $"Vertex stream {s} has {vertexStreams[s]?.Length ?? 0} bytes, but {requiredBytes} bytes are required for {layout.VertexCount} vertices.",
                    nameof(vertexStreams));
            }
        }

        return resolved;
    }

    private static Vector3[] DecodeVector3(ResolvedAttribute attr, ReadOnlySpan<byte> stream, int stride, int vertexCount)
    {
        var result = new Vector3[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            int baseOffset = i * stride + attr.Offset;
            float x = ReadComponent(stream.Slice(baseOffset, attr.ComponentSize), attr.Format);
            float y = ReadComponent(stream.Slice(baseOffset + attr.ComponentSize, attr.ComponentSize), attr.Format);
            float z = ReadComponent(stream.Slice(baseOffset + attr.ComponentSize * 2, attr.ComponentSize), attr.Format);
            result[i] = new Vector3(x, y, z);
        }
        return result;
    }

    private static Vector2[] DecodeVector2(ResolvedAttribute attr, ReadOnlySpan<byte> stream, int stride, int vertexCount)
    {
        var result = new Vector2[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            int baseOffset = i * stride + attr.Offset;
            float x = ReadComponent(stream.Slice(baseOffset, attr.ComponentSize), attr.Format);
            float y = ReadComponent(stream.Slice(baseOffset + attr.ComponentSize, attr.ComponentSize), attr.Format);
            result[i] = new Vector2(x, y);
        }
        return result;
    }

    private static Vector4[] DecodeVector4(
        ResolvedAttribute attr,
        ReadOnlySpan<byte> stream,
        int stride,
        int vertexCount,
        float defaultW)
    {
        var result = new Vector4[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            int baseOffset = i * stride + attr.Offset;
            float x = ReadComponent(stream.Slice(baseOffset, attr.ComponentSize), attr.Format);
            float y = ReadComponent(stream.Slice(baseOffset + attr.ComponentSize, attr.ComponentSize), attr.Format);
            float z = ReadComponent(stream.Slice(baseOffset + attr.ComponentSize * 2, attr.ComponentSize), attr.Format);
            float w = attr.Dimension >= 4
                ? ReadComponent(stream.Slice(baseOffset + attr.ComponentSize * 3, attr.ComponentSize), attr.Format)
                : defaultW;
            result[i] = new Vector4(x, y, z, w);
        }
        return result;
    }

    private static float ReadComponent(ReadOnlySpan<byte> bytes, VertexAttributeDataFormat format) => format switch
    {
        VertexAttributeDataFormat.Float32 => BinaryPrimitives.ReadSingleLittleEndian(bytes),
        VertexAttributeDataFormat.Float16 => (float)BinaryPrimitives.ReadHalfLittleEndian(bytes),
        VertexAttributeDataFormat.UNorm8 => bytes[0] / 255f,
        VertexAttributeDataFormat.SNorm8 => MathF.Max((sbyte)bytes[0] / 127f, -1f),
        VertexAttributeDataFormat.UNorm16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes) / 65535f,
        VertexAttributeDataFormat.SNorm16 => MathF.Max(BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32767f, -1f),
        VertexAttributeDataFormat.UInt8 => bytes[0],
        VertexAttributeDataFormat.SInt8 => (sbyte)bytes[0],
        VertexAttributeDataFormat.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        VertexAttributeDataFormat.SInt16 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
        VertexAttributeDataFormat.UInt32 => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
        VertexAttributeDataFormat.SInt32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, "Unsupported vertex attribute format."),
    };

    private static SubMeshIndices[] DecodeSubMeshes(RawMeshBufferLayout layout, ReadOnlySpan<byte> indexBytes)
    {
        int indexByteSize = layout.IndexFormat switch
        {
            MeshIndexFormat.UInt16 => 2,
            MeshIndexFormat.UInt32 => 4,
            _ => throw new ArgumentOutOfRangeException(nameof(layout), layout.IndexFormat, "Unsupported index format."),
        };

        var subMeshes = new SubMeshIndices[layout.SubMeshes.Count];
        for (int s = 0; s < layout.SubMeshes.Count; s++)
        {
            SubMeshBufferRange range = layout.SubMeshes[s];
            if (range.IndexStart < 0 || range.IndexCount < 0)
            {
                throw new ArgumentException($"Submesh {s} has negative index range.", nameof(layout));
            }

            if (range.IndexCount % 3 != 0)
            {
                throw new ArgumentException(
                    $"Submesh {s} IndexCount ({range.IndexCount}) must be a multiple of 3.",
                    nameof(layout));
            }

            long endByte = ((long)range.IndexStart + range.IndexCount) * indexByteSize;
            if (endByte > indexBytes.Length)
            {
                throw new ArgumentException(
                    $"Index buffer too small for submesh {s}: need {endByte} bytes, got {indexBytes.Length}.",
                    nameof(indexBytes));
            }

            var indices = new int[range.IndexCount];
            for (int i = 0; i < range.IndexCount; i++)
            {
                int byteOffset = (range.IndexStart + i) * indexByteSize;
                long rawIndex = layout.IndexFormat == MeshIndexFormat.UInt16
                    ? BinaryPrimitives.ReadUInt16LittleEndian(indexBytes.Slice(byteOffset, 2))
                    : BinaryPrimitives.ReadUInt32LittleEndian(indexBytes.Slice(byteOffset, 4));

                long resolvedIndex = rawIndex + range.BaseVertex;
                if (resolvedIndex < 0 || resolvedIndex >= layout.VertexCount)
                {
                    throw new InvalidDataException(
                        $"Submesh {s} index {i} resolves to vertex {resolvedIndex} (raw {rawIndex} + baseVertex {range.BaseVertex}), outside [0, {layout.VertexCount}).");
                }

                indices[i] = (int)resolvedIndex;
            }

            subMeshes[s] = new SubMeshIndices(range.MaterialIndex, indices);
        }

        return subMeshes;
    }

    private readonly record struct ResolvedAttribute(
        VertexAttributeDataFormat Format,
        int Dimension,
        int Stream,
        int Offset,
        int ComponentSize);
}
