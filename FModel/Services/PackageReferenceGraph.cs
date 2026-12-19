using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Pak.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.VirtualFileSystem;
using FModel.Settings;
using Newtonsoft.Json;
using Serilog;

namespace FModel.Services;

/// <summary>
/// a package as the reference graph knows it
/// <see cref="Id"/> is only known for IoStore packages, pak packages are matched by <see cref="Path"/>
/// </summary>
public readonly record struct PackageKey(FPackageId? Id, string Path)
{
    /// <summary>
    /// the name of a zen package is the engine one ("/Game/Foo/Bar"), a pak package is named after its file
    /// </summary>
    public static PackageKey From(GameFile file, IPackage package) =>
        new(package is IoPackage ? FPackageId.FromName(package.Name) : null, file.Path);
}

/// <param name="ParentIndex">index, in the queried frontier, of the package this one references</param>
public readonly record struct PackageReferencer(GameFile File, PackageKey Key, int ParentIndex);

/// <summary>
/// package to package references
/// IoStore packages are resolved from the container headers (nothing is loaded), pak and loose packages from their import maps
/// </summary>
public sealed class PackageReferenceGraph
{
    private static readonly ConditionalWeakTable<AbstractVfsFileProvider, PackageReferenceGraph> _cache = new();
    private static readonly object _cacheLock = new();

    private readonly AbstractVfsFileProvider _provider;
    private readonly int _mountedCount;
    private readonly int _fileCount;
    private readonly object _legacyLock = new();
    private IoStoreReader[] _readers;
    private volatile LegacyIndex _legacy;
    private Task _legacyTask;
    private int _legacyDone;
    private int _legacyTotal;

    private PackageReferenceGraph(AbstractVfsFileProvider provider)
    {
        _provider = provider;
        _mountedCount = provider.MountedVfs.Count;
        _fileCount = provider.Files.Count;
    }

    /// <summary>
    /// the graph of the provider, rebuilt when archives were mounted since
    /// </summary>
    public static PackageReferenceGraph Get(AbstractVfsFileProvider provider)
    {
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(provider, out var graph) &&
                graph._mountedCount == provider.MountedVfs.Count && graph._fileCount == provider.Files.Count)
                return graph;

            graph = new PackageReferenceGraph(provider);
            _cache.AddOrUpdate(provider, graph);
            return graph;
        }
    }

    /// <summary>
    /// containers whose header can be read without a download
    /// the header of an on-demand container is fetched from the CDN when first read, a full scan would hang on it
    /// </summary>
    private IoStoreReader[] Readers => _readers ??= _provider.MountedVfs.OfType<IoStoreReader>()
        .Where(r => r is not IoStoreOnDemandReader)
        .Where(r =>
        {
            try
            {
                return r.ContainerHeader is { StoreEntries.Length: > 0 };
            }
            catch (Exception e)
            {
                Log.Debug(e, "Failed to read the container header of {Name}", r.Name);
                return false;
            }
        })
        .ToArray();

    private static bool IsIoStoreFile(GameFile file) => file is VfsEntry { Vfs: IoStoreReader };

    private static bool IsOnDemand(GameFile file) => file is VfsEntry { Vfs: IoStoreOnDemandReader };

    #region dependencies

    /// <summary>
    /// packages <paramref name="file"/> imports, the loaded <paramref name="package"/> gives its name and import map
    /// </summary>
    public List<GameFile> GetHardDependencies(GameFile file, IPackage package)
    {
        var result = new List<GameFile>();
        switch (package)
        {
            case IoPackage ioPackage:
            {
                if (file is not VfsEntry { Vfs: IoStoreReader reader }) break;

                // the header was read when the package was loaded, even for an on-demand container
                var header = reader.ContainerHeader;
                if (header is not { StoreEntries.Length: > 0 }) break;

                var index = Array.IndexOf(header.PackageIds, FPackageId.FromName(ioPackage.Name));
                if (index < 0) break;

                foreach (var imported in header.StoreEntries[index].ImportedPackages)
                {
                    if (TryResolve(imported, reader, out var dependency))
                        result.Add(dependency);
                }
                break;
            }
            case Package legacy:
            {
                foreach (var import in legacy.ImportMap)
                {
                    if (import.ClassName.Text != "Package") continue;
                    if (TryResolve(import.ObjectName.Text, out var dependency))
                        result.Add(dependency);
                }
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// soft object paths found in the exports, these aren't in the container headers or the import maps
    /// </summary>
    public List<GameFile> GetSoftDependencies(IPackage package)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // walk the json the properties tab shows without building the text
            JsonSerializer.CreateDefault().Serialize(new SoftPathCollector(paths), package.GetExports());
        }
        catch (Exception e)
        {
            Log.Debug(e, "Failed to read the soft references of {Name}", package.Name);
        }

        var result = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
        var packageNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            // "/Game/Foo/Bar.Bar:SubObject" or "/Game/Foo/Bar.0"
            var dot = path.IndexOf('.');
            var packageName = dot > 0 ? path[..dot] : path;
            if (packageName.Equals(package.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (packageName.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!packageNames.Add(packageName)) continue;

            if (TryResolve(packageName, out var file))
                result.TryAdd(file.Path, file);
        }

        return result.Values.ToList();
    }

    private bool TryResolve(FPackageId id, IoStoreReader fallbackReader, out GameFile file)
    {
        if (_provider.FilesById.TryGetValue(id, out file)) return true;
        return fallbackReader != null && fallbackReader.PackageIdIndex.TryGetValue(id, out file);
    }

    private bool TryResolve(string packageName, out GameFile file)
    {
        file = null;
        if (string.IsNullOrEmpty(packageName)) return false;

        // the id lookup avoids FixPath for the common IoStore case
        if (_provider.FilesById.TryGetValue(FPackageId.FromName(packageName), out file)) return true;

        var path = packageName.TrimStart('/');
        return _provider.TryGetGameFile(path + ".uasset", out file) || _provider.TryGetGameFile(path + ".umap", out file);
    }

    #endregion

    #region referencers

    /// <summary>
    /// packages importing any of <paramref name="frontier"/>, one pass over every container header
    /// a package importing several of them is returned once, attached to the first one
    /// </summary>
    /// <param name="includeLegacy">
    /// false to only look at the container headers: the pak index can take minutes to build the first time,
    /// a caller that can't wait asks <see cref="EnsureLegacyIndexAsync"/> and searches again once it's done
    /// </param>
    public List<PackageReferencer> FindReferencers(IReadOnlyList<PackageKey> frontier, IProgress<string> progress, CancellationToken cancellationToken,
        bool includeLegacy = true)
    {
        var ids = new Dictionary<FPackageId, int>();
        var paths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < frontier.Count; i++)
        {
            if (frontier[i].Id is { } id) ids.TryAdd(id, i);
            if (!string.IsNullOrEmpty(frontier[i].Path)) paths.TryAdd(frontier[i].Path, i);
        }

        var found = new Dictionary<string, PackageReferencer>(StringComparer.OrdinalIgnoreCase);
        void Add(PackageReferencer referencer)
        {
            if (!found.TryGetValue(referencer.File.Path, out var existing) || referencer.ParentIndex < existing.ParentIndex)
                found[referencer.File.Path] = referencer;
        }

        if (ids.Count > 0)
        {
            var hits = new ConcurrentBag<(FPackageId Id, int Parent, IoStoreReader Reader)>();
            Parallel.ForEach(Readers, new ParallelOptions { CancellationToken = cancellationToken }, reader =>
            {
                var header = reader.ContainerHeader!;
                for (var i = 0; i < header.StoreEntries.Length; i++)
                {
                    var parent = int.MaxValue;
                    foreach (var imported in header.StoreEntries[i].ImportedPackages)
                    {
                        if (ids.TryGetValue(imported, out var index) && index < parent)
                            parent = index;
                    }

                    if (parent != int.MaxValue)
                        hits.Add((header.PackageIds[i], parent, reader));
                }
            });

            foreach (var (id, parent, reader) in hits)
            {
                if (!TryResolve(id, reader, out var file)) continue;
                // an asset patched into an on-demand container is still known locally, prefer that copy
                if (IsOnDemand(file) && reader.PackageIdIndex.TryGetValue(id, out var local)) file = local;
                Add(new PackageReferencer(file, new PackageKey(id, file.Path), parent));
            }
        }

        if (paths.Count > 0 && includeLegacy)
        {
            var legacy = WaitForLegacyIndex(progress, cancellationToken);
            foreach (var (path, parent) in paths)
            {
                if (!legacy.Referencers.TryGetValue(path, out var referencers)) continue;
                foreach (var index in referencers)
                {
                    var file = legacy.Packages[index];
                    Add(new PackageReferencer(file, new PackageKey(null, file.Path), parent));
                }
            }
        }

        return found.Values.OrderBy(r => r.ParentIndex).ThenBy(r => r.File.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private sealed class LegacyIndex
    {
        public required List<GameFile> Packages { get; init; }
        /// <summary>path of the imported package file -> indexes in <see cref="Packages"/></summary>
        public required Dictionary<string, List<int>> Referencers { get; init; }
    }

    /// <summary>whether the pak index is built, referencer searches then answer at once</summary>
    public bool IsLegacyIndexReady => _legacy != null;

    /// <summary>packages read so far and to read while the pak index is built</summary>
    public (int Done, int Total) LegacyIndexProgress => (Volatile.Read(ref _legacyDone), Volatile.Read(ref _legacyTotal));

    /// <summary>
    /// builds the pak index once, in the background
    /// it doesn't belong to whoever asked first: closing the reference viewer or searching again doesn't throw the work away,
    /// it is canceled from the background tasks list
    /// </summary>
    public Task EnsureLegacyIndexAsync()
    {
        lock (_legacyLock)
        {
            if (_legacy != null) return Task.CompletedTask;
            if (_legacyTask is { IsFaulted: false, IsCanceled: false }) return _legacyTask;

            var cts = new CancellationTokenSource();
            var title = System.Windows.Application.Current?.TryFindResource("UI_RefChain_IndexJob") as string ?? "Referencer index";
            Volatile.Write(ref _legacyDone, 0);
            Volatile.Write(ref _legacyTotal, 0);
            _legacyTask = Task.Run(() =>
            {
                using var job = BackgroundJobs.Start(title, cts, () =>
                {
                    var (done, total) = LegacyIndexProgress;
                    return total > 0 ? $"{done:N0} / {total:N0}" : null;
                });
                BuildLegacyIndex(cts.Token);
            });
            return _legacyTask;
        }
    }

    private LegacyIndex WaitForLegacyIndex(IProgress<string> progress, CancellationToken cancellationToken)
    {
        var task = EnsureLegacyIndexAsync();
        var format = System.Windows.Application.Current?.TryFindResource("UI_RefChain_IndexingPackages") as string ?? "Indexing pak packages ({0}/{1})";
        while (!task.IsCompleted)
        {
            // WaitAny doesn't throw for a failed build, GetResult below gives its own exception
            Task.WaitAny([task], 500, cancellationToken);
            var (done, total) = LegacyIndexProgress;
            if (total > 0) progress?.Report(string.Format(format, done, total));
        }

        task.GetAwaiter().GetResult(); // the failure of the build, if any
        return _legacy;
    }

    /// <summary>
    /// pak and loose packages have no container header, their import maps are read once per provider
    /// reading them all takes from seconds to minutes (Fortnite's UEFN pak has 200,000 packages),
    /// so the imports are kept in the cache folder and read back while the same files are mounted
    /// </summary>
    private void BuildLegacyIndex(CancellationToken cancellationToken)
    {
        {
            var files = new Dictionary<string, GameFile>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in _provider.Files.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.IsUePackage && !IsIoStoreFile(file))
                    files.TryAdd(file.Path, file);
            }

            // sorted, the cache is matched to the files by position
            var list = files.Values.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            var cachePath = list.Length > 0 ? GetIndexCachePath(list) : null;
            var imports = ReadIndexCache(cachePath, list.Length);
            if (imports == null)
            {
                imports = new string[list.Length][];
                if (list.Length > 0)
                {
                    Volatile.Write(ref _legacyTotal, list.Length);
                    Parallel.For(0, list.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
                    {
                        imports[i] = ReadImports(list[i]);
                        Interlocked.Increment(ref _legacyDone);
                    });
                    WriteIndexCache(cachePath, imports);
                }
            }

            // imports name the engine package ("/Game/Foo/Bar") while a pak package is named after its file,
            // the index is keyed by the file each import resolves to
            var names = imports.Where(x => x != null).SelectMany(x => x)
                .Where(x => !x.StartsWith("/Script/", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var resolvedPaths = new string[names.Length];
            Parallel.For(0, names.Length, new ParallelOptions { CancellationToken = cancellationToken }, i =>
                resolvedPaths[i] = TryResolve(names[i], out var file) ? file.Path : null);
            var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < names.Length; i++)
                resolved[names[i]] = resolvedPaths[i];

            var packages = new List<GameFile>();
            var referencers = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Length; i++)
            {
                if (imports[i] == null) continue;
                cancellationToken.ThrowIfCancellationRequested();

                var index = packages.Count;
                packages.Add(list[i]);
                foreach (var imported in imports[i])
                {
                    if (!resolved.TryGetValue(imported, out var path) || path == null) continue;

                    if (!referencers.TryGetValue(path, out var indexes))
                        referencers[path] = indexes = [];
                    if (indexes.Count == 0 || indexes[^1] != index) indexes.Add(index);
                }
            }

            _legacy = new LegacyIndex { Packages = packages, Referencers = referencers };
        }
    }

    /// <summary>
    /// the packages <paramref name="file"/> imports, null when it can't be read
    /// the import map is in the .uasset, the .uexp only holds the exports and isn't read
    /// </summary>
    private string[] ReadImports(GameFile file)
    {
        try
        {
            IPackage package = file is FPakEntry or VersionedGameFile
                ? new Package(file.CreateReader(), null, (Func<FByteBulkDataHeader?, FArchive?>) null, null, _provider, true, (file as VfsEntry)?.Vfs.Name)
                : _provider.TryLoadPackage(file, out var loaded) ? loaded : null;
            if (package is Package legacy)
            {
                return legacy.ImportMap
                    .Where(import => import.ClassName.Text == "Package")
                    .Select(import => import.ObjectName.Text)
                    .ToArray();
            }
        }
        catch (Exception e)
        {
            Log.Debug(e, "Failed to read the imports of {Path}", file.Path);
        }

        return null;
    }

    #region index cache

    private const int IndexCacheVersion = 1;
    private const int IndexCacheKept = 4;

    /// <summary>named after the files indexed, a file whose size or place in its archive changed gives another name</summary>
    private static string GetIndexCachePath(GameFile[] files)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"v{IndexCacheVersion}\n"));
        foreach (var file in files)
            hash.AppendData(Encoding.UTF8.GetBytes($"{file.Path}|{file.Size}|{(file as VfsEntry)?.Offset}|{(file as VfsEntry)?.Vfs.Name}\n"));

        var name = Convert.ToHexString(hash.GetHashAndReset())[..32];
        return Path.Combine(UserSettings.Default.CacheDirectory, "ReferenceIndex", $"{name}.bin");
    }

    private static string[][] ReadIndexCache(string path, int count)
    {
        if (path == null || !File.Exists(path)) return null;

        try
        {
            using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (reader.ReadInt32() != IndexCacheVersion || reader.ReadInt32() != count) return null;

            var names = new string[reader.ReadInt32()];
            for (var i = 0; i < names.Length; i++)
                names[i] = reader.ReadString();

            var imports = new string[count][];
            for (var i = 0; i < count; i++)
            {
                var length = reader.ReadInt32();
                if (length < 0) continue; // the package couldn't be read

                imports[i] = new string[length];
                for (var j = 0; j < length; j++)
                    imports[i][j] = names[reader.ReadInt32()];
            }

            return imports;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to read the reference index {Path}", path);
            return null;
        }
    }

    private static void WriteIndexCache(string path, string[][] imports)
    {
        if (path == null) return;

        try
        {
            var directory = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);

            var names = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var name in imports.Where(x => x != null).SelectMany(x => x))
                names.TryAdd(name, names.Count);

            // written next to it first, a cut write never leaves a broken index behind
            var temporary = path + ".tmp";
            using (var stream = new GZipStream(File.Create(temporary), CompressionLevel.Fastest))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(IndexCacheVersion);
                writer.Write(imports.Length);
                writer.Write(names.Count);
                foreach (var name in names.Keys)
                    writer.Write(name);

                foreach (var packageImports in imports)
                {
                    writer.Write(packageImports?.Length ?? -1);
                    foreach (var name in packageImports ?? [])
                        writer.Write(names[name]);
                }
            }
            File.Move(temporary, path, true);

            // one index per set of mounted files, keep the latest few
            foreach (var old in new DirectoryInfo(directory).GetFiles("*.bin").OrderByDescending(f => f.LastWriteTimeUtc).Skip(IndexCacheKept))
                old.Delete();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Failed to write the reference index {Path}", path);
        }
    }

    #endregion

    #endregion

    /// <summary>
    /// receives the json of the exports and keeps the soft object paths, nothing is written
    /// </summary>
    private sealed class SoftPathCollector(HashSet<string> paths) : JsonWriter
    {
        private bool _capture;

        public override void WritePropertyName(string name)
        {
            base.WritePropertyName(name);
            _capture = name is "AssetPathName" or "ObjectPath";
        }

        public override void WriteStartObject()
        {
            base.WriteStartObject();
            _capture = false;
        }

        public override void WriteStartArray()
        {
            base.WriteStartArray();
            _capture = false;
        }

        public override void WriteValue(string value)
        {
            base.WriteValue(value);
            if (_capture && !string.IsNullOrEmpty(value) && value[0] == '/' && value != "None")
                paths.Add(value);
            _capture = false;
        }

        public override void Flush() { }
    }
}
