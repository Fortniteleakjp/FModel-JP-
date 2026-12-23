using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdonisUI.Controls;
using CUE4Parse;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.GameTypes.ACE8.Assets.Exports;
using CUE4Parse.GameTypes.ACE8.Encryption;
using CUE4Parse.GameTypes.Aion2.Objects;
using CUE4Parse.GameTypes.AoC.Objects;
using CUE4Parse.GameTypes.AshEchoes.FileProvider;
using CUE4Parse.GameTypes.Borderlands3.Assets.Exports;
using CUE4Parse.GameTypes.Borderlands4.Assets.Exports;
using CUE4Parse.GameTypes.Borderlands4.Wwise;
using CUE4Parse.GameTypes.CinderCity.FileProvider;
using CUE4Parse.GameTypes.DFHO.Assets.Objects;
using CUE4Parse.GameTypes.Dawnwalker.Assets.Exports;
using CUE4Parse.GameTypes.HonorOfKings.FileProvider;
using CUE4Parse.GameTypes.KRD.Assets.Exports;
using CUE4Parse.GameTypes.LegoBatman.Assets;
using CUE4Parse.GameTypes.LordOfMysteries.FileProvider;
using CUE4Parse.GameTypes.MarchOfGiants.FileProvider;
using CUE4Parse.GameTypes.Nascar.Assets.Exports;
using CUE4Parse.GameTypes.SMG.UE4.Assets.Exports.Wwise;
using CUE4Parse.GameTypes.SquareEnix.UE4.Assets.Exports;
using CUE4Parse.GameTypes.Tencent.RocoKingdomWorld.Assets.Objects;
using CUE4Parse.GameTypes.Theia.FileProvider;
using CUE4Parse.GameTypes.WarnerBros.GothamKnights.Assets.Exports.Wwise;
using CUE4Parse.MappingsProvider;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.AssetRegistry;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.Criware;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Fmod;
using CUE4Parse.UE4.Assets.Exports.GeometryCollection;
using CUE4Parse.UE4.Assets.Exports.HairStrands;
using CUE4Parse.UE4.Assets.Exports.Houdini;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.Paper2D;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Exports.Verse;
using CUE4Parse.UE4.Assets.Exports.Wwise;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.BinaryConfig;
using CUE4Parse.UE4.Criware;
using CUE4Parse.UE4.Criware.Readers;
using CUE4Parse.UE4.FMod;
using CUE4Parse.UE4.GameFeatures;
using CUE4Parse.UE4.IO;
using CUE4Parse.UE4.Localization;
using CUE4Parse.UE4.Lua.unluac;
using CUE4Parse.UE4.Objects.Core.Serialization;
using CUE4Parse.UE4.Objects.Engine;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Objects.UObject.Editor;
using CUE4Parse.UE4.Oodle.Objects;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Shaders;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.Wwise;
using CUE4Parse.Utils;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Sounds;
using EpicManifestParser;
using EpicManifestParser.UE;
using FModel.Api;
using FModel.Creator;
using FModel.Extensions;
using FModel.Framework;
using FModel.Integrations;
using FModel.Services;
using FModel.Services.Verse;
using FModel.Services.Athena;
using FModel.Settings;
using FModel.Views;
using FModel.Views.Resources.Controls;
using FModel.ViewModels.WidgetDesigner;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Serilog;
using SkiaSharp;
using Svg.Skia;
using UE4Config.Parsing;
using static CUE4Parse.UE4.Versions.EGame;
using Application = System.Windows.Application;
using FGuid = CUE4Parse.UE4.Objects.Core.Misc.FGuid;

namespace FModel.ViewModels;

public partial class CUE4ParseViewModel : ViewModel
{
    private const int PackageCacheCapacity = 128;

    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;
    private ApiClient _api => ApplicationService.Api;
    private readonly UePackageCache _packageCache = new(PackageCacheCapacity);
    private readonly Regex _fnLiveRegex = new(@"^FortniteGame[/\\]Content[/\\]Paks[/\\]",
        RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HttpClient _chunkClient = ManifestParseOptions.CreateDefaultClient();
    private string _appliedLocalMappingPath;

    public AbstractVfsFileProvider Provider { get; }
    public GameDirectoryViewModel GameDirectory { get; }
    public AssetsFolderViewModel AssetsFolder { get; }
    public SearchViewModel SearchVm { get; }
    public SearchViewModel RefVm { get; }
    public TabControlViewModel TabControl { get; }
    public ConfigIni IoStoreOnDemand { get; }
    private Lazy<WwiseProvider> _wwiseProviderLazy;
    public WwiseProvider WwiseProvider => _wwiseProviderLazy.Value;
    private Lazy<FModProvider> _fmodProviderLazy;
    public FModProvider FmodProvider => _fmodProviderLazy?.Value;
    private Lazy<CriWareProvider> _criWareProviderLazy;
    public CriWareProvider CriWareProvider => _criWareProviderLazy?.Value;
    public ConcurrentBag<string> UnknownExtensions = [];

    public int ExportedCount;
    public int FailedExportCount;

    public CUE4ParseViewModel()
    {
        var currentDir = UserSettings.Default.CurrentDir;
        var gameDirectory = currentDir.GameDirectory;
        var versionContainer = new VersionContainer(
            game: currentDir.UeVersion, platform: currentDir.TexturePlatform,
            customVersions: new FCustomVersionContainer(currentDir.Versioning.CustomVersions),
            optionOverrides: currentDir.Versioning.Options,
            mapStructTypesOverrides: currentDir.Versioning.MapStructTypes);
        var pathComparer = StringComparer.OrdinalIgnoreCase;

        switch (gameDirectory)
        {
            case var package when AndroidPackage.IsPackage(package):
                Provider = new ApkFileProvider(package, versionContainer, pathComparer);
                break;
            case Constants._FN_LIVE_TRIGGER:
            {
                Provider = new StreamedFileProvider("FortniteLive", versionContainer, pathComparer);
                break;
            }
            case Constants._VAL_LIVE_TRIGGER:
            {
                Provider = new StreamedFileProvider("ValorantLive", versionContainer, pathComparer);
                break;
            }
            default:
            {
                Provider = CreateLocalProvider(gameDirectory, versionContainer, pathComparer);
                break;
            }
        }

        Provider.ReadScriptData = UserSettings.Default.ReadScriptData;
        Provider.ReadShaderMaps = UserSettings.Default.ReadShaderMaps;
        Provider.ReadNaniteData = true;
        PropertyUtil.SearchPropertyInTemplate = true; // search template properties when looking for a prop via GetOrDefault and cie

        GameDirectory = new GameDirectoryViewModel();
        AssetsFolder = new AssetsFolderViewModel();
        SearchVm = new SearchViewModel("Search");
        RefVm = new SearchViewModel("References");
        TabControl = new TabControlViewModel();
        IoStoreOnDemand = new ConfigIni(nameof(IoStoreOnDemand));
    }

    /// <summary>
    /// the provider of a local installation, picked by game the same way for the main window and for
    /// the extra games the MCP server opens (<see cref="Services.Mcp.FModelMcpService"/>)
    /// </summary>
    public static AbstractVfsFileProvider CreateLocalProvider(string gameDirectory, VersionContainer versionContainer, StringComparer pathComparer)
    {
        return versionContainer.Game switch
        {
            GAME_StateOfDecay2 => new DefaultFileProvider(new DirectoryInfo(gameDirectory),
            [
                new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\StateOfDecay2\\Saved\\Paks"),
                new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\StateOfDecay2\\Saved\\DisabledPaks")
            ], SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_DeadByDaylight => new DefaultFileProvider(new DirectoryInfo(gameDirectory),
            [
                new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) + "\\DeadByDaylight\\Saved\\PersistentDownloadDir\\DynamicContent")
            ], SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_AshEchoes => new AEDefaultFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_BlackStigma => new DefaultFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, StringComparer.Ordinal),
            GAME_HonorofKingsWorld => new HoKWDefaultFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_LordOfMysteries => new LoMDefaultFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_ArcRaiders or GAME_Highguard or GAME_MARVELTokonFightingSouls => new TheiaFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_MarchofGiants => new MogFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            GAME_CinderCity => new CinderCityFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer),
            _ => new DefaultFileProvider(gameDirectory, SearchOption.AllDirectories, versionContainer, pathComparer)
        };
    }

    public async Task Initialize()
    {
        await _threadWorkerView.Begin(cancellationToken =>
        {
            Provider.OnDemandOptions = new IoStoreOnDemandOptions
            {
                ChunkHostUri = new Uri("https://egdownload.fastly-edge.com/", UriKind.Absolute),
                ChunkCacheDirectory = new DirectoryInfo(CacheService.ChunksDirectory),
                DownloaderClient = _chunkClient
            };

            switch (Provider)
            {
                case StreamedFileProvider p:
                    switch (p.LiveGame)
                    {
                        case "FortniteLive":
                        {
                            var manifestInfo = _api.EpicApi.GetManifest(cancellationToken);
                            if (manifestInfo is null)
                            {
                                throw new FileLoadException("Could not load latest Fortnite manifest, you may have to switch to your local installation.");
                            }

                            var manifestOptions = CreateFortniteLiveManifestOptions();
                            var chunkCache = new ManifestChunkCache(CacheService.ChunksDirectory);
                            var onDemandUtocs = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

                            var startTs = Stopwatch.GetTimestamp();

                            // The UEFN manifest is served by a different endpoint and is unrelated to the Fortnite
                            // one, so fetch it and register its archives while the (far larger) Fortnite manifest is
                            // downloaded, parsed and registered. It gets its own options instance because a manifest
                            // keeps using them to stream chunks long after parsing.
                            var uefnTask = Task.Run(async () =>
                            {
                                var uefn = await LoadUefnManifestAsync(cancellationToken).ConfigureAwait(false);
                                var uefnStartTs = Stopwatch.GetTimestamp();
                                if (uefn != null)
                                    RegisterFortniteLiveArchives(p, uefn, chunkCache, onDemandUtocs, cancellationToken);
                                return (Manifest: uefn, Ready: Stopwatch.GetElapsedTime(startTs), Register: Stopwatch.GetElapsedTime(uefnStartTs));
                            }, cancellationToken);

                            FBuildPatchAppManifest manifest;

                            try
                            {
                                (manifest, _) = manifestInfo.DownloadAndParseAsync(manifestOptions,
                                    cancellationToken: cancellationToken,
                                    elementDownloadPredicate: static x => x.Uri.Host is "egdownload.fastly-edge.com" or "epicgames-download1.akamaized.net" or "download.epicgames.com"
                                ).GetAwaiter().GetResult();
                                LiveBuildVersion = manifest.Meta?.BuildVersion;
                            }
                            catch (HttpRequestException ex)
                            {
                                Log.Error("Failed to download manifest ({ManifestUri})", ex.Data["ManifestUri"]?.ToString() ?? "");
                                ObserveFaultedTask(uefnTask);
                                throw;
                            }
                            catch
                            {
                                ObserveFaultedTask(uefnTask);
                                throw;
                            }

                            var manifestTs = Stopwatch.GetElapsedTime(startTs);

                            try
                            {
                                if (manifest.TryFindFile("Cloud/IoStoreOnDemand.ini", out var ioStoreOnDemandFile))
                                {
                                    using var iniStream = new ManifestChunkStream(ioStoreOnDemandFile, chunkCache);
                                    IoStoreOnDemand.Read(new StreamReader(iniStream));
                                }

                                RegisterFortniteLiveArchives(p, manifest, chunkCache, onDemandUtocs, cancellationToken);
                            }
                            catch
                            {
                                ObserveFaultedTask(uefnTask);
                                throw;
                            }

                            var archivesTs = Stopwatch.GetElapsedTime(startTs);

                            var uefn = uefnTask.GetAwaiter().GetResult();

                            var elapsedTime = Stopwatch.GetElapsedTime(startTs);
                            Log.Information(
                                "Fortnite [LIVE] timings: manifest {Manifest:F1}ms, archives {Archives:F1}ms, UEFN registered {UefnRegister:F1}ms (ready at {UefnReady:F1}ms), total {Total:F1}ms | chunk cache hits {Hits}, misses {Misses}",
                                manifestTs.TotalMilliseconds, (archivesTs - manifestTs).TotalMilliseconds,
                                uefn.Register.TotalMilliseconds, uefn.Ready.TotalMilliseconds, elapsedTime.TotalMilliseconds,
                                chunkCache.Hits, chunkCache.Misses);
                            FLogger.Append(ELog.Information, () =>
                                FLogger.Text($"Fortnite [LIVE] has been loaded successfully in {elapsedTime.TotalMilliseconds:F1}ms", Constants.WHITE, true));

                            CacheService.PruneLiveCacheInBackground(chunkCache, [manifest, uefn.Manifest], onDemandUtocs.Keys.ToArray());
                            break;
                        }
                        case "ValorantLive":
                        {
                            var manifest = _api.ValorantApi.GetManifest(cancellationToken);
                            if (manifest == null)
                            {
                                throw new Exception("Could not load latest Valorant manifest, you may have to switch to your local installation.");
                            }

                            Parallel.ForEach(manifest.Paks, pak =>
                            {
                                p.RegisterVfs(pak.GetFullName(), [pak.GetStream(manifest)]);
                            });

                            FLogger.Append(ELog.Information, () =>
                                FLogger.Text($"Valorant '{manifest.Header.GameVersion}' has been loaded successfully", Constants.WHITE, true));
                            break;
                        }
                    }

                    break;
                case DefaultFileProvider:
                {
                    var ioStoreOnDemandPath = Path.Combine(UserSettings.Default.GameDirectory, "..\\..\\..\\Cloud\\IoStoreOnDemand.ini");
                    if (File.Exists(ioStoreOnDemandPath))
                    {
                        using var s = new StreamReader(ioStoreOnDemandPath);
                        IoStoreOnDemand.Read(s);
                    }
                    break;
                }
            }

            Provider.Initialize();
            GameDirectory.AddLooseFiles(Provider.LooseFileCount);
            GameDirectory.FlushPendingChanges();
            _wwiseProviderLazy = new Lazy<WwiseProvider>(() => new WwiseProvider(Provider, UserSettings.Default.GameDirectory));
            _fmodProviderLazy = new Lazy<FModProvider>(() => new FModProvider(Provider, UserSettings.Default.GameDirectory));
            _criWareProviderLazy = new Lazy<CriWareProvider>(() => new CriWareProvider(Provider, UserSettings.Default.GameDirectory));
            Log.Information($"{Provider.Versions.Game} ({Provider.Versions.Platform}) | Archives: x{Provider.UnloadedVfs.Count} | AES: x{Provider.RequiredKeys.Count} | Loose Files: x{Provider.Files.Count}");
        });
    }

    private ManifestParseOptions CreateFortniteLiveManifestOptions() => new()
    {
        ChunkCacheDirectory = CacheService.ChunksDirectory,
        ManifestCacheDirectory = CacheService.ManifestsDirectory,
        ChunkBaseUrl = "https://egdownload.fastly-edge.com/Builds/Fortnite/CloudDir/",
        Decompressor = Compression.Decompressor,
        Client = _chunkClient,
        CacheChunksAsIs = false
    };

    /// <summary>
    /// Keeps a background task's exception from resurfacing as an unobserved task exception when the
    /// caller already failed for another reason.
    /// </summary>
    private static void ObserveFaultedTask(Task task)
        => task.ContinueWith(static t => Log.Debug(t.Exception, "Background manifest task failed"),
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    /// <summary>
    /// UEFN (Fortnite_Studio) のマニフェスト。URL のファイル名がマニフェスト ID（内容ごとに固有）なので、
    /// それをキーにキャッシュして同じビルドなら毎回のダウンロード（約2.6MB）を省く
    /// </summary>
    private async Task<FBuildPatchAppManifest> LoadUefnManifestAsync(CancellationToken cancellationToken)
    {
        var manifests = await _api.DillyApi.GetManifestsAsync(cancellationToken).ConfigureAwait(false);
        var downloadUrl = manifests?.FirstOrDefault(x => x.AppName == "Fortnite_Studio")?.DownloadUrl;
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log.Warning("The UEFN manifest is unavailable. Only the Fortnite game archives will be loaded.");
            return null;
        }

        string cachePath = null;
        if (Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
        {
            var fileName = Path.GetFileName(uri.AbsolutePath);
            if (fileName.Length > 20 && fileName.EndsWith(".manifest", StringComparison.OrdinalIgnoreCase) &&
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                cachePath = Path.Combine(CacheService.ManifestsDirectory, fileName);
        }

        if (cachePath is not null && File.Exists(cachePath))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(cachePath, cancellationToken).ConfigureAwait(false);
                var manifest = FBuildPatchAppManifest.Deserialize(cached, CreateFortniteLiveManifestOptions());
                try { File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow); } // キャッシュ整理で「使用中」と分かるように
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* 整理で消えても次回取り直すだけ */ }
                return manifest;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warning(e, "Cached UEFN manifest '{CachePath}' could not be used, downloading it again", cachePath);
            }
        }

        var manifestBytes = await _chunkClient.GetByteArrayAsync(downloadUrl, cancellationToken).ConfigureAwait(false);
        var result = FBuildPatchAppManifest.Deserialize(manifestBytes, CreateFortniteLiveManifestOptions());

        if (cachePath is not null)
        {
            var tempPath = cachePath + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(tempPath, manifestBytes, cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, cachePath, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning(e, "Could not cache the UEFN manifest to '{CachePath}'", cachePath);
                try { File.Delete(tempPath); } catch { /* 片付けられなくても次回上書きされる */ }
            }
        }

        return result;
    }

    private void RegisterFortniteLiveArchives(StreamedFileProvider provider, FBuildPatchAppManifest manifest,
        ManifestChunkCache chunkCache, ConcurrentDictionary<string, byte> onDemandUtocs, CancellationToken cancellationToken)
    {
        var archiveFiles = manifest.Files.Where(x =>
            _fnLiveRegex.IsMatch(x.FileName) &&
            (x.FileName.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) ||
             x.FileName.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase) ||
             x.FileName.EndsWith(".uondemandtoc", StringComparison.OrdinalIgnoreCase))).ToList();

        // Archives are read through ManifestChunkStream: cached chunks are read synchronously from open handles
        // (no thread-pool hop per read), and missing chunks of one read are downloaded in parallel. Registering is
        // still mostly waiting on those downloads on a fresh build, so allow more concurrency than the core count.
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Max(Environment.ProcessorCount, 16)
        };

        Parallel.ForEach(archiveFiles.Where(x => !x.FileName.EndsWith(".uondemandtoc", StringComparison.OrdinalIgnoreCase)),
            parallelOptions, fileManifest =>
            {
                provider.RegisterVfs(fileManifest.FileName, [new ManifestChunkStream(fileManifest, chunkCache)],
                    it => new FRandomAccessStreamArchive(it, new ManifestChunkStream(manifest.FindFile(it)!, chunkCache), provider.Versions));
            });

        // V2 on-demand TOCs are large and span many BuildPatch chunks. Read each one whole (missing chunks are fetched
        // in parallel) and register it from memory so the on-demand containers remain available.
        var onDemandTocs = archiveFiles
            .Where(x => x.FileName.EndsWith(".uondemandtoc", StringComparison.OrdinalIgnoreCase)).ToList();
        if (onDemandTocs.Count == 0)
            return;

        var tocParallelOptions = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Min(onDemandTocs.Count, 4)
        };

        Parallel.ForEach(onDemandTocs, tocParallelOptions, fileManifest =>
        {
            byte[] data;
            using (var stream = new ManifestChunkStream(fileManifest, chunkCache))
                data = stream.ReadAllBytes();

            using var archive = new FByteArchive(fileManifest.FileName, data, provider.Versions);
            var chunkToc = new IoChunkToc(archive);
            // the container .utoc files CUE4Parse caches for this TOC, kept when the chunk cache is pruned
            foreach (var container in chunkToc.OnDemandToc.Containers)
                onDemandUtocs.TryAdd($"{container.UTocHash.ToString().ToLowerInvariant()}.utoc", 0);
            provider.RegisterVfs(chunkToc);
        });
    }

    /// <summary>
    /// load virtual files system from GameDirectory
    /// </summary>
    /// <returns></returns>
    public void LoadVfs(IEnumerable<KeyValuePair<FGuid, FAesKey>> aesKeys)
    {
        _packageCache.Clear();
        Provider.SubmitKeys(aesKeys);
        Provider.PostMount();
        GameDirectory.FlushPendingChanges();

        var aesMax = Provider.RequiredKeys.Count + Provider.Keys.Count;
        var archiveMax = Provider.UnloadedVfs.Count + Provider.MountedVfs.Count;
        Log.Information($"Project: {Provider.ProjectName} | Mounted: {Provider.MountedVfs.Count}/{archiveMax} | AES: {Provider.Keys.Count}/{aesMax} | Files: x{Provider.Files.Count}");
    }

    public void ClearProvider()
    {
        _packageCache.Clear();
        if (Provider == null) return;

        AssetsFolder.Clear();
        SearchVm.Clear();
        AthenaExportQueue.Clear(); // 古いプロバイダのアセットが残らないように
        Helper.CloseWindow<AdonisWindow>("Search For Packages");
        UnloadDiffProvider();
        Provider.UnloadNonStreamedVfs();
        GC.Collect();
    }

    public IPackage LoadPackageCached(GameFile file)
    {
        return _packageCache.GetOrLoad(file, Provider.LoadPackage);
    }

    /// <param name="keepUnusableKeys">起動時の自動取得用。APIのキーで今のアーカイブを復号できない場合
    /// （過去バージョンを開いているなど）、手入力済みのキーを上書きせずに残す</param>
    public async Task RefreshAes(bool keepUnusableKeys = false)
    {
        // game directory dependent, we don't have the provider game name yet since we don't have aes keys
        // except when this comes from the AES Manager
        if (!UserSettings.IsEndpointValid(EEndpointType.Aes, out var endpoint))
            return;

        await _threadWorkerView.Begin(async cancellationToken =>
        {
            // deprecated values
            if (endpoint.Url == "https://fortnitecentral.genxgames.gg/api/v1/aes") endpoint.Url = "https://uedb.dev/svc/api/v1/fortnite/aes";

            var aes = await _api.DynamicApi.GetAesKeysAsync(cancellationToken, endpoint.Url, endpoint.Path).ConfigureAwait(false);
            if (aes is not { IsValid: true }) return;

            if (keepUnusableKeys && !CanDecryptArchives(aes))
            {
                Log.Warning("AES keys from {Url} cannot decrypt the archives of \"{GameDirectory}\", keeping the saved keys",
                    endpoint.Url, UserSettings.Default.CurrentDir.GameDirectory);
                FLogger.Append(ELog.Warning, () =>
                    FLogger.Text("APIのAESキーでは現在のアーカイブを復号できないため、保存済みのキーを使用します", Constants.WHITE, true));
                return;
            }

            UserSettings.Default.CurrentDir.AesKeys = aes;
        });
    }

    /// <summary>
    /// 登録済みの暗号化アーカイブを1つでも復号できるかを確認する。
    /// 最新版のAPIキーを過去バージョンのディレクトリへ上書きしてしまうのを防ぐため。
    /// </summary>
    private bool CanDecryptArchives(Api.Models.AesResponse aes)
    {
        // ストリーミング（LIVE）はAPIと常に同じビルドで、検証のために余計なチャンクを落としたくない
        if (Provider is StreamedFileProvider)
            return true;

        var encrypted = Provider.UnloadedVfs.Concat(Provider.MountedVfs).Where(x => x.IsEncrypted).ToArray();
        if (encrypted.Length == 0)
            return true;

        var keys = new Dictionary<string, FAesKey>(StringComparer.OrdinalIgnoreCase);
        void AddKey(string guid, string key)
        {
            key = Helper.FixKey(key);
            if (string.IsNullOrEmpty(guid) || key.Length != 66)
                return;

            try { keys[guid] = new FAesKey(key); }
            catch { /* 16進数として読めないキーは無視 */ }
        }

        if (aes.HasDynamicKeys)
        {
            foreach (var dynamicKey in aes.DynamicKeys)
                AddKey(dynamicKey.Guid, dynamicKey.Key);
        }
        AddKey(Constants.ZERO_GUID.ToString(), aes.MainKey);

        // 検証はインデックス先頭の数バイトを復号するだけなので、一致するまで全アーカイブを試しても軽い
        foreach (var reader in encrypted)
        {
            if (!keys.TryGetValue(reader.EncryptionKeyGuid.ToString(), out var key))
                continue;

            try
            {
                if (reader.TestAesKey(key))
                    return true;
            }
            catch (Exception e)
            {
                Log.Debug(e, "Failed to test AES key against {Archive}", reader.Name);
            }
        }

        return false;
    }

    public async Task InitInformation()
    {
        await _threadWorkerView.Begin(cancellationToken =>
        {
            var info = _api.FModelApi.GetNews(cancellationToken, Provider.ProjectName);
            if (info == null) return;

            FLogger.Append(ELog.None, () =>
            {
                for (var i = 0; i < info.Messages.Length; i++)
                {
                    FLogger.Text(info.Messages[i], info.Colors[i], bool.Parse(info.NewLines[i]));
                }
            });
        });
    }

    /// <summary>
    /// 読み込んだマッピングファイルのフルパス。CUE4Parse のプロバイダはファイル名しか公開しないので、ゲーム情報ウィンドウ用に覚えておく
    /// </summary>
    public string MappingsFilePath { get; private set; }

    /// <summary>Fortnite [LIVE] で読み込んだマニフェストのビルド名 (例: ++Fortnite+Release-38.10-CL-...)</summary>
    public string LiveBuildVersion { get; private set; }

    private ITypeMappingsProvider SelectMappingsProvider(string path)
    {
        MappingsFilePath = path;
        return MappingFile.CreateProvider(path);
    }

    public void ApplyMappingFile(string path)
    {
        var mappings = SelectMappingsProvider(path);
        var endpoint = UserSettings.Default.CurrentDir.Endpoints[(int) EEndpointType.Mapping];
        Provider.MappingsContainer = mappings;
        endpoint.FilePath = path;
        endpoint.Overwrite = true;
        _appliedLocalMappingPath = path;
        LogLoadedMappings(ELog.Information);
    }

    public bool HasMappingSettingsChanged()
    {
        var endpoint = UserSettings.Default.CurrentDir.Endpoints[(int) EEndpointType.Mapping];
        return !string.Equals(_appliedLocalMappingPath, GetLocalMappingPath(endpoint), StringComparison.OrdinalIgnoreCase);
    }

    private static string GetLocalMappingPath(EndpointSettings endpoint) => endpoint.Overwrite && File.Exists(endpoint.FilePath) ? endpoint.FilePath : null;

    public Task InitMappings(bool force = false)
    {
        var endpoint = UserSettings.Default.CurrentDir.Endpoints[(int) EEndpointType.Mapping];
        if (GetLocalMappingPath(endpoint) is { } path)
        {
            ApplyMappingFile(path);
            return Task.CompletedTask;
        }

        if (!endpoint.IsValid)
        {
            Provider.MappingsContainer = null;
            MappingsFilePath = null;
            _appliedLocalMappingPath = null;
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            var l = ELog.Information;
            var mappingsProvider = _appliedLocalMappingPath == null ? Provider.MappingsContainer : null;

            // deprecated values
            if (endpoint.Path == "$.[?(@.meta.compressionMethod=='Oodle')].['url','fileName']") endpoint.Path = "$.[0].['url','fileName']";
            if (endpoint.Url == "https://fortnitecentral.genxgames.gg/api/v1/mappings")
            {
                endpoint.Url = "https://uedb.dev/svc/api/v1/fortnite/mappings";
                endpoint.Path = "$.mappings.ZStandard";
            }

            var mappingsFolder = CacheService.MappingsDirectory;
            var mappings = _api.DynamicApi.GetMappings(CancellationToken.None, endpoint.Url, endpoint.Path);
            if (mappings is { Length: > 0 })
            {
                foreach (var mapping in mappings)
                {
                    if (!mapping.IsValid) continue;

                    var mappingPath = Path.Combine(mappingsFolder, mapping.FileName);
                    if (force || !File.Exists(mappingPath) || new FileInfo(mappingPath).Length == 0)
                    {
                        _api.DownloadFile(mapping.Url, mappingPath);
                    }

                    mappingsProvider = SelectMappingsProvider(mappingPath);
                    break;
                }
            }

            if (mappingsProvider == null)
            {
                var latestUsmaps = new DirectoryInfo(mappingsFolder).GetFiles("*_oo.usmap");
                if (latestUsmaps.Length > 0)
                {
                    var latestUsmapInfo = latestUsmaps.OrderBy(f => f.LastWriteTime).Last();
                    mappingsProvider = SelectMappingsProvider(latestUsmapInfo.FullName);
                    l = ELog.Warning;
                }
            }

            if (GetLocalMappingPath(endpoint) != null) return;

            Provider.MappingsContainer = mappingsProvider;
            _appliedLocalMappingPath = null;
            if (mappingsProvider is FileUsmapTypeMappingsProvider m)
            {
                // some published mappings miss classes (e.g. Skeleton), fill them from older mappings of the same game
                var backfilled = MappingsBackfill.Apply(m, MappingsFilePath);
                if (backfilled.Count > 0)
                {
                    FLogger.Append(ELog.Warning, () => FLogger.Text(
                        $"Mappings '{m.FileName}' were missing {backfilled.Count} classes, filled from older mappings: {string.Join(", ", backfilled.Take(5))}{(backfilled.Count > 5 ? ", ..." : "")}",
                        Constants.WHITE, true));
                }
            }
            LogLoadedMappings(l);
        });
    }

    private void LogLoadedMappings(ELog level)
    {
        if (Provider.MappingsContainer is FileUsmapTypeMappingsProvider m)
        {
            Log.Information($"Mappings pulled from '{m.FileName}'");
            FLogger.Append(level, () => FLogger.Text($"Mappings pulled from '{m.FileName}'", Constants.WHITE, true));
        }
    }

    public Task VerifyConsoleVariables()
    {
        if (Provider.Versions["StripAdditiveRefPose"])
        {
            FLogger.Append(ELog.Warning, () =>
                FLogger.Text("Additive animations have their reference pose stripped, which will lead to inaccurate preview and export", Constants.WHITE, true));
        }

        if (Provider.Versions.Game is GAME_UE4_LATEST or GAME_UE5_LATEST or GAME_UE6_LATEST && !Provider.ProjectName.Equals("FortniteGame", StringComparison.OrdinalIgnoreCase)) // ignore fortnite globally
        {
            FLogger.Append(ELog.Warning, () =>
                FLogger.Text($"Experimental UE version selected, likely unsuitable for '{Provider.GameDisplayName ?? Provider.ProjectName}'", Constants.WHITE, true));
        }

        return Task.CompletedTask;
    }

    public Task VerifyOnDemandArchives()
    {
        // only local fortnite
        if (Provider is not DefaultFileProvider || !Provider.ProjectName.Equals("FortniteGame", StringComparison.OrdinalIgnoreCase))
            return Task.CompletedTask;

        // scuffed but working
        var persistentDownloadDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FortniteGame/Saved/PersistentDownloadDir");
        var iasFileInfo = new FileInfo(Path.Combine(persistentDownloadDir, "ias", "ias.cache.0"));
        if (!iasFileInfo.Exists || iasFileInfo.Length == 0)
            return Task.CompletedTask;

        return Task.Run(async () =>
        {
            var inst = new List<InstructionToken>();
            IoStoreOnDemand.FindPropertyInstructions("Endpoint", "TocPath", inst);
            if (inst.Count <= 0) return;

            var ioStoreOnDemandPath = Path.Combine(UserSettings.Default.GameDirectory, "..\\..\\..\\Cloud", inst[0].Value.SubstringAfterLast("/").SubstringBefore("\""));
            if (!File.Exists(ioStoreOnDemandPath)) return;

            await Provider.RegisterVfsAsync(new IoChunkToc(ioStoreOnDemandPath, Provider.Versions));
            var onDemandCount = await Provider.MountAsync();
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"{onDemandCount} on-demand archive{(onDemandCount > 1 ? "s" : "")} streamed via epicgames.com", Constants.WHITE, true));
        });
    }

    public int LocalizedResourcesCount { get; set; }
    public bool LocalResourcesDone { get; set; }
    public bool HotfixedResourcesDone { get; set; }

    public async Task LoadLocalizedResources()
    {
        var snapshot = LocalizedResourcesCount;
        await Task.WhenAll(LoadGameLocalizedResources(), LoadHotfixedLocalizedResources()).ConfigureAwait(false);

        LocalizedResourcesCount = Provider.Internationalization.Count;
        if (snapshot != LocalizedResourcesCount)
        {
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"{LocalizedResourcesCount} localized resources loaded for '{UserSettings.Default.AssetLanguage.GetDescription()}'", Constants.WHITE, true));
            Utils.Typefaces = new Typefaces(this);
        }
    }

    private Task LoadGameLocalizedResources()
    {
        if (LocalResourcesDone) return Task.CompletedTask;
        return Task.Run(() =>
        {
            LocalResourcesDone = Provider.TryChangeCulture(Provider.GetLanguageCode(UserSettings.Default.AssetLanguage));
        });
    }

    private Task LoadHotfixedLocalizedResources()
    {
        if (!Provider.ProjectName.Equals("fortnitegame", StringComparison.OrdinalIgnoreCase) || HotfixedResourcesDone) return Task.CompletedTask;
        return Task.Run(() =>
        {
            var hotfixes = ApplicationService.Api.DillyApi.GetHotfixes(CancellationToken.None, Provider.GetLanguageCode(UserSettings.Default.AssetLanguage));
            if (hotfixes == null) return;

            Provider.Internationalization.Override(hotfixes);
            HotfixedResourcesDone = true;
        });
    }

    private int _virtualPathCount { get; set; }
    public Task LoadVirtualPaths()
    {
        if (_virtualPathCount > 0) return Task.CompletedTask;
        return Task.Run(() =>
        {
            _virtualPathCount = Provider.LoadVirtualPaths(UserSettings.Default.CurrentDir.UeVersion.GetVersion());
            if (_virtualPathCount > 0)
            {
                FLogger.Append(ELog.Information, () =>
                    FLogger.Text($"{_virtualPathCount} virtual paths loaded", Constants.WHITE, true));
            }
            else
            {
                FLogger.Append(ELog.Warning, () =>
                    FLogger.Text("Could not load virtual paths, plugin manifest may not exist", Constants.WHITE, true));
            }
        });
    }

    public void ExtractSelected(CancellationToken cancellationToken, IEnumerable<GameFile> assetItems)
    {
        foreach (var entry in assetItems)
        {
            Thread.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Extract(cancellationToken, entry, TabControl.HasNoTabs);
        }
    }

    private void BulkFolder(CancellationToken cancellationToken, TreeItem folder, Action<GameFile> action)
    {
        foreach (var entry in folder.AssetsList.Assets)
        {
            Thread.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                action(entry.Asset);
            }
            catch
            {
                // ignore
            }
        }

        foreach (var f in folder.Folders) BulkFolder(cancellationToken, f, action);
    }

    public void ExportFolder(CancellationToken cancellationToken, TreeItem folder)
    {
        Parallel.ForEach(folder.AssetsList.Assets, entry =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ExportData(entry.Asset);
        });

        foreach (var f in folder.Folders) ExportFolder(cancellationToken, f);
    }

    public void ExtractFolder(CancellationToken cancellationToken, TreeItem folder, EBulkType bulk)
        => BulkFolder(cancellationToken, folder, asset => Extract(cancellationToken, asset, TabControl.HasNoTabs, bulk));

    public void Extract(CancellationToken cancellationToken, GameFile entry, bool addNewTab = false, EBulkType bulk = EBulkType.None)
    {
        ApplicationService.ApplicationView.IsAssetsExplorerVisible = false;
        Log.Information("User DOUBLE-CLICKED to extract '{FullPath}'", entry.Path);

        if (addNewTab && TabControl.CanAddTabs) TabControl.AddTab(entry);
        else TabControl.SelectedTab.SoftReset(entry);
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector(entry.Extension);

        var updateUi = !HasFlag(bulk, EBulkType.Auto);
        var saveProperties = HasFlag(bulk, EBulkType.Properties);
        var saveTextures = HasFlag(bulk, EBulkType.Textures);
        var saveAudio = HasFlag(bulk, EBulkType.Audio);
        var saveDecompiled = HasFlag(bulk, EBulkType.Code);
        switch (entry.Extension)
        {
            case "verse" when entry is RecoveredVerseGameFile:
            {
                // Recovered Verse files are virtual files backed by the cooked _Verse package.
                // Opening one must run its lazy reconstruction instead of falling through the
                // ordinary asset switch, which otherwise leaves the editor document empty.
                TabControl.SelectedTab.TitleExtra = "Verse";
                TabControl.SelectedTab.SetDocumentText(Encoding.UTF8.GetString(entry.Read()), saveProperties, updateUi);
                break;
            }
            case "uasset":
            case "umap":
            {
                var result = Provider.GetLoadPackageResult(entry);
                TabControl.SelectedTab.TitleExtra = result.TabTitleExtra;
                if (saveProperties) TabControl.SelectedTab.SetExportPagination(0, 1, 0);
                else TabControl.SelectedTab.SetExportPagination(result.PageIndex, result.PageCount, result.DocumentExportStart);

                if (saveProperties || updateUi)
                {
                    var displayData = result.GetDisplayData(saveProperties);
                    TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(displayData, Formatting.Indented), saveProperties, updateUi);
                    if (saveProperties) break; // do not search for viewable exports if we are dealing with jsons
                }

                if (saveDecompiled)
                {
                    if (Decompile(entry, false))
                        TabControl.SelectedTab.SaveDecompiled(updateUi);
                    break;
                }

                var exportEmbeddedFiles = HasFlag(bulk, EBulkType.EmbeddedFiles);
                var start = exportEmbeddedFiles ? 0 : result.InclusiveStart;
                var end = exportEmbeddedFiles ? result.Package.ExportMapLength : result.ExclusiveEnd;
                for (var i = start; i < end; i++)
                {
                    if (CheckExport(cancellationToken, result.Package, i, bulk))
                        break;
                }

                break;
            }
            case "ini" when entry.Name.Contains("BinaryConfig"):
            {
                var ar = entry.CreateReader();
                var configCache = new FConfigCacheIni(ar);

                TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("json");
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(configCache, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "dat" when Provider.Versions.Game is GAME_Aion2:
            {
                ProcessAion2DatFile(entry, updateUi, saveProperties);
                break;
            }
            case "dat" when Provider.Versions.Game is GAME_AceCombat8WingsofTheve:
            {
                ProcessACE8DatFile(entry, updateUi, saveProperties);
                break;
            }
            case "bytes" when Provider.Versions.Game is GAME_RocoKingdomWorld:
            {
                ProcessRocoBinFile(entry, updateUi, saveProperties);
                break;
            }
            case "dbc" when Provider.Versions.Game is GAME_AshesOfCreation:
            {
                ProcessCacheDBFile(entry, updateUi, saveProperties);
                break;
            }
            case "luac":
            case "lua":
            {
                var data = Provider.SaveAsset(entry);
                byte[] decompiled = ProcessLuaFile(data);

                using var stream = new MemoryStream(decompiled);
                using var reader = new StreamReader(stream);
                TabControl.SelectedTab.SetDocumentText(reader.ReadToEnd(), saveProperties, updateUi);

                break;
            }
            case "upluginmanifest":
            case "code-workspace":
            case "projectstore":
            case "uefnproject":
            case "uproject":
            case "manifest":
            case "uplugin":
            case "archive":
            case "dnearchive": // Banishers: Ghosts of New Eden
            case "gitignore":
            case "gitattributes":
            case "LICENSE":
            case "playstats": // Dispatch
            case "template":
            case "stUMeta": // LIS: Double Exposure
            case "vmodule":
            case "glslfx":
            case "cptake":
            case "uparam": // Steel Hunters
            case "spi1d":
            case "verse":
            case "html":
            case "json5":
            case "uref":
            case "cube":
            case "usda":
            case "ocio":
            case "data" when Provider.ProjectName is "OakGame":
            case "scss":
            case "yaml":
            case "ini":
            case "txt":
            case "log":
            case "lsd": // Days Gone
            case "bat":
            case "dat":
            case "cfg":
            case "ddr":
            case "ide":
            case "ipl":
            case "zon":
            case "xml":
            case "css":
            case "csv":
            case "pem":
            case "tsv":
            case "tps":
            case "tgc": // State of Decay 2
            case "cpp":
            case "apx":
            case "udn":
            case "doc":
            case "vdf":
            case "yml":
            case "js":
            case "po":
            case "py":
            case "md":
            case "h":
            case "non" when Provider.Versions.Game is GAME_RocoKingdomWorld:
            case "cam" when Provider.Versions.Game is GAME_RocoKingdomWorld:
            // Uncharted Waters Origin
            case "crn":
            case "uwt":
            case "wvh":
            case "bf":
            case "bl":
            case "bm":
            case "br":
            case "sql":
            case "cs":
            {
                var data = Provider.SaveAsset(entry);
                using var stream = new MemoryStream(data) { Position = 0 };
                using var reader = new StreamReader(stream);

                TabControl.SelectedTab.SetDocumentText(reader.ReadToEnd(), saveProperties, updateUi);

                break;
            }
            case "ebd" when Provider.Versions.Game is GAME_ArcRaiders:
            case "pjson" or "Pjson" or "hact" or "pact" when Provider.Versions.Game is GAME_CinderCity:
            case "json":
            case "Json":
            {
                var data = Provider.SaveAsset(entry);
                using var stream = new MemoryStream(data) { Position = 0 };
                using var reader = new StreamReader(stream);

                var parsedJson = JsonConvert.DeserializeObject(reader.ReadToEnd());
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(parsedJson, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "locmeta":
            {
                var archive = entry.CreateReader();
                var metadata = new FTextLocalizationMetaDataResource(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(metadata, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "locres":
            {
                var archive = entry.CreateReader();
                var locres = new FTextLocalizationResource(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(locres, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "bin" when entry.Name.Contains("AssetRegistry", StringComparison.OrdinalIgnoreCase):
            {
                var archive = entry.CreateReader();
                var registry = new FAssetRegistryState(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(registry, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "bin" when entry.Name.Contains("GlobalShaderCache", StringComparison.OrdinalIgnoreCase):
            {
                var archive = entry.CreateReader();
                var registry = new FGlobalShaderCache(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(registry, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "bin" when entry.Name.Contains("GameFeatureVersePaths", StringComparison.OrdinalIgnoreCase):
            {
                var archive = entry.CreateReader();
                var versePathLookup = new FGameFeatureVersePathLookup(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(versePathLookup, Formatting.Indented), saveProperties, updateUi);
                break;
            }
            case "bank":
            {
                var archive = entry.CreateReader();
                if (!FmodProvider.TryLoadBank(archive, entry.NameWithoutExtension, out var fmodReader))
                {
                    Log.Error($"Failed to load FMOD bank {entry.Path}");
                    break;
                }

                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(fmodReader, Formatting.Indented, converters: [new FmodSoundBankConverter(), new StringEnumConverter()]), saveProperties, updateUi);

                var extractedSounds = FmodProvider.ExtractBankSounds(fmodReader);
                var directory = Path.GetDirectoryName(entry.Path) ?? "/FMOD/Desktop/";
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name), sound.Extension, sound.Data, saveAudio, updateUi);
                }

                break;
            }
            case "bnk":
            case "pck":
            {
                var archive = entry.CreateReader();
                var wwise = new WwiseReader(new FWwiseArchive(archive), new WwiseGameFileSource(entry));
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(wwise, Formatting.Indented), saveProperties, updateUi);

                var medias = WwiseProvider.ExtractBankSounds(wwise);
                foreach (var media in medias)
                {
                    SaveAndPlaySound(cancellationToken, media.OutputPath, media.Extension, media.Data?.GetData() ?? [], saveAudio, updateUi);
                }

                break;
            }
            case "awb":
            {
                var archive = entry.CreateReader();
                var awbReader = new AwbReader(archive);

                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(awbReader, Formatting.Indented), saveProperties, updateUi);

                var directory = Path.GetDirectoryName(archive.Name) ?? "/Criware/";
                var extractedSounds = CriWareProvider.ExtractCriWareSounds(awbReader, archive.Name);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name), sound.Extension, sound.Data, saveAudio, updateUi);
                }

                break;
            }
            case "acb":
            {
                var archive = entry.CreateReader();
                var acbReader = new AcbReader(archive);

                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(acbReader, Formatting.Indented), saveProperties, updateUi);

                var directory = Path.GetDirectoryName(archive.Name) ?? "/Criware/";
                var extractedSounds = CriWareProvider.ExtractCriWareSounds(acbReader, archive.Name);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name), sound.Extension, sound.Data, saveAudio, updateUi);
                }

                break;
            }
            case "xvag":
            case "flac":
            case "at9":
            case "wem":
            case "wav":
            case "WAV":
            case "ogg":
                // todo: CSCore.MediaFoundation.MediaFoundationException The byte stream type of the given URL is unsupported. case "aif":
            {
                var data = Provider.SaveAsset(entry);
                SaveAndPlaySound(cancellationToken, entry.PathWithoutExtension, entry.Extension, data, saveAudio, updateUi);

                break;
            }
            case "mp4":
            case "m4v":
            case "mov":
            case "webm":
            {
                if (!updateUi)
                    break;

                // 動画は MediaElement (Media Foundation) で再生する。保存は生データのエクスポートか、プレイヤーの「保存」から
                var data = Provider.SaveAsset(entry);
                cancellationToken.ThrowIfCancellationRequested();
                Application.Current.Dispatcher.Invoke(() => VideoPlayerWindow.Open(data, entry.Path));

                break;
            }
            case "udic":
            {
                var archive = entry.CreateReader();
                var header = new FOodleDictionaryArchive(archive).Header;
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(header, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "ustbin" when Provider.Versions.Game is GAME_DeltaForce or GAME_DeltaForceMobile:
            {
                var archive = entry.CreateReader();
                var ustbin = new FDeltaStringTable(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ustbin, Formatting.Indented), saveProperties, updateUi);
                break;
            }
            case "png":
            case "jpg":
            case "bmp":
            {
                var data = Provider.SaveAsset(entry);
                using var stream = new MemoryStream(data) { Position = 0 };
                TabControl.SelectedTab.AddImage(entry.NameWithoutExtension, false, SKBitmap.Decode(stream), saveTextures, updateUi);

                break;
            }
            case "svg":
            {
                var data = Provider.SaveAsset(entry);
                using var stream = new MemoryStream(data) { Position = 0 };
                var svg = new SKSvg();
                svg.Load(stream);

                int size = 512;
                var bitmap = new SKBitmap(size, size);
                using var canvas = new SKCanvas(bitmap);
                canvas.Clear(SKColors.Transparent);

                if (svg.Picture == null)
                    break;

                var bounds = svg.Picture.CullRect;
                float scale = Math.Min(size / bounds.Width, size / bounds.Height);
                canvas.Scale(scale);
                canvas.Translate(-bounds.Left, -bounds.Top);
                canvas.DrawPicture(svg.Picture);

                TabControl.SelectedTab.AddImage(entry.Name, data, bitmap, saveTextures, updateUi);

                break;
            }
            case "ufont":
            case "otf":
            case "ttf":
                FLogger.Append(ELog.Warning, () =>
                    FLogger.Text($"Export '{entry.Name}' raw data and change its extension if you want it to be an installable font file", Constants.WHITE, true));
                break;
            case "ushaderbytecode":
            case "ushadercode":
            {
                var archive = entry.CreateReader();
                var ar = new FShaderCodeArchive(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ar, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "upipelinecache":
            {
                var archive = entry.CreateReader();
                var ar = new FPipelineCacheFile(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ar, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "stinfo":
            {
                var archive = entry.CreateReader();
                var ar = new FShaderTypeHashes(archive);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ar, Formatting.Indented), saveProperties, updateUi);

                break;
            }
            case "res": // just skip
            case "bytes": // wuthering waves
            case "ffxanim": // dead island 2
                break;
            default:
            {
                Log.Warning($"The package '{entry.Name}' is of an unknown type.");
                if (!UnknownExtensions.Contains(entry.Extension))
                {
                    UnknownExtensions.Add(entry.Extension);
                FLogger.Append(ELog.Warning, () =>
                        FLogger.Text($"There are some packages with an unknown type {entry.Extension}. Check Log file for a full list.", Constants.WHITE, true));
                }
                break;
            }
        }

        // Roco Kingdom: World
        void ProcessRocoBinFile(GameFile entry, bool updateUi, bool saveProperties)
        {
            TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("json");
            var nonPath = Provider.Files.FindByName(entry.NameWithoutExtension + ".non").FirstOrDefault()?.Path;

            // I will only get one localization file because they did not translate any languages, lol
            var locPathKey = entry.Path.Replace("/BinData/", "/BinLocalize/zh_Hans/").Replace("/BinDataCompressed/", "/BinLocalize/zh_Hans/");
            var locFileFound = Provider.Files.TryGetValue(locPathKey, out var locEntry);

            if (entry.Path is "NRC/Content/ScriptC/Data/Audio/dataconfig_audio.bytes")
            {
                var descFound = Provider.Files.TryGetValue("NRC/Content/ScriptC/Data/Audio/dataconfig_audiodesc.bytes", out var descEntry);
                var typeDescFound = Provider.Files.TryGetValue("NRC/Content/ScriptC/Data/Audio/typeDesc.bytes", out var typeDescEntry);

                if (!descFound || !typeDescFound)
                {
                    Log.Warning("Could not find associated dataconfig_audiodesc.bytes or typeDesc.bytes, cannot parse audio config");
                    return;
                }

                var data = new FRocoAudioConfig(entry.CreateReader(), descEntry.CreateReader(), typeDescEntry.CreateReader());
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(data, Formatting.Indented), saveProperties, updateUi);
                return;
            }

            if (!string.IsNullOrEmpty(nonPath) && Provider.Files.TryGetValue(nonPath, out var nonEntry))
            {
                string json = Encoding.UTF8.GetString(nonEntry.Read());
                var schema = JsonConvert.DeserializeObject<FRocoSchema>(json);
                var archive = entry.CreateReader();
                var locArchive = locFileFound ? new FRocoBinData(locEntry.CreateReader(), null, ERocoBinDataType.BinLocalize) : null;

                var data = entry.PathWithoutExtension switch
                {
                    var p when p.Contains("BinDataCompressed") => new FRocoBinData(archive, schema, ERocoBinDataType.BinDataCompressed, locArchive),
                    var p when p.Contains("BinData") => new FRocoBinData(archive, schema, ERocoBinDataType.BinData, locArchive),
                    var p when p.Contains("BinLocalize") => new FRocoBinData(archive, null, ERocoBinDataType.BinLocalize),
                    _ => null
                };

                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(data, Formatting.Indented), saveProperties, updateUi);
            }
            else if (entry.PathWithoutExtension.Contains("/Bin/"))
            {
                throw new Exception($"Could not find associated .non file for {entry.Name}");
            }
        }

        void ProcessAion2DatFile(GameFile entry, bool updateUi, bool saveProperties)
        {
            TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("json");
            if (entry.NameWithoutExtension.EndsWith("_MapEvent"))
            {
                var data = Provider.SaveAsset(entry);
                FAion2DatFileArchive.DecryptData(data);
                using var stream = new MemoryStream(data) { Position = 0 };
                using var reader = new StreamReader(stream);

                TabControl.SelectedTab.SetDocumentText(reader.ReadToEnd(), saveProperties, updateUi);
            }
            else if (entry.NameWithoutExtension.Equals("L10NString"))
            {
                var l10nData = new FAion2L10NFile(entry, Provider);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(l10nData, Formatting.Indented), saveProperties, updateUi);
            }
            else if (entry.NameWithoutExtension.Equals("key_manifest"))
            {
                var keymanifest = new FAion2KeyManifestFile(entry);
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(keymanifest, Formatting.Indented), saveProperties, updateUi);
            }
            else
            {
                FAion2DataFile datfile = entry.NameWithoutExtension switch
                {
                    "MapDataHierarchy" => new FAion2MapHierarchyFile(entry),
                    "MapData" => new FAion2MapDataFile(entry, Provider),
                    _ when entry.Directory.EndsWith("Data/WorldMap", StringComparison.OrdinalIgnoreCase) => new FAion2MapDataFile(entry, Provider),
                    _ => new FAion2DataTableFile(entry, Provider)
                };

                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(datfile, Formatting.Indented), saveProperties, updateUi);
            }
        }

        // Ashhes of Creation
        void ProcessCacheDBFile(GameFile entry, bool updateUi, bool saveProperties)
        {
            var data = entry.Read();
            var dbc = new FAoCDBCReader(data, Provider.MappingsForGame, Provider.Versions);
            for (var i = 0; i < dbc.Chunks.Length; i++)
            {
                if (!dbc.TryReadChunk(i, out var category, out var files))
                {
                    Log.Warning("Couldn't read {i} chuck in AoC CacheDB", i);
                    continue;
                }
                var fileName = Path.ChangeExtension(category, ".json");
                var directory = Path.Combine(UserSettings.Default.PropertiesDirectory,
                    UserSettings.Default.KeepDirectoryStructure ? entry.Directory : "", entry.Name, fileName).Replace('\\', '/');

                Directory.CreateDirectory(directory.SubstringBeforeLast('/'));

                File.WriteAllText(directory, JsonConvert.SerializeObject(files, Formatting.Indented));
            }

            TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(dbc, Formatting.Indented), saveProperties, updateUi);
        }

        // Ace Combat 8
        void ProcessACE8DatFile(GameFile entry, bool updateUi, bool saveProperties)
        {
            TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("json");

            if (entry.NameWithoutExtension.EndsWith("_Cmn"))
            {
                TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ACE8LocDecrypt.ReadKeysDatFile(entry), Formatting.Indented), saveProperties, updateUi);
            }
            else
            {
                if (Provider.TryGetGameFile(entry.PathWithoutExtension[..^1] + "Cmn." + entry.Extension, out var keysDatFile))
                {
                    var keys = ACE8LocDecrypt.ReadKeysDatFile(keysDatFile);
                    var values = ACE8LocDecrypt.ReadDatFile(entry);
                    var locTable = new Dictionary<string, string>(Math.Max(keys.Count, values.Length));
                    var k = 0;
                    for (var i = 0; i < values.Length; i++)
                    {
                        if (keys.TryGetValue(i, out var key))
                        {
                            locTable[key] = values[i];
                        }
                        else
                        {
                            locTable[$"UnknownKey_{k++}"] = values[i];
                        }
                    }
                    TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(locTable, Formatting.Indented), saveProperties, updateUi);
                }
                else
                {
                    TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(ACE8LocDecrypt.ReadDatFile(entry), Formatting.Indented), saveProperties, updateUi);
                }
            }
        }
    }

    private byte[] ProcessLuaFile(byte[] data)
    {
        var result = EUnluacErrorCode.Ok;
        byte[] output = [];
        if (BitConverter.ToUInt32(data) == UnluacHelper.LuaMagic && UnluacHelper.Instance is not null)
        {
            // opcodemap patch
            byte[] opmapData = Provider.Versions.Game switch
            {
                _ => [],
            };

            var flags = UserSettings.Default.UnluacFlags;
            var opcodemap = UserSettings.Default.CurrentDir.UnluacOpCodeMap;
            if (!string.IsNullOrWhiteSpace(opcodemap))
            {
                opmapData = Encoding.UTF8.GetBytes(opcodemap);
                flags |= EUnluacFlags.OpCodeMap;
            }
            else if (opmapData is { Length: > 12 })
            {
                flags |= EUnluacFlags.OpCodeMapPatch;
            }

            result = UnluacHelper.Decompile(data, opmapData, (uint)flags, out output, out var log);
            if (result != EUnluacErrorCode.Ok && log.Length > 0)
            {
                Log.Error(Encoding.UTF8.GetString(log));
            }
        }
        else
        {
            result = EUnluacErrorCode.Error;
        }

        var decompiled = result switch
        {
            EUnluacErrorCode.Ok => output,
#if DEBUG
            EUnluacErrorCode.PartialDecompile => output,
#endif
            _ => data,
        };

        return decompiled;
    }

    public void ExtractAndScroll(CancellationToken cancellationToken, string fullPath, string objectName)
    {
        Log.Information("User CTRL-CLICKED to extract '{FullPath}'", fullPath);

        // A soft reference may point to a package that is not in the archives (moved, removed or not shipped)
        if (!Provider.TryGetGameFile(fullPath, out var entry))
        {
            Log.Warning("Referenced package '{FullPath}' does not exist", fullPath);
            FLogger.Append(ELog.Warning, () => FLogger.Text($"参照先のファイルが見つかりません: {fullPath}", Constants.WHITE, true));
            return;
        }

        TabControl.AddTab(entry);
        TabControl.SelectedTab.ScrollTrigger = objectName;

        var result = Provider.GetLoadPackageResult(entry, objectName);

        TabControl.SelectedTab.TitleExtra = result.TabTitleExtra;
        TabControl.SelectedTab.SetExportPagination(result.PageIndex, result.PageCount, result.DocumentExportStart);
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector(""); // json
        TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(result.GetDisplayData(), Formatting.Indented), false, false);

        for (var i = result.InclusiveStart; i < result.ExclusiveEnd; i++)
        {
            if (CheckExport(cancellationToken, result.Package, i))
                break;
        }
    }

    /// <summary>
    /// reloads the selected tab on the page holding <paramref name="exportIndex"/>
    /// only makes sense for packages big enough to be paginated
    /// </summary>
    public void ExtractExportPage(CancellationToken cancellationToken, GameFile entry, int exportIndex)
    {
        Log.Information("User moved to export '{ExportIndex}' of '{FullPath}'", exportIndex, entry.Path);

        TabControl.SelectedTab.SoftReset(entry);
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector(entry.Extension);

        var result = Provider.GetLoadPackageResult(entry, exportIndex.ToString());

        TabControl.SelectedTab.TitleExtra = result.TabTitleExtra;
        TabControl.SelectedTab.SetExportPagination(result.PageIndex, result.PageCount, result.DocumentExportStart);
        TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(result.GetDisplayData(), Formatting.Indented), false, false);

        for (var i = result.InclusiveStart; i < result.ExclusiveEnd; i++)
        {
            if (CheckExport(cancellationToken, result.Package, i))
                break;
        }
    }

    private bool CheckExport(CancellationToken cancellationToken, IPackage pkg, int index, EBulkType bulk = EBulkType.None) // return true once you want to stop searching for exports
    {
        var isNone = bulk == EBulkType.None;
        var updateUi = !HasFlag(bulk, EBulkType.Auto);
        var saveTextures = HasFlag(bulk, EBulkType.Textures);
        var saveAudio = HasFlag(bulk, EBulkType.Audio);

        var pointer = new FPackageIndex(pkg, index + 1).ResolvedObject;
        if (pointer?.Object is null) return false;

        var dummy = ((AbstractUePackage) pkg).ConstructObject(pointer.Class, pkg);
        switch (dummy)
        {
            case not null when isNone && SnooperViewModel.Instance.TryDeliver(pointer.Object.Value):
            {
                // the viewer asked for this kind of asset and took it
                return true;
            }
            case UObject when HasFlag(bulk, EBulkType.EmbeddedFiles):
            {
                if (EmbeddedFilesDto.Supports(dummy) && new EmbeddedFilesDto(pointer.Object.Value).Files.Count > 0)
                {
                    SaveExport(pointer.Object.Value);
                }
                return false; // Don't stop, a package may contain several exports with embedded files
            }
            case UVerseDigest when isNone && pointer.Object.Value is UVerseDigest verseDigest:
            {
                if (!TabControl.CanAddTabs) return false;

                // ReadableCode covers both native UE6 payloads and older tagged properties.
                var digestCode = verseDigest.ReadableCode;
                var readableCode = digestCode is { Length: > 0 } ? Encoding.UTF8.GetString(digestCode) : string.Empty;
                if (string.IsNullOrEmpty(readableCode))
                {
                    // the digest code is stripped from some cooked packages, keep looking for
                    // viewable exports and leave the properties json we already displayed
                    Log.Warning("'{Name}' has no digest code, falling back to its properties", verseDigest.Name);
                    return false;
                }

                TabControl.AddTab($"{verseDigest.Name}.verse");
                TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("verse");
                TabControl.SelectedTab.SetDocumentText(readableCode, false, false);
                return true;
            }
            // Ace Combat 8
            case ULuaScript when isNone && pointer.Object.Value is ULuaScript luaScript:
            {
                if (!TabControl.CanAddTabs) return false;

                TabControl.AddTab($"{luaScript.Name}.lua");
                TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("lua");
                TabControl.SelectedTab.SetDocumentText(luaScript.Code, false, false);
                return true;
            }
            case UPaperSprite when (isNone || saveTextures) && pointer.Object.Value is UPaperSprite paperSprite:
            {
                if (saveTextures)
                {
                    SaveExport(paperSprite);
                }

                if (updateUi)
                {
                    TabControl.SelectedTab.AddImage(paperSprite, false, true);
                }

                return false;
            }
            case UPaperFlipbook when (isNone || saveTextures) && pointer.Object.Value is UPaperFlipbook paperFlipbook:
            {
                if (saveTextures)
                {
                    SaveExport(paperFlipbook);
                }

                if (updateUi)
                {
                    TabControl.SelectedTab.AddImage(paperFlipbook, false, true);
                }

                return false;
            }
            case UTexture when (isNone || saveTextures) && pointer.Object.Value is UTexture texture:
            {
                if (saveTextures)
                {
                    SaveExport(texture);
                }

                if (updateUi)
                {
                    TabControl.SelectedTab.AddImage(texture, false, true);
                }

                return false;
            }
            case USvgAsset when (isNone || saveTextures) && pointer.Object.Value is USvgAsset svgasset:
            {
                const int size = 512;
                var data = svgasset.GetOrDefault<byte[]>("SvgData");
                var sourceFile = svgasset.GetOrDefault<string>("SourceFile");
                using var stream = new MemoryStream(data) { Position = 0 };

                var svg = new SKSvg();
                svg.Load(stream);

                if (svg.Picture == null)
                    return false;

                var b = svg.Picture.CullRect;
                float s = Math.Min(size / b.Width, size / b.Height);

                var bitmap = new SKBitmap(size, size);
                using var canvas = new SKCanvas(bitmap);
                using var paint = new SKPaint { IsAntialias = true, FilterQuality = SKFilterQuality.Medium };

                canvas.Scale(s);
                canvas.Translate(-b.Left, -b.Top);
                canvas.DrawPicture(svg.Picture, paint);

                if (saveTextures)
                {
                    var fileName = sourceFile.SubstringAfterLast('/');
                    var path = Path.Combine(UserSettings.Default.TextureDirectory,
                        UserSettings.Default.KeepDirectoryStructure ? TabControl.SelectedTab.Entry.Directory : "", fileName!).Replace('\\', '/');

                    Directory.CreateDirectory(path.SubstringBeforeLast('/'));

                    using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                    fs.Write(data, 0, data.Length);
                    if (File.Exists(path))
                    {
                        Log.Information("{FileName} successfully saved", fileName);
                        if (updateUi)
                        {
                            FLogger.Append(ELog.Information, () =>
                            {
                                FLogger.Text("Successfully saved ", Constants.WHITE);
                                FLogger.Link(fileName, path, true);
                            });
                        }
                    }
                    else
                    {
                        Log.Error("{FileName} could not be saved", fileName);
                        if (updateUi)
                            FLogger.Append(ELog.Error, () => FLogger.Text($"Could not save '{fileName}'", Constants.WHITE, true));
                    }
                }

                TabControl.SelectedTab.AddImage(Path.GetFileName(sourceFile) ?? svgasset.Name + ".svg", data, bitmap, false, updateUi);
                return false;
            }
            case UBiomesMaskTextureData when (isNone || saveTextures) && pointer.Object.Value is UBiomesMaskTextureData biomes && biomes.MaskData is { } maskData:
            {
                TabControl.SelectedTab.AddImage(biomes.Name, false, SKBitmap.Decode(maskData.Value), false, updateUi);
                return false;
            }
            // Supermassive Games (for example - The Dark Pictures Anthology: House of Ashes etc.)
            case UExternalSource when (isNone || saveAudio) && pointer.Object.Value is UExternalSource externalSource:
            {
                var audioName = Path.GetFileNameWithoutExtension(externalSource.ExternalSourcePath);
                var outputPath = Path.Combine(TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/').SubstringBeforeLast('/'), audioName);
                SaveAndPlaySound(cancellationToken, outputPath, "wem", externalSource.Data?.WemFile?.GetData() ?? [], saveAudio, updateUi);
                return false;
            }
            case UAkAudioBank when (isNone || saveAudio) && pointer.Object.Value is UAkAudioBank soundBank:
            {
                var extractedSounds = WwiseProvider.ExtractBankSounds(soundBank);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }
                return false;
            }
            case UAkAudioEvent when (isNone || saveAudio) && pointer.Object.Value is UAkAudioEvent audioEvent:
            {
                var extractedSounds = WwiseProvider.ExtractAudioEventSounds(audioEvent);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }
                return false;
            }
            case UFMODEvent when (isNone || saveAudio) && pointer.Object.Value is UFMODEvent fmodEvent:
            {
                var extractedSounds = FmodProvider.ExtractEventSounds(fmodEvent);
                var directory = Path.GetDirectoryName(Provider.FixPath(fmodEvent.Owner?.Name ?? "/FMOD/Desktop/"));
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name).Replace("\\", "/"), sound.Extension, sound.Data, saveAudio, updateUi);
                }
                return false;
            }
            case UFMODBank when (isNone || saveAudio) && pointer.Object.Value is UFMODBank fmodBank:
            {
                var extractedSounds = FmodProvider.ExtractBankSounds(fmodBank);
                var directory = Path.GetDirectoryName(Provider.FixPath(fmodBank.Owner?.Name ?? "/FMOD/Desktop/"));
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name).Replace("\\", "/"), sound.Extension, sound.Data, saveAudio, updateUi);
                }
                return false;
            }
            case USoundAtomCueSheet or UAtomCueSheet or USoundAtomCue or UAtomWaveBank when (isNone || saveAudio) && pointer.Object.Value is UObject atomObject:
            {
                var extractedSounds = atomObject switch
                {
                    USoundAtomCueSheet cueSheet => CriWareProvider.ExtractCriWareSounds(cueSheet),
                    UAtomCueSheet cueSheet => CriWareProvider.ExtractCriWareSounds(cueSheet),
                    USoundAtomCue cue => CriWareProvider.ExtractCriWareSounds(cue),
                    UAtomWaveBank awb => CriWareProvider.ExtractCriWareSounds(awb),
                    _ => []
                };

                var directory = Path.GetDirectoryName(Provider.FixPath(atomObject.Owner?.Name ?? "/Criware/"));
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, Path.Combine(directory, sound.Name).Replace("\\", "/"), sound.Extension, sound.Data, saveAudio, updateUi);
                }
                return false;
            }
            case USQEXSEADSoundBank or USQEXSEADSound when (isNone || saveAudio) && pointer.Object.Value is UObject squareEnixObject:
            {
                var data = squareEnixObject switch
                {
                    USQEXSEADSoundBank sqexSoundBank => sqexSoundBank.SQEXSoundBankData?.ReadDataOnce() ?? [],
                    USQEXSEADSound sqexSound => sqexSound.SQEXSoundData?.ReadDataOnce() ?? [],
                    _ => [],
                };
                var sabPath = Path.Combine(TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/').SubstringBeforeLast('/'), squareEnixObject.Name);
                var extractedSounds = AudioPlayerViewModel.ExtractSquareEnixAudio(sabPath, data);
                foreach (var soundPath in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, soundPath, "wav", File.ReadAllBytes(soundPath), saveAudio, updateUi);
                }
                return false;
            }
            case UAkMediaAssetData when isNone || saveAudio:
            case USoundWave when isNone || saveAudio:
            {
                // If UAkMediaAsset exists in the same package it should be used to handle the audio instead (because it contains actual audio name)
                if (pointer.Object.Value is UAkMediaAssetData dataObj && dataObj.Outer.Object.Value is UAkMediaAsset)
                    return false;

                var shouldDecompress = UserSettings.Default.CompressedAudioMode == ECompressedAudio.PlayDecompressed;
                pointer.Object.Value.Decode(shouldDecompress, out var audioFormat, out var data);
                var hasAf = !string.IsNullOrEmpty(audioFormat);
                if (data == null || !hasAf)
                {
                    if (hasAf) FLogger.Append(ELog.Warning, () => FLogger.Text($"Unsupported audio format '{audioFormat}'", Constants.WHITE, true));
                    return false;
                }

                SaveAndPlaySound(cancellationToken, TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/'), audioFormat, data, saveAudio, updateUi);
                return false;
            }
            case UAkMediaAsset when (isNone || saveAudio) && pointer.Object.Value is UAkMediaAsset akMediaAsset:
            {
                var audioName = akMediaAsset.MediaName ?? akMediaAsset.Name;
                var outputPath = Path.Combine(TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/').SubstringBeforeLast('/'), audioName);
                if (akMediaAsset.CurrentMediaAssetData?.ResolvedObject?.Object?.Value is UAkMediaAssetData akMediaAssetData)
                {
                    var shouldDecompress = UserSettings.Default.CompressedAudioMode is ECompressedAudio.PlayDecompressed;
                    akMediaAssetData.Decode(shouldDecompress, out var audioFormat, out var data);

                    SaveAndPlaySound(cancellationToken, outputPath, audioFormat, data, saveAudio, updateUi);
                }
                if (Provider.Versions.Game is GAME_GearsofWarEDay && akMediaAsset.CustomGameData is FByteBulkData bulkData)
                {
                    var shouldDecompress = UserSettings.Default.CompressedAudioMode is ECompressedAudio.PlayDecompressed;
                    SaveAndPlaySound(cancellationToken, outputPath, "WEM", bulkData.Data, saveAudio, updateUi);
                }
                return false;
            }
            case UAkAudioEventData when (isNone || saveAudio) && pointer.Object.Value is UAkAudioEventData akAudioEventData:
            {
                var shouldDecompress = UserSettings.Default.CompressedAudioMode is ECompressedAudio.PlayDecompressed;
                foreach (var mediaIndex in akAudioEventData.MediaList)
                {
                    if (mediaIndex?.Object?.Value is UAkMediaAsset akMediaAsset)
                    {
                        if (akMediaAsset.CurrentMediaAssetData?.ResolvedObject?.Object?.Value is UAkMediaAssetData akMediaAssetData)
                        {
                            var audioName = akMediaAsset.MediaName ?? $"{akAudioEventData.Outer.Name} ({akMediaAsset.ID})";
                            var outputPath = Path.Combine(TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/').SubstringBeforeLast('/'), audioName);
                            akMediaAssetData.Decode(shouldDecompress, out var audioFormat, out var data);

                            SaveAndPlaySound(cancellationToken, outputPath, audioFormat, data, saveAudio, updateUi);
                        }
                        if (Provider.Versions.Game is GAME_GearsofWarEDay && akMediaAsset.CustomGameData is FByteBulkData bulkData)
                        {
                            var audioName = akMediaAsset.MediaName ?? $"{akAudioEventData.Outer.Name} ({akMediaAsset.ID})";
                            var outputPath = Path.Combine(TabControl.SelectedTab.Entry.PathWithoutExtension.Replace('\\', '/').SubstringBeforeLast('/'), audioName);
                            SaveAndPlaySound(cancellationToken, outputPath, "WEM", bulkData.Data, saveAudio, updateUi);
                        }
                    }
                }
                return false;
            }
            // Borderlands 3
            case UDialogPerformanceData when (isNone || saveAudio) && pointer.Object.Value is UDialogPerformanceData dialogPerformanceData:
            {
                var extractedSounds = WwiseProvider.ExtractDialogBorderlands3(dialogPerformanceData);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }
                return false;
            }
            // Borderlands 4
            case UFaceFXAnimSet when (isNone || saveAudio) && pointer.Object.Value is UFaceFXAnimSet faceFXAnimSet:
            {
                if (Provider.Versions.Game is not GAME_Borderlands4)
                    return false;

                var ownerDirectory = WwiseProvider.GetOwnerDirectory(faceFXAnimSet);
                foreach (var faceFXAnimData in faceFXAnimSet.FaceFXAnimDataList)
                {
                    var extractedSounds = WwiseProvider.ExtractAudioEventBorderlands4(ownerDirectory, faceFXAnimData.ID.Name, false);
                    foreach (var sound in extractedSounds)
                    {
                        SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                    }
                }

                return false;
            }
            // Borderlands 4
            case UGbxGraphAsset when (isNone || saveAudio) && pointer.Object.Value is UGbxGraphAsset gbxGraphAsset:
            {
                var ownerDirectory = WwiseProvider.GetOwnerDirectory(gbxGraphAsset);
                foreach (var (eventName, useSoundTag) in GbxAudioUtil.GetAndClearEvents())
                {
                    var extractedSounds = WwiseProvider.ExtractAudioEventBorderlands4(ownerDirectory, eventName, useSoundTag);
                    foreach (var sound in extractedSounds)
                    {
                        SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                    }
                }

                return false;
            }
            // LEGO® Batman™: Legacy of the Dark Knight
            case UWubAudioEvent when (isNone || saveAudio) && pointer.Object.Value is UWubAudioEvent wubAudioEvent:
            {
                var extractedSounds = WwiseProvider.ExtractWubAudioEventSounds(wubAudioEvent);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }
                return false;
            }
            case UWubDialogueEvent when (isNone || saveAudio) && pointer.Object.Value is UWubDialogueEvent wubDialogueEvent:
            {
                var files = wubDialogueEvent.Wems
                    .SelectMany(wem => Provider.Files.FindByName(wem.Text.SubstringAfterLast('/') + ".wem")
                        .Where(file => file.Path.EndsWith(wem.Text + ".wem", StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                foreach (var entry in files)
                {
                    SaveAndPlaySound(cancellationToken, entry.PathWithoutExtension, entry.Extension, entry.Read(), saveAudio, updateUi);
                }
                return false;
            }
            // Gotham Knights
            case UOrpheusBank when (isNone || saveAudio) && pointer.Object.Value is UOrpheusBank orpheusBank:
            {
                if (orpheusBank.SoundBank is null)
                    return false;

                var extractedSounds = WwiseProvider.ExtractBankSounds(orpheusBank.SoundBank);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }

                return false;
            }
            // Gotham Knights
            case UOrpheusEvent when (isNone || saveAudio) && pointer.Object.Value is UOrpheusEvent orpheusEvent:
            {
                var extractedSounds = WwiseProvider.ExtractGothamKnightsAudioEventSounds(orpheusEvent);
                foreach (var sound in extractedSounds)
                {
                    SaveAndPlaySound(cancellationToken, sound.OutputPath, sound.Extension, sound.Data?.GetData() ?? [], saveAudio, updateUi);
                }

                return false;
            }
            case UWidgetBlueprintGeneratedClass when isNone && UserSettings.Default.PreviewWidgets:
            {
                // UMG / Editor Utility Widgets: show the designer instead of an empty 3D viewer
                UmgDocument document;
                try
                {
                    document = UmgLoader.Load(Provider, pkg, pkg.Name, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // the JSON is already shown, a widget tree we can't draw shouldn't fail the whole extraction
                    Log.Warning(e, "Failed to read the widget tree of {Package}", pkg.Name);
                    return false;
                }
                if (document is null) return false;

                Application.Current.Dispatcher.Invoke(() => WidgetDesignerWindow.Open(document));
                return true;
            }
            case UWorld when isNone && UserSettings.Default.PreviewWorlds:
            case UBlueprintGeneratedClass when isNone && UserSettings.Default.PreviewWorlds:
            case UPaperTileMap when isNone && UserSettings.Default.PreviewWorlds && Provider.Versions.Game is GAME_DeadByDaylight:
            case UStaticMesh when isNone && UserSettings.Default.PreviewStaticMeshes:
            case UIRMesh when isNone && UserSettings.Default.PreviewStaticMeshes:
            case UHoudiniStaticMesh when isNone && UserSettings.Default.PreviewStaticMeshes:
            case UGeometryCollection when isNone && UserSettings.Default.PreviewStaticMeshes:
            case USkinnedAsset when isNone && UserSettings.Default.PreviewSkeletalMeshes:
            case USkeleton when isNone && UserSettings.Default.SaveSkeletonAsMesh:
            case UAnimationAsset when isNone && UserSettings.Default.PreviewAnimations:
            case UMaterialInterface when isNone && UserSettings.Default.PreviewMaterials &&
                                         !(Provider.ProjectName.Equals("FortniteGame", StringComparison.OrdinalIgnoreCase) &&
                                           (pkg.Name.Contains("/MI_OfferImages/", StringComparison.OrdinalIgnoreCase) ||
                                            pkg.Name.Contains("/RenderSwitch_Materials/", StringComparison.OrdinalIgnoreCase) ||
                                            pkg.Name.Contains("/MI_BPTile/", StringComparison.OrdinalIgnoreCase))):
            {
                SnooperViewModel.Instance.Load(pointer.Object.Value, cancellationToken);
                return true;
            }
            case UStaticMesh when HasFlag(bulk, EBulkType.Meshes):
            case UIRMesh when HasFlag(bulk, EBulkType.Meshes):
            case UHoudiniStaticMesh when HasFlag(bulk, EBulkType.Meshes):
            case UGeometryCollection when HasFlag(bulk, EBulkType.Meshes):
            case USkinnedAsset when HasFlag(bulk, EBulkType.Meshes):
            case UGroomAsset when HasFlag(bulk, EBulkType.Meshes):
            case USkeleton when UserSettings.Default.SaveSkeletonAsMesh && HasFlag(bulk, EBulkType.Meshes):
            // case UMaterialInterface when HasFlag(bulk, EBulkType.Materials):
            case UAnimationAsset when HasFlag(bulk, EBulkType.Animations):
            case UWorld when HasFlag(bulk, EBulkType.Worlds):
            case UBlueprintGeneratedClass when HasFlag(bulk, EBulkType.Worlds):
            case UPaperTileMap when HasFlag(bulk, EBulkType.Worlds) && Provider.Versions.Game is GAME_DeadByDaylight:
            {
                SaveExport(pointer.Object.Value);
                return false;
            }
            default:
            {
                if (!isNone && !saveTextures) return false;

                using var cPackage = new CreatorPackage(pkg.Name, dummy.ExportType, pointer.Object, UserSettings.Default.CosmeticStyle);
                if (!cPackage.TryConstructCreator(out var creator))
                    return false;

                creator.ParseForInfo();
                TabControl.SelectedTab.AddImage(pointer.Object.Value.Name, false, creator.Draw(), saveTextures, updateUi);
                return true;

            }
        }
    }

    public void ShowMetadata(GameFile entry)
    {
        ApplicationService.ApplicationView.IsAssetsExplorerVisible = false;

        var package = Provider.LoadPackage(entry);

        if (TabControl.CanAddTabs) TabControl.AddTab(entry);
        else TabControl.SelectedTab.SoftReset(entry);

        TabControl.SelectedTab.TitleExtra = "Metadata";
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("");

        TabControl.SelectedTab.SetDocumentText(JsonConvert.SerializeObject(package, Formatting.Indented), false, false);
    }

    public void FindReferences(GameFile entry)
    {
        var refs = Provider.ScanForPackageRefs(entry);
        Application.Current.Dispatcher.Invoke(delegate
        {
            var refView = Helper.GetWindow<SearchView>("Search For Packages", () => new SearchView().Show());
            refView.ChangeCollection(ESearchViewTab.RefView, refs, entry);
            refView.FocusTab(ESearchViewTab.RefView);
        });
    }


    /// <summary>
    /// recovers the Verse declarations cooked into a package and shows them in a new tab
    /// </summary>
    /// <param name="listing">
    /// list every function body as the compiler cooked it, for looking into the bytecode, instead of
    /// rebuilding it as Verse source
    /// </param>
    public bool RecoverVerseDeclarations(GameFile entry, bool addTab = true, bool listing = false)
    {
        if (TabControl.CanAddTabs && addTab)
        {
            ApplicationService.ApplicationView.IsAssetsExplorerVisible = false;
            TabControl.AddTab(entry);
        }
        else TabControl.SelectedTab.SoftReset(entry);

        TabControl.SelectedTab.TitleExtra = listing ? "Verse Bytecode" : "Verse";
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("verse");

        var source = RecoverVerseSource(entry, listing);
        if (source is null)
        {
            FLogger.Append(ELog.Warning, () =>
                FLogger.Text($"{entry.Name} does not hold any cooked Verse type", Constants.WHITE, true));
            return false;
        }

        TabControl.SelectedTab.SetDocumentText(source, false, false);
        return true;
    }

    /// <summary>
    /// the tab-free part of <see cref="RecoverVerseDeclarations"/>, also used by the MCP server
    /// </summary>
    /// <returns>null when the package does not hold any cooked Verse type</returns>
    public string RecoverVerseSource(GameFile entry, bool listing = false)
    {
        var mode = listing ? VerseBodyMode.Listing : VerseBodyMode.Rebuilt;

        // RecoveredVerseGameFile is a virtual text file backed by the cooked _Verse.uasset.
        // It is intentionally not a UE package itself, so passing it to Provider.LoadPackage()
        // throws "cannot load non-UE package". Its Read() method already performs the source-file
        // specific Verse reconstruction; show that result directly instead.
        if (entry is RecoveredVerseGameFile recovered)
            return listing ? recovered.Recover(VerseBodyMode.Listing) : Encoding.UTF8.GetString(entry.Read());

        // the function bodies are rebuilt too, which needs the bytecode deserialized with the exports
        return RecoveredVerseGameFile.WithScriptData(Provider, () =>
        {
            var package = Provider.LoadPackage(entry);
            return VerseDeclarationRecovery.HasVerseTypes(package)
                ? VerseDeclarationRecovery.FromPackage(package, mode)
                : null;
        });
    }

    public bool Decompile(GameFile entry, bool AddTab = true)
    {
        if (TabControl.CanAddTabs && AddTab)
        {
            ApplicationService.ApplicationView.IsAssetsExplorerVisible = false;
            TabControl.AddTab(entry);
        }
        else TabControl.SelectedTab.SoftReset(entry);

        TabControl.SelectedTab.TitleExtra = "Decompiled";
        TabControl.SelectedTab.Highlighter = AvalonExtensions.HighlighterSelector("cpp");

        var cpp = DecompileToPseudoCpp(entry);
        if (cpp is null) return false;

        TabControl.SelectedTab.SetDocumentText(cpp, false, false);
        return true;
    }

    /// <summary>
    /// the tab-free part of <see cref="Decompile"/>, also used by the MCP server
    /// </summary>
    /// <returns>null when the package does not hold any blueprint class</returns>
    public string DecompileToPseudoCpp(GameFile entry)
    {
        var pkg = Provider.LoadPackage(entry);
        UClassCookedMetaData cookedMetaData = null;
        try
        {
            cookedMetaData = pkg.GetExportOrNull<UClassCookedMetaData>("CookedClassMetaData");
        }
        catch
        {
            // ignored
        }

        var cppList = new List<string>();
        for (var i = 0; i < pkg.ExportMapLength; i++)
        {
            var pointer = new FPackageIndex(pkg, i + 1).ResolvedObject;
            if (pointer?.Object is null && pointer.Class?.Object?.Value is null)
                continue;

            var dummy = ((AbstractUePackage) pkg).ConstructObject(pointer.Class, pkg);
            if (dummy is not UClass || pointer.Object.Value is not UClass blueprint)
                continue;

            cppList.Add(blueprint.DecompileBlueprintToPseudo(cookedMetaData));
        }

        if (cppList.Count == 0) return null;
        var cpp = cppList.Count > 1 ? string.Join("\n\n", cppList) : cppList.FirstOrDefault() ?? string.Empty;
        if (entry.Path.Contains("_Verse.uasset"))
        {
            cpp = Regex.Replace(cpp, "__verse_0x[a-fA-F0-9]{8}_", ""); // UnmangleCasedName
        }
        cpp = Regex.Replace(cpp, @"CallFunc_([A-Za-z0-9_]+)_ReturnValue", "$1");
        cpp = Regex.Replace(cpp, @"K2Node_DynamicCast_([A-Za-z0-9_]+)", "$1");
        cpp = Regex.Replace(cpp, @"K2Node_([A-Za-z0-9_]+)", "$1");
        return cpp;
    }

    private void SaveAndPlaySound(CancellationToken cancellationToken, string fullPath, string ext, byte[] data, bool saveAudio, bool updateUi)
    {
        if (fullPath.StartsWith('/')) fullPath = fullPath[1..];
        var extLower = ext.ToLowerInvariant();
        var baseFilePath = UserSettings.Default.KeepDirectoryStructure ? fullPath : fullPath.SubstringAfterLast('/');
        var combinedPath = Path.Combine(UserSettings.Default.AudioDirectory, baseFilePath);
        var savedAudioPath = Path.ChangeExtension(combinedPath, extLower).Replace('\\', '/');

        if (saveAudio)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(savedAudioPath);
            Directory.CreateDirectory(directory);

            bool conversionSuccess = true;
            if (UserSettings.Default.ConvertAudioOnBulkExport && extLower is not "wav")
            {
                if (AudioPlayerViewModel.TryConvert(savedAudioPath, data, extLower, out string wavFilePath))
                    savedAudioPath = wavFilePath;
                else
                {
                    Interlocked.Increment(ref FailedExportCount);
                    return;
                }
            }
            else
            {
                using var stream = new FileStream(savedAudioPath, FileMode.Create, FileAccess.Write);
                stream.Write(data);
            }

            Interlocked.Increment(ref ExportedCount);
            Log.Information("Successfully saved {FilePath}", savedAudioPath);
            if (updateUi && conversionSuccess)
            {
                FLogger.Append(ELog.Information, () =>
                {
                    FLogger.Text("Successfully saved ", Constants.WHITE);
                    FLogger.Link(Path.GetFileName(savedAudioPath), savedAudioPath, true);
                });
            }

            return;
        }

        if (!updateUi)
            return;

        // TODO
        // since we are currently in a thread, the audio player's lifetime (memory-wise) will keep the current thread up and running until fmodel itself closes
        // the solution would be to kill the current thread at this line and then open the audio player without "Application.Current.Dispatcher.Invoke"
        // but the ThreadWorkerViewModel is an idiot and doesn't understand we want to kill the current thread inside the current thread and continue the code
        var sourceAsset = TabControl.SelectedTab?.Entry; // the asset being extracted, used to look up where the sound is used
        Application.Current.Dispatcher.Invoke(delegate
        {
            var audioPlayer = Helper.GetWindow<AudioPlayer>("Audio Player", () => new AudioPlayer().Show());
            audioPlayer.Load(data, savedAudioPath, sourceAsset);
        });
    }

    private void SaveExport(UObject export)
    {
        try
        {
            ExportSessionViewModel.Instance.Session.Add(export);
        }
        catch (Exception e)
        {
            Log.Error(e, "Could not add to export session");
        }
    }

    public void ExportData(GameFile entry)
    {
        try
        {
            ExportSessionViewModel.Instance.Session.Add(new RawDataExporter(entry, Provider));
        }
        catch (Exception e)
        {
            Log.Error(e, "Could not add to export session");
        }
    }

    private static bool HasFlag(EBulkType a, EBulkType b)
    {
        return (a & b) == b;
    }
}
