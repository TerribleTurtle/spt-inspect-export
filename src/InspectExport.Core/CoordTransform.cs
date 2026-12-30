using System.Numerics;

namespace InspectExport.Core;

/// <summary>
/// Local translation, rotation, and scale transform.
/// </summary>
public readonly record struct LocalTransform(Vector3 Translation, Quaternion Rotation, Vector3 Scale)
{
    public static readonly LocalTransform Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
}

/// <summary>
/// Converts geometry and transform hierarchies between Unity's left-handed Y-up space
/// and glTF 2.0's right-handed Y-up space using the exact mirror-X similarity transform S = diag(-1, 1, 1).
/// </summary>
public static class CoordTransform
{
    private static readonly Matrix4x4 MirrorXMatrix = Matrix4x4.CreateScale(-1f, 1f, 1f);

    public static Vector3 MirrorPosition(Vector3 p) => new(-p.X, p.Y, p.Z);

    public static Vector3 MirrorNormal(Vector3 n) => new(-n.X, n.Y, n.Z);

    public static Vector2 FlipUv(Vector2 uv) => new(uv.X, 1f - uv.Y);

    public static Quaternion MirrorRotation(Quaternion q) => new(q.X, -q.Y, -q.Z, q.W);

    public static LocalTransform MirrorTransform(LocalTransform unityTransform)
    {
        return new LocalTransform(
            MirrorPosition(unityTransform.Translation),
            MirrorRotation(NormalizeSafe(unityTransform.Rotation)),
            unityTransform.Scale);
    }

    public static (int I0, int I1, int I2) FlipTriangleWinding(int i0, int i1, int i2) => (i0, i2, i1);

    public static void FlipWindingInPlace(Span<int> indices)
    {
        if (indices.Length % 3 != 0)
        {
            throw new ArgumentException(
                $"Triangle index buffer length ({indices.Length}) must be a multiple of 3.",
                nameof(indices));
        }

        for (int i = 0; i < indices.Length; i += 3)
        {
            (indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
        }
    }

    /// <summary>
    /// Composes a row-vector TRS matrix (Scale * Rotation * Translation) matching System.Numerics.Matrix4x4.
    /// </summary>
    public static Matrix4x4 ComposeMatrix(LocalTransform transform)
    {
        Quaternion normalized = NormalizeSafe(transform.Rotation);
        return Matrix4x4.CreateScale(transform.Scale)
            * Matrix4x4.CreateFromQuaternion(normalized)
            * Matrix4x4.CreateTranslation(transform.Translation);
    }

    /// <summary>
    /// Applies the exact similarity transform S * M * S where S = diag(-1, 1, 1).
    /// </summary>
    public static Matrix4x4 MirrorMatrix(Matrix4x4 matrix) => MirrorXMatrix * matrix * MirrorXMatrix;

    public static Quaternion NormalizeSafe(Quaternion q)
    {
        float lenSq = q.LengthSquared();
        return lenSq > 1e-12f ? Quaternion.Normalize(q) : Quaternion.Identity;
    }
}
