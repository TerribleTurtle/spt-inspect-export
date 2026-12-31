using Comfort.Common;
using Diz.Resources;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using InspectExport.Core;
using SPTushonka.Custom.Models;
using SPTushonka.Custom.Utils;
using UnityEngine;

namespace InspectExport.Plugin.Extraction;

internal readonly record struct BundleCandidate(
    string? RawPath,
    string Key,
    string? RedirectedCachePath = null,
    string? RedirectedModPath = null);

/// <summary>
/// Pure-C# snapshot of candidate .bundle paths captured from EasyAssets on the Unity main thread.
/// Contains zero UnityEngine.Object or IL2CPP references.
/// </summary>
internal sealed record BundleLookupSnapshot(
    string StreamingRoot,
    IReadOnlyList<BundleCandidate> PrimaryCandidates,
    IReadOnlyList<BundleCandidate> FallbackCandidates);

/// <summary>
/// Resolves Unity 6000.5 non-readable Mesh geometry from loaded EFT/SPT .bundle files on disk
/// via Diz.Resources.EasyAssets and caches parsed bundle meshes across exports thread-safely.
/// </summary>
internal sealed class BundleIndex
{
    private const int MaxCachedBundles = 64;

    private readonly object _cacheLock = new();
    private readonly Dictionary<string, CachedBundleEntry> _parsedBundleCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _cacheOrder = new();

    /// <summary>
    /// Captures bundle keys and raw paths from Unity/EasyAssets on the main thread with zero disk I/O.
    /// </summary>
    public BundleLookupSnapshot CaptureLookupSnapshot(Item? rootItem)
    {
        string streamingRoot = Path.Combine(Application.streamingAssetsPath, "Windows");
        string gameRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        string sptRuntimeRoot = Path.Combine(gameRoot, "SPT_Runtime");
        EasyAssets? easyAssets = TryGetEasyAssets();
        Dictionary<string, EasyBundle> byKey = BuildKeyMap(easyAssets);
        Dictionary<string, BundleItem> modBundlesByKey = BuildSptModBundleMap();

        var primaryCandidates = new List<BundleCandidate>();
        var seenCandidates = new HashSet<(string RawPath, string Key)>(BundleCandidateKeyComparer.Instance);

        if (rootItem is not null)
        {
            var bundleKeys = new Queue<string>();
            var visitedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectItemPrefabKeys(rootItem, bundleKeys, visitedKeys);

            while (bundleKeys.Count > 0)
            {
                string key = bundleKeys.Dequeue();
                (string? cachePath, string? modPath) = ResolveSptModCandidatePaths(key, modBundlesByKey, sptRuntimeRoot, bundleKeys, visitedKeys);
                if (byKey.TryGetValue(key, out EasyBundle? bundle))
                {
                    AddCandidate(bundle._path, key, cachePath, modPath, primaryCandidates, seenCandidates, isFallback: false);
                    EnqueueDependencies(bundle, bundleKeys, visitedKeys);
                }
                else
                {
                    AddCandidate(null, key, cachePath, modPath, primaryCandidates, seenCandidates, isFallback: false);
                }
            }
        }

        // Fallback pool: any other currently-loaded non-texture, item-relevant EasyBundle (covers shared weapon/mod dependencies).
        var fallbackCandidates = new List<BundleCandidate>();
        if (easyAssets?._bundles is not null)
        {
            for (int i = 0; i < easyAssets._bundles.Length; i++)
            {
                EasyBundle? b = easyAssets._bundles[i];
                if (b is null || b._bundle == null)
                {
                    continue;
                }

                string key = b._Key_k__BackingField ?? string.Empty;
                (string? cachePath, string? modPath) = ResolveSptModCandidatePaths(key, modBundlesByKey, sptRuntimeRoot, null, null);
                AddCandidate(b._path, key, cachePath, modPath, fallbackCandidates, seenCandidates, isFallback: true);
            }
        }

        return new BundleLookupSnapshot(streamingRoot, primaryCandidates, fallbackCandidates);
    }

    /// <summary>
    /// Resolves candidate bundle paths against the filesystem on a background thread.
    /// </summary>
    public ItemBundleLookup CreateLookupFromSnapshot(
        BundleLookupSnapshot snapshot,
        Action<string>? onWarning = null)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var primaryPaths = new List<string>(snapshot.PrimaryCandidates.Count);
        for (int i = 0; i < snapshot.PrimaryCandidates.Count; i++)
        {
            BundleCandidate c = snapshot.PrimaryCandidates[i];
            string? resolved = ResolveBundleDiskPath(c, snapshot.StreamingRoot);
            if (resolved is not null)
            {
                if (seenPaths.Add(resolved))
                {
                    primaryPaths.Add(resolved);
                }
            }
            else
            {
                onWarning?.Invoke(
                    $"[BundleIndex] Primary bundle '{c.Key}' (rawPath='{c.RawPath ?? "<null>"}') could not be resolved on disk.");
            }
        }

        var fallbackPaths = new List<string>(snapshot.FallbackCandidates.Count);
        for (int i = 0; i < snapshot.FallbackCandidates.Count; i++)
        {
            BundleCandidate c = snapshot.FallbackCandidates[i];
            if (UnityBundleMeshReader.IsNonItemFallbackBundle(c.Key))
            {
                continue;
            }

            string? resolved = ResolveBundleDiskPath(c, snapshot.StreamingRoot);
            if (resolved is not null && seenPaths.Add(resolved))
            {
                fallbackPaths.Add(resolved);
            }
        }

        return new ItemBundleLookup(this, primaryPaths, fallbackPaths, onWarning);
    }

    internal IReadOnlyList<ParsedBundleMesh> GetOrParseBundle(string diskPath, Action<string>? onWarning = null)
    {
        long writeTicks;
        try
        {
            if (!File.Exists(diskPath))
            {
                return [];
            }

            writeTicks = File.GetLastWriteTimeUtc(diskPath).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        CachedBundleEntry? cachedEntry = null;
        lock (_cacheLock)
        {
            if (_parsedBundleCache.TryGetValue(diskPath, out CachedBundleEntry? cached) && cached.LastWriteUtcTicks == writeTicks)
            {
                if (!ReferenceEquals(cached.OrderNode, _cacheOrder.Last))
                {
                    _cacheOrder.Remove(cached.OrderNode);
                    _cacheOrder.AddLast(cached.OrderNode);
                }
                cachedEntry = cached;
            }
        }

        if (cachedEntry is not null)
        {
            ReplayWarnings(cachedEntry.Warnings, onWarning);
            return cachedEntry.Meshes;
        }

        try
        {
            var bundleWarnings = new List<string>();
            IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshesFromFile(
                diskPath,
                msg => bundleWarnings.Add(msg));
            ReplayWarnings(bundleWarnings, onWarning);
            StoreInCache(diskPath, writeTicks, meshes, bundleWarnings);
            return meshes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onWarning?.Invoke($"[BundleIndex] Failed to read bundle '{diskPath}': {ex.GetType().Name}: {ex.Message}");
            return [];
        }
        catch (Exception ex)
        {
            onWarning?.Invoke($"[BundleIndex] Failed to parse bundle '{diskPath}': {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    private static void ReplayWarnings(IReadOnlyList<string> warnings, Action<string>? onWarning)
    {
        if (onWarning is null || warnings.Count == 0)
        {
            return;
        }

        for (int i = 0; i < warnings.Count; i++)
        {
            onWarning(warnings[i]);
        }
    }

    private void StoreInCache(
        string diskPath,
        long writeTicks,
        IReadOnlyList<ParsedBundleMesh> meshes,
        IReadOnlyList<string> warnings)
    {
        lock (_cacheLock)
        {
            if (_parsedBundleCache.TryGetValue(diskPath, out CachedBundleEntry? existing))
            {
                _cacheOrder.Remove(existing.OrderNode);
                _parsedBundleCache.Remove(diskPath);
            }

            while (_parsedBundleCache.Count >= MaxCachedBundles && _cacheOrder.First is not null)
            {
                string oldest = _cacheOrder.First.Value;
                _cacheOrder.RemoveFirst();
                _parsedBundleCache.Remove(oldest);
            }

            LinkedListNode<string> node = _cacheOrder.AddLast(diskPath);
            _parsedBundleCache[diskPath] = new CachedBundleEntry(writeTicks, meshes, warnings, node);
        }
    }

    private static Dictionary<string, BundleItem> BuildSptModBundleMap()
    {
        var map = new Dictionary<string, BundleItem>(StringComparer.OrdinalIgnoreCase);
        if (BundleManager.Bundles is null || BundleManager.Bundles.IsEmpty)
        {
            return map;
        }

        foreach (KeyValuePair<string, BundleItem> kvp in BundleManager.Bundles)
        {
            if (!string.IsNullOrWhiteSpace(kvp.Key))
            {
                map[kvp.Key] = kvp.Value;
            }
        }

        return map;
    }

    private static (string? CachePath, string? ModPath) ResolveSptModCandidatePaths(
        string key,
        Dictionary<string, BundleItem> modBundlesByKey,
        string sptRuntimeRoot,
        Queue<string>? dependencyQueue,
        HashSet<string>? visitedKeys)
    {
        if (string.IsNullOrWhiteSpace(key) || !modBundlesByKey.TryGetValue(key, out BundleItem modBundle))
        {
            return (null, null);
        }

        if (dependencyQueue is not null && visitedKeys is not null && modBundle.Dependencies is not null)
        {
            for (int i = 0; i < modBundle.Dependencies.Length; i++)
            {
                string? depKey = modBundle.Dependencies[i];
                if (!string.IsNullOrWhiteSpace(depKey) && visitedKeys.Add(depKey))
                {
                    dependencyQueue.Enqueue(depKey);
                }
            }
        }

        string fileName = (modBundle.FileName ?? key).Replace('/', Path.DirectorySeparatorChar);
        string cachePath = Path.Combine(sptRuntimeRoot, "user", "cache", "bundles", modBundle.Crc.ToString("X8"), fileName);
        string? modPath = string.IsNullOrWhiteSpace(modBundle.ModPath)
            ? null
            : Path.Combine(sptRuntimeRoot, modBundle.ModPath.Replace('/', Path.DirectorySeparatorChar), "bundles", fileName);
        return (cachePath, modPath);
    }

    private static EasyAssets? TryGetEasyAssets()
    {
        IEasyAssets? iface = Singleton<IEasyAssets>.Instance;
        return iface?.TryCast<EasyAssets>();
    }

    private static Dictionary<string, EasyBundle> BuildKeyMap(EasyAssets? easyAssets)
    {
        var map = new Dictionary<string, EasyBundle>(StringComparer.OrdinalIgnoreCase);
        if (easyAssets?._bundles is null)
        {
            return map;
        }

        for (int i = 0; i < easyAssets._bundles.Length; i++)
        {
            EasyBundle? bundle = easyAssets._bundles[i];
            string? key = bundle?._Key_k__BackingField;
            if (bundle is not null && !string.IsNullOrEmpty(key))
            {
                map[key] = bundle;
            }
        }

        return map;
    }

    private static void CollectItemPrefabKeys(Item item, Queue<string> queue, HashSet<string> visited)
    {
        string? prefabPath = item.Prefab?.path;
        if (!string.IsNullOrWhiteSpace(prefabPath) && visited.Add(prefabPath))
        {
            queue.Enqueue(prefabPath);
        }

        CompoundItem? compound = item.TryCast<CompoundItem>();
        if (compound is not null)
        {
            CollectSlotArrayKeys(compound.Slots, queue, visited);
        }

        Weapon? weapon = item.TryCast<Weapon>();
        if (weapon is not null)
        {
            CollectSlotArrayKeys(weapon.Chambers, queue, visited);
        }

        CylinderMagazine? cylinderMag = item.TryCast<CylinderMagazine>();
        if (cylinderMag is not null)
        {
            CollectSlotArrayKeys(cylinderMag.Camoras, queue, visited);
        }

        StackSlot? cartridges = item.TryCast<Magazine>()?.Cartridges ?? item.TryCast<AmmoBox>()?.Cartridges;
        if (cartridges?._items is not null)
        {
            for (int i = 0; i < cartridges._items.Count; i++)
            {
                Item? ammo = cartridges._items[i];
                if (ammo is not null)
                {
                    CollectItemPrefabKeys(ammo, queue, visited);
                }
            }
        }
    }

    private static void CollectSlotArrayKeys(
        Il2CppReferenceArray<Slot>? slots,
        Queue<string> queue,
        HashSet<string> visited)
    {
        if (slots is null)
        {
            return;
        }

        for (int i = 0; i < slots.Length; i++)
        {
            Item? child = slots[i]?.ContainedItem;
            if (child is not null)
            {
                CollectItemPrefabKeys(child, queue, visited);
            }
        }
    }

    private static void EnqueueDependencies(EasyBundle bundle, Queue<string> queue, HashSet<string> visited)
    {
        Il2CppSystem.Collections.Generic.IEnumerable<string>? deps = bundle._DependencyKeys_k__BackingField;
        if (deps is null)
        {
            return;
        }

        var strArray = deps.TryCast<Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray>();
        if (strArray is not null)
        {
            for (int i = 0; i < strArray.Length; i++)
            {
                string? depKey = strArray[i];
                if (!string.IsNullOrWhiteSpace(depKey) && visited.Add(depKey))
                {
                    queue.Enqueue(depKey);
                }
            }
            return;
        }

        var strList = deps.TryCast<Il2CppSystem.Collections.Generic.List<string>>();
        if (strList is not null)
        {
            for (int i = 0; i < strList.Count; i++)
            {
                string? depKey = strList[i];
                if (!string.IsNullOrWhiteSpace(depKey) && visited.Add(depKey))
                {
                    queue.Enqueue(depKey);
                }
            }
            return;
        }

        var enumerator = deps.GetEnumerator();
        if (enumerator is null)
        {
            return;
        }

        try
        {
            while (enumerator.MoveNext())
            {
                string? depKey = enumerator.Current;
                if (!string.IsNullOrWhiteSpace(depKey) && visited.Add(depKey))
                {
                    queue.Enqueue(depKey);
                }
            }
        }
        finally
        {
            enumerator.TryCast<Il2CppSystem.IDisposable>()?.Dispose();
        }
    }

    private static void AddCandidate(
        string? rawPath,
        string key,
        string? redirectedCachePath,
        string? redirectedModPath,
        List<BundleCandidate> destination,
        HashSet<(string RawPath, string Key)> seenCandidates,
        bool isFallback)
    {
        if (IsLikelyTextureOnlyBundle(key))
        {
            return;
        }

        if (isFallback && UnityBundleMeshReader.IsNonItemFallbackBundle(key))
        {
            return;
        }

        string normalizedRaw = string.IsNullOrWhiteSpace(rawPath) ? string.Empty : rawPath;
        if (string.IsNullOrEmpty(normalizedRaw) && string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        if (seenCandidates.Add((normalizedRaw, key)))
        {
            destination.Add(new BundleCandidate(rawPath, key, redirectedCachePath, redirectedModPath));
        }
    }

    private sealed class BundleCandidateKeyComparer : IEqualityComparer<(string RawPath, string Key)>
    {
        public static readonly BundleCandidateKeyComparer Instance = new();

        public bool Equals((string RawPath, string Key) x, (string RawPath, string Key) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.RawPath, y.RawPath)
                && StringComparer.OrdinalIgnoreCase.Equals(x.Key, y.Key);

        public int GetHashCode((string RawPath, string Key) obj)
            => HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.RawPath),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Key));
    }

    private static string? ResolveBundleDiskPath(BundleCandidate candidate, string streamingRoot)
    {
        string? normalizedRaw = UnityBundleMeshReader.NormalizeBundlePath(candidate.RawPath);
        if (!string.IsNullOrWhiteSpace(normalizedRaw) && File.Exists(normalizedRaw))
        {
            return normalizedRaw;
        }

        if (!string.IsNullOrWhiteSpace(candidate.RedirectedCachePath) && File.Exists(candidate.RedirectedCachePath))
        {
            return candidate.RedirectedCachePath;
        }

        if (!string.IsNullOrWhiteSpace(candidate.RedirectedModPath) && File.Exists(candidate.RedirectedModPath))
        {
            return candidate.RedirectedModPath;
        }

        if (!string.IsNullOrWhiteSpace(normalizedRaw))
        {
            string relCandidate = Path.Combine(streamingRoot, normalizedRaw.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(relCandidate))
            {
                return relCandidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(candidate.Key))
        {
            string keyCandidate = Path.Combine(streamingRoot, candidate.Key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(keyCandidate))
            {
                return keyCandidate;
            }
        }

        return null;
    }

    private static bool IsLikelyTextureOnlyBundle(string key)
    {
        return key.Contains("/textures/", StringComparison.OrdinalIgnoreCase)
            || key.Contains("\\textures\\", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CachedBundleEntry(
        long LastWriteUtcTicks,
        IReadOnlyList<ParsedBundleMesh> Meshes,
        IReadOnlyList<string> Warnings,
        LinkedListNode<string> OrderNode);
}

internal sealed class ItemBundleLookup(
    BundleIndex index,
    List<string> primaryBundlePaths,
    List<string> fallbackBundlePaths,
    Action<string>? onWarning = null)
{
    private readonly BundleIndex _index = index;
    private readonly List<string> _primaryPaths = primaryBundlePaths;
    private readonly List<string> _fallbackPaths = fallbackBundlePaths;
    private readonly Action<string>? _onWarning = onWarning;
    private readonly List<ParsedBundleMesh> _loadedPrimary = [];
    private readonly List<ParsedBundleMesh> _loadedFallback = [];
    private bool _primaryLoaded;
    private int _nextFallbackIndex;

    public int PrimaryBundleCount => _primaryPaths.Count;

    public DecodedMeshData? TryFindMesh(DeferredBundleMeshQuery query, int maxDegreeOfParallelism = 1)
    {
        EnsurePrimaryLoaded(maxDegreeOfParallelism);
        ParsedBundleMesh? weakPrimary = null;
        ParsedBundleMesh? match = UnityBundleMeshReader.FindBestMeshMatch(
            _loadedPrimary,
            query.MeshName,
            query.VertexCount,
            query.SubMeshCount,
            query.FirstSubMeshIndexCount,
            out bool isExact);
        if (match is not null)
        {
            if (isExact)
            {
                return match.Geometry;
            }

            weakPrimary = match;
        }

        ParsedBundleMesh? weakFallback = null;

        match = UnityBundleMeshReader.FindBestMeshMatch(
            _loadedFallback,
            query.MeshName,
            query.VertexCount,
            query.SubMeshCount,
            query.FirstSubMeshIndexCount,
            out isExact);
        if (match is not null)
        {
            if (isExact)
            {
                return match.Geometry;
            }

            weakFallback = match;
        }

        while (_nextFallbackIndex < _fallbackPaths.Count)
        {
            IReadOnlyList<ParsedBundleMesh> bundleMeshes = _index.GetOrParseBundle(_fallbackPaths[_nextFallbackIndex++], _onWarning);
            _loadedFallback.AddRange(bundleMeshes);

            match = UnityBundleMeshReader.FindBestMeshMatch(
                bundleMeshes,
                query.MeshName,
                query.VertexCount,
                query.SubMeshCount,
                query.FirstSubMeshIndexCount,
                out isExact);
            if (match is not null)
            {
                if (isExact)
                {
                    return match.Geometry;
                }

                weakFallback ??= match;
            }
        }

        ParsedBundleMesh? bestWeak = weakPrimary ?? weakFallback;
        if (bestWeak is null)
        {
            _onWarning?.Invoke(
                $"[MeshExtractor] Could not resolve non-readable mesh '{query.MeshName}' (verts={query.VertexCount}, subMeshes={query.SubMeshCount}) from loaded bundles.");
            return null;
        }

        return bestWeak.Geometry;
    }

    private void EnsurePrimaryLoaded(int maxDegreeOfParallelism)
    {
        if (_primaryLoaded)
        {
            return;
        }

        _primaryLoaded = true;
        if (_primaryPaths.Count == 0)
        {
            return;
        }

        if (_primaryPaths.Count == 1 || maxDegreeOfParallelism <= 1)
        {
            for (int i = 0; i < _primaryPaths.Count; i++)
            {
                _loadedPrimary.AddRange(_index.GetOrParseBundle(_primaryPaths[i], _onWarning));
            }
            return;
        }

        var perBundle = new IReadOnlyList<ParsedBundleMesh>[_primaryPaths.Count];
        Parallel.For(
            0,
            _primaryPaths.Count,
            new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism },
            i => perBundle[i] = _index.GetOrParseBundle(_primaryPaths[i], _onWarning));

        for (int i = 0; i < perBundle.Length; i++)
        {
            _loadedPrimary.AddRange(perBundle[i]);
        }
    }
}
