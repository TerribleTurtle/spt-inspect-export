using BepInEx.Logging;
using InspectExport.Core;
using UnityEngine;
using SysVector2 = System.Numerics.Vector2;
using SysVector3 = System.Numerics.Vector3;
using SysVector4 = System.Numerics.Vector4;

namespace InspectExport.Plugin.Extraction;

/// <summary>
/// Captures Unity Mesh geometry on the main thread via CPU arrays (when readable) or
/// SkinnedMeshRenderer.BakeMesh, and emits lightweight pure-C# DeferredBundleMeshQuery descriptors
/// for non-readable meshes so .bundle disk I/O and LZ4 decompression run off the main thread.
/// </summary>
internal sealed class MeshExtractor(ManualLogSource logger)
{
    private readonly ManualLogSource _logger = logger;
    private readonly Dictionary<IntPtr, CapturedMeshSource?> _staticMeshCache = [];

    public int FailedCount { get; private set; }

    public CapturedMeshSource? CaptureFromMeshFilter(MeshFilter meshFilter)
    {
        Mesh? mesh = meshFilter.sharedMesh;
        if (mesh == null)
        {
            return null;
        }

        return CaptureStaticMesh(mesh);
    }

    public CapturedMeshSource? CaptureFromSkinnedMeshRenderer(SkinnedMeshRenderer smr, out bool usedBindPoseFallback)
    {
        usedBindPoseFallback = false;
        Mesh? baked = null;
        bool bakeThrew = false;
        try
        {
            baked = new Mesh();
            smr.BakeMesh(baked, false);
            if (baked.isReadable && baked.vertexCount > 0 && baked.subMeshCount > 0)
            {
                DecodedMeshData? decoded = ReadReadableUnityMesh(baked);
                if (decoded is not null)
                {
                    return CapturedMeshSource.Immediate(decoded);
                }
            }
        }
        catch (Exception ex)
        {
            bakeThrew = true;
            _logger.LogWarning($"[MeshExtractor] BakeMesh failed on '{smr.name}', falling back to unposed bind-pose sharedMesh: {ex.Message}");
        }
        finally
        {
            if (baked != null)
            {
                UnityEngine.Object.Destroy(baked);
            }
        }

        Mesh? shared = smr.sharedMesh;
        if (shared == null)
        {
            return null;
        }

        if (!bakeThrew)
        {
            _logger.LogWarning(
                $"[MeshExtractor] BakeMesh yielded 0 usable vertices on SkinnedMeshRenderer '{smr.name}', falling back to unposed bind-pose sharedMesh.");
        }

        usedBindPoseFallback = true;
        return CaptureStaticMesh(shared);
    }

    private CapturedMeshSource? CaptureStaticMesh(Mesh mesh)
    {
        if (_staticMeshCache.TryGetValue(mesh.Pointer, out CapturedMeshSource? cached))
        {
            return cached;
        }

        CapturedMeshSource? result = null;
        try
        {
            if (mesh.isReadable)
            {
                DecodedMeshData? decoded = ReadReadableUnityMesh(mesh);
                if (decoded is not null)
                {
                    result = CapturedMeshSource.Immediate(decoded);
                }
            }
            else
            {
                int vertexCount = mesh.vertexCount;
                int subMeshCount = mesh.subMeshCount;
                if (vertexCount > 0 && subMeshCount > 0)
                {
                    int firstIndexCount = mesh.GetSubMesh(0).indexCount;
                    var query = new DeferredBundleMeshQuery(
                        MeshCacheKey: mesh.Pointer.ToInt64(),
                        MeshName: mesh.name ?? string.Empty,
                        VertexCount: vertexCount,
                        SubMeshCount: subMeshCount,
                        FirstSubMeshIndexCount: firstIndexCount);
                    result = CapturedMeshSource.Deferred(query);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[MeshExtractor] Error capturing mesh '{mesh.name}': {ex.GetType().Name}: {ex.Message}");
        }

        _staticMeshCache[mesh.Pointer] = result;
        if (result is null)
        {
            FailedCount++;
        }

        return result;
    }

    private static DecodedMeshData? ReadReadableUnityMesh(Mesh mesh)
    {
        var unityVerts = mesh.vertices;
        if (unityVerts is null || unityVerts.Length == 0)
        {
            return null;
        }

        int count = unityVerts.Length;
        var positions = new SysVector3[count];
        for (int i = 0; i < count; i++)
        {
            Vector3 v = unityVerts[i];
            positions[i] = new SysVector3(v.x, v.y, v.z);
        }

        SysVector3[]? normals = null;
        var unityNormals = mesh.normals;
        if (unityNormals is not null && unityNormals.Length == count)
        {
            normals = new SysVector3[count];
            for (int i = 0; i < count; i++)
            {
                Vector3 n = unityNormals[i];
                normals[i] = new SysVector3(n.x, n.y, n.z);
            }
        }

        SysVector2[]? uv0 = null;
        var unityUv0 = mesh.uv;
        if (unityUv0 is not null && unityUv0.Length == count)
        {
            uv0 = new SysVector2[count];
            for (int i = 0; i < count; i++)
            {
                Vector2 u = unityUv0[i];
                uv0[i] = new SysVector2(u.x, u.y);
            }
        }

        SysVector2[]? uv1 = null;
        var unityUv1 = mesh.uv2;
        if (unityUv1 is not null && unityUv1.Length == count)
        {
            uv1 = new SysVector2[count];
            for (int i = 0; i < count; i++)
            {
                Vector2 u = unityUv1[i];
                uv1[i] = new SysVector2(u.x, u.y);
            }
        }

        SysVector4[]? colors = null;
        var unityColors = mesh.colors;
        if (unityColors is not null && unityColors.Length == count)
        {
            colors = new SysVector4[count];
            for (int i = 0; i < count; i++)
            {
                Color c = unityColors[i];
                colors[i] = new SysVector4(c.r, c.g, c.b, c.a);
            }
        }

        var subMeshes = new List<SubMeshIndices>(mesh.subMeshCount);
        for (int s = 0; s < mesh.subMeshCount; s++)
        {
            var smDesc = mesh.GetSubMesh(s);
            if (smDesc.topology != MeshTopology.Triangles || smDesc.indexCount <= 0)
            {
                continue;
            }

            var tris = mesh.GetTriangles(s);
            if (tris is null || tris.Length < 3 || tris.Length % 3 != 0)
            {
                continue;
            }

            var indices = new int[tris.Length];
            for (int i = 0; i < tris.Length; i++)
            {
                indices[i] = tris[i];
            }
            subMeshes.Add(new SubMeshIndices(s, indices));
        }

        return subMeshes.Count > 0
            ? new DecodedMeshData(positions, normals, uv0, uv1, colors, subMeshes.ToArray())
            : null;
    }
}
