using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using CUE4Parse.MappingsProvider;
using FModel.Integrations;
using FModel.Services;
using FModel.ViewModels;

namespace FModel.Views.Resources.Controls;

public partial class DropOverlay : UserControl
{
    private enum DragStatus
    {
        None,
        Mapping,
        Folder,
        Package,
    }

    private ApplicationViewModel _applicationView => ApplicationService.ApplicationView;
    private DragStatus _dragStatus;
    private string _path;

    public DropOverlay()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void ResetState()
    {
        _dragStatus = DragStatus.None;
        _path = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window is null)
            return;

        window.PreviewDragEnter += OnPreviewDragEnter;
        window.PreviewDragOver += OnPreviewDragOver;
        window.PreviewDragLeave += OnPreviewDragLeave;
        window.Drop += OnDrop;
    }

    private void OnPreviewDragEnter(object sender, DragEventArgs e)
    {
        GetValidTarget(sender, e);
        e.Handled = true;

        switch (_dragStatus)
        {
            case DragStatus.Folder:
                TitleText.Text = Text("UI_DropFolder", "Drop folder to add a game");
                DescriptionText.Text = Text("UI_DropFolderDescription", "The folder will be added to the directory selector");
                break;
            case DragStatus.Package:
                TitleText.Text = Text("UI_DropPackage", "Drop APK or XAPK to add a game");
                DescriptionText.Text = Text("UI_DropPackageDescription", "The Android package will be added to the directory selector");
                break;
            case DragStatus.Mapping:
                TitleText.Text = Text("UI_DropMapping", "Drop mapping to import");
                DescriptionText.Text = Text("UI_DropMappingDescription", "The mapping will be applied immediately");
                break;
            default:
                Visibility = Visibility.Collapsed;
                e.Effects = DragDropEffects.None;
                return;
        }

        Visibility = Visibility.Visible;
        e.Effects = DragDropEffects.Copy;
    }

    private void OnPreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _dragStatus is DragStatus.None ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnPreviewDragLeave(object sender, DragEventArgs e)
    {
        Visibility = Visibility.Collapsed;
        ResetState();
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        Visibility = Visibility.Collapsed;
        e.Handled = true;
        switch (_dragStatus)
        {
            case DragStatus.Folder:
            case DragStatus.Package:
                var path = _path;
                await Dispatcher.InvokeAsync(() => _applicationView.AddGameDirectory(path));
                break;
            case DragStatus.Mapping:
                try
                {
                    _applicationView.CUE4Parse.ApplyMappingFile(_path);
                    _applicationView.RefreshAssetResolution();
                }
                catch (Exception ex)
                {
                    FLogger.Append(ELog.Error, () =>
                    {
                        FLogger.Text($"Failed to load mapping file: {ex.Message}", Constants.WHITE, true);
                    });
                }
                break;
        }
        ResetState();
    }

    private void GetValidTarget(object sender, DragEventArgs e)
    {
        ResetState();
        if (!_applicationView.Status.IsReady || !e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetData(DataFormats.FileDrop) is not string[] files)
            return;

        var directorySelectorIsVisible = _applicationView.Status.Kind is EStatusKind.Configuring;
        if (!directorySelectorIsVisible && (Helper.IsWindowOpen<DictionaryEditor>() || Helper.IsWindowOpen<EndpointEditor>()))
        {
            _applicationView.Status.SetStatus(EStatusKind.Configuring);
            return;
        }

        var allowMappings = !directorySelectorIsVisible && sender is MainWindow or SettingsView;
        if (!allowMappings && sender is not DirectorySelector)
            return;

        foreach (var path in files)
        {
            var status = GetDragStatus(path, allowMappings);
            if (status == DragStatus.None)
                continue;

            _dragStatus = status;
            _path = path;
            return;
        }
    }

    private string Text(string key, string fallback) => TryFindResource(key) as string ?? fallback;

    private static DragStatus GetDragStatus(string path, bool allowMappings)
    {
        if (Directory.Exists(path))
            return DragStatus.Folder;
        if (AndroidPackage.IsPackage(path))
            return DragStatus.Package;
        if (allowMappings && MappingFile.IsSupported(path) && File.Exists(path))
            return DragStatus.Mapping;

        return DragStatus.None;
    }
}
