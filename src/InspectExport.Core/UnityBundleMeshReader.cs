using System.Buffers.Binary;
using System.Text;

namespace InspectExport.Core;

/// <summary>
/// A mesh extracted from a UnityFS (.bundle) SerializedFile (Unity 6000.x / format version 22–23).
/// </summary>
public sealed record ParsedBundleMesh(
    string Name,
    int VertexCount,
    int SubMeshCount,
    int FirstSubMeshIndexCount,
    DecodedMeshData Geometry);

/// <summary>
/// Pure-.NET reader for UnityFS v7/v8 AssetBundles (uncompressed, LZMA, or LZ4/LZ4HC) containing
/// Unity 6000.x SerializedFiles (format versions 22 and 23 with mhtt TypeTrees).
/// Extracts Mesh geometry from inline m_VertexData or sibling .resS streaming nodes.
/// </summary>
public static class UnityBundleMeshReader
{
    private const int MeshClassId = 43;
    private const uint CommonStringMask = 0x80000000u;
    private const uint SerializedFileNodeFlag = 4u;
    private const int Align4Flag = 0x4000;
    private const string InstanceMeshSuffix = " (Instance)";

    private static readonly string[] NonItemFallbackSegments =
    [
        "maps/",
        "locations/",
        "location_objects/",
        "scenes/",
        "audio/",
        "ui/",
        "hideout/",
    ];

    // Common string table offsets (Unity 6000.5) used by Mesh TypeTrees.
    // Note: some Unity 6000.5 builds shift common string offsets by 1; we match by field name or known offsets.
    private static readonly Dictionary<uint, string> CommonStringByOffset = new()
    {
        [49] = "Array",
        [50] = "Array",
        [106] = "data",
        [107] = "data",
        [427] = "m_Name",
        [428] = "m_Name",
        [795] = "size",
        [796] = "size",
    };

    public static IReadOnlyList<ParsedBundleMesh> ReadMeshesFromFile(
        string bundlePath,
        Action<string>? onWarning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundlePath);
        return ReadMeshes(File.ReadAllBytes(bundlePath), onWarning);
    }

    public static IReadOnlyList<ParsedBundleMesh> ReadMeshes(
        ReadOnlySpan<byte> bundleBytes,
        Action<string>? onWarning = null)
    {
        (List<BundleNode> nodes, byte[] stream) = ReadUnityFs(bundleBytes);

        var resSMap = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.OrdinalIgnoreCase);
        var serializedNodes = new List<BundleNode>();

        foreach (BundleNode node in nodes)
        {
            if (node.Offset < 0 || node.Size < 0 || node.Offset + node.Size > stream.Length)
            {
                onWarning?.Invoke(
                    $"[UnityBundleMeshReader] Skipping UnityFS node '{node.Name}': range [{node.Offset}, +{node.Size}] exceeds stream length {stream.Length}.");
                continue;
            }

            if (node.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
            {
                resSMap[node.Name] = new ReadOnlyMemory<byte>(stream, (int)node.Offset, (int)node.Size);
            }
            else if ((node.Flags & SerializedFileNodeFlag) != 0)
            {
                serializedNodes.Add(node);
            }
        }

        var meshes = new List<ParsedBundleMesh>();
        foreach (BundleNode sfNode in serializedNodes)
        {
            try
            {
                var sfSpan = new ReadOnlySpan<byte>(stream, (int)sfNode.Offset, (int)sfNode.Size);
                ParseSerializedFileMeshes(sfSpan, sfNode.Name, resSMap, meshes, onWarning);
            }
            catch (Exception ex)
            {
                onWarning?.Invoke(
                    $"[UnityBundleMeshReader] Skipping SerializedFile '{sfNode.Name}': {ex.GetType().Name}: {ex.Message}");
            }
        }

        return meshes;
    }

    /// <summary>
    /// Normalizes a raw bundle path from EasyBundle (including decoding file:// / file:/// URIs)
    /// into a filesystem path suitable for File.Exists checks.
    /// </summary>
    public static string? NormalizeBundlePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string trimmed = rawPath.Trim();
        if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) &&
            uri.IsFile)
        {
            return uri.LocalPath;
        }

        return trimmed;
    }

    /// <summary>
    /// Returns true when a bundle key belongs to non-item bulk categories (maps, locations,
    /// scenes, audio, UI, hideout) that should be excluded from fallback bundle scans.
    /// Apply strictly to fallback candidates — never to primary item candidates.
    /// </summary>
    public static bool IsNonItemFallbackBundle(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        string normalized = key.Replace('\\', '/').TrimStart('/');
        for (int i = 0; i < NonItemFallbackSegments.Length; i++)
        {
            string seg = NonItemFallbackSegments[i];
            if (normalized.StartsWith(seg, StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains("/" + seg, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Strips Unity's runtime " (Instance)" suffix(es) from Mesh names for bundle matching.
    /// </summary>
    public static string NormalizeMeshName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        ReadOnlySpan<char> span = name.AsSpan();
        while (span.EndsWith(InstanceMeshSuffix, StringComparison.Ordinal))
        {
            span = span[..^InstanceMeshSuffix.Length];
        }

        return span.Length == name.Length ? name : span.ToString();
    }

    /// <summary>
    /// Finds the best matching parsed bundle mesh for a runtime Mesh query, normalizing trailing
    /// " (Instance)" suffixes and distinguishing exact (subMesh + firstIndexCount) vs weak matches.
    /// </summary>
    public static ParsedBundleMesh? FindBestMeshMatch(
        IReadOnlyList<ParsedBundleMesh> pool,
        string name,
        int vertexCount,
        int subMeshCount,
        int firstIndexCount,
        out bool isExactMatch)
    {
        string normalizedQuery = NormalizeMeshName(name);
        ParsedBundleMesh? nameAndVertsFallback = null;
        foreach (ParsedBundleMesh candidate in pool)
        {
            if (candidate.VertexCount != vertexCount)
            {
                continue;
            }

            if (!string.Equals(candidate.Name, name, StringComparison.Ordinal) &&
                !string.Equals(NormalizeMeshName(candidate.Name), normalizedQuery, StringComparison.Ordinal))
            {
                continue;
            }

            if (candidate.SubMeshCount == subMeshCount && candidate.FirstSubMeshIndexCount == firstIndexCount)
            {
                isExactMatch = true;
                return candidate;
            }

            nameAndVertsFallback ??= candidate;
        }

        isExactMatch = false;
        return nameAndVertsFallback;
    }

    /// <summary>
    /// Decompresses a raw LZ4 block (used by UnityFS LZ4 / LZ4HC block info and data blocks).
    /// </summary>
    public static byte[] DecompressLz4Block(ReadOnlySpan<byte> src, int uncompressedSize)
    {
        if (uncompressedSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(uncompressedSize));
        }

        var dst = new byte[uncompressedSize];
        DecompressLz4Block(src, dst);
        return dst;
    }

    private static void DecompressLz4Block(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int si = 0;
        int di = 0;

        while (si < src.Length)
        {
            byte token = src[si++];
            int literalLen = token >> 4;
            if (literalLen == 15)
            {
                while (si < src.Length)
                {
                    byte extra = src[si++];
                    literalLen += extra;
                    if (extra != 255)
                    {
                        break;
                    }
                }
            }

            if (si + literalLen > src.Length || di + literalLen > dst.Length)
            {
                throw new InvalidDataException("LZ4 literal extends past buffer boundary.");
            }

            src.Slice(si, literalLen).CopyTo(dst.Slice(di, literalLen));
            si += literalLen;
            di += literalLen;

            if (si >= src.Length)
            {
                break;
            }

            if (si + 2 > src.Length)
            {
                throw new InvalidDataException("Truncated LZ4 match offset.");
            }

            int offset = BinaryPrimitives.ReadUInt16LittleEndian(src.Slice(si, 2));
            si += 2;
            if (offset <= 0 || offset > di)
            {
                throw new InvalidDataException($"Invalid LZ4 match offset {offset} at output position {di}.");
            }

            int matchLen = (token & 0x0F) + 4;
            if ((token & 0x0F) == 15)
            {
                while (si < src.Length)
                {
                    byte extra = src[si++];
                    matchLen += extra;
                    if (extra != 255)
                    {
                        break;
                    }
                }
            }

            if (di + matchLen > dst.Length)
            {
                throw new InvalidDataException("LZ4 match extends past uncompressed buffer boundary.");
            }

            int matchSrc = di - offset;
            for (int k = 0; k < matchLen; k++)
            {
                dst[di++] = dst[matchSrc + k];
            }
        }

        if (di != dst.Length)
        {
            throw new InvalidDataException($"LZ4 decompressed {di} bytes, expected {dst.Length}.");
        }
    }

    private static (List<BundleNode> Nodes, byte[] Stream) ReadUnityFs(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        string signature = ReadNullTerminatedAscii(data, ref pos);
        if (signature != "UnityFS")
        {
            throw new InvalidDataException($"Unsupported bundle signature '{signature}' (expected 'UnityFS').");
        }

        uint formatVersion = ReadUInt32BE(data, ref pos);
        _ = ReadNullTerminatedAscii(data, ref pos); // unityPlayerVersion
        _ = ReadNullTerminatedAscii(data, ref pos); // unityEngineVersion

        _ = ReadUInt64BE(data, ref pos); // totalSize
        uint compressedInfoSize = ReadUInt32BE(data, ref pos);
        uint uncompressedInfoSize = ReadUInt32BE(data, ref pos);
        uint flags = ReadUInt32BE(data, ref pos);

        if (formatVersion >= 7)
        {
            pos = Align(pos, 16);
        }

        uint infoCompression = flags & 0x3Fu;
        bool infoAtEnd = (flags & 0x80u) != 0;
        ReadOnlySpan<byte> compressedInfo = infoAtEnd
            ? data.Slice(data.Length - (int)compressedInfoSize, (int)compressedInfoSize)
            : data.Slice(pos, (int)compressedInfoSize);

        if (!infoAtEnd)
        {
            pos += (int)compressedInfoSize;
        }

        byte[] infoBytes = new byte[uncompressedInfoSize];
        DecompressUnityBlock(compressedInfo, infoBytes, infoCompression);

        int ip = 16; // skip 16-byte uncompressed data hash
        ReadOnlySpan<byte> infoSpan = infoBytes;
        uint blockCount = ReadUInt32BE(infoSpan, ref ip);
        var blocks = new List<(uint UncompressedSize, uint CompressedSize, ushort BlockFlags)>((int)blockCount);
        long totalUncompressed = 0;
        for (int i = 0; i < blockCount; i++)
        {
            uint uSize = ReadUInt32BE(infoSpan, ref ip);
            uint cSize = ReadUInt32BE(infoSpan, ref ip);
            ushort bFlags = ReadUInt16BE(infoSpan, ref ip);
            blocks.Add((uSize, cSize, bFlags));
            totalUncompressed += uSize;
        }

        uint nodeCount = ReadUInt32BE(infoSpan, ref ip);
        var nodes = new List<BundleNode>((int)nodeCount);
        for (int i = 0; i < nodeCount; i++)
        {
            long nOffset = (long)ReadUInt64BE(infoSpan, ref ip);
            long nSize = (long)ReadUInt64BE(infoSpan, ref ip);
            uint nFlags = ReadUInt32BE(infoSpan, ref ip);
            string nName = ReadNullTerminatedAscii(infoSpan, ref ip);
            nodes.Add(new BundleNode(nOffset, nSize, nFlags, nName));
        }

        if ((flags & 0x200u) != 0)
        {
            pos = Align(pos, 16);
        }

        var stream = new byte[totalUncompressed];
        int dstPos = 0;
        foreach ((uint uSize, uint cSize, ushort bFlags) in blocks)
        {
            ReadOnlySpan<byte> chunk = data.Slice(pos, (int)cSize);
            pos += (int)cSize;
            uint bComp = (uint)(bFlags & 0x3F);
            DecompressUnityBlock(chunk, stream.AsSpan(dstPos, (int)uSize), bComp);
            dstPos += (int)uSize;
        }

        return (nodes, stream);
    }

    private static void DecompressUnityBlock(ReadOnlySpan<byte> src, Span<byte> dst, uint compressionType)
    {
        switch (compressionType)
        {
            case 0:
                if (src.Length != dst.Length)
                {
                    throw new InvalidDataException($"Uncompressed UnityFS block size mismatch: src={src.Length}, expected={dst.Length}.");
                }
                src.CopyTo(dst);
                break;
            case 1:
                LzmaDecoder.Decompress(src, dst);
                break;
            case 2:
            case 3:
                DecompressLz4Block(src, dst);
                break;
            default:
                throw new NotSupportedException($"Unsupported UnityFS compression type {compressionType}.");
        }
    }

    private static void ParseSerializedFileMeshes(
        ReadOnlySpan<byte> sf,
        string sfName,
        Dictionary<string, ReadOnlyMemory<byte>> resSMap,
        List<ParsedBundleMesh> results,
        Action<string>? onWarning)
    {
        if (sf.Length < 48)
        {
            onWarning?.Invoke($"[UnityBundleMeshReader] Skipping SerializedFile '{sfName}': header too short ({sf.Length} bytes).");
            return;
        }

        uint sfVersion = BinaryPrimitives.ReadUInt32BigEndian(sf.Slice(8, 4));
        if (sfVersion < 22)
        {
            onWarning?.Invoke(
                $"[UnityBundleMeshReader] Skipping SerializedFile '{sfName}': unsupported SerializedFile version {sfVersion} (requires >= 22; legacy Unity 2019.4/pre-Unity-6 bundles are not supported).");
            return;
        }

        bool bigEndian = sf[16] != 0;
        if (bigEndian)
        {
            onWarning?.Invoke($"[UnityBundleMeshReader] Skipping SerializedFile '{sfName}': big-endian SerializedFile is not supported.");
            return;
        }

        long dataOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(sf.Slice(32, 8));
        int sp = 48;
        _ = ReadNullTerminatedAscii(sf, ref sp); // unity version
        sp += 4; // target platform
        bool enableTypeTree = sf[sp++] != 0;
        if (!enableTypeTree)
        {
            onWarning?.Invoke(
                $"[UnityBundleMeshReader] Skipping SerializedFile '{sfName}': TypeTree is stripped (enableTypeTree=false).");
            return;
        }

        uint typeCount = ReadUInt32LE(sf, ref sp);
        var types = new (int ClassId, TypeTreeNode? Root)[typeCount];
        for (int ti = 0; ti < typeCount; ti++)
        {
            int classId = ReadInt32LE(sf, ref sp);
            _ = sf[sp++]; // isStrippedType
            short scriptTypeIndex = ReadInt16LE(sf, ref sp);
            if (classId == 114 || scriptTypeIndex >= 0)
            {
                sp += 16; // script id
            }
            sp += 16; // old type hash

            TypeTreeNode? root = null;
            if (sfVersion >= 23 && sp + 24 <= sf.Length && sf.Slice(sp + 20, 4).SequenceEqual("mhtt"u8))
            {
                uint blobSize = BinaryPrimitives.ReadUInt32LittleEndian(sf.Slice(sp + 16, 4));
                ReadOnlySpan<byte> blob = sf.Slice(sp + 20, (int)blobSize);
                sp = sp + 20 + (int)blobSize;
                uint depCount = ReadUInt32LE(sf, ref sp);
                sp += (int)depCount * 4;
                if (classId == MeshClassId)
                {
                    root = ParseMhttTypeTree(blob);
                }
            }
            else
            {
                // Standard v22 TypeTree
                int nodeCount = ReadInt32LE(sf, ref sp);
                int strLen = ReadInt32LE(sf, ref sp);
                ReadOnlySpan<byte> nodesBuf = sf.Slice(sp, nodeCount * 32);
                sp += nodeCount * 32;
                ReadOnlySpan<byte> strBuf = sf.Slice(sp, strLen);
                sp += strLen;
                uint depCount = ReadUInt32LE(sf, ref sp);
                sp += (int)depCount * 4;
                if (classId == MeshClassId)
                {
                    root = BuildTypeTreeFromNodes(nodesBuf, nodeCount, strBuf);
                }
            }

            types[ti] = (classId, root);
        }

        uint objectCount = ReadUInt32LE(sf, ref sp);
        for (int oi = 0; oi < objectCount; oi++)
        {
            sp = Align(sp, 4);
            long pathId = ReadInt64LE(sf, ref sp);
            long byteStart = (long)ReadUInt64LE(sf, ref sp);
            uint byteSize = ReadUInt32LE(sf, ref sp);
            int typeIndex = ReadInt32LE(sf, ref sp);

            if (typeIndex < 0 || typeIndex >= types.Length)
            {
                continue;
            }

            (int classId, TypeTreeNode? tree) = types[typeIndex];
            if (classId != MeshClassId || tree is null)
            {
                continue;
            }

            long objStart = dataOffset + byteStart;
            if (objStart < 0 || objStart + byteSize > sf.Length)
            {
                onWarning?.Invoke(
                    $"[UnityBundleMeshReader] Skipping mesh (pathId={pathId}) in '{sfName}': byte range [{objStart}, +{byteSize}] exceeds SerializedFile length {sf.Length}.");
                continue;
            }

            try
            {
                ReadOnlySpan<byte> objSpan = sf.Slice((int)objStart, (int)byteSize);
                ParsedBundleMesh? parsed = ParseMeshObject(objSpan, tree, resSMap, sfName, onWarning);
                if (parsed is not null)
                {
                    results.Add(parsed);
                }
            }
            catch (Exception ex)
            {
                onWarning?.Invoke(
                    $"[UnityBundleMeshReader] Skipping malformed mesh (pathId={pathId}) in '{sfName}': {ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    private static TypeTreeNode ParseMhttTypeTree(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 16 || !blob[..4].SequenceEqual("mhtt"u8))
        {
            throw new InvalidDataException("Invalid mhtt TypeTree blob.");
        }

        int numNodes = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(8, 4));
        int strLen = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(12, 4));
        ReadOnlySpan<byte> nodesBuf = blob.Slice(16, numNodes * 32);
        ReadOnlySpan<byte> strBuf = blob.Slice(16 + numNodes * 32, strLen);
        return BuildTypeTreeFromNodes(nodesBuf, numNodes, strBuf);
    }

    private static TypeTreeNode BuildTypeTreeFromNodes(ReadOnlySpan<byte> nodesBuf, int numNodes, ReadOnlySpan<byte> strBuf)
    {
        TypeTreeNode? root = null;
        var stack = new Stack<TypeTreeNode>();

        for (int i = 0; i < numNodes; i++)
        {
            int o = i * 32;
            byte level = nodesBuf[o + 2];
            byte flags = nodesBuf[o + 3];
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(nodesBuf.Slice(o + 8, 4));
            int byteSize = BinaryPrimitives.ReadInt32LittleEndian(nodesBuf.Slice(o + 12, 4));
            uint metaFlags = BinaryPrimitives.ReadUInt32LittleEndian(nodesBuf.Slice(o + 20, 4));

            string name = ResolveTypeTreeString(strBuf, nameOff);
            var node = new TypeTreeNode(level, flags, name, byteSize, metaFlags);

            while (stack.Count > 0 && stack.Peek().Level >= level)
            {
                stack.Pop();
            }

            if (stack.Count > 0)
            {
                stack.Peek().Children.Add(node);
            }
            else
            {
                root = node;
            }

            stack.Push(node);
        }

        return root ?? throw new InvalidDataException("Empty TypeTree.");
    }

    private static string ResolveTypeTreeString(ReadOnlySpan<byte> strBuf, uint offset)
    {
        if ((offset & CommonStringMask) != 0)
        {
            uint idx = offset & 0x7FFFFFFFu;
            return CommonStringByOffset.TryGetValue(idx, out string? name) ? name : $"#{idx}";
        }

        int start = (int)offset;
        int end = start;
        while (end < strBuf.Length && strBuf[end] != 0)
        {
            end++;
        }

        return Encoding.UTF8.GetString(strBuf.Slice(start, end - start));
    }

    private static ParsedBundleMesh? ParseMeshObject(
        ReadOnlySpan<byte> obj,
        TypeTreeNode root,
        Dictionary<string, ReadOnlyMemory<byte>> resSMap,
        string sfName,
        Action<string>? onWarning)
    {
        var acc = new MeshAccumulator();
        int pos = 0;
        ReadNode(obj, ref pos, root, acc, parentKey: null);

        if (acc.MeshCompression != 0)
        {
            onWarning?.Invoke(
                $"[UnityBundleMeshReader] Skipping mesh '{acc.Name}' in '{sfName}': Unity m_MeshCompression={acc.MeshCompression} is not supported.");
            return null;
        }

        if (acc.VertexCount <= 0)
        {
            return null;
        }

        ReadOnlySpan<byte> rawVertexBytes;
        if (acc.StreamSize > 0 && !string.IsNullOrEmpty(acc.StreamPath))
        {
            string resFileName = ExtractResourceFileName(acc.StreamPath);
            if (!resSMap.TryGetValue(resFileName, out ReadOnlyMemory<byte> resMem))
            {
                onWarning?.Invoke(
                    $"[UnityBundleMeshReader] Skipping mesh '{acc.Name}' in '{sfName}': missing streaming resource node '{resFileName}'.");
                return null;
            }

            if (acc.StreamOffset < 0 || acc.StreamOffset + acc.StreamSize > resMem.Length)
            {
                throw new InvalidDataException(
                    $"Mesh '{acc.Name}' stream range [{acc.StreamOffset}, +{acc.StreamSize}] exceeds '{resFileName}' ({resMem.Length} bytes).");
            }

            rawVertexBytes = resMem.Span.Slice((int)acc.StreamOffset, (int)acc.StreamSize);
        }
        else if (acc.InlineVertexData is { Length: > 0 })
        {
            rawVertexBytes = acc.InlineVertexData;
        }
        else
        {
            onWarning?.Invoke(
                $"[UnityBundleMeshReader] Skipping mesh '{acc.Name}' in '{sfName}': vertex buffer is empty (verts={acc.VertexCount}).");
            return null;
        }

        var attributes = new List<VertexAttributeLayout>();
        var streamMaxEnd = new Dictionary<int, int>();

        for (int chIdx = 0; chIdx < acc.Channels.Count; chIdx++)
        {
            RawChannel ch = acc.Channels[chIdx];
            int dimension = ch.Dimension & 0x0F;
            if (dimension == 0)
            {
                continue;
            }

            MeshVertexAttribute? mappedAttr = MapUnityChannelIndex(chIdx);
            VertexAttributeDataFormat format = MapUnityVertexFormat(ch.Format);
            int attrEnd = ch.Offset + dimension * VertexBufferDecoder.GetComponentByteSize(format);

            if (!streamMaxEnd.TryGetValue(ch.Stream, out int prevEnd) || attrEnd > prevEnd)
            {
                streamMaxEnd[ch.Stream] = attrEnd;
            }

            if (mappedAttr is not null)
            {
                attributes.Add(new VertexAttributeLayout(mappedAttr.Value, format, dimension, ch.Stream, ch.Offset));
            }
        }

        if (attributes.Count == 0 || streamMaxEnd.Count == 0)
        {
            return null;
        }

        int streamCount = streamMaxEnd.Keys.Max() + 1;
        var streamStrides = new int[streamCount];
        var vertexStreams = new byte[streamCount][];

        int streamCursor = 0;
        for (int s = 0; s < streamCount; s++)
        {
            int stride = streamMaxEnd.GetValueOrDefault(s, 0);
            streamStrides[s] = stride;
            if (stride == 0)
            {
                vertexStreams[s] = [];
                continue;
            }

            if (s > 0)
            {
                streamCursor = Align(streamCursor, 16);
            }

            int byteLen = checked(stride * acc.VertexCount);
            if (streamCursor + byteLen > rawVertexBytes.Length)
            {
                throw new InvalidDataException(
                    $"Mesh '{acc.Name}' stream {s} needs {streamCursor + byteLen} bytes, buffer has {rawVertexBytes.Length}.");
            }

            vertexStreams[s] = rawVertexBytes.Slice(streamCursor, byteLen).ToArray();
            streamCursor += byteLen;
        }

        MeshIndexFormat idxFmt = acc.IndexFormat == 1 ? MeshIndexFormat.UInt32 : MeshIndexFormat.UInt16;
        int idxSize = idxFmt == MeshIndexFormat.UInt32 ? 4 : 2;
        var subMeshRanges = new List<SubMeshBufferRange>(acc.SubMeshes.Count);
        for (int s = 0; s < acc.SubMeshes.Count; s++)
        {
            RawSubMesh sm = acc.SubMeshes[s];
            if (sm.Topology != 0 || sm.IndexCount <= 0)
            {
                continue;
            }

            subMeshRanges.Add(new SubMeshBufferRange(
                IndexStart: (int)(sm.FirstByte / idxSize),
                IndexCount: (int)sm.IndexCount,
                BaseVertex: (int)sm.BaseVertex,
                MaterialIndex: s));
        }

        if (subMeshRanges.Count == 0)
        {
            return null;
        }

        var layout = new RawMeshBufferLayout(acc.VertexCount, streamStrides, attributes, idxFmt, subMeshRanges);
        DecodedMeshData decoded = VertexBufferDecoder.Decode(layout, vertexStreams, acc.IndexBuffer);
        int firstSubIdxCount = (int)acc.SubMeshes[0].IndexCount;

        return new ParsedBundleMesh(acc.Name, acc.VertexCount, acc.SubMeshes.Count, firstSubIdxCount, decoded);
    }

    private static void ReadNode(
        ReadOnlySpan<byte> buf,
        ref int pos,
        TypeTreeNode node,
        MeshAccumulator acc,
        string? parentKey)
    {
        bool align = (node.MetaFlags & Align4Flag) != 0;

        if (node.Children.Count == 0)
        {
            int bsz = node.ByteSize;
            if (bsz <= 0)
            {
                throw new InvalidDataException($"Leaf TypeTree node '{node.Name}' has invalid ByteSize {bsz}.");
            }

            ReadOnlySpan<byte> slice = buf.Slice(pos, bsz);
            pos += bsz;
            CapturePrimitive(parentKey, node.Name, slice, acc);
        }
        else if (node.IsArray)
        {
            string? arrayKey = node.Name is "m_DataSize" or "m_IndexBuffer" or "m_Name" or "path"
                ? node.Name
                : parentKey;
            int count = ReadInt32LE(buf, ref pos);
            TypeTreeNode elem = node.Children[1];
            if (elem.Children.Count == 0 && elem.ByteSize > 0)
            {
                int byteLen = checked(count * elem.ByteSize);
                ReadOnlySpan<byte> bytes = buf.Slice(pos, byteLen);
                pos += byteLen;
                CaptureByteArray(arrayKey, bytes, acc);
            }
            else if (parentKey == "m_SubMeshes")
            {
                for (int i = 0; i < count; i++)
                {
                    acc.BeginSubMesh();
                    ReadNode(buf, ref pos, elem, acc, "SubMesh");
                    acc.EndSubMesh();
                }
            }
            else if (parentKey == "m_Channels")
            {
                for (int i = 0; i < count; i++)
                {
                    acc.BeginChannel();
                    ReadNode(buf, ref pos, elem, acc, "ChannelInfo");
                    acc.EndChannel();
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    SkipNode(buf, ref pos, elem);
                }
            }
        }
        else
        {
            string? nextKey = node.Name switch
            {
                "m_Name" or "m_SubMeshes" or "m_IndexBuffer" or "m_VertexData"
                    or "m_Channels" or "m_DataSize" or "m_StreamData" or "path" => node.Name,
                _ => parentKey,
            };

            if (node.Name is "m_Shapes" or "m_BindPose" or "m_BoneNameHashes" or "m_BonesAABB"
                or "m_VariableBoneCountWeights" or "m_CompressedMesh" or "m_LocalAABB"
                or "m_BakedConvexCollisionMesh" or "m_BakedTriangleCollisionMesh" or "m_MeshLodInfo")
            {
                foreach (TypeTreeNode child in node.Children)
                {
                    SkipNode(buf, ref pos, child);
                }
            }
            else
            {
                foreach (TypeTreeNode child in node.Children)
                {
                    ReadNode(buf, ref pos, child, acc, nextKey);
                }
            }
        }

        if (align)
        {
            pos = Align(pos, 4);
        }
    }

    private static void SkipNode(ReadOnlySpan<byte> buf, ref int pos, TypeTreeNode node)
    {
        bool align = (node.MetaFlags & Align4Flag) != 0;

        if (node.Children.Count == 0)
        {
            pos += node.ByteSize;
        }
        else if (node.IsArray)
        {
            int count = ReadInt32LE(buf, ref pos);
            TypeTreeNode elem = node.Children[1];
            if (elem.Children.Count == 0 && elem.ByteSize > 0)
            {
                pos += checked(count * elem.ByteSize);
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    SkipNode(buf, ref pos, elem);
                }
            }
        }
        else
        {
            foreach (TypeTreeNode child in node.Children)
            {
                SkipNode(buf, ref pos, child);
            }
        }

        if (align)
        {
            pos = Align(pos, 4);
        }
    }

    private static void CapturePrimitive(string? parentKey, string name, ReadOnlySpan<byte> slice, MeshAccumulator acc)
    {
        switch (parentKey)
        {
            case "SubMesh":
                switch (name)
                {
                    case "firstByte": acc.CurrentSubMesh.FirstByte = BinaryPrimitives.ReadUInt32LittleEndian(slice); break;
                    case "indexCount": acc.CurrentSubMesh.IndexCount = BinaryPrimitives.ReadUInt32LittleEndian(slice); break;
                    case "topology": acc.CurrentSubMesh.Topology = BinaryPrimitives.ReadInt32LittleEndian(slice); break;
                    case "baseVertex": acc.CurrentSubMesh.BaseVertex = BinaryPrimitives.ReadUInt32LittleEndian(slice); break;
                }
                return;
            case "ChannelInfo":
                switch (name)
                {
                    case "stream": acc.CurrentChannel.Stream = slice[0]; break;
                    case "offset": acc.CurrentChannel.Offset = slice[0]; break;
                    case "format": acc.CurrentChannel.Format = slice[0]; break;
                    case "dimension": acc.CurrentChannel.Dimension = slice[0]; break;
                }
                return;
            case "m_VertexData":
                if (name == "m_VertexCount")
                {
                    acc.VertexCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(slice);
                }
                return;
            case "m_StreamData":
                if (name == "offset")
                {
                    acc.StreamOffset = slice.Length == 8
                        ? (long)BinaryPrimitives.ReadUInt64LittleEndian(slice)
                        : BinaryPrimitives.ReadUInt32LittleEndian(slice);
                }
                else if (name == "size")
                {
                    acc.StreamSize = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                }
                return;
            default:
                switch (name)
                {
                    case "m_MeshCompression": acc.MeshCompression = slice[0]; break;
                    case "m_IndexFormat": acc.IndexFormat = BinaryPrimitives.ReadInt32LittleEndian(slice); break;
                }
                return;
        }
    }

    private static void CaptureByteArray(string? parentKey, ReadOnlySpan<byte> bytes, MeshAccumulator acc)
    {
        switch (parentKey)
        {
            case "m_Name":
                acc.Name = Encoding.UTF8.GetString(bytes);
                break;
            case "path":
                acc.StreamPath = Encoding.UTF8.GetString(bytes);
                break;
            case "m_IndexBuffer":
                acc.IndexBuffer = bytes.ToArray();
                break;
            case "m_DataSize":
                acc.InlineVertexData = bytes.ToArray();
                break;
        }
    }

    private static string ExtractResourceFileName(string streamPath)
    {
        int slash = streamPath.LastIndexOf('/');
        return slash >= 0 ? streamPath[(slash + 1)..] : streamPath;
    }

    private static MeshVertexAttribute? MapUnityChannelIndex(int channelIndex) => channelIndex switch
    {
        0 => MeshVertexAttribute.Position,
        1 => MeshVertexAttribute.Normal,
        2 => MeshVertexAttribute.Tangent,
        3 => MeshVertexAttribute.Color,
        4 => MeshVertexAttribute.TexCoord0,
        5 => MeshVertexAttribute.TexCoord1,
        6 => MeshVertexAttribute.TexCoord2,
        7 => MeshVertexAttribute.TexCoord3,
        12 => MeshVertexAttribute.BlendWeight,
        13 => MeshVertexAttribute.BlendIndices,
        _ => null,
    };

    private static VertexAttributeDataFormat MapUnityVertexFormat(byte format) => format switch
    {
        0 => VertexAttributeDataFormat.Float32,
        1 => VertexAttributeDataFormat.Float16,
        2 => VertexAttributeDataFormat.UNorm8,
        3 => VertexAttributeDataFormat.SNorm8,
        4 => VertexAttributeDataFormat.UNorm16,
        5 => VertexAttributeDataFormat.SNorm16,
        6 => VertexAttributeDataFormat.UInt8,
        7 => VertexAttributeDataFormat.SInt8,
        8 => VertexAttributeDataFormat.UInt16,
        9 => VertexAttributeDataFormat.SInt16,
        10 => VertexAttributeDataFormat.UInt32,
        11 => VertexAttributeDataFormat.SInt32,
        _ => throw new NotSupportedException($"Unsupported Unity vertex channel format {format}."),
    };

    private static int Align(int value, int alignment) => (value + alignment - 1) & ~(alignment - 1);

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, ref int pos)
    {
        int start = pos;
        while (pos < data.Length && data[pos] != 0)
        {
            pos++;
        }

        if (pos >= data.Length)
        {
            throw new InvalidDataException("Unterminated C-string in UnityFS/SerializedFile.");
        }

        string s = Encoding.ASCII.GetString(data.Slice(start, pos - start));
        pos++;
        return s;
    }

    private static ushort ReadUInt16BE(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort v = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static uint ReadUInt32BE(ReadOnlySpan<byte> data, ref int pos)
    {
        uint v = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static ulong ReadUInt64BE(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong v = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static short ReadInt16LE(ReadOnlySpan<byte> data, ref int pos)
    {
        short v = BinaryPrimitives.ReadInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static int ReadInt32LE(ReadOnlySpan<byte> data, ref int pos)
    {
        int v = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static uint ReadUInt32LE(ReadOnlySpan<byte> data, ref int pos)
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static long ReadInt64LE(ReadOnlySpan<byte> data, ref int pos)
    {
        long v = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static ulong ReadUInt64LE(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private readonly record struct BundleNode(long Offset, long Size, uint Flags, string Name);

    private sealed class TypeTreeNode(byte level, byte flags, string name, int byteSize, uint metaFlags)
    {
        public byte Level { get; } = level;
        public bool IsArray { get; } = (flags & 1) != 0;
        public string Name { get; } = name;
        public int ByteSize { get; } = byteSize;
        public uint MetaFlags { get; } = metaFlags;
        public List<TypeTreeNode> Children { get; } = [];
    }

    private struct RawSubMesh
    {
        public uint FirstByte;
        public uint IndexCount;
        public int Topology;
        public uint BaseVertex;
    }

    private struct RawChannel
    {
        public byte Stream;
        public byte Offset;
        public byte Format;
        public byte Dimension;
    }

    private sealed class MeshAccumulator
    {
        public string Name = string.Empty;
        public byte MeshCompression;
        public int IndexFormat;
        public byte[] IndexBuffer = [];
        public int VertexCount;
        public byte[]? InlineVertexData;
        public long StreamOffset;
        public uint StreamSize;
        public string StreamPath = string.Empty;
        public List<RawSubMesh> SubMeshes { get; } = [];
        public List<RawChannel> Channels { get; } = [];
        public RawSubMesh CurrentSubMesh;
        public RawChannel CurrentChannel;

        public void BeginSubMesh() => CurrentSubMesh = default;
        public void EndSubMesh() => SubMeshes.Add(CurrentSubMesh);
        public void BeginChannel() => CurrentChannel = default;
        public void EndChannel() => Channels.Add(CurrentChannel);
    }
}
