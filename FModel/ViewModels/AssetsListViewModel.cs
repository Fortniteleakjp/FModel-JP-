using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows.Data;
using CUE4Parse.FileProvider.Objects;
using FModel.Framework;

namespace FModel.ViewModels;

public class AssetsListViewModel
{
    private List<GameFile> _pendingAssets;
    private RangeObservableCollection<GameFileViewModel> _assets;
    public RangeObservableCollection<GameFileViewModel> Assets
    {
        get
        {
            if (_assets != null)
                return _assets;

            _assets = [];
            if (_pendingAssets == null)
                return _assets;

            foreach (var asset in _pendingAssets)
                _assets.AddWithoutNotification(new GameFileViewModel(asset));

            _pendingAssets = null;
            return _assets;
        }
    }

    public int Count => _assets?.Count ?? _pendingAssets?.Count ?? 0;

    /// <summary>
    /// GameFileViewModel を生成せずに元の GameFile だけを列挙する。
    /// UI スレッド以外からフォルダ配下を走査するときに使う。
    /// </summary>
    public IEnumerable<GameFile> RawAssets
    {
        get
        {
            var assets = _assets;
            if (assets != null)
                return assets.Select(static asset => asset.Asset);

            return _pendingAssets ?? Enumerable.Empty<GameFile>();
        }
    }

    private ICollectionView _assetsView;
    private Predicate<object> _filter;
    public ICollectionView AssetsView
    {
        get
        {
            _assetsView ??= new ListCollectionView(Assets)
            {
                SortDescriptions = { new SortDescription("Asset.Path", ListSortDirection.Ascending) },
                Filter = _filter
            };
            return _assetsView;
        }
    }

    public void Add(GameFile gameFile)
    {
        if (_assets == null)
            (_pendingAssets ??= []).Add(gameFile);
        else
            _assets.Add(new GameFileViewModel(gameFile));
    }

    public void SetFilter(Predicate<object> filter)
    {
        _filter = filter;
        if (_assetsView != null)
            _assetsView.Filter = filter;
    }

    public void RefreshView() => _assetsView?.Refresh();

    /// <summary>作り済みのファイルにだけ、新規・変更の印を出し直させる</summary>
    public void RefreshChangeKinds()
    {
        if (_assets == null)
            return;
        foreach (var asset in _assets)
            asset.RefreshChangeKind();
    }

    /// <summary>作り済みのファイルにだけ、アイコンの色を決め直させる</summary>
    public void RefreshIcons()
    {
        if (_assets == null)
            return;
        foreach (var asset in _assets)
            asset.RefreshIcon();
    }

    /// <summary>
    /// フィルターが変わったときだけ差し替え、同じなら再評価だけする。null を渡すとフィルターを外す。
    /// ビューをまだ作っていなければ覚えておくだけ（遅延生成のまま）。
    /// </summary>
    public void UpdateFilter(Predicate<object> filter)
    {
        if (_filter != filter)
        {
            SetFilter(filter);
        }
        else if (filter != null)
        {
            RefreshView();
        }
    }
}
