using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using EpicManifestParser.UE;
using FModel.Views.Resources.Controls;
using FModel.Settings;
using Serilog;

namespace FModel.Framework;

public static class CacheManager
{
    public static string DataDirectory =>
        Directory.CreateDirectory(UserSettings.Default.CacheDirectory).FullName;

    public static string ChunksDirectory =>
        Directory.CreateDirectory(Path.Combine(DataDirectory, "chunks")).FullName;

    public static string ManifestsDirectory =>
        Directory.CreateDirectory(Path.Combine(DataDirectory, "manifests")).FullName;

    public static string MappingsDirectory =>
        Directory.CreateDirectory(Path.Combine(DataDirectory, "mappings")).FullName;

    public static void EnsureDirectories()
    {
        _ = ChunksDirectory;
        _ = ManifestsDirectory;
        _ = MappingsDirectory;
    }

    /// <summary>
    /// Moves cache files from their old locations into the cache folders. Runs at startup, so a failure is only logged:
    /// the files stay where they are and the next start tries again
    /// </summary>
    public static void MigrateLegacyFiles()
    {
        try
        {
            MigrateLegacyFilesCore();
        }
        catch (Exception e)
        {
            Log.Warning(e, "Could not migrate the cache files");
        }
    }

    private static void MigrateLegacyFilesCore()
    {
        EnsureDirectories();

        var movedFiles = 0;
        var skippedFiles = 0;
        var removedDuplicates = 0;
        var removedBytes = 0L;
        var sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(UserSettings.Default.OutputDirectory),
            Path.GetFullPath(DataDirectory)
        };

        foreach (var sourceDirectory in sources)
        {
            foreach (var file in new DirectoryInfo(sourceDirectory).EnumerateFiles("*", SearchOption.TopDirectoryOnly))
            {
                var destinationDirectory = GetDestinationDirectory(file.Name);
                if (destinationDirectory is null) continue;

                var destinationPath = Path.Combine(destinationDirectory, file.Name);
                if (File.Exists(destinationPath))
                {
                    // a copy migrated earlier (or downloaded again into the new folder): the leftover is only wasted space
                    if (TryDeleteDuplicate(file, destinationPath, out var removedLength))
                    {
                        // settings may still point at the leftover (e.g. a local mapping file picked before the migration)
                        UpdateMappingEndpointPath(file.FullName, destinationPath);
                        removedDuplicates++;
                        removedBytes += removedLength;
                    }
                    else
                    {
                        skippedFiles++;
                    }
                    continue;
                }

                try
                {
                    File.Move(file.FullName, destinationPath);
                    UpdateMappingEndpointPath(file.FullName, destinationPath);
                    movedFiles++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(e, "Could not migrate cache file '{CacheFile}'", file.FullName);
                }
            }
        }

        RepointMissingMappingFiles();

        if (movedFiles > 0)
            Log.Information("Migrated {CacheFileCount} cached file(s) into dedicated cache directories", movedFiles);
        if (removedDuplicates > 0)
            Log.Information("Removed {CacheFileCount} leftover cache file(s) ({Size:F0}MB) already present in the cache directories", removedDuplicates, removedBytes / 1048576.0);
        if (skippedFiles > 0)
            Log.Warning("Skipped {CacheFileCount} cache migration(s) because a different file with the same name already exists", skippedFiles);
    }

    /// <summary>
    /// Deletes <paramref name="source"/> when <paramref name="destinationPath"/> holds the same bytes. Cache files are named
    /// after their content or build, so a same named file of the same size almost always is the same file; the bytes are
    /// still compared since a mapping or manifest could differ.
    /// </summary>
    private static bool TryDeleteDuplicate(FileInfo source, string destinationPath, out long length)
    {
        length = 0;
        try
        {
            var destination = new FileInfo(destinationPath);
            // FileInfo.Delete invalidates the cached state, read the size before
            var sourceLength = source.Length;
            if (sourceLength != destination.Length || !HaveSameContent(source, destination))
                return false;

            source.Delete();
            length = sourceLength;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Debug(e, "Could not remove leftover cache file '{CacheFile}'", source.FullName);
            return false;
        }
    }

    private static bool HaveSameContent(FileInfo a, FileInfo b)
    {
        const int bufferSize = 1 << 20;
        using var streamA = new FileStream(a.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        using var streamB = new FileStream(b.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, FileOptions.SequentialScan);
        var bufferA = new byte[bufferSize];
        var bufferB = new byte[bufferSize];
        while (true)
        {
            var readA = streamA.ReadAtLeast(bufferA, bufferSize, throwOnEndOfStream: false);
            var readB = streamB.ReadAtLeast(bufferB, bufferSize, throwOnEndOfStream: false);
            if (readA != readB || !bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                return false;
            if (readA == 0)
                return true;
        }
    }

    private static string GetDestinationDirectory(string fileName)
    {
        if (fileName.EndsWith(".jmap.gz", StringComparison.OrdinalIgnoreCase))
            return MappingsDirectory;

        return Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".chunk" or ".iochunk" or ".iopart" or ".utoc" => ChunksDirectory,
            ".manifest" => ManifestsDirectory,
            ".usmap" or ".jmap" => MappingsDirectory,
            _ => null
        };
    }

    /// <summary>BuildPatch チャンクのキャッシュ名（EpicManifestParser: "{Hash:X16}_{Guid}.chunk"）。Valorant の "{Id}.chunk" とは重ならない</summary>
    private static readonly Regex _epicChunkName = new(@"^[0-9A-F]{16}_[0-9A-F]{32}\.chunk$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>IoStore オンデマンドのコンテナ TOC（CUE4Parse: "{UTocHash}.utoc"）</summary>
    private static readonly Regex _onDemandUtocName = new(@"^[0-9a-f]{40}\.utoc$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 参照されなくなってからもしばらく残す期間。別ウィンドウ（MCP セッション等）が直前のビルドを読んでいる場合や、
    // ローカルインストール（同じ chunks フォルダにオンデマンド TOC を置く）が LIVE と違うビルドの場合に備える
    private static readonly TimeSpan _chunkGracePeriod = TimeSpan.FromDays(3);
    private static readonly TimeSpan _onDemandUtocGracePeriod = TimeSpan.FromDays(14);
    private static readonly TimeSpan _manifestGracePeriod = TimeSpan.FromDays(30);
    private const int ManifestsToKeep = 6; // Fortnite と UEFN の 3 ビルド分

    private static int _pruning;

    /// <summary>
    /// Fortnite [LIVE] の読み込み後、今のビルドが使わなくなったキャッシュを裏で削除する。
    /// <list type="bullet">
    /// <item>今の Fortnite・UEFN マニフェストのどちらからも参照されない BuildPatch チャンク</item>
    /// <item>今のオンデマンド TOC から参照されないコンテナ .utoc</item>
    /// <item>新しい数個を除く古いマニフェスト</item>
    /// </list>
    /// チャンクの命名がライブラリと一致していると確認できない場合（キャッシュから1度も読めていない等）はチャンクを消さない。
    /// .iochunk/.iopart は参照元を追えないので対象外
    /// </summary>
    public static void PruneLiveCacheInBackground(ManifestChunkCache chunkCache, IReadOnlyCollection<FBuildPatchAppManifest> manifests,
        IReadOnlyCollection<string> referencedOnDemandUtocs)
    {
        if (Interlocked.CompareExchange(ref _pruning, 1, 0) != 0) return;

        var thread = new Thread(() =>
        {
            try
            {
                PruneLiveCache(chunkCache, manifests, referencedOnDemandUtocs);
            }
            catch (Exception e)
            {
                Log.Warning(e, "Failed to prune the Fortnite [LIVE] cache");
            }
            finally
            {
                Interlocked.Exchange(ref _pruning, 0);
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "LIVE cache pruning"
        };
        thread.Start();
    }

    private static void PruneLiveCache(ManifestChunkCache chunkCache, IReadOnlyCollection<FBuildPatchAppManifest> manifests,
        IReadOnlyCollection<string> referencedOnDemandUtocs)
    {
        var watch = Stopwatch.StartNew();
        var now = DateTime.UtcNow;
        var chunks = new PruneResult();
        var utocs = new PruneResult();
        var manifestFiles = new PruneResult();

        var chunkDirectory = new DirectoryInfo(ChunksDirectory);
        if (chunkCache.NamingVerified && manifests.Count > 0 && manifests.All(x => x is not null))
        {
            var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var manifest in manifests)
                foreach (var chunk in manifest.ChunkList)
                    referenced.Add(ManifestChunkCache.GetFileName(chunk));

            foreach (var file in chunkDirectory.EnumerateFiles("*.chunk"))
            {
                if (!_epicChunkName.IsMatch(file.Name) || referenced.Contains(file.Name)) continue;
                if (now - file.LastWriteTimeUtc < _chunkGracePeriod) continue;
                chunks.Delete(file);
            }
        }
        else
        {
            Log.Information("Skipped pruning BuildPatch chunks: the chunk cache naming could not be verified (hits {Hits}, misses {Misses})",
                chunkCache.Hits, chunkCache.Misses);
        }

        if (referencedOnDemandUtocs.Count > 0)
        {
            var referenced = new HashSet<string>(referencedOnDemandUtocs, StringComparer.OrdinalIgnoreCase);
            foreach (var file in chunkDirectory.EnumerateFiles("*.utoc"))
            {
                if (!_onDemandUtocName.IsMatch(file.Name) || referenced.Contains(file.Name)) continue;
                if (now - file.LastWriteTimeUtc < _onDemandUtocGracePeriod) continue;
                utocs.Delete(file);
            }
        }

        var manifestDirectory = new DirectoryInfo(ManifestsDirectory);
        var allManifests = manifestDirectory.EnumerateFiles("*.manifest").OrderByDescending(x => x.LastWriteTimeUtc).ToList();
        for (var i = 0; i < allManifests.Count; i++)
        {
            var file = allManifests[i];
            if (file.Length == 0 || (i >= ManifestsToKeep && now - file.LastWriteTimeUtc >= _manifestGracePeriod))
                manifestFiles.Delete(file);
        }
        foreach (var file in manifestDirectory.EnumerateFiles("*.manifest.tmp"))
        {
            if (now - file.LastWriteTimeUtc >= TimeSpan.FromDays(1))
                manifestFiles.Delete(file);
        }

        var freed = chunks.Bytes + utocs.Bytes + manifestFiles.Bytes;
        Log.Information(
            "Pruned the Fortnite [LIVE] cache in {Elapsed:F1}s: {Chunks} chunks ({ChunkMB:F0}MB), {Utocs} on-demand TOCs ({UtocMB:F0}MB), {Manifests} manifests ({ManifestMB:F0}MB), {Failed} failed",
            watch.Elapsed.TotalSeconds, chunks.Count, chunks.Bytes / 1048576.0, utocs.Count, utocs.Bytes / 1048576.0,
            manifestFiles.Count, manifestFiles.Bytes / 1048576.0, chunks.Failed + utocs.Failed + manifestFiles.Failed);

        if (freed >= 100L * 1024 * 1024)
        {
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"LIVEのキャッシュから今のビルドで使わないファイルを削除しました（{freed / 1073741824.0:F1}GB）", Constants.WHITE, true));
        }
    }

    private sealed class PruneResult
    {
        public int Count;
        public int Failed;
        public long Bytes;

        public void Delete(FileInfo file)
        {
            try
            {
                var length = file.Length;
                file.Delete();
                Count++;
                Bytes += length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Failed++;
                Log.Debug(e, "Could not delete cache file '{CacheFile}'", file.FullName);
            }
        }
    }

    /// <summary>
    /// Local mapping paths left pointing at a file that was migrated (or removed as a duplicate) in an earlier run: a missing
    /// file of the same name in the mappings folder is the one they meant
    /// </summary>
    private static void RepointMissingMappingFiles()
    {
        if (UserSettings.Default.PerDirectory is null) return;

        foreach (var directorySettings in UserSettings.Default.PerDirectory.Values)
        {
            if (directorySettings?.Endpoints is null) continue;

            foreach (var endpoint in directorySettings.Endpoints)
            {
                if (string.IsNullOrWhiteSpace(endpoint?.FilePath) || File.Exists(endpoint.FilePath)) continue;

                string candidate;
                try
                {
                    candidate = Path.Combine(MappingsDirectory, Path.GetFileName(endpoint.FilePath));
                }
                catch (ArgumentException)
                {
                    continue;
                }

                if (!File.Exists(candidate)) continue;
                Log.Information("Local mapping file '{OldPath}' is now '{NewPath}'", endpoint.FilePath, candidate);
                endpoint.FilePath = candidate;
            }
        }
    }

    private static void UpdateMappingEndpointPath(string oldPath, string newPath)
    {
        if (!newPath.StartsWith(MappingsDirectory, StringComparison.OrdinalIgnoreCase)) return;

        if (UserSettings.Default.PerDirectory is null) return;

        foreach (var directorySettings in UserSettings.Default.PerDirectory.Values)
        {
            if (directorySettings.Endpoints is null) continue;

            foreach (var endpoint in directorySettings.Endpoints)
            {
                if (endpoint is not null && string.Equals(endpoint.FilePath, oldPath, StringComparison.OrdinalIgnoreCase))
                    endpoint.FilePath = newPath;
            }
        }
    }
}
