using System.Diagnostics;
using System.Text;
using BepInEx.Logging;
using EFT.Communications;
using EFT.InventoryLogic;
using EFT.UI.WeaponModding;
using InspectExport.Core;
using InspectExport.Plugin.Extraction;
using InspectExport.Plugin.Patches;
using UnityEngine;

namespace InspectExport.Plugin;

/// <summary>
/// Orchestrates exporting a live WeaponPreview to a self-contained .glb file on disk.
/// </summary>
internal sealed class ExportCoordinator(ManualLogSource logger, BundleIndex bundleIndex)
{
    private readonly ManualLogSource _logger = logger;
    private readonly BundleIndex _bundleIndex = bundleIndex;
    private bool _isExporting;

    public bool TryExportActivePreview()
    {
        WeaponPreview? preview = FindTopActivePreview();
        if (preview == null)
        {
            _logger.LogWarning("[InspectExport] No active WeaponPreview found.");
            Notify("InspectExport: Open an Inspect, Edit Build, or Modding screen first.");
            return false;
        }

        return TryExportPreview(preview);
    }

    public bool TryExportPreview(WeaponPreview? preview)
    {
        if (_isExporting)
        {
            Notify("InspectExport: Export already in progress.");
            return false;
        }

        if (preview == null ||
            preview.gameObject == null ||
            !preview.gameObject.activeInHierarchy ||
            preview._originalObject == null)
        {
            _logger.LogWarning("[InspectExport] Preview has no active loaded 3D object yet.");
            Notify("InspectExport: Wait for the 3D preview to finish loading.");
            return false;
        }

        _isExporting = true;
        var sw = Stopwatch.StartNew();
        try
        {
            GameObject rootObject = preview._originalObject;
            Item? item = preview._currentItem;
            string displayName = ResolveItemDisplayName(item, rootObject);

            ItemBundleLookup bundleLookup = _bundleIndex.CreateLookupForItem(item);
            var meshExtractor = new MeshExtractor(_logger, bundleLookup);
            var textureExtractor = new TextureExtractor(_logger);
            var collector = new HierarchyCollector(
                meshExtractor,
                textureExtractor,
                ExportConfig.IncludeEmptySockets.Value);

            CollectedSceneResult collected = collector.Collect(rootObject, item, displayName);
            if (collected.ExportedMeshCount == 0)
            {
                string msg =
                    $"Aborted export for '{displayName}': 0 meshes extracted (failed={meshExtractor.FailedCount}, skipped={collected.SkippedRendererCount}, primaryBundles={bundleLookup.PrimaryBundleCount}).";
                _logger.LogError($"[InspectExport] {msg}");
                WriteLastErrorLog(msg);
                Notify($"InspectExport failed: no meshes extracted for {displayName}.");
                return false;
            }

            byte[] glbBytes = GltfExportBuilder.BuildGlb(collected.Scene, GltfExportOptions.BlenderReady);
            string outputPath = ResolveOutputPath(displayName);
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tempPath = outputPath + ".tmp";
            try
            {
                File.WriteAllBytes(tempPath, glbBytes);
                File.Move(tempPath, outputPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (IOException)
                {
                    // Best-effort cleanup of temp file
                }
                throw;
            }

            sw.Stop();
            ClearLastErrorLog();
            string fileName = Path.GetFileName(outputPath);
            _logger.LogInfo(
                $"[InspectExport] Exported '{fileName}' ({glbBytes.Length / 1024} KB) in {sw.ElapsedMilliseconds} ms | " +
                $"meshes={collected.ExportedMeshCount} (failed={meshExtractor.FailedCount}), " +
                $"skippedRenderers={collected.SkippedRendererCount}, " +
                $"sockets={collected.OccupiedSocketCount} occupied / {collected.EmptySocketCount} empty, " +
                $"materials={textureExtractor.Materials.Count}, blits={textureExtractor.BlitCount} (failed={textureExtractor.FailedTextureCount}, pngCacheHits={textureExtractor.PngCacheHits}) -> {outputPath}");
            Notify($"Exported {fileName} ({glbBytes.Length / 1024} KB)");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"[InspectExport] Export failed: {ex}");
            WriteLastErrorLog(ex.ToString());
            string shortMsg = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
            Notify($"InspectExport error ({ex.GetType().Name}): {shortMsg}");
            return false;
        }
        finally
        {
            _isExporting = false;
        }
    }

    private static WeaponPreview? FindTopActivePreview()
    {
        WeaponPreview? tracked = PreviewTracker.TryGetTopActivePreview();
        if (tracked != null)
        {
            return tracked;
        }

        var all = UnityEngine.Object.FindObjectsOfType<WeaponPreview>();
        if (all is null)
        {
            return null;
        }

        for (int i = all.Length - 1; i >= 0; i--)
        {
            WeaponPreview? p = all[i];
            if (p != null && p.gameObject != null && p.gameObject.activeInHierarchy && p._originalObject != null)
            {
                return p;
            }
        }

        return null;
    }

    private static string ResolveItemDisplayName(Item? item, GameObject rootObject)
    {
        string raw = rootObject.name ?? "item";
        if (raw.EndsWith("_container", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[..^"_container".Length];
        }

        if (item is not null && !string.IsNullOrWhiteSpace(item.ShortName))
        {
            // EFT ShortName is often "<tpl> ShortName" when unlocalized; prefer readable container name if so.
            string sn = item.ShortName;
            if (!sn.EndsWith(" ShortName", StringComparison.OrdinalIgnoreCase))
            {
                raw = sn;
            }
        }

        return SanitizeFileName(raw);
    }

    private static string ResolveOutputPath(string safeName)
    {
        string dir = ExportConfig.ExportDirectory.Value;
        if (string.IsNullOrWhiteSpace(dir))
        {
            dir = ExportConfig.ResolveDefaultExportDirectory();
        }

        string fileName = ExportConfig.OverwriteExisting.Value
            ? $"{safeName}.glb"
            : $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}.glb";

        return Path.Combine(dir, fileName);
    }

    private static string SanitizeFileName(string name)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 || char.IsWhiteSpace(c) ? '_' : c);
        }

        string result = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(result) ? "exported_item" : result;
    }

    private static void WriteLastErrorLog(string details)
    {
        try
        {
            string dir = ExportConfig.ExportDirectory.Value;
            if (string.IsNullOrWhiteSpace(dir))
            {
                dir = ExportConfig.ResolveDefaultExportDirectory();
            }

            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "last_error.log");
            File.WriteAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{details}\n", Encoding.UTF8);
        }
        catch (Exception)
        {
            // Ignore secondary logging failure
        }
    }

    private static void ClearLastErrorLog()
    {
        try
        {
            string dir = ExportConfig.ExportDirectory.Value;
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string logPath = Path.Combine(dir, "last_error.log");
                if (File.Exists(logPath))
                {
                    File.Delete(logPath);
                }
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup
        }
    }

    private static void Notify(string message)
    {
        try
        {
            NotificationManager.DisplayMessageNotification(message, ENotificationDurationType.Default);
        }
        catch (Exception)
        {
            // Ignore when notification manager is unavailable (e.g., loading transitions)
        }
    }
}
