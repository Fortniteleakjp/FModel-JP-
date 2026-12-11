using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using CUE4Parse.FileProvider.Objects;
using FModel.Services;
using FModel.ViewModels;
using FModel.Views.Resources.Controls;

namespace FModel.Views;

public partial class ChangedFilesWindow
{
    private static readonly TimeSpan AutoFilterDelay = TimeSpan.FromMilliseconds(300);

    private ThreadWorkerViewModel _threadWorkerView => ApplicationService.ThreadWorkerView;
    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;

    private readonly ChangedFilesViewModel _viewModel;
    private readonly DispatcherTimer _filterTimer;

    public ChangedFilesWindow()
    {
        DataContext = _viewModel = new ChangedFilesViewModel();
        _filterTimer = new DispatcherTimer { Interval = AutoFilterDelay };
        _filterTimer.Tick += (_, _) =>
        {
            _filterTimer.Stop();
            _viewModel.RefreshFilter();
        };
        InitializeComponent();

        Loaded += async (_, _) => await _viewModel.Load();
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void OnItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel.SelectedItem?.Asset is not { } entry)
            return;

        NavigateToAssetAndSelect(entry);
    }

    // SearchView と同じ移動のしかた
    private void NavigateToAssetAndSelect(GameFile entry)
    {
        var folder = _applicationView.CustomDirectories.GoToCommand.JumpTo(entry.Directory);
        if (folder == null)
            return;

        folder.SearchText = string.Empty;
        folder.SelectedCategory = EAssetCategory.All;

        var mainWindow = MainWindow.Instance;
        mainWindow.Activate();
        mainWindow.SelectFolder(folder);

        var vm = folder.AssetsList.Assets.FirstOrDefault(x => x.Asset == entry);
        if (vm == null)
            return;

        mainWindow.SelectAsset(vm);
    }

    private async void OnCompareClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedItem is not { } item)
            return;

        await _threadWorkerView.Begin(cancellationToken => _applicationView.CUE4Parse.ShowApiAssetDiff(item.Path, cancellationToken).GetAwaiter().GetResult());
        MainWindow.Instance.Activate();
    }

    private void OnCopyPathsClick(object sender, RoutedEventArgs e)
    {
        var paths = _viewModel.GetVisiblePaths();
        if (string.IsNullOrEmpty(paths))
            return;

        Clipboard.SetText(paths);
        FLogger.Append(ELog.Information, () => FLogger.Text("Copied the listed paths to the clipboard", Constants.WHITE, true));
    }

    private async void OnReloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.IsLoading)
            return;

        await _viewModel.Load();
    }

    private async void OnLoadIntoPackagesClick(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadIntoPackages();
        MainWindow.Instance.Activate();
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        _filterTimer.Stop();
        _viewModel.RefreshFilter();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
