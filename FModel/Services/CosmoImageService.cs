using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.VirtualFileSystem;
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
/// ReleaseKey と配信先は、読み込んでいるゲームの DefaultGame.ini の [EpicCosmoService] (ReleaseKey / Prod) から読む。
/// そのため鍵は常に読み込んだビルドと一致し、外部 API にも依存しない。通信は <see cref="ViewModels.ApiEndpoints.CosmoApiEndpoint"/>。
/// </summary>
public static partial class CosmoImageService
{
    private const string CosmoSection = "EpicCosmoService";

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

    /// <param name="baseUrl">DefaultGame.ini の Prod ("https://cosmo.fdeb.live.use1a.on.epicgames.com/v1/item/")</param>
    /// <param name="aesKey">アセットが暗号化 pak にあるときはその AES キー。無ければ null</param>
    public static string BuildUrl(string baseUrl, string path, string releaseKey, byte[] aesKey = null)
    {
        var key = DecodeBase64(releaseKey);
        aesKey ??= [];
        var pathLength = Encoding.UTF8.GetByteCount(path);
        var input = new byte[pathLength + key.Length + aesKey.Length];
        Encoding.UTF8.GetBytes(path, input);
        key.CopyTo(input, pathLength);
        aesKey.CopyTo(input, pathLength + key.Length);
        var hash = Convert.ToBase64String(SHA256.HashData(input)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        return baseUrl.TrimEnd('/') + "/" + hash + "/png";
    }

    /// <summary>読み込んでいるゲームの DefaultGame.ini の [EpicCosmoService] から ReleaseKey と Prod を読む。無ければ null</summary>
    public static (string ReleaseKey, string BaseUrl)? GetCosmoSettings(IFileProvider provider)
    {
        var config = provider?.DefaultGame;
        if (config == null) return null;

        var releaseKey = GetConfigValue(config, "ReleaseKey");
        var baseUrl = GetConfigValue(config, "Prod");
        if (string.IsNullOrEmpty(releaseKey) || string.IsNullOrEmpty(baseUrl) ||
            !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;
        return (releaseKey, baseUrl);
    }

    private static string GetConfigValue(CustomConfigIni config, string key)
    {
        var values = new List<string>();
        config.EvaluatePropertyValues(CosmoSection, key, values);
        return values.LastOrDefault()?.Trim().Trim('"');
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
            // DefaultGame.ini に [EpicCosmoService] が無いゲーム・ビルドでは何もしない (通信もしない)
            if (GetCosmoSettings(displayAsset.Owner?.Provider) is not { } settings) return null;
            var (releaseKey, baseUrl) = settings;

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

            var api = ApplicationService.ApiEndpointView.CosmoApi;
            foreach (var path in paths)
            {
                // 暗号化 pak のものは AES キー込みで、念のためキー無しも試す
                foreach (var key in aesKey != null ? new[] { aesKey, null } : new byte[][] { null })
                {
                    var url = BuildUrl(baseUrl, path, releaseKey, key);
                    if (api.GetImage(url) is not { } png) continue;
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
