using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.VirtualFileSystem;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.UObject;
using FModel.Settings;
using Serilog;
using SkiaSharp;

namespace FModel.Services;

/// <summary>
/// Fortnite 42.30 以降、ショップの NewDisplayAssets (DAv2_*) が参照する画像はローカルに無く、
/// cosmo (Epic の画像配信) から配られる。URL は
/// <c>SHA256(UTF8(path) + Base64Decode(ReleaseKey) [+ 暗号化 pak の AES キー])</c> を base64url にしたもの。
/// path は DAv2 そのものなら <c>fn/{version}/AthenaItemShopOfferDisplayData:{dav2 名小文字}/store_image[{ContextualPresentations の番号}]</c>、
/// アイテムのロッカー画像なら <c>fn/{version}/{BackendType}:{itemid小文字}/locker_preview_image</c>。
/// 未リリースのアイテム (動的 pak に入っているもの) はその pak の AES キーを足さないと 404 になる。
/// ReleaseKey はリリースごとに変わるので、起動のたびに fljpapi から最新の DefaultGame.ini を取って
/// [EpicCosmoService] の ReleaseKey / Prod を読む (取れなければ前回値を使う)。
/// </summary>
public static partial class CosmoImageService
{
    private const string DefaultBaseUrl = "https://cosmo.fdeb.live.use1a.on.epicgames.com/v1/item/";
    private const string DefaultGameIniUrl = "https://fljpapi.jp/api/v1/export?path=FortniteGame%2FConfig%2FDefaultGame.ini";
    private static string _baseUrl = DefaultBaseUrl;
    private static Task _releaseKeyRefresh = Task.CompletedTask;

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };
    // URL → PNG (取得できなかったものは null を入れて同じ URL を何度も叩かない)
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();
    private static readonly object IndexLock = new();
    private static IFileProvider _indexedProvider;
    private static Dictionary<string, string> _itemIndex;

    [GeneratedRegex(@"Release-(\d+\.\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ReleaseRegex();

    // ID の先頭 → バックエンド型。分からないものはアイテム本体のクラスから求める
    private static readonly (string Prefix, string Type)[] PrefixTypes =
    [
        ("Character_", "AthenaCharacter"), ("CID_", "AthenaCharacter"),
        ("Backpack_", "AthenaBackpack"), ("BID_", "AthenaBackpack"), ("PetCarrier_", "AthenaBackpack"),
        ("Pickaxe_", "AthenaPickaxe"), ("PID_", "AthenaPickaxe"),
        ("Glider_", "AthenaGlider"),
        ("EID_", "AthenaDance"), ("Emoji_", "AthenaDance"), ("SPID_", "AthenaDance"), ("Spray_", "AthenaDance"), ("Toy_", "AthenaDance"),
        ("Wrap_", "AthenaItemWrap"),
        ("MusicPack_", "AthenaMusicPack"),
        ("LSID_", "AthenaLoadingScreen"), ("LoadingScreen_", "AthenaLoadingScreen"),
        ("Trails_", "AthenaSkyDiveContrail"), ("Contrail_", "AthenaSkyDiveContrail"),
        ("Shoes_", "CosmeticShoes"),
    ];

    /// <summary>DAv2_Character_DryerPawn → Character_DryerPawn。DAv2_ でないものは null</summary>
    public static string GetItemId(string displayAssetName)
    {
        if (string.IsNullOrEmpty(displayAssetName) || !displayAssetName.StartsWith("DAv2_", StringComparison.OrdinalIgnoreCase))
            return null;
        var id = displayAssetName["DAv2_".Length..];
        return id.Length == 0 ? null : id;
    }

    public static string StoreImagePath(string version, string displayAssetName, int contextIndex) =>
        $"fn/{version}/AthenaItemShopOfferDisplayData:{displayAssetName.ToLowerInvariant()}/store_image[{contextIndex}]";

    public static string LockerImagePath(string version, string backendType, string itemId) =>
        $"fn/{version}/{backendType}:{itemId.ToLowerInvariant()}/locker_preview_image";

    /// <param name="aesKey">アセットが暗号化 pak にあるときはその AES キー。無ければ null</param>
    public static string BuildUrl(string path, string releaseKey, byte[] aesKey = null)
    {
        var key = DecodeBase64(releaseKey);
        aesKey ??= [];
        var pathLength = Encoding.UTF8.GetByteCount(path);
        var input = new byte[pathLength + key.Length + aesKey.Length];
        Encoding.UTF8.GetBytes(path, input);
        key.CopyTo(input, pathLength);
        aesKey.CopyTo(input, pathLength + key.Length);
        var hash = Convert.ToBase64String(SHA256.HashData(input)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return _baseUrl + hash + "/png";
    }

    /// <summary>起動時に呼ぶ。DefaultGame.ini の [EpicCosmoService] から ReleaseKey と配信 URL を取り直す</summary>
    public static void StartReleaseKeyRefresh() => _releaseKeyRefresh = Task.Run(RefreshReleaseKeyAsync);

    private static async Task RefreshReleaseKeyAsync()
    {
        try
        {
            var ini = await Client.GetStringAsync(DefaultGameIniUrl).ConfigureAwait(false);
            var (releaseKey, prod) = ParseCosmoSection(ini);
            if (!string.IsNullOrEmpty(prod) && Uri.TryCreate(prod, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                _baseUrl = prod.EndsWith('/') ? prod : prod + "/";
            if (string.IsNullOrEmpty(releaseKey))
            {
                Log.Warning("Cosmo: ReleaseKey was not found in DefaultGame.ini, keeping {Key}", UserSettings.Default.CosmoReleaseKey);
                return;
            }
            DecodeBase64(releaseKey); // 壊れた値で上書きしない
            if (releaseKey != UserSettings.Default.CosmoReleaseKey)
                Log.Information("Cosmo: ReleaseKey updated {Old} -> {New}", UserSettings.Default.CosmoReleaseKey, releaseKey);
            UserSettings.Default.CosmoReleaseKey = releaseKey;
        }
        catch (Exception e)
        {
            Log.Warning(e, "Cosmo: could not fetch the ReleaseKey, keeping {Key}", UserSettings.Default.CosmoReleaseKey);
        }
    }

    public static (string ReleaseKey, string Prod) ParseCosmoSection(string ini)
    {
        string releaseKey = null, prod = null;
        var inSection = false;
        foreach (var raw in ini.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                if (inSection) break;
                inSection = line.Equals("[EpicCosmoService]", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection) continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var name = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim().Trim('"');
            if (name.Equals("ReleaseKey", StringComparison.OrdinalIgnoreCase)) releaseKey = value;
            else if (name.Equals("Prod", StringComparison.OrdinalIgnoreCase)) prod = value;
        }
        return (releaseKey, prod);
    }

    /// <summary>
    /// DAv2_* の表示アセットの <paramref name="contextIndex"/> 番目の ContextualPresentations に当たるショップ画像を
    /// cosmo から取る。無ければアイテムのロッカー画像を試す。どちらも取れなければ null
    /// </summary>
    public static SKBitmap TryGetOfferImage(UObject displayAsset, int contextIndex)
    {
        try
        {
            var name = displayAsset?.Name;
            var itemId = GetItemId(name);
            if (itemId == null) return null;
            // 起動直後に開いたときは取得を少し待つ
            if (!_releaseKeyRefresh.IsCompleted) _releaseKeyRefresh.Wait(TimeSpan.FromSeconds(15));
            var releaseKey = UserSettings.Default.CosmoReleaseKey?.Trim();
            if (string.IsNullOrEmpty(releaseKey)) return null;

            var version = GetVersion();
            if (version == null)
            {
                Log.Warning("Cosmo: could not determine the Fortnite version for {Asset}", name);
                return null;
            }

            var aesKey = GetArchiveKey(displayAsset);
            var paths = new List<string> { StoreImagePath(version, name, contextIndex) };
            if (!itemId.StartsWith("Bundle_", StringComparison.OrdinalIgnoreCase))
                paths.AddRange(GetBackendTypes(itemId, displayAsset.Owner?.Provider).Select(type => LockerImagePath(version, type, itemId)));

            foreach (var path in paths)
            {
                // 暗号化 pak のものは AES キー込みで、念のためキー無しも試す
                foreach (var key in aesKey != null ? new[] { aesKey, null } : new byte[][] { null })
                {
                    var url = BuildUrl(path, releaseKey, key);
                    var png = Cache.GetOrAdd(url, Download);
                    if (png == null) continue;
                    Log.Information("Cosmo: {Path} (aes: {Aes}) -> {Url}", path, key != null, url);
                    return SKBitmap.Decode(png);
                }
            }

            Log.Information("Cosmo: no image for {Asset}[{Index}] ({Version}, aes: {Aes})", name, contextIndex, version, aesKey != null);
        }
        catch (Exception e)
        {
            Log.Warning(e, "Cosmo: failed to get the offer image of {Asset}", displayAsset?.Name);
        }
        return null;
    }

    /// <summary>アセットのパッケージが入っている pak/utoc が暗号化されていれば、その AES キー</summary>
    private static byte[] GetArchiveKey(UObject asset)
    {
        var provider = asset.Owner?.Provider;
        var packageName = asset.Owner?.Name;
        if (provider is not IVfsFileProvider vfsProvider || string.IsNullOrEmpty(packageName) ||
            !provider.TryGetGameFile(packageName, out var file) ||
            file is not VfsEntry { Vfs: IAesVfsReader { IsEncrypted: true } reader } ||
            !vfsProvider.Keys.TryGetValue(reader.EncryptionKeyGuid, out var key) || key == null || key.IsDefault)
            return null;
        return key.Key;
    }

    private static byte[] Download(string url)
    {
        try
        {
            using var response = Client.GetAsync(url).GetAwaiter().GetResult();
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var bytes = response.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return bytes.Length > 0 ? bytes : null;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Log.Warning(e, "Cosmo: request failed {Url}", url);
            return null;
        }
    }

    private static byte[] DecodeBase64(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        return Convert.FromBase64String(s);
    }

    /// <summary>"44.00" のような形。LIVE マニフェスト → ランチャーのインストール情報 → マッピング名の順</summary>
    public static string GetVersion()
    {
        var cue4Parse = ApplicationService.ApplicationView.CUE4Parse;
        // LauncherInstalled.dat の AppVersion は更新後も古いまま残ることがある (44.00 なのに 42.30) ので最後にする
        foreach (var candidate in new[] { cue4Parse?.LiveBuildVersion, GetInstalledBranchName(),
                     Uri.UnescapeDataString(Path.GetFileName(cue4Parse?.MappingsFilePath ?? string.Empty)), GetLauncherAppVersion() })
        {
            if (string.IsNullOrEmpty(candidate)) continue;
            var match = ReleaseRegex().Match(candidate);
            if (match.Success) return match.Groups[1].Value;
        }
        return null;
    }

    /// <summary>インストール先の Engine\Build\Build.version の BranchName ("++Fortnite+Release-44.00")</summary>
    private static string GetInstalledBranchName()
    {
        try
        {
            var gameDirectory = UserSettings.Default.CurrentDir?.GameDirectory;
            if (string.IsNullOrEmpty(gameDirectory) || !Directory.Exists(gameDirectory)) return null;
            for (var directory = new DirectoryInfo(gameDirectory); directory != null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "Engine", "Build", "Build.version");
                if (!File.Exists(path)) continue;
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                return document.RootElement.TryGetProperty("BranchName", out var branch) ? branch.GetString() : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Log.Warning(e, "Cosmo: could not read Build.version");
        }
        return null;
    }

    private static string GetLauncherAppVersion()
    {
        try
        {
            var gameDirectory = UserSettings.Default.CurrentDir?.GameDirectory;
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
            if (string.IsNullOrEmpty(gameDirectory) || !File.Exists(path)) return null;

            var fullGameDirectory = Path.GetFullPath(gameDirectory);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("InstallationList", out var list)) return null;
            foreach (var installation in list.EnumerateArray())
            {
                if (!installation.TryGetProperty("InstallLocation", out var location) ||
                    !installation.TryGetProperty("AppVersion", out var appVersion) ||
                    location.GetString() is not { Length: > 0 } installLocation) continue;
                var root = Path.GetFullPath(installLocation).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullGameDirectory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return appVersion.GetString();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Log.Warning(e, "Cosmo: could not read the Epic Games Launcher installations");
        }
        return null;
    }

    private static IEnumerable<string> GetBackendTypes(string itemId, IFileProvider provider)
    {
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (prefix, type) in PrefixTypes)
        {
            if (itemId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && yielded.Add(type))
                yield return type;
        }
        if (yielded.Count > 0) yield break;
        // コンパニオンは cosmo に見当たらない (44.00 で型名を総当たりしても 404)。ローカルのアイコンに任せる
        if (itemId.StartsWith("Companion_", StringComparison.OrdinalIgnoreCase)) yield break;

        if (GetItemClassType(itemId, provider) is { } fromItem && yielded.Add(fromItem))
            yield return fromItem;

        // Sparks_HotRanch_Guitar のように楽器名が末尾にあるもの
        if (itemId.StartsWith("Sparks_", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var (word, type) in new[] { ("Guitar", "SparksGuitar"), ("Mic", "SparksMicrophone"), ("Bass", "SparksBass"),
                         ("Drum", "SparksDrums"), ("Keytar", "SparksKeyboard"), ("Keyboard", "SparksKeyboard") })
            {
                if (itemId.Contains(word, StringComparison.OrdinalIgnoreCase) && yielded.Add(type))
                    yield return type;
            }
        }
    }

    /// <summary>アイテム定義のクラス (AthenaCharacterItemDefinition 等) からバックエンド型を求める</summary>
    private static string GetItemClassType(string itemId, IFileProvider provider)
    {
        if (provider == null) return null;
        var index = GetItemIndex(provider);
        if (!index.TryGetValue(itemId, out var packagePath) || !provider.TryLoadPackageObject(packagePath + "." + itemId, out UObject item))
            return null;

        var className = item.ExportType;
        var classStruct = item.Class?.Load() as UStruct;
        for (var i = 0; i < 8 && className.EndsWith("_C", StringComparison.Ordinal) && classStruct != null; i++)
        {
            classStruct = classStruct.SuperStruct?.Load<UStruct>();
            if (classStruct != null) className = classStruct.Name;
        }
        return ClassToBackendType(className);
    }

    public static string ClassToBackendType(string className)
    {
        if (string.IsNullOrEmpty(className)) return null;
        var type = className;
        foreach (var suffix in new[] { "ItemDefinition", "Definition" })
        {
            if (type.EndsWith(suffix, StringComparison.Ordinal)) { type = type[..^suffix.Length]; break; }
        }
        if (type.StartsWith("Fort", StringComparison.Ordinal)) type = type[4..];
        return type switch
        {
            "AthenaEmoji" or "AthenaSpray" or "AthenaToy" => "AthenaDance",
            "AthenaPetCarrier" => "AthenaBackpack",
            "SparksMic" => "SparksMicrophone",
            _ => type
        };
    }

    private static Dictionary<string, string> GetItemIndex(IFileProvider provider)
    {
        lock (IndexLock)
        {
            if (_itemIndex != null && ReferenceEquals(_indexedProvider, provider)) return _itemIndex;

            var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in provider.Files.Keys)
            {
                if (!path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ||
                    path.Contains("/NewDisplayAssets/", StringComparison.OrdinalIgnoreCase) ||
                    !(path.Contains("/Cosmetics/", StringComparison.OrdinalIgnoreCase) || path.Contains("/Items/", StringComparison.OrdinalIgnoreCase)))
                    continue;
                var slash = path.LastIndexOf('/');
                var name = path[(slash + 1)..^".uasset".Length];
                index.TryAdd(name, path[..^".uasset".Length]);
            }
            _indexedProvider = provider;
            return _itemIndex = index;
        }
    }
}
