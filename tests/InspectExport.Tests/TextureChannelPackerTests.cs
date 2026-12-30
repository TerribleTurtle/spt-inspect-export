using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using InspectExport.Core;
using Xunit;

namespace InspectExport.Tests;

public sealed class TextureChannelPackerTests
{
    [Fact]
    public void FlipRowsVertical_ReversesRowOrderWithoutMutatingPixels()
    {
        // 2x2 image: row 0 = red/green, row 1 = blue/white
        byte[] src =
        [
            255, 0, 0, 255,    0, 255, 0, 255,
            0, 0, 255, 255,    255, 255, 255, 128,
        ];

        byte[] flipped = TextureChannelPacker.FlipRowsVertical(src, width: 2, height: 2);

        byte[] expected =
        [
            0, 0, 255, 255,    255, 255, 255, 128,
            255, 0, 0, 255,    0, 255, 0, 255,
        ];
        Assert.Equal(expected, flipped);
    }

    [Fact]
    public void UnpackNormalMap_Dxt5nm_ReconstructsZFromAlphaAndGreenAndFlipsVertically()
    {
        // 2x2 bottom-up source:
        // Row 0 (bottom): pixel(0,0) flat (A=128, G=128 -> x~0, y~0, z~1); pixel(1,0) saturated (A=255, G=255 -> z=0, no NaN)
        // Row 1 (top):    pixel(0,1) x=0.6 (A=204), y=0.0 (G=128) -> z=0.8 (B~230); pixel(1,1) x=0, y=-0.6 (G=51) -> z=0.8
        byte[] src =
        [
            255, 128, 0, 128,   255, 255, 0, 255,
            255, 128, 0, 204,   255, 51,  0, 128,
        ];

        byte[] unpacked = TextureChannelPacker.UnpackNormalMap(
            new RgbaImage(2, 2, src),
            NormalMapEncoding.Dxt5nm,
            flipVertical: true);

        // After vertical flip, row 0 of output is original row 1:
        // Pixel (0,0) output: x=0.6 -> R=204, y=0 -> G=128, z~0.8 -> B~230, A=255
        Assert.Equal(204, unpacked[0]);
        Assert.Equal(128, unpacked[1]);
        Assert.InRange(unpacked[2], 228, 232);
        Assert.Equal(255, unpacked[3]);

        // Pixel (1,0) output: x~0 -> R=128, y=-0.6 -> G=51, z~0.8 -> B~230, A=255
        Assert.Equal(128, unpacked[4]);
        Assert.Equal(51, unpacked[5]);
        Assert.InRange(unpacked[6], 228, 232);
        Assert.Equal(255, unpacked[7]);

        // Row 1 of output is original row 0:
        // Pixel (0,1) flat: R=128, G=128, B=255, A=255
        Assert.Equal(128, unpacked[8]);
        Assert.Equal(128, unpacked[9]);
        Assert.Equal(255, unpacked[10]);
        Assert.Equal(255, unpacked[11]);

        // Pixel (1,1) overflow clamp: x=1, y=1 -> z=0 -> B=128 (0.0 encoded), A=255
        Assert.Equal(255, unpacked[12]);
        Assert.Equal(255, unpacked[13]);
        Assert.Equal(128, unpacked[14]);
        Assert.Equal(255, unpacked[15]);
    }

    [Fact]
    public void UnpackNormalMap_Bc5_ReconstructsZFromRedAndGreen()
    {
        // 1x1 BC5 pixel: R=204 (x=0.6), G=128 (y~0), B=0, A=255
        byte[] src = [204, 128, 0, 255];

        byte[] unpacked = TextureChannelPacker.UnpackNormalMap(
            new RgbaImage(1, 1, src),
            NormalMapEncoding.Bc5,
            flipVertical: false);

        Assert.Equal(204, unpacked[0]);
        Assert.Equal(128, unpacked[1]);
        Assert.InRange(unpacked[2], 228, 232);
        Assert.Equal(255, unpacked[3]);
    }

    [Fact]
    public void UnpackNormalMap_Rgb_PreservesRgbAndForcesOpaqueAlpha()
    {
        byte[] src = [100, 150, 240, 12];
        byte[] unpacked = TextureChannelPacker.UnpackNormalMap(
            new RgbaImage(1, 1, src),
            NormalMapEncoding.Rgb,
            flipVertical: false);

        Assert.Equal([100, 150, 240, 255], unpacked);
    }

    [Fact]
    public void PackEftSpecularToMetallicRoughness_GlossMapOverridesMainTexAlpha_AndMismatchedDimensionsThrow()
    {
        var mainTex = new RgbaImage(1, 1, [100, 100, 100, 255]); // A=1.0
        var glossMap = new RgbaImage(1, 1, [51, 51, 51, 255]);   // R=0.2 -> roughness=0.8 (~204)

        byte[] packed = TextureChannelPacker.PackFromEftSpecular(
            mainTex: mainTex,
            specMap: null,
            glossMap: glossMap,
            glossiness: 1.0f,
            specularIntensity: 0.5f,
            specColor: new Vector3(0.8f, 0.4f, 0.2f), // max=0.8 * 0.5 = 0.4 (~102)
            flipVertical: false);

        Assert.InRange(packed[1], 203, 205);
        Assert.InRange(packed[2], 101, 103);

        var wrongSize = new RgbaImage(2, 1, new byte[8]);
        Assert.Throws<ArgumentException>(() => TextureChannelPacker.PackFromEftSpecular(
            mainTex, wrongSize, null, 1f, 1f, Vector3.One));
    }

    [Fact]
    public void PackEftSpecularToMetallicRoughness_MapsMainTexAlphaGlossAndSpecMap()
    {
        // 2x1: pixel 0 has high gloss (A=204 -> 0.8), high spec (R=230 -> 0.9)
        //      pixel 1 has low gloss  (A=51  -> 0.2), low spec  (R=26  -> 0.1)
        var mainTex = new RgbaImage(2, 1,
        [
            100, 110, 120, 204,
            80,  90,  100, 51,
        ]);
        var specMap = new RgbaImage(2, 1,
        [
            230, 200, 180, 255,
            26,  20,  10,  255,
        ]);

        byte[] packed = TextureChannelPacker.PackFromEftSpecular(
            mainTex: mainTex,
            specMap: specMap,
            glossMap: null,
            glossiness: 1.0f,
            specularIntensity: 1.0f,
            specColor: Vector3.One,
            flipVertical: false);

        // glTF MetallicRoughness: G = roughness (1 - gloss), B = metallic, A = 255
        Assert.InRange(packed[1], 50, 52);   // 1 - 0.8 = 0.2 -> 51
        Assert.Equal(230, packed[2]);         // max(230,200,180)
        Assert.Equal(255, packed[3]);

        Assert.InRange(packed[5], 203, 205); // 1 - 0.2 = 0.8 -> 204
        Assert.Equal(26, packed[6]);          // max(26,20,10)
        Assert.Equal(255, packed[7]);
    }

    [Fact]
    public void PackFromMetallicGlossMap_MapsRedToMetallicAndAlphaToRoughness()
    {
        var map = new RgbaImage(1, 1, [204, 0, 0, 153]); // metallic=0.8, smoothness=0.6

        byte[] packed = TextureChannelPacker.PackFromMetallicGlossMap(
            map,
            glossScale: 0.5f, // effective smoothness = 0.3 -> roughness = 0.7 -> ~179
            flipVertical: false);

        Assert.InRange(packed[1], 177, 180);
        Assert.Equal(204, packed[2]);
        Assert.Equal(255, packed[3]);
    }

    [Fact]
    public void StripAlphaToOpaque_SetsAlphaTo255AndFlipsVertically()
    {
        var img = new RgbaImage(1, 2,
        [
            10, 20, 30, 40,
            50, 60, 70, 0,
        ]);

        byte[] opaque = TextureChannelPacker.StripAlphaToOpaque(img, flipVertical: true);

        Assert.Equal([50, 60, 70, 255, 10, 20, 30, 255], opaque);
    }

    [Fact]
    public void EncodePngRgba8_ProducesValidPngWithExactPixelRoundTrip()
    {
        const int width = 3;
        const int height = 2;
        byte[] rgba =
        [
            255, 0, 0, 255,     0, 255, 0, 200,    0, 0, 255, 128,
            10, 20, 30, 40,     50, 60, 70, 255,   255, 255, 255, 0,
        ];

        byte[] png = TextureChannelPacker.EncodePngRgba8(rgba, width, height);

        // Check 8-byte PNG signature
        byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
        Assert.Equal(signature, png[..8]);

        // Parse chunks, check IHDR, IDAT, IEND, and round-trip decompress scanlines
        int offset = 8;
        bool sawIhdr = false;
        bool sawIend = false;
        using var idatStream = new MemoryStream();

        while (offset < png.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            string type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, (int)len);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + (int)len, 4));
            uint computedCrc = ComputeCrc32(png.AsSpan(offset + 4, 4 + (int)len));
            Assert.Equal(computedCrc, storedCrc);

            if (type == "IHDR")
            {
                sawIhdr = true;
                Assert.Equal(13u, len);
                Assert.Equal((uint)width, BinaryPrimitives.ReadUInt32BigEndian(data[..4]));
                Assert.Equal((uint)height, BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4)));
                Assert.Equal((byte)8, data[8]); // 8-bit depth
                Assert.Equal((byte)6, data[9]); // RGBA color type
            }
            else if (type == "IDAT")
            {
                idatStream.Write(data);
            }
            else if (type == "IEND")
            {
                sawIend = true;
            }

            offset += 12 + (int)len;
        }

        Assert.True(sawIhdr);
        Assert.True(sawIend);

        idatStream.Position = 0;
        using var zlib = new ZLibStream(idatStream, CompressionMode.Decompress);
        using var rawOut = new MemoryStream();
        zlib.CopyTo(rawOut);

        byte[] raw = rawOut.ToArray();
        Assert.Equal(height * (1 + width * 4), raw.Length);

        var decodedPixels = new byte[rgba.Length];
        for (int y = 0; y < height; y++)
        {
            Assert.Equal((byte)0, raw[y * (1 + width * 4)]);
            Buffer.BlockCopy(raw, y * (1 + width * 4) + 1, decodedPixels, y * width * 4, width * 4);
        }

        Assert.Equal(rgba, decodedPixels);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }
}
