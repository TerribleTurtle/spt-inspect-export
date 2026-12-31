using BepInEx.Logging;
using InspectExport.Core;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using SysVector3 = System.Numerics.Vector3;
using SysVector4 = System.Numerics.Vector4;

namespace InspectExport.Plugin.Extraction;

/// <summary>
/// Captures EFT/Unity material parameters and non-readable GPU textures on the Unity main thread
/// via format-aware RenderTexture blits into pure-C# CapturedMaterialSnapshot records.
/// All channel packing, normal unpacking, and PNG encoding runs off-thread in ExportSnapshotPipeline.
/// </summary>
internal sealed class TextureExtractor(ManualLogSource logger) : IDisposable
{
    private static readonly string[] KnownFloatProps =
    [
        "_Glossiness", "_Glossness", "_GlossMapScale", "_Smoothness", "_Metallic",
        "_BumpScale", "_NormalIntensity", "_Specularness", "_SpecPower", "_Shininess",
        "_Cutoff", "_UseCutoff", "_HasTint", "_OpacityScale", "_Opacity",
        "_Cull", "_Specular", "_FresPow", "_FresAdd", "_Tinted",
        "_Mode", "_SrcBlend", "_DstBlend", "_ZWrite", "_Surface",
        "_Temperature", "_SpecIntensity", "_GlossScale", "_Roughness",
    ];

    private readonly ManualLogSource _logger = logger;
    private readonly Dictionary<(IntPtr Ptr, int Width, int Height), RgbaImage?> _blitCache = [];
    private readonly Dictionary<(int Width, int Height, bool IsSrgb), Texture2D> _scratchTextures = [];
    private readonly Dictionary<IntPtr, int> _materialIndexByPtr = [];
    private readonly List<CapturedMaterialSnapshot> _materialSnapshots = [];

    public IReadOnlyList<CapturedMaterialSnapshot> MaterialSnapshots => _materialSnapshots;
    public int BlitCount { get; private set; }
    public int FailedTextureCount { get; private set; }

    public void Dispose()
    {
        foreach (Texture2D scratch in _scratchTextures.Values)
        {
            if (scratch != null)
            {
                UnityEngine.Object.Destroy(scratch);
            }
        }
        _scratchTextures.Clear();
    }

    public int GetOrAddMaterial(Material? material)
    {
        if (material == null)
        {
            return -1;
        }

        if (_materialIndexByPtr.TryGetValue(material.Pointer, out int existingIndex))
        {
            return existingIndex;
        }

        int index = _materialSnapshots.Count;
        _materialIndexByPtr[material.Pointer] = index;
        _materialSnapshots.Add(CaptureMaterialSnapshot(material));
        return index;
    }

    private CapturedMaterialSnapshot CaptureMaterialSnapshot(Material mat)
    {
        string matName = string.IsNullOrWhiteSpace(mat.name) ? $"material_{_materialSnapshots.Count}" : mat.name;
        string shaderName = mat.shader != null ? mat.shader.name ?? string.Empty : string.Empty;
        int renderQueue = mat.renderQueue;
        string renderType = mat.GetTag("RenderType", false) ?? string.Empty;

        var texNames = new List<string>();
        try
        {
            var il2cppNames = new Il2CppSystem.Collections.Generic.List<string>();
            mat.GetTexturePropertyNames(il2cppNames);
            for (int i = 0; i < il2cppNames.Count; i++)
            {
                string name = il2cppNames[i];
                if (!string.IsNullOrEmpty(name) && mat.GetTexture(name) != null)
                {
                    texNames.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[TextureExtractor] GetTexturePropertyNames failed on '{matName}': {ex.Message}");
        }

        var floatNames = new List<string>();
        var floatValues = new List<double>();
        foreach (string prop in KnownFloatProps)
        {
            int propId = Shader.PropertyToID(prop);
            if (!mat.HasFloat(propId))
            {
                continue;
            }

            try
            {
                float val = mat.GetFloat(propId);
                if (float.IsFinite(val))
                {
                    floatNames.Add(prop);
                    floatValues.Add(Math.Round(val, 4));
                }
            }
            catch (Exception)
            {
                // Ignore shader property read failures
            }
        }

        bool isReticle = IsReticleShader(shaderName);
        bool isGlassOrOptic = !isReticle && IsGlassOrOpticLensShader(shaderName);
        bool isDepthZwrite = IsDepthZwriteShader(shaderName);
        bool isUnlit = !isGlassOrOptic && !isReticle && ExportSnapshotPipeline.IsUnlitShader(shaderName);

        Texture? specMapTex = GetTextureSafe(mat, "_SpecMap");
        bool isEftSMap = IsEftBumpedSpecularSMap(shaderName, specMapTex);
        bool isEftLegacySpec = !isEftSMap && !isGlassOrOptic && !isDepthZwrite && IsEftBumpedSpecularLegacy(shaderName);

        bool doubleSided = TryGetFloat(mat, "_Cull", out float cullVal) && cullVal < 0.5f;
        MaterialAlphaMode alphaMode = DetermineAlphaMode(shaderName, renderType, renderQueue, mat, isGlassOrOptic, isReticle, isDepthZwrite);
        float alphaCutoff = TryGetFloat(mat, "_Cutoff", out float cutoffVal) ? Math.Clamp(cutoffVal, 0f, 1f) : 0.5f;

        // Read base color factor (_Color / _BaseColor) in linear space.
        // Force W = 1 on Opaque materials and SMap cutouts (where _SpecMap.g, not _Color.a, drives alpha).
        bool forceOpaqueBaseColorAlpha = alphaMode == MaterialAlphaMode.Opaque || (alphaMode == MaterialAlphaMode.Mask && isEftSMap);
        SysVector4 baseColorFactor = SysVector4.One;
        if (TryGetLinearColor(mat, "_Color", out SysVector4 cLin))
        {
            baseColorFactor = new SysVector4(cLin.X, cLin.Y, cLin.Z, forceOpaqueBaseColorAlpha ? 1f : cLin.W);
        }
        else if (TryGetLinearColor(mat, "_BaseColor", out SysVector4 bcLin))
        {
            baseColorFactor = new SysVector4(bcLin.X, bcLin.Y, bcLin.Z, forceOpaqueBaseColorAlpha ? 1f : bcLin.W);
        }

        string? mainTexProp = null;
        Texture? mainTex = GetTextureSafe(mat, "_MainTex");
        if (mainTex != null)
        {
            mainTexProp = "_MainTex";
        }
        else
        {
            mainTex = GetTextureSafe(mat, "_BaseMap");
            if (mainTex != null)
            {
                mainTexProp = "_BaseMap";
            }
        }
        CapturedTextureRef? mainTexRef = mainTex != null ? ReadTextureRef(mainTex, mainTex.width, mainTex.height) : null;
        TextureUvTransform? textureTransform = TryReadTextureTransform(mat, mainTexProp);

        Texture? metalGlossTex = GetTextureSafe(mat, "_MetallicGlossMap");
        bool needsSpecMapForMr = !isGlassOrOptic && !isReticle && !isDepthZwrite && metalGlossTex == null && isEftSMap;
        bool needsSpecMapForAlpha = mainTexRef is not null
            && (alphaMode is MaterialAlphaMode.Mask or MaterialAlphaMode.Blend)
            && isEftSMap;

        CapturedTextureRef? specMapRef = null;
        CapturedTextureRef? alignedSpecAlphaRef = null;
        if (specMapTex != null && (needsSpecMapForMr || needsSpecMapForAlpha))
        {
            if (needsSpecMapForMr
                || (needsSpecMapForAlpha && specMapTex.width == mainTexRef!.Image.Width && specMapTex.height == mainTexRef.Image.Height))
            {
                specMapRef = ReadTextureRef(specMapTex, specMapTex.width, specMapTex.height);
            }

            if (needsSpecMapForAlpha)
            {
                alignedSpecAlphaRef = (specMapRef is not null
                    && specMapRef.Image.Width == mainTexRef!.Image.Width
                    && specMapRef.Image.Height == mainTexRef.Image.Height)
                    ? specMapRef
                    : ReadTextureRef(specMapTex, mainTexRef!.Image.Width, mainTexRef.Image.Height);
            }
        }

        bool hasTint = TryGetFloat(mat, "_HasTint", out float hasTintVal) && hasTintVal > 0.5f;
        Texture? tintMaskTex = hasTint ? GetTextureSafe(mat, "_TintMask") : null;
        SysVector3 baseTintLinear = SysVector3.One;
        bool applyBaseTint = false;
        if (hasTint && TryGetLinearColor(mat, "_BaseTintColor", out SysVector4 btLin))
        {
            baseTintLinear = new SysVector3(btLin.X, btLin.Y, btLin.Z);
            bool tintDiffersFromWhite = MathF.Abs(btLin.X - 1f) > 1e-3f
                || MathF.Abs(btLin.Y - 1f) > 1e-3f
                || MathF.Abs(btLin.Z - 1f) > 1e-3f;
            applyBaseTint = tintMaskTex != null || tintDiffersFromWhite;
        }

        CapturedTextureRef? tintMaskRef = applyBaseTint && mainTexRef is not null && tintMaskTex != null
            ? ReadTextureRef(tintMaskTex, mainTexRef.Image.Width, mainTexRef.Image.Height)
            : null;

        float opacityScale = isDepthZwrite && TryGetFloat(mat, "_OpacityScale", out float opVal)
            ? MathF.Max(opVal, 0f)
            : 1f;

        Texture? bumpTex = !isUnlit ? GetTextureSafe(mat, "_BumpMap") : null;
        CapturedTextureRef? bumpRef = bumpTex != null ? ReadTextureRef(bumpTex, bumpTex.width, bumpTex.height) : null;
        float normalScale = ResolveNormalScale(mat);

        SysVector3? specularColorFactor = TryGetLinearColor(mat, "_SpecColor", out SysVector4 scLin)
            ? new SysVector3(scLin.X, scLin.Y, scLin.Z)
            : null;
        SysVector3? reflectColorLinear = null;
        if ((isGlassOrOptic || isReticle)
            && specularColorFactor is SysVector3 sc
            && (sc.X + sc.Y + sc.Z) < 0.15f
            && TryGetLinearColor(mat, "_ReflectColor", out SysVector4 rcLin))
        {
            reflectColorLinear = new SysVector3(rcLin.X, rcLin.Y, rcLin.Z);
        }

        float glossness = TryGetFloat(mat, "_Glossness", out float gVal) ? gVal : 1f;
        float specPower = isDepthZwrite
            ? (TryGetFloat(mat, "_SpecPower", out float dzwSpVal) ? dzwSpVal : 0.5f)
            : (TryGetFloat(mat, "_SpecPower", out float spVal) ? spVal : 1f);
        float glossMapScale = TryGetFloat(mat, "_GlossMapScale", out float gsVal) ? gsVal : 1f;
        float specularness = TryGetFloat(mat, "_Specularness", out float sVal) ? sVal : 1f;
        float shininess = TryGetFloat(mat, "_Shininess", out float shVal) ? shVal : 0.07812f;
        float specValsX = TryGetVectorX(mat, "_SpecVals", out float svx) ? svx : 1.1f;

        float fallbackMetallic = TryGetFloat(mat, "_Metallic", out float mVal) ? Math.Clamp(mVal, 0f, 1f) : 0f;
        float fallbackRoughness;
        if (TryGetFloat(mat, "_Roughness", out float roughFallback))
        {
            fallbackRoughness = Math.Clamp(roughFallback, 0f, 1f);
        }
        else if (TryGetFloat(mat, "_Smoothness", out float smoothFallback))
        {
            fallbackRoughness = 1f - Math.Clamp(smoothFallback, 0f, 1f);
        }
        else if (TryGetFloat(mat, "_Glossiness", out float glFallback))
        {
            fallbackRoughness = 1f - Math.Clamp(glFallback, 0f, 1f);
        }
        else
        {
            fallbackRoughness = 0.65f;
        }

        CapturedTextureRef? depthZwriteSpecRef = null;
        CapturedTextureRef? metallicGlossRef = null;
        if (!isGlassOrOptic && !isReticle && !isUnlit)
        {
            if (isDepthZwrite)
            {
                Texture? specTex = GetTextureSafe(mat, "_SpecTex");
                if (specTex != null)
                {
                    depthZwriteSpecRef = ReadTextureRef(specTex, specTex.width, specTex.height);
                }
            }
            else if (metalGlossTex != null)
            {
                metallicGlossRef = ReadTextureRef(metalGlossTex, metalGlossTex.width, metalGlossTex.height);
            }
        }

        Texture? emissionMapTex = GetTextureSafe(mat, "_EmissionMap");
        Texture? reticleMarkTex = emissionMapTex == null && isReticle ? GetTextureSafe(mat, "_MarkTex") : null;
        Texture? emissiveTex = emissionMapTex != null ? emissionMapTex : reticleMarkTex;

        // Scope _EMISSION keyword gate strictly to Unity Standard / URP shaders so EFT custom emissives are unaffected.
        bool isUnityStandardOrUrp = shaderName.StartsWith("Standard", StringComparison.OrdinalIgnoreCase)
            || shaderName.StartsWith("Universal Render Pipeline/", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("URP", StringComparison.OrdinalIgnoreCase);
        bool emissionAllowedByKeyword = !isUnityStandardOrUrp || mat.IsKeywordEnabled("_EMISSION");

        SysVector3? emissiveFactor = null;
        float emissiveStrength = 1f;
        if (!emissionAllowedByKeyword)
        {
            emissiveFactor = SysVector3.Zero;
        }
        else if (mat.HasProperty("_EmissionColor"))
        {
            if (TryGetUnclampedLinearColor(mat, "_EmissionColor", out SysVector4 rawEcLin))
            {
                float r = MathF.Max(rawEcLin.X, 0f);
                float g = MathF.Max(rawEcLin.Y, 0f);
                float b = MathF.Max(rawEcLin.Z, 0f);
                float peak = MathF.Max(r, MathF.Max(g, b));
                if (peak > 1f)
                {
                    emissiveFactor = new SysVector3(r / peak, g / peak, b / peak);
                    emissiveStrength = peak;
                }
                else if (peak > 1e-4f)
                {
                    emissiveFactor = new SysVector3(r, g, b);
                }
                else
                {
                    emissiveFactor = SysVector3.Zero;
                }
            }
            else
            {
                emissiveFactor = SysVector3.Zero;
            }
        }

        bool hasReticleMark = reticleMarkTex != null;
        bool mayEmit = hasReticleMark || (emissiveFactor is SysVector3 ef ? ef != SysVector3.Zero : emissiveTex != null);
        CapturedTextureRef? emissiveRef = !isUnlit && mayEmit && emissiveTex != null
            ? ReadTextureRef(emissiveTex, emissiveTex.width, emissiveTex.height)
            : null;

        var extras = new InspectExportMaterialExtras(shaderName, renderQueue, texNames, floatNames, floatValues);
        return new CapturedMaterialSnapshot(
            Name: matName,
            AlphaMode: alphaMode,
            AlphaCutoff: alphaCutoff,
            DoubleSided: doubleSided,
            BaseColorFactor: baseColorFactor,
            IsGlassOrOptic: isGlassOrOptic,
            IsReticle: isReticle,
            IsDepthZwrite: isDepthZwrite,
            IsEftSMap: isEftSMap,
            IsEftLegacySpec: isEftLegacySpec,
            ApplyBaseTint: applyBaseTint,
            BaseTintLinear: baseTintLinear,
            OpacityScale: opacityScale,
            NormalScale: normalScale,
            Specularness: specularness,
            Glossness: glossness,
            GlossMapScale: glossMapScale,
            SpecPower: specPower,
            Shininess: shininess,
            SpecValsX: specValsX,
            FallbackMetallic: fallbackMetallic,
            FallbackRoughness: fallbackRoughness,
            SpecularColorFactor: specularColorFactor,
            ReflectColorLinear: reflectColorLinear,
            EmissiveFactor: emissiveFactor,
            HasReticleMarkTexture: hasReticleMark,
            Extras: extras,
            MainTexture: mainTexRef,
            SpecMapTexture: specMapRef,
            AlignedSpecAlphaTexture: alignedSpecAlphaRef,
            TintMaskTexture: tintMaskRef,
            BumpTexture: bumpRef,
            DepthZwriteSpecTexture: depthZwriteSpecRef,
            MetallicGlossTexture: metallicGlossRef,
            EmissiveTexture: emissiveRef,
            EmissiveStrength: emissiveStrength,
            IsUnlit: isUnlit,
            TextureTransform: textureTransform);
    }

    private CapturedTextureRef? ReadTextureRef(Texture tex, int targetWidth, int targetHeight)
    {
        RgbaImage? img = ReadTexture(tex, targetWidth, targetHeight);
        return img is not null ? new CapturedTextureRef(tex.Pointer.ToInt64(), img) : null;
    }

    private RgbaImage? ReadTexture(Texture tex, int targetWidth, int targetHeight)
    {
        if (targetWidth <= 0 || targetHeight <= 0)
        {
            return null;
        }

        var cacheKey = (tex.Pointer, targetWidth, targetHeight);
        if (_blitCache.TryGetValue(cacheKey, out RgbaImage? cached))
        {
            return cached;
        }

        RenderTexture? rt = null;
        RenderTexture? prevActive = RenderTexture.active;
        try
        {
            bool isSrgb = GraphicsFormatUtility.IsSRGBFormat(tex.graphicsFormat);
            RenderTextureReadWrite rw = isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;

            rt = RenderTexture.GetTemporary(targetWidth, targetHeight, 0, RenderTextureFormat.ARGB32, rw);
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;

            Texture2D readTex = GetOrCreateScratchTexture(targetWidth, targetHeight, isSrgb);
            readTex.ReadPixels(new Rect(0, 0, targetWidth, targetHeight), 0, 0);

            byte[] bytes = readTex.GetRawTextureData();
            if (bytes.Length != targetWidth * targetHeight * 4)
            {
                var pixels32 = readTex.GetPixels32();
                bytes = new byte[targetWidth * targetHeight * 4];
                for (int i = 0; i < pixels32.Length; i++)
                {
                    Color32 c = pixels32[i];
                    int o = i * 4;
                    bytes[o + 0] = c.r;
                    bytes[o + 1] = c.g;
                    bytes[o + 2] = c.b;
                    bytes[o + 3] = c.a;
                }
            }

            var img = new RgbaImage(targetWidth, targetHeight, bytes);
            _blitCache[cacheKey] = img;
            BlitCount++;
            return img;
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"[TextureExtractor] Blit failed for '{tex.name}': {ex.GetType().Name}: {ex.Message}");
            _blitCache[cacheKey] = null;
            FailedTextureCount++;
            return null;
        }
        finally
        {
            RenderTexture.active = prevActive;
            if (rt != null)
            {
                RenderTexture.ReleaseTemporary(rt);
            }
        }
    }

    private Texture2D GetOrCreateScratchTexture(int width, int height, bool isSrgb)
    {
        var key = (width, height, isSrgb);
        if (_scratchTextures.TryGetValue(key, out Texture2D? existing) && existing != null)
        {
            return existing;
        }

        var created = new Texture2D(width, height, TextureFormat.RGBA32, false, !isSrgb);
        _scratchTextures[key] = created;
        return created;
    }

    private static Texture? GetTextureSafe(Material mat, string propName)
    {
        int propId = Shader.PropertyToID(propName);
        if (!mat.HasTexture(propId))
        {
            return null;
        }

        try
        {
            Texture? tex = mat.GetTexture(propId);
            return tex != null ? tex : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool TryGetFloat(Material mat, string propName, out float value)
    {
        int propId = Shader.PropertyToID(propName);
        if (mat.HasFloat(propId))
        {
            float v = mat.GetFloat(propId);
            if (float.IsFinite(v))
            {
                value = v;
                return true;
            }
        }

        value = 0f;
        return false;
    }

    private static bool TryGetLinearColor(Material mat, string propName, out SysVector4 linearColor)
    {
        if (mat.HasProperty(propName))
        {
            try
            {
                Color c = mat.GetColor(propName).linear;
                if (float.IsFinite(c.r) && float.IsFinite(c.g) && float.IsFinite(c.b) && float.IsFinite(c.a))
                {
                    linearColor = new SysVector4(
                        Math.Clamp(c.r, 0f, 1f),
                        Math.Clamp(c.g, 0f, 1f),
                        Math.Clamp(c.b, 0f, 1f),
                        Math.Clamp(c.a, 0f, 1f));
                    return true;
                }
            }
            catch (Exception)
            {
                // Ignore non-color property mismatch
            }
        }

        linearColor = SysVector4.One;
        return false;
    }

    private static bool TryGetVectorX(Material mat, string propName, out float x)
    {
        if (mat.HasProperty(propName))
        {
            try
            {
                Vector4 v = mat.GetVector(propName);
                if (float.IsFinite(v.x) && v.x > 0f)
                {
                    x = v.x;
                    return true;
                }
            }
            catch (Exception)
            {
                // Ignore if property is float-typed on a shader variant
            }
        }

        x = 0f;
        return false;
    }

    private static bool TryGetUnclampedLinearColor(Material mat, string propName, out SysVector4 linearColor)
    {
        if (mat.HasProperty(propName))
        {
            try
            {
                Color c = mat.GetColor(propName).linear;
                if (float.IsFinite(c.r) && float.IsFinite(c.g) && float.IsFinite(c.b) && float.IsFinite(c.a))
                {
                    linearColor = new SysVector4(c.r, c.g, c.b, c.a);
                    return true;
                }
            }
            catch (Exception)
            {
                // Ignore non-color property mismatch
            }
        }

        linearColor = SysVector4.One;
        return false;
    }

    private static TextureUvTransform? TryReadTextureTransform(Material mat, string? propName)
    {
        string targetProp = !string.IsNullOrEmpty(propName)
            ? propName
            : (mat.HasProperty("_MainTex") ? "_MainTex" : (mat.HasProperty("_BaseMap") ? "_BaseMap" : string.Empty));
        if (string.IsNullOrEmpty(targetProp))
        {
            return null;
        }

        try
        {
            Vector2 scale = mat.GetTextureScale(targetProp);
            Vector2 offset = mat.GetTextureOffset(targetProp);
            if (!float.IsFinite(scale.x) || !float.IsFinite(scale.y) || !float.IsFinite(offset.x) || !float.IsFinite(offset.y))
            {
                return null;
            }

            var tf = new TextureUvTransform(offset.x, offset.y, scale.x, scale.y);
            return tf.IsIdentity ? null : tf;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static float ResolveNormalScale(Material mat)
    {
        if (TryGetFloat(mat, "_NormalIntensity", out float ni) && ni >= 0f)
        {
            return ni;
        }
        if (TryGetFloat(mat, "_BumpScale", out float bs) && bs >= 0f)
        {
            return bs;
        }
        return 1f;
    }

    private static bool IsGlassOrOpticLensShader(string shaderName)
        => ExportSnapshotPipeline.IsGlassOrOpticLensShader(shaderName);

    private static bool IsReticleShader(string shaderName)
        => shaderName.Contains("OpticSight", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Collimator", StringComparison.OrdinalIgnoreCase);

    private static bool IsDepthZwriteShader(string shaderName)
        => shaderName.Contains("DepthZwrite", StringComparison.OrdinalIgnoreCase);

    private static bool IsEftBumpedSpecularSMap(string shaderName, Texture? specMapTex)
        => shaderName.Contains("Bumped Specular SMap", StringComparison.OrdinalIgnoreCase)
            || (shaderName.Contains("Bumped Specular", StringComparison.OrdinalIgnoreCase) && specMapTex != null);

    private static bool IsEftBumpedSpecularLegacy(string shaderName)
        => shaderName.Contains("Bumped Specular", StringComparison.OrdinalIgnoreCase);

    private static MaterialAlphaMode DetermineAlphaMode(
        string shaderName,
        string renderType,
        int renderQueue,
        Material mat,
        bool isGlassOrOptic,
        bool isReticle,
        bool isDepthZwrite)
    {
        // Physical glass lenses use Opaque + KHR_materials_transmission (paired with Blender EEVEE raytraced transmission)
        // so Fresnel reflections stay crisp and BLEND sorting artifacts are avoided.
        if (isGlassOrOptic)
        {
            return MaterialAlphaMode.Opaque;
        }

        if (isReticle || isDepthZwrite)
        {
            return MaterialAlphaMode.Blend;
        }

        if ((TryGetFloat(mat, "_UseCutoff", out float useCut) && useCut > 0.5f)
            || renderType.Equals("TransparentCutout", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Cutoff", StringComparison.OrdinalIgnoreCase))
        {
            return MaterialAlphaMode.Mask;
        }

        if (renderType.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
            || renderQueue >= 2900
            || shaderName.Contains("Transparent", StringComparison.OrdinalIgnoreCase))
        {
            return MaterialAlphaMode.Blend;
        }

        // Standard shader _Mode: 1 = Cutout, 2 = Fade, 3 = Transparent
        if (shaderName.StartsWith("Standard", StringComparison.OrdinalIgnoreCase) && TryGetFloat(mat, "_Mode", out float modeVal))
        {
            int mode = Mathf.RoundToInt(modeVal);
            if (mode == 1) return MaterialAlphaMode.Mask;
            if (mode is 2 or 3) return MaterialAlphaMode.Blend;
        }

        return MaterialAlphaMode.Opaque;
    }
}
