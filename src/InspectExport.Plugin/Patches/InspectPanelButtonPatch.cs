using System.Reflection;
using EFT.UI;
using EFT.UI.WeaponModding;
using HarmonyLib;
using InspectExport.Core;
using SPTushonka.Reflection.Patching;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace InspectExport.Plugin.Patches;

/// <summary>
/// Adds an "EXPORT" button to the Inspect window (ItemSpecificationPanel) caption bar,
/// positioned dynamically to the left of all right-side sibling buttons (including UIFixes buttons).
/// </summary>
internal sealed class InspectPanelButtonPatch : ModulePatch
{
    private const string ButtonName = "InspectExport_ExportButton";
    private const float ButtonWidth = 64f;
    private const float ButtonGap = 4f;

    private static bool _loggedMissingCaptionWarning;

    protected override MethodBase GetTargetMethod() =>
        AccessTools.DeclaredMethod(typeof(ItemSpecificationPanel), nameof(ItemSpecificationPanel.Show))
        ?? throw new MissingMethodException(typeof(ItemSpecificationPanel).FullName, nameof(ItemSpecificationPanel.Show));

    [PatchPostfix]
    private static void Postfix(ItemSpecificationPanel __instance)
    {
        try
        {
            if (__instance == null)
            {
                return;
            }

            Transform? captionPanel = __instance.transform.Find("Inner/Caption Panel");
            Transform? closeTransform = captionPanel != null ? captionPanel.Find("Close Button") : null;
            Button? closeButton = closeTransform != null ? closeTransform.GetComponent<Button>() : null;
            if (captionPanel == null || closeButton == null)
            {
                if (!_loggedMissingCaptionWarning)
                {
                    _loggedMissingCaptionWarning = true;
                    Plugin.Logger.LogWarning(
                        "[InspectExport] Could not locate Inner/Caption Panel/Close Button on ItemSpecificationPanel; hotkey export remains available.");
                }
                return;
            }

            EnsureExportButton(__instance, captionPanel, closeButton);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[InspectExport] InspectPanelButtonPatch failed: {ex}");
        }
    }

    private static void EnsureExportButton(ItemSpecificationPanel panel, Transform captionPanel, Button closeButton)
    {
        RectTransform? closeRect = closeButton.GetComponent<RectTransform>();
        if (closeRect == null)
        {
            return;
        }

        Transform? existing = captionPanel.Find(ButtonName);
        Button? exportButton = existing != null ? existing.GetComponent<Button>() : null;
        if (exportButton == null)
        {
            exportButton = CreateCaptionExportButton(panel, captionPanel, closeButton, closeRect);
        }

        if (exportButton.onClick.GetPersistentEventCount() > 0)
        {
            exportButton.onClick = new Button.ButtonClickedEvent();
        }
        else
        {
            exportButton.onClick.RemoveAllListeners();
        }

        exportButton.onClick.AddListener((UnityAction)(() => HandleExportClick(panel)));
        exportButton.gameObject.SetActive(true);

        CaptionButtonRepositioner repositioner =
            exportButton.gameObject.GetComponent<CaptionButtonRepositioner>()
            ?? exportButton.gameObject.AddComponent<CaptionButtonRepositioner>();
        repositioner.Configure(captionPanel, closeRect, ButtonGap);
    }

    private static Button CreateCaptionExportButton(
        ItemSpecificationPanel panel,
        Transform captionPanel,
        Button closeButton,
        RectTransform closeRect)
    {
        Button exportButton = UnityEngine.Object.Instantiate(closeButton, captionPanel, false);
        exportButton.name = ButtonName;
        exportButton.navigation = new Navigation { mode = Navigation.Mode.None };
        if (exportButton.transition == Selectable.Transition.SpriteSwap)
        {
            exportButton.transition = Selectable.Transition.ColorTint;
        }

        for (int i = exportButton.transform.childCount - 1; i >= 0; i--)
        {
            GameObject child = exportButton.transform.GetChild(i).gameObject;
            child.SetActive(false);
            UnityEngine.Object.Destroy(child);
        }

        Image? background = exportButton.GetComponent<Image>();
        if (background != null)
        {
            Sprite? neutralSprite = TryGetNeutralButtonSprite(panel);
            if (neutralSprite != null)
            {
                background.sprite = neutralSprite;
            }
            else
            {
                background.sprite = null;
                background.color = new Color(0.14f, 0.14f, 0.14f, 0.85f);
            }
        }

        RectTransform? exportRect = exportButton.GetComponent<RectTransform>();
        if (exportRect != null)
        {
            exportRect.anchorMin = closeRect.anchorMin;
            exportRect.anchorMax = closeRect.anchorMax;
            exportRect.pivot = closeRect.pivot;
            exportRect.localScale = closeRect.localScale;
            exportRect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, ButtonWidth);
        }

        CreateLabel(exportButton.transform, captionPanel);
        return exportButton;
    }

    private static void CreateLabel(Transform buttonTransform, Transform captionPanel)
    {
        var labelObj = new GameObject("Label");
        labelObj.transform.SetParent(buttonTransform, false);

        RectTransform labelRect = labelObj.AddComponent<RectTransform>();
        labelRect.anchorMin = Vector2.zero;
        labelRect.anchorMax = Vector2.one;
        labelRect.offsetMin = new Vector2(4f, 0f);
        labelRect.offsetMax = new Vector2(-4f, 0f);

        TextMeshProUGUI label = labelObj.AddComponent<TextMeshProUGUI>();
        TextMeshProUGUI? referenceText = captionPanel.GetComponentInChildren<TextMeshProUGUI>();
        if (referenceText != null && referenceText.font != null)
        {
            label.font = referenceText.font;
            if (referenceText.fontSharedMaterial != null)
            {
                label.fontSharedMaterial = referenceText.fontSharedMaterial;
            }
        }

        label.text = "EXPORT";
        label.fontSize = 11f;
        label.fontStyle = FontStyles.Bold;
        label.alignment = TextAlignmentOptions.Center;
        label.color = new Color(0.91f, 0.90f, 0.84f, 1f);
        label.enableWordWrapping = false;
        label.overflowMode = TextOverflowModes.Overflow;
        label.raycastTarget = false;
    }

    private static Sprite? TryGetNeutralButtonSprite(ItemSpecificationPanel panel)
    {
        ItemUiContext? uiContext = panel._itemUiContext;
        if (uiContext == null || uiContext._gridWindowTemplate == null)
        {
            return null;
        }

        var sortPanel = uiContext._gridWindowTemplate._sortPanel;
        if (sortPanel == null || sortPanel._button == null || sortPanel._button.image == null)
        {
            return null;
        }

        return sortPanel._button.image.sprite;
    }

    private static void HandleExportClick(ItemSpecificationPanel panel)
    {
        try
        {
            WeaponPreview? preview = panel != null ? panel._weaponPreview : null;
            Plugin.Coordinator.TryExportPreview(preview);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[InspectExport] Inspect export button click failed: {ex}");
        }
    }
}

/// <summary>
/// Keeps an injected UI button positioned cleanly to the left of sibling buttons in its parent bar,
/// adapting automatically when other mods (such as UIFixes) add buttons or after Unity's first layout pass.
/// </summary>
public sealed class CaptionButtonRepositioner(IntPtr pointer) : MonoBehaviour(pointer)
{
    private Transform? _container;
    private RectTransform? _anchorSibling;
    private float _gap;
    private int _lastChildCount = -1;
    private float _lastAnchorWidth = -1f;
    private float _lastSelfWidth = -1f;

    internal void Configure(Transform container, RectTransform anchorSibling, float gap)
    {
        _container = container;
        _anchorSibling = anchorSibling;
        _gap = gap;
        _lastChildCount = -1;
        _lastAnchorWidth = -1f;
        _lastSelfWidth = -1f;
        RepositionNow();
    }

    private void LateUpdate()
    {
        if (_container == null || _anchorSibling == null)
        {
            return;
        }

        RectTransform? selfRect = GetComponent<RectTransform>();
        if (selfRect == null)
        {
            return;
        }

        int childCount = _container.childCount;
        float anchorWidth = ResolveWidth(_anchorSibling);
        float selfWidth = ResolveWidth(selfRect);
        if (childCount != _lastChildCount ||
            Mathf.Abs(anchorWidth - _lastAnchorWidth) > 0.5f ||
            Mathf.Abs(selfWidth - _lastSelfWidth) > 0.5f)
        {
            RepositionNow();
        }
    }

    internal void RepositionNow()
    {
        if (_container == null || _anchorSibling == null)
        {
            return;
        }

        RectTransform? selfRect = GetComponent<RectTransform>();
        if (selfRect == null)
        {
            return;
        }

        _lastChildCount = _container.childCount;
        _lastAnchorWidth = ResolveWidth(_anchorSibling);
        _lastSelfWidth = ResolveWidth(selfRect);

        if (_container.GetComponent<HorizontalLayoutGroup>() != null)
        {
            PositionInHorizontalLayout(selfRect, _anchorSibling);
            return;
        }

        PositionLeftOfAnchoredSiblings(selfRect, _container, _anchorSibling);
    }

    private static void PositionInHorizontalLayout(RectTransform selfRect, RectTransform anchorSibling)
    {
        int anchorIndex = anchorSibling.GetSiblingIndex();
        int currentIndex = selfRect.GetSiblingIndex();
        if (currentIndex > anchorIndex)
        {
            selfRect.SetSiblingIndex(anchorIndex);
        }
    }

    private void PositionLeftOfAnchoredSiblings(RectTransform selfRect, Transform container, RectTransform anchorSibling)
    {
        var anchorBounds = ToBounds(anchorSibling);
        var otherSiblings = new List<SiblingButtonBounds>(container.childCount);
        float anchorY = anchorSibling.localPosition.y;
        float rowTolerance = Mathf.Max(ResolveHeight(anchorSibling), 24f);

        for (int i = 0; i < container.childCount; i++)
        {
            Transform child = container.GetChild(i);
            if (child == selfRect || child == anchorSibling)
            {
                continue;
            }

            if (!IsSiblingButton(child))
            {
                continue;
            }

            RectTransform? sibRect = child.GetComponent<RectTransform>();
            if (sibRect != null && Mathf.Abs(sibRect.localPosition.y - anchorY) <= rowTolerance)
            {
                otherSiblings.Add(ToBounds(sibRect));
            }
        }

        float targetLocalX = UiButtonPlacement.ComputeLeftOfSiblingsLocalX(
            anchorBounds,
            otherSiblings,
            ResolveWidth(selfRect),
            selfRect.pivot.x,
            selfRect.localScale.x,
            _gap);

        Vector3 anchorPos = anchorSibling.localPosition;
        selfRect.localPosition = new Vector3(targetLocalX, anchorPos.y, anchorPos.z);
    }

    private static bool IsSiblingButton(Transform child) =>
        child.GetComponent<Button>() != null || child.GetComponent<DefaultUIButton>() != null;

    private static SiblingButtonBounds ToBounds(RectTransform rect) =>
        new(
            LocalX: rect.localPosition.x,
            Width: ResolveWidth(rect),
            PivotX: rect.pivot.x,
            ScaleX: rect.localScale.x,
            AnchorMaxX: rect.anchorMax.x);

    private static float ResolveWidth(RectTransform rect)
    {
        if (rect.rect.width > 0.5f)
        {
            return rect.rect.width;
        }

        float sizeX = Mathf.Abs(rect.sizeDelta.x);
        return sizeX > 0.5f ? sizeX : 0f;
    }

    private static float ResolveHeight(RectTransform rect)
    {
        if (rect.rect.height > 0.5f)
        {
            return rect.rect.height;
        }

        float sizeY = Mathf.Abs(rect.sizeDelta.y);
        return sizeY > 0.5f ? sizeY : 0f;
    }
}
