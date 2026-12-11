using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Data;
using CUE4Parse.FileProvider.Objects;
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
    public string Path => Change.Path;
    public long? OldSize => Change.OldSize;
    public long? NewSize => Change.NewSize;
    public string Archive => Change.Archive;
    public bool IsLocal => Asset != null;

    public ChangedFileItem(FljpChangedFile change, GameFile asset)
    {
        Change = change;
        Asset = asset;
    }
}

/// <summary>
/// 一つ前のビルドから追加・変更・削除されたファイルの一覧（FLJP API の changes/list）。
/// 比べるビルドは差分比較と同じ決め方で、LIVE ならそのビルド、ローカルのインストールならその版。
/// </summary>
public class ChangedFilesViewModel : ViewModel
{
    public static readonly string[] Kinds = ["all", "added", "modified", "removed"];

    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;
    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;

    public ObservableCollection<ChangedFileItem> Items { get; } = [];
    public ListCollectionView ItemsView { get; }

    private string _summary = "Loading...";
    public string Summary
    {
        get => _summary;
        private set => SetProperty(ref _summary, value);
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    private string _selectedKind = Kinds[0];
    public string SelectedKind
    {
        get => _selectedKind;
        set
        {
            if (SetProperty(ref _selectedKind, value))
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
        set => SetProperty(ref _selectedItem, value);
    }

    public ChangedFilesViewModel()
    {
        ItemsView = new ListCollectionView(Items) { Filter = ItemFilter };
    }

    public async Task Load(CancellationToken token = default)
    {
        IsLoading = true;
        Summary = "Loading...";
        Items.Clear();

        try
        {
            var result = await Task.Run(() => GetChangedFiles(token), token);
            if (!result.IsSuccess)
            {
                Summary = $"Could not get the changed files: {result.Error}";
                FLogger.Append(ELog.Warning, () => FLogger.Text($"FLJP API: {Summary}", Constants.WHITE, true));
                return;
            }

            var files = _applicationView.CUE4Parse.Provider.Files;
            foreach (var change in result.Changes)
            {
                files.TryGetValue(change.Path, out var asset);
                Items.Add(new ChangedFileItem(change, asset));
            }

            var summary = result.Summary;
            Summary = $"{summary.From} → {summary.To}    +{summary.Added}  ~{summary.Modified}  -{summary.Removed}" +
                      (summary.Truncated ? "  (truncated)" : string.Empty);
            FLogger.Append(ELog.Information, () =>
                FLogger.Text($"FLJP API: {Items.Count} changed files ({summary.From} → {summary.To})", Constants.WHITE, true));
        }
        catch (OperationCanceledException)
        {
            Summary = "Canceled";
        }
        catch (Exception e)
        {
            Summary = $"Could not get the changed files: {e.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task<FljpChangeListResult> GetChangedFiles(CancellationToken token)
    {
        var api = ApplicationService.ApiEndpointView.FljpApi;
        var builds = await api.ResolveBuildsAsync(_applicationView.CUE4Parse.LiveBuildVersion ?? CosmoImageService.GetVersion(), token).ConfigureAwait(false);
        if (builds is not { } b)
            return new FljpChangeListResult { Error = "this build is not archived by FLJP API" };

        return await api.GetChangedFilesAsync(b.From, b.To, token).ConfigureAwait(false);
    }

    public void RefreshFilter() => ItemsView.Refresh();

    private bool ItemFilter(object item)
    {
        if (item is not ChangedFileItem file)
            return false;
        if (SelectedKind != Kinds[0] && !string.Equals(file.Kind, SelectedKind, StringComparison.OrdinalIgnoreCase))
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
