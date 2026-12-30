using System.Numerics;
using SharpGLTF.Schema2;
using Xunit;

namespace InspectExport.Tests;

internal static class TestHelpers
{
    public static float MaxMatrixElementDiff(Matrix4x4 a, Matrix4x4 b)
    {
        float max = 0f;
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                float d = MathF.Abs(a[r, c] - b[r, c]);
                if (d > max)
                {
                    max = d;
                }
            }
        }
        return max;
    }

    public static void AssertPairwiseSocketInvariance(
        ModelRoot rawModel,
        ModelRoot readyModel,
        string[] sockets,
        float tolerance = 1e-6f)
    {
        Dictionary<string, Matrix4x4> rawWorld = sockets.ToDictionary(
            s => s,
            s => rawModel.LogicalNodes.Single(n => n.Name == s).WorldMatrix);
        Dictionary<string, Matrix4x4> readyWorld = sockets.ToDictionary(
            s => s,
            s => readyModel.LogicalNodes.Single(n => n.Name == s).WorldMatrix);

        foreach (string a in sockets)
        {
            Assert.True(Matrix4x4.Invert(rawWorld[a], out Matrix4x4 rawInvA));
            Assert.True(Matrix4x4.Invert(readyWorld[a], out Matrix4x4 readyInvA));
            foreach (string b in sockets)
            {
                // Row-vector relative transform from A to B: M_B * inv(M_A)
                Matrix4x4 relRaw = rawWorld[b] * rawInvA;
                Matrix4x4 relReady = readyWorld[b] * readyInvA;
                float diff = MaxMatrixElementDiff(relRaw, relReady);
                Assert.True(
                    diff <= tolerance,
                    $"Pairwise mod_* relative transform drift ({a} -> {b}) = {diff:E3} > {tolerance:E1}");
            }
        }
    }
}
