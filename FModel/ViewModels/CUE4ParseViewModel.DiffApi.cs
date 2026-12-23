using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FModel.Services;
using FModel.Api.Models;
using FModel.Views.Resources.Controls;
using FModel.Views.Resources.Controls.Diff;

namespace FModel.ViewModels;

public partial class CUE4ParseViewModel
{
    /// <summary>
    /// Extensions api.fortniteapi.com is able to export, everything else has no comparable json representation.
    /// </summary>
    private static readonly HashSet<string> _apiDiffableExtensions = new(StringComparer.OrdinalIgnoreCase) { "uasset", "umap" };

    /// <summary>
    /// 前のビルドから追加・変更されたファイルを FLJP API の changes/list で取り、ツリーとエクスプローラーに印を付ける（Fortnite のみ）。
    /// 取れなくてもパッケージの表示には関係しないので、警告を出すだけにする。
    /// </summary>
    public async Task LoadChangeMarks()
    {
        if (Provider is null || !string.Equals(Provider.ProjectName, "FortniteGame", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var api = ApplicationService.Api.FljpApi;
            var builds = await api.ResolveBuildsAsync(LiveBuildVersion ?? CosmoImageService.GetVersion(), CancellationToken.None).ConfigureAwait(false);
            if (builds is not { } b)
                return;

            var result = await api.GetChangedFilesAsync(b.From, b.To, CancellationToken.None).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: {result.Error}", Constants.WHITE, true));
                return;
            }

            // 削除されたファイルはローカルに無いので、追加と変更だけ。ツリーと同じ大文字・小文字のパスで覚える
            var changeKinds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var change in result.Changes)
            {
                if (change.Kind is "added" or "modified" && Provider.Files.TryGetValue(change.Path, out var asset))
                    changeKinds[asset.Path] = change.Kind;
            }

            await Application.Current.Dispatcher.InvokeAsync(() => AssetsFolder.SetChangeMarks(changeKinds));
        }
        catch (Exception e)
        {
            FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: {e.Message}", Constants.WHITE, true));
        }
    }

    /// <summary>
    /// Compares the local (current) state of <paramref name="assetPath"/> against the same asset in the previously
    /// shipped build, fetched from api.fortniteapi.com. Local content is shown on the right, the API one on the left.
    /// FLJP API の changes/file で比較できればそれを使い、できなければ api.fortniteapi.com の書き出しと比べる。
    /// エラーとして出すのは、どちらからも答えが得られなかったときだけ。
    /// </summary>
    public async Task ShowApiAssetDiff(string assetPath, CancellationToken token = default)
    {
        if (Provider is null || !string.Equals(Provider.ProjectName, "FortniteGame", StringComparison.OrdinalIgnoreCase))
        {
            FLogger.Append(ELog.Warning, () =>
                FLogger.Text("Comparing against a previous version is only available for Fortnite.", Constants.WHITE, true));
            return;
        }

        var apiPath = assetPath.Replace('\\', '/');
        var extension = Path.GetExtension(apiPath).TrimStart('.');

        // まず FLJP API の changes/file で一つ前のビルドとの差分を取る。取れなかったときだけ従来の比較に回す
        var (isShown, fljpError) = await TryShowFljpFileDiff(apiPath, extension, token).ConfigureAwait(false);
        if (isShown)
            return;

        var fileName = Path.GetFileName(apiPath);
        if (!_apiDiffableExtensions.Contains(extension))
        {
            LogFallbackFailure($"fortniteapi.com can only export packages, '{extension}' is not supported");
            return;
        }

        var endpoint = ApplicationService.Api.FortniteApiCom;
        var (version, versionError) = await endpoint.GetPreviousVersionAsync(token).ConfigureAwait(false);
        if (version is null)
        {
            LogFallbackFailure($"fortniteapi.com returned an error ({versionError})");
            return;
        }

        var result = await endpoint.GetExportAsync(apiPath, version.Id, token).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            // a 404 only means that this build, which may be older than the previous one, has nothing to compare with
            LogFallbackFailure(result.IsNotFound
                ? $"version {version.Id} of fortniteapi.com does not have {fileName}"
                : $"fortniteapi.com returned an error for {fileName} ({result.Error})");
            return;
        }

        if (fljpError != null)
        {
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"{fileName} was compared with fortniteapi.com, FLJP API could not do it ({fljpError})", Constants.WHITE, true));
        }

        var left = SplitIntoChunks(result.Json);
        var localFile = TryGetFileByPathOrName(Provider.Files, assetPath);
        List<string> right = localFile != null ? SplitIntoChunks(ExtractTextForDiff(Provider, localFile)) : [];

        var titleExtra = $"{fileName} ({version.Id} → local)";

        await Application.Current.Dispatcher.Invoke(async () =>
        {
            object diffContent;
            if (AreTextsEqual(left, right))
            {
                diffContent = new SameDataMessage();
            }
            else
            {
                var viewer = new DataDiffViewer(left, right, extension);
                await viewer.Initialize();
                diffContent = viewer;
            }

            SetDiffTabContent(titleExtra, diffContent);
        });
        return;

        // FLJP API が答えていれば情報として、どちらもだめだったときだけエラーとして出す
        void LogFallbackFailure(string reason)
        {
            if (fljpError is null)
                FLogger.Append(ELog.Information, () => FLogger.Text(reason, Constants.WHITE, true));
            else
                FLogger.Append(ELog.Error, () => FLogger.Text($"Could not compare {fileName}: FLJP API: {fljpError} / {reason}", Constants.WHITE, true));
        }
    }

    /// <summary>
    /// FLJP API の changes/file で、一つ前のビルドから <paramref name="apiPath"/> がどう変わったかを表示する。
    /// API は変わった箇所 (hunk) しか返さないので、その範囲だけを左右に並べる。
    /// 新しく追加されたファイルは比べる相手が無いので、ローカルの内容をすべて追加として表示する。
    /// 表示できなかったときは IsShown が false（呼び出し元が従来の比較に回す）。API が答えられなかったときは、その理由が Error に入る。
    /// </summary>
    private async Task<(bool IsShown, string Error)> TryShowFljpFileDiff(string apiPath, string extension, CancellationToken token)
    {
        FljpFileChangesResult result;
        try
        {
            // LIVE で読んだときはそのビルド、ローカルのインストールはその版 ("44.00") を比較先にする。
            // 比較元は API の "previous" に任せず、バージョン番号で一つ前のビルドを選ぶ
            var api = ApplicationService.Api.FljpApi;
            var builds = await api.ResolveBuildsAsync(LiveBuildVersion ?? CosmoImageService.GetVersion(), token).ConfigureAwait(false);
            result = builds is { } b
                ? await api.GetFileChangesAsync(apiPath, b.From, b.To, token).ConfigureAwait(false)
                : new FljpFileChangesResult { Error = "this build is not archived by FLJP API" };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            result = new FljpFileChangesResult { Error = e.Message };
        }

        var fileName = Path.GetFileName(apiPath);
        if (!result.IsSuccess)
            return (false, result.Error);

        var changes = result.Changes;
        var titleExtra = $"{fileName} ({ShortBuildName(changes.From)} → {ShortBuildName(changes.To)})";

        switch (changes.Change)
        {
            case "added":
            case "removed":
            case "binary":
                // 行の差分が無いもの。サーバーの説明をログに出し、追加されたファイル以外の中身は従来の比較で見せる
                FLogger.Append(ELog.Information, () =>
                    FLogger.Text($"FLJP API: {fileName} is {changes.Change} ({changes.Message})", Constants.WHITE, true));
                if (changes.Change != "added" || TryGetFileByPathOrName(Provider.Files, apiPath) is not { } localFile)
                    return (false, null);

                var localImage = LoadTabImageForDiff(Provider, localFile);
                await Application.Current.Dispatcher.Invoke(async () =>
                    SetDiffTabContent(titleExtra, await CreateDiffViewer(null, localFile, null, localImage, extension)));
                return (true, null);
            case "unchanged":
                Application.Current.Dispatcher.Invoke(() => SetDiffTabContent(titleExtra, new SameDataMessage()));
                return (true, null);
        }

        if (changes.Truncated)
        {
            FLogger.Append(ELog.Warning, () =>
                FLogger.Text($"FLJP API: the diff of {fileName} is too large and was cut short", Constants.WHITE, true));
        }

        FLogger.Append(ELog.Information, () =>
            FLogger.Text($"FLJP API: {fileName} +{changes.AddedLines} -{changes.RemovedLines} lines ({changes.From} → {changes.To})", Constants.WHITE, true));

        var (left, right) = BuildSidesFromHunks(changes.Hunks);
        await Application.Current.Dispatcher.Invoke(async () =>
        {
            var viewer = new DataDiffViewer(SplitIntoChunks(left), SplitIntoChunks(right), extension);
            await viewer.Initialize();
            SetDiffTabContent(titleExtra, viewer);
        });
        return (true, null);
    }

    /// <summary>
    /// hunk の行を比較元（' ' と '-'）と比較先（' ' と '+'）に振り分ける。
    /// hunk の境目には両側に同じ見出し行を入れ、どこからどこまでが変わった範囲かわかるようにする。
    /// </summary>
    private static (string Left, string Right) BuildSidesFromHunks(IEnumerable<FljpDiffHunk> hunks)
    {
        var left = new StringBuilder();
        var right = new StringBuilder();

        foreach (var hunk in hunks ?? [])
        {
            if (!string.IsNullOrEmpty(hunk.Header))
            {
                left.AppendLine(hunk.Header);
                right.AppendLine(hunk.Header);
            }

            foreach (var line in hunk.Lines ?? [])
            {
                if (string.IsNullOrEmpty(line))
                {
                    left.AppendLine();
                    right.AppendLine();
                    continue;
                }

                var text = line[1..];
                switch (line[0])
                {
                    case '-':
                        left.AppendLine(text);
                        break;
                    case '+':
                        right.AppendLine(text);
                        break;
                    default:
                        left.AppendLine(text);
                        right.AppendLine(text);
                        break;
                }
            }
        }

        return (left.ToString(), right.ToString());
    }

    // "++Fortnite+Release-44.00-CL-61084164-Windows" → "44.00"。形が違えばそのまま返す
    internal static string ShortBuildName(string build)
    {
        if (string.IsNullOrEmpty(build)) return "?";
        var start = build.IndexOf("Release-", StringComparison.Ordinal);
        if (start < 0) return build;
        start += "Release-".Length;
        var end = build.IndexOf('-', start);
        return end > start ? build[start..end] : build[start..];
    }
}
