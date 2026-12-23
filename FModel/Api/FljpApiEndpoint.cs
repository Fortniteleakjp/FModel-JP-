using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FModel.Framework;
using FModel.Api.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using Serilog;

namespace FModel.Api;

/// <summary>FLJP API (fljpapi.jp)。Fortnite のビルド間の差分などを取る</summary>
public class FljpApiEndpoint : AbstractApiProvider
{
    private const string ChangesFileUrl = "https://fljpapi.jp/api/v1/changes/file";
    private const string VersionsUrl = "https://fljpapi.jp/api/v1/versions";
    private const string ChangesListUrl = "https://fljpapi.jp/api/v1/changes/list";
    private const string ExportUrl = "https://fljpapi.jp/api/v1/export";

    public FljpApiEndpoint(RestClient client) : base(client) { }

    /// <summary>
    /// 1 ファイルの、ビルド間で変わった行を取る。アセットはサーバー側で JSON にしてから比較される。
    /// </summary>
    /// <param name="path">仮想パス (例: FortniteGame/Content/Athena/Items/Foo.uasset)</param>
    /// <param name="from">比較元のビルド。"previous"、"43.10"、ビルド名のどれでもよい</param>
    /// <param name="to">比較先のビルド。null なら API 側の現在のビルド</param>
    public async Task<FljpFileChangesResult> GetFileChangesAsync(string path, string from, string to, CancellationToken token)
    {
        var request = new FRestRequest(ChangesFileUrl)
        {
            // 古いビルドをサーバー側で読み込むことがあるので長めに待つ
            Timeout = TimeSpan.FromSeconds(120)
        };
        request.AddQueryParameter("path", path);
        request.AddQueryParameter("from", from);
        if (!string.IsNullOrEmpty(to)) request.AddQueryParameter("to", to);
        request.AddQueryParameter("format", "json");

        var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);

        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            return new FljpFileChangesResult { Error = DescribeFailure(response) };

        try
        {
            var changes = JsonConvert.DeserializeObject<FljpFileChanges>(response.Content);
            return changes?.Change == null
                ? new FljpFileChangesResult { Error = "Unexpected response from FLJP API" }
                : new FljpFileChangesResult { Changes = changes };
        }
        catch (JsonException e)
        {
            return new FljpFileChangesResult { Error = $"Unexpected response from FLJP API: {e.Message}" };
        }
    }

    /// <summary>
    /// 1 つのビルドの .locres を、名前空間 → キー → 文字列の形で取る（export に version を付けたもの）。
    /// </summary>
    /// <param name="path">仮想パス (例: FortniteGame/Content/Localization/Game/ja/Game.locres)</param>
    /// <param name="build">読むビルド。読み込まれていなければサーバー側で読み込ませる</param>
    public async Task<FljpLocresResult> GetLocresAsync(string path, string build, CancellationToken token)
    {
        var request = new FRestRequest(ExportUrl)
        {
            // 古いビルドをサーバー側で読み込むことがあるので長めに待つ
            Timeout = TimeSpan.FromSeconds(120)
        };
        request.AddQueryParameter("path", path);
        request.AddQueryParameter("version", build);
        request.AddQueryParameter("loadVersion", "true");

        var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);

        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            return new FljpLocresResult { Error = DescribeFailure(response) };

        try
        {
            var entries = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, string>>>(response.Content);
            return entries == null
                ? new FljpLocresResult { Error = "Unexpected response from FLJP API" }
                : new FljpLocresResult { Entries = entries };
        }
        catch (JsonException e)
        {
            return new FljpLocresResult { Error = $"Unexpected response from FLJP API: {e.Message}" };
        }
    }

    /// <summary>
    /// 1 つのビルドのアセットを、CUE4Parse で JSON にしたエクスポートの配列として取る（export に version を付けたもの）。
    /// </summary>
    /// <param name="path">仮想パス (例: FortniteGame/Content/Athena/Items/Foo.uasset)</param>
    /// <param name="build">読むビルド。読み込まれていなければサーバー側で読み込ませる</param>
    public async Task<FljpAssetJsonResult> GetAssetJsonAsync(string path, string build, CancellationToken token)
    {
        var request = new FRestRequest(ExportUrl)
        {
            // 古いビルドをサーバー側で読み込むことがあるので長めに待つ
            Timeout = TimeSpan.FromSeconds(120)
        };
        request.AddQueryParameter("path", path);
        request.AddQueryParameter("version", build);
        request.AddQueryParameter("loadVersion", "true");

        var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);

        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            return new FljpAssetJsonResult { Error = DescribeFailure(response) };

        try
        {
            // { "hash", "entries", "bytes", "jsonOutput": [エクスポート...] }
            return JObject.Parse(response.Content)["jsonOutput"] is JArray exports
                ? new FljpAssetJsonResult { Exports = exports }
                : new FljpAssetJsonResult { Error = "Unexpected response from FLJP API" };
        }
        catch (JsonException e)
        {
            return new FljpAssetJsonResult { Error = $"Unexpected response from FLJP API: {e.Message}" };
        }
    }

    /// <summary>
    /// ビルド間で追加・削除・変更されたファイルを、全ページ読んでまとめて返す。変更は、中身が本当に変わったものだけ (contentOnly)。
    /// API が中身を比べられないとき (409) や準備中 (503) は、contentOnly を付けずに大きさの変わったファイルを取る。
    /// </summary>
    /// <param name="from">比較元のビルド</param>
    /// <param name="to">比較先のビルド。null なら API 側の現在のビルド</param>
    /// <param name="progress">読み終わったページを "3/20" の形で知らせる</param>
    public async Task<FljpChangeListResult> GetChangedFilesAsync(string from, string to, CancellationToken token, IProgress<string> progress = null)
    {
        FljpChangeListSummary summary = null;
        var changes = new List<FljpChangedFile>();
        var contentOnly = true;
        var pending = 0;

        for (int page = 1, totalPages = 1; page <= totalPages; page++)
        {
            var request = new FRestRequest(ChangesListUrl)
            {
                // 初回はサーバー側で比較するので長めに待つ
                Timeout = TimeSpan.FromSeconds(120)
            };
            request.AddQueryParameter("from", from);
            if (!string.IsNullOrEmpty(to)) request.AddQueryParameter("to", to);
            if (contentOnly) request.AddQueryParameter("contentOnly", "true");
            request.AddQueryParameter("page", page.ToString());
            request.AddQueryParameter("pageSize", "10000"); // API の上限。大きな更新は 20 万件あるので往復を減らす

            var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
            Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);

            if (contentOnly && (int) response.StatusCode is (409 or 503))
            {
                // 最初のページから取り直す
                contentOnly = false;
                summary = null;
                changes.Clear();
                page = 0;
                totalPages = 1;
                continue;
            }

            if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
                return new FljpChangeListResult { Error = DescribeFailure(response) };

            FljpChangeListPage result;
            try
            {
                result = JsonConvert.DeserializeObject<FljpChangeListPage>(response.Content);
            }
            catch (JsonException e)
            {
                return new FljpChangeListResult { Error = $"Unexpected response from FLJP API: {e.Message}" };
            }

            if (result?.Summary == null)
                return new FljpChangeListResult { Error = "Unexpected response from FLJP API" };

            summary ??= result.Summary;
            pending = result.ContentCheck?.Pending ?? 0;
            changes.AddRange(result.Changes ?? []);
            totalPages = result.TotalPages;
            progress?.Report($"{page}/{totalPages}");
        }

        return new FljpChangeListResult { Summary = summary, Changes = changes, Pending = pending };
    }

    /// <summary>
    /// 比較先のビルドと、その一つ前のビルドの名前を、API が知っているビルドの中からバージョン番号で選ぶ。
    /// API の "previous" はアーカイブした日時の新しい順で選ぶので、後から取り込んだ古いビルド
    /// (例: 44.00 に対して 43.11 ではなく 43.10) を返すことがある。それを避けるため自前で決める。
    /// </summary>
    /// <param name="toBuild">
    /// 比較先。ビルド名 (LIVE)、"44.00" のようなバージョン (ローカルのインストール。API にあるその版の最新のビルドを使う)、
    /// null なら API の現在のビルド
    /// </param>
    /// <returns>決められなければ null</returns>
    public async Task<(string From, string To)?> ResolveBuildsAsync(string toBuild, CancellationToken token)
    {
        var request = new FRestRequest(VersionsUrl);
        var response = await _client.ExecuteAsync(request, token).ConfigureAwait(false);
        Log.Information("[{Method}] [{Status}({StatusCode})] '{Resource}'", request.Method, response.StatusDescription, (int) response.StatusCode, response.ResponseUri?.OriginalString);
        if (!response.IsSuccessful || string.IsNullOrEmpty(response.Content))
            return null;

        FljpVersions versions;
        try
        {
            versions = JsonConvert.DeserializeObject<FljpVersions>(response.Content);
        }
        catch (JsonException)
        {
            return null;
        }

        if (versions?.Builds is not { Count: > 0 })
            return null;

        var builds = versions.Builds
            .Select(b => (b.Build, Key: ParseBuild(b.Build)))
            .Where(x => x.Key != null)
            .OrderByDescending(x => x.Key.Value)
            .ToList();

        var to = string.IsNullOrEmpty(toBuild) ? versions.LiveBuild : toBuild;
        if (ParseBuild(to) == null)
        {
            // バージョンだけのときは、その版の中でいちばん新しいビルド。API に無い版なら比較できない
            if (!System.Version.TryParse(to, out var version))
                return null;
            to = builds.Where(x => x.Key.Value.Version == version).Select(x => x.Build).FirstOrDefault();
        }

        var target = ParseBuild(to);
        if (target == null)
            return null;

        // 比較先より古いもののうち、いちばん新しいもの（同じバージョンなら CL の大きい方）
        var from = builds
            .Where(x => x.Key.Value.CompareTo(target.Value) < 0)
            .Select(x => x.Build)
            .FirstOrDefault();
        return from == null ? null : (from, to);
    }

    // "++Fortnite+Release-43.11-CL-60803671-Windows" → (43.11, 60803671)。比べられる形でなければ null
    private static (System.Version Version, long Changelist)? ParseBuild(string build)
    {
        if (string.IsNullOrEmpty(build))
            return null;

        var match = Regex.Match(build, @"Release-(\d+(?:\.\d+)+)-CL-(\d+)");
        if (!match.Success || !System.Version.TryParse(match.Groups[1].Value, out var version))
            return null;

        long.TryParse(match.Groups[2].Value, out var changelist);
        return (version, changelist);
    }

    // 比較できないときは ProblemDetails の detail をそのまま見せる（どのビルドが足りないか書いてある）
    private static string DescribeFailure(RestResponse response)
    {
        if (!string.IsNullOrEmpty(response.Content))
        {
            try
            {
                var problem = JsonConvert.DeserializeObject<FljpProblem>(response.Content);
                if (!string.IsNullOrEmpty(problem?.Detail))
                    return string.IsNullOrEmpty(problem.Title) ? problem.Detail : $"{problem.Title}: {problem.Detail}";
            }
            catch (JsonException)
            {
                // ProblemDetails でなければ下のステータスだけ返す
            }
        }

        return response.ErrorMessage ?? $"HTTP {(int) response.StatusCode} {response.StatusDescription}";
    }
}
