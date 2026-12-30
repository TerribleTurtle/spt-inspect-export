using BepInEx.Logging;
using InspectExport.Core;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using SysVector3 = System.Numerics.Vector3;
using SysVector4 = System.Numerics.Vector4;

namespace InspectExport.Plugin.Extraction;

/// <summary>
/// Extracts EFT/Unity materials and non-readable GPU textures via format-aware RenderTexture blits,
/// packing DXT5nm/BC5 normals and EFT specular/gloss channels into Blender Principled BSDF PNGs.
/// </summary>
internal sealed class TextureExtractor(ManualLogSource logger)
{
    private static readonly string[] KnownFloatProps =
    [
        "_Glossiness", "_GlossMapScale", "_Smoothness", "_Metallic", "_BumpScale",
        "_Specularness", "_SpecPower", "_Shininess", "_Cutoff", "_Mode",
        "_SrcBlend", "_DstBlend", "_ZWrite", "_Surface", "_Temperature",
        "_SpecIntensity", "_GlossScale", "_Roughness",
    ];

    private readonly ManualLogSource _logger = logger;
    private readonly Dictionary<(IntPtr Ptr, int Width, int Height), RgbaImage?> _blitCache = [];
    private readonly Dictionary<IntPtr, int> _materialIndexByPtr = [];
    private readonly List<ExportMaterialDescriptor> _materials = [];

    public IReadOnlyList<ExportMaterialDescriptor> Materials => _materials;
    public int BlitCount { get; private set; }
    public int FailedTextureCount { get; private set; }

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

        MaterialAlphaMode alphaMode = DetermineAlphaMode(shaderName, renderType, renderQueue, mat);
        float alphaCutoff = TryGetFloat(mat, "_Cutoff", out float cutoffVal) ? Math.Clamp(cutoffVal, 0f, 1f) : 0.5f;

        SysVector4 baseColorFactor = SysVector4.One;
        if (mat.HasProperty("_Color"))
        {
            Color c = mat.GetColor("_Color").linear;
            baseColorFactor = new SysVector4(
                Math.Clamp(c.r, 0f, 1f),
                Math.Clamp(c.g, 0f, 1f),
                Math.Clamp(c.b, 0f, 1f),
                alphaMode == MaterialAlphaMode.Opaque ? 1f : Math.Clamp(c.a, 0f, 1f));
        }
        else if (mat.HasProperty("_BaseColor"))
        {
            Color c = mat.GetColor("_BaseColor").linear;
            baseColorFactor = new SysVector4(
                Math.Clamp(c.r, 0f, 1f),
                Math.Clamp(c.g, 0f, 1f),
                Math.Clamp(c.b, 0f, 1f),
                alphaMode == MaterialAlphaMode.Opaque ? 1f : Math.Clamp(c.a, 0f, 1f));
        }

        // Base color texture
        Texture? mainTex = GetTextureSafe(mat, "_MainTex") ?? GetTextureSafe(mat, "_BaseMap");
        RgbaImage? mainImg = mainTex != null ? ReadTexture(mainTex, mainTex.width, mainTex.height) : null;
        byte[]? baseColorPng = null;
        if (mainImg is not null)
        {
            byte[] rgba = alphaMode == MaterialAlphaMode.Opaque
                ? TextureChannelPacker.StripAlphaToOpaque(mainImg, flipVertical: true)
                : TextureChannelPacker.FlipRowsVertical(mainImg.Pixels, mainImg.Width, mainImg.Height);
            baseColorPng = TextureChannelPacker.EncodePngRgba8(rgba, mainImg.Width, mainImg.Height);
        }

        // Normal map
        Texture? bumpTex = GetTextureSafe(mat, "_BumpMap");
        byte[]? normalPng = null;
        float normalScale = TryGetFloat(mat, "_BumpScale", out float bumpScaleVal) ? bumpScaleVal : 1f;
        if (bumpTex != null)
        {
            NormalMapEncoding encoding = DetectNormalEncoding(bumpTex);
            RgbaImage? bumpImg = ReadTexture(bumpTex, bumpTex.width, bumpTex.height);
            if (bumpImg is not null)
            {
                byte[] unpacked = TextureChannelPacker.UnpackNormalMap(bumpImg, encoding, flipVertical: true);
                normalPng = TextureChannelPacker.EncodePngRgba8(unpacked, bumpImg.Width, bumpImg.Height);
            }
        }

        // Metallic / Roughness
        byte[]? metallicRoughnessPng = null;
        float metallicFactor = 1f;
        float roughnessFactor = 1f;

        Texture? metalGlossTex = GetTextureSafe(mat, "_MetallicGlossMap");
        if (metalGlossTex != null)
        {
            RgbaImage? mgImg = ReadTexture(metalGlossTex, metalGlossTex.width, metalGlossTex.height);
            if (mgImg is not null)
            {
                float glossScale = TryGetFloat(mat, "_GlossMapScale", out float gsVal) ? gsVal : 1f;
                byte[] packed = TextureChannelPacker.PackFromMetallicGlossMap(mgImg, glossScale, flipVertical: true);
                metallicRoughnessPng = TextureChannelPacker.EncodePngRgba8(packed, mgImg.Width, mgImg.Height);
            }
        }
        else
        {
            Texture? specTex = GetTextureSafe(mat, "_SpecMap") ?? GetTextureSafe(mat, "_SpecGlossMap");
            Texture? glossTex = GetTextureSafe(mat, "_GlossMap");

            // EFT Bumped Specular SMap stores glossiness in _SpecMap (*_gloss) or _MainTex.a.
            if (glossTex == null && specTex != null && (specTex.name ?? string.Empty).Contains("gloss", StringComparison.OrdinalIgnoreCase))
            {
                glossTex = specTex;
            }

            bool packedSpecular = false;
            if (mainImg is not null || specTex != null || glossTex != null)
            {
                int refW = mainImg?.Width ?? specTex?.width ?? glossTex!.width;
                int refH = mainImg?.Height ?? specTex?.height ?? glossTex!.height;
                RgbaImage? specImg = specTex != null ? ReadTexture(specTex, refW, refH) : null;
                RgbaImage? glossImg = glossTex != null
                    ? (ReferenceEquals(glossTex, specTex) ? specImg : ReadTexture(glossTex, refW, refH))
                    : null;

                if (mainImg is not null || specImg is not null || glossImg is not null)
                {
                    float glossiness = ResolveEftGlossiness(mat);
                    float specularIntensity = TryGetFloat(mat, "_Specularness", out float specIntVal)
                        ? Math.Clamp(specIntVal, 0f, 1f)
                        : 0.5f;
                    SysVector3 specColor = new(0.5f, 0.5f, 0.5f);
                    if (mat.HasProperty("_SpecColor"))
                    {
                        Color sc = mat.GetColor("_SpecColor");
                        specColor = new SysVector3(sc.r, sc.g, sc.b);
                    }

                    byte[] packed = TextureChannelPacker.PackFromEftSpecular(
                        mainImg,
                        specImg,
                        glossImg,
                        glossiness,
                        specularIntensity,
                        specColor,
                        flipVertical: true);
                    metallicRoughnessPng = TextureChannelPacker.EncodePngRgba8(packed, refW, refH);
                    packedSpecular = true;
                }
            }

            if (!packedSpecular)
            {
                metallicFactor = TryGetFloat(mat, "_Metallic", out float mVal) ? Math.Clamp(mVal, 0f, 1f) : 0.1f;
                float smoothness = TryGetFloat(mat, "_Glossiness", out float gVal) ? Math.Clamp(gVal, 0f, 1f) : 0.35f;
                roughnessFactor = 1f - smoothness;
            }
        }

        // Emissive
        Texture? emissiveTex = GetTextureSafe(mat, "_EmissionMap");
        byte[]? emissivePng = null;
        SysVector3? emissiveFactor = null;
        if (emissiveTex != null)
        {
            RgbaImage? emImg = ReadTexture(emissiveTex, emissiveTex.width, emissiveTex.height);
            if (emImg is not null)
            {
                byte[] flipped = TextureChannelPacker.FlipRowsVertical(emImg.Pixels, emImg.Width, emImg.Height);
                emissivePng = TextureChannelPacker.EncodePngRgba8(flipped, emImg.Width, emImg.Height);
            }
        }

        if (mat.HasProperty("_EmissionColor"))
        {
            Color ec = mat.GetColor("_EmissionColor");
            if (ec.r > 1e-4f || ec.g > 1e-4f || ec.b > 1e-4f)
            {
                emissiveFactor = new SysVector3(Math.Clamp(ec.r, 0f, 1f), Math.Clamp(ec.g, 0f, 1f), Math.Clamp(ec.b, 0f, 1f));
            }
        }

        var extras = new InspectExportMaterialExtras(shaderName, renderQueue, texNames, floatNames, floatValues);
        return new ExportMaterialDescriptor(
            Name: matName,
            AlphaMode: alphaMode,
            AlphaCutoff: alphaCutoff,
            DoubleSided: false,
            BaseColorFactor: baseColorFactor,
            MetallicFactor: metallicFactor,
            RoughnessFactor: roughnessFactor,
            BaseColorPng: baseColorPng,
            MetallicRoughnessPng: metallicRoughnessPng,
            NormalPng: normalPng,
            NormalScale: float.IsFinite(normalScale) && normalScale > 0f ? normalScale : 1f,
            EmissivePng: emissivePng,
            EmissiveFactor: emissiveFactor,
            Extras: extras);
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
            return mat.GetTexture(propId);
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

    private static NormalMapEncoding DetectNormalEncoding(Texture tex)
    {
        string gfName = tex.graphicsFormat.ToString();
        if (gfName.Contains("BC5", StringComparison.OrdinalIgnoreCase))
        {
            return NormalMapEncoding.Bc5;
        }

        if (gfName.Contains("DXT5", StringComparison.OrdinalIgnoreCase)
            || gfName.Contains("BC3", StringComparison.OrdinalIgnoreCase))
        {
            return NormalMapEncoding.Dxt5nm;
        }

        Texture2D? t2d = tex.TryCast<Texture2D>();
        if (t2d != null)
        {
            return t2d.format switch
            {
                TextureFormat.DXT5 or TextureFormat.DXT5Crunched => NormalMapEncoding.Dxt5nm,
                TextureFormat.BC5 => NormalMapEncoding.Bc5,
                _ => NormalMapEncoding.Rgb,
            };
        }

        return NormalMapEncoding.Rgb;
    }

    private static MaterialAlphaMode DetermineAlphaMode(string shaderName, string renderType, int renderQueue, Material mat)
    {
        if (renderType.Equals("TransparentCutout", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Cutout", StringComparison.OrdinalIgnoreCase))
        {
            return MaterialAlphaMode.Mask;
        }

        if (renderType.Equals("Transparent", StringComparison.OrdinalIgnoreCase)
            || renderQueue >= 2900
            || shaderName.Contains("Glass", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Optic", StringComparison.OrdinalIgnoreCase)
            || shaderName.Contains("Collimator", StringComparison.OrdinalIgnoreCase))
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

    private static float ResolveEftGlossiness(Material mat)
    {
        if (TryGetFloat(mat, "_Glossiness", out float glossVal))
        {
            return Math.Clamp(glossVal, 0f, 1f);
        }

        if (mat.HasProperty("_SpecVals"))
        {
            try
            {
                Vector4 sv = mat.GetVector("_SpecVals");
                if (sv.x > 0f)
                {
                    return Math.Clamp(sv.x, 0f, 1f);
                }
            }
            catch (Exception)
            {
                // Ignore if _SpecVals is float-typed on a shader variant
            }
        }

        return 0.85f;
    }
}
