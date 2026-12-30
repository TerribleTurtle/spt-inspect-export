using EFT.UI.WeaponModding;
using UnityEngine;
using UnityEngine.Events;

namespace InspectExport.Plugin.Patches;

/// <summary>
/// Shared UI export button wiring (click-event reset, exception-safe export trigger,
/// activation, and dynamic sibling-left positioning).
/// </summary>
internal static class ExportButtonHelper
{
    public static TEvent ResetAndBindClick<TEvent>(
        TEvent? clickEvent,
        Func<TEvent> createEvent,
        Func<WeaponPreview?> previewResolver,
        string contextLabel)
        where TEvent : UnityEvent
    {
        TEvent target = clickEvent == null || clickEvent.GetPersistentEventCount() > 0
            ? createEvent()
            : clickEvent;

        if (ReferenceEquals(target, clickEvent))
        {
            target.RemoveAllListeners();
        }

        target.AddListener((UnityAction)(() =>
        {
            try
            {
                Plugin.Coordinator.TryExportPreview(previewResolver());
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] {contextLabel} export button click failed: {ex}");
            }
        }));

        return target;
    }

    public static void ActivateAndTrackPosition(
        GameObject buttonObject,
        Transform container,
        RectTransform anchorSibling,
        float gap)
    {
        buttonObject.SetActive(true);
        CaptionButtonRepositioner? repositioner = buttonObject.GetComponent<CaptionButtonRepositioner>();
        if (repositioner == null)
        {
            repositioner = buttonObject.AddComponent<CaptionButtonRepositioner>();
        }
        repositioner.Configure(container, anchorSibling, gap);
    }
}
