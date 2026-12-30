namespace InspectExport.Core;

/// <summary>
/// Pure local-space geometry helper for placing a right-aligned UI button cleanly
/// to the left of all sibling buttons in the same parent container.
/// </summary>
public readonly record struct SiblingButtonBounds(
    float LocalX,
    float Width,
    float PivotX,
    float ScaleX,
    float AnchorMaxX);

public static class UiButtonPlacement
{
    /// <summary>
    /// Computes the local left edge X of a RectTransform in its parent's local coordinate space.
    /// </summary>
    public static float GetLocalLeftEdge(float localX, float width, float pivotX, float scaleX)
    {
        float effectiveWidth = MathF.Abs(width) * MathF.Abs(scaleX);
        return localX - effectiveWidth * pivotX;
    }

    /// <summary>
    /// Returns true if the sibling is anchored to the right half of its parent bar.
    /// </summary>
    public static bool IsRightClusterSibling(SiblingButtonBounds sibling) =>
        sibling.AnchorMaxX >= 0.5f;

    /// <summary>
    /// Computes the target localPosition.x for a button placed immediately to the left of
    /// the leftmost right-cluster sibling (including inactive siblings that may appear later),
    /// separated by <paramref name="gap"/> pixels.
    /// </summary>
    public static float ComputeLeftOfSiblingsLocalX(
        SiblingButtonBounds anchorSibling,
        IReadOnlyList<SiblingButtonBounds> otherSiblings,
        float selfWidth,
        float selfPivotX,
        float selfScaleX,
        float gap)
    {
        float minLeftEdge = GetLocalLeftEdge(
            anchorSibling.LocalX,
            anchorSibling.Width,
            anchorSibling.PivotX,
            anchorSibling.ScaleX);

        for (int i = 0; i < otherSiblings.Count; i++)
        {
            SiblingButtonBounds sibling = otherSiblings[i];
            if (!IsRightClusterSibling(sibling))
            {
                continue;
            }

            float leftEdge = GetLocalLeftEdge(sibling.LocalX, sibling.Width, sibling.PivotX, sibling.ScaleX);
            if (leftEdge < minLeftEdge)
            {
                minLeftEdge = leftEdge;
            }
        }

        float desiredRightEdge = minLeftEdge - gap;
        float effectiveSelfWidth = MathF.Abs(selfWidth) * MathF.Abs(selfScaleX);
        return desiredRightEdge - effectiveSelfWidth * (1f - selfPivotX);
    }
}
