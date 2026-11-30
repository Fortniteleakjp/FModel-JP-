using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using CUE4Parse_Conversion.Options;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports.Paper2D;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.Utils;
using CUE4Parse_Conversion.Textures;
using CUE4Parse_Conversion.Textures.Paper2D;
using FModel.Extensions;
using FModel.Framework;
using FModel.Services;
using FModel.Settings;
using FModel.ViewModels.Commands;
using FModel.Views.Resources.Controls;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Highlighting;
using Serilog;
using SkiaSharp;

namespace FModel.ViewModels;

public class TabImage : ViewModel
{
    private readonly string _name;
    private readonly object _source;

    public string Name => _name;
    public string ExportName { get; set; }

    private byte[] _imageBuffer;
    private Func<byte[]> _encodeImageBuffer;

    /// <summary>
    /// the file written when the image is saved or copied, png/jpg are encoded on first use
    /// most images are only looked at, encoding them up front was the slowest part of opening a texture
    /// </summary>
    public byte[] ImageBuffer
    {
        get => _imageBuffer ??= _encodeImageBuffer?.Invoke();
        set
        {
            _imageBuffer = value;
            _encodeImageBuffer = null;
        }
    }

    private ulong? _imageHash;
    /// <summary>
    /// Perceptual (average) hash of the decoded bitmap, used to tell whether two images look the same.
    /// </summary>
    public ulong ImageHash => _imageHash ??= GetVisualHash(_bmp);

    /// <summary>
    /// Compares two images by perceptual hash, tolerating <paramref name="tolerance"/> differing bits.
    /// </summary>
    public bool VisuallyEquals(TabImage other, int tolerance = 3)
    {
        if (other == null) return false;

        var x = ImageHash ^ other.ImageHash;
        var setBits = 0;
        while (x > 0)
        {
            setBits += (int) (x & 1);
            x >>= 1;
        }
        return setBits <= tolerance;
    }

    private static ulong GetVisualHash(SKBitmap bmp, int size = 8)
    {
        using var smallBmp = bmp?.Resize(new SKImageInfo(size, size), SKFilterQuality.Medium);
        if (smallBmp == null) return 0;

        var gray = new byte[size * size];
        var total = 0;
        var i = 0;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var pixel = smallBmp.GetPixel(x, y);
                var luma = (byte) ((pixel.Red * 299 + pixel.Green * 587 + pixel.Blue * 114) / 1000);
                gray[i++] = luma;
                total += luma;
            }
        }

        var avg = total / gray.Length;
        ulong hash = 0;
        for (var j = 0; j < gray.Length; j++)
        {
            if (gray[j] > avg) hash |= 1UL << j;
        }
        return hash;
    }

    public ImageAnimation.Frame[] AnimationFrames { get; }
    public bool CanDisableAlpha => AnimationFrames == null;

    public EPixelFormat? TextureFormat { get; }
    public int? MipCount { get; }
    public CTexture InspectorTexture => TextureFormat.HasValue ? _source as CTexture : null;
    public bool HasTexture => InspectorTexture != null;

    public TabImage(string name, CFlipbook flipbook)
    {
        _name = name;
        _source = flipbook;
        RenderNearestNeighbor = true;
        Encode(UserSettings.GetExportOptions());
        AnimationFrames = ImageAnimation.CreateFrames(flipbook);
        Image = ImageAnimation.CreateSource(AnimationFrames);
    }

    public TabImage(string name, bool rnn, SKBitmap img)
    {
        _name = name;
        _source = img;
        RenderNearestNeighbor = rnn;
        SetImage(img);
        Encode(UserSettings.GetExportOptions());
    }

    public TabImage(string name, bool rnn, CTexture img, UTexture sourceTexture = null)
    {
        _name = name;
        _source = img;
        if (img != null && sourceTexture != null)
        {
            TextureFormat = sourceTexture.Format == EPixelFormat.PF_Unknown ? img.PixelFormat : sourceTexture.Format;

            var platformData = sourceTexture.PlatformData;
            var mipCount = platformData.Mips.Length;
            if (platformData is { FirstMipToSerialize: >= 0, VTData: { } virtualTexture } && virtualTexture.IsInitialized())
                mipCount = (int) virtualTexture.NumMips;

            if (mipCount > 1)
                MipCount = mipCount;
        }
        RenderNearestNeighbor = rnn;
        SetImage(img?.ToSkBitmap());
        Encode(UserSettings.GetExportOptions());
    }

    public TabImage(string exportName, byte[] data, SKBitmap preview)
    {
        _name = Path.GetFileNameWithoutExtension(exportName);
        _source = data;
        ExportName = exportName;
        ImageBuffer = data;
        SetImage(preview);
    }

    private BitmapSource _image;
    public BitmapSource Image
    {
        get => _image;
        set
        {
            if (_image == value)
                return;

            SetProperty(ref _image, value);
        }
    }

    private bool _renderNearestNeighbor;
    public bool RenderNearestNeighbor
    {
        get => _renderNearestNeighbor;
        set => SetProperty(ref _renderNearestNeighbor, value);
    }

    private bool _noAlpha;
    public bool NoAlpha
    {
        get => _noAlpha;
        set
        {
            if (!CanDisableAlpha)
                return;

            SetProperty(ref _noAlpha, value);
            ResetImage();
        }
    }

    private void SetImage(SKBitmap bitmap)
    {
        if (bitmap is null)
        {
            ImageBuffer = null;
            Image = null;
            return;
        }

        _bmp = bitmap;
        // straight from the pixels, encoding to png and decoding it back was the costly part
        Image = bitmap.ToBitmapSource(NoAlpha);
    }

    public void Encode(ExportOptions options)
    {
        string ext;
        switch (_source)
        {
            case byte[] data:
                ImageBuffer = data;
                return;
            case CFlipbook flipbook:
                ImageBuffer = flipbook.Encode(options, out ext);
                ExportName = _name + "." + ext;
                return;
            case CTexture or SKBitmap:
                break;
            default:
                return;
        }

        var isHdr = _source is CTexture { PixelFormat: var pixelFormat } && options.ExportHdrTexturesAsHdr && PixelFormatUtils.IsHDR(pixelFormat);
        if (!isHdr && options.TextureFormat is ETextureFormat.Png or ETextureFormat.Jpeg)
        {
            // the extension is known up front, the encoding can wait until the image is saved or copied
            ExportName = _name + (options.TextureFormat == ETextureFormat.Jpeg ? ".jpg" : ".png");
            _imageBuffer = null;
            _encodeImageBuffer = () => ToTexture().Encode(options, out _);
            return;
        }

        ImageBuffer = ToTexture().Encode(options, out ext);
        ExportName = _name + "." + ext;
    }

    private CTexture ToTexture()
    {
        if (_source is CTexture texture)
            return texture;

        var source = (SKBitmap) _source;
        using var bitmap = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        using var pixels = source.PeekPixels();
        if (!pixels.ReadPixels(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes))
            throw new InvalidOperationException("Failed to read image pixels for export.");

        return new CTexture(bitmap.Width, bitmap.Height, EPixelFormat.PF_R8G8B8A8, bitmap.Bytes);
    }

    private SKBitmap _bmp;
    private void ResetImage() => SetImage(_bmp);
}

public class TabItem : ViewModel
{
    private GameFile _entry;
    public GameFile Entry
    {
        get => _entry;
        set
        {
            SetProperty(ref _entry, value);
            RaisePropertyChanged(nameof(Header));
        }
    }

    private string _titleExtra;
    public string TitleExtra
    {
        get => _titleExtra;
        set
        {
            SetProperty(ref _titleExtra, value);
            RaisePropertyChanged(nameof(Header));
        }
    }

    /// <summary>
    /// Marks tabs that are not showing a regular asset, e.g. "Diff" for the asset diff viewer.
    /// </summary>
    public string ParentExportType { get; set; } = string.Empty;

    private object _diffContent;
    /// <summary>
    /// When set, this control replaces the default tab content (editor + image preview).
    /// </summary>
    public object DiffContent
    {
        get => _diffContent;
        set => SetProperty(ref _diffContent, value);
    }

    private bool _hasSearchOpen;
    public bool HasSearchOpen
    {
        get => _hasSearchOpen;
        set => SetProperty(ref _hasSearchOpen, value);
    }

    private string _textToFind;
    public string TextToFind
    {
        get => _textToFind;
        set => SetProperty(ref _textToFind, value);
    }

    private bool _searchUp;
    public bool SearchUp
    {
        get => _searchUp;
        set => SetProperty(ref _searchUp, value);
    }

    private bool _caseSensitive;
    public bool CaseSensitive
    {
        get => _caseSensitive;
        set => SetProperty(ref _caseSensitive, value);
    }

    private bool _useRegEx;
    public bool UseRegEx
    {
        get => _useRegEx;
        set => SetProperty(ref _useRegEx, value);
    }

    private bool _wholeWord;
    public bool WholeWord
    {
        get => _wholeWord;
        set => SetProperty(ref _wholeWord, value);
    }

    private bool _isEditingJson;
    /// <summary>
    /// the json of a package is being edited, saving writes it back as a .uasset (see <see cref="FModel.Services.AssetEditing.EditedAssetWriter"/>)
    /// </summary>
    public bool IsEditingJson
    {
        get => _isEditingJson;
        private set => SetProperty(ref _isEditingJson, value);
    }

    /// <summary>
    /// the document as FModel displayed it when editing started, what the edits are compared against
    /// </summary>
    public string EditBaseJson { get; private set; }

    private string _editStatus;
    public string EditStatus
    {
        get => _editStatus;
        set
        {
            SetProperty(ref _editStatus, value);
            RaisePropertyChanged(nameof(HasEditStatus));
        }
    }
    public bool HasEditStatus => !string.IsNullOrEmpty(EditStatus);

    private string _replacementImagePath;
    /// <summary>
    /// an image the package's texture is replaced with when the edits are saved
    /// </summary>
    public string ReplacementImagePath
    {
        get => _replacementImagePath;
        set
        {
            SetProperty(ref _replacementImagePath, value);
            RaisePropertyChanged(nameof(HasReplacementImage));
            RaisePropertyChanged(nameof(ReplacementImageText));
            RaisePropertyChanged(nameof(HasReplacements));
        }
    }
    public bool HasReplacementImage => !string.IsNullOrEmpty(ReplacementImagePath);
    public string ReplacementImageText => HasReplacementImage ? $"差し替え画像: {Path.GetFileName(ReplacementImagePath)}" : null;

    private string _replacementMeshPath;
    /// <summary>
    /// an OBJ (exported for editing, then reshaped) the package's mesh takes its shape from when the edits are saved
    /// </summary>
    public string ReplacementMeshPath
    {
        get => _replacementMeshPath;
        set
        {
            SetProperty(ref _replacementMeshPath, value);
            RaisePropertyChanged(nameof(HasReplacementMesh));
            RaisePropertyChanged(nameof(ReplacementMeshText));
            RaisePropertyChanged(nameof(HasReplacements));
        }
    }
    public bool HasReplacementMesh => !string.IsNullOrEmpty(ReplacementMeshPath);
    public string ReplacementMeshText => HasReplacementMesh ? $"差し替えメッシュ: {Path.GetFileName(ReplacementMeshPath)}" : null;
    public bool HasReplacements => HasReplacementImage || HasReplacementMesh;

    public bool CanEditJson => Entry is { Extension: "uasset" or "umap" } && DiffContent == null && !string.IsNullOrEmpty(Document?.Text);
    public bool HasJsonEdits => IsEditingJson && (HasReplacements || Document != null && Document.Text != EditBaseJson);

    public bool BeginJsonEdit()
    {
        if (IsEditingJson) return true;
        if (!CanEditJson) return false;

        EditBaseJson = Document.Text;
        EditStatus = null;
        IsEditingJson = true;
        return true;
    }

    public void EndJsonEdit(bool restore)
    {
        if (!IsEditingJson) return;
        if (restore && Document != null && EditBaseJson != null)
        {
            Document.Text = EditBaseJson;
            Document.UndoStack.ClearAll();
        }
        EditBaseJson = null;
        EditStatus = null;
        ReplacementImagePath = null;
        ReplacementMeshPath = null;
        IsEditingJson = false;
    }

    /// <summary>
    /// shows the texture as it was written back, next to the original
    /// </summary>
    public void AddReplacedTexture(UTexture2D texture)
    {
        try
        {
            var decoded = texture.Decode(UserSettings.GetExportOptions());
            if (decoded == null) return;

            const string suffix = " (差し替え後)";
            Application.Current.Dispatcher.Invoke(() =>
            {
                foreach (var previous in _images.Where(i => i.ExportName?.Contains(suffix) == true).ToList()) _images.Remove(previous);
            });
            AddImage(texture.Name + suffix, texture.RenderNearestNeighbor, decoded, false, true);
            Application.Current.Dispatcher.Invoke(() => SelectedImage = _images.LastOrDefault());
        }
        catch (System.Exception e)
        {
            Log.Warning(e, "Could not preview the replaced texture {Name}", texture.Name);
        }
    }

    private TextDocument _document;
    public TextDocument Document
    {
        get => _document;
        set => SetProperty(ref _document, value);
    }

    private double _fontSize = 11.0;
    public double FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, value);
    }

    private double _scrollPosition;
    public double ScrollPosition
    {
        get => _scrollPosition;
        set => SetProperty(ref _scrollPosition, value);
    }

    private string _scrollTrigger;
    public string ScrollTrigger
    {
        get => _scrollTrigger;
        set => SetProperty(ref _scrollTrigger, value);
    }

    private IHighlightingDefinition _highlighter;
    public IHighlightingDefinition Highlighter
    {
        get => _highlighter;
        set
        {
            if (_highlighter == value)
                return;

            SetProperty(ref _highlighter, value);
        }
    }

    private TabImage _selectedImage;
    public TabImage SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (_selectedImage == value)
                return;

            SetProperty(ref _selectedImage, value);
            RaisePropertyChanged(nameof(HasImage));
            RaisePropertyChanged(nameof(Page));
        }
    }

    public string Header => $"{Entry.Name}{(string.IsNullOrEmpty(TitleExtra) ? "" : $" ({TitleExtra})")}";

    private int _exportPageIndex;
    private int _exportPageCount = 1;
    /// <summary>
    /// packages with too many exports are displayed one page at a time, see <see cref="CUE4ParseExtensions.LoadPackageResult"/>
    /// </summary>
    public bool HasExportPages => _exportPageCount > 1;
    public bool CanGoPreviousExportPage => _exportPageIndex > 0;
    public bool CanGoNextExportPage => _exportPageIndex < _exportPageCount - 1;
    public string ExportPage => $"{_exportPageIndex + 1} / {_exportPageCount}";
    /// <summary>
    /// index of the first export displayed in this tab, export indexes found in the document are relative to it
    /// </summary>
    public int ExportPageStart { get; private set; }

    public void SetExportPagination(int pageIndex, int pageCount, int pageStart)
    {
        _exportPageIndex = pageIndex;
        _exportPageCount = pageCount;
        ExportPageStart = pageStart;
        RaisePropertyChanged(nameof(HasExportPages));
        RaisePropertyChanged(nameof(CanGoPreviousExportPage));
        RaisePropertyChanged(nameof(CanGoNextExportPage));
        RaisePropertyChanged(nameof(ExportPage));
    }

    /// <returns>the first export index of the page next to the current one, -1 if there is none</returns>
    public int GetExportPageStart(int offset)
    {
        var page = _exportPageIndex + offset;
        return page < 0 || page >= _exportPageCount ? -1 : page * UserSettings.Default.MaxExportPerPage;
    }

    public bool HasImage => SelectedImage != null;
    public bool HasMultipleImages => _images.Count > 1;
    public string Page => $"{_images.IndexOf(_selectedImage) + 1} / {_images.Count}";

    private readonly ObservableCollection<TabImage> _images;

    public bool ShouldScroll => !string.IsNullOrEmpty(ScrollTrigger);

    private TabCommand _tabCommand;
    public TabCommand TabCommand => _tabCommand ??= new TabCommand(this);
    private ImageCommand _imageCommand;
    public ImageCommand ImageCommand => _imageCommand ??= new ImageCommand(this);
    private GoToCommand _goToCommand;
    public GoToCommand GoToCommand => _goToCommand ??= new GoToCommand(null);

    public TabItem(GameFile entry)
    {
        Entry = entry;
        _images = [];
    }

    public TabItem(GameFile entry, string parentExportType) : this(entry)
    {
        ParentExportType = parentExportType;
    }

    public void SoftReset(GameFile entry)
    {
        EditBaseJson = null;
        EditStatus = null;
        ReplacementImagePath = null;
        ReplacementMeshPath = null;
        IsEditingJson = false;
        Entry = entry;
        TitleExtra = string.Empty;
        ParentExportType = string.Empty;
        DiffContent = null;
        ScrollTrigger = null;
        SetExportPagination(0, 1, 0);
        Application.Current.Dispatcher.Invoke(() =>
        {
            _images.Clear();
            SelectedImage = null;
            RaisePropertyChanged(nameof(HasMultipleImages));

            Document ??= new TextDocument();
            Document.Text = string.Empty;
        });
    }

    public void AddImage(UPaperSprite sprite, bool save, bool updateUi)
    {
        var decoded = sprite.Decode(UserSettings.GetExportOptions());
        if (decoded == null)
            return;

        AddImage(sprite.Name, true, decoded, save, updateUi);
    }

    public void AddImage(UPaperFlipbook flipbook, bool save, bool updateUi)
    {
        var decoded = flipbook.Decode(UserSettings.GetExportOptions());
        if (decoded == null)
            return;

        AddImage(new TabImage(flipbook.Name, decoded), save, updateUi);
    }

    public void AddImage(UTexture texture, bool save, bool updateUi)
    {
        var appendLayerNumber = false;
        var img = new CTexture[1];
        if (texture is UTexture2DArray textureArray)
        {
            img = textureArray.DecodeTextureArray(UserSettings.GetExportOptions());
            appendLayerNumber = true;
        }
        else
        {
            img[0] = texture.Decode(UserSettings.GetExportOptions());
            if (texture is UTextureCube)
            {
                img[0] = img[0].ToPanorama();
            }
        }

        AddImage(texture.Name, texture.RenderNearestNeighbor, img, save, updateUi, appendLayerNumber, texture);
    }

    public void AddImage(string name, bool rnn, SKBitmap[] img, bool save, bool updateUi, bool appendLayerNumber = false)
    {
        for (var i = 0; i < img.Length; i++)
        {
            AddImage($"{name}{(appendLayerNumber ? $"_{i}" : "")}", rnn, img[i], save, updateUi);
        }
    }

    public void AddImage(string name, bool rnn, CTexture[] img, bool save, bool updateUi, bool appendLayerNumber = false, UTexture sourceTexture = null)
    {
        for (var i = 0; i < img.Length; i++)
        {
            var layerName = appendLayerNumber ? $"{name}_{i}" : name;
            AddImage(new TabImage(layerName, rnn, img[i], sourceTexture), save, updateUi);
        }
    }

    public void AddImage(string name, bool rnn, CTexture img, bool save, bool updateUi)
        => AddImage(new TabImage(name, rnn, img), save, updateUi);

    public void AddImage(string name, bool rnn, SKBitmap img, bool save, bool updateUi)
        => AddImage(new TabImage(name, rnn, img), save, updateUi);

    public void AddImage(string exportName, byte[] data, SKBitmap preview, bool save, bool updateUi)
        => AddImage(new TabImage(exportName, data, preview), save, updateUi);

    private void AddImage(TabImage image, bool save, bool updateUi)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            if (save)
                SaveImage(image, updateUi);
            if (!updateUi)
                return;

            _images.Add(image);
            SelectedImage ??= image;
            RaisePropertyChanged(nameof(Page));
            RaisePropertyChanged(nameof(HasMultipleImages));
        });
    }

    public void GoPreviousImage() => SelectedImage = _images.Previous(SelectedImage);
    public void GoNextImage() => SelectedImage = _images.Next(SelectedImage);

    public void SetDocumentText(string text, bool save, bool updateUi)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            Document ??= new TextDocument();
            Document.Text = text;
            Document.UndoStack.ClearAll();

            if (save)
                SaveProperty(updateUi);
        });
    }

    public void SaveImage() => SaveImage(SelectedImage, true);
    private void SaveImage(TabImage image, bool updateUi)
    {
        if (image is null)
            return;

        image.Encode(UserSettings.GetExportOptions());
        var path = Path.Combine(UserSettings.Default.TextureDirectory, UserSettings.Default.KeepDirectoryStructure ? Entry.Directory : "", image.ExportName).Replace('\\', '/');

        Directory.CreateDirectory(path.SubstringBeforeLast('/'));

        SaveImage(image, path, image.ExportName, updateUi);
    }

    private void SaveImage(TabImage image, string path, string fileName, bool updateUi)
    {
        SaveImage(image, path);
        SaveCheck(path, fileName, updateUi);
    }

    private void SaveImage(TabImage image, string path)
    {
        if (image.ImageBuffer is null)
            return;

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        fs.Write(image.ImageBuffer, 0, image.ImageBuffer.Length);
    }

    public void SaveProperty(bool updateUi)
    {
        var fileName = Path.ChangeExtension(Entry.Name, ".json");
        var directory = Path.Combine(UserSettings.Default.PropertiesDirectory,
            UserSettings.Default.KeepDirectoryStructure ? Entry.Directory : "", fileName).Replace('\\', '/');

        Directory.CreateDirectory(directory.SubstringBeforeLast('/'));

        Application.Current.Dispatcher.Invoke(() => File.WriteAllText(directory, Document.Text));
        SaveCheck(directory, fileName, updateUi);
    }
    public void SaveDecompiled(bool updateUi)
    {
        var fileName = Path.ChangeExtension(Entry.Name, ".cpp");
        var directory = Path.Combine(UserSettings.Default.PropertiesDirectory,
            UserSettings.Default.KeepDirectoryStructure ? Entry.Directory : "", fileName).Replace('\\', '/');

        Directory.CreateDirectory(directory.SubstringBeforeLast('/'));

        Application.Current.Dispatcher.Invoke(() => File.WriteAllText(directory, Document.Text));
        SaveCheck(directory, fileName, updateUi);
    }
    private void SaveCheck(string path, string fileName, bool updateUi)
    {
        if (File.Exists(path))
        {
            Interlocked.Increment(ref ApplicationService.ApplicationView.CUE4Parse.ExportedCount);
            Log.Information("{FileName} successfully saved", fileName);
            if (updateUi)
            {
                FLogger.Append(ELog.Information, () =>
                {
                    FLogger.Text("Successfully saved ", Constants.WHITE);
                    FLogger.Link(fileName, path, true);
                });
            }
        }
        else
        {
            Interlocked.Increment(ref ApplicationService.ApplicationView.CUE4Parse.FailedExportCount);
            Log.Error("{FileName} could not be saved", fileName);
            if (updateUi)
                FLogger.Append(ELog.Error, () => FLogger.Text($"Could not save '{fileName}'", Constants.WHITE, true));
        }
    }
}

public class TabControlViewModel : ViewModel
{
    private TabItem _selectedTab;
    public TabItem SelectedTab
    {
        get => _selectedTab;
        set => SetProperty(ref _selectedTab, value);
    }

    private AddTabCommand _addTabCommand;
    public AddTabCommand AddTabCommand => _addTabCommand ??= new AddTabCommand(this);

    private readonly ObservableCollection<TabItem> _tabItems;
    public ReadOnlyObservableCollection<TabItem> TabsItems { get; }

    public bool HasNoTabs => _tabItems.Count == 0;
    public bool CanAddTabs => _tabItems.Count < 25;

    public TabControlViewModel()
    {
        _tabItems = [];
        TabsItems = new ReadOnlyObservableCollection<TabItem>(_tabItems);
        AddTab();
    }

    public void AddTab() => AddTab("New Tab");
    public void AddTab(string title) => AddTab(new FakeGameFile(title));
    public void AddTab(GameFile entry)
    {
        if (SelectedTab?.Header == "New Tab")
        {
            SelectedTab.Entry = entry;
            return;
        }

        if (!CanAddTabs)
            return;

        Application.Current.Dispatcher.Invoke(() =>
        {
            _tabItems.Add(new TabItem(entry));
            SelectedTab = _tabItems.Last();
        });
    }

    public void AddTab(TabItem tab)
    {
        if (!CanAddTabs) return;
        Application.Current.Dispatcher.Invoke(() =>
        {
            _tabItems.Add(tab);
            SelectedTab = tab;
        });
    }

    public void RemoveTab(TabItem tab = null)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            var tabCount = _tabItems.Count;
            var tabToDelete = tab ?? SelectedTab;
            switch (tabCount)
            {
                case <= 0:
                    return;
                // select previous tab before deleting current to avoid "ScrollToZero" issue on tab delete
                case > 1:
                    SelectedTab = _tabItems.Previous(tabToDelete); // will select last if previous is -1 but who cares anyway, still better than having +1 to scroll 0
                    break;
            }

            _tabItems.Remove(tabToDelete);
            OnTabRemove?.Invoke(this, new TabEventArgs(tabToDelete));
        });
    }

    public class TabEventArgs : EventArgs
    {
        public TabItem TabToRemove { get; set; }

        public TabEventArgs(TabItem tab)
        {
            TabToRemove = tab;
        }
    }

    public event EventHandler OnTabRemove;
    public void GoLeftTab()
    {
        if (_tabItems.Count > 0)
            SelectedTab = _tabItems.Previous(SelectedTab);
    }
    public void GoRightTab()
    {
        if (_tabItems.Count > 0)
            SelectedTab = _tabItems.Next(SelectedTab);
    }

    public void RemoveOtherTabs(TabItem tab)
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            foreach (var t in _tabItems.Where(t => t != tab).ToList())
            {
                _tabItems.Remove(t);
            }
        });
    }

    public void RemoveAllTabs()
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            SelectedTab = null;
            _tabItems.Clear();
        });
    }
}
