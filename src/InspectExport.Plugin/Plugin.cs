using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.Injection;
using InspectExport.Plugin.Extraction;
using InspectExport.Plugin.Patches;
using SPTushonka.Reflection.Patching;

namespace InspectExport.Plugin;

[BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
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
        AddComponent<MainThreadDispatcher>();
        Coordinator = new ExportCoordinator(Logger, new BundleIndex());

        if (!ClassInjector.IsTypeRegisteredInIl2Cpp<CaptionButtonRepositioner>())
        {
            ClassInjector.RegisterTypeInIl2Cpp<CaptionButtonRepositioner>();
        }

        var patchManager = new PatchManager(this);
        patchManager.AddPatch(new InspectPanelButtonPatch());
        patchManager.AddPatches(ModdingScreenButtonPatches.CreatePatches());
        patchManager.EnablePatches();

        Logger.LogInfo(
            $"InspectExport loaded (dir='{ExportConfig.ExportDirectory.Value}').");
    }
}
