using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using InspectExport.Plugin.Extraction;

namespace InspectExport.Plugin;

[BepInPlugin("com.terribleturtle.inspectexport", PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
[BepInDependency("com.sptushonka.core", BepInDependency.DependencyFlags.HardDependency)]
[BepInDependency("com.bepis.bepinex.configurationmanager", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BasePlugin
{
    internal static ManualLogSource Logger { get; private set; } = null!;
    internal static ExportCoordinator Coordinator { get; private set; } = null!;

    public override void Load()
    {
        Logger = Log;
        ExportConfig.Init(Config);
        Coordinator = new ExportCoordinator(Logger, new BundleIndex(Logger));

        AddComponent<ExportHotkeyBehaviour>();
        Logger.LogInfo(
            $"InspectExport loaded (hotkey={ExportConfig.ExportHotkey.Value}, dir='{ExportConfig.ExportDirectory.Value}').");
    }
}
