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
    public void ScaleAlpha_HandlesOverflowInfinityAndNaNWithoutWrapping()
    {
        var img = new RgbaImage(2, 1, [10, 20, 30, 128, 40, 50, 60, 0]);

        byte[] huge = TextureChannelPacker.ScaleAlpha(img, 1e10f, flipVertical: false);
        Assert.Equal((byte)255, huge[3]); // 0.5 * 1e10f clamps to 255 instead of int.MinValue -> 0
        Assert.Equal((byte)0, huge[7]);   // 0 * 1e10f == 0

        byte[] posInf = TextureChannelPacker.ScaleAlpha(img, float.PositiveInfinity, flipVertical: false);
        Assert.Equal((byte)255, posInf[3]);
        Assert.Equal((byte)0, posInf[7]); // 0 * +Inf == NaN -> 0

        byte[] negInf = TextureChannelPacker.ScaleAlpha(img, float.NegativeInfinity, flipVertical: false);
        Assert.Equal((byte)0, negInf[3]);
        Assert.Equal((byte)0, negInf[7]);

        byte[] nan = TextureChannelPacker.ScaleAlpha(img, float.NaN, flipVertical: false);
        Assert.Equal((byte)0, nan[3]);
        Assert.Equal((byte)0, nan[7]);
    }

    [Fact]
    public void ReplaceAlphaFromChannel_CopiesSpecifiedChannelWithScaleAndFlip_AndValidatesInputs()
    {
        var mainTex = new RgbaImage(1, 2,
        [
            10, 20, 30, 255,
            40, 50, 60, 255,
        ]);
        var alphaSrc = new RgbaImage(1, 2,
        [
            0, 200, 0, 0,
            0, 100, 0, 0,
        ]);

        byte[] replaced = TextureChannelPacker.ReplaceAlphaFromChannel(
            mainTex,
            alphaSrc,
            sourceChannel: 1,
            alphaScale: 0.5f,
            flipVertical: true);

        // Row 0 of output is original row 1 (alpha 100 * 0.5 = 50); row 1 is original row 0 (200 * 0.5 = 100)
        Assert.Equal([40, 50, 60, 50, 10, 20, 30, 100], replaced);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TextureChannelPacker.ReplaceAlphaFromChannel(mainTex, alphaSrc, sourceChannel: 4));

        var wrongSize = new RgbaImage(2, 1, new byte[8]);
        Assert.Throws<ArgumentException>(() =>
            TextureChannelPacker.ReplaceAlphaFromChannel(mainTex, wrongSize, sourceChannel: 1));
    }

    [Fact]
    public void ComputeMeanAlpha_AndComputeEftSpecularFactor_HandleNormalAndEdgeInputs()
    {
        var img = new RgbaImage(2, 2,
        [
            0, 0, 0, 0,
            0, 0, 0, 128,
            0, 0, 0, 127,
            0, 0, 0, 255,
        ]);
        // (0 + 128 + 127 + 255) / (4 * 255) = 510 / 1020 = 0.5
        Assert.Equal(0.5f, TextureChannelPacker.ComputeMeanAlpha(img), precision: 5);

        Assert.Equal(0.5f * 0.8f * 0.5f * 1.1f, TextureChannelPacker.ComputeEftSpecularFactor(0.5f, 0.8f, 1.1f), precision: 5);
        Assert.Equal(1.0f, TextureChannelPacker.ComputeEftSpecularFactor(1.0f, 5.0f, 2.0f), precision: 5);
        Assert.Equal(0.0f, TextureChannelPacker.ComputeEftSpecularFactor(0.5f, -1.0f, 1.1f), precision: 5);
        Assert.Equal(0.55f, TextureChannelPacker.ComputeEftSpecularFactor(float.NaN, float.PositiveInfinity, 0f), precision: 5);
    }

    [Fact]
    public void PackFromEftSMap_WithNullSpecMap_Produces1x1UniformGgxRoughness()
    {
        byte[] packed = TextureChannelPacker.PackFromEftSMap(specMap: null, specularness: 1.0f, flipVertical: true);

        Assert.Equal(4, packed.Length);
        Assert.Equal((byte)255, packed[0]);
        byte expectedRoughness = (byte)MathF.Round(TextureChannelPacker.BlinnPhongToGgxRoughness(128f) * 255f, MidpointRounding.AwayFromZero);
        Assert.Equal(expectedRoughness, packed[1]);
        Assert.Equal((byte)0, packed[2]);
        Assert.Equal((byte)255, packed[3]);
    }

    [Fact]
    public void ApplyBaseTint_WithNullTintMask_MultipliesLinearBaseAndTintAndPreservesAlpha()
    {
        var mainTex = new RgbaImage(1, 1, [255, 255, 255, 142]);
        byte[] tinted = TextureChannelPacker.ApplyBaseTint(
            mainTex,
            tintMask: null,
            colorLinear: new Vector3(1f, 0.5f, 1f),
            baseTintLinear: new Vector3(0.5f, 0.5f, 0f),
            stripAlpha: false,
            flipVertical: false);

        // Linear (0.5, 0.25, 0.0) -> sRGB (~188, ~137, 0), alpha preserved (142)
        Assert.InRange(tinted[0], 186, 190);
        Assert.InRange(tinted[1], 135, 139);
        Assert.Equal((byte)0, tinted[2]);
        Assert.Equal((byte)142, tinted[3]);
    }

    [Fact]
    public void UnpackNormalMap_UnityAgOrRg_HandlesDxt5nmBc7SwizzleBc5AndStandardRgb()
    {
        // 4x1 row testing all four Unity normal encodings under a single UnpackNormalmapRGorAG formula:
        // [0] DXT5nm:      R=255, G=128, B=128, A=204 -> x=0.6 (204), y=0 (128), z~0.8 (~230)
        // [1] BC7-swizzle: R=254, G=51,  B=51,  A=128 -> x~0 (127),   y=-0.6 (51), z~0.8 (~230)
        // [2] BC5:         R=204, G=128, B=0,   A=255 -> x=0.6 (204), y=0 (128), z~0.8 (~230)
        // [3] Std RGB:     R=128, G=128, B=255, A=255 -> x~0 (128),   y=0 (128), z=1.0 (255)
        byte[] src =
        [
            255, 128, 128, 204,
            254, 51,  51,  128,
            204, 128, 0,   255,
            128, 128, 255, 255,
        ];

        byte[] unpacked = TextureChannelPacker.UnpackNormalMap(
            new RgbaImage(4, 1, src),
            NormalMapEncoding.UnityAgOrRg,
            flipVertical: false);

        Assert.Equal(204, unpacked[0]);
        Assert.Equal(128, unpacked[1]);
        Assert.InRange(unpacked[2], 228, 232);
        Assert.Equal(255, unpacked[3]);

        Assert.InRange(unpacked[4], 126, 129);
        Assert.Equal(51, unpacked[5]);
        Assert.InRange(unpacked[6], 228, 232);
        Assert.Equal(255, unpacked[7]);

        Assert.Equal(204, unpacked[8]);
        Assert.Equal(128, unpacked[9]);
        Assert.InRange(unpacked[10], 228, 232);
        Assert.Equal(255, unpacked[11]);

        Assert.Equal(128, unpacked[12]);
        Assert.Equal(128, unpacked[13]);
        Assert.Equal(255, unpacked[14]);
        Assert.Equal(255, unpacked[15]);
    }

    [Fact]
    public void BlinnPhongToGgxRoughness_AndPackFromEftSMap_MatchExactClosedFormMath()
    {
        // Closed-form Walter/Lagarde: r = (2 / (n + 2))^(1/4)
        Assert.Equal(1.0f, TextureChannelPacker.BlinnPhongToGgxRoughness(0f), precision: 4);
        Assert.Equal(MathF.Pow(2f / 130f, 0.25f), TextureChannelPacker.BlinnPhongToGgxRoughness(128f), precision: 4);
        Assert.Equal(MathF.Pow(2f / 12f, 0.25f), TextureChannelPacker.BlinnPhongToGgxRoughness(10f), precision: 4);

        // 2x1 _SpecMap: pixel 0 has R=0 (gloss=0 -> n=0 -> r=1.0 -> 255), pixel 1 has R=128 (~0.502), _Specularness=1.0 -> n=64.25 -> r~0.417 (~106)
        var specMap = new RgbaImage(2, 1, [0, 255, 0, 255, 128, 255, 0, 255]);
        byte[] packed = TextureChannelPacker.PackFromEftSMap(specMap, specularness: 1.0f, flipVertical: false);

        Assert.Equal(255, packed[0]);
        Assert.Equal(255, packed[1]); // roughness = 1.0
        Assert.Equal(0, packed[2]);   // dielectric metallic = 0
        Assert.Equal(255, packed[3]);

        float expectedR1 = MathF.Pow(2f / ((128f / 255f) * 128f + 2f), 0.25f);
        byte expectedByte1 = (byte)MathF.Round(expectedR1 * 255f);
        Assert.InRange(packed[5], expectedByte1 - 1, expectedByte1 + 1);
        Assert.Equal(0, packed[6]); // dielectric
    }

    [Fact]
    public void PackFromEftDepthZwrite_AndApplyBaseTint_MatchCompiledEftShaders()
    {
        // Transparent/DepthZwriteDithered: roughness = clamp(1 - _SpecTex.a * _Glossness, minRoughness, 1)
        var specTex = new RgbaImage(2, 1, [0, 0, 0, 204, 0, 0, 0, 51]); // A=0.8, A=0.2
        byte[] packed = TextureChannelPacker.PackFromEftDepthZwrite(specTex, glossness: 1.5f, minRoughness: 0.05f, flipVertical: false);
        Assert.InRange(packed[1], 12, 14);   // clamp(1 - 1.2, 0.05, 1) = 0.05 -> 13
        Assert.Equal(0, packed[2]);
        Assert.InRange(packed[5], 177, 180); // 1 - 0.3 = 0.7 -> 179

        // _BaseTintColor + _TintMask: lerp(_MainTex * _Color, _BaseTintColor, _TintMask)
        var mainTex = new RgbaImage(2, 1, [200, 100, 50, 180, 200, 100, 50, 180]);
        var tintMask = new RgbaImage(2, 1, [0, 0, 0, 255, 255, 255, 255, 255]);
        byte[] tinted = TextureChannelPacker.ApplyBaseTint(
            mainTex,
            tintMask,
            colorLinear: Vector3.One,
            baseTintLinear: new Vector3(0.5f, 0.25f, 0.0f),
            stripAlpha: true,
            flipVertical: false);

        // Pixel 0 (mask=0): unchanged mainTex RGB, stripped alpha=255
        Assert.InRange(tinted[0], 199, 201);
        Assert.InRange(tinted[1], 99, 101);
        Assert.InRange(tinted[2], 49, 51);
        Assert.Equal(255, tinted[3]);
        // Pixel 1 (mask=1): equals sRGB(0.5, 0.25, 0.0) -> (~188, ~137, 0)
        Assert.InRange(tinted[4], 186, 190);
        Assert.InRange(tinted[5], 135, 139);
        Assert.Equal(0, tinted[6]);
        Assert.Equal(255, tinted[7]);
    }

    [Fact]
    public void EncodePngRgb24FromRgba_AndRgba8Optimized_AchieveZeroMaxAbsDiffAndSmallerPayloads()
    {
        // Build a 128x128 gradient + detail synthetic texture similar to weapon/normal maps
        const int width = 128;
        const int height = 128;
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                rgba[o + 0] = (byte)((x * 2 + y / 2) & 0xFF);
                rgba[o + 1] = (byte)((y * 2 + ((x * y) >> 6)) & 0xFF);
                rgba[o + 2] = (byte)(200 + ((x ^ y) & 0x1F));
                rgba[o + 3] = 255;
            }
        }

        byte[] rgb24Png = TextureChannelPacker.EncodePngRgb24FromRgba(rgba, width, height);

        // Verify RGB24 color type == 2 and exact lossless pixel round-trip (max_abs_diff == 0)
        (int w24, int h24, byte ct24, byte[] decodedRgb24) = DecodePngToRgba(rgb24Png);
        Assert.Equal(width, w24);
        Assert.Equal(height, h24);
        Assert.Equal((byte)2, ct24);
        Assert.Equal(rgba, decodedRgb24);

        // Verify RGBA8Optimized color type == 6 and exact lossless pixel round-trip (max_abs_diff == 0)
        rgba[3] = 42;
        rgba[width * 4 + 7] = 173;
        byte[] optRgbaPng = TextureChannelPacker.EncodePngRgba8Optimized(rgba, width, height);
        (int wOpt, int hOpt, byte ctOpt, byte[] decodedOpt) = DecodePngToRgba(optRgbaPng);
        Assert.Equal(width, wOpt);
        Assert.Equal(height, hOpt);
        Assert.Equal((byte)6, ctOpt);
        Assert.Equal(rgba, decodedOpt);

        // Verify substantial lossless compression relative to raw RGB24 bytes
        int rawRgb24Bytes = width * height * 3;
        Assert.True(
            rgb24Png.Length < rawRgb24Bytes * 0.25,
            $"Expected RGB24 adaptive PNG ({rgb24Png.Length} B) to be < 25% of raw RGB24 ({rawRgb24Bytes} B).");
    }

    [Theory]
    [InlineData(1, 1, PngCompressionMode.Fast, false)]
    [InlineData(1, 1, PngCompressionMode.Fast, true)]
    [InlineData(1, 1, PngCompressionMode.Compact, false)]
    [InlineData(1, 1, PngCompressionMode.Compact, true)]
    [InlineData(3, 5, PngCompressionMode.Fast, false)]
    [InlineData(3, 5, PngCompressionMode.Fast, true)]
    [InlineData(3, 5, PngCompressionMode.Compact, false)]
    [InlineData(3, 5, PngCompressionMode.Compact, true)]
    [InlineData(17, 13, PngCompressionMode.Fast, true)]
    [InlineData(17, 13, PngCompressionMode.Compact, true)]
    [InlineData(128, 128, PngCompressionMode.Fast, true)]
    [InlineData(128, 128, PngCompressionMode.Compact, true)]
    public void EncodePng_FastAndCompactModes_RoundTripLosslesslyWithAndWithoutFlip(
        int width,
        int height,
        PngCompressionMode mode,
        bool flipVertical)
    {
        var rgba = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int o = (y * width + x) * 4;
                rgba[o + 0] = (byte)((x * 37 + y * 13 + 7) & 0xFF);
                rgba[o + 1] = (byte)((x * 11 + y * 29 + 53) & 0xFF);
                rgba[o + 2] = (byte)(((x ^ y) * 19 + 101) & 0xFF);
                rgba[o + 3] = (byte)((x * 7 + y * 41 + 17) & 0xFF);
            }
        }

        byte[] expectedRgba = flipVertical
            ? TextureChannelPacker.FlipRowsVertical(rgba, width, height)
            : rgba;

        var expectedRgb24AsRgba = new byte[expectedRgba.Length];
        expectedRgba.CopyTo(expectedRgb24AsRgba, 0);
        for (int i = 3; i < expectedRgb24AsRgba.Length; i += 4)
        {
            expectedRgb24AsRgba[i] = 255;
        }

        byte[] rgb24Png = TextureChannelPacker.EncodePngRgb24FromRgba(rgba, width, height, mode, flipVertical);
        (int w24, int h24, byte ct24, byte[] decoded24) = DecodePngToRgba(rgb24Png);
        Assert.Equal(width, w24);
        Assert.Equal(height, h24);
        Assert.Equal((byte)2, ct24);
        Assert.Equal(expectedRgb24AsRgba, decoded24);

        byte[] rgbaPng = TextureChannelPacker.EncodePngRgba8Optimized(rgba, width, height, mode, flipVertical);
        (int w32, int h32, byte ct32, byte[] decoded32) = DecodePngToRgba(rgbaPng);
        Assert.Equal(width, w32);
        Assert.Equal(height, h32);
        Assert.Equal((byte)6, ct32);
        Assert.Equal(expectedRgba, decoded32);
    }

    [Fact]
    public void EncodePng_InvalidCompressionMode_ThrowsArgumentOutOfRange()
    {
        byte[] px = [10, 20, 30, 255];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TextureChannelPacker.EncodePngRgb24FromRgba(px, 1, 1, (PngCompressionMode)99));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TextureChannelPacker.EncodePngRgba8Optimized(px, 1, 1, (PngCompressionMode)99));
    }

    [Fact]
    public void LutOptimizedPackers_MatchAnalyticalFormulasAcrossAll256Values()
    {
        var pixels = new byte[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            pixels[i * 4 + 0] = (byte)i;
            pixels[i * 4 + 1] = (byte)(255 - i);
            pixels[i * 4 + 2] = (byte)((i * 3) & 0xFF);
            pixels[i * 4 + 3] = (byte)i;
        }

        var img = new RgbaImage(256, 1, pixels);

        const float spec = 1.15f;
        byte[] smap = TextureChannelPacker.PackFromEftSMap(img, specularness: spec, flipVertical: false);
        for (int i = 0; i < 256; i++)
        {
            float expectedR = TextureChannelPacker.BlinnPhongToGgxRoughness((i / 255f) * spec * 128f);
            byte expectedByte = (byte)MathF.Round(Math.Clamp(expectedR, 0f, 1f) * 255f, MidpointRounding.AwayFromZero);
            Assert.Equal(expectedByte, smap[i * 4 + 1]);
            Assert.Equal((byte)0, smap[i * 4 + 2]);
        }

        const float gloss = 1.25f;
        byte[] dzw = TextureChannelPacker.PackFromEftDepthZwrite(img, glossness: gloss, minRoughness: 0.05f, flipVertical: false);
        for (int i = 0; i < 256; i++)
        {
            float expectedR = Math.Clamp(1f - (i / 255f) * gloss, 0.05f, 1f);
            byte expectedByte = (byte)MathF.Round(expectedR * 255f, MidpointRounding.AwayFromZero);
            Assert.Equal(expectedByte, dzw[i * 4 + 1]);
        }

        const float glossScale = 0.85f;
        byte[] mg = TextureChannelPacker.PackFromMetallicGlossMap(img, glossScale: glossScale, flipVertical: false);
        for (int i = 0; i < 256; i++)
        {
            float expectedR = 1f - Math.Clamp((i / 255f) * glossScale, 0f, 1f);
            byte expectedByte = (byte)MathF.Round(expectedR * 255f, MidpointRounding.AwayFromZero);
            Assert.Equal(expectedByte, mg[i * 4 + 1]);
            Assert.Equal((byte)i, mg[i * 4 + 2]);
        }

        // Identity tint with LUT sRGB round-trip must return exact input RGB across all 256 values
        byte[] identityTinted = TextureChannelPacker.ApplyBaseTint(
            img,
            tintMask: null,
            colorLinear: Vector3.One,
            baseTintLinear: Vector3.One,
            stripAlpha: false,
            flipVertical: false);
        for (int i = 0; i < 256; i++)
        {
            Assert.Equal(pixels[i * 4 + 0], identityTinted[i * 4 + 0]);
            Assert.Equal(pixels[i * 4 + 1], identityTinted[i * 4 + 1]);
            Assert.Equal(pixels[i * 4 + 2], identityTinted[i * 4 + 2]);
            Assert.Equal(pixels[i * 4 + 3], identityTinted[i * 4 + 3]);
        }
    }

    private static (int Width, int Height, byte ColorType, byte[] Rgba) DecodePngToRgba(byte[] png)
    {
        byte[] signature = [137, 80, 78, 71, 13, 10, 26, 10];
        Assert.Equal(signature, png[..8]);

        int offset = 8;
        int width = 0;
        int height = 0;
        byte colorType = 0;
        bool sawIhdr = false;
        bool sawIend = false;
        using var idat = new MemoryStream();
        while (offset < png.Length)
        {
            uint len = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset, 4));
            string type = System.Text.Encoding.ASCII.GetString(png, offset + 4, 4);
            var data = png.AsSpan(offset + 8, (int)len);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + (int)len, 4));
            Assert.Equal(ComputeCrc32(png.AsSpan(offset + 4, 4 + (int)len)), storedCrc);
            if (type == "IHDR")
            {
                sawIhdr = true;
                Assert.Equal(13u, len);
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
                Assert.Equal((byte)8, data[8]);
                colorType = data[9];
            }
            else if (type == "IDAT")
            {
                idat.Write(data);
            }
            else if (type == "IEND")
            {
                sawIend = true;
            }
            offset += 12 + (int)len;
        }

        Assert.True(sawIhdr);
        Assert.True(sawIend);

        int bpp = colorType == 2 ? 3 : colorType == 6 ? 4 : throw new InvalidDataException($"Unexpected color type {colorType}");
        int rowBytes = width * bpp;
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var rawMs = new MemoryStream();
        zlib.CopyTo(rawMs);
        byte[] raw = rawMs.ToArray();
        Assert.Equal(height * (1 + rowBytes), raw.Length);

        var recon = new byte[height * rowBytes];
        for (int y = 0; y < height; y++)
        {
            byte filter = raw[y * (1 + rowBytes)];
            int srcRow = y * (1 + rowBytes) + 1;
            int dstRow = y * rowBytes;
            for (int x = 0; x < rowBytes; x++)
            {
                byte cur = raw[srcRow + x];
                byte a = x >= bpp ? recon[dstRow + x - bpp] : (byte)0;
                byte b = y > 0 ? recon[dstRow - rowBytes + x] : (byte)0;
                byte c = (x >= bpp && y > 0) ? recon[dstRow - rowBytes + x - bpp] : (byte)0;
                recon[dstRow + x] = filter switch
                {
                    0 => cur,
                    1 => (byte)(cur + a),
                    2 => (byte)(cur + b),
                    3 => (byte)(cur + ((a + b) >> 1)),
                    4 => (byte)(cur + PaethPredictor(a, b, c)),
                    _ => throw new InvalidDataException($"Unsupported PNG filter {filter}"),
                };
            }
        }

        if (bpp == 4) return (width, height, colorType, recon);
        var rgbaOut = new byte[width * height * 4];
        for (int i = 0; i < width * height; i++)
        {
            rgbaOut[i * 4 + 0] = recon[i * 3 + 0];
            rgbaOut[i * 4 + 1] = recon[i * 3 + 1];
            rgbaOut[i * 4 + 2] = recon[i * 3 + 2];
            rgbaOut[i * 4 + 3] = 255;
        }
        return (width, height, colorType, rgbaOut);
    }

    private static byte PaethPredictor(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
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
