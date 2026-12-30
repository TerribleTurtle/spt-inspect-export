using BepInEx.Logging;
using InspectExport.Core;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using SysVector3 = System.Numerics.Vector3;
using SysVector4 = System.Numerics.Vector4;

namespace InspectExport.Plugin.Extraction;

/// <summary>
/// Extracts EFT/Unity materials and non-readable GPU textures via format-aware RenderTexture blits,
/// applying exact compiled EFT shader math (Blinn-Phong-to-GGX roughness, KHR_materials_specular,
/// _BaseTintColor/_TintMask, glass/optic transmission, Unity UnpackNormalmapRGorAG normals)
/// and lossless RGB24 / adaptive-filtered PNG compression with caching.
/// </summary>
internal sealed class TextureExtractor(ManualLogSource logger)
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
    private readonly Dictionary<string, byte[]> _pngCache = [];
    private readonly Dictionary<IntPtr, int> _materialIndexByPtr = [];
    private readonly List<ExportMaterialDescriptor> _materials = [];

    public IReadOnlyList<ExportMaterialDescriptor> Materials => _materials;
    public int BlitCount { get; private set; }
    public int FailedTextureCount { get; private set; }
    public int PngCacheHits { get; private set; }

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

        int index = _materials.Count;
        _materialIndexByPtr[material.Pointer] = index;
        _materials.Add(ExtractMaterial(material));
        return index;
    }

    private ExportMaterialDescriptor ExtractMaterial(Material mat)
    {
        string matName = string.IsNullOrWhiteSpace(mat.name) ? $"material_{_materials.Count}" : mat.name;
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

        bool isGlassOrOptic = IsGlassOrOpticLensShader(shaderName);
        bool isReticle = !isGlassOrOptic && IsReticleShader(shaderName);
        bool isDepthZwrite = IsDepthZwriteShader(shaderName);

        Texture? specMapTex = GetTextureSafe(mat, "_SpecMap");
        bool isEftSMap = IsEftBumpedSpecularSMap(shaderName, specMapTex);
        bool isEftLegacySpec = !isEftSMap && !isGlassOrOptic && !isDepthZwrite && IsEftBumpedSpecularLegacy(shaderName);

        bool doubleSided = TryGetFloat(mat, "_Cull", out float cullVal) && cullVal < 0.5f;
        MaterialAlphaMode alphaMode = DetermineAlphaMode(shaderName, renderType, renderQueue, mat, isGlassOrOptic, isReticle, isDepthZwrite);
        float alphaCutoff = TryGetFloat(mat, "_Cutoff", out float cutoffVal) ? Math.Clamp(cutoffVal, 0f, 1f) : 0.5f;

        // Read base color factor (_Color / _BaseColor) in linear space
        SysVector4 baseColorFactor = SysVector4.One;
        if (TryGetLinearColor(mat, "_Color", out SysVector4 cLin))
        {
            baseColorFactor = new SysVector4(cLin.X, cLin.Y, cLin.Z, alphaMode == MaterialAlphaMode.Opaque ? 1f : cLin.W);
        }
        else if (TryGetLinearColor(mat, "_BaseColor", out SysVector4 bcLin))
        {
            baseColorFactor = new SysVector4(bcLin.X, bcLin.Y, bcLin.Z, alphaMode == MaterialAlphaMode.Opaque ? 1f : bcLin.W);
        }

        // Base color texture (+ optional _BaseTintColor/_TintMask, _SpecMap.g alpha cutoff, or _OpacityScale)
        Texture? mainTex = GetTextureSafe(mat, "_MainTex") ?? GetTextureSafe(mat, "_BaseMap");
        RgbaImage? mainImg = mainTex != null ? ReadTexture(mainTex, mainTex.width, mainTex.height) : null;
        RgbaImage? specMapImg = specMapTex != null ? ReadTexture(specMapTex, specMapTex.width, specMapTex.height) : null;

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

        byte[]? baseColorPng = null;
        if (mainImg is not null)
        {
            RgbaImage? alignedSpecAlpha = null;
            if ((alphaMode == MaterialAlphaMode.Mask || alphaMode == MaterialAlphaMode.Blend) && isEftSMap && specMapImg is not null)
            {
                alignedSpecAlpha = (specMapImg.Width == mainImg.Width && specMapImg.Height == mainImg.Height)
                    ? specMapImg
                    : ReadTexture(specMapTex!, mainImg.Width, mainImg.Height);
            }

            float opacityScale = isDepthZwrite && TryGetFloat(mat, "_OpacityScale", out float opVal)
                ? MathF.Max(opVal, 0f)
                : 1f;

            RgbaImage? tintMaskImg = applyBaseTint && tintMaskTex != null
                ? ReadTexture(tintMaskTex, mainImg.Width, mainImg.Height)
                : null;
            var colorVec3 = new SysVector3(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z);

            string alphaTag = alphaMode == MaterialAlphaMode.Opaque
                ? "rgb24"
                : alignedSpecAlpha is not null
                    ? $"smapA:{specMapTex!.Pointer}"
                    : isDepthZwrite
                        ? FormattableString.Invariant($"dzw:{opacityScale:F4}")
                        : "rgba";
            string tintTag = applyBaseTint
                ? FormattableString.Invariant($":tint:{(tintMaskTex != null ? tintMaskTex.Pointer : IntPtr.Zero)}:{FormatVec3(colorVec3)}:{FormatVec3(baseTintLinear)}")
                : string.Empty;
            string key = $"bc:{mainTex!.Pointer}:{alphaTag}{tintTag}";

            baseColorPng = GetOrEncodePng(key, () =>
            {
                RgbaImage rgbStage = mainImg;
                if (applyBaseTint)
                {
                    byte[] tinted = TextureChannelPacker.ApplyBaseTint(
                        mainImg,
                        tintMaskImg,
                        colorVec3,
                        baseTintLinear,
                        stripAlpha: false,
                        flipVertical: false);
                    rgbStage = new RgbaImage(mainImg.Width, mainImg.Height, tinted);
                }

                if (alphaMode == MaterialAlphaMode.Opaque)
                {
                    byte[] flipped = TextureChannelPacker.FlipRowsVertical(rgbStage.Pixels, rgbStage.Width, rgbStage.Height);
                    return TextureChannelPacker.EncodePngRgb24FromRgba(flipped, rgbStage.Width, rgbStage.Height);
                }

                if (alignedSpecAlpha is not null)
                {
                    byte[] withAlpha = TextureChannelPacker.ReplaceAlphaFromChannel(
                        rgbStage, alignedSpecAlpha, sourceChannel: 1, alphaScale: 1f, flipVertical: true);
                    return TextureChannelPacker.EncodePngRgba8Optimized(withAlpha, rgbStage.Width, rgbStage.Height);
                }

                if (isDepthZwrite)
                {
                    byte[] scaled = TextureChannelPacker.ScaleAlpha(rgbStage, opacityScale, flipVertical: true);
                    return TextureChannelPacker.EncodePngRgba8Optimized(scaled, rgbStage.Width, rgbStage.Height);
                }

                byte[] rgbaFlipped = TextureChannelPacker.FlipRowsVertical(rgbStage.Pixels, rgbStage.Width, rgbStage.Height);
                return TextureChannelPacker.EncodePngRgba8Optimized(rgbaFlipped, rgbStage.Width, rgbStage.Height);
            });

            if (applyBaseTint)
            {
                // Color & tint are now baked into the texture; keep factor neutral on RGB
                baseColorFactor = new SysVector4(1f, 1f, 1f, baseColorFactor.W);
            }
        }
        else if (applyBaseTint)
        {
            baseColorFactor = new SysVector4(
                Math.Clamp(baseColorFactor.X * baseTintLinear.X, 0f, 1f),
                Math.Clamp(baseColorFactor.Y * baseTintLinear.Y, 0f, 1f),
                Math.Clamp(baseColorFactor.Z * baseTintLinear.Z, 0f, 1f),
                baseColorFactor.W);
        }

        // Normal map: Unity compiled UnpackNormalmapRGorAG handles DXT5nm, BC7-swizzled DXT5nm, BC5, and RGB uniformly
        Texture? bumpTex = GetTextureSafe(mat, "_BumpMap");
        byte[]? normalPng = null;
        float normalScale = ResolveNormalScale(mat);
        if (bumpTex != null)
        {
            RgbaImage? bumpImg = ReadTexture(bumpTex, bumpTex.width, bumpTex.height);
            if (bumpImg is not null)
            {
                string key = $"norm_rgb24:{bumpTex.Pointer}";
                normalPng = GetOrEncodePng(key, () =>
                {
                    byte[] unpacked = TextureChannelPacker.UnpackNormalMap(bumpImg, NormalMapEncoding.UnityAgOrRg, flipVertical: true);
                    return TextureChannelPacker.EncodePngRgb24FromRgba(unpacked, bumpImg.Width, bumpImg.Height);
                });
            }
        }

        // Metallic / Roughness + KHR_materials_specular + KHR_materials_transmission + KHR_materials_ior
        byte[]? metallicRoughnessPng = null;
        float metallicFactor = 0f;
        float roughnessFactor = 0.65f;
        float? specularFactor = null;
        SysVector3? specularColorFactor = TryGetLinearColor(mat, "_SpecColor", out SysVector4 scLin)
            ? new SysVector3(scLin.X, scLin.Y, scLin.Z)
            : null;
        float? transmissionFactor = null;
        float? indexOfRefraction = null;

        Texture? metalGlossTex = GetTextureSafe(mat, "_MetallicGlossMap");
        if (isGlassOrOptic || isReticle)
        {
            // Clean optical glass / collimator lens / reticle plane in Blender Principled BSDF
            metallicFactor = 0f;
            roughnessFactor = 0.05f;
            transmissionFactor = isReticle ? 0.95f : 0.92f;
            indexOfRefraction = 1.52f;
            specularFactor = 0.85f;

            if (specularColorFactor is SysVector3 sc && (sc.X + sc.Y + sc.Z) < 0.15f)
            {
                specularColorFactor = TryGetLinearColor(mat, "_ReflectColor", out SysVector4 rcLin)
                    ? new SysVector3(rcLin.X, rcLin.Y, rcLin.Z)
                    : SysVector3.One;
            }

            if (mainImg is null)
            {
                float targetAlpha = isReticle ? 0.05f : (baseColorFactor.W > 0.9f ? 0.15f : baseColorFactor.W);
                baseColorFactor = new SysVector4(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z, targetAlpha);
            }
        }
        else if (isDepthZwrite)
        {
            // Transparent/DepthZwriteDithered (windowed mags, clear plastic, glass containers):
            // DXBC verified: perceptualRoughness = clamp(1 - _SpecTex.a * _Glossness, 0.05, 1)
            metallicFactor = 0f;
            transmissionFactor = 0.85f;
            indexOfRefraction = 1.5f;

            float glossness = TryGetFloat(mat, "_Glossness", out float gVal) ? gVal : 1f;
            Texture? specTex = GetTextureSafe(mat, "_SpecTex");
            if (specTex != null)
            {
                RgbaImage? specTexImg = ReadTexture(specTex, specTex.width, specTex.height);
                if (specTexImg is not null)
                {
                    string key = FormattableString.Invariant($"mr_dzw:{specTex.Pointer}:{glossness:F4}");
                    metallicRoughnessPng = GetOrEncodePng(key, () =>
                    {
                        byte[] packed = TextureChannelPacker.PackFromEftDepthZwrite(specTexImg, glossness, minRoughness: 0.05f, flipVertical: true);
                        return TextureChannelPacker.EncodePngRgb24FromRgba(packed, specTexImg.Width, specTexImg.Height);
                    });
                    metallicFactor = 1f;
                    roughnessFactor = 1f;
                }
            }
            else
            {
                roughnessFactor = 0.08f;
            }

            float specPower = TryGetFloat(mat, "_SpecPower", out float spVal) ? spVal : 0.5f;
            specularFactor = Math.Clamp(specPower, 0.15f, 1f);
        }
        else if (metalGlossTex != null)
        {
            RgbaImage? mgImg = ReadTexture(metalGlossTex, metalGlossTex.width, metalGlossTex.height);
            if (mgImg is not null)
            {
                float glossScale = TryGetFloat(mat, "_GlossMapScale", out float gsVal) ? gsVal : 1f;
                string key = FormattableString.Invariant($"mr_mg:{metalGlossTex.Pointer}:{glossScale:F4}");
                metallicRoughnessPng = GetOrEncodePng(key, () =>
                {
                    byte[] packed = TextureChannelPacker.PackFromMetallicGlossMap(mgImg, glossScale, flipVertical: true);
                    return TextureChannelPacker.EncodePngRgb24FromRgba(packed, mgImg.Width, mgImg.Height);
                });
                metallicFactor = 1f;
                roughnessFactor = 1f;
            }
        }
        else if (isEftSMap)
        {
            // p0/Reflective/Bumped Specular SMap (DXBC verified):
            //   exponent n = _SpecMap.r * _Specularness * 128  ->  GGX roughness r = (2 / (n + 2))^(1/4)
            //   specular intensity = 0.5 * _SpecVals.x * _MainTex.a * _Glossness
            float specularness = TryGetFloat(mat, "_Specularness", out float sVal) ? sVal : 1f;
            if (specMapImg is not null)
            {
                string key = FormattableString.Invariant($"mr_smap:{specMapTex!.Pointer}:{specularness:F4}");
                metallicRoughnessPng = GetOrEncodePng(key, () =>
                {
                    byte[] packed = TextureChannelPacker.PackFromEftSMap(specMapImg, specularness, flipVertical: true);
                    return TextureChannelPacker.EncodePngRgb24FromRgba(packed, specMapImg.Width, specMapImg.Height);
                });
                metallicFactor = 1f;
                roughnessFactor = 1f;
            }
            else
            {
                metallicFactor = 0f;
                roughnessFactor = TextureChannelPacker.BlinnPhongToGgxRoughness(specularness * 128f);
            }

            float glossness = TryGetFloat(mat, "_Glossness", out float glVal) ? glVal : 1f;
            float specValsX = TryGetVectorX(mat, "_SpecVals", out float svx) ? svx : 1.1f;
            float meanSpecMask = mainImg is not null ? TextureChannelPacker.ComputeMeanAlpha(mainImg) : 1f;
            specularFactor = TextureChannelPacker.ComputeEftSpecularFactor(meanSpecMask, glossness, specValsX);
        }
        else if (isEftLegacySpec)
        {
            // p0/Reflective/Bumped Specular (DXBC verified):
            //   exponent n = _Shininess * _SpecPower * 128  ->  GGX roughness r = (2 / (n + 2))^(1/4)
            //   specular intensity = 0.5 * _SpecVals.x * _MainTex.a * _SpecPower
            float shininess = TryGetFloat(mat, "_Shininess", out float shVal) ? shVal : 0.07812f;
            float specPower = TryGetFloat(mat, "_SpecPower", out float spVal) ? spVal : 1f;
            metallicFactor = 0f;
            roughnessFactor = TextureChannelPacker.BlinnPhongToGgxRoughness(shininess * specPower * 128f);

            float specValsX = TryGetVectorX(mat, "_SpecVals", out float svx) ? svx : 1.1f;
            float meanSpecMask = mainImg is not null ? TextureChannelPacker.ComputeMeanAlpha(mainImg) : 1f;
            specularFactor = TextureChannelPacker.ComputeEftSpecularFactor(meanSpecMask, specPower, specValsX);
        }
        else
        {
            // Generic Unity Standard / custom fallback
            metallicFactor = TryGetFloat(mat, "_Metallic", out float mVal) ? Math.Clamp(mVal, 0f, 1f) : 0f;
            float smoothness = TryGetFloat(mat, "_Glossiness", out float gVal) ? Math.Clamp(gVal, 0f, 1f) : 0.35f;
            roughnessFactor = 1f - smoothness;
        }

        // Emissive (including reticle _MarkTex for optic/collimator sights)
        Texture? emissionMapTex = GetTextureSafe(mat, "_EmissionMap");
        Texture? reticleMarkTex = emissionMapTex == null && isReticle ? GetTextureSafe(mat, "_MarkTex") : null;
        Texture? emissiveTex = emissionMapTex != null ? emissionMapTex : reticleMarkTex;
        SysVector3? emissiveFactor = null;
        bool hasEmissionColor = mat.HasProperty("_EmissionColor");
        if (hasEmissionColor)
        {
            emissiveFactor = TryGetLinearColor(mat, "_EmissionColor", out SysVector4 ecLin)
                && (ecLin.X > 1e-4f || ecLin.Y > 1e-4f || ecLin.Z > 1e-4f)
                ? new SysVector3(ecLin.X, ecLin.Y, ecLin.Z)
                : SysVector3.Zero;
        }

        // Reticle _MarkTex shaders may omit _EmissionColor or leave it black while tinting via baseColorFactor.
        bool usedReticleColorFallback = false;
        if (reticleMarkTex != null && (emissiveFactor is null || emissiveFactor == SysVector3.Zero))
        {
            emissiveFactor = new SysVector3(baseColorFactor.X, baseColorFactor.Y, baseColorFactor.Z);
            usedReticleColorFallback = true;
        }

        byte[]? emissivePng = null;
        bool emissionActive = emissiveFactor is SysVector3 ef ? ef != SysVector3.Zero : emissiveTex != null;
        if (emissionActive && emissiveTex != null)
        {
            RgbaImage? emImg = ReadTexture(emissiveTex, emissiveTex.width, emissiveTex.height);
            if (emImg is not null)
            {
                string key = $"em_rgb24:{emissiveTex.Pointer}";
                emissivePng = GetOrEncodePng(key, () =>
                {
                    byte[] flipped = TextureChannelPacker.FlipRowsVertical(emImg.Pixels, emImg.Width, emImg.Height);
                    return TextureChannelPacker.EncodePngRgb24FromRgba(flipped, emImg.Width, emImg.Height);
                });
            }
        }

        if (usedReticleColorFallback && emissivePng is null)
        {
            emissiveFactor = null;
        }

        var extras = new InspectExportMaterialExtras(shaderName, renderQueue, texNames, floatNames, floatValues);
        return new ExportMaterialDescriptor(
            Name: matName,
            AlphaMode: alphaMode,
            AlphaCutoff: alphaCutoff,
            DoubleSided: doubleSided,
            BaseColorFactor: baseColorFactor,
            MetallicFactor: metallicFactor,
            RoughnessFactor: roughnessFactor,
            BaseColorPng: baseColorPng,
            MetallicRoughnessPng: metallicRoughnessPng,
            NormalPng: normalPng,
            NormalScale: float.IsFinite(normalScale) && normalScale > 0f ? normalScale : 1f,
            EmissivePng: emissivePng,
            EmissiveFactor: emissiveFactor,
            Extras: extras,
            SpecularFactor: specularFactor,
            SpecularColorFactor: specularColorFactor,
            TransmissionFactor: transmissionFactor,
            IndexOfRefraction: indexOfRefraction);
    }

    private byte[] GetOrEncodePng(string cacheKey, Func<byte[]> encodeFactory)
    {
        if (_pngCache.TryGetValue(cacheKey, out byte[]? cached))
        {
            PngCacheHits++;
            return cached;
        }

        byte[] encoded = encodeFactory();
        _pngCache[cacheKey] = encoded;
        return encoded;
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
        Texture2D? readTex = null;
        RenderTexture? prevActive = RenderTexture.active;
        try
        {
            bool isSrgb = GraphicsFormatUtility.IsSRGBFormat(tex.graphicsFormat);
            RenderTextureReadWrite rw = isSrgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear;

            rt = RenderTexture.GetTemporary(targetWidth, targetHeight, 0, RenderTextureFormat.ARGB32, rw);
            Graphics.Blit(tex, rt);
            RenderTexture.active = rt;

            readTex = new Texture2D(targetWidth, targetHeight, TextureFormat.RGBA32, false, !isSrgb);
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
            if (readTex != null)
            {
                UnityEngine.Object.Destroy(readTex);
            }
        }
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

    private static float ResolveNormalScale(Material mat)
    {
        if (TryGetFloat(mat, "_NormalIntensity", out float ni) && ni > 0f)
        {
            return ni;
        }
        if (TryGetFloat(mat, "_BumpScale", out float bs) && bs > 0f)
        {
            return bs;
        }
        return 1f;
    }

    private static bool IsGlassOrOpticLensShader(string shaderName)
        => shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase);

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
        if (isGlassOrOptic || isReticle || isDepthZwrite)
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

    private static string FormatVec3(SysVector3 v)
        => FormattableString.Invariant($"{v.X:F3},{v.Y:F3},{v.Z:F3}");
}
