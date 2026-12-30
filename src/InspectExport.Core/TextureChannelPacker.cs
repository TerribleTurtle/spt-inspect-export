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

public sealed record RgbaImage(int Width, int Height, byte[] Pixels);

/// <summary>
/// Handles Unity-to-glTF texture channel unpacking, vertical row flips, EFT specular-to-PBR
/// packing, and dependency-free RGBA8 PNG encoding.
/// </summary>
public static class TextureChannelPacker
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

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
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                if (encoding == NormalMapEncoding.Rgb)
                {
                    output[dstIdx + 0] = src[srcIdx + 0];
                    output[dstIdx + 1] = src[srcIdx + 1];
                    output[dstIdx + 2] = src[srcIdx + 2];
                    output[dstIdx + 3] = 255;
                    continue;
                }

                byte xByte = encoding switch
                {
                    NormalMapEncoding.Dxt5nm => src[srcIdx + 3],
                    NormalMapEncoding.Bc5 => src[srcIdx + 0],
                    NormalMapEncoding.UnityAgOrRg => (byte)((src[srcIdx + 0] * src[srcIdx + 3] + 127) / 255),
                    _ => src[srcIdx + 0],
                };
                byte yByte = src[srcIdx + 1];

                float nx = (xByte / 255f) * 2f - 1f;
                float ny = (yByte / 255f) * 2f - 1f;
                float nz = MathF.Sqrt(MathF.Max(0f, 1f - nx * nx - ny * ny));

                output[dstIdx + 0] = xByte;
                output[dstIdx + 1] = yByte;
                output[dstIdx + 2] = EncodeUnitSignedToByte(nz);
                output[dstIdx + 3] = 255;
            }
        }

        return output;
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
        var output = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                float glossSample = specMap is not null ? specMap.Pixels[srcIdx + 0] / 255f : 1f;
                float exponent = glossSample * safeSpec * 128f;
                float roughness = BlinnPhongToGgxRoughness(exponent);

                output[dstIdx + 0] = 255;
                output[dstIdx + 1] = EncodeUnitUnsignedToByte(roughness);
                output[dstIdx + 2] = 0;
                output[dstIdx + 3] = 255;
            }
        }

        return output;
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
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                float smoothness = (src[srcIdx + 3] / 255f) * safeGloss;
                float roughness = Math.Clamp(1f - smoothness, safeMin, 1f);

                output[dstIdx + 0] = 255;
                output[dstIdx + 1] = EncodeUnitUnsignedToByte(roughness);
                output[dstIdx + 2] = 0;
                output[dstIdx + 3] = 255;
            }
        }

        return output;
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
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                float rLin = SrgbByteToLinear(src[srcIdx + 0]) * colorLinear.X;
                float gLin = SrgbByteToLinear(src[srcIdx + 1]) * colorLinear.Y;
                float bLin = SrgbByteToLinear(src[srcIdx + 2]) * colorLinear.Z;

                if (mask is not null)
                {
                    float mr = mask[srcIdx + 0] / 255f;
                    float mg = mask[srcIdx + 1] / 255f;
                    float mb = mask[srcIdx + 2] / 255f;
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

                output[dstIdx + 0] = LinearToSrgbByte(rLin);
                output[dstIdx + 1] = LinearToSrgbByte(gLin);
                output[dstIdx + 2] = LinearToSrgbByte(bLin);
                output[dstIdx + 3] = stripAlpha ? (byte)255 : src[srcIdx + 3];
            }
        }

        return output;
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
    /// Packs EFT specular/gloss inputs into a glTF 2.0 MetallicRoughness RGBA8 image
    /// (G = roughness, B = metallic, R = 255, A = 255).
    /// </summary>
    public static byte[] PackFromEftSpecular(
        RgbaImage? mainTex,
        RgbaImage? specMap,
        RgbaImage? glossMap,
        float glossiness,
        float specularIntensity,
        Vector3 specColor,
        bool flipVertical = true)
    {
        RgbaImage? reference = mainTex ?? specMap ?? glossMap;
        int width = reference?.Width ?? 1;
        int height = reference?.Height ?? 1;

        ValidateOptionalMatchingImage(mainTex, width, height, nameof(mainTex));
        ValidateOptionalMatchingImage(specMap, width, height, nameof(specMap));
        ValidateOptionalMatchingImage(glossMap, width, height, nameof(glossMap));

        float scalarSpecBase = MathF.Max(specColor.X, MathF.Max(specColor.Y, specColor.Z));
        var output = new byte[width * height * 4];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                float glossSample = glossMap is not null
                    ? glossMap.Pixels[srcIdx] / 255f
                    : mainTex is not null
                        ? mainTex.Pixels[srcIdx + 3] / 255f
                        : 1f;

                float smoothness = Math.Clamp(glossSample * glossiness, 0f, 1f);
                float roughness = 1f - smoothness;

                float specBase = specMap is not null
                    ? Math.Max(specMap.Pixels[srcIdx], Math.Max(specMap.Pixels[srcIdx + 1], specMap.Pixels[srcIdx + 2])) / 255f
                    : scalarSpecBase;

                float metallic = Math.Clamp(specBase * specularIntensity, 0f, 1f);

                output[dstIdx + 0] = 255;
                output[dstIdx + 1] = EncodeUnitUnsignedToByte(roughness);
                output[dstIdx + 2] = EncodeUnitUnsignedToByte(metallic);
                output[dstIdx + 3] = 255;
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
        var output = new byte[src.Length];

        for (int y = 0; y < height; y++)
        {
            int dstY = flipVertical ? height - 1 - y : y;
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 4;
                int dstIdx = (dstY * width + x) * 4;

                byte metallicByte = src[srcIdx + 0];
                float smoothness = Math.Clamp((src[srcIdx + 3] / 255f) * glossScale, 0f, 1f);
                float roughness = 1f - smoothness;

                output[dstIdx + 0] = 255;
                output[dstIdx + 1] = EncodeUnitUnsignedToByte(roughness);
                output[dstIdx + 2] = metallicByte;
                output[dstIdx + 3] = 255;
            }
        }

        return output;
    }

    /// <summary>
    /// Produces an opaque RGBA8 image (A = 255) so gloss stored in EFT _MainTex.a does not cause transparency.
    /// </summary>
    public static byte[] StripAlphaToOpaque(RgbaImage source, bool flipVertical = true)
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
                output[dstIdx + 3] = 255;
            }
        }

        return output;
    }

    /// <summary>
    /// Encodes top-to-bottom RGBA8 pixel data into a valid PNG byte array using ZLibStream.
    /// </summary>
    public static byte[] EncodePngRgba8(ReadOnlySpan<byte> rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);

        using var ms = new MemoryStream();
        ms.Write(PngSignature);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr[..4], (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.Slice(4, 4), (uint)height);
        ihdr[8] = 8; // 8-bit depth
        ihdr[9] = 6; // RGBA color type
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WritePngChunk(ms, "IHDR", ihdr);

        byte[] idatPayload;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
            {
                int rowBytes = width * 4;
                for (int y = 0; y < height; y++)
                {
                    zlib.WriteByte(0); // PNG filter type 0 (None)
                    zlib.Write(rgba.Slice(y * rowBytes, rowBytes));
                }
            }
            idatPayload = compressed.ToArray();
        }

        WritePngChunk(ms, "IDAT", idatPayload);
        WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
    }

    /// <summary>
    /// Losslessly encodes top-to-bottom RGBA8 pixel data as an opaque RGB24 (color type 2) PNG
    /// using adaptive None/Sub/Up/Paeth scanline filtering and Optimal zlib compression.
    /// </summary>
    public static byte[] EncodePngRgb24FromRgba(ReadOnlySpan<byte> rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);

        int pixelCount = width * height;
        var rgb = new byte[pixelCount * 3];
        for (int i = 0; i < pixelCount; i++)
        {
            int si = i * 4;
            int di = i * 3;
            rgb[di + 0] = rgba[si + 0];
            rgb[di + 1] = rgba[si + 1];
            rgb[di + 2] = rgba[si + 2];
        }

        return EncodePngRgb24(rgb, width, height);
    }

    /// <summary>
    /// Losslessly encodes top-to-bottom RGB24 pixel data into a PNG (color type 2)
    /// using adaptive None/Sub/Up/Paeth scanline filtering and Optimal zlib compression.
    /// </summary>
    public static byte[] EncodePngRgb24(ReadOnlySpan<byte> rgb, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException($"Image dimensions must be positive (got {width}x{height}).");
        }

        long expected = (long)width * height * 3;
        if (rgb.Length != expected)
        {
            throw new ArgumentException(
                $"RGB buffer length ({rgb.Length}) does not match {width}x{height}x3 ({expected}).");
        }

        return EncodePngAdaptive(rgb, width, height, bytesPerPixel: 3, colorType: 2);
    }

    /// <summary>
    /// Losslessly encodes top-to-bottom RGBA8 pixel data into a PNG (color type 6)
    /// using adaptive None/Sub/Up/Paeth scanline filtering and Optimal zlib compression.
    /// </summary>
    public static byte[] EncodePngRgba8Optimized(ReadOnlySpan<byte> rgba, int width, int height)
    {
        ValidateRgba(rgba, width, height);
        return EncodePngAdaptive(rgba, width, height, bytesPerPixel: 4, colorType: 6);
    }

    private static byte[] EncodePngAdaptive(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int bytesPerPixel,
        byte colorType)
    {
        using var ms = new MemoryStream();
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

        int rowBytes = width * bytesPerPixel;
        byte[] candSub = new byte[rowBytes];
        byte[] candUp = new byte[rowBytes];
        byte[] candPaeth = new byte[rowBytes];

        byte[] idatPayload;
        using (var compressed = new MemoryStream())
        {
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                for (int y = 0; y < height; y++)
                {
                    ReadOnlySpan<byte> curRow = pixels.Slice(y * rowBytes, rowBytes);
                    ReadOnlySpan<byte> prevRow = y > 0 ? pixels.Slice((y - 1) * rowBytes, rowBytes) : ReadOnlySpan<byte>.Empty;

                    long scoreNone = 0;
                    long scoreSub = 0;
                    long scoreUp = 0;
                    long scorePaeth = 0;

                    for (int x = 0; x < rowBytes; x++)
                    {
                        byte cur = curRow[x];
                        byte a = x >= bytesPerPixel ? curRow[x - bytesPerPixel] : (byte)0;
                        byte b = y > 0 ? prevRow[x] : (byte)0;
                        byte c = (x >= bytesPerPixel && y > 0) ? prevRow[x - bytesPerPixel] : (byte)0;

                        scoreNone += SignedByteAbs(cur);

                        byte fSub = unchecked((byte)(cur - a));
                        candSub[x] = fSub;
                        scoreSub += SignedByteAbs(fSub);

                        byte fUp = unchecked((byte)(cur - b));
                        candUp[x] = fUp;
                        scoreUp += SignedByteAbs(fUp);

                        byte fPaeth = unchecked((byte)(cur - PaethPredictor(a, b, c)));
                        candPaeth[x] = fPaeth;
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

                    zlib.WriteByte(bestFilter);
                    switch (bestFilter)
                    {
                        case 0:
                            zlib.Write(curRow);
                            break;
                        case 1:
                            zlib.Write(candSub);
                            break;
                        case 2:
                            zlib.Write(candUp);
                            break;
                        default:
                            zlib.Write(candPaeth);
                            break;
                    }
                }
            }
            idatPayload = compressed.ToArray();
        }

        WritePngChunk(ms, "IDAT", idatPayload);
        WritePngChunk(ms, "IEND", ReadOnlySpan<byte>.Empty);
        return ms.ToArray();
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

    private static float SrgbByteToLinear(byte value)
    {
        float s = value / 255f;
        return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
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
        => (byte)Math.Clamp((int)MathF.Round(value * 255f, MidpointRounding.AwayFromZero), 0, 255);

    private static byte EncodeUnitSignedToByte(float value)
        => (byte)Math.Clamp((int)MathF.Round((value * 0.5f + 0.5f) * 255f, MidpointRounding.AwayFromZero), 0, 255);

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
