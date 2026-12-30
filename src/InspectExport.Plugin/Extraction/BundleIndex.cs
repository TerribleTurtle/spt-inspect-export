using Comfort.Common;
using Diz.Resources;
using EFT.InventoryLogic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using InspectExport.Core;
using UnityEngine;

namespace InspectExport.Plugin.Extraction;

internal readonly record struct BundleCandidate(string? RawPath, string Key);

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
        EasyAssets? easyAssets = TryGetEasyAssets();
        Dictionary<string, EasyBundle> byKey = BuildKeyMap(easyAssets);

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
                if (byKey.TryGetValue(key, out EasyBundle? bundle))
                {
                    AddCandidate(bundle._path, key, primaryCandidates, seenCandidates);
                    EnqueueDependencies(bundle, bundleKeys, visitedKeys);
                }
                else
                {
                    AddCandidate(null, key, primaryCandidates, seenCandidates);
                }
            }
        }

        // Fallback pool: any other currently-loaded non-texture EasyBundle (covers shared weapon/mod dependencies).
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
                AddCandidate(b._path, key, fallbackCandidates, seenCandidates);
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
            string? resolved = ResolveBundleDiskPath(c.RawPath, c.Key, snapshot.StreamingRoot);
            if (resolved is not null && seenPaths.Add(resolved))
            {
                primaryPaths.Add(resolved);
            }
        }

        var fallbackPaths = new List<string>(snapshot.FallbackCandidates.Count);
        for (int i = 0; i < snapshot.FallbackCandidates.Count; i++)
        {
            BundleCandidate c = snapshot.FallbackCandidates[i];
            string? resolved = ResolveBundleDiskPath(c.RawPath, c.Key, snapshot.StreamingRoot);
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

        lock (_cacheLock)
        {
            if (_parsedBundleCache.TryGetValue(diskPath, out CachedBundleEntry? cached) && cached.LastWriteUtcTicks == writeTicks)
            {
                if (!ReferenceEquals(cached.OrderNode, _cacheOrder.Last))
                {
                    _cacheOrder.Remove(cached.OrderNode);
                    _cacheOrder.AddLast(cached.OrderNode);
                }
                return cached.Meshes;
            }
        }

        try
        {
            IReadOnlyList<ParsedBundleMesh> meshes = UnityBundleMeshReader.ReadMeshesFromFile(diskPath);
            StoreInCache(diskPath, writeTicks, meshes);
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
            StoreInCache(diskPath, writeTicks, []);
            return [];
        }
    }

    private void StoreInCache(string diskPath, long writeTicks, IReadOnlyList<ParsedBundleMesh> meshes)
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
            _parsedBundleCache[diskPath] = new CachedBundleEntry(writeTicks, meshes, node);
        }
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
        List<BundleCandidate> destination,
        HashSet<(string RawPath, string Key)> seenCandidates)
    {
        if (IsLikelyTextureOnlyBundle(key))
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
            destination.Add(new BundleCandidate(rawPath, key));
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

    private static string? ResolveBundleDiskPath(string? rawPath, string key, string streamingRoot)
    {
        if (!string.IsNullOrWhiteSpace(rawPath) && File.Exists(rawPath))
        {
            return rawPath;
        }

        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            string candidate = Path.Combine(streamingRoot, rawPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(key))
        {
            string candidate = Path.Combine(streamingRoot, key.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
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
        ParsedBundleMesh? match = FindBestMatch(
            _loadedPrimary,
            query.MeshName,
            query.VertexCount,
            query.SubMeshCount,
            query.FirstSubMeshIndexCount);
        if (match is not null)
        {
            return match.Geometry;
        }

        ParsedBundleMesh? weakFallback = null;

        match = FindBestMatch(
            _loadedFallback,
            query.MeshName,
            query.VertexCount,
            query.SubMeshCount,
            query.FirstSubMeshIndexCount);
        if (match is not null)
        {
            if (IsExactMatch(match, query.SubMeshCount, query.FirstSubMeshIndexCount))
            {
                return match.Geometry;
            }

            weakFallback = match;
        }

        while (_nextFallbackIndex < _fallbackPaths.Count)
        {
            IReadOnlyList<ParsedBundleMesh> bundleMeshes = _index.GetOrParseBundle(_fallbackPaths[_nextFallbackIndex++], _onWarning);
            _loadedFallback.AddRange(bundleMeshes);

            match = FindBestMatch(
                bundleMeshes,
                query.MeshName,
                query.VertexCount,
                query.SubMeshCount,
                query.FirstSubMeshIndexCount);
            if (match is not null)
            {
                if (IsExactMatch(match, query.SubMeshCount, query.FirstSubMeshIndexCount))
                {
                    return match.Geometry;
                }

                weakFallback ??= match;
            }
        }

        if (weakFallback is null)
        {
            _onWarning?.Invoke(
                $"[MeshExtractor] Could not resolve non-readable mesh '{query.MeshName}' (verts={query.VertexCount}, subMeshes={query.SubMeshCount}) from loaded bundles.");
            return null;
        }

        return weakFallback.Geometry;
    }

    private static bool IsExactMatch(ParsedBundleMesh candidate, int subMeshCount, int firstIndexCount)
        => candidate.SubMeshCount == subMeshCount && candidate.FirstSubMeshIndexCount == firstIndexCount;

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

    private static ParsedBundleMesh? FindBestMatch(
        IReadOnlyList<ParsedBundleMesh> pool,
        string name,
        int vertexCount,
        int subMeshCount,
        int firstIndexCount)
    {
        ParsedBundleMesh? nameAndVertsFallback = null;
        foreach (ParsedBundleMesh candidate in pool)
        {
            if (candidate.VertexCount != vertexCount)
            {
                continue;
            }

            if (!string.Equals(candidate.Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            if (candidate.SubMeshCount == subMeshCount && candidate.FirstSubMeshIndexCount == firstIndexCount)
            {
                return candidate;
            }

            nameAndVertsFallback ??= candidate;
        }

        return nameAndVertsFallback;
    }
}
