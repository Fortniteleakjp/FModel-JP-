using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AdonisUI.Controls;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.IO.Objects;
using FModel.Services;
using FModel.Settings;
using FModel.Extensions;
using FModel.Framework;
using FModel.ViewModels;
using Serilog;

namespace FModel.Views
{
    /// <summary>
    /// Unreal Engine の参照ビューアと同じく、対象のアセットを中心に、参照元を左へ・依存関係を右へ同時に広げて描く。
    /// ノードをダブルクリックするとそのアセットを中心に描き直し、戻る／進むで行き来できる
    /// </summary>
    public partial class ReferenceChainWindow : AdonisWindow, INotifyPropertyChanged
    {
        // Unreal のグラフエディターと同じ固定のズーム段階
        private static readonly (double Scale, string Name)[] ZoomLevels =
        {
            (0.100, "-12"), (0.125, "-11"), (0.150, "-10"), (0.175, "-9"), (0.200, "-8"), (0.225, "-7"),
            (0.250, "-6"), (0.375, "-5"), (0.500, "-4"), (0.675, "-3"), (0.750, "-2"), (0.875, "-1"),
            (1.000, "1:1"), (1.250, "+1"), (1.375, "+2"), (1.500, "+3"), (1.675, "+4"), (1.750, "+5"),
            (1.875, "+6"), (2.000, "+7")
        };
        private const int ZoomOneToOne = 12;

        // ノードの配置に関する寸法
        private const double MinNodeWidth = 150;
        private const double MaxNodeWidth = 380;
        private const double ColumnGap = 300;   // 列と列（深さ）の間隔
        private const double RowGap = 24;       // 同じ列に並ぶノード同士の間隔
        private const double RootGap = 120;     // 複数のアセットを開いたときの、アセットごとのグラフの間隔
        private const double NodeMargin = 600;  // グラフの周りの余白（グリッドを広く見せるため）

        // 線の色。ハード参照は白、ソフト参照はピンク、「残り N 件」へは灰色
        private static readonly Brush MoreHeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x3A)));
        private static readonly Brush MoreOutlineBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x6A, 0x6A, 0x6A)));

        private bool _isLoading;
        private ObservableCollection<ReferenceNode> _flatNodes;
        private ObservableCollection<NodeConnection> _connections;
        private string _assetTypeFilter = "All";
        private int _referencerDepth = 1;
        private int _dependencyDepth = 1;
        private int _breadthLimit = 20;
        private bool _showHardReferences = true;
        private bool _showSoftReferences = true;
        private int _progressValue;
        private int _progressMax = 100;
        private string _progressText = "Preparing...";
        private string _searchText;
        private string _rootPath;
        private string _searchStatus;
        private bool _hasLoaded;
        private bool _isIndexing;
        private string _summary;
        private double _canvasWidth;
        private double _canvasHeight;
        private int _zoomIndex = ZoomOneToOne;
        private readonly Dictionary<string, Geometry> _iconCache;
        private List<ReferenceNode> _rootNodes;
        private List<ReferenceNode> _searchResults = new List<ReferenceNode>();
        private int _currentSearchIndex = -1;
        private AnimationClock _scrollClock;
        private CancellationTokenSource _loadCts;
        private Task _loadTask;
        private bool _isClosed;
        private ReferenceNode _selectedNode;

        // 表示中のアセットと、戻る／進むの履歴
        private List<GameFile> _roots = new List<GameFile>();
        private readonly List<List<GameFile>> _history = new List<List<GameFile>>();
        private int _historyIndex = -1;

        // いま描いているグラフを作ったときの条件。変わったときだけ読み込み直す
        private (int Referencers, int Dependencies, string Filter, bool Hard, bool Soft)? _loadedQuery;
        private int _laidOutBreadth;

        public static readonly RoutedCommand FindCommand = new RoutedCommand();

        // ドラッグ
        private bool _isDraggingView;
        private bool _isRightPanning;
        private Point _lastViewMousePosition;
        private bool _isDraggingNode;
        private ReferenceNode _draggingNode;
        private Point _lastNodeMousePosition;
        private FrameworkElement _draggingElement;

        public bool IsLoading
        {
            get => _isLoading;
            set { _isLoading = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(IsBusy)); }
        }

        // pak の参照元の索引を待っているあいだ（グラフは触れる）
        public bool IsIndexing
        {
            get => _isIndexing;
            set { _isIndexing = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsEmpty)); OnPropertyChanged(nameof(IsBusy)); }
        }

        public bool IsBusy => _isLoading || _isIndexing;

        public ObservableCollection<ReferenceNode> FlatNodes
        {
            get => _flatNodes;
            set { _flatNodes = value; OnPropertyChanged(); OnPropertyChanged(nameof(NodeCount)); OnPropertyChanged(nameof(IsEmpty)); }
        }

        // ステータスバーに表示するノード数（「残り N 件」は数えない）
        public int NodeCount => _flatNodes?.Count(n => !n.IsShowMore) ?? 0;

        // 読み込み済みで、どのアセットにも参照元・依存関係が無いときだけメッセージを出す
        public bool IsEmpty => _hasLoaded && !_isLoading && !_isIndexing && _rootNodes != null &&
                               _rootNodes.All(r => r.Children.Count == 0 && r.Referencers.Count == 0);

        // ツールバーのパス欄
        public string RootPath
        {
            get => _rootPath;
            set { _rootPath = value; OnPropertyChanged(); }
        }

        public bool CanGoBack => _historyIndex > 0;
        public bool CanGoForward => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

        // ステータスバーに表示する検索結果
        public string SearchStatus
        {
            get => _searchStatus;
            private set { _searchStatus = value; OnPropertyChanged(); }
        }

        public ObservableCollection<NodeConnection> Connections
        {
            get => _connections;
            set { _connections = value; OnPropertyChanged(); }
        }

        public double CanvasWidth
        {
            get => _canvasWidth;
            set { _canvasWidth = value; OnPropertyChanged(); }
        }

        public double CanvasHeight
        {
            get => _canvasHeight;
            set { _canvasHeight = value; OnPropertyChanged(); }
        }

        public double ZoomScale => ZoomLevels[_zoomIndex].Scale;

        public string ZoomText => $"{Localize("UI_Zoom", "Zoom")} {ZoomLevels[_zoomIndex].Name}";

        public int ReferencerDepth
        {
            get => _referencerDepth;
            set { _referencerDepth = Math.Clamp(value, 0, 50); OnPropertyChanged(); }
        }

        public int DependencyDepth
        {
            get => _dependencyDepth;
            set { _dependencyDepth = Math.Clamp(value, 0, 50); OnPropertyChanged(); }
        }

        public int BreadthLimit
        {
            get => _breadthLimit;
            set { _breadthLimit = Math.Clamp(value, 1, 1000); OnPropertyChanged(); }
        }

        public bool ShowHardReferences
        {
            get => _showHardReferences;
            set { _showHardReferences = value; OnPropertyChanged(); }
        }

        public bool ShowSoftReferences
        {
            get => _showSoftReferences;
            set { _showSoftReferences = value; OnPropertyChanged(); }
        }

        public string AssetTypeFilter
        {
            get => _assetTypeFilter;
            set { _assetTypeFilter = value; OnPropertyChanged(); }
        }

        public int ProgressValue
        {
            get => _progressValue;
            set { _progressValue = value; OnPropertyChanged(); }
        }

        public int ProgressMax
        {
            get => _progressMax;
            set { _progressMax = value; OnPropertyChanged(); }
        }

        public string ProgressText
        {
            get => _progressText;
            set { _progressText = value; OnPropertyChanged(); }
        }

        public string SearchText
        {
            get => _searchText;
            set { _searchText = value; OnPropertyChanged(); }
        }

        public ReferenceChainWindow(IList selectedItems)
        {
            InitializeComponent();
            DataContext = this;

            // アセットエクスプローラーと同じアイコンセットを使う
            _iconCache = new Dictionary<string, Geometry>();
            foreach (var resKey in new[]
                     {
                         "TextureIconAlt", "StaticMeshIconAlt", "SkeletalMeshIconAlt", "MaterialIcon",
                         "MaterialFunctionIcon", "MaterialParameterCollectionIcon", "BlueprintIcon",
                         "AnimationIconAlt", "SkeletonIcon", "PhysicsIcon", "AudioIconAlt", "VideoIcon",
                         "FontIcon", "WorldIcon", "MapIconAlt", "ClapperIcon", "FoliageIcon", "ParticleIcon",
                         "CurveIcon", "DataTableIcon", "RedirectorIcon", "ConfigIcon", "AssetIcon", "NoteIcon"
                     })
            {
                if (TryFindResource(resKey) is not Geometry g) continue;
                if (g.CanFreeze) g.Freeze();
                _iconCache[resKey] = g;
            }

            var roots = selectedItems?.OfType<GameFile>().ToList() ?? new List<GameFile>();
            _history.Add(roots);
            _historyIndex = 0;
            SetRoots(roots);

            CommandBindings.Add(new CommandBinding(FindCommand, OnFindCommand));

            // ウィンドウ表示後に非同期で読み込みを開始
            Loaded += async (s, e) => await LoadReferencesAsync();
        }

        #region navigation

        private void SetRoots(List<GameFile> roots)
        {
            _roots = roots;
            RootPath = roots.Count == 1 ? roots[0].Path : $"{roots.Count} assets";
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(CanGoForward));
        }

        // 指定したアセットを中心に描き直す。進む側の履歴は捨てる
        private void Navigate(List<GameFile> roots)
        {
            if (roots.Count == 0) return;
            if (roots.Count == _roots.Count && roots.Zip(_roots).All(p => p.First.Path.Equals(p.Second.Path, StringComparison.OrdinalIgnoreCase)))
                return;

            if (_historyIndex < _history.Count - 1)
                _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
            _history.Add(roots);
            _historyIndex = _history.Count - 1;

            SetRoots(roots);
            _ = LoadReferencesAsync();
        }

        private void GoBack()
        {
            if (!CanGoBack) return;
            _historyIndex--;
            SetRoots(_history[_historyIndex]);
            _ = LoadReferencesAsync();
        }

        private void GoForward()
        {
            if (!CanGoForward) return;
            _historyIndex++;
            SetRoots(_history[_historyIndex]);
            _ = LoadReferencesAsync();
        }

        private void OnBackClick(object sender, RoutedEventArgs e) => GoBack();

        private void OnForwardClick(object sender, RoutedEventArgs e) => GoForward();

        private void OnRefreshClick(object sender, RoutedEventArgs e) => _ = LoadReferencesAsync();

        // マウスの戻る／進むボタン
        private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.XButton1)
            {
                GoBack();
                e.Handled = true;
            }
            else if (e.ChangedButton == MouseButton.XButton2)
            {
                GoForward();
                e.Handled = true;
            }
        }

        // Alt+←/→ で戻る／進む、F5 で更新、Home で全体を表示
        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Left)
            {
                GoBack();
                e.Handled = true;
            }
            else if (Keyboard.Modifiers == ModifierKeys.Alt && key == Key.Right)
            {
                GoForward();
                e.Handled = true;
            }
            else if (key == Key.F5)
            {
                _ = LoadReferencesAsync();
                e.Handled = true;
            }
            else if (key == Key.Home && Keyboard.FocusedElement is not TextBox)
            {
                FitToView();
                e.Handled = true;
            }
        }

        // パス欄で Enter を押すと、そのアセットを中心に表示する
        private void OnPathKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                PathBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                e.Handled = true;
                return;
            }

            if (e.Key != Key.Enter) return;
            e.Handled = true;

            var text = PathBox.Text?.Trim();
            if (string.IsNullOrEmpty(text)) return;

            if (TryResolveAsset(text, out var file))
            {
                Navigate(new List<GameFile> { file });
            }
            else
            {
                SearchStatus = string.Format(Localize("UI_RefChain_NotFound", "'{0}' was not found"), text);
            }
        }

        private static bool TryResolveAsset(string text, out GameFile file)
        {
            file = null;
            var provider = ApplicationService.ApplicationView.CUE4Parse?.Provider;
            if (provider == null) return false;

            // "/Game/Foo/Bar.Bar" のようなオブジェクトのパスも受け付ける
            var path = text.Replace('\\', '/').Trim('"');
            var slash = path.LastIndexOf('/');
            var dot = path.LastIndexOf('.');
            var withoutObject = dot > slash ? path[..dot] : path;

            foreach (var candidate in new[] { path, withoutObject, withoutObject + ".uasset", withoutObject + ".umap" }.Distinct())
            {
                if (provider.TryGetGameFile(candidate, out file)) return true;
                if (provider.TryGetGameFile(candidate.TrimStart('/'), out file)) return true;
            }

            return false;
        }

        #endregion

        #region settings

        // 深さ・幅制限は Enter かフォーカスが外れたときに反映する
        private void OnSettingKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            (sender as TextBox)?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            ApplySettings();
            e.Handled = true;
        }

        private void OnSettingLostFocus(object sender, KeyboardFocusChangedEventArgs e) => ApplySettings();

        private void OnSettingClick(object sender, RoutedEventArgs e) => ApplySettings();

        private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectedValue のバインドが反映されてから見る
            if (IsLoaded) Dispatcher.BeginInvoke(ApplySettings, DispatcherPriority.Background);
        }

        private void ApplySettings()
        {
            if (!_hasLoaded && !_isLoading) return;

            var query = (ReferencerDepth, DependencyDepth, AssetTypeFilter, ShowHardReferences, ShowSoftReferences);
            if (_loadedQuery != query)
            {
                _ = LoadReferencesAsync();
                return;
            }

            // 幅制限だけなら読み込み直さずに並べ直す
            if (_laidOutBreadth != BreadthLimit && _rootNodes != null && !_isLoading)
            {
                ClearSearchHighlights();
                LayoutNodes();
            }
        }

        #endregion

        #region search

        private void OnFindCommand(object sender, ExecutedRoutedEventArgs e)
        {
            SearchBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            if (Keyboard.FocusedElement is TextBox textBox) textBox.SelectAll();
        }

        // 検索欄のクリアボタン
        private void OnSearchCleared(object sender, RoutedEventArgs e)
        {
            ClearSearchHighlights();
        }

        private void ClearSearchHighlights()
        {
            if (FlatNodes != null)
            {
                foreach (var n in FlatNodes) n.IsHighlighted = false;
            }

            _searchResults = new List<ReferenceNode>();
            _currentSearchIndex = -1;
            SearchStatus = null;
        }

        private void OnSearchKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) PerformSearch(true, true);
        }

        private void OnNextSearchClick(object sender, RoutedEventArgs e) => PerformSearch(true, false);

        private void OnPrevSearchClick(object sender, RoutedEventArgs e) => PerformSearch(false, false);

        private void PerformSearch(bool forward, bool newSearch)
        {
            if (string.IsNullOrWhiteSpace(SearchText))
            {
                ClearSearchHighlights();
                return;
            }

            if (newSearch || _searchResults.Count == 0 || _searchResults.All(n => n.Name.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) < 0))
            {
                if (FlatNodes == null) return;

                foreach (var n in FlatNodes) n.IsHighlighted = false;

                _searchResults = FlatNodes.Where(n => !n.IsShowMore && n.Name.IndexOf(SearchText, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                _currentSearchIndex = -1;
                newSearch = true;

                if (_searchResults.Count == 0)
                {
                    SearchStatus = $"'{SearchText}' was not found";
                    return;
                }
            }

            if (_currentSearchIndex >= 0 && _currentSearchIndex < _searchResults.Count)
                _searchResults[_currentSearchIndex].IsHighlighted = false;

            if (newSearch)
            {
                _currentSearchIndex = 0;
            }
            else
            {
                _currentSearchIndex += forward ? 1 : -1;
                if (_currentSearchIndex >= _searchResults.Count) _currentSearchIndex = 0;
                if (_currentSearchIndex < 0) _currentSearchIndex = _searchResults.Count - 1;
            }

            var node = _searchResults[_currentSearchIndex];
            node.IsHighlighted = true;
            SearchStatus = $"{_currentSearchIndex + 1} / {_searchResults.Count} — {node.Name}";

            // 小さすぎて読めないときは 1:1 まで寄せる
            if (_zoomIndex < ZoomOneToOne) SetZoomIndex(ZoomOneToOne);
            Dispatcher.Invoke(() =>
            {
                MainScrollViewer.UpdateLayout();
                var (x, y) = CenterOffsetOf(node);
                SmoothScrollTo(x, y);
            }, DispatcherPriority.Loaded);
        }

        #endregion

        #region view

        private void SetZoomIndex(int index)
        {
            _zoomIndex = Math.Clamp(index, 0, ZoomLevels.Length - 1);
            OnPropertyChanged(nameof(ZoomScale));
            OnPropertyChanged(nameof(ZoomText));
        }

        private (double X, double Y) CenterOffsetOf(ReferenceNode node)
        {
            var scale = ZoomScale;
            return ((node.X + node.Width / 2) * scale - MainScrollViewer.ViewportWidth / 2,
                    (node.Y + node.Height / 2) * scale - MainScrollViewer.ViewportHeight / 2);
        }

        // グラフ全体が収まる段階（1:1 まで）に縮めて中央に置く
        private void FitToView()
        {
            if (FlatNodes is not { Count: > 0 }) return;

            MainScrollViewer.UpdateLayout();
            var viewportWidth = MainScrollViewer.ViewportWidth;
            var viewportHeight = MainScrollViewer.ViewportHeight;
            if (viewportWidth <= 0 || viewportHeight <= 0) return;

            var minX = FlatNodes.Min(n => n.X);
            var minY = FlatNodes.Min(n => n.Y);
            var maxX = FlatNodes.Max(n => n.X + n.Width);
            var maxY = FlatNodes.Max(n => n.Y + n.Height);

            // 左上の設定欄に重ならないよう、少し余白を取る
            var fit = Math.Min(viewportWidth / (maxX - minX + 160), viewportHeight / (maxY - minY + 160));
            var index = 0;
            for (var i = 0; i <= ZoomOneToOne; i++)
            {
                if (ZoomLevels[i].Scale <= fit) index = i;
            }

            SetZoomIndex(index);
            MainScrollViewer.UpdateLayout();

            var scale = ZoomScale;
            MainScrollViewer.ScrollToHorizontalOffset((minX + maxX) / 2 * scale - viewportWidth / 2);
            MainScrollViewer.ScrollToVerticalOffset((minY + maxY) / 2 * scale - viewportHeight / 2);
        }

        private void SmoothScrollTo(double targetX, double targetY)
        {
            _scrollClock?.Controller.Stop();

            var startX = MainScrollViewer.HorizontalOffset;
            var startY = MainScrollViewer.VerticalOffset;

            var animation = new DoubleAnimation(0.0, 1.0, new Duration(TimeSpan.FromMilliseconds(500)))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut }
            };

            _scrollClock = animation.CreateClock();
            _scrollClock.CurrentTimeInvalidated += (s, e) =>
            {
                if (_scrollClock?.CurrentProgress == null) return;
                var progress = _scrollClock.CurrentProgress.Value;
                MainScrollViewer.ScrollToHorizontalOffset(startX + (targetX - startX) * progress);
                MainScrollViewer.ScrollToVerticalOffset(startY + (targetY - startY) * progress);
            };
            _scrollClock.Controller.Begin();
        }

        // ホイールでカーソルの位置を中心に一段ずつ拡大縮小する
        private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control) return;

            e.Handled = true;
            var mousePos = e.GetPosition(GraphCanvas);
            var viewportMousePos = e.GetPosition(MainScrollViewer);

            var previous = _zoomIndex;
            SetZoomIndex(_zoomIndex + (e.Delta > 0 ? 1 : -1));
            if (previous == _zoomIndex) return;

            MainScrollViewer.UpdateLayout();
            var scale = ZoomScale;
            MainScrollViewer.ScrollToHorizontalOffset(mousePos.X * scale - viewportMousePos.X);
            MainScrollViewer.ScrollToVerticalOffset(mousePos.Y * scale - viewportMousePos.Y);
        }

        private static bool IsPointerOnNode(object source)
        {
            var current = source as DependencyObject;
            while (current != null)
            {
                if (current is FrameworkElement fe && fe.DataContext is ReferenceNode)
                    return true;
                current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        // 何もないところの左ドラッグでも、右ドラッグ（Unreal と同じ）でも動かせる
        private void OnScrollViewerMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (IsPointerOnNode(e.OriginalSource)) return;

            SelectNode(null);
            _lastViewMousePosition = e.GetPosition(MainScrollViewer);
            _isDraggingView = true;
            MainScrollViewer.CaptureMouse();
            e.Handled = true;
        }

        private void OnScrollViewerMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDraggingView) return;

            _isDraggingView = false;
            MainScrollViewer.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void OnScrollViewerMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // ノードの上では右クリックメニューを出す
            if (IsPointerOnNode(e.OriginalSource)) return;

            _lastViewMousePosition = e.GetPosition(MainScrollViewer);
            _isRightPanning = true;
            MainScrollViewer.CaptureMouse();
            e.Handled = true;
        }

        private void OnScrollViewerMouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isRightPanning) return;

            _isRightPanning = false;
            MainScrollViewer.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void OnScrollViewerMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingView && !_isRightPanning) return;

            var currentPos = e.GetPosition(MainScrollViewer);
            var delta = currentPos - _lastViewMousePosition;

            MainScrollViewer.ScrollToHorizontalOffset(MainScrollViewer.HorizontalOffset - delta.X);
            MainScrollViewer.ScrollToVerticalOffset(MainScrollViewer.VerticalOffset - delta.Y);
            _lastViewMousePosition = currentPos;
            e.Handled = true;
        }

        #endregion

        #region nodes

        private void SelectNode(ReferenceNode node)
        {
            if (_selectedNode != null) _selectedNode.IsSelected = false;
            _selectedNode = node;
            if (node != null) node.IsSelected = true;
        }

        // クリックで選択、ドラッグで移動、ダブルクリックでそのアセットを中心に表示（Unreal と同じ）
        private void OnNodeMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement element || element.DataContext is not ReferenceNode node) return;
            e.Handled = true;

            if (node.IsShowMore)
            {
                if (node.IsReferencerSide) node.ParentNode.ShowAllReferencers = true;
                else node.ParentNode.ShowAllChildren = true;
                ClearSearchHighlights();
                LayoutNodes();
                return;
            }

            if (e.ClickCount == 2)
            {
                EndNodeDrag();
                MakeRoot(node);
                return;
            }

            SelectNode(node);
            _draggingNode = node;
            _draggingElement = element;
            _lastNodeMousePosition = e.GetPosition(MainScrollViewer);
            _isDraggingNode = true;
            element.CaptureMouse();
        }

        private void OnNodeMouseLeftButtonUp(object sender, MouseButtonEventArgs e) => EndNodeDrag();

        private void EndNodeDrag()
        {
            _isDraggingNode = false;
            _draggingElement?.ReleaseMouseCapture();
            _draggingElement = null;
            _draggingNode = null;
        }

        private void OnNodeMouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingNode || _draggingNode == null) return;

            var currentPos = e.GetPosition(MainScrollViewer);
            var delta = currentPos - _lastNodeMousePosition;

            _draggingNode.X = Math.Max(0, _draggingNode.X + delta.X / ZoomScale);
            _draggingNode.Y = Math.Max(0, _draggingNode.Y + delta.Y / ZoomScale);

            CanvasWidth = Math.Max(CanvasWidth, _draggingNode.X + _draggingNode.Width + NodeMargin);
            CanvasHeight = Math.Max(CanvasHeight, _draggingNode.Y + _draggingNode.Height + NodeMargin);

            foreach (var conn in Connections)
            {
                if (conn.Source == _draggingNode || conn.Target == _draggingNode)
                    UpdateConnection(conn);
            }

            _lastNodeMousePosition = currentPos;
        }

        private void MakeRoot(ReferenceNode node)
        {
            if (node == null || node.IsShowMore) return;
            if (ApplicationService.ApplicationView.CUE4Parse.Provider.TryGetGameFile(node.Path, out var gameFile))
                Navigate(new List<GameFile> { gameFile });
        }

        private static ReferenceNode NodeOf(object sender) =>
            (sender as FrameworkElement)?.DataContext as ReferenceNode;

        private void OnOpenAssetClick(object sender, RoutedEventArgs e)
        {
            if (NodeOf(sender) is not { IsShowMore: false } node) return;
            if (ApplicationService.ApplicationView.CUE4Parse.Provider.TryGetGameFile(node.Path, out var gameFile))
            {
                ApplicationService.ThreadWorkerView.Begin(cancellationToken => ApplicationService.ApplicationView.CUE4Parse.Extract(cancellationToken, gameFile, true));
            }
        }

        private void OnMakeRootClick(object sender, RoutedEventArgs e) => MakeRoot(NodeOf(sender));

        private void OnCopyPathClick(object sender, RoutedEventArgs e)
        {
            if (NodeOf(sender) is { IsShowMore: false } node) Clipboard.SetText(node.Path);
        }

        #endregion

        #region loading

        private async Task LoadReferencesAsync()
        {
            // 読み込み中の更新は、前の検索を止めてから今の条件でやり直す
            _loadCts?.Cancel();
            var cts = new CancellationTokenSource();
            _loadCts = cts;
            if (_loadTask != null)
            {
                try { await _loadTask; } catch { /* 前の検索の結果は使わない */ }
                if (cts.IsCancellationRequested) return;
            }

            var task = LoadReferencesCoreAsync(cts);
            _loadTask = task;
            await task;
        }

        // 1 回目は pak の索引を待たずに描く。索引がまだなら、できしだい pak の参照元を足して描き直す
        private async Task LoadReferencesCoreAsync(CancellationTokenSource cts)
        {
            var pendingIndex = await LoadOnceAsync(cts, false);
            if (pendingIndex == null || cts.IsCancellationRequested) return;
            if (!await WaitForIndexAsync(pendingIndex, cts)) return;
            await LoadOnceAsync(cts, true);
        }

        /// <returns>pak の索引を作っている途中なら、その処理。参照元はまだ IoStore のぶんだけ</returns>
        private async Task<Task> LoadOnceAsync(CancellationTokenSource cts, bool keepView)
        {
            var token = cts.Token;
            IsLoading = true;
            ClearSearchHighlights();
            SelectNode(null);
            if (!keepView)
            {
                FlatNodes = null;
                Connections = null;
            }

            var referencerDepth = ReferencerDepth;
            var dependencyDepth = DependencyDepth;
            var filter = AssetTypeFilter;
            var showHard = ShowHardReferences;
            var showSoft = ShowSoftReferences;
            var roots = _roots.ToList();
            _loadedQuery = (referencerDepth, dependencyDepth, filter, showHard, showSoft);

            ProgressMax = Math.Max(1, referencerDepth + dependencyDepth);
            ProgressValue = 0;
            ProgressText = Localize("UI_RefChain_Preparing", "Preparing...");

            // Progress<T> は作成したスレッド(UI)へ通知を戻す
            var progress = new Progress<(int Depth, string Text)>(p =>
            {
                if (token.IsCancellationRequested) return;
                if (p.Depth >= 0) ProgressValue = p.Depth;
                ProgressText = p.Text;
            });

            var provider = ApplicationService.ApplicationView.CUE4Parse.Provider;
            var graph = PackageReferenceGraph.Get(provider);
            var includeLegacy = graph.IsLegacyIndexReady;
            var needsIndex = referencerDepth > 0 && showHard && !includeLegacy;

            using var job = BackgroundJobs.Start(Localize("UI_ReferenceViewer", "Reference Viewer"), cts, () => ProgressText);
            Task pendingIndex = null;
            try
            {
                // UIスレッドをブロックしないようにバックグラウンドで実行
                var result = await Task.Run(() =>
                {
                    var builder = new ReferenceTreeBuilder(this, provider, graph, filter, showHard, showSoft, includeLegacy, progress, token);

                    var nodes = new List<ReferenceNode>();
                    foreach (var root in roots)
                    {
                        token.ThrowIfCancellationRequested();
                        nodes.Add(builder.Build(root, referencerDepth, dependencyDepth));
                    }

                    return (Nodes: nodes, builder.ReferencerCount, builder.DependencyCount, builder.Truncated);
                }, token);

                token.ThrowIfCancellationRequested();

                // 描き直しのときは、対象のアセットが画面の同じ位置に残るようにする
                Point? anchor = null;
                if (keepView && _rootNodes?.FirstOrDefault() is { } previousRoot)
                    anchor = new Point(previousRoot.X * ZoomScale - MainScrollViewer.HorizontalOffset, previousRoot.Y * ZoomScale - MainScrollViewer.VerticalOffset);

                _rootNodes = result.Nodes;
                LayoutNodes();

                _summary = string.Format(Localize("UI_RefChain_SummaryReferencers", "{0} referencers"), result.ReferencerCount) + " / " +
                           string.Format(Localize("UI_RefChain_SummaryDependencies", "{0} dependencies"), result.DependencyCount);
                if (result.Truncated)
                    _summary += " — " + string.Format(Localize("UI_RefChain_Truncated", "stopped at {0} assets per root"), ReferenceTreeBuilder.MaxNodesPerRoot);

                if (anchor is { } screen && _rootNodes.FirstOrDefault() is { } root)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        MainScrollViewer.UpdateLayout();
                        MainScrollViewer.ScrollToHorizontalOffset(root.X * ZoomScale - screen.X);
                        MainScrollViewer.ScrollToVerticalOffset(root.Y * ZoomScale - screen.Y);
                    }, DispatcherPriority.Loaded);
                }
                else
                {
                    // 読み込み直後はグラフ全体が見えるようにする（Unreal と同じ）
                    await Dispatcher.InvokeAsync(FitToView, DispatcherPriority.Loaded);
                }

                if (needsIndex) pendingIndex = graph.EnsureLegacyIndexAsync();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 閉じた／やり直した
                if (_loadCts == cts && !_isClosed)
                    _summary = Localize("UI_RefChain_Canceled", "Canceled");
            }
            catch (Exception ex)
            {
                _summary = null;
                Log.Error(ex, "Failed to resolve the references of {Root}", RootPath);
                if (!_isClosed)
                    AdonisUI.Controls.MessageBox.Show(this, $"An error occurred while resolving references:\n{ex.Message}", "Error", AdonisUI.Controls.MessageBoxButton.OK, AdonisUI.Controls.MessageBoxImage.Error);
            }
            finally
            {
                if (_loadCts == cts)
                {
                    _hasLoaded = true;
                    IsLoading = false;
                    SearchStatus = _summary;
                }
            }

            return pendingIndex;
        }

        // pak の索引ができるのを待つあいだ、グラフは触れるままにして、ステータスバーに進み具合を出す
        private async Task<bool> WaitForIndexAsync(Task index, CancellationTokenSource cts)
        {
            var graph = PackageReferenceGraph.Get(ApplicationService.ApplicationView.CUE4Parse.Provider);
            void Update()
            {
                if (_loadCts != cts) return;
                var (done, total) = graph.LegacyIndexProgress;
                ProgressMax = Math.Max(1, total);
                ProgressValue = done;
                SearchStatus = total > 0
                    ? string.Format(Localize("UI_RefChain_IndexingInBackground", "{0} — indexing pak referencers ({1:N0} / {2:N0}), they are added when done"), _summary, done, total)
                    : string.Format(Localize("UI_RefChain_LoadingIndex", "{0} — loading the pak referencer index..."), _summary);
            }

            IsIndexing = true;
            Update();
            var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Background, (_, _) => Update(), Dispatcher);
            try
            {
                await index.WaitAsync(cts.Token);
                return !cts.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to index the pak packages for the reference viewer");
                if (_loadCts == cts)
                    SearchStatus = _summary + " — " + Localize("UI_RefChain_IndexFailed", "pak referencers couldn't be indexed");
                return false;
            }
            finally
            {
                timer.Stop();
                if (_loadCts == cts) IsIndexing = false;
            }
        }

        private static string Localize(string key, string fallback) =>
            Application.Current?.TryFindResource(key) as string ?? fallback;

        protected override void OnClosed(EventArgs e)
        {
            _isClosed = true;
            _loadCts?.Cancel();
            base.OnClosed(e);
        }

        #endregion

        #region layout

        /// <summary>
        /// 一回の並べ直しの間だけ使う、表示するノードの一覧と高さの覚え書き。
        /// キーの bool は左（参照元）側かどうか
        /// </summary>
        private sealed class LayoutPass
        {
            public readonly Dictionary<(ReferenceNode, bool), List<ReferenceNode>> Visible = new();
            public readonly Dictionary<(ReferenceNode, bool), double> Heights = new();
            public double PixelsPerDip;
        }

        // 対象のアセットを真ん中に、参照元を左の列へ、依存関係を右の列へ深さごとに並べる
        private void LayoutNodes()
        {
            var flat = new List<ReferenceNode>();
            var connections = new List<NodeConnection>();
            var pass = new LayoutPass { PixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip };
            _laidOutBreadth = BreadthLimit;

            var top = NodeMargin;
            foreach (var root in _rootNodes ?? new List<ReferenceNode>())
            {
                PrepareNode(root, pass);

                var rightWidths = new List<double>();
                CollectColumnWidths(root, false, 0, rightWidths, pass);
                var leftWidths = new List<double>();
                CollectColumnWidths(root, true, 0, leftWidths, pass);

                var band = Math.Max(root.Height, Math.Max(MeasureBand(root, false, pass), MeasureBand(root, true, pass)));
                var rootX = NodeMargin + leftWidths.Sum(w => w + ColumnGap);
                root.X = rootX;
                root.Y = top + (band - root.Height) / 2;
                flat.Add(root);

                // 右の列は左端を、左の列は右端を揃える（線がつながる側を揃える）
                var rightColumns = new List<double>();
                var x = rootX + root.Width + ColumnGap;
                foreach (var w in rightWidths)
                {
                    rightColumns.Add(x);
                    x += w + ColumnGap;
                }

                var leftColumns = new List<double>();
                x = rootX - ColumnGap;
                foreach (var w in leftWidths)
                {
                    leftColumns.Add(x);
                    x -= w + ColumnGap;
                }

                PlaceChildren(root, false, 0, top, band, rightColumns, flat, connections, pass);
                PlaceChildren(root, true, 0, top, band, leftColumns, flat, connections, pass);
                top += band + RootGap;
            }

            // 線がつながっている側にだけピンを出す
            foreach (var node in flat)
            {
                node.HasInput = false;
                node.HasOutput = false;
            }
            foreach (var conn in connections)
            {
                conn.Source.HasOutput = true;
                conn.Target.HasInput = true;
            }

            FlatNodes = new ObservableCollection<ReferenceNode>(flat);
            Connections = new ObservableCollection<NodeConnection>(connections);

            if (flat.Count > 0)
            {
                CanvasWidth = flat.Max(n => n.X + n.Width) + NodeMargin;
                CanvasHeight = flat.Max(n => n.Y + n.Height) + NodeMargin;
            }

            QueuePreviews(flat);
        }

        #region thumbnails

        // サムネイルはエクスプローラーのタイルと同じ画像（テクスチャ、アイテムのアイコン、メッシュやマテリアルを描いたもの）。
        // 作るのに時間がかかるものもあるので、描いたあとに見えているノードから順に裏で作り、できたものから差し替える
        private const int MaxPreviewWorkers = 2;
        private readonly Dictionary<string, ImageSource> _previews = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _requestedPreviews = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentQueue<GameFile> _previewQueue = new();
        private int _previewWorkers;

        private void QueuePreviews(IEnumerable<ReferenceNode> nodes)
        {
            // エクスプローラーでサムネイルを切っているなら、ここでも作らない
            if (UserSettings.Default.ExplorerPreviewMode is EExplorerPreviewMode.None) return;

            foreach (var node in nodes)
            {
                if (node.File == null) continue;
                if (_previews.TryGetValue(node.File.Path, out var image)) node.PreviewImage = image;
                else if (_requestedPreviews.Add(node.File.Path)) _previewQueue.Enqueue(node.File);
            }

            StartPreviewWorkers();
        }

        private void StartPreviewWorkers()
        {
            while (!_isClosed && !_previewQueue.IsEmpty)
            {
                var active = Volatile.Read(ref _previewWorkers);
                if (active >= MaxPreviewWorkers) return;
                if (Interlocked.CompareExchange(ref _previewWorkers, active + 1, active) == active)
                    _ = Task.Run(ResolvePreviews);
            }
        }

        private void ResolvePreviews()
        {
            try
            {
                var provider = ApplicationService.ApplicationView.CUE4Parse?.Provider;
                // メッシュとマテリアルを描くのは「すべて」のときだけ（エクスプローラーと同じ）
                var rendered = UserSettings.Default.ExplorerPreviewMode is EExplorerPreviewMode.All;
                while (!_isClosed && provider != null && _previewQueue.TryDequeue(out var file))
                {
                    var asset = new GameFileViewModel(file);
                    var resolvePreview = asset.ResolveCategory(provider, true);
                    if (resolvePreview == null || asset.RendersPreview && !rendered) continue;

                    resolvePreview();
                    // 画像は UI スレッドへ同じ優先度で渡されるので、そのあとに受け取る
                    Dispatcher.InvokeAsync(() =>
                    {
                        if (asset.PreviewImage is not { } image) return;
                        _previews[file.Path] = image;
                        foreach (var node in FlatNodes ?? [])
                        {
                            if (node.File == file) node.PreviewImage = image;
                        }
                    }, DispatcherPriority.Background);
                }
            }
            catch (Exception e)
            {
                Log.Debug(e, "Failed to make the thumbnails of the reference viewer");
            }
            finally
            {
                Interlocked.Decrement(ref _previewWorkers);
                StartPreviewWorkers();
            }
        }

        #endregion

        // 幅制限を超えたぶんは「残り N 件」のノードにまとめる
        private List<ReferenceNode> VisibleOf(ReferenceNode node, bool left, LayoutPass pass)
        {
            if (pass.Visible.TryGetValue((node, left), out var list)) return list;

            var all = left ? node.Referencers : node.Children;
            var showAll = left ? node.ShowAllReferencers : node.ShowAllChildren;
            list = showAll || all.Count <= BreadthLimit ? all.ToList() : all.Take(BreadthLimit).ToList();
            if (list.Count < all.Count)
                list.Add(CreateShowMoreNode(node, left, all.Count - list.Count));

            foreach (var child in list) PrepareNode(child, pass);
            pass.Visible[(node, left)] = list;
            return list;
        }

        // ノードとその先が縦に占める高さ（親を子の中央に置くため）
        private double MeasureBand(ReferenceNode node, bool left, LayoutPass pass)
        {
            if (pass.Heights.TryGetValue((node, left), out var height)) return height;

            var children = VisibleOf(node, left, pass);
            height = node.Height;
            if (children.Count > 0)
                height = Math.Max(height, children.Sum(c => MeasureBand(c, left, pass) + RowGap) - RowGap);

            pass.Heights[(node, left)] = height;
            return height;
        }

        // widths[d] は深さ d + 1 の列の幅
        private void CollectColumnWidths(ReferenceNode node, bool left, int depth, List<double> widths, LayoutPass pass)
        {
            foreach (var child in VisibleOf(node, left, pass))
            {
                while (widths.Count <= depth) widths.Add(0);
                widths[depth] = Math.Max(widths[depth], child.Width);
                CollectColumnWidths(child, left, depth + 1, widths, pass);
            }
        }

        private void PlaceChildren(ReferenceNode node, bool left, int depth, double bandTop, double bandHeight,
            List<double> columns, List<ReferenceNode> flat, List<NodeConnection> connections, LayoutPass pass)
        {
            var children = VisibleOf(node, left, pass);
            if (children.Count == 0) return;

            var total = children.Sum(c => MeasureBand(c, left, pass) + RowGap) - RowGap;
            var y = bandTop + (bandHeight - total) / 2;
            foreach (var child in children)
            {
                var height = MeasureBand(child, left, pass);
                child.X = left ? columns[depth] - child.Width : columns[depth];
                child.Y = y + (height - child.Height) / 2;
                flat.Add(child);

                // 線は常に参照する側（左）から参照される側（右）へ引く
                connections.Add(left ? NewConnection(child, node, child) : NewConnection(node, child, child));
                PlaceChildren(child, left, depth + 1, y, height, columns, flat, connections, pass);
                y += height + RowGap;
            }
        }

        private ReferenceNode CreateShowMoreNode(ReferenceNode parent, bool left, int remaining)
        {
            return new ReferenceNode
            {
                Name = string.Format(Localize("UI_RefChain_MoreAssets", "+ {0} more"), remaining),
                Path = string.Empty,
                IsShowMore = true,
                IsReferencerSide = left,
                ParentNode = parent,
                HeaderBrush = MoreHeaderBrush,
                OutlineBrush = MoreOutlineBrush
            };
        }

        // 幅は名前と種類の長さに合わせる（Unreal のノードと同じく、長い名前ほど広い）
        private void PrepareNode(ReferenceNode node, LayoutPass pass)
        {
            node.Height = node.HasBody ? ReferenceNode.HeaderHeight + ReferenceNode.BodyHeight : ReferenceNode.HeaderHeight;
            if (node.Width > 0) return;

            var title = MeasureText(node.Name, 12, FontWeights.SemiBold, pass.PixelsPerDip);
            var type = node.HasDisplayType ? MeasureText(node.DisplayType, 9, FontWeights.Normal, pass.PixelsPerDip) : 0;
            var width = Math.Max(title, type) + 7 + 14 + 7 + 8 + 6; // 左の余白・アイコン・間・右の余白・枠
            node.Width = Math.Ceiling(Math.Clamp(width, MinNodeWidth, MaxNodeWidth));
        }

        private double MeasureText(string text, double size, FontWeight weight, double pixelsPerDip)
        {
            var formatted = new FormattedText(text ?? string.Empty, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily, FontStyles.Normal, weight, FontStretches.Normal), size, Brushes.Black, pixelsPerDip);
            return formatted.WidthIncludingTrailingWhitespace;
        }

        private static NodeConnection NewConnection(ReferenceNode source, ReferenceNode target, ReferenceNode edgeOwner)
        {
            var conn = new NodeConnection
            {
                Source = source,
                Target = target,
                Kind = edgeOwner.IsShowMore ? NodeConnectionKind.More : edgeOwner.IsSoft ? NodeConnectionKind.Soft : NodeConnectionKind.Hard
            };
            UpdateConnection(conn);
            return conn;
        }

        // 出力のピン（右の点）から入力のピン（左の矢印）へ
        private static void UpdateConnection(NodeConnection conn)
        {
            conn.X1 = conn.Source.X + conn.Source.Width - 10.5;
            conn.Y1 = conn.Source.Y + conn.Source.PinY;
            conn.X2 = conn.Target.X - 4;
            conn.Y2 = conn.Target.Y + conn.Target.PinY;
        }

        #endregion

        /// <summary>
        /// 深さごとに幅優先で辿る。依存先・参照元はコンテナヘッダー（IoStore）とインポートマップ（pak）から引くので、
        /// 参照元の検索でも全パッケージを読み込まない
        /// </summary>
        private sealed class ReferenceTreeBuilder
        {
            // 広く使われるアセットだとゲームのほぼ全体が並ぶので、向きごとに打ち切る
            public const int MaxNodesPerRoot = 3000;

            private readonly ReferenceChainWindow _owner;
            private readonly AbstractVfsFileProvider _provider;
            private readonly PackageReferenceGraph _graph;
            private readonly string _filter;
            private readonly bool _showHard;
            private readonly bool _showSoft;
            private readonly bool _includeLegacy;
            private readonly IProgress<(int Depth, string Text)> _progress;
            private readonly CancellationToken _token;
            private readonly ParallelOptions _parallel;

            public int ReferencerCount { get; private set; }
            public int DependencyCount { get; private set; }
            public bool Truncated { get; private set; }

            private sealed class Item
            {
                public ReferenceNode Node;
                public ReferenceNode Parent;
                public GameFile File;
                public IPackage Package;
                public string ClassName;
                public PackageKey Key;
                public bool IsReferencer;
            }

            public ReferenceTreeBuilder(ReferenceChainWindow owner, AbstractVfsFileProvider provider, PackageReferenceGraph graph,
                string filter, bool showHard, bool showSoft, bool includeLegacy, IProgress<(int Depth, string Text)> progress, CancellationToken token)
            {
                _owner = owner;
                _provider = provider;
                _graph = graph;
                _filter = filter;
                _showHard = showHard;
                _showSoft = showSoft;
                _includeLegacy = includeLegacy;
                _progress = progress;
                _token = token;
                _parallel = new ParallelOptions { CancellationToken = token };
            }

            private bool IsFiltered => !string.IsNullOrEmpty(_filter) && _filter != "All";

            public ReferenceNode Build(GameFile root, int referencerDepth, int dependencyDepth)
            {
                var rootItem = NewItem(root, null, default, false, false);
                Load(rootItem, dependencyDepth > 0);
                rootItem.Node.IsRoot = true;

                if (dependencyDepth > 0 && (_showHard || _showSoft))
                    BuildDependencies(rootItem, dependencyDepth);

                // 参照元はコンテナヘッダーとインポートマップから引くので、ハード参照だけ
                if (referencerDepth > 0 && _showHard)
                    BuildReferencers(rootItem, referencerDepth, dependencyDepth);

                return rootItem.Node;
            }

            private void BuildDependencies(Item rootItem, int maxDepth)
            {
                var format = Localize("UI_RefChain_ResolvingDependencies", "Resolving dependencies (depth {0}/{1}, {2} found)");
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootItem.File.Path };
                var level = new List<Item> { rootItem };
                var count = 0;
                var truncated = false;
                for (var depth = 1; depth <= maxDepth && level.Count > 0 && !truncated; depth++)
                {
                    _progress.Report((depth - 1, string.Format(format, depth, maxDepth, count)));

                    var dependencies = new List<(GameFile File, bool Soft)>[level.Count];
                    Parallel.For(0, level.Count, _parallel, i =>
                    {
                        var item = level[i];
                        dependencies[i] = [];
                        if (item.Package == null) return;

                        var hard = _graph.GetHardDependencies(item.File, item.Package);
                        if (_showHard)
                            dependencies[i].AddRange(hard.Select(f => (f, false)));

                        if (_showSoft)
                        {
                            // ハードでも参照しているものはハードとして扱う
                            var hardPaths = new HashSet<string>(hard.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
                            dependencies[i].AddRange(_graph.GetSoftDependencies(item.Package)
                                .Where(f => !hardPaths.Contains(f.Path))
                                .Select(f => (f, true)));
                        }

                        item.Package = null; // エクスポートまで読んだパッケージは早めに手放す
                    });

                    var next = new List<Item>();
                    for (var i = 0; i < level.Count && !truncated; i++)
                    {
                        foreach (var dependency in dependencies[i].OrderBy(d => d.File.Path, StringComparer.OrdinalIgnoreCase))
                        {
                            if (visited.Contains(dependency.File.Path)) continue;
                            if (count + next.Count >= MaxNodesPerRoot)
                            {
                                truncated = true;
                                break;
                            }

                            visited.Add(dependency.File.Path);
                            next.Add(NewItem(dependency.File, level[i].Node, default, false, dependency.Soft));
                        }
                    }

                    // 最後の深さでは種類が分かればよいので、パッケージを持ち続けない
                    LoadAll(next, depth < maxDepth);
                    level = Attach(next);
                    count += level.Count;
                }

                rootItem.Package = null;
                DependencyCount += count;
                Truncated |= truncated;
            }

            private void BuildReferencers(Item rootItem, int maxDepth, int progressOffset)
            {
                var format = Localize("UI_RefChain_SearchingReferencers", "Searching referencers (depth {0}/{1}, {2} found)");
                var indexing = new ActionProgress<string>(text => _progress.Report((-1, text)));
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootItem.File.Path };
                var level = new List<Item> { rootItem };
                var count = 0;
                var truncated = false;
                for (var depth = 1; depth <= maxDepth && level.Count > 0 && !truncated; depth++)
                {
                    _progress.Report((progressOffset + depth - 1, string.Format(format, depth, maxDepth, count)));

                    var referencers = _graph.FindReferencers(level.Select(i => i.Key).ToList(), indexing, _token, _includeLegacy);
                    var next = new List<Item>();
                    foreach (var referencer in referencers)
                    {
                        if (visited.Contains(referencer.File.Path)) continue;
                        if (count + next.Count >= MaxNodesPerRoot)
                        {
                            truncated = true;
                            break;
                        }

                        visited.Add(referencer.File.Path);
                        next.Add(NewItem(referencer.File, level[referencer.ParentIndex].Node, referencer.Key, true, false));
                    }

                    // 次の深さの検索はパッケージIDで足りるので、読み込みは種類と見た目のためだけ
                    LoadAll(next, false);
                    level = Attach(next);
                    count += level.Count;
                }

                ReferencerCount += count;
                Truncated |= truncated;
            }

            private static Item NewItem(GameFile file, ReferenceNode parent, PackageKey key, bool referencer, bool soft) => new()
            {
                Node = new ReferenceNode { Name = file.Name, Path = file.Path, File = file, IsSoft = soft },
                Parent = parent,
                File = file,
                Key = new PackageKey(key.Id, file.Path),
                IsReferencer = referencer
            };

            private void LoadAll(List<Item> items, bool keepPackage)
            {
                Parallel.For(0, items.Count, _parallel, i => Load(items[i], keepPackage));
            }

            private void Load(Item item, bool keepPackage)
            {
                try
                {
                    if (!_provider.TryLoadPackage(item.File, out var package)) return;

                    item.Key = new PackageKey(item.Key.Id ?? PackageKey.From(item.File, package).Id, item.File.Path);
                    item.ClassName = GetMainClassName(package, item.File);
                    item.Node.TypeName = item.ClassName;
                    var (header, outline) = GetNodeBrushes(item.ClassName);
                    item.Node.HeaderBrush = header;
                    item.Node.OutlineBrush = outline;
                    item.Node.IconData = _owner.GetIconForClass(item.ClassName);

                    if (keepPackage) item.Package = package;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Log.Debug(e, "Failed to load {Path} for the reference viewer", item.File.Path);
                }
            }

            /// <summary>
            /// 種類で絞り込んだうえで親にぶら下げる。外れたものはその先も辿らない
            /// </summary>
            private List<Item> Attach(List<Item> items)
            {
                _token.ThrowIfCancellationRequested();
                var attached = new List<Item>(items.Count);
                foreach (var item in items)
                {
                    if (IsFiltered && !IsTypeMatch(item.ClassName, _filter)) continue;
                    if (item.IsReferencer) item.Parent.Referencers.Add(item.Node);
                    else item.Parent.Children.Add(item.Node);
                    attached.Add(item);
                }

                return attached;
            }
        }

        private sealed class ActionProgress<T>(Action<T> report) : IProgress<T>
        {
            public void Report(T value) => report(value);
        }

        private static bool IsTypeMatch(string className, string filter)
        {
            if (string.IsNullOrEmpty(className)) return false;
            if (filter == "All") return true;

            return filter switch
            {
                "Texture" => className.Contains("Texture") || className.Contains("RenderTarget"),
                "Material" => className.Contains("Material"),
                "Mesh" => className.Contains("StaticMesh") || className.Contains("SkeletalMesh"),
                "Animation" => className.Contains("Anim") || className.Contains("BlendSpace") || className.Contains("Skeleton"),
                "Sound" => className.Contains("Sound") || className.Contains("Audio"),
                "Blueprint" => className.Contains("Blueprint"),
                "Config (.ini)" => false,
                _ => true
            };
        }

        /// <summary>
        /// アセット名と同じ（BPなら "_C" の）エクスポートのクラス。先頭のエクスポートが本体とは限らない
        /// </summary>
        private static string GetMainClassName(IPackage ipackage, GameFile file)
        {
            var name = file.NameWithoutExtension;
            switch (ipackage)
            {
                case IoPackage ioPackage when ioPackage.ExportMap.Length > 0:
                {
                    var names = ioPackage.ExportMap.Select(e => ioPackage.CreateFNameFromMappedName(e.ObjectName).Text).ToArray();
                    var index = Array.FindIndex(names, n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
                    if (index < 0) index = Array.FindIndex(names, n => n.Equals(name + "_C", StringComparison.OrdinalIgnoreCase));
                    return ioPackage.ResolveObjectIndex(ioPackage.ExportMap[Math.Max(0, index)].ClassIndex)?.Name.Text;
                }
                case Package package when package.ExportMap.Length > 0:
                    return (package.ExportMap.FirstOrDefault(e => e.ObjectName.Text.Equals(name, StringComparison.OrdinalIgnoreCase))
                            ?? package.ExportMap.FirstOrDefault(e => e.ObjectName.Text.Equals(name + "_C", StringComparison.OrdinalIgnoreCase))
                            ?? package.ExportMap[0]).ClassName;
            }

            return null;
        }

        // アセットエクスプローラー（FileToGeometryConverter）と同じアイコンを返す
        private static string GetIconKeyForClass(string className)
        {
            if (string.IsNullOrEmpty(className)) return "AssetIcon";

            return className switch
            {
                "Texture2D" or "TextureCube" or "TextureCubeArray" or "Texture2DArray"
                    or "VirtualTexture2D" or "TextureRenderTarget2D" => "TextureIconAlt",

                "StaticMesh" or "CustomizableObject" or "NaniteDisplacedMesh" => "StaticMeshIconAlt",
                "SkeletalMesh" => "SkeletalMeshIconAlt",

                "Material" or "MaterialInstanceConstant" or "PhysicalMaterial" => "MaterialIcon",
                "MaterialFunction" => "MaterialFunctionIcon",
                "MaterialParameterCollection" => "MaterialParameterCollectionIcon",

                "WidgetBlueprintGeneratedClass" or "AnimBlueprintGeneratedClass" or "RigVMBlueprintGeneratedClass"
                    or "UserDefinedEnum" or "UserDefinedStruct" => "BlueprintIcon",

                "Skeleton" => "SkeletonIcon",
                "PhysicsAsset" => "PhysicsIcon",

                "World" or "Level" => "WorldIcon",
                "MapBuildDataRegistry" => "MapIconAlt",
                "LevelSequence" => "ClapperIcon",
                "FoliageType_InstancedStaticMesh" or "FoliageType" => "FoliageIcon",

                "ObjectRedirector" => "RedirectorIcon",
                "CurveFloat" or "CurveVector" or "CurveLinearColor" or "CurveTable" => "CurveIcon",
                "DataTable" or "StringTable" or "DataAsset" => "DataTableIcon",
                "Font" or "FontFace" => "FontIcon",
                "FileMediaSource" => "VideoIcon",
                "NiagaraSystem" or "ParticleSystem" => "ParticleIcon",

                _ when className.Contains("Blueprint") => "BlueprintIcon",
                _ when className.Contains("Anim") || className.Contains("BlendSpace") => "AnimationIconAlt",
                _ when className.Contains("Sound") || className.Contains("Audio")
                       || className.Contains("Wwise") || className.Contains("Ak") => "AudioIconAlt",
                _ when className.Contains("Texture") || className.Contains("RenderTarget") => "TextureIconAlt",
                _ when className.Contains("Material") => "MaterialIcon",

                _ => "AssetIcon"
            };
        }

        /// <summary>
        /// Unreal のアセットの種類ごとの色（コンテンツブラウザーやノードの色と同じ）
        /// </summary>
        private static Color GetTypeColor(string className)
        {
            if (string.IsNullOrEmpty(className)) return Color.FromRgb(128, 128, 128);

            return className switch
            {
                "Material" => Color.FromRgb(64, 192, 64),
                "MaterialInstanceConstant" or "MaterialInstanceDynamic" => Color.FromRgb(0, 128, 0),
                "MaterialFunction" or "MaterialFunctionInstance" => Color.FromRgb(0, 175, 175),
                "MaterialParameterCollection" => Color.FromRgb(0, 192, 128),
                "PhysicalMaterial" => Color.FromRgb(200, 192, 120),

                "StaticMesh" or "NaniteDisplacedMesh" => Color.FromRgb(0, 255, 255),
                "SkeletalMesh" or "CustomizableObject" => Color.FromRgb(255, 0, 255),
                "Skeleton" => Color.FromRgb(105, 181, 205),
                "PhysicsAsset" => Color.FromRgb(255, 192, 128),

                "WidgetBlueprintGeneratedClass" => Color.FromRgb(44, 89, 180),
                "AnimBlueprintGeneratedClass" => Color.FromRgb(200, 116, 0),
                "UserDefinedEnum" => Color.FromRgb(255, 255, 127),
                "UserDefinedStruct" => Color.FromRgb(103, 206, 218),

                "AnimMontage" => Color.FromRgb(100, 100, 255),
                "BlendSpace" or "BlendSpace1D" => Color.FromRgb(255, 180, 130),

                "SoundCue" => Color.FromRgb(0, 175, 255),
                "SoundClass" => Color.FromRgb(255, 175, 0),
                "SoundAttenuation" => Color.FromRgb(200, 100, 100),

                "Font" or "FontFace" => Color.FromRgb(128, 128, 64),
                "DataTable" or "StringTable" => Color.FromRgb(62, 140, 35),
                "CurveTable" or "CurveFloat" or "CurveVector" or "CurveLinearColor" => Color.FromRgb(78, 40, 165),
                "DataAsset" or "PrimaryDataAsset" => Color.FromRgb(201, 29, 85),

                "World" or "Level" or "MapBuildDataRegistry" => Color.FromRgb(255, 156, 0),
                "LevelSequence" => Color.FromRgb(200, 80, 80),
                "NiagaraSystem" or "NiagaraEmitter" => Color.FromRgb(230, 90, 40),
                "ParticleSystem" => Color.FromRgb(255, 255, 255),
                "FoliageType_InstancedStaticMesh" or "FoliageType" => Color.FromRgb(12, 140, 12),
                "FileMediaSource" => Color.FromRgb(90, 90, 255),
                "ObjectRedirector" => Color.FromRgb(128, 128, 128),

                _ when className.Contains("Texture") || className.Contains("RenderTarget") => Color.FromRgb(192, 64, 64),
                _ when className.Contains("Blueprint") => Color.FromRgb(63, 126, 255),
                _ when className.Contains("Anim") => Color.FromRgb(80, 123, 72),
                _ when className.Contains("Sound") || className.Contains("Audio")
                       || className.Contains("Wwise") || className.Contains("Ak") => Color.FromRgb(97, 85, 212),
                _ when className.Contains("Material") => Color.FromRgb(64, 192, 64),
                _ when className.Contains("Data") => Color.FromRgb(201, 29, 85),

                _ => Color.FromRgb(128, 128, 128)
            };
        }

        private static readonly ConcurrentDictionary<string, (Brush Header, Brush Outline)> NodeBrushCache = new();

        // ヘッダーは種類の色を暗く、枠はそのままの色に近く（白い文字が読めるように）
        private static (Brush Header, Brush Outline) GetNodeBrushes(string className) =>
            NodeBrushCache.GetOrAdd(className ?? string.Empty, c =>
            {
                var color = GetTypeColor(c);
                return (Freeze(new SolidColorBrush(Scale(color, 0.5))), Freeze(new SolidColorBrush(Scale(color, 0.85))));
            });

        private static Color Scale(Color color, double factor) =>
            Color.FromRgb((byte) (color.R * factor), (byte) (color.G * factor), (byte) (color.B * factor));

        private static T Freeze<T>(T freezable) where T : Freezable
        {
            freezable.Freeze();
            return freezable;
        }

        private Geometry GetIconForClass(string className)
        {
            if (_iconCache.TryGetValue(GetIconKeyForClass(className), out var g)) return g;
            return _iconCache.TryGetValue("AssetIcon", out var fallback) ? fallback : null;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    // グラフのノード
    public class ReferenceNode : INotifyPropertyChanged
    {
        public const double HeaderHeight = 34;
        public const double BodyHeight = 106;
        public static readonly GridLength HeaderGridHeight = new GridLength(HeaderHeight);

        private static readonly Brush DefaultHeaderBrush = CreateFrozen(Color.FromRgb(64, 64, 64));
        private static readonly Brush DefaultOutlineBrush = CreateFrozen(Color.FromRgb(109, 109, 109));

        public string Name { get; set; }
        public string Path { get; set; }
        /// <summary>サムネイルを作るアセット。「+ 残り」のノードには無い</summary>
        public GameFile File { get; set; }

        // 右側：このアセットが参照しているもの（依存関係）
        public List<ReferenceNode> Children { get; set; } = new List<ReferenceNode>();

        // 左側：このアセットを参照しているもの（参照元）
        public List<ReferenceNode> Referencers { get; set; } = new List<ReferenceNode>();

        // 「残り N 件」を開いたかどうか
        public bool ShowAllChildren { get; set; }
        public bool ShowAllReferencers { get; set; }

        public bool IsShowMore { get; set; }
        public bool IsReferencerSide { get; set; }
        public ReferenceNode ParentNode { get; set; }
        public bool IsRoot { get; set; }

        // 親とのつながりがソフト参照か
        public bool IsSoft { get; set; }

        public bool IsAsset => !IsShowMore;
        public bool HasBody => !IsShowMore;
        public int PinRow => HasBody ? 1 : 0;
        public double PinY => HasBody ? HeaderHeight + BodyHeight / 2 : HeaderHeight / 2;

        private double _x;
        public double X { get => _x; set { _x = value; OnPropertyChanged(); } }

        private double _y;
        public double Y { get => _y; set { _y = value; OnPropertyChanged(); } }

        private double _width;
        public double Width { get => _width; set { _width = value; OnPropertyChanged(); } }

        private double _height;
        public double Height { get => _height; set { _height = value; OnPropertyChanged(); } }

        private Brush _headerBrush = DefaultHeaderBrush;
        public Brush HeaderBrush { get => _headerBrush; set { _headerBrush = value; OnPropertyChanged(); } }

        private Brush _outlineBrush = DefaultOutlineBrush;
        public Brush OutlineBrush { get => _outlineBrush; set { _outlineBrush = value; OnPropertyChanged(); } }

        // アセットのクラス名（アセットエクスプローラーの Type 表示と同じ）
        private string _typeName;
        public string TypeName
        {
            get => _typeName;
            set
            {
                _typeName = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DisplayType));
                OnPropertyChanged(nameof(HasDisplayType));
            }
        }

        // ヘッダーの 2 行目。Unreal と同じく "WidgetBlueprintGeneratedClass" を "Widget Blueprint Generated Class" と出す
        public string DisplayType => SplitWords(_typeName);
        public bool HasDisplayType => !string.IsNullOrEmpty(_typeName);

        private Geometry _iconData;
        public Geometry IconData { get => _iconData; set { _iconData = value; OnPropertyChanged(); } }

        private ImageSource _previewImage;
        public ImageSource PreviewImage { get => _previewImage; set { _previewImage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasPreview)); } }
        public bool HasPreview => _previewImage != null;

        private bool _isHighlighted;
        public bool IsHighlighted { get => _isHighlighted; set { _isHighlighted = value; OnPropertyChanged(); } }

        private bool _isSelected;
        public bool IsSelected { get => _isSelected; set { _isSelected = value; OnPropertyChanged(); } }

        private bool _hasInput;
        public bool HasInput { get => _hasInput; set { _hasInput = value; OnPropertyChanged(); } }

        private bool _hasOutput;
        public bool HasOutput { get => _hasOutput; set { _hasOutput = value; OnPropertyChanged(); } }

        private static string SplitWords(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;

            var builder = new StringBuilder(name.Length + 8);
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (i > 0 && c != '_')
                {
                    var previous = name[i - 1];
                    var nextIsLower = i + 1 < name.Length && char.IsLower(name[i + 1]);
                    if ((char.IsUpper(c) && (char.IsLower(previous) || (char.IsUpper(previous) && nextIsLower))) ||
                        (char.IsDigit(c) && char.IsLower(previous)))
                    {
                        builder.Append(' ');
                    }
                }

                builder.Append(c == '_' ? ' ' : c);
            }

            return builder.ToString();
        }

        private static Brush CreateFrozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public enum NodeConnectionKind
    {
        Hard,
        Soft,
        More
    }

    public class NodeConnection : INotifyPropertyChanged
    {
        private double _x1;
        public double X1 { get => _x1; set { _x1 = value; OnPropertyChanged(); OnPropertyChanged(nameof(CurveData)); } }
        private double _y1;
        public double Y1 { get => _y1; set { _y1 = value; OnPropertyChanged(); OnPropertyChanged(nameof(CurveData)); } }
        private double _x2;
        public double X2 { get => _x2; set { _x2 = value; OnPropertyChanged(); OnPropertyChanged(nameof(CurveData)); } }
        private double _y2;
        public double Y2 { get => _y2; set { _y2 = value; OnPropertyChanged(); OnPropertyChanged(nameof(CurveData)); } }

        public ReferenceNode Source { get; set; }
        public ReferenceNode Target { get; set; }

        // ハード参照・ソフト参照で色を変える
        /// <summary>線の色はテーマから取る（ReferenceChainWindow.xaml）</summary>
        public NodeConnectionKind Kind { get; set; }

        // Unreal と同じく、ピンから水平に出て水平に入る曲線
        public Geometry CurveData
        {
            get
            {
                var p1 = new Point(X1, Y1);
                var p2 = new Point(X2, Y2);
                var dist = Math.Max(40, Math.Abs(X2 - X1) / 2);

                var cp1 = new Point(X1 + dist, Y1);
                var cp2 = new Point(X2 - dist, Y2);

                var geometry = new PathGeometry();
                var figure = new PathFigure { StartPoint = p1, IsClosed = false };
                figure.Segments.Add(new BezierSegment(cp1, cp2, p2, true));
                geometry.Figures.Add(figure);
                geometry.Freeze();
                return geometry;
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
