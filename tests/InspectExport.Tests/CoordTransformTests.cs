using System.Numerics;
using InspectExport.Core;
using Xunit;

namespace InspectExport.Tests;

public sealed class CoordTransformTests
{
    private const float Tolerance = 1e-5f;

    [Fact]
    public void MirrorPosition_NegatesOnlyX()
    {
        var input = new Vector3(1.25f, -2.5f, 3.75f);
        var actual = CoordTransform.MirrorPosition(input);

        Assert.Equal(new Vector3(-1.25f, -2.5f, 3.75f), actual);
    }

    [Fact]
    public void MirrorNormal_NegatesOnlyX_AndPreservesUnitLength()
    {
        var input = Vector3.Normalize(new Vector3(0.4f, -0.7f, 0.59f));
        var actual = CoordTransform.MirrorNormal(input);

        Assert.InRange(MathF.Abs(actual.X + input.X), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Y - input.Y), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Z - input.Z), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Length() - 1f), 0f, Tolerance);
    }

    [Fact]
    public void FlipUv_ComputesOneMinusV()
    {
        var actual = CoordTransform.FlipUv(new Vector2(0.25f, 0.8f));

        Assert.InRange(MathF.Abs(actual.X - 0.25f), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Y - 0.2f), 0f, Tolerance);
    }

    [Fact]
    public void MirrorRotation_NegatesYAndZComponents()
    {
        var q = Quaternion.Normalize(new Quaternion(0.15f, -0.35f, 0.55f, 0.74f));
        var actual = CoordTransform.MirrorRotation(q);

        Assert.InRange(MathF.Abs(actual.X - q.X), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Y + q.Y), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.Z + q.Z), 0f, Tolerance);
        Assert.InRange(MathF.Abs(actual.W - q.W), 0f, Tolerance);
    }

    [Fact]
    public void FlipWindingInPlace_SwapsSecondAndThirdVertexOfEachTriangle()
    {
        int[] indices = [0, 1, 2, 3, 4, 5];
        CoordTransform.FlipWindingInPlace(indices);

        Assert.Equal([0, 2, 1, 3, 5, 4], indices);
    }

    [Fact]
    public void FlipWindingInPlace_ThrowsWhenNotMultipleOfThree()
    {
        int[] bad = [0, 1, 2, 3];
        Assert.Throws<ArgumentException>(() => CoordTransform.FlipWindingInPlace(bad));
    }

    [Fact]
    public void SimilarityTransform_PreservesThreeLevelHierarchyWithNonUniformScale()
    {
        var parentUnity = new LocalTransform(
            new Vector3(0.45f, -0.12f, 1.3f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.6f, -0.4f, 0.25f)),
            new Vector3(1.2f, 0.85f, 1.5f));

        var childUnity = new LocalTransform(
            new Vector3(-0.3f, 0.22f, 0.71f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(-1.1f, 0.35f, -0.7f)),
            new Vector3(0.9f, 1.15f, 0.75f));

        var grandChildUnity = new LocalTransform(
            new Vector3(0.18f, 0.09f, -0.44f),
            Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(0.95f, 0.8f, -0.2f)),
            new Vector3(1.05f, 0.95f, 1.3f));

        // Row-vector composition in System.Numerics: M_world = M_grandChild * M_child * M_parent
        Matrix4x4 mParentU = CoordTransform.ComposeMatrix(parentUnity);
        Matrix4x4 mChildU = CoordTransform.ComposeMatrix(childUnity);
        Matrix4x4 mGrandU = CoordTransform.ComposeMatrix(grandChildUnity);
        Matrix4x4 mWorldU = mGrandU * mChildU * mParentU;

        Matrix4x4 mParentG = CoordTransform.ComposeMatrix(CoordTransform.MirrorTransform(parentUnity));
        Matrix4x4 mChildG = CoordTransform.ComposeMatrix(CoordTransform.MirrorTransform(childUnity));
        Matrix4x4 mGrandG = CoordTransform.ComposeMatrix(CoordTransform.MirrorTransform(grandChildUnity));
        Matrix4x4 mWorldG = mGrandG * mChildG * mParentG;

        Matrix4x4 expectedWorldG = CoordTransform.MirrorMatrix(mWorldU);
        AssertMatricesClose(expectedWorldG, mWorldG, Tolerance);

        // Verify an arbitrary local point transforms identically under S * (M_u * p_u) == M_g * (S * p_u)
        var localPointU = new Vector3(0.37f, -0.81f, 0.52f);
        Vector3 worldPointU = Vector3.Transform(localPointU, mWorldU);
        Vector3 expectedWorldPointG = CoordTransform.MirrorPosition(worldPointU);
        Vector3 actualWorldPointG = Vector3.Transform(CoordTransform.MirrorPosition(localPointU), mWorldG);

        AssertVectorsClose(expectedWorldPointG, actualWorldPointG, Tolerance);
    }

    [Fact]
    public void MirrorPositionAndWindingFlip_PreservesOutwardFaceNormal()
    {
        // Unity left-handed clockwise front-face triangle on XY plane facing -Z:
        // p0=(0,0,0), p1=(0,1,0), p2=(1,0,0)
        // Unity LH cross (clockwise = front): (p2-p0) x (p1-p0) or in RH cross (p1-p0) x (p2-p0) = (0,0,-1)
        // Let's verify exact cross-product relation:
        // For any S = diag(-1,1,1): (S*a) x (S*b) = -S*(a x b).
        // Swapping (p1, p2) negates the cross product again: (S*(p2-p0)) x (S*(p1-p0)) = S*((p1-p0) x (p2-p0)).
        var p0 = new Vector3(0.1f, 0.2f, 0.3f);
        var p1 = new Vector3(0.6f, 0.9f, 0.1f);
        var p2 = new Vector3(1.1f, 0.4f, 0.8f);

        Vector3 rhCrossBefore = Vector3.Cross(p1 - p0, p2 - p0);

        Vector3 mp0 = CoordTransform.MirrorPosition(p0);
        Vector3 mp1 = CoordTransform.MirrorPosition(p1);
        Vector3 mp2 = CoordTransform.MirrorPosition(p2);
        var (i0, i1, i2) = CoordTransform.FlipTriangleWinding(0, 1, 2);
        Vector3[] mirrored = [mp0, mp1, mp2];

        Vector3 rhCrossAfter = Vector3.Cross(mirrored[i1] - mirrored[i0], mirrored[i2] - mirrored[i0]);
        Vector3 expected = CoordTransform.MirrorNormal(rhCrossBefore);

        AssertVectorsClose(expected, rhCrossAfter, Tolerance);
    }

    private static void AssertVectorsClose(Vector3 expected, Vector3 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
    }

    private static void AssertMatricesClose(Matrix4x4 expected, Matrix4x4 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.M11 - actual.M11), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M12 - actual.M12), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M13 - actual.M13), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M14 - actual.M14), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M21 - actual.M21), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M22 - actual.M22), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M23 - actual.M23), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M24 - actual.M24), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M31 - actual.M31), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M32 - actual.M32), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M33 - actual.M33), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M34 - actual.M34), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M41 - actual.M41), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M42 - actual.M42), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M43 - actual.M43), 0f, tol);
        Assert.InRange(MathF.Abs(expected.M44 - actual.M44), 0f, tol);
    }
}
