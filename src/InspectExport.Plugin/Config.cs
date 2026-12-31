using System.Runtime.InteropServices;
using BepInEx.Configuration;
using InspectExport.Core;

namespace InspectExport.Plugin;

internal static class ExportConfig
{
    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public static ConfigEntry<string> ExportDirectory { get; private set; } = null!;
    public static ConfigEntry<ExportProfile> ExportProfile { get; private set; } = null!;
    public static ConfigEntry<bool> IncludeEmptySockets { get; private set; } = null!;
    public static ConfigEntry<bool> OverwriteExisting { get; private set; } = null!;
    public static ConfigEntry<PngCompressionMode> TextureCompression { get; private set; } = null!;

    public static void Init(ConfigFile config)
    {
        ExportDirectory = config.Bind(
            "General",
            "Export Directory",
            ResolveDefaultExportDirectory(),
            "Directory where exported .glb files are saved.");

        ExportProfile = config.Bind(
            "Export",
            "Export Profile",
            Core.ExportProfile.BlenderStudio,
            "BlenderStudio (recommended): centers at origin (recording originOffset), flattens boilerplate wrappers, groups attachment sub-parts, and strips uniform-black vertex colors. PreserveUnityLayout: keeps Unity (0,0,0) mounting pivot, original hierarchy, and vertex colors.");

        IncludeEmptySockets = config.Bind(
            "Export",
            "Include Empty Sockets",
            true,
            "Preserve unoccupied mod_* attachment sockets as empty glTF nodes for Blender snapping.");

        OverwriteExisting = config.Bind(
            "Export",
            "Overwrite Existing",
            false,
            "Overwrite <ItemName>.glb instead of appending a timestamp to each export.");

        TextureCompression = config.Bind(
            "Export",
            "Texture Compression",
            PngCompressionMode.Compact,
            "Lossless PNG compression preset: Compact (smallest .glb files, recommended) or Fast (lowest background CPU time, ~2x larger files). Both modes are 100% lossless.");
    }

    internal static string ResolveDefaultExportDirectory()
    {
        if (TryGetDownloadsFolder(out string downloads))
        {
            return Path.Combine(downloads, "InspectExport");
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            string candidate = Path.Combine(userProfile, "Downloads");
            if (Directory.Exists(candidate))
            {
                return Path.Combine(candidate, "InspectExport");
            }
        }

        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return Path.Combine(string.IsNullOrWhiteSpace(docs) ? AppContext.BaseDirectory : docs, "InspectExport");
    }

    private static bool TryGetDownloadsFolder(out string path)
    {
        path = string.Empty;
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        IntPtr outPath = IntPtr.Zero;
        try
        {
            int hr = SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out outPath);
            if (hr == 0 && outPath != IntPtr.Zero)
            {
                string? resolved = Marshal.PtrToStringUni(outPath);
                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    path = resolved;
                    return true;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            if (outPath != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(outPath);
            }
        }

        return false;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);
}
