using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CUE4Parse.FileProvider.Objects;
using FModel.Extensions;
using FModel.Framework;
using FModel.Services;
using FModel.Api.Models;
using FModel.Views.Resources.Controls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.ViewModels;

/// <summary>FLJP API の changes/list の 1 行。ローカルにあるファイルなら <see cref="Asset"/> が入る</summary>
public class ChangedFileItem
{
    public FljpChangedFile Change { get; }
    public GameFile Asset { get; }

    public string Kind => Change.Kind;
    public string KindText => ChangedFilesViewModel.KindText(Change.Kind);
    public string Path => Change.Path;
    public string Name => Change.Path[(Change.Path.LastIndexOf('/') + 1)..];
    public string Folder => Change.Path[..Math.Max(0, Change.Path.LastIndexOf('/'))];
    public string Archive => Change.Archive;
    public bool IsLocal => Asset != null;

    /// <summary>"1.2 MB → 1.3 MB"。追加・削除されたファイルと、表示が同じになる小さな変更は片方だけ</summary>
    public string SizeText => string.Join(" → ", new[] { Change.OldSize, Change.NewSize }.Where(x => x.HasValue).Select(x => StringExtensions.GetReadableSize(x.Value)).Distinct());

    /// <summary>"+1.2 KB" のような増減</summary>
    public string DeltaText
    {
        get
        {
            var delta = (Change.NewSize ?? 0) - (Change.OldSize ?? 0);
            return delta == 0 ? "±0" : (delta > 0 ? "+" : "-") + StringExtensions.GetReadableSize(Math.Abs(delta));
        }
    }

    public ChangedFileItem(FljpChangedFile change, GameFile asset)
    {
        Change = change;
        Asset = asset;
    }
}

/// <summary>種類の絞り込みボタン 1 つ分。<see cref="Kind"/> が null なら「すべて」</summary>
public record ChangedFileKindFilter(string Kind, string Text, int Count);

/// <summary>ツリー表示のフォルダー。左のパッケージのツリーと同じく、フォルダー、ファイルの順に並べる</summary>
public class ChangedFolderNode(string name)
{
    private readonly Dictionary<string, ChangedFolderNode> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ChangedFileItem> _files = [];

    public string Name { get; } = name;
    /// <summary>中のファイルがすべて同じ種類ならその種類、混ざっていれば modified</summary>
    public string Kind { get; private set; }
    public string KindText => ChangedFilesViewModel.KindText(Kind);
    public int Count { get; private set; }
    public bool IsExpanded { get; set; }
    public List<object> Children { get; private set; }

    public static List<object> Build(IEnumerable<ChangedFileItem> items)
    {
        var root = new ChangedFolderNode(string.Empty);
        foreach (var item in items)
        {
            var node = root;
            foreach (var name in item.Folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!node._folders.TryGetValue(name, out var child))
                    node._folders.Add(name, child = new ChangedFolderNode(name));
                node = child;
                node.Kind = node.Kind == null || node.Kind == item.Kind ? item.Kind : "modified";
                node.Count++;
            }
            node._files.Add(item);
        }

        root.Sort();
        // 一つしか無いフォルダーは開いておく（FortniteGame/Content/... のような深い階層をすぐ見られるように）
        for (var children = root.Children; children is [ChangedFolderNode only]; children = only.Children)
            only.IsExpanded = true;
        return root.Children;
    }

    private void Sort()
    {
        foreach (var folder in _folders.Values)
            folder.Sort();
        Children = [.._folders.Values.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase), .._files.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>
/// 一つ前のビルドから追加・変更・削除されたファイルの一覧（FLJP API の changes/list）と、
/// 選んだファイルの変わった中身（changes/file）。
/// 比べるビルドは差分比較と同じ決め方で、LIVE ならそのビルド、ローカルのインストールならその版。
/// </summary>
public class ChangedFilesViewModel : ViewModel
{
    // 一覧を矢印キーで送っている間は取りに行かない
    private static readonly TimeSpan DetailDelay = TimeSpan.FromMilliseconds(350);
    private const int MaxDiffLines = 20000;
    private const int MaxDiffLineLength = 1000;

    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;
    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;

    private (string From, string To) _builds;
    private CancellationTokenSource _detailCancellation;

    public RangeObservableCollection<ChangedFileItem> Items { get; } = [];
    public ListCollectionView ItemsView { get; }

    private string _title = string.Empty;
    /// <summary>"43.11 → 44.00"</summary>
    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    private string _summary = string.Empty;
    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    private string _visibleCount = string.Empty;
    public string VisibleCount
    {
        get => _visibleCount;
        private set => SetProperty(ref _visibleCount, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    private ChangedFileKindFilter[] _kindFilters = [];
    public ChangedFileKindFilter[] KindFilters
    {
        get => _kindFilters;
        private set => SetProperty(ref _kindFilters, value);
    }

    private ChangedFileKindFilter _selectedKindFilter;
    public ChangedFileKindFilter SelectedKindFilter
    {
        get => _selectedKindFilter;
        set
        {
            if (SetProperty(ref _selectedKindFilter, value))
                RefreshFilter();
        }
    }

    private string _filterText = string.Empty;
    public string FilterText
    {
        get => _filterText;
        set => SetProperty(ref _filterText, value);
    }

    private bool _isTreeView;
    /// <summary>一覧ではなく、フォルダーごとのツリーで表示する</summary>
    public bool IsTreeView
    {
        get => _isTreeView;
        set
        {
            if (SetProperty(ref _isTreeView, value))
                RefreshTree();
        }
    }

    private List<object> _treeRoots = [];
    public List<object> TreeRoots
    {
        get => _treeRoots;
        private set => SetProperty(ref _treeRoots, value);
    }

    private ChangedFileItem _selectedItem;
    public ChangedFileItem SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
                _ = LoadDetail(value);
        }
    }

    private string _detailKind;
    /// <summary>changes/file の change: modified / unchanged / added / removed / binary</summary>
    public string DetailKind
    {
        get => _detailKind;
        private set
        {
            if (SetProperty(ref _detailKind, value))
                RaisePropertyChanged(nameof(DetailKindText));
        }
    }

    public string DetailKindText => KindText(DetailKind);

    private string _detailLineCounts = string.Empty;
    /// <summary>"+12  -3" のような変わった行数</summary>
    public string DetailLineCounts
    {
        get => _detailLineCounts;
        private set => SetProperty(ref _detailLineCounts, value);
    }

    private string _detailMessage = string.Empty;
    public string DetailMessage
    {
        get => _detailMessage;
        private set => SetProperty(ref _detailMessage, value);
    }

    private string _detailText = string.Empty;
    /// <summary>変わった箇所。行頭が '+' なら追加、'-' なら削除、'─' なら場所の見出し</summary>
    public string DetailText
    {
        get => _detailText;
        private set => SetProperty(ref _detailText, value);
    }

    public ChangedFilesViewModel()
    {
        ItemsView = new ListCollectionView(Items) { Filter = ItemFilter };
    }

    public static string Text(string key, params object[] args)
    {
        var format = Application.Current?.TryFindResource(key) as string ?? key;
        return args.Length == 0 ? format : string.Format(format, args);
    }

    public static string KindText(string kind) => kind switch
    {
        "added" => Text("UI_ChangedFiles_Added"),
        "modified" => Text("UI_ChangedFiles_Modified"),
        "removed" => Text("UI_ChangedFiles_Removed"),
        "unchanged" => Text("UI_ChangedFiles_Unchanged"),
        "binary" => Text("UI_ChangedFiles_Binary"),
        _ => kind ?? string.Empty
    };

    public async Task Load(CancellationToken token = default)
    {
        IsLoading = true;
        Title = string.Empty;
        Summary = Text("UI_ChangedFiles_Loading");
        VisibleCount = string.Empty;
        KindFilters = [];
        SelectedItem = null;
        Items.Clear();
        TreeRoots = [];

        try
        {
            var downloading = true; // 遅れて届いた進み具合で結果を上書きしない
            var progress = new Progress<string>(x =>
            {
                if (downloading)
                    Summary = $"{Text("UI_ChangedFiles_Loading")} {x}";
            });
            var result = await Task.Run(() => GetChangedFiles(progress, token), token);
            downloading = false;
            if (!result.IsSuccess)
            {
                Summary = Text("UI_ChangedFiles_Failed", result.Error);
                FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: {Summary}", Constants.WHITE, true));
                return;
            }

            var files = _applicationView.CUE4Parse.Provider.Files;
            Items.AddRange(await Task.Run(() => result.Changes.Select(change =>
            {
                files.TryGetValue(change.Path, out var asset);
                return new ChangedFileItem(change, asset);
            }).ToList(), token));

            var summary = result.Summary;
            Title = GetTitle(summary.From, summary.To);
            // API は 1 回の比較で 20 万件までしか記録しない
            Summary = summary.Truncated
                ? Text("UI_ChangedFiles_Truncated", $"{Items.Count:N0}")
                : $"{summary.From}  →  {summary.To}";
            if (result.Pending > 0)
                Summary += $"  ({Text("UI_ChangedFiles_Pending", $"{result.Pending:N0}")})";

            // summary の件数は contentOnly で除いたファイルも含むので、一覧から数える
            var counts = result.Changes.CountBy(x => x.Kind).ToDictionary();
            KindFilters =
            [
                new ChangedFileKindFilter(null, Text("UI_All"), result.Changes.Count),
                new ChangedFileKindFilter("added", KindText("added"), counts.GetValueOrDefault("added")),
                new ChangedFileKindFilter("modified", KindText("modified"), counts.GetValueOrDefault("modified")),
                new ChangedFileKindFilter("removed", KindText("removed"), counts.GetValueOrDefault("removed"))
            ];
            SelectedKindFilter = KindFilters[0];
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"FLJP API: {Items.Count} changed files ({summary.From} → {summary.To})", Constants.WHITE, true));
        }
        catch (OperationCanceledException)
        {
            Summary = Text("UI_ChangedFiles_Failed", "Canceled");
        }
        catch (Exception e)
        {
            Summary = Text("UI_ChangedFiles_Failed", e.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    // 同じ版の中の更新 (44.00 → 44.00) は CL も付けて見分けられるようにする
    private static string GetTitle(string from, string to)
    {
        var (oldName, newName) = (CUE4ParseViewModel.ShortBuildName(from), CUE4ParseViewModel.ShortBuildName(to));
        return oldName != newName ? $"{oldName} → {newName}" : $"{oldName} ({Changelist(from)}) → {newName} ({Changelist(to)})";

        static string Changelist(string build) => Regex.Match(build, @"CL-\d+").Value;
    }

    private async Task<FljpChangeListResult> GetChangedFiles(IProgress<string> progress, CancellationToken token)
    {
        var api = ApplicationService.Api.FljpApi;
        var builds = await api.ResolveBuildsAsync(_applicationView.CUE4Parse.LiveBuildVersion ?? CosmoImageService.GetVersion(), token).ConfigureAwait(false);
        if (builds is not { } b)
            return new FljpChangeListResult { Error = "this build is not archived by FLJP API" };

        _builds = b;
        return await api.GetChangedFilesAsync(b.From, b.To, token, progress).ConfigureAwait(false);
    }

    /// <summary>選んだファイルが前のビルドからどう変わったかを changes/file で取って表示する（.locres は export で両方の中身を取る）</summary>
    private async Task LoadDetail(ChangedFileItem item)
    {
        _detailCancellation?.Cancel();
        var cancellation = _detailCancellation = new CancellationTokenSource();
        var token = cancellation.Token;

        DetailKind = item?.Kind;
        DetailLineCounts = string.Empty;
        DetailText = string.Empty;
        DetailMessage = item == null ? string.Empty : Text("UI_ChangedFiles_LoadingDetail");
        if (item == null)
            return;

        try
        {
            await Task.Delay(DetailDelay, token);
            var (from, to) = _builds;

            // locres はバイト単位の違いしか返らないので、両方のビルドの中身を取ってキーごとに比べる。取れなければ従来の表示にする
            if (item.Kind == "modified" && item.Path.EndsWith(".locres", StringComparison.OrdinalIgnoreCase) &&
                await LoadLocresDetail(item.Path, from, to, token))
                return;

            // アセットは両方のビルドの JSON（CUE4Parse で読んだもの）を取り、エクスポートとプロパティごとに比べる。
            // 取れないときや違いが見つからないときは、従来の行の差分にする
            if (item.Kind == "modified" && IsPackage(item.Path) && await LoadAssetDetail(item.Path, from, to, token))
                return;

            var result = await Task.Run(() => ApplicationService.Api.FljpApi.GetFileChangesAsync(item.Path, from, to, token), token);
            token.ThrowIfCancellationRequested(); // 中断した通信は例外ではなく失敗として返ってくる

            if (!result.IsSuccess)
            {
                DetailMessage = Text("UI_ChangedFiles_Failed", result.Error);
                return;
            }

            var changes = result.Changes;
            var hasStrings = false;
            var text = await Task.Run(() => FormatHunks(changes, out var cut, out hasStrings) + (cut ? "\n…" : string.Empty), token);
            token.ThrowIfCancellationRequested();

            DetailKind = changes.Change;
            if (changes.Change == "modified")
                DetailLineCounts = $"+{changes.AddedLines:N0}  -{changes.RemovedLines:N0}";
            DetailMessage = string.Join("\n", new[]
            {
                DescribeChange(changes),
                text.Length > 0 ? Text("UI_ChangedFiles_Legend") : string.Empty,
                hasStrings ? Text("UI_ChangedFiles_StringsMessage") : string.Empty
            }.Where(x => x.Length > 0));
            DetailText = text;
        }
        catch (OperationCanceledException)
        {
            // 別のファイルが選ばれた
        }
        catch (Exception e)
        {
            DetailMessage = Text("UI_ChangedFiles_Failed", e.Message);
        }
    }

    /// <summary>両方のビルドの .locres を取り、追加・変更・削除された文字列を表示する。取れなかったときは false</summary>
    private async Task<bool> LoadLocresDetail(string path, string from, string to, CancellationToken token)
    {
        var api = ApplicationService.Api.FljpApi;
        var results = await Task.WhenAll(
            Task.Run(() => api.GetLocresAsync(path, from, token), token),
            Task.Run(() => api.GetLocresAsync(path, to, token), token));
        token.ThrowIfCancellationRequested();

        if (results.FirstOrDefault(x => !x.IsSuccess) is { } failed)
        {
            FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: could not read {path} of both builds ({failed.Error})", Constants.WHITE, true));
            return false;
        }

        int added = 0, modified = 0, removed = 0, total = 0;
        var text = await Task.Run(() => FormatLocres(results[0].Entries, results[1].Entries, out added, out modified, out removed, out total), token);
        token.ThrowIfCancellationRequested();

        var changed = added + modified + removed > 0;
        DetailKind = "modified";
        DetailLineCounts = changed ? Text("UI_ChangedFiles_LocresCounts", $"{added:N0}", $"{modified:N0}", $"{removed:N0}") : string.Empty;
        DetailMessage = string.Join("\n", new[]
        {
            Text("UI_ChangedFiles_LocresMessage", $"{total:N0}"),
            changed ? Text("UI_ChangedFiles_Legend") : Text("UI_ChangedFiles_LocresUnchanged")
        });
        DetailText = text;
        return true;
    }

    /// <summary>
    /// .locres を名前空間とキーで突き合わせる。変わった文字列は前（-）と後（+）を、追加・削除された文字列はその文字列を、
    /// "名前空間 / キー" の行の下に出す
    /// </summary>
    private static string FormatLocres(Dictionary<string, Dictionary<string, string>> oldEntries, Dictionary<string, Dictionary<string, string>> newEntries,
        out int added, out int modified, out int removed, out int total)
    {
        var oldTexts = Flatten(oldEntries);
        var newTexts = Flatten(newEntries);
        total = newTexts.Count;

        var modifiedKeys = newTexts.Where(x => oldTexts.TryGetValue(x.Key, out var old) && old != x.Value).Select(x => x.Key).Order(StringComparer.Ordinal).ToList();
        var addedKeys = newTexts.Keys.Where(x => !oldTexts.ContainsKey(x)).Order(StringComparer.Ordinal).ToList();
        var removedKeys = oldTexts.Keys.Where(x => !newTexts.ContainsKey(x)).Order(StringComparer.Ordinal).ToList();
        (added, modified, removed) = (addedKeys.Count, modifiedKeys.Count, removedKeys.Count);

        var builder = new StringBuilder();
        var count = 0;
        var cut = !AppendSection("UI_ChangedFiles_LocresModified", modifiedKeys, key => [('-', oldTexts[key]), ('+', newTexts[key])]) ||
                  !AppendSection("UI_ChangedFiles_LocresAdded", addedKeys, key => [('+', newTexts[key])]) ||
                  !AppendSection("UI_ChangedFiles_LocresRemoved", removedKeys, key => [('-', oldTexts[key])]);
        return builder + (cut ? "\n…" : string.Empty);

        bool AppendSection(string title, List<string> keys, Func<string, (char Sign, string Text)[]> lines)
        {
            if (keys.Count == 0)
                return true;

            if (builder.Length > 0) builder.Append("\n\n");
            builder.Append(Text(title, $"{keys.Count:N0}"));
            foreach (var key in keys)
            {
                count += 2;
                if (count > MaxDiffLines)
                    return false;

                builder.Append("\n\n");
                AppendLine(builder, " " + key);
                foreach (var (sign, value) in lines(key))
                {
                    builder.Append('\n');
                    // 改行を含む文字列も 1 行で見せる
                    AppendLine(builder, sign + value.Replace("\r\n", "\\n").Replace("\n", "\\n"));
                }
            }

            return true;
        }

        // "名前空間 / キー" → 文字列。名前空間が空ならキーだけ
        static Dictionary<string, string> Flatten(Dictionary<string, Dictionary<string, string>> entries)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (ns, texts) in entries)
            {
                foreach (var (key, value) in texts ?? [])
                    result[string.IsNullOrEmpty(ns) ? key : $"{ns} / {key}"] = value ?? string.Empty;
            }

            return result;
        }
    }

    /// <summary>テキストにできないファイル: 大きさと変わった割合、どういうファイルか、中身を見せられない理由</summary>
    private static string DescribeBinary(FljpFileChanges changes)
    {
        var lines = new List<string> { Text("UI_ChangedFiles_BinaryMessage", $"{changes.Difference?.DifferingBytes ?? 0:N0}") };
        if (changes.Difference is { } difference && Math.Max(difference.OldBytes, difference.NewBytes) > 0)
        {
            var delta = difference.NewBytes - difference.OldBytes;
            var deltaText = delta == 0 ? "±0" : (delta > 0 ? "+" : "-") + StringExtensions.GetReadableSize(Math.Abs(delta));
            var percent = difference.DifferingBytes * 100.0 / Math.Max(difference.OldBytes, difference.NewBytes);
            lines.Add(Text("UI_ChangedFiles_BinarySize", StringExtensions.GetReadableSize(difference.OldBytes),
                StringExtensions.GetReadableSize(difference.NewBytes), deltaText, $"{percent:0.#}"));
        }

        if (AboutKey(changes.Path) is { } about)
            lines.Add(Text(about));
        lines.Add(Text("UI_ChangedFiles_BinaryNoContent"));
        if ((changes.NewError ?? changes.OldError) is { } error)
            lines.Add(error);
        return string.Join("\n", lines);
    }

    /// <summary>テキストにできない主なファイルの説明の翻訳キー</summary>
    private static string AboutKey(string path)
    {
        var name = path?[(path.LastIndexOf('/') + 1)..] ?? string.Empty;
        var extension = name[(name.LastIndexOf('.') + 1)..].ToLowerInvariant();
        return extension switch
        {
            "stinfo" => "UI_ChangedFiles_About_stinfo",
            "ushaderbytecode" => "UI_ChangedFiles_About_ushaderbytecode",
            "ubulk" or "uptnl" or "uexp" => "UI_ChangedFiles_About_ubulk",
            "locres" => "UI_ChangedFiles_About_locres",
            "bin" when name.Contains("AssetRegistry", StringComparison.OrdinalIgnoreCase) => "UI_ChangedFiles_About_AssetRegistry",
            _ => null
        };
    }

    private static bool IsPackage(string path) =>
        path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase);

    /// <summary>両方のビルドのアセットの JSON を取り、エクスポートとプロパティごとの違いを表示する。取れないか違いが無ければ false</summary>
    private async Task<bool> LoadAssetDetail(string path, string from, string to, CancellationToken token)
    {
        var api = ApplicationService.Api.FljpApi;
        var results = await Task.WhenAll(
            Task.Run(() => api.GetAssetJsonAsync(path, from, token), token),
            Task.Run(() => api.GetAssetJsonAsync(path, to, token), token));
        token.ThrowIfCancellationRequested();

        if (results.FirstOrDefault(x => !x.IsSuccess) is { } failed)
        {
            FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: could not read {path} of both builds ({failed.Error})", Constants.WHITE, true));
            return false;
        }

        int added = 0, modified = 0, removed = 0;
        var text = await Task.Run(() => FormatAsset(AssetJsonDiff.Compare(results[0].Exports, results[1].Exports), out added, out modified, out removed), token);
        token.ThrowIfCancellationRequested();
        if (text.Length == 0)
            return false;

        DetailKind = "modified";
        DetailLineCounts = Text("UI_ChangedFiles_LocresCounts", $"{added:N0}", $"{modified:N0}", $"{removed:N0}");
        DetailMessage = Text("UI_ChangedFiles_AssetMessage") + "\n" + Text("UI_ChangedFiles_Legend");
        DetailText = text;
        return true;
    }

    /// <summary>
    /// エクスポートごとに見出しを付け、変わったプロパティの場所（"Properties › Padding › Top" の形）の下に、
    /// 前（-）と後（+）の値を出す
    /// </summary>
    private static string FormatAsset(List<AssetJsonDiff.ExportChanges> exports, out int added, out int modified, out int removed)
    {
        added = modified = removed = 0;
        var builder = new StringBuilder();
        var count = 0;
        foreach (var export in exports)
        {
            if (builder.Length > 0) builder.Append("\n\n");
            var key = export.Kind switch
            {
                '+' => "UI_ChangedFiles_ExportAdded",
                '-' => "UI_ChangedFiles_ExportRemoved",
                _ => "UI_ChangedFiles_Export"
            };
            builder.Append(Text(key, export.Name ?? "?", export.Type ?? "?"));
            if (export.Kind == '+') added++;
            if (export.Kind == '-') removed++;

            foreach (var change in export.Changes)
            {
                if (++count > MaxDiffLines / 4)
                {
                    builder.Append("\n…");
                    return builder.ToString();
                }

                switch (change.Kind)
                {
                    case '+': added++; break;
                    case '-': removed++; break;
                    default: modified++; break;
                }

                builder.Append("\n\n");
                AppendLine(builder, " " + string.Join(" › ", change.Path));
                if (change.Old != null) AppendValue(builder, '-', change.Old);
                if (change.New != null) AppendValue(builder, '+', change.New);
            }
        }

        return builder.ToString();
    }

    private const int MaxInlineValueLength = 160;
    private const int MaxValueLines = 40;

    // 短い値は 1 行で、長いもの（構造体や配列）は字下げして出す
    private static void AppendValue(StringBuilder builder, char sign, JToken value)
    {
        var inline = value switch
        {
            JValue { Type: JTokenType.String } text => (string) text,
            _ when AssetJsonDiff.IsReference(value) => AssetJsonDiff.ReferenceText(value),
            _ => value.ToString(Formatting.None)
        };
        if (inline.Length <= MaxInlineValueLength || value is JValue || AssetJsonDiff.IsReference(value))
        {
            builder.Append('\n');
            AppendLine(builder, sign + inline.Replace("\r\n", "\\n").Replace("\n", "\\n"));
            return;
        }

        var lines = value.ToString(Formatting.Indented).Split('\n');
        foreach (var line in lines.Take(MaxValueLines))
        {
            builder.Append('\n');
            AppendLine(builder, sign + "  " + line.TrimEnd('\r'));
        }
        if (lines.Length > MaxValueLines)
        {
            builder.Append('\n');
            AppendLine(builder, sign + "  …");
        }
    }

    private static string DescribeChange(FljpFileChanges changes) => changes.Change switch
    {
        "added" => Text("UI_ChangedFiles_AddedMessage", $"{changes.LineCount ?? 0:N0}"),
        "removed" => Text("UI_ChangedFiles_RemovedMessage", $"{changes.LineCount ?? 0:N0}"),
        "unchanged" => Text("UI_ChangedFiles_UnchangedMessage"),
        "binary" => DescribeBinary(changes),
        "modified" when changes.Truncated => Text("UI_ChangedFiles_DetailTruncated"),
        _ => string.Empty
    };

    /// <summary>
    /// 変わった箇所を読める形にする。見出しは "@@ -12,7 +12,8 @@" ではなく行番号にし、
    /// バイナリの行（BinaryConfig.ini など）は中の文字列を取り出して、増えた・無くなった文字列だけを出す
    /// </summary>
    private static string FormatHunks(FljpFileChanges changes, out bool cut, out bool hasStrings)
    {
        cut = false;
        hasStrings = false;
        var builder = new StringBuilder();
        var count = 0;
        var index = 0;
        foreach (var hunk in changes.Hunks ?? [])
        {
            index++;
            if (builder.Length > 0) builder.Append("\n\n");

            List<string> lines;
            if (hunk.Lines.Any(x => x.Contains('\0')))
            {
                hasStrings = true;
                lines = DiffStrings(hunk.Lines, out var reordered);
                builder.Append(Text(reordered ? "UI_ChangedFiles_StringsHunkReordered" : "UI_ChangedFiles_StringsHunk", index));
            }
            else
            {
                lines = hunk.Lines;
                builder.Append(Text("UI_ChangedFiles_Hunk", HunkLine(hunk.Header)));
            }

            foreach (var line in lines)
            {
                if (++count > MaxDiffLines)
                {
                    cut = true;
                    return builder.ToString();
                }

                builder.Append('\n');
                AppendLine(builder, line);
            }
        }

        return builder.ToString();
    }

    // 記号の後に空白を入れ、制御文字は空白にし、長すぎる行は切る
    private static void AppendLine(StringBuilder builder, string line)
    {
        if (line.Length == 0)
            return;

        builder.Append(line[0]).Append(' ');
        var text = line.AsSpan(1);
        foreach (var c in text[..Math.Min(text.Length, MaxDiffLineLength)])
            builder.Append(char.IsControl(c) && c != '\t' ? ' ' : c);
        if (text.Length > MaxDiffLineLength)
            builder.Append('…');
    }

    /// <summary>"@@ -12,7 +12,8 @@" から新しいビルドでの行番号 12 を取り出す</summary>
    private static string HunkLine(string header)
    {
        var match = Regex.Match(header ?? string.Empty, @"\+(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var line) ? $"{line:N0}" : header;
    }

    private const int StringContext = 3;
    private const int MaxStringDiff = 4000;

    /// <summary>
    /// バイナリの行どうしを、中の文字列の単位で比べる。共通の文字列は変わった箇所の前後 <see cref="StringContext"/> 個だけ残す。
    /// 無くなった所と増えた所の両方に出てくる文字列は、移動したものとして新しい位置に '~' を付けて 1 回だけ出す。
    /// <paramref name="reordered"/> は、移動しただけで増えも減りもしていないとき true
    /// </summary>
    private static List<string> DiffStrings(List<string> hunkLines, out bool reordered)
    {
        var oldStrings = new List<string>();
        var newStrings = new List<string>();
        foreach (var line in hunkLines)
        {
            if (line.Length == 0)
                continue;

            var strings = ExtractStrings(line.AsSpan(1));
            if (line[0] != '+') oldStrings.AddRange(strings);
            if (line[0] != '-') newStrings.AddRange(strings);
        }

        // 前後の共通部分を外してから比べる
        var prefix = 0;
        while (prefix < oldStrings.Count && prefix < newStrings.Count && oldStrings[prefix] == newStrings[prefix])
            prefix++;
        var suffix = 0;
        while (suffix < oldStrings.Count - prefix && suffix < newStrings.Count - prefix &&
               oldStrings[^(suffix + 1)] == newStrings[^(suffix + 1)])
            suffix++;

        var oldMiddle = oldStrings.GetRange(prefix, oldStrings.Count - prefix - suffix);
        var newMiddle = newStrings.GetRange(prefix, newStrings.Count - prefix - suffix);
        var operations = new List<string>();
        operations.AddRange(oldStrings.Take(prefix).Select(x => " " + x));
        operations.AddRange(MarkMoves(DiffSequences(oldMiddle, newMiddle).ToList()));
        operations.AddRange(oldStrings.Skip(oldStrings.Count - suffix).Select(x => " " + x));
        reordered = operations.Any(x => x[0] == '~') && !operations.Any(x => x[0] is '+' or '-');

        // 変わった文字列の前後だけを残す
        var result = new List<string>();
        var keep = new bool[operations.Count];
        for (var i = 0; i < operations.Count; i++)
        {
            if (operations[i][0] == ' ')
                continue;
            for (var j = Math.Max(0, i - StringContext); j <= Math.Min(operations.Count - 1, i + StringContext); j++)
                keep[j] = true;
        }

        for (var i = 0; i < operations.Count; i++)
        {
            if (keep[i])
                result.Add(operations[i]);
            else if (i > 0 && keep[i - 1])
                result.Add(" …");
        }

        return result;
    }

    /// <summary>同じ文字列の '-' と '+' を組にし、'-' を消して '+' を '~'（移動）にする</summary>
    private static IEnumerable<string> MarkMoves(List<string> operations)
    {
        var removed = operations.Where(x => x[0] == '-').GroupBy(x => x[1..], StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        var added = operations.Where(x => x[0] == '+').GroupBy(x => x[1..], StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Count(), StringComparer.Ordinal);
        var dropRemoved = removed.ToDictionary(x => x.Key, x => Math.Min(x.Value, added.GetValueOrDefault(x.Key)), StringComparer.Ordinal);
        var markAdded = new Dictionary<string, int>(dropRemoved, StringComparer.Ordinal);

        foreach (var operation in operations)
        {
            var text = operation[1..];
            if (operation[0] == '-' && dropRemoved.GetValueOrDefault(text) > 0)
                dropRemoved[text]--;
            else if (operation[0] == '+' && markAdded.GetValueOrDefault(text) > 0)
            {
                markAdded[text]--;
                yield return "~" + text;
            }
            else
                yield return operation;
        }
    }

    /// <summary>最長共通部分列で比べ、' '（共通）、'-'（比較元だけ）、'+'（比較先だけ）を付けて返す</summary>
    private static IEnumerable<string> DiffSequences(List<string> oldItems, List<string> newItems)
    {
        // 大きすぎるときは、無くなったものと増えたものをまとめて出す
        if (oldItems.Count > MaxStringDiff || newItems.Count > MaxStringDiff)
        {
            foreach (var x in oldItems) yield return "-" + x;
            foreach (var x in newItems) yield return "+" + x;
            yield break;
        }

        var lengths = new int[oldItems.Count + 1, newItems.Count + 1];
        for (var i = oldItems.Count - 1; i >= 0; i--)
        for (var j = newItems.Count - 1; j >= 0; j--)
            lengths[i, j] = oldItems[i] == newItems[j] ? lengths[i + 1, j + 1] + 1 : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        int a = 0, b = 0;
        while (a < oldItems.Count && b < newItems.Count)
        {
            if (oldItems[a] == newItems[b]) { yield return " " + oldItems[a]; a++; b++; }
            else if (lengths[a + 1, b] >= lengths[a, b + 1]) yield return "-" + oldItems[a++];
            else yield return "+" + newItems[b++];
        }
        while (a < oldItems.Count) yield return "-" + oldItems[a++];
        while (b < newItems.Count) yield return "+" + newItems[b++];
    }

    /// <summary>
    /// バイナリの行から読める文字列を取り出す。UE の FString（int32 の長さ、文字、終端の 0）として読めるところはそのまま、
    /// 読めないところは 3 文字以上続く表示できる文字（英字を含むもの）を 1 つの文字列とする。
    /// API はバイトを UTF-8 として返すため、読めなかったバイトは U+FFFD になっている
    /// </summary>
    internal static List<string> ExtractStrings(ReadOnlySpan<char> line)
    {
        var result = new List<string>();
        var run = new StringBuilder();
        var i = 0;
        while (i < line.Length)
        {
            if (TryReadFString(line, i, out var value, out var size))
            {
                FlushRun();
                if (value.Length > 0)
                    result.Add(value);
                i += size;
                continue;
            }

            var c = line[i++];
            if (IsReadable(c)) run.Append(c);
            else FlushRun();
        }

        FlushRun();
        return result;

        void FlushRun()
        {
            // 長さなどの数値が文字に見えているだけのことが多いので、文字を含むものだけにする
            var text = run.ToString().Trim();
            if (text.Length >= 3 && text.Any(char.IsLetter))
                result.Add(text);
            run.Clear();
        }
    }

    private static bool IsReadable(char c) => !char.IsControl(c) && c != '�';

    private static bool TryReadFString(ReadOnlySpan<char> line, int offset, out string value, out int size)
    {
        value = null;
        size = 0;
        if (offset + 4 > line.Length)
            return false;

        var length = 0;
        for (var k = 3; k >= 0; k--)
        {
            var c = line[offset + k];
            if (c > 0xFF)
                return false;
            length = (length << 8) | c;
        }

        // 長さは終端の 0 を含む。負の値（UTF-16）は API の時点で崩れているので扱わない
        if (length < 1 || length > 0x10000 || offset + 4 + length > line.Length || line[offset + 3 + length] != '\0')
            return false;

        var text = line.Slice(offset + 4, length - 1);
        foreach (var c in text)
        {
            if (!IsReadable(c))
                return false;
        }

        value = text.ToString();
        size = 4 + length;
        return true;
    }

    public void RefreshFilter()
    {
        ItemsView.Refresh();
        VisibleCount = Text("UI_ChangedFiles_Count", $"{ItemsView.Count:N0}");
        RefreshTree();
    }

    private void RefreshTree() => TreeRoots = IsTreeView ? ChangedFolderNode.Build(ItemsView.Cast<ChangedFileItem>()) : [];

    private bool ItemFilter(object item)
    {
        if (item is not ChangedFileItem file)
            return false;
        if (SelectedKindFilter?.Kind is { } kind && !string.Equals(file.Kind, kind, StringComparison.OrdinalIgnoreCase))
            return false;

        var filters = FilterText.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return filters.All(x => file.Path.Contains(x, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>表示中のうち、ローカルにあるファイルだけでパッケージのツリーを作り直す</summary>
    public async Task LoadIntoPackages()
    {
        var entries = ItemsView.Cast<ChangedFileItem>().Where(x => x.IsLocal).Select(x => x.Asset).ToList();
        if (entries.Count == 0)
        {
            FLogger.Append(ELog.Warning, () => FLogger.Text("None of the listed files exist in the loaded game", Constants.WHITE, true));
            return;
        }

        _applicationView.CUE4Parse.AssetsFolder.Clear();
        _applicationView.CUE4Parse.SearchVm.Clear();
        _applicationView.SelectedLeftTabIndex = 1; // folders tab
        _applicationView.IsAssetsExplorerVisible = true;

        await _threadWorkerView.Begin(_ =>
        {
            _applicationView.Status.UpdateStatusLabel($"{entries.Count:### ### ###} Packages");
            _applicationView.CUE4Parse.AssetsFolder.BulkPopulate(entries);
        });
    }

    public string GetVisiblePaths() => string.Join(Environment.NewLine, ItemsView.Cast<ChangedFileItem>().Select(x => x.Path));
}
