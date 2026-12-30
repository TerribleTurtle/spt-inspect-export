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
        if (encoding is not (NormalMapEncoding.Dxt5nm or NormalMapEncoding.Bc5 or NormalMapEncoding.Rgb))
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

                byte xByte = encoding == NormalMapEncoding.Dxt5nm ? src[srcIdx + 3] : src[srcIdx + 0];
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
