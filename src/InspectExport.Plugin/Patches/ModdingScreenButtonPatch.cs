using System.Reflection;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.WeaponModding;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using UnityEngine.Events;

namespace InspectExport.Plugin.Patches;

/// <summary>
/// Adds an "EXPORT GLB" button to EditBuildScreen (Edit Preset) and WeaponModdingScreen (Modding)
/// by hooking their concrete Show overloads (never the generic ItemObserveScreen&lt;,&gt; base).
/// </summary>
internal static class ModdingScreenButtonPatches
{
    private const string ButtonName = "InspectExport_ModdingExportButton";
    private const string ButtonLabel = "EXPORT GLB";
    private const int DefaultFontSize = 20;
    private const float ButtonGap = 12f;

    private static readonly HashSet<string> LoggedMissingBackButtonScreens = new(StringComparer.Ordinal);

    public static List<ModulePatch> CreatePatches() =>
    [
        new EditBuildScreenShowPatch(),
        new WeaponModdingScreenShowPatch(),
    ];

    private sealed class EditBuildScreenShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(
                typeof(EditBuildScreen),
                nameof(EditBuildScreen.Show),
                [typeof(Item), typeof(Item), typeof(InventoryController), typeof(IEftSession)])
            ?? throw new MissingMethodException(typeof(EditBuildScreen).FullName, nameof(EditBuildScreen.Show));

        [PatchPostfix]
        private static void Postfix(EditBuildScreen __instance)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }

                EnsureExportButton(
                    __instance._backButton,
                    () => __instance != null ? __instance._weaponPreview : null,
                    nameof(EditBuildScreen));
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] EditBuildScreen.Show patch failed: {ex}");
            }
        }
    }

    private sealed class WeaponModdingScreenShowPatch : ModulePatch
    {
        protected override MethodBase GetTargetMethod() =>
            AccessTools.DeclaredMethod(
                typeof(WeaponModdingScreen),
                nameof(WeaponModdingScreen.Show),
                [typeof(Item), typeof(InventoryController), typeof(Il2CppReferenceArray<CompoundItem>)])
            ?? throw new MissingMethodException(typeof(WeaponModdingScreen).FullName, nameof(WeaponModdingScreen.Show));

        [PatchPostfix]
        private static void Postfix(WeaponModdingScreen __instance)
        {
            try
            {
                if (__instance == null)
                {
                    return;
                }

                EnsureExportButton(
                    __instance._backButton,
                    () => __instance != null ? __instance._weaponPreview : null,
                    nameof(WeaponModdingScreen));
            }
            catch (Exception ex)
            {
                Plugin.Logger.LogError($"[InspectExport] WeaponModdingScreen.Show patch failed: {ex}");
            }
        }
    }

    private static void EnsureExportButton(
        DefaultUIButton? backButton,
        Func<WeaponPreview?> previewResolver,
        string screenName)
    {
        if (backButton == null || backButton.transform.parent == null)
        {
            if (LoggedMissingBackButtonScreens.Add(screenName))
            {
                Plugin.Logger.LogWarning(
                    $"[InspectExport] Could not locate _backButton on {screenName}; hotkey export remains available.");
            }
            return;
        }

        Transform parent = backButton.transform.parent;
        RectTransform? backRect = backButton.GetComponent<RectTransform>();
        if (backRect == null)
        {
            return;
        }

        Transform? existing = parent.Find(ButtonName);
        DefaultUIButton? exportButton = existing != null ? existing.GetComponent<DefaultUIButton>() : null;
        if (exportButton == null)
        {
            exportButton = CreateScreenExportButton(backButton, parent);
        }

        if (exportButton.OnClick == null || exportButton.OnClick.GetPersistentEventCount() > 0)
        {
            exportButton.OnClick = new UnityEvent();
        }
        else
        {
            exportButton.OnClick.RemoveAllListeners();
        }

        exportButton.OnClick.AddListener((UnityAction)(() => HandleExportClick(previewResolver, screenName)));
        exportButton.gameObject.SetActive(true);

        CaptionButtonRepositioner repositioner =
            exportButton.gameObject.GetComponent<CaptionButtonRepositioner>()
            ?? exportButton.gameObject.AddComponent<CaptionButtonRepositioner>();
        repositioner.Configure(parent, backRect, ButtonGap);
    }

    private static DefaultUIButton CreateScreenExportButton(DefaultUIButton backButton, Transform parent)
    {
        DefaultUIButton exportButton = UnityEngine.Object.Instantiate(backButton, parent, false);
        exportButton.name = ButtonName;

        int fontSize = exportButton._fontSize > 0 ? exportButton._fontSize : DefaultFontSize;
        exportButton.SetText(ButtonLabel, fontSize, rawText: true);

        if (exportButton._iconContainer != null)
        {
            exportButton._iconContainer.SetActive(false);
        }
        exportButton.SetIcon(null, null);

        return exportButton;
    }

    private static void HandleExportClick(Func<WeaponPreview?> previewResolver, string screenName)
    {
        try
        {
            WeaponPreview? preview = previewResolver();
            Plugin.Coordinator.TryExportPreview(preview);
        }
        catch (Exception ex)
        {
            Plugin.Logger.LogError($"[InspectExport] {screenName} export button click failed: {ex}");
        }
    }
}
