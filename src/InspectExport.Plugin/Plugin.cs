using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using InspectExport.Plugin.Extraction;
using InspectExport.Plugin.Patches;
using SPTushonka.Reflection.Patching;

namespace InspectExport.Plugin;

[BepInPlugin("com.terribleturtle.inspectexport", PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
[BepInDependency("com.sptushonka.core", BepInDependency.DependencyFlags.HardDependency)]
[BepInDependency("com.bepis.bepinex.configurationmanager", BepInDependency.DependencyFlags.SoftDependency)]
[BepInDependency("com.tyfon.uifixes", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BasePlugin
{
    internal static ManualLogSource Logger { get; private set; } = null!;
    internal static ExportCoordinator Coordinator { get; private set; } = null!;

    public override void Load()
    {
        Logger = Log;
        ExportConfig.Init(Config);
        Coordinator = new ExportCoordinator(Logger, new BundleIndex(Logger));

        if (!ClassInjector.IsTypeRegisteredInIl2Cpp<CaptionButtonRepositioner>())
        {
            ClassInjector.RegisterTypeInIl2Cpp<CaptionButtonRepositioner>();
        }

        AddComponent<ExportHotkeyBehaviour>();

        var patchManager = new PatchManager(this);
        patchManager.AddPatches(PreviewTracker.CreatePatches());
        patchManager.AddPatch(new InspectPanelButtonPatch());
        patchManager.AddPatches(ModdingScreenButtonPatches.CreatePatches());
        patchManager.EnablePatches();

        Logger.LogInfo(
            $"InspectExport loaded (hotkey={ExportConfig.ExportHotkey.Value}, dir='{ExportConfig.ExportDirectory.Value}').");
    }
}
