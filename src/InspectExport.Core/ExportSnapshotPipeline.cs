using System.Diagnostics;
using System.Numerics;
using System.Runtime.ExceptionServices;

namespace InspectExport.Core;

/// <summary>
/// Pure-C# snapshot of a captured RGBA8 texture (read on the Unity main thread) with a stable
/// deduplication key (e.g., native texture pointer converted to Int64).
/// </summary>
public sealed record CapturedTextureRef(
    long TextureKey,
    RgbaImage Image);

/// <summary>
/// Pure-C# snapshot of a Unity material's shader parameters and captured raw RGBA textures,
/// ready for off-thread channel packing and parallel PNG encoding.
/// </summary>
public sealed record CapturedMaterialSnapshot(
    string Name,
    MaterialAlphaMode AlphaMode = MaterialAlphaMode.Opaque,
    float AlphaCutoff = 0.5f,
    bool DoubleSided = false,
    Vector4? BaseColorFactor = null,
    bool IsGlassOrOptic = false,
    bool IsReticle = false,
    bool IsDepthZwrite = false,
    bool IsEftSMap = false,
    bool IsEftLegacySpec = false,
    bool ApplyBaseTint = false,
    Vector3? BaseTintLinear = null,
    float OpacityScale = 1f,
    float NormalScale = 1f,
    float Specularness = 1f,
    float Glossness = 1f,
    float GlossMapScale = 1f,
    float SpecPower = 1f,
    float Shininess = 0.07812f,
    float SpecValsX = 1.1f,
    float FallbackMetallic = 0f,
    float FallbackRoughness = 0.65f,
    Vector3? SpecularColorFactor = null,
    Vector3? ReflectColorLinear = null,
    Vector3? EmissiveFactor = null,
    bool HasReticleMarkTexture = false,
    InspectExportMaterialExtras? Extras = null,
    CapturedTextureRef? MainTexture = null,
    CapturedTextureRef? SpecMapTexture = null,
    CapturedTextureRef? AlignedSpecAlphaTexture = null,
    CapturedTextureRef? TintMaskTexture = null,
    CapturedTextureRef? BumpTexture = null,
    CapturedTextureRef? DepthZwriteSpecTexture = null,
    CapturedTextureRef? MetallicGlossTexture = null,
    CapturedTextureRef? EmissiveTexture = null,
    float EmissiveStrength = 1f,
    bool IsUnlit = false,
    TextureUvTransform? TextureTransform = null);

/// <summary>
/// Pure-C# lookup descriptor for a non-readable Unity Mesh to be resolved from disk .bundle files
/// on a background thread.
/// </summary>
public sealed record DeferredBundleMeshQuery(
    long MeshCacheKey,
    string MeshName,
    int VertexCount,
    int SubMeshCount,
    int FirstSubMeshIndexCount);

/// <summary>
/// Mesh geometry captured either immediately on the main thread (readable/baked) or deferred for
/// background .bundle resolution.
/// </summary>
public sealed record CapturedMeshSource(
    DecodedMeshData? ImmediateGeometry,
    DeferredBundleMeshQuery? DeferredQuery)
{
    public static CapturedMeshSource Immediate(DecodedMeshData geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        return new CapturedMeshSource(geometry, null);
    }

    public static CapturedMeshSource Deferred(DeferredBundleMeshQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return new CapturedMeshSource(null, query);
    }
}

/// <summary>
/// Pure-C# snapshot of a renderer's mesh source and global material indices.
/// </summary>
public sealed record CapturedMeshSnapshot(
    string MeshName,
    CapturedMeshSource Source,
    int[] SharedMaterialIndices);

/// <summary>
/// Pure-C# snapshot of a scene hierarchy node captured on the Unity main thread.
/// </summary>
public sealed record CapturedNodeSnapshot(
    string Name,
    LocalTransform UnityLocalTransform,
    bool IsRoot,
    bool IsSocket,
    bool HasContainedSlotItem,
    string SourceRenderer,
    CapturedMeshSnapshot? Mesh = null,
    InspectExportNodeExtras? Extras = null,
    IReadOnlyList<CapturedNodeSnapshot>? Children = null);

/// <summary>
/// Self-contained, Unity-free scene snapshot handed from the main thread to a background worker.
/// </summary>
public sealed record CapturedSceneSnapshot(
    string SceneName,
    CapturedNodeSnapshot RootNode,
    IReadOnlyList<CapturedMaterialSnapshot> Materials,
    InspectExportNodeExtras RootExtras,
    bool IncludeEmptySockets = true,
    int SkippedRendererCount = 0,
    int ImmediateFailedMeshCount = 0)
{
    /// <summary>
    /// Counts how many nodes carry a captured (immediate or deferred) mesh candidate.
    /// </summary>
    public int CountCandidateMeshes() => CountCandidateMeshesRecursive(RootNode);

    private static int CountCandidateMeshesRecursive(CapturedNodeSnapshot node)
    {
        int count = node.Mesh is not null ? 1 : 0;
        if (node.Children is not null)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                count += CountCandidateMeshesRecursive(node.Children[i]);
            }
        }
        return count;
    }
}

/// <summary>
/// Configuration for off-thread snapshot compilation and GLB generation.
/// </summary>
public sealed record ExportPipelineOptions(
    PngCompressionMode CompressionMode = PngCompressionMode.Compact,
    int MaxDegreeOfParallelism = 0,
    GltfExportOptions? GltfOptions = null)
{
    public static ExportPipelineOptions Default { get; } = new();

    public int ResolveParallelism()
    {
        if (MaxDegreeOfParallelism > 0)
        {
            return MaxDegreeOfParallelism;
        }

        return ComputeDefaultParallelism(Environment.ProcessorCount);
    }

    public static int ComputeDefaultParallelism(int processorCount)
        => Math.Clamp(processorCount - 1, 1, 8);
}

public sealed record CompiledSceneResult(
    ExportSceneDescriptor Scene,
    int ExportedMeshCount,
    int FailedMeshCount,
    int OccupiedSocketCount,
    int EmptySocketCount,
    int SkippedRendererCount,
    int UniquePngEncodeCount,
    int PngCacheHits,
    long ResolveMeshesMs = 0,
    long MaterialEncodeMs = 0);

public sealed record CompiledGlbResult(
    byte[] GlbBytes,
    CompiledSceneResult SceneResult,
    long ResolveMeshesMs,
    long MaterialEncodeMs,
    long GlbBuildMs);

/// <summary>
/// Compiles pure-C# scene snapshots off the Unity main thread: resolves deferred bundle meshes,
/// deduplicates and encodes PNG textures in parallel, and builds the final Blender-ready .glb.
/// </summary>
public static class ExportSnapshotPipeline
{
    public static bool IsGlassOrOpticLensShader(string? shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        return shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("BackLens", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("ScopeLens", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Lens", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsUnlitShader(string? shaderName)
    {
        if (string.IsNullOrWhiteSpace(shaderName))
        {
            return false;
        }

        return shaderName.StartsWith("Unlit/", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("/Unlit", StringComparison.OrdinalIgnoreCase);
    }

    public static CompiledSceneResult CompileScene(
        CapturedSceneSnapshot snapshot,
        Func<DeferredBundleMeshQuery, DecodedMeshData?>? deferredMeshResolver = null,
        ExportPipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.RootNode);
        ArgumentNullException.ThrowIfNull(snapshot.Materials);
        ArgumentNullException.ThrowIfNull(snapshot.RootExtras);

        ExportPipelineOptions effectiveOptions = options ?? ExportPipelineOptions.Default;
        return CompileSceneCore(snapshot, deferredMeshResolver, effectiveOptions, out _, out _);
    }

    public static CompiledGlbResult CompileToGlb(
        CapturedSceneSnapshot snapshot,
        Func<DeferredBundleMeshQuery, DecodedMeshData?>? deferredMeshResolver = null,
        ExportPipelineOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(snapshot.RootNode);
        ArgumentNullException.ThrowIfNull(snapshot.Materials);
        ArgumentNullException.ThrowIfNull(snapshot.RootExtras);

        ExportPipelineOptions effectiveOptions = options ?? ExportPipelineOptions.Default;
        CompiledSceneResult compiled = CompileSceneCore(
            snapshot,
            deferredMeshResolver,
            effectiveOptions,
            out long resolveMeshesMs,
            out long materialEncodeMs);

        if (compiled.ExportedMeshCount == 0)
        {
            return new CompiledGlbResult([], compiled, resolveMeshesMs, materialEncodeMs, GlbBuildMs: 0);
        }

        var glbSw = Stopwatch.StartNew();
        GltfExportOptions gltfOptions = effectiveOptions.GltfOptions ?? GltfExportOptions.BlenderReady;
        byte[] glbBytes = GltfExportBuilder.BuildGlb(compiled.Scene, gltfOptions);
        glbSw.Stop();

        return new CompiledGlbResult(
            glbBytes,
            compiled,
            resolveMeshesMs,
            materialEncodeMs,
            glbSw.ElapsedMilliseconds);
    }

    private static CompiledSceneResult CompileSceneCore(
        CapturedSceneSnapshot snapshot,
        Func<DeferredBundleMeshQuery, DecodedMeshData?>? deferredMeshResolver,
        ExportPipelineOptions options,
        out long resolveMeshesMs,
        out long materialEncodeMs)
    {
        var meshSw = Stopwatch.StartNew();
        var meshState = new MeshResolutionState(deferredMeshResolver);
        ExportNodeDescriptor rootNode = ResolveNodeRecursive(
            snapshot.RootNode,
            snapshot.RootExtras,
            snapshot.IncludeEmptySockets,
            meshState)!;
        meshSw.Stop();
        resolveMeshesMs = meshSw.ElapsedMilliseconds;

        int totalFailedMeshes = snapshot.ImmediateFailedMeshCount + meshState.DeferredFailedCount;

        if (meshState.ExportedMeshCount == 0)
        {
            materialEncodeMs = 0;
            var emptyScene = new ExportSceneDescriptor(
                SceneName: snapshot.SceneName,
                RootNode: rootNode,
                Materials: [],
                RootExtras: rootNode.Extras ?? snapshot.RootExtras);

            return new CompiledSceneResult(
                Scene: emptyScene,
                ExportedMeshCount: 0,
                FailedMeshCount: totalFailedMeshes,
                OccupiedSocketCount: meshState.OccupiedSockets,
                EmptySocketCount: meshState.EmptySockets,
                SkippedRendererCount: snapshot.SkippedRendererCount,
                UniquePngEncodeCount: 0,
                PngCacheHits: 0,
                ResolveMeshesMs: resolveMeshesMs,
                MaterialEncodeMs: 0);
        }

        var matSw = Stopwatch.StartNew();
        (ExportMaterialDescriptor[] materials, int uniquePngCount, int pngCacheHits) = CompileMaterialsParallel(
            snapshot.Materials,
            meshState.ReferencedMaterialIndices,
            options.CompressionMode,
            options.ResolveParallelism());
        matSw.Stop();
        materialEncodeMs = matSw.ElapsedMilliseconds;

        var scene = new ExportSceneDescriptor(
            SceneName: snapshot.SceneName,
            RootNode: rootNode,
            Materials: materials,
            RootExtras: rootNode.Extras ?? snapshot.RootExtras);

        return new CompiledSceneResult(
            Scene: scene,
            ExportedMeshCount: meshState.ExportedMeshCount,
            FailedMeshCount: totalFailedMeshes,
            OccupiedSocketCount: meshState.OccupiedSockets,
            EmptySocketCount: meshState.EmptySockets,
            SkippedRendererCount: snapshot.SkippedRendererCount,
            UniquePngEncodeCount: uniquePngCount,
            PngCacheHits: pngCacheHits,
            ResolveMeshesMs: resolveMeshesMs,
            MaterialEncodeMs: materialEncodeMs);
    }

    private static ExportNodeDescriptor? ResolveNodeRecursive(
        CapturedNodeSnapshot node,
        InspectExportNodeExtras rootExtras,
        bool includeEmptySockets,
        MeshResolutionState state)
    {
        ExportMeshDescriptor? meshDescriptor = null;
        string resolvedRenderer = "None";

        if (node.Mesh is CapturedMeshSnapshot meshSnap)
        {
            DecodedMeshData? decoded = state.ResolveMesh(meshSnap.Source);
            if (decoded is not null)
            {
                DecodedMeshData remapped = RemapSubMeshMaterials(
                    decoded,
                    meshSnap.SharedMaterialIndices,
                    state.ReferencedMaterialIndices);
                meshDescriptor = new ExportMeshDescriptor(meshSnap.MeshName, remapped);
                resolvedRenderer = node.SourceRenderer;
            }
        }

        var children = new List<ExportNodeDescriptor>();
        if (node.Children is not null)
        {
            for (int i = 0; i < node.Children.Count; i++)
            {
                ExportNodeDescriptor? child = ResolveNodeRecursive(
                    node.Children[i],
                    rootExtras,
                    includeEmptySockets,
                    state);
                if (child is not null)
                {
                    children.Add(child);
                }
            }
        }

        bool hasGeometryOrChildren = meshDescriptor is not null || children.Count > 0;
        if (!node.IsRoot && !hasGeometryOrChildren)
        {
            if (!node.IsSocket || !includeEmptySockets)
            {
                return null;
            }
        }

        InspectExportNodeExtras? extras = node.Extras;
        if (node.IsRoot)
        {
            extras = (extras ?? rootExtras) with { SourceRenderer = resolvedRenderer };
        }
        else if (node.IsSocket)
        {
            bool occupied = node.HasContainedSlotItem || children.Count > 0 || meshDescriptor is not null;
            if (occupied)
            {
                state.OccupiedSockets++;
            }
            else
            {
                state.EmptySockets++;
            }

            if (extras is not null)
            {
                extras = extras with
                {
                    Occupied = occupied,
                    SourceRenderer = resolvedRenderer,
                };
            }
        }
        else if (meshDescriptor is null)
        {
            extras = null;
        }
        else if (extras is not null)
        {
            extras = extras with { SourceRenderer = resolvedRenderer };
        }

        if (meshDescriptor is not null)
        {
            state.ExportedMeshCount++;
        }

        return new ExportNodeDescriptor(
            Name: node.Name,
            UnityLocalTransform: node.UnityLocalTransform,
            Mesh: meshDescriptor,
            Extras: extras,
            Children: children.Count > 0 ? children : null);
    }

    private static DecodedMeshData RemapSubMeshMaterials(
        DecodedMeshData geometry,
        int[] sharedMaterialIndices,
        HashSet<int> referencedMaterialIndices)
    {
        var remapped = new SubMeshIndices[geometry.SubMeshes.Length];
        for (int i = 0; i < geometry.SubMeshes.Length; i++)
        {
            SubMeshIndices sm = geometry.SubMeshes[i];
            int globalMatIndex = (sm.MaterialIndex >= 0 && sm.MaterialIndex < sharedMaterialIndices.Length)
                ? sharedMaterialIndices[sm.MaterialIndex]
                : (sharedMaterialIndices.Length > 0 ? sharedMaterialIndices[0] : -1);
            if (globalMatIndex >= 0)
            {
                referencedMaterialIndices.Add(globalMatIndex);
            }
            remapped[i] = new SubMeshIndices(globalMatIndex, sm.Indices);
        }

        return geometry with { SubMeshes = remapped };
    }

    private static (ExportMaterialDescriptor[] Materials, int UniquePngCount, int PngCacheHits) CompileMaterialsParallel(
        IReadOnlyList<CapturedMaterialSnapshot> snapshots,
        HashSet<int> referencedMaterialIndices,
        PngCompressionMode compressionMode,
        int maxDegreeOfParallelism)
    {
        if (snapshots.Count == 0)
        {
            return ([], 0, 0);
        }

        var pngJobIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var pngJobs = new List<Func<PngCompressionMode, byte[]>>();
        int pngCacheHits = 0;

        int RegisterPngJob(string cacheKey, Func<PngCompressionMode, byte[]> jobFactory)
        {
            if (pngJobIndexByKey.TryGetValue(cacheKey, out int existingIndex))
            {
                pngCacheHits++;
                return existingIndex;
            }

            int index = pngJobs.Count;
            pngJobIndexByKey[cacheKey] = index;
            pngJobs.Add(jobFactory);
            return index;
        }

        // Deduplicate ComputeMeanAlpha per (TextureKey, Width, Height) when EFT specular shaders need it.
        var meanAlphaIndexByKey = new Dictionary<(long TextureKey, int Width, int Height), int>();
        var meanAlphaImages = new List<RgbaImage>();

        int RegisterMeanAlpha(CapturedTextureRef mainTex)
        {
            var key = (mainTex.TextureKey, mainTex.Image.Width, mainTex.Image.Height);
            if (meanAlphaIndexByKey.TryGetValue(key, out int idx))
            {
                return idx;
            }

            int newIndex = meanAlphaImages.Count;
            meanAlphaIndexByKey[key] = newIndex;
            meanAlphaImages.Add(mainTex.Image);
            return newIndex;
        }

        var plans = new MaterialCompilePlan[snapshots.Count];
        for (int i = 0; i < snapshots.Count; i++)
        {
            CapturedMaterialSnapshot mat = snapshots[i];
            if (!referencedMaterialIndices.Contains(i))
            {
                plans[i] = new MaterialCompilePlan(
                    Snapshot: mat,
                    BaseColorFactor: mat.BaseColorFactor ?? Vector4.One,
                    MetallicFactor: Math.Clamp(mat.FallbackMetallic, 0f, 1f),
                    RoughnessFactor: Math.Clamp(mat.FallbackRoughness, 0f, 1f),
                    BaseColorJobIndex: -1,
                    MetallicRoughnessJobIndex: -1,
                    NormalJobIndex: -1,
                    EmissiveJobIndex: -1,
                    EmissiveFactor: null,
                    EmissiveStrength: 1f,
                    SpecularFactor: null,
                    SpecularMeanAlphaIndex: -1,
                    SpecularStrengthParam: 1f,
                    SpecularColorFactor: null,
                    TransmissionFactor: null,
                    IndexOfRefraction: null);
                continue;
            }

            Vector4 baseColorFactor = mat.BaseColorFactor ?? Vector4.One;
            Vector3 baseTintLinear = mat.BaseTintLinear ?? Vector3.One;

            int baseColorJobIdx = -1;
            if (mat.MainTexture is CapturedTextureRef mainTex)
            {
                CapturedTextureRef? alignedSpecAlpha =
                    (mat.AlphaMode is MaterialAlphaMode.Mask or MaterialAlphaMode.Blend) && mat.IsEftSMap
                        ? mat.AlignedSpecAlphaTexture
                        : null;
                bool stripMainAlphaWhenNoSpec = mat.IsEftSMap
                    && mat.AlphaMode is MaterialAlphaMode.Mask or MaterialAlphaMode.Blend
                    && alignedSpecAlpha is null;

                var colorVec3 = new Vector3(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z);
                string alphaTag = mat.AlphaMode == MaterialAlphaMode.Opaque || stripMainAlphaWhenNoSpec
                    ? "rgb24"
                    : alignedSpecAlpha is not null
                        ? $"smapA:{alignedSpecAlpha.TextureKey}"
                        : mat.IsDepthZwrite
                            ? FormattableString.Invariant($"dzw:{mat.OpacityScale:F4}")
                            : "rgba";
                string tintTag = mat.ApplyBaseTint
                    ? FormattableString.Invariant(
                        $":tint:{(mat.TintMaskTexture?.TextureKey ?? 0L)}:{FormatVec3(colorVec3)}:{FormatVec3(baseTintLinear)}")
                    : string.Empty;
                string key = $"bc:{mainTex.TextureKey}:{mainTex.Image.Width}x{mainTex.Image.Height}:{alphaTag}{tintTag}";

                CapturedTextureRef? capturedTintMask = mat.TintMaskTexture;
                bool applyTint = mat.ApplyBaseTint;
                MaterialAlphaMode alphaMode = mat.AlphaMode;
                bool isDepthZwrite = mat.IsDepthZwrite;
                float opacityScale = mat.OpacityScale;

                baseColorJobIdx = RegisterPngJob(key, mode =>
                    TextureChannelPacker.EncodeBaseColorPng(
                        mainTex.Image,
                        applyTint,
                        capturedTintMask?.Image,
                        colorVec3,
                        baseTintLinear,
                        alphaMode,
                        alignedSpecAlpha?.Image,
                        isDepthZwrite,
                        opacityScale,
                        mode,
                        flipVertical: true,
                        stripMainAlphaWhenNoSpec: stripMainAlphaWhenNoSpec));

                if (mat.ApplyBaseTint)
                {
                    baseColorFactor = new Vector4(1f, 1f, 1f, baseColorFactor.W);
                }
            }
            else if (mat.IsReticle && mat.HasReticleMarkTexture && mat.EmissiveTexture is CapturedTextureRef reticleMarkTex)
            {
                string key = $"bc_reticle:{reticleMarkTex.TextureKey}:{reticleMarkTex.Image.Width}x{reticleMarkTex.Image.Height}";
                baseColorJobIdx = RegisterPngJob(key, mode =>
                    TextureChannelPacker.EncodeReticleBaseColorPng(
                        reticleMarkTex.Image,
                        mode,
                        flipVertical: true));
                baseColorFactor = new Vector4(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z, 1f);
            }
            else if (mat.ApplyBaseTint)
            {
                baseColorFactor = new Vector4(
                    Math.Clamp(baseColorFactor.X * baseTintLinear.X, 0f, 1f),
                    Math.Clamp(baseColorFactor.Y * baseTintLinear.Y, 0f, 1f),
                    Math.Clamp(baseColorFactor.Z * baseTintLinear.Z, 0f, 1f),
                    baseColorFactor.W);
            }

            int normalJobIdx = -1;
            if (!mat.IsUnlit && mat.BumpTexture is CapturedTextureRef bumpTex)
            {
                string key = $"norm_rgb24:{bumpTex.TextureKey}:{bumpTex.Image.Width}x{bumpTex.Image.Height}";
                normalJobIdx = RegisterPngJob(key, mode =>
                    TextureChannelPacker.EncodeNormalMapPng(
                        bumpTex.Image, NormalMapEncoding.UnityAgOrRg, mode, flipVertical: true));
            }

            int metallicRoughnessJobIdx = -1;
            float metallicFactor = 0f;
            float roughnessFactor = 0.65f;
            float? specularFactor = null;
            int specularMeanAlphaIdx = -1;
            float specularStrengthParam = 1f;
            Vector3? specularColorFactor = mat.SpecularColorFactor;
            float? transmissionFactor = null;
            float? indexOfRefraction = null;

            if (mat.IsUnlit)
            {
                metallicFactor = 0f;
                roughnessFactor = 1f;
                specularColorFactor = null;
            }
            else if (mat.IsGlassOrOptic)
            {
                metallicFactor = 0f;
                roughnessFactor = 0.05f;
                transmissionFactor = 0.92f;
                indexOfRefraction = 1.52f;
                specularFactor = 0.85f;

                if (specularColorFactor is Vector3 sc && (sc.X + sc.Y + sc.Z) < 0.15f)
                {
                    specularColorFactor = mat.ReflectColorLinear ?? Vector3.One;
                }

                // Physical transmission keeps Alpha = 1.0 so Fresnel reflections are not attenuated.
                if (mat.MainTexture is null)
                {
                    baseColorFactor = new Vector4(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z, 1f);
                }
            }
            else if (mat.IsReticle)
            {
                // Reticles are emissive masked planes: no Transmission/IOR so they never refract or fail in EEVEE.
                metallicFactor = 0f;
                roughnessFactor = 0.5f;
                transmissionFactor = null;
                indexOfRefraction = null;
                specularFactor = 0f;
                specularColorFactor = null;
            }
            else if (mat.IsDepthZwrite)
            {
                // Windowed magazines: solid opaque polymer stays opaque (no uniform transmissionFactor),
                // while _MainTex.a * _OpacityScale + Blend drives the translucent smoke window.
                metallicFactor = 0f;

                if (mat.DepthZwriteSpecTexture is CapturedTextureRef specTex)
                {
                    float glossness = mat.Glossness;
                    string key = FormattableString.Invariant(
                        $"mr_dzw:{specTex.TextureKey}:{specTex.Image.Width}x{specTex.Image.Height}:{glossness:F4}");
                    metallicRoughnessJobIdx = RegisterPngJob(key, mode =>
                        TextureChannelPacker.EncodeEftDepthZwritePng(
                            specTex.Image, glossness, mode, minRoughness: 0.05f, flipVertical: true));
                    metallicFactor = 1f;
                    roughnessFactor = 1f;
                }
                else
                {
                    roughnessFactor = 0.08f;
                }

                specularFactor = Math.Clamp(mat.SpecPower, 0.15f, 1f);
            }
            else if (mat.MetallicGlossTexture is CapturedTextureRef mgTex)
            {
                float glossScale = mat.GlossMapScale;
                string key = FormattableString.Invariant(
                    $"mr_mg:{mgTex.TextureKey}:{mgTex.Image.Width}x{mgTex.Image.Height}:{glossScale:F4}");
                metallicRoughnessJobIdx = RegisterPngJob(key, mode =>
                    TextureChannelPacker.EncodeMetallicGlossPng(
                        mgTex.Image, glossScale, mode, flipVertical: true));
                metallicFactor = 1f;
                roughnessFactor = 1f;
            }
            else if (mat.IsEftSMap)
            {
                if (mat.SpecMapTexture is CapturedTextureRef specMapTex)
                {
                    float specularness = mat.Specularness;
                    string key = FormattableString.Invariant(
                        $"mr_smap:{specMapTex.TextureKey}:{specMapTex.Image.Width}x{specMapTex.Image.Height}:{specularness:F4}");
                    metallicRoughnessJobIdx = RegisterPngJob(key, mode =>
                        TextureChannelPacker.EncodeEftSMapPng(
                            specMapTex.Image, specularness, mode, flipVertical: true));
                    metallicFactor = 1f;
                    roughnessFactor = 1f;
                }
                else
                {
                    metallicFactor = 0f;
                    roughnessFactor = TextureChannelPacker.BlinnPhongToGgxRoughness(mat.Specularness * 128f);
                }

                specularStrengthParam = mat.Glossness;
                if (mat.MainTexture is CapturedTextureRef smapMain)
                {
                    specularMeanAlphaIdx = RegisterMeanAlpha(smapMain);
                }
                else
                {
                    specularFactor = TextureChannelPacker.ComputeEftSpecularFactor(1f, mat.Glossness, mat.SpecValsX);
                }
            }
            else if (mat.IsEftLegacySpec)
            {
                metallicFactor = 0f;
                roughnessFactor = TextureChannelPacker.BlinnPhongToGgxRoughness(mat.Shininess * mat.SpecPower * 128f);

                specularStrengthParam = mat.SpecPower;
                if (mat.MainTexture is CapturedTextureRef legacyMain)
                {
                    specularMeanAlphaIdx = RegisterMeanAlpha(legacyMain);
                }
                else
                {
                    specularFactor = TextureChannelPacker.ComputeEftSpecularFactor(1f, mat.SpecPower, mat.SpecValsX);
                }
            }
            else
            {
                metallicFactor = Math.Clamp(mat.FallbackMetallic, 0f, 1f);
                roughnessFactor = Math.Clamp(mat.FallbackRoughness, 0f, 1f);
            }

            Vector3? emissiveFactor = mat.IsUnlit ? null : mat.EmissiveFactor;
            float emissiveStrength = float.IsFinite(mat.EmissiveStrength) && mat.EmissiveStrength > 0f
                ? mat.EmissiveStrength
                : 1f;
            bool usedReticleColorFallback = false;
            if (!mat.IsUnlit && mat.HasReticleMarkTexture && (emissiveFactor is null || emissiveFactor == Vector3.Zero))
            {
                emissiveFactor = new Vector3(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z);
                usedReticleColorFallback = true;
            }

            int emissiveJobIdx = -1;
            bool emissionActive = !mat.IsUnlit && (emissiveFactor is Vector3 ef ? ef != Vector3.Zero : mat.EmissiveTexture is not null);
            if (emissionActive && mat.EmissiveTexture is CapturedTextureRef emTex)
            {
                string key = $"em_rgb24:{emTex.TextureKey}:{emTex.Image.Width}x{emTex.Image.Height}";
                emissiveJobIdx = RegisterPngJob(key, mode =>
                    TextureChannelPacker.EncodePngRgb24FromRgba(
                        emTex.Image.Pixels, emTex.Image.Width, emTex.Image.Height, mode, flipVertical: true));
            }

            if (usedReticleColorFallback && emissiveJobIdx < 0)
            {
                emissiveFactor = null;
            }

            if (mat.IsReticle && emissionActive)
            {
                emissiveStrength = MathF.Max(emissiveStrength, 1.5f);
            }

            plans[i] = new MaterialCompilePlan(
                Snapshot: mat,
                BaseColorFactor: baseColorFactor,
                MetallicFactor: metallicFactor,
                RoughnessFactor: roughnessFactor,
                BaseColorJobIndex: baseColorJobIdx,
                MetallicRoughnessJobIndex: metallicRoughnessJobIdx,
                NormalJobIndex: normalJobIdx,
                EmissiveJobIndex: emissiveJobIdx,
                EmissiveFactor: emissiveFactor,
                EmissiveStrength: emissiveStrength,
                SpecularFactor: specularFactor,
                SpecularMeanAlphaIndex: specularMeanAlphaIdx,
                SpecularStrengthParam: specularStrengthParam,
                SpecularColorFactor: specularColorFactor,
                TransmissionFactor: transmissionFactor,
                IndexOfRefraction: indexOfRefraction);
        }

        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism) };

        // Compute deduplicated mean alphas in parallel (when needed by EFT specular materials).
        float[] meanAlphas = meanAlphaImages.Count > 0 ? new float[meanAlphaImages.Count] : [];
        if (meanAlphaImages.Count == 1 || parallelOptions.MaxDegreeOfParallelism == 1)
        {
            for (int i = 0; i < meanAlphaImages.Count; i++)
            {
                meanAlphas[i] = TextureChannelPacker.ComputeMeanAlpha(meanAlphaImages[i]);
            }
        }
        else if (meanAlphaImages.Count > 1)
        {
            ExecuteParallelUnwrapped(meanAlphaImages.Count, parallelOptions, i =>
            {
                meanAlphas[i] = TextureChannelPacker.ComputeMeanAlpha(meanAlphaImages[i]);
            });
        }

        // Execute all unique texture packing + PNG encoding jobs in parallel.
        byte[][] encodedPngs = pngJobs.Count > 0 ? new byte[pngJobs.Count][] : [];
        if (pngJobs.Count == 1 || parallelOptions.MaxDegreeOfParallelism == 1)
        {
            for (int i = 0; i < pngJobs.Count; i++)
            {
                encodedPngs[i] = pngJobs[i](compressionMode);
            }
        }
        else if (pngJobs.Count > 1)
        {
            ExecuteParallelUnwrapped(pngJobs.Count, parallelOptions, i =>
            {
                encodedPngs[i] = pngJobs[i](compressionMode);
            });
        }

        var result = new ExportMaterialDescriptor[plans.Length];
        for (int i = 0; i < plans.Length; i++)
        {
            MaterialCompilePlan plan = plans[i];
            CapturedMaterialSnapshot mat = plan.Snapshot;

            float? resolvedSpecFactor = plan.SpecularMeanAlphaIndex >= 0
                ? TextureChannelPacker.ComputeEftSpecularFactor(
                    meanAlphas[plan.SpecularMeanAlphaIndex],
                    plan.SpecularStrengthParam,
                    mat.SpecValsX)
                : plan.SpecularFactor;

            result[i] = new ExportMaterialDescriptor(
                Name: mat.Name,
                AlphaMode: mat.AlphaMode,
                AlphaCutoff: mat.AlphaCutoff,
                DoubleSided: mat.DoubleSided,
                BaseColorFactor: plan.BaseColorFactor,
                MetallicFactor: plan.MetallicFactor,
                RoughnessFactor: plan.RoughnessFactor,
                BaseColorPng: plan.BaseColorJobIndex >= 0 ? encodedPngs[plan.BaseColorJobIndex] : null,
                MetallicRoughnessPng: plan.MetallicRoughnessJobIndex >= 0 ? encodedPngs[plan.MetallicRoughnessJobIndex] : null,
                NormalPng: plan.NormalJobIndex >= 0 ? encodedPngs[plan.NormalJobIndex] : null,
                NormalScale: float.IsFinite(mat.NormalScale) && mat.NormalScale >= 0f ? mat.NormalScale : 1f,
                EmissivePng: plan.EmissiveJobIndex >= 0 ? encodedPngs[plan.EmissiveJobIndex] : null,
                EmissiveFactor: plan.EmissiveFactor,
                Extras: mat.Extras,
                SpecularFactor: resolvedSpecFactor,
                SpecularColorFactor: plan.SpecularColorFactor,
                TransmissionFactor: plan.TransmissionFactor,
                IndexOfRefraction: plan.IndexOfRefraction,
                EmissiveStrength: plan.EmissiveStrength,
                IsUnlit: mat.IsUnlit,
                TextureTransform: mat.TextureTransform);
        }

        return (result, pngJobs.Count, pngCacheHits);
    }

    private static void ExecuteParallelUnwrapped(int count, ParallelOptions parallelOptions, Action<int> body)
    {
        try
        {
            Parallel.For(0, count, parallelOptions, body);
        }
        catch (AggregateException agg)
        {
            AggregateException flat = agg.Flatten();
            if (flat.InnerExceptions.Count > 0)
            {
                ExceptionDispatchInfo.Capture(flat.InnerExceptions[0]).Throw();
            }
            throw;
        }
    }

    private static string FormatVec3(Vector3 v)
        => FormattableString.Invariant($"{v.X:F3},{v.Y:F3},{v.Z:F3}");

    private sealed class MeshResolutionState(Func<DeferredBundleMeshQuery, DecodedMeshData?>? resolver)
    {
        private readonly Func<DeferredBundleMeshQuery, DecodedMeshData?>? _resolver = resolver;
        private readonly Dictionary<long, DecodedMeshData?> _deferredCache = [];

        public HashSet<int> ReferencedMaterialIndices { get; } = [];
        public int ExportedMeshCount { get; set; }
        public int OccupiedSockets { get; set; }
        public int EmptySockets { get; set; }
        public int DeferredFailedCount { get; private set; }

        public DecodedMeshData? ResolveMesh(CapturedMeshSource source)
        {
            if (source.ImmediateGeometry is not null)
            {
                return source.ImmediateGeometry;
            }

            if (source.DeferredQuery is not DeferredBundleMeshQuery query)
            {
                return null;
            }

            if (_deferredCache.TryGetValue(query.MeshCacheKey, out DecodedMeshData? cached))
            {
                return cached;
            }

            DecodedMeshData? resolved = _resolver?.Invoke(query);
            _deferredCache[query.MeshCacheKey] = resolved;
            if (resolved is null)
            {
                DeferredFailedCount++;
            }

            return resolved;
        }
    }

    private readonly record struct MaterialCompilePlan(
        CapturedMaterialSnapshot Snapshot,
        Vector4 BaseColorFactor,
        float MetallicFactor,
        float RoughnessFactor,
        int BaseColorJobIndex,
        int MetallicRoughnessJobIndex,
        int NormalJobIndex,
        int EmissiveJobIndex,
        Vector3? EmissiveFactor,
        float EmissiveStrength,
        float? SpecularFactor,
        int SpecularMeanAlphaIndex,
        float SpecularStrengthParam,
        Vector3? SpecularColorFactor,
        float? TransmissionFactor,
        float? IndexOfRefraction);
}
