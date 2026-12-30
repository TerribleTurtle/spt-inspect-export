using System.Reflection;
using EFT.UI.WeaponModding;
using HarmonyLib;
using SPTushonka.Reflection.Patching;

namespace InspectExport.Plugin.Patches;

/// <summary>
/// Tracks active WeaponPreview instances in most-recently-activated order using
/// strictly zero-struct-parameter IL2CPP-safe Harmony hooks.
/// NEVER hooks WeaponPreview.PositionGameObject or SetupItemPreview (Nullable&lt;Vector3&gt; struct ABI crash).
/// </summary>
internal static class PreviewTracker
{
    private static readonly List<WeaponPreview> ActiveOrder = [];

    private static void MarkActive(WeaponPreview? preview)
    {
        if (preview == null)
        {
            return;
        }

        for (int i = ActiveOrder.Count - 1; i >= 0; i--)
        {
            WeaponPreview? existing = ActiveOrder[i];
            if (existing == null || existing == preview)
            {
                ActiveOrder.RemoveAt(i);
            }
        }

        ActiveOrder.Add(preview);
    }

    private static void MarkInactive(WeaponPreview? preview)
    {
        for (int i = ActiveOrder.Count - 1; i >= 0; i--)
        {
            WeaponPreview? existing = ActiveOrder[i];
            if (existing == null || (preview != null && existing == preview))
            {
                ActiveOrder.RemoveAt(i);
            }
        }
    }

    public static WeaponPreview? TryGetTopActivePreview()
    {
        for (int i = ActiveOrder.Count - 1; i >= 0; i--)
        {
            WeaponPreview? candidate = ActiveOrder[i];
            if (candidate == null)
            {
                ActiveOrder.RemoveAt(i);
                continue;
            }

            if (candidate.gameObject != null &&
                candidate.gameObject.activeInHierarchy &&
                candidate._originalObject != null)
            {
                return candidate;
            }
        }

        return null;
    }

    public static List<ModulePatch> CreatePatches() =>
    [
        new ResetRotatorPatch(),
        new SetPreviewMaskPatch(),
        new HidePatch(),
        new OnDisablePatch(),
        new OnDestroyPatch(),
    ];

    private sealed class ResetRotatorPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(WeaponPreview), nameof(WeaponPreview.ResetRotator), [typeof(float)])
            ?? throw new MissingMethodException(typeof(WeaponPreview).FullName, nameof(WeaponPreview.ResetRotator));

        [PatchPostfix]
        private static void Postfix(WeaponPreview __instance)
        {
            try
            {
                MarkActive(__instance);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponPreview.ResetRotator patch failed: {ex}");
            }
        }
    }

    private sealed class SetPreviewMaskPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(WeaponPreview), nameof(WeaponPreview.SetPreviewMaskToChildrenLights), Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(WeaponPreview).FullName, nameof(WeaponPreview.SetPreviewMaskToChildrenLights));

        [PatchPostfix]
        private static void Postfix(WeaponPreview __instance)
        {
            try
            {
                MarkActive(__instance);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponPreview.SetPreviewMaskToChildrenLights patch failed: {ex}");
            }
        }
    }

    private sealed class HidePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(WeaponPreview), nameof(WeaponPreview.Hide), Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(WeaponPreview).FullName, nameof(WeaponPreview.Hide));

        [PatchPrefix]
        private static void Prefix(WeaponPreview __instance)
        {
            try
            {
                MarkInactive(__instance);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponPreview.Hide patch failed: {ex}");
            }
        }
    }

    private sealed class OnDisablePatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(WeaponPreview), nameof(WeaponPreview.OnDisable), Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(WeaponPreview).FullName, nameof(WeaponPreview.OnDisable));

        [PatchPrefix]
        private static void Prefix(WeaponPreview __instance)
        {
            try
            {
                MarkInactive(__instance);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponPreview.OnDisable patch failed: {ex}");
            }
        }
    }

    private sealed class OnDestroyPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(typeof(WeaponPreview), nameof(WeaponPreview.OnDestroy), Type.EmptyTypes)
            ?? throw new MissingMethodException(typeof(WeaponPreview).FullName, nameof(WeaponPreview.OnDestroy));

        [PatchPrefix]
        private static void Prefix(WeaponPreview __instance)
        {
            try
            {
                MarkInactive(__instance);
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponPreview.OnDestroy patch failed: {ex}");
            }
        }
    }
}
