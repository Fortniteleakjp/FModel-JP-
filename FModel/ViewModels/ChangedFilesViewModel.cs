using System;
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
using FModel.ViewModels.ApiEndpoints.Models;
using FModel.Views.Resources.Controls;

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
    /// <summary>変わった箇所。行頭が '+' なら追加、'-' なら削除、"@@" なら場所の見出し</summary>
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

            KindFilters =
            [
                new ChangedFileKindFilter(null, Text("UI_All"), summary.Added + summary.Modified + summary.Removed),
                new ChangedFileKindFilter("added", KindText("added"), summary.Added),
                new ChangedFileKindFilter("modified", KindText("modified"), summary.Modified),
                new ChangedFileKindFilter("removed", KindText("removed"), summary.Removed)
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
        var api = ApplicationService.ApiEndpointView.FljpApi;
        var builds = await api.ResolveBuildsAsync(_applicationView.CUE4Parse.LiveBuildVersion ?? CosmoImageService.GetVersion(), token).ConfigureAwait(false);
        if (builds is not { } b)
            return new FljpChangeListResult { Error = "this build is not archived by FLJP API" };

        _builds = b;
        return await api.GetChangedFilesAsync(b.From, b.To, token, progress).ConfigureAwait(false);
    }

    /// <summary>選んだファイルが前のビルドからどう変わったかを changes/file で取って表示する</summary>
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
            var result = await Task.Run(() => ApplicationService.ApiEndpointView.FljpApi.GetFileChangesAsync(item.Path, from, to, token), token);
            token.ThrowIfCancellationRequested(); // 中断した通信は例外ではなく失敗として返ってくる

            if (!result.IsSuccess)
            {
                DetailMessage = Text("UI_ChangedFiles_Failed", result.Error);
                return;
            }

            var changes = result.Changes;
            var text = await Task.Run(() => FormatHunks(changes, out var cut) + (cut ? "\n…" : string.Empty), token);
            token.ThrowIfCancellationRequested();

            DetailKind = changes.Change;
            if (changes.Change == "modified")
                DetailLineCounts = $"+{changes.AddedLines:N0}  -{changes.RemovedLines:N0}";
            DetailMessage = DescribeChange(changes);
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

    private static string DescribeChange(FljpFileChanges changes) => changes.Change switch
    {
        "added" => Text("UI_ChangedFiles_AddedMessage", $"{changes.LineCount ?? 0:N0}"),
        "removed" => Text("UI_ChangedFiles_RemovedMessage", $"{changes.LineCount ?? 0:N0}"),
        "unchanged" => Text("UI_ChangedFiles_UnchangedMessage"),
        "binary" => Text("UI_ChangedFiles_BinaryMessage", $"{changes.Difference?.DifferingBytes ?? 0:N0}") +
                    ((changes.NewError ?? changes.OldError) is { } error ? $"\n{error}" : string.Empty),
        "modified" when changes.Truncated => Text("UI_ChangedFiles_DetailTruncated"),
        _ => string.Empty
    };

    private static string FormatHunks(FljpFileChanges changes, out bool cut)
    {
        cut = false;
        var builder = new StringBuilder();
        var count = 0;
        foreach (var hunk in changes.Hunks ?? [])
        {
            if (builder.Length > 0) builder.Append('\n');
            builder.Append(hunk.Header);
            foreach (var line in hunk.Lines)
            {
                if (++count > MaxDiffLines)
                {
                    cut = true;
                    return builder.ToString();
                }

                // バイナリの ini は 1 行が長く、制御文字も混じる
                builder.Append('\n');
                foreach (var c in line.AsSpan(0, Math.Min(line.Length, MaxDiffLineLength)))
                    builder.Append(char.IsControl(c) && c != '\t' ? ' ' : c);
                if (line.Length > MaxDiffLineLength)
                    builder.Append('…');
            }
        }

        return builder.ToString();
    }

    public void RefreshFilter()
    {
        ItemsView.Refresh();
        VisibleCount = Text("UI_ChangedFiles_Count", $"{ItemsView.Count:N0}");
    }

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
