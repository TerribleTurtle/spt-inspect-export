using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace InspectExport.Core;

public enum NormalMapEncoding
{
    Dxt5nm,
    Bc5,
    Rgb,
    /// <summary>
    /// Unity compiled UnpackNormalmapRGorAG: x = (R * A) / 255, y = G, z = sqrt(1 - x^2 - y^2).
    /// Handles DXT5nm, BC7-swizzled DXT5nm, BC5, and standard RGB tangent-space normal maps uniformly.
    /// </summary>
    UnityAgOrRg,
}

public enum PngCompressionMode
{
    /// <summary>
    /// Fast lossless PNG using Sub scanline filtering and Fastest zlib compression.
    /// </summary>
    Fast,

    /// <summary>
    /// Compact lossless PNG using adaptive None/Sub/Up/Paeth scanline filtering and Optimal zlib compression.
    /// </summary>
    Compact,
}

public sealed record RgbaImage(int Width, int Height, byte[] Pixels);

/// <summary>
/// Handles Unity-to-glTF texture channel unpacking, vertical row flips, EFT specular-to-PBR
/// packing, and dependency-free RGB24/RGBA8 PNG encoding.
/// </summary>
public static class TextureChannelPacker
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private static readonly float[] SrgbToLinearLut = BuildSrgbToLinearLut();

    public static byte[] FlipRowsVertical(ReadOnlySpan<byte> rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);

        int rowBytes = width * 4;
        var output = new byte[rgba.Length];
        for (int y = 0; y < height; y++)
        {
            int srcOffset = y * rowBytes;
            int dstOffset = (height - 1 - y) * rowBytes;
            rgba.Slice(srcOffset, rowBytes).CopyTo(output.AsSpan(dstOffset, rowBytes));
        }

        return output;
    }

    public static byte[] UnpackNormalMap(RgbaImage source, NormalMapEncoding encoding, bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateRgba(source.Pixels, source.Width, source.Height);
        if (encoding is not (NormalMapEncoding.Dxt5nm or NormalMapEncoding.Bc5 or NormalMapEncoding.Rgb or NormalMapEncoding.UnityAgOrRg))
        {
            throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "Unsupported normal map encoding.");
        }

        int width = source.Width;
        int height = source.Height;
        byte[] src = source.Pixels;
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            UnpackNormalRow(
                src.AsSpan(y * width * 4, width * 4),
                output.AsSpan(dstY * width * 4, width * 4),
                width,
                bytesPerPixel: 4,
                encoding);
        }

        return output;
    }

    internal static byte[] EncodeNormalMapPng(
        RgbaImage source,
        NormalMapEncoding encoding,
        PngCompressionMode compressionMode,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateRgba(source.Pixels, source.Width, source.Height);
        if (encoding is not (NormalMapEncoding.Dxt5nm or NormalMapEncoding.Bc5 or NormalMapEncoding.Rgb or NormalMapEncoding.UnityAgOrRg))
        {
            throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "Unsupported normal map encoding.");
        }

        int width = source.Width;
        int height = source.Height;
        byte[] src = source.Pixels;
        int srcRowBytes = width * 4;

        return EncodePngFromScanlines(
            width,
            height,
            bytesPerPixel: 3,
            colorType: 2,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                UnpackNormalRow(src.AsSpan(srcY * srcRowBytes, srcRowBytes), dstRow, width, bytesPerPixel: 3, encoding);
            });
    }

    private static void UnpackNormalRow(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstRow,
        int width,
        int bytesPerPixel,
        NormalMapEncoding encoding)
    {
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += bytesPerPixel)
        {
            if (encoding == NormalMapEncoding.Rgb)
            {
                dstRow[di + 0] = srcRow[si + 0];
                dstRow[di + 1] = srcRow[si + 1];
                dstRow[di + 2] = srcRow[si + 2];
                if (bytesPerPixel == 4)
                {
                    dstRow[di + 3] = 255;
                }
                continue;
            }

            byte xByte = encoding == NormalMapEncoding.Dxt5nm
                ? srcRow[si + 3]
                : encoding == NormalMapEncoding.UnityAgOrRg
                    ? (byte)((srcRow[si + 0] * srcRow[si + 3] + 127) / 255)
                    : srcRow[si + 0];
            byte yByte = srcRow[si + 1];

            float nx = (xByte / 255f) * 2f - 1f;
            float ny = (yByte / 255f) * 2f - 1f;
            float nz = MathF.Sqrt(MathF.Max(0f, 1f - nx * nx - ny * ny));

            dstRow[di + 0] = xByte;
            dstRow[di + 1] = yByte;
            dstRow[di + 2] = EncodeUnitSignedToByte(nz);
            if (bytesPerPixel == 4)
            {
                dstRow[di + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Closed-form Walter/Lagarde conversion from Blinn-Phong specular exponent n to glTF/Principled BSDF
    /// perceptual GGX roughness r = (2 / (n + 2))^(1/4), clamped to [0.04, 1.0].
    /// </summary>
    public static float BlinnPhongToGgxRoughness(float shininessExponent)
    {
        float n = float.IsFinite(shininessExponent) ? MathF.Max(shininessExponent, 0f) : 0f;
        float r = MathF.Pow(2f / (n + 2f), 0.25f);
        return Math.Clamp(r, 0.04f, 1f);
    }

    /// <summary>
    /// Packs EFT p0/Reflective/Bumped Specular SMap (_SpecMap.r * _Specularness * 128 Blinn-Phong exponent)
    /// into glTF MetallicRoughness RGBA8 (R = 255, G = GGX roughness, B = 0 dielectric, A = 255).
    /// </summary>
    public static byte[] PackFromEftSMap(
        RgbaImage? specMap,
        float specularness,
        bool flipVertical = true)
    {
        int width = specMap?.Width ?? 1;
        int height = specMap?.Height ?? 1;
        if (specMap is not null)
        {
            ValidateRgba(specMap.Pixels, width, height);
        }

        float safeSpec = float.IsFinite(specularness) ? MathF.Max(specularness, 0f) : 0.07812f;
        Span<byte> roughnessLut = stackalloc byte[256];
        FillEftSMapRoughnessLut(safeSpec, roughnessLut);

        var output = new byte[width * height * 4];
        byte[]? src = specMap?.Pixels;

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            PackEftSMapRow(
                src is not null ? src.AsSpan(y * width * 4, width * 4) : ReadOnlySpan<byte>.Empty,
                output.AsSpan(dstY * width * 4, width * 4),
                width,
                bytesPerPixel: 4,
                roughnessLut);
        }

        return output;
    }

    internal static byte[] EncodeEftSMapPng(
        RgbaImage? specMap,
        float specularness,
        PngCompressionMode compressionMode,
        bool flipVertical = true)
    {
        int width = specMap?.Width ?? 1;
        int height = specMap?.Height ?? 1;
        if (specMap is not null)
        {
            ValidateRgba(specMap.Pixels, width, height);
        }

        float safeSpec = float.IsFinite(specularness) ? MathF.Max(specularness, 0f) : 0.07812f;
        var roughnessLut = new byte[256];
        FillEftSMapRoughnessLut(safeSpec, roughnessLut);
        byte[]? src = specMap?.Pixels;
        int srcRowBytes = width * 4;

        return EncodePngFromScanlines(
            width,
            height,
            bytesPerPixel: 3,
            colorType: 2,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                PackEftSMapRow(
                    src is not null ? src.AsSpan(srcY * srcRowBytes, srcRowBytes) : ReadOnlySpan<byte>.Empty,
                    dstRow,
                    width,
                    bytesPerPixel: 3,
                    roughnessLut);
            });
    }

    private static void FillEftSMapRoughnessLut(float safeSpec, Span<byte> roughnessLut)
    {
        for (int i = 0; i < 256; i++)
        {
            float exponent = (i / 255f) * safeSpec * 128f;
            roughnessLut[i] = EncodeUnitUnsignedToByte(BlinnPhongToGgxRoughness(exponent));
        }
    }

    private static void PackEftSMapRow(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstRow,
        int width,
        int bytesPerPixel,
        ReadOnlySpan<byte> roughnessLut)
    {
        bool hasSrc = !srcRow.IsEmpty;
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += bytesPerPixel)
        {
            byte glossByte = hasSrc ? srcRow[si + 0] : (byte)255;
            dstRow[di + 0] = 255;
            dstRow[di + 1] = roughnessLut[glossByte];
            dstRow[di + 2] = 0;
            if (bytesPerPixel == 4)
            {
                dstRow[di + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Packs EFT Transparent/DepthZwriteDithered (_SpecTex.a * _Glossness Unity PBR smoothness)
    /// into glTF MetallicRoughness RGBA8 (R = 255, G = perceptual roughness, B = 0 dielectric, A = 255).
    /// </summary>
    public static byte[] PackFromEftDepthZwrite(
        RgbaImage specTex,
        float glossness,
        float minRoughness = 0.05f,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(specTex);
        ValidateRgba(specTex.Pixels, specTex.Width, specTex.Height);

        int width = specTex.Width;
        int height = specTex.Height;
        byte[] src = specTex.Pixels;
        float safeGloss = float.IsFinite(glossness) ? MathF.Max(glossness, 0f) : 1f;
        float safeMin = Math.Clamp(minRoughness, 0f, 1f);
        Span<byte> roughnessLut = stackalloc byte[256];
        FillDepthZwriteRoughnessLut(safeGloss, safeMin, roughnessLut);

        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            PackDepthZwriteRow(
                src.AsSpan(y * width * 4, width * 4),
                output.AsSpan(dstY * width * 4, width * 4),
                width,
                bytesPerPixel: 4,
                roughnessLut);
        }

        return output;
    }

    internal static byte[] EncodeEftDepthZwritePng(
        RgbaImage specTex,
        float glossness,
        PngCompressionMode compressionMode,
        float minRoughness = 0.05f,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(specTex);
        ValidateRgba(specTex.Pixels, specTex.Width, specTex.Height);

        int width = specTex.Width;
        int height = specTex.Height;
        byte[] src = specTex.Pixels;
        int srcRowBytes = width * 4;
        float safeGloss = float.IsFinite(glossness) ? MathF.Max(glossness, 0f) : 1f;
        float safeMin = Math.Clamp(minRoughness, 0f, 1f);
        var roughnessLut = new byte[256];
        FillDepthZwriteRoughnessLut(safeGloss, safeMin, roughnessLut);

        return EncodePngFromScanlines(
            width,
            height,
            bytesPerPixel: 3,
            colorType: 2,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                PackDepthZwriteRow(src.AsSpan(srcY * srcRowBytes, srcRowBytes), dstRow, width, bytesPerPixel: 3, roughnessLut);
            });
    }

    private static void FillDepthZwriteRoughnessLut(float safeGloss, float safeMin, Span<byte> roughnessLut)
    {
        for (int i = 0; i < 256; i++)
        {
            float smoothness = (i / 255f) * safeGloss;
            float roughness = Math.Clamp(1f - smoothness, safeMin, 1f);
            roughnessLut[i] = EncodeUnitUnsignedToByte(roughness);
        }
    }

    private static void PackDepthZwriteRow(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstRow,
        int width,
        int bytesPerPixel,
        ReadOnlySpan<byte> roughnessLut)
    {
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += bytesPerPixel)
        {
            dstRow[di + 0] = 255;
            dstRow[di + 1] = roughnessLut[srcRow[si + 3]];
            dstRow[di + 2] = 0;
            if (bytesPerPixel == 4)
            {
                dstRow[di + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Computes scalar KHR_materials_specular.specularFactor from EFT's direct specular term:
    /// 0.5 * _SpecVals.x * mean(_MainTex.a) * _Glossness (or _SpecPower), clamped to [0, 1].
    /// </summary>
    public static float ComputeEftSpecularFactor(float meanSpecMask, float glossnessOrSpecPower, float specValsX = 1.1f)
    {
        float m = float.IsFinite(meanSpecMask) ? Math.Clamp(meanSpecMask, 0f, 1f) : 1f;
        float g = float.IsFinite(glossnessOrSpecPower) ? MathF.Max(glossnessOrSpecPower, 0f) : 1f;
        float sv = float.IsFinite(specValsX) && specValsX > 0f ? specValsX : 1.1f;
        return Math.Clamp(m * g * 0.5f * sv, 0f, 1f);
    }

    public static float ComputeMeanAlpha(RgbaImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        ValidateRgba(image.Pixels, image.Width, image.Height);

        byte[] px = image.Pixels;
        long sum = 0;
        int count = image.Width * image.Height;
        for (int i = 0; i < count; i++)
        {
            sum += px[i * 4 + 3];
        }

        return (float)(sum / (255.0 * count));
    }

    /// <summary>
    /// Applies EFT's p0/Reflective/Bumped Specular SMap _BaseTintColor &amp; _TintMask formula in linear space:
    /// albedo = lerp(mainTex.rgb * _Color.rgb, _BaseTintColor.rgb, _TintMask.rgb).
    /// When tintMask is null, multiplies mainTex.rgb * _Color.rgb * _BaseTintColor.rgb.
    /// </summary>
    public static byte[] ApplyBaseTint(
        RgbaImage mainTex,
        RgbaImage? tintMask,
        Vector3 colorLinear,
        Vector3 baseTintLinear,
        bool stripAlpha,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(mainTex);
        ValidateRgba(mainTex.Pixels, mainTex.Width, mainTex.Height);
        ValidateOptionalMatchingImage(tintMask, mainTex.Width, mainTex.Height, nameof(tintMask));

        int width = mainTex.Width;
        int height = mainTex.Height;
        byte[] src = mainTex.Pixels;
        byte[]? mask = tintMask?.Pixels;
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            ApplyBaseTintRow(
                src.AsSpan(y * width * 4, width * 4),
                mask is not null ? mask.AsSpan(y * width * 4, width * 4) : ReadOnlySpan<byte>.Empty,
                output.AsSpan(dstY * width * 4, width * 4),
                width,
                bytesPerPixel: 4,
                colorLinear,
                baseTintLinear,
                stripAlpha);
        }

        return output;
    }

    internal static byte[] EncodeBaseColorPng(
        RgbaImage mainTex,
        bool applyBaseTint,
        RgbaImage? tintMask,
        Vector3 colorLinear,
        Vector3 baseTintLinear,
        MaterialAlphaMode alphaMode,
        RgbaImage? alignedSpecAlpha,
        bool isDepthZwrite,
        float opacityScale,
        PngCompressionMode compressionMode,
        bool flipVertical = true,
        bool stripMainAlphaWhenNoSpec = false)
    {
        ArgumentNullException.ThrowIfNull(mainTex);
        ValidateRgba(mainTex.Pixels, mainTex.Width, mainTex.Height);
        if (applyBaseTint)
        {
            ValidateOptionalMatchingImage(tintMask, mainTex.Width, mainTex.Height, nameof(tintMask));
        }

        if (alphaMode != MaterialAlphaMode.Opaque && alignedSpecAlpha is not null)
        {
            ValidateOptionalMatchingImage(alignedSpecAlpha, mainTex.Width, mainTex.Height, nameof(alignedSpecAlpha));
        }

        int width = mainTex.Width;
        int height = mainTex.Height;
        byte[] src = mainTex.Pixels;
        byte[]? mask = applyBaseTint ? tintMask?.Pixels : null;
        byte[]? alphaSrc = alphaMode != MaterialAlphaMode.Opaque ? alignedSpecAlpha?.Pixels : null;
        bool forceOpaqueAlpha = alphaMode != MaterialAlphaMode.Opaque && alphaSrc is null && stripMainAlphaWhenNoSpec;
        int srcRowBytes = width * 4;

        if (!applyBaseTint && (alphaMode == MaterialAlphaMode.Opaque || forceOpaqueAlpha))
        {
            return EncodePngRgb24FromRgba(src, width, height, compressionMode, flipVertical);
        }

        if (!applyBaseTint && alphaSrc is null && !isDepthZwrite)
        {
            return EncodePngRgba8Optimized(src, width, height, compressionMode, flipVertical);
        }

        int bpp = (alphaMode == MaterialAlphaMode.Opaque || forceOpaqueAlpha) ? 3 : 4;
        byte colorType = bpp == 3 ? (byte)2 : (byte)6;

        return EncodePngFromScanlines(
            width,
            height,
            bpp,
            colorType,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                ReadOnlySpan<byte> srcRow = src.AsSpan(srcY * srcRowBytes, srcRowBytes);

                if (applyBaseTint)
                {
                    ReadOnlySpan<byte> maskRow = mask is not null
                        ? mask.AsSpan(srcY * srcRowBytes, srcRowBytes)
                        : ReadOnlySpan<byte>.Empty;
                    ApplyBaseTintRow(srcRow, maskRow, dstRow, width, bpp, colorLinear, baseTintLinear, stripAlpha: false);
                }
                else
                {
                    srcRow.CopyTo(dstRow);
                }

                if (bpp == 4)
                {
                    if (alphaSrc is not null)
                    {
                        ReadOnlySpan<byte> aRow = alphaSrc.AsSpan(srcY * srcRowBytes, srcRowBytes);
                        for (int x = 0, o = 0; x < width; x++, o += 4)
                        {
                            dstRow[o + 3] = EncodeUnitUnsignedToByte(aRow[o + 1] / 255f);
                        }
                    }
                    else if (isDepthZwrite)
                    {
                        for (int x = 0, o = 0; x < width; x++, o += 4)
                        {
                            dstRow[o + 3] = EncodeUnitUnsignedToByte((dstRow[o + 3] / 255f) * opacityScale);
                        }
                    }
                }
            });
    }

    /// <summary>
    /// Encodes a reticle BaseColor RGBA8 PNG from a reticle mark texture (_MarkTex).
    /// Uses _MarkTex.a when alpha carries a silhouette; falls back to max(R, G, B) luma
    /// when _MarkTex.a is uniformly opaque so non-reticle background pixels stay transparent (Alpha = 0).
    /// </summary>
    internal static byte[] EncodeReticleBaseColorPng(
        RgbaImage markTex,
        PngCompressionMode compressionMode,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(markTex);
        ValidateRgba(markTex.Pixels, markTex.Width, markTex.Height);

        int width = markTex.Width;
        int height = markTex.Height;
        byte[] src = markTex.Pixels;
        int pixelCount = width * height;

        bool hasTransparentAlpha = false;
        for (int i = 0; i < pixelCount; i++)
        {
            if (src[i * 4 + 3] < 250)
            {
                hasTransparentAlpha = true;
                break;
            }
        }

        if (hasTransparentAlpha)
        {
            return EncodePngRgba8Optimized(src, width, height, compressionMode, flipVertical);
        }

        int srcRowBytes = width * 4;
        return EncodePngFromScanlines(
            width,
            height,
            bytesPerPixel: 4,
            colorType: 6,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                ReadOnlySpan<byte> srcRow = src.AsSpan(srcY * srcRowBytes, srcRowBytes);
                for (int x = 0, o = 0; x < width; x++, o += 4)
                {
                    byte r = srcRow[o + 0];
                    byte g = srcRow[o + 1];
                    byte b = srcRow[o + 2];
                    byte mask = Math.Max(r, Math.Max(g, b));
                    dstRow[o + 0] = r;
                    dstRow[o + 1] = g;
                    dstRow[o + 2] = b;
                    dstRow[o + 3] = mask;
                }
            });
    }

    private static void ApplyBaseTintRow(
        ReadOnlySpan<byte> srcRow,
        ReadOnlySpan<byte> maskRow,
        Span<byte> dstRow,
        int width,
        int bytesPerPixel,
        Vector3 colorLinear,
        Vector3 baseTintLinear,
        bool stripAlpha)
    {
        bool hasMask = !maskRow.IsEmpty;
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += bytesPerPixel)
        {
            float rLin = SrgbByteToLinear(srcRow[si + 0]) * colorLinear.X;
            float gLin = SrgbByteToLinear(srcRow[si + 1]) * colorLinear.Y;
            float bLin = SrgbByteToLinear(srcRow[si + 2]) * colorLinear.Z;

            if (hasMask)
            {
                float mr = maskRow[si + 0] / 255f;
                float mg = maskRow[si + 1] / 255f;
                float mb = maskRow[si + 2] / 255f;
                rLin += mr * (baseTintLinear.X - rLin);
                gLin += mg * (baseTintLinear.Y - gLin);
                bLin += mb * (baseTintLinear.Z - bLin);
            }
            else
            {
                rLin *= baseTintLinear.X;
                gLin *= baseTintLinear.Y;
                bLin *= baseTintLinear.Z;
            }

            dstRow[di + 0] = LinearToSrgbByte(rLin);
            dstRow[di + 1] = LinearToSrgbByte(gLin);
            dstRow[di + 2] = LinearToSrgbByte(bLin);
            if (bytesPerPixel == 4)
            {
                dstRow[di + 3] = stripAlpha ? (byte)255 : srcRow[si + 3];
            }
        }
    }

    /// <summary>
    /// Replaces alpha with a specific channel from another same-size texture (e.g., _SpecMap.g AlphaMap for _UseCutoff).
    /// </summary>
    public static byte[] ReplaceAlphaFromChannel(
        RgbaImage mainTex,
        RgbaImage alphaSource,
        int sourceChannel,
        float alphaScale = 1f,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(mainTex);
        ArgumentNullException.ThrowIfNull(alphaSource);
        ValidateRgba(mainTex.Pixels, mainTex.Width, mainTex.Height);
        ValidateOptionalMatchingImage(alphaSource, mainTex.Width, mainTex.Height, nameof(alphaSource));
        if (sourceChannel is < 0 or > 3)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannel));
        }

        int width = mainTex.Width;
        int height = mainTex.Height;
        byte[] src = mainTex.Pixels;
        byte[] aSrc = alphaSource.Pixels;
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                output[dstIdx + 0] = src[srcIdx + 0];
                output[dstIdx + 1] = src[srcIdx + 1];
                output[dstIdx + 2] = src[srcIdx + 2];
                output[dstIdx + 3] = EncodeUnitUnsignedToByte((aSrc[srcIdx + sourceChannel] / 255f) * alphaScale);
            }
        }

        return output;
    }

    /// <summary>
    /// Scales the alpha channel of an RGBA8 image (e.g., Transparent/DepthZwriteDithered _OpacityScale) and optionally flips vertically.
    /// </summary>
    public static byte[] ScaleAlpha(RgbaImage source, float alphaScale, bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ValidateRgba(source.Pixels, source.Width, source.Height);

        int width = source.Width;
        int height = source.Height;
        byte[] src = source.Pixels;
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                output[dstIdx + 0] = src[srcIdx + 0];
                output[dstIdx + 1] = src[srcIdx + 1];
                output[dstIdx + 2] = src[srcIdx + 2];
                output[dstIdx + 3] = EncodeUnitUnsignedToByte((src[srcIdx + 3] / 255f) * alphaScale);
            }
        }

        return output;
    }

    /// <summary>
    /// Packs Unity Standard _MetallicGlossMap (R = metallic, A = smoothness) into glTF 2.0 MetallicRoughness
    /// (G = roughness, B = metallic, R = 255, A = 255).
    /// </summary>
    public static byte[] PackFromMetallicGlossMap(
        RgbaImage metallicGlossMap,
        float glossScale = 1f,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(metallicGlossMap);
        ValidateRgba(metallicGlossMap.Pixels, metallicGlossMap.Width, metallicGlossMap.Height);

        int width = metallicGlossMap.Width;
        int height = metallicGlossMap.Height;
        byte[] src = metallicGlossMap.Pixels;
        Span<byte> roughnessLut = stackalloc byte[256];
        FillMetallicGlossRoughnessLut(glossScale, roughnessLut);

        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            PackMetallicGlossRow(
                src.AsSpan(y * width * 4, width * 4),
                output.AsSpan(dstY * width * 4, width * 4),
                width,
                bytesPerPixel: 4,
                roughnessLut);
        }

        return output;
    }

    internal static byte[] EncodeMetallicGlossPng(
        RgbaImage metallicGlossMap,
        float glossScale,
        PngCompressionMode compressionMode,
        bool flipVertical = true)
    {
        ArgumentNullException.ThrowIfNull(metallicGlossMap);
        ValidateRgba(metallicGlossMap.Pixels, metallicGlossMap.Width, metallicGlossMap.Height);

        int width = metallicGlossMap.Width;
        int height = metallicGlossMap.Height;
        byte[] src = metallicGlossMap.Pixels;
        int srcRowBytes = width * 4;
        var roughnessLut = new byte[256];
        FillMetallicGlossRoughnessLut(glossScale, roughnessLut);

        return EncodePngFromScanlines(
            width,
            height,
            bytesPerPixel: 3,
            colorType: 2,
            compressionMode,
            (y, dstRow) =>
            {
                int srcY = flipVertical ? height - 1 - y : y;
                PackMetallicGlossRow(src.AsSpan(srcY * srcRowBytes, srcRowBytes), dstRow, width, bytesPerPixel: 3, roughnessLut);
            });
    }

    private static void FillMetallicGlossRoughnessLut(float glossScale, Span<byte> roughnessLut)
    {
        for (int i = 0; i < 256; i++)
        {
            float smoothness = Math.Clamp((i / 255f) * glossScale, 0f, 1f);
            roughnessLut[i] = EncodeUnitUnsignedToByte(1f - smoothness);
        }
    }

    private static void PackMetallicGlossRow(
        ReadOnlySpan<byte> srcRow,
        Span<byte> dstRow,
        int width,
        int bytesPerPixel,
        ReadOnlySpan<byte> roughnessLut)
    {
        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += bytesPerPixel)
        {
            dstRow[di + 0] = 255;
            dstRow[di + 1] = roughnessLut[srcRow[si + 3]];
            dstRow[di + 2] = srcRow[si + 0];
            if (bytesPerPixel == 4)
            {
                dstRow[di + 3] = 255;
            }
        }
    }

    /// <summary>
    /// Losslessly encodes top-to-bottom RGBA8 pixel data as an opaque RGB24 (color type 2) PNG
    /// using Compact compression (adaptive None/Sub/Up/Paeth filtering + Optimal zlib).
    /// </summary>
    public static byte[] EncodePngRgb24FromRgba(ReadOnlySpan<byte> rgba, int width, int height)
        => EncodePngRgb24FromRgba(rgba, width, height, PngCompressionMode.Compact, flipVertical: false);

    /// <summary>
    /// Losslessly encodes RGBA8 pixel data as an opaque RGB24 (color type 2) PNG
    /// using the requested lossless compression preset and optional vertical row flip.
    /// </summary>
    public static byte[] EncodePngRgb24FromRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        PngCompressionMode compressionMode,
        bool flipVertical = false)
    {
        ValidateRgba(rgba, width, height);
        return EncodePngFromRgba(rgba, width, height, bytesPerPixel: 3, colorType: 2, compressionMode, flipVertical);
    }

    /// <summary>
    /// Losslessly encodes top-to-bottom RGBA8 pixel data into a PNG (color type 6)
    /// using Compact compression (adaptive None/Sub/Up/Paeth filtering + Optimal zlib).
    /// </summary>
    public static byte[] EncodePngRgba8Optimized(ReadOnlySpan<byte> rgba, int width, int height)
        => EncodePngRgba8Optimized(rgba, width, height, PngCompressionMode.Compact, flipVertical: false);

    /// <summary>
    /// Losslessly encodes RGBA8 pixel data into a PNG (color type 6)
    /// using the requested lossless compression preset and optional vertical row flip.
    /// </summary>
    public static byte[] EncodePngRgba8Optimized(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        PngCompressionMode compressionMode,
        bool flipVertical = false)
    {
        ValidateRgba(rgba, width, height);
        return EncodePngFromRgba(rgba, width, height, bytesPerPixel: 4, colorType: 6, compressionMode, flipVertical);
    }

    private delegate void ScanlineWriter(int y, Span<byte> destinationRow);

    private static byte[] EncodePngFromRgba(
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int bytesPerPixel,
        byte colorType,
        PngCompressionMode compressionMode,
        bool flipVertical)
    {
        ValidateCompressionMode(compressionMode);

        using MemoryStream ms = BeginPngStream(width, height, bytesPerPixel, colorType, compressionMode, out int idatHeaderOffset);
        if (compressionMode == PngCompressionMode.Fast)
        {
            CompressRgbaFastSub(ms, rgba, width, height, bytesPerPixel, flipVertical);
        }
        else
        {
            CompressRgbaCompactAdaptive(ms, rgba, width, height, bytesPerPixel, flipVertical);
        }

        return FinishPngStream(ms, idatHeaderOffset);
    }

    private static byte[] EncodePngFromScanlines(
        int width,
        int height,
        int bytesPerPixel,
        byte colorType,
        PngCompressionMode compressionMode,
        ScanlineWriter writeRow)
    {
        ValidateCompressionMode(compressionMode);

        using MemoryStream ms = BeginPngStream(width, height, bytesPerPixel, colorType, compressionMode, out int idatHeaderOffset);
        int rowBytes = width * bytesPerPixel;

        if (compressionMode == PngCompressionMode.Fast)
        {
            byte[] curRow = new byte[rowBytes];
            byte[] outRow = new byte[1 + rowBytes];
            outRow[0] = 1; // PNG Sub filter

            using var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true);
            for (int y = 0; y < height; y++)
            {
                writeRow(y, curRow);
                ApplySubFilter(curRow, outRow, bytesPerPixel);
                zlib.Write(outRow, 0, outRow.Length);
            }
        }
        else
        {
            byte[] curRow = new byte[rowBytes];
            byte[] prevRow = new byte[rowBytes];
            byte[] candSub = new byte[1 + rowBytes];
            byte[] candUp = new byte[1 + rowBytes];
            byte[] candPaeth = new byte[1 + rowBytes];
            candSub[0] = 1;
            candUp[0] = 2;
            candPaeth[0] = 4;

            using var zlib = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true);
            for (int y = 0; y < height; y++)
            {
                writeRow(y, curRow);
                WriteBestAdaptiveScanline(
                    zlib,
                    curRow,
                    y > 0 ? prevRow : ReadOnlySpan<byte>.Empty,
                    bytesPerPixel,
                    candSub,
                    candUp,
                    candPaeth);
                (prevRow, curRow) = (curRow, prevRow);
            }
        }

        return FinishPngStream(ms, idatHeaderOffset);
    }

    private static void ValidateCompressionMode(PngCompressionMode compressionMode)
    {
        if (compressionMode is not (PngCompressionMode.Fast or PngCompressionMode.Compact))
        {
            throw new ArgumentOutOfRangeException(nameof(compressionMode), compressionMode, "Unsupported PNG compression mode.");
        }
    }

    private static MemoryStream BeginPngStream(
        int width,
        int height,
        int bytesPerPixel,
        byte colorType,
        PngCompressionMode compressionMode,
        out int idatHeaderOffset)
    {
        long rawBytes = (long)width * height * bytesPerPixel;
        long estimated = compressionMode == PngCompressionMode.Fast
            ? rawBytes / 2 + 1024
            : rawBytes / 3 + 1024;
        int initialCapacity = (int)Math.Clamp(estimated, 1024, 16 * 1024 * 1024);

        var ms = new MemoryStream(initialCapacity);
        ms.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = colorType;
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR", ihdr);

        idatHeaderOffset = (int)ms.Position;
        Span<byte> idatHeader = stackalloc byte[8];
        idatHeader[..4].Clear();
        Encoding.ASCII.GetBytes("IDAT", idatHeader.Slice(4, 4));
        ms.Write(idatHeader);
        return ms;
    }

    private static byte[] FinishPngStream(MemoryStream ms, int idatHeaderOffset)
    {
        int idatTypeOffset = idatHeaderOffset + 4;
        int idatDataStart = idatHeaderOffset + 8;
        int idatLength = (int)ms.Position - idatDataStart;

        byte[] buffer = ms.GetBuffer();
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(idatHeaderOffset, 4), (uint)idatLength);
        uint crc = ComputeCrc32(buffer.AsSpan(idatTypeOffset, 4), buffer.AsSpan(idatDataStart, idatLength));

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        ms.Write(crcBytes);
        WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    private static void CompressRgbaFastSub(
        Stream output,
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int bytesPerPixel,
        bool flipVertical)
    {
        int rgbaRowBytes = width * 4;
        int rowBytes = width * bytesPerPixel;
        byte[] outRow = new byte[1 + rowBytes];
        outRow[0] = 1; // PNG Sub filter

        using var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true);
        if (bytesPerPixel == 3)
        {
            for (int y = 0; y < height; y++)
            {
                int srcY = flipVertical ? height - 1 - y : y;
                ReadOnlySpan<byte> rgbaRow = rgba.Slice(srcY * rgbaRowBytes, rgbaRowBytes);

                outRow[1] = rgbaRow[0];
                outRow[2] = rgbaRow[1];
                outRow[3] = rgbaRow[2];

                for (int x = 1, si = 4, di = 4; x < width; x++, si += 4, di += 3)
                {
                    outRow[di + 0] = unchecked((byte)(rgbaRow[si + 0] - rgbaRow[si - 4]));
                    outRow[di + 1] = unchecked((byte)(rgbaRow[si + 1] - rgbaRow[si - 3]));
                    outRow[di + 2] = unchecked((byte)(rgbaRow[si + 2] - rgbaRow[si - 2]));
                }

                zlib.Write(outRow, 0, outRow.Length);
            }
            return;
        }

        for (int y = 0; y < height; y++)
        {
            int srcY = flipVertical ? height - 1 - y : y;
            ReadOnlySpan<byte> curRow = rgba.Slice(srcY * rgbaRowBytes, rgbaRowBytes);
            ApplySubFilter(curRow, outRow, bytesPerPixel: 4);
            zlib.Write(outRow, 0, outRow.Length);
        }
    }

    private static void CompressRgbaCompactAdaptive(
        Stream output,
        ReadOnlySpan<byte> rgba,
        int width,
        int height,
        int bytesPerPixel,
        bool flipVertical)
    {
        int rgbaRowBytes = width * 4;
        int rowBytes = width * bytesPerPixel;
        byte[]? curRgb = bytesPerPixel == 3 ? new byte[rowBytes] : null;
        byte[]? prevRgb = bytesPerPixel == 3 ? new byte[rowBytes] : null;
        byte[] candSub = new byte[1 + rowBytes];
        byte[] candUp = new byte[1 + rowBytes];
        byte[] candPaeth = new byte[1 + rowBytes];
        candSub[0] = 1;
        candUp[0] = 2;
        candPaeth[0] = 4;

        using var zlib = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true);
        for (int y = 0; y < height; y++)
        {
            int srcY = flipVertical ? height - 1 - y : y;
            ReadOnlySpan<byte> curRow = ExtractScanline(rgba.Slice(srcY * rgbaRowBytes, rgbaRowBytes), width, curRgb);
            ReadOnlySpan<byte> prevRow;
            if (y == 0)
            {
                prevRow = ReadOnlySpan<byte>.Empty;
            }
            else if (bytesPerPixel == 3)
            {
                prevRow = prevRgb;
            }
            else
            {
                int prevSrcY = flipVertical ? height - y : y - 1;
                prevRow = rgba.Slice(prevSrcY * rgbaRowBytes, rgbaRowBytes);
            }

            WriteBestAdaptiveScanline(zlib, curRow, prevRow, bytesPerPixel, candSub, candUp, candPaeth);

            if (bytesPerPixel == 3)
            {
                (prevRgb, curRgb) = (curRgb, prevRgb);
            }
        }
    }

    private static void ApplySubFilter(ReadOnlySpan<byte> curRow, byte[] outRow, int bytesPerPixel)
    {
        for (int x = 0; x < bytesPerPixel; x++)
        {
            outRow[1 + x] = curRow[x];
        }

        for (int x = bytesPerPixel; x < curRow.Length; x++)
        {
            outRow[1 + x] = unchecked((byte)(curRow[x] - curRow[x - bytesPerPixel]));
        }
    }

    private static void WriteBestAdaptiveScanline(
        Stream zlib,
        ReadOnlySpan<byte> curRow,
        ReadOnlySpan<byte> prevRow,
        int bytesPerPixel,
        byte[] candSub,
        byte[] candUp,
        byte[] candPaeth)
    {
        bool hasPrev = !prevRow.IsEmpty;
        long scoreNone = 0;
        long scoreSub = 0;
        long scoreUp = 0;
        long scorePaeth = 0;

        for (int x = 0; x < curRow.Length; x++)
        {
            byte cur = curRow[x];
            byte a = x >= bytesPerPixel ? curRow[x - bytesPerPixel] : (byte)0;
            byte b = hasPrev ? prevRow[x] : (byte)0;
            byte c = (x >= bytesPerPixel && hasPrev) ? prevRow[x - bytesPerPixel] : (byte)0;

            scoreNone += SignedByteAbs(cur);

            byte fSub = unchecked((byte)(cur - a));
            candSub[1 + x] = fSub;
            scoreSub += SignedByteAbs(fSub);

            byte fUp = unchecked((byte)(cur - b));
            candUp[1 + x] = fUp;
            scoreUp += SignedByteAbs(fUp);

            byte fPaeth = unchecked((byte)(cur - PaethPredictor(a, b, c)));
            candPaeth[1 + x] = fPaeth;
            scorePaeth += SignedByteAbs(fPaeth);
        }

        byte bestFilter = 0;
        long bestScore = scoreNone;
        if (scoreSub < bestScore)
        {
            bestScore = scoreSub;
            bestFilter = 1;
        }
        if (scoreUp < bestScore)
        {
            bestScore = scoreUp;
            bestFilter = 2;
        }
        if (scorePaeth < bestScore)
        {
            bestFilter = 4;
        }

        switch (bestFilter)
        {
            case 0:
                zlib.WriteByte(0);
                zlib.Write(curRow);
                break;
            case 1:
                zlib.Write(candSub, 0, candSub.Length);
                break;
            case 2:
                zlib.Write(candUp, 0, candUp.Length);
                break;
            default:
                zlib.Write(candPaeth, 0, candPaeth.Length);
                break;
        }
    }

    private static ReadOnlySpan<byte> ExtractScanline(ReadOnlySpan<byte> rgbaRow, int width, byte[]? rgbDest)
    {
        if (rgbDest is null)
        {
            return rgbaRow;
        }

        for (int x = 0, si = 0, di = 0; x < width; x++, si += 4, di += 3)
        {
            rgbDest[di + 0] = rgbaRow[si + 0];
            rgbDest[di + 1] = rgbaRow[si + 1];
            rgbDest[di + 2] = rgbaRow[si + 2];
        }

        return rgbDest;
    }

    private static int SignedByteAbs(byte v) => v <= 128 ? v : 256 - v;

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc)
        {
            return a;
        }
        return pb <= pc ? b : c;
    }

    private static float SrgbByteToLinear(byte value) => SrgbToLinearLut[value];

    private static float[] BuildSrgbToLinearLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static byte LinearToSrgbByte(float linear)
    {
        float c = Math.Clamp(linear, 0f, 1f);
        float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
        return EncodeUnitUnsignedToByte(s);
    }

    private static void ValidateRgba(ReadOnlySpan<byte> rgba, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException($"Image dimensions must be positive (got {width}x{height}).");
        }

        long expected = (long)width * height * 4;
        if (rgba.Length != expected)
        {
            throw new ArgumentException(
                $"RGBA buffer length ({rgba.Length}) does not match {width}x{height}x4 ({expected}).");
        }
    }

    private static void ValidateOptionalMatchingImage(RgbaImage? image, int width, int height, string paramName)
    {
        if (image is null)
        {
            return;
        }

        ValidateRgba(image.Pixels, image.Width, image.Height);
        if (image.Width != width || image.Height != height)
        {
            throw new ArgumentException(
                $"Texture {paramName} dimensions ({image.Width}x{image.Height}) do not match reference ({width}x{height}).",
                paramName);
        }
    }

    private static byte EncodeUnitUnsignedToByte(float value)
    {
        if (float.IsNaN(value))
        {
            return 0;
        }

        float clamped = Math.Clamp(value, 0f, 1f);
        return (byte)MathF.Round(clamped * 255f, MidpointRounding.AwayFromZero);
    }

    private static byte EncodeUnitSignedToByte(float value)
    {
        if (float.IsNaN(value))
        {
            return 128;
        }

        float clamped = Math.Clamp(value, -1f, 1f);
        return (byte)MathF.Round((clamped * 0.5f + 0.5f) * 255f, MidpointRounding.AwayFromZero);
    }

    private static void WritePngChunk(Stream output, string chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header[..4], (uint)data.Length);
        Encoding.ASCII.GetBytes(chunkType, header.Slice(4, 4));

        output.Write(header);
        output.Write(data);

        uint crc = ComputeCrc32(header.Slice(4, 4), data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> typeBytes, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[n] = c;
        }
        return table;
    }
}
