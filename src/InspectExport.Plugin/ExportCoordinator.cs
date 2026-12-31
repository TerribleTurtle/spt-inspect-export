using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using BepInEx.Logging;
using EFT.Communications;
using EFT.InventoryLogic;
using EFT.UI.WeaponModding;
using InspectExport.Core;
using InspectExport.Plugin.Extraction;
using UnityEngine;

namespace InspectExport.Plugin;

/// <summary>
/// Orchestrates non-blocking export of a live WeaponPreview to a self-contained .glb file on disk:
/// Phase 1 (Unity main thread) captures a pure-C# snapshot of hierarchy, meshes, and GPU textures;
/// Phase 2 (background worker) parses .bundle meshes, packs/encodes PNGs in parallel, builds the
/// .glb, writes atomically to disk, and dispatches completion toasts safely back to the main thread.
/// </summary>
internal sealed class ExportCoordinator(ManualLogSource logger, BundleIndex bundleIndex)
{
    private readonly ManualLogSource _logger = logger;
    private readonly BundleIndex _bundleIndex = bundleIndex;
    private int _exportInProgress;

    public bool TryExportPreview(WeaponPreview? preview)
    {
        if (Interlocked.CompareExchange(ref _exportInProgress, 1, 0) != 0)
        {
            NotifyMainThread("InspectExport: Export already in progress.");
            return false;
        }

        bool handedOffToBackground = false;
        var totalSw = Stopwatch.StartNew();
        try
        {
            if (preview == null ||
                preview.gameObject == null ||
                !preview.gameObject.activeInHierarchy ||
                preview._originalObject == null)
            {
                _logger.LogWarning("[InspectExport] Preview has no active loaded 3D object yet.");
                NotifyMainThread("InspectExport: Wait for the 3D preview to finish loading.");
                return false;
            }

            // Capture all config entries on the main thread into an immutable pure-C# record.
            var jobSettings = new ExportJobSettings(
                ExportDirectory: ResolveExportDirectory(),
                ExportProfile: ExportConfig.ExportProfile.Value,
                IncludeEmptySockets: ExportConfig.IncludeEmptySockets.Value,
                OverwriteExisting: ExportConfig.OverwriteExisting.Value,
                CompressionMode: ExportConfig.TextureCompression.Value,
                MaxDegreeOfParallelism: ExportPipelineOptions.ComputeDefaultParallelism(Environment.ProcessorCount));

            GameObject rootObject = preview._originalObject;
            Item? item = preview._currentItem;
            string displayName = ResolveItemDisplayName(item, rootObject);

            // Phase 1 (Unity main thread): pure Unity/IL2CPP snapshot capture (zero PNG encode, zero disk I/O).
            var mainThreadSw = Stopwatch.StartNew();
            BundleLookupSnapshot bundleSnapshot = _bundleIndex.CaptureLookupSnapshot(item);
            var meshExtractor = new MeshExtractor(_logger);
            CapturedSceneSnapshot sceneSnapshot;
            int blitCount;
            int failedTextureCount;
            using (var textureExtractor = new TextureExtractor(_logger))
            {
                var collector = new HierarchyCollector(
                    meshExtractor,
                    textureExtractor,
                    jobSettings.IncludeEmptySockets);

                sceneSnapshot = collector.CaptureSnapshot(rootObject, item, displayName);
                blitCount = textureExtractor.BlitCount;
                failedTextureCount = textureExtractor.FailedTextureCount;
            }
            mainThreadSw.Stop();

            if (sceneSnapshot.CountCandidateMeshes() == 0)
            {
                string msg =
                    $"Aborted export for '{displayName}': 0 meshes captured (failed={meshExtractor.FailedCount}, skipped={sceneSnapshot.SkippedRendererCount}, primaryBundleCandidates={bundleSnapshot.PrimaryCandidates.Count}).";
                _logger.LogError($"[InspectExport] {msg}");
                WriteLastErrorLog(jobSettings.ExportDirectory, msg);
                NotifyMainThread($"InspectExport failed: no meshes extracted for {displayName}.");
                return false;
            }

            var job = new BackgroundExportJob(
                DisplayName: displayName,
                SceneSnapshot: sceneSnapshot,
                BundleSnapshot: bundleSnapshot,
                Settings: jobSettings,
                MainThreadMs: mainThreadSw.ElapsedMilliseconds,
                BlitCount: blitCount,
                FailedTextureCount: failedTextureCount,
                TotalStopwatch: totalSw);

            NotifyMainThread($"InspectExport: Exporting {displayName}...");

            // Phase 2 (background thread): zero UnityEngine.Object / IL2CPP references beyond this point.
            _ = Task.Run(() => RunBackgroundExport(job));
            handedOffToBackground = true;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError($"[InspectExport] Export snapshot failed: {ex}");
            WriteLastErrorLog(ResolveExportDirectory(), ex.ToString());
            string shortMsg = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
            NotifyMainThread($"InspectExport error ({ex.GetType().Name}): {shortMsg}");
            return false;
        }
        finally
        {
            if (!handedOffToBackground)
            {
                Interlocked.Exchange(ref _exportInProgress, 0);
            }
        }
    }

    private void RunBackgroundExport(BackgroundExportJob? job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var warnings = new ConcurrentQueue<string>();
        ExportJobSettings settings = job.Settings;
        string displayName = job.DisplayName;
        long mainThreadMs = job.MainThreadMs;
        int blitCount = job.BlitCount;
        int failedTextureCount = job.FailedTextureCount;
        Stopwatch totalStopwatch = job.TotalStopwatch;

        try
        {
            ItemBundleLookup bundleLookup = _bundleIndex.CreateLookupFromSnapshot(
                job.BundleSnapshot,
                msg => warnings.Enqueue(msg));

            GltfExportOptions gltfOptions = GltfExportOptions.ForProfile(settings.ExportProfile);
            var pipelineOptions = new ExportPipelineOptions(
                CompressionMode: settings.CompressionMode,
                MaxDegreeOfParallelism: settings.MaxDegreeOfParallelism,
                GltfOptions: gltfOptions);

            int capturedMaterialCount = job.SceneSnapshot.Materials.Count;
            CompiledSceneResult sceneResult = CompileSceneAndReleaseSnapshot(
                ref job,
                bundleLookup,
                pipelineOptions);

            if (sceneResult.ExportedMeshCount == 0)
            {
                string msg =
                    $"Aborted export for '{displayName}': 0 meshes extracted (failed={sceneResult.FailedMeshCount}, skipped={sceneResult.SkippedRendererCount}, primaryBundles={bundleLookup.PrimaryBundleCount}).";
                WriteLastErrorLog(settings.ExportDirectory, FormatDiagnosticsReport(msg, warnings));
                DispatchToMainThread(
                    warnings,
                    () =>
                    {
                        _logger.LogError($"[InspectExport] {msg}");
                        NotifyMainThread($"InspectExport failed: no meshes extracted for {displayName}.");
                    });
                return;
            }

            var glbSw = Stopwatch.StartNew();
            byte[] glbBytes = GltfExportBuilder.BuildGlb(sceneResult.Scene, gltfOptions);
            glbSw.Stop();
            long glbBuildMs = glbSw.ElapsedMilliseconds;

            if (glbBytes.Length == 0)
            {
                string msg =
                    $"Aborted export for '{displayName}': generated empty GLB payload (meshes={sceneResult.ExportedMeshCount}).";
                WriteLastErrorLog(settings.ExportDirectory, msg);
                DispatchToMainThread(
                    warnings,
                    () =>
                    {
                        _logger.LogError($"[InspectExport] {msg}");
                        NotifyMainThread($"InspectExport failed: empty GLB generated for {displayName}.");
                    });
                return;
            }

            var writeSw = Stopwatch.StartNew();
            string outputPath = ResolveOutputPath(displayName, settings.ExportDirectory, settings.OverwriteExisting);
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            WriteFileAtomic(outputPath, glbBytes, settings.OverwriteExisting);
            writeSw.Stop();

            totalStopwatch.Stop();
            int totalFailed = sceneResult.FailedMeshCount + failedTextureCount;
            bool hasPartialFailures = totalFailed > 0;

            string fileName = Path.GetFileName(outputPath);
            long sizeKb = glbBytes.Length / 1024;
            string summary =
                $"[InspectExport] Exported '{fileName}' ({sizeKb} KB) in {totalStopwatch.ElapsedMilliseconds} ms " +
                $"(main={mainThreadMs} ms, meshes={sceneResult.ResolveMeshesMs} ms, encode={sceneResult.MaterialEncodeMs} ms, " +
                $"glb={glbBuildMs} ms, write={writeSw.ElapsedMilliseconds} ms, mode={settings.CompressionMode}, workers={settings.MaxDegreeOfParallelism}) | " +
                $"meshes={sceneResult.ExportedMeshCount} (failed={sceneResult.FailedMeshCount}), " +
                $"skippedRenderers={sceneResult.SkippedRendererCount}, " +
                $"sockets={sceneResult.OccupiedSocketCount} occupied / {sceneResult.EmptySocketCount} empty, " +
                $"materials={capturedMaterialCount}, blits={blitCount} (failed={failedTextureCount}, " +
                $"pngEncoded={sceneResult.UniquePngEncodeCount}, pngCacheHits={sceneResult.PngCacheHits}) -> {outputPath}";

            if (hasPartialFailures)
            {
                WriteLastErrorLog(
                    settings.ExportDirectory,
                    FormatDiagnosticsReport(
                        $"Partial export for '{fileName}': {sceneResult.FailedMeshCount} mesh(es) and {failedTextureCount} texture(s) failed.",
                        warnings));
            }
            else
            {
                ClearLastErrorLog(settings.ExportDirectory);
            }

            string toast = hasPartialFailures
                ? $"Exported {fileName} ({totalFailed} meshes/textures skipped — see last_error.log)"
                : $"Exported {fileName} ({sizeKb} KB)";

            DispatchToMainThread(
                warnings,
                () =>
                {
                    if (hasPartialFailures)
                    {
                        _logger.LogWarning(summary);
                    }
                    else
                    {
                        _logger.LogInfo(summary);
                    }
                    NotifyMainThread(toast);
                });
        }
        catch (Exception ex)
        {
            WriteLastErrorLog(settings.ExportDirectory, FormatDiagnosticsReport(ex.ToString(), warnings));
            string shortMsg = ex.Message.Length > 80 ? ex.Message[..80] : ex.Message;
            string errorLog = $"[InspectExport] Export failed: {ex}";
            string toast = $"InspectExport error ({ex.GetType().Name}): {shortMsg}";

            DispatchToMainThread(
                warnings,
                () =>
                {
                    _logger.LogError(errorLog);
                    NotifyMainThread(toast);
                });
        }
        finally
        {
            Interlocked.Exchange(ref _exportInProgress, 0);
        }
    }

    private static CompiledSceneResult CompileSceneAndReleaseSnapshot(
        ref BackgroundExportJob? job,
        ItemBundleLookup bundleLookup,
        ExportPipelineOptions pipelineOptions)
    {
        BackgroundExportJob activeJob = job!;
        job = null;
        return ExportSnapshotPipeline.CompileScene(
            activeJob.SceneSnapshot,
            deferredMeshResolver: query => bundleLookup.TryFindMesh(query, activeJob.Settings.MaxDegreeOfParallelism),
            options: pipelineOptions);
    }

    private void DispatchToMainThread(ConcurrentQueue<string> warnings, Action completionAction)
    {
        MainThreadDispatcher.Enqueue(() =>
        {
            while (warnings.TryDequeue(out string? warning))
            {
                _logger.LogWarning(warning);
            }

            completionAction();
        });
    }

    private static void WriteFileAtomic(string outputPath, byte[] bytes, bool overwriteExisting)
    {
        string tempPath = $"{outputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(tempPath, bytes);
            File.Move(tempPath, outputPath, overwrite: overwriteExisting);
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

    private static string ResolveExportDirectory()
    {
        string dir = ExportConfig.ExportDirectory.Value;
        return string.IsNullOrWhiteSpace(dir)
            ? ExportConfig.ResolveDefaultExportDirectory()
            : dir;
    }

    private static string ResolveOutputPath(string safeName, string dir, bool overwriteExisting)
    {
        if (overwriteExisting)
        {
            return Path.Combine(dir, $"{safeName}.glb");
        }

        string stem = $"{safeName}_{DateTime.Now:yyyyMMdd_HHmmss}";
        string candidate = Path.Combine(dir, $"{stem}.glb");
        int suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{stem}_{suffix}.glb");
            suffix++;
        }

        return candidate;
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

    private static string FormatDiagnosticsReport(string headline, ConcurrentQueue<string> warnings)
    {
        if (warnings.IsEmpty)
        {
            return headline;
        }

        var sb = new StringBuilder(headline.Length + 256);
        sb.AppendLine(headline);
        sb.AppendLine("Warnings:");
        foreach (string warning in warnings)
        {
            sb.Append("  - ").AppendLine(warning);
        }

        return sb.ToString().TrimEnd();
    }

    private static void WriteLastErrorLog(string dir, string details)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string logPath = Path.Combine(dir, "last_error.log");
            File.WriteAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}]\n{details}\n", Encoding.UTF8);
        }
        catch (Exception)
        {
            // Ignore secondary logging failure
        }
    }

    private static void ClearLastErrorLog(string dir)
    {
        try
        {
            string logPath = Path.Combine(dir, "last_error.log");
            if (File.Exists(logPath))
            {
                File.Delete(logPath);
            }
        }
        catch (Exception)
        {
            // Best-effort cleanup
        }
    }

    private static void NotifyMainThread(string message)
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

    private sealed record ExportJobSettings(
        string ExportDirectory,
        ExportProfile ExportProfile,
        bool IncludeEmptySockets,
        bool OverwriteExisting,
        PngCompressionMode CompressionMode,
        int MaxDegreeOfParallelism);

    private sealed record BackgroundExportJob(
        string DisplayName,
        CapturedSceneSnapshot SceneSnapshot,
        BundleLookupSnapshot BundleSnapshot,
        ExportJobSettings Settings,
        long MainThreadMs,
        int BlitCount,
        int FailedTextureCount,
        Stopwatch TotalStopwatch);
}
