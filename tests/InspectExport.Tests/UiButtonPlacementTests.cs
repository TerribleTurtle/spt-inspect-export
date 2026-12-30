using InspectExport.Core;
using Xunit;

namespace InspectExport.Tests;

public sealed class UiButtonPlacementTests
{
    private const float Tol = 1e-4f;

    [Fact]
    public void ComputeLeftOfSiblingsLocalX_PlacesImmediatelyLeftOfCloseButton_WhenNoOtherButtonsExist()
    {
        // Close button centered at x=320, width=24 -> spans [308, 332]
        var closeBtn = new SiblingButtonBounds(LocalX: 320f, Width: 24f, PivotX: 0.5f, ScaleX: 1f, AnchorMaxX: 1f);

        float localX = UiButtonPlacement.ComputeLeftOfSiblingsLocalX(
            anchorSibling: closeBtn,
            otherSiblings: [],
            selfWidth: 64f,
            selfPivotX: 0.5f,
            selfScaleX: 1f,
            gap: 4f);

        // Desired right edge = 308 - 4 = 304; center = 304 - 32 = 272 -> spans [240, 304]
        Assert.InRange(MathF.Abs(localX - 272f), 0f, Tol);
        Assert.True(localX + 32f <= 308f - 4f + Tol);
    }

    [Fact]
    public void ComputeLeftOfSiblingsLocalX_ClearsAllUiFixesButtonsIncludingInactiveRestore()
    {
        // Mirrors UIFixes AddInspectWindowButtonsPatch layout: Close, Right (-1), Left (-2), Restore (-3)
        float step = 24f + 3f;
        var closeBtn = new SiblingButtonBounds(320f, 24f, 0.5f, 1f, 1f);
        SiblingButtonBounds[] uiFixesButtons =
        [
            new(320f - 1f * step, 24f, 0.5f, 1f, 1f), // Right
            new(320f - 2f * step, 24f, 0.5f, 1f, 1f), // Left
            new(320f - 3f * step, 24f, 0.5f, 1f, 1f), // Restore (may be inactive initially)
        ];

        float localX = UiButtonPlacement.ComputeLeftOfSiblingsLocalX(
            anchorSibling: closeBtn,
            otherSiblings: uiFixesButtons,
            selfWidth: 64f,
            selfPivotX: 0.5f,
            selfScaleX: 1f,
            gap: 4f);

        // Restore left edge = (320 - 81) - 12 = 227; Export right edge = 223; center = 191
        float exportRightEdge = localX + 32f;
        Assert.InRange(MathF.Abs(localX - 191f), 0f, Tol);
        Assert.InRange(MathF.Abs(exportRightEdge - 223f), 0f, Tol);
    }

    [Fact]
    public void ComputeLeftOfSiblingsLocalX_IgnoresFarLeftClusterButtonsEvenInLeftPivotedParent()
    {
        var closeBtn = new SiblingButtonBounds(640f, 24f, 0.5f, 1f, 1f);
        SiblingButtonBounds[] siblings =
        [
            new(20f, 40f, 0.5f, 1f, 0f),   // Left-anchored button with positive localX in pivot.x==0 parent
            new(610f, 24f, 0.5f, 1f, 1f),  // Right-anchored button near close
        ];

        float localX = UiButtonPlacement.ComputeLeftOfSiblingsLocalX(
            anchorSibling: closeBtn,
            otherSiblings: siblings,
            selfWidth: 60f,
            selfPivotX: 1f,
            selfScaleX: 1f,
            gap: 4f);

        // Right-cluster min left edge is 610 - 12 = 598; with pivotX=1, localX == right edge == 594
        Assert.InRange(MathF.Abs(localX - 594f), 0f, Tol);
    }

    [Theory]
    [InlineData(0.0f, 1.0f)]
    [InlineData(0.5f, 1.0f)]
    [InlineData(1.0f, 1.0f)]
    [InlineData(0.5f, 0.8f)]
    public void ComputeLeftOfSiblingsLocalX_MaintainsExactRightEdgeAcrossPivotsAndScales(float pivotX, float scaleX)
    {
        var backBtn = new SiblingButtonBounds(LocalX: 400f, Width: 120f, PivotX: 1f, ScaleX: 1f, AnchorMaxX: 1f);
        // Back button left edge = 400 - 120 = 280; gap = 8 -> desired right edge = 272
        float selfWidth = 140f;
        float localX = UiButtonPlacement.ComputeLeftOfSiblingsLocalX(
            anchorSibling: backBtn,
            otherSiblings: [],
            selfWidth: selfWidth,
            selfPivotX: pivotX,
            selfScaleX: scaleX,
            gap: 8f);

        float actualRightEdge = localX + selfWidth * scaleX * (1f - pivotX);
        Assert.InRange(MathF.Abs(actualRightEdge - 272f), 0f, Tol);
    }
}
