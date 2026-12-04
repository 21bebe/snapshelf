using System.Globalization;
using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Windowing;
using Snapshelf.Layout;
using Snapshelf.Services;
using Windows.Storage;
using Windows.Graphics.Imaging;
using Windows.Storage.FileProperties;

namespace Snapshelf;

public sealed partial class MainWindow : Window
{
    private const double Pad = 28, Gap = 4, HeaderHeight = 60, BottomPad = 48, RealizeBuffer = 700;
    private static readonly double[] RowHeights = [150, 220, 310];
    private static readonly CultureInfo Ja = new("ja-JP");

    private sealed class Cell(Border root, Image image, Border frame, Border check)
    {
        public Border Root { get; } = root;
        public Image Image { get; } = image;
        public Border Frame { get; } = frame;  // accent outline when selected
        public Border Check { get; } = check;  // check mark when selected
        public PhotoItem? Item;
        public int Version;
        public SoftwareBitmapSource? Thumb; // released when the cell is recycled
    }

    private sealed class RealizedRow
    {
        public TextBlock? Header;
        public List<Cell> Cells = new();
    }

    private readonly AppSettings _settings = AppSettings.Load();
    private List<PhotoItem> _scanned = new();
    private List<PhotoItem> _items = new();
    private List<LayoutRow> _rows = new();
    private static readonly Brush PlaceholderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0x1C, 0x80, 0x80, 0x80));
    private static readonly string[] SortNames = ["日付ごと・新しい順", "日付ごと・古い順", "まとめない・新しい順", "まとめない・古い順", "名前順"];
    private double _layoutWidth = -1;
    private readonly Dictionary<int, RealizedRow> _realized = new();
    private readonly Stack<Cell> _cellPool = new();
    private readonly Stack<TextBlock> _headerPool = new();
    private readonly SemaphoreSlim _thumbGate = new(6);
    private int _scanVersion;
    private bool _hidden;

    public MainWindow()
    {
        InitializeComponent();

        StickyHeader.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) };
        ViewerChrome.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(250) };
        Toast.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(200) };

        Title = "Snapshelf";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SystemBackdrop = new MicaBackdrop();
        RestoreWindowPlacement();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidPositionChange || e.DidSizeChange || e.DidPresenterChange) RememberNormalBounds();
        };
        AppWindow.Closing += (_, _) => SaveWindowPlacement();

        Scroller.ViewChanged += (_, _) => { UpdateRealized(); UpdateSticky(); };
        Scroller.SizeChanged += (_, _) => Relayout();
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Root_KeyDown), true);
        Root.ActualThemeChanged += (_, _) => ApplyCaptionColors();
        FolderMenu.Opening += (_, _) => BuildFolderMenu();
        ApplyTheme();
        UpdateMenus();
        Root.Loaded += async (_, _) =>
        {
            ApplySizeButtons();
            await ReloadAsync();
        };
        VisibilityChanged += OnVisibilityChanged;

        InitViewer();
        InitViewerMenu();
        InitSelection();
    }

    // ---------- Window position (remembered between launches) ----------

    private Windows.Graphics.RectInt32? _normalBounds;

    private OverlappedPresenter? Presenter => AppWindow.Presenter as OverlappedPresenter;

    private void RestoreWindowPlacement()
    {
        var saved = _settings.Window;
        if (saved != null && saved.Width >= 400 && saved.Height >= 300)
        {
            var rect = new Windows.Graphics.RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
            // Only restore if the title bar area is still on a connected monitor
            // (the sub monitor might be unplugged now).
            var titleArea = new Windows.Graphics.RectInt32(saved.X + 40, saved.Y, Math.Max(1, saved.Width - 80), 40);
            if (DisplayArea.GetFromRect(titleArea, DisplayAreaFallback.None) != null)
            {
                AppWindow.MoveAndResize(rect);
                _normalBounds = rect;
                if (saved.Maximized) Presenter?.Maximize();
                return;
            }
        }
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1360, 880));
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
        AppWindow.Move(new Windows.Graphics.PointInt32(
            area.WorkArea.X + (area.WorkArea.Width - 1360) / 2,
            area.WorkArea.Y + (area.WorkArea.Height - 880) / 2));
    }

    // Keep the size/position the window had when it was last neither maximized nor minimized,
    // so a maximized window comes back maximized on the same monitor and un-maximizes to the right place.
    private void RememberNormalBounds()
    {
        if (Presenter?.State == OverlappedPresenterState.Restored)
            _normalBounds = new Windows.Graphics.RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
    }

    private void SaveWindowPlacement()
    {
        RememberNormalBounds();
        var state = Presenter?.State;
        var b = _normalBounds ?? new Windows.Graphics.RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        bool maximized = state == OverlappedPresenterState.Maximized;
        if (maximized)
        {
            // Make sure the restored rect is on the monitor the window is maximized on.
            var here = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
            var there = DisplayArea.GetFromRect(b, DisplayAreaFallback.Nearest);
            if (here.DisplayId.Value != there.DisplayId.Value)
            {
                int w = Math.Min(b.Width, here.WorkArea.Width), h = Math.Min(b.Height, here.WorkArea.Height);
                b = new Windows.Graphics.RectInt32(here.WorkArea.X + (here.WorkArea.Width - w) / 2,
                    here.WorkArea.Y + (here.WorkArea.Height - h) / 2, w, h);
            }
        }
        _settings.Window = new AppSettings.WindowPlacement { X = b.X, Y = b.Y, Width = b.Width, Height = b.Height, Maximized = maximized };
        _settings.Save();
    }

    // ---------- Loading ----------

    private async Task ReloadAsync(bool keepScroll = false)
    {
        int version = ++_scanVersion;
        LoadingRing.IsActive = true;
        EmptyState.Visibility = Visibility.Collapsed;

        var items = await PhotoLibrary.ScanAsync(_settings.Folders.ToList());
        if (version != _scanVersion) return;

        _scanned = items;
        LoadingRing.IsActive = false;
        // A folder that was removed or is now empty falls back to "all photos".
        if (_settings.SelectedFolder.Length > 0 && !_scanned.Any(i => InFolder(i, _settings.SelectedFolder)))
            _settings.SelectedFolder = "";
        ApplyFolderFilter(keepScroll);
    }

    // ---------- Folder switching ----------

    private static bool InFolder(PhotoItem item, string folder) =>
        item.Path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static string FolderName(string folder) =>
        Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } n ? n : folder;

    private void ApplyFolderFilter(bool keepScroll = false)
    {
        string selected = _settings.SelectedFolder;
        var visible = selected.Length == 0 ? _scanned : _scanned.Where(i => InFolder(i, selected)).ToList();
        _items = PhotoLibrary.Order(visible, _settings.Sort);
        // Keep only selected photos that are still shown (paths may have changed after a rescan).
        var shown = _items.ToDictionary(i => i.Path, StringComparer.OrdinalIgnoreCase);
        var keep = _selected.Select(s => shown.GetValueOrDefault(s.Path)).OfType<PhotoItem>().ToList();
        _selected.Clear();
        _selected.UnionWith(keep);
        if (_anchor != null) _anchor = shown.GetValueOrDefault(_anchor.Path);
        UpdateSelectionBar();
        TitleText.Text = selected.Length == 0 ? "写真" : FolderName(selected);
        CountText.Text = _items.Count == 0 ? "" : $"{_items.Count:N0} 枚";
        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Relayout(force: true);
        if (!keepScroll) Scroller.ChangeView(null, 0, null, true);
    }

    // Rebuilt each time the menu opens. Never rebuild it from an item's Click:
    // removing the item that is being clicked crashes WinUI.
    private void BuildFolderMenu()
    {
        FolderMenu.Items.Clear();
        FolderMenu.Items.Add(FolderMenuItem("すべての写真", "", _scanned.Count, ""));

        foreach (var root in _settings.Folders)
        {
            var rootItems = _scanned.Where(i => InFolder(i, root)).ToList();
            FolderMenu.Items.Add(new MenuFlyoutSeparator());
            FolderMenu.Items.Add(FolderMenuItem(FolderName(root), root, rootItems.Count, ""));

            // Direct subfolders that contain photos (at any depth below them).
            string prefix = root.TrimEnd('\\') + "\\";
            var subs = rootItems
                .Select(i => i.Path[prefix.Length..])
                .Where(rel => rel.Contains('\\'))
                .GroupBy(rel => rel[..rel.IndexOf('\\')], StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);
            foreach (var g in subs)
                FolderMenu.Items.Add(FolderMenuItem("　" + g.Key, prefix + g.Key, g.Count(), ""));
        }
    }

    private RadioMenuFlyoutItem FolderMenuItem(string text, string folder, int count, string glyph)
    {
        var item = new RadioMenuFlyoutItem
        {
            Text = text,
            Tag = folder,
            GroupName = "folder",
            Icon = new FontIcon { Glyph = glyph },
            KeyboardAcceleratorTextOverride = $"{count:N0}", // shows the count on the right
            IsChecked = string.Equals(folder, _settings.SelectedFolder, StringComparison.OrdinalIgnoreCase),
        };
        item.Click += (_, _) =>
        {
            if (string.Equals(folder, _settings.SelectedFolder, StringComparison.OrdinalIgnoreCase)) return;
            _settings.SelectedFolder = folder;
            _settings.Save();
            ApplyFolderFilter();
        };
        return item;
    }

    private static string FormatDay(DateTime day)
    {
        var today = DateTime.Today;
        if (day == today) return "今日";
        if (day == today.AddDays(-1)) return "昨日";
        return day.Year == today.Year
            ? day.ToString("M月d日 dddd", Ja)
            : day.ToString("yyyy年M月d日 dddd", Ja);
    }

    // ---------- Layout and virtualization ----------

    private void Relayout(bool force = false)
    {
        double width = Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : Scroller.ActualWidth;
        if (width <= 0) return;
        if (!force && Math.Abs(width - _layoutWidth) < 0.5) return;
        _layoutWidth = width;

        RecycleAll();
        _rows = JustifiedLayout.Build(_items, Math.Max(120, width - Pad * 2), RowHeights[_settings.ThumbSize],
            Gap, HeaderHeight, groupByDay: _settings.Sort <= 1, FormatDay, out double total);
        Surface.Width = width;
        // At least the visible height, so dragging a selection box works below the last row too.
        Surface.Height = Math.Max(total + BottomPad, Scroller.ViewportHeight);
        UpdateRealized();
        UpdateSticky();
    }

    private int FirstRowEndingBelow(double y)
    {
        int lo = 0, hi = _rows.Count - 1, ans = _rows.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_rows[mid].Top + _rows[mid].Height >= y) { ans = mid; hi = mid - 1; }
            else lo = mid + 1;
        }
        return ans;
    }

    private void UpdateRealized()
    {
        if (_hidden || _rows.Count == 0) return;
        double top = Scroller.VerticalOffset - RealizeBuffer;
        double bottom = Scroller.VerticalOffset + Scroller.ViewportHeight + RealizeBuffer;
        int first = FirstRowEndingBelow(top);
        int last = first;
        while (last + 1 < _rows.Count && _rows[last + 1].Top <= bottom) last++;

        foreach (var key in _realized.Keys.Where(k => k < first || k > last).ToList()) RecycleRow(key);
        for (int i = first; i <= last; i++)
            if (!_realized.ContainsKey(i)) RealizeRow(i);
    }

    private void RealizeRow(int index)
    {
        var row = _rows[index];
        var realized = new RealizedRow();
        if (row is HeaderRow header)
        {
            var tb = _headerPool.Count > 0 ? _headerPool.Pop() : CreateHeader();
            tb.Text = header.Text;
            Canvas.SetLeft(tb, Pad);
            Canvas.SetTop(tb, header.Top + 22);
            tb.Visibility = Visibility.Visible;
            realized.Header = tb;
        }
        else if (row is PhotoRow photos)
        {
            for (int k = 0; k < photos.Items.Length; k++)
            {
                var cell = _cellPool.Count > 0 ? _cellPool.Pop() : CreateCell();
                double w = photos.Widths[k], h = photos.Height;
                cell.Item = photos.Items[k];
                int version = ++cell.Version;
                cell.Root.Width = w;
                cell.Root.Height = h;
                cell.Root.CenterPoint = new Vector3((float)(w / 2), (float)(h / 2), 0);
                cell.Root.Scale = Vector3.One;
                Canvas.SetLeft(cell.Root, Pad + photos.Xs[k]);
                Canvas.SetTop(cell.Root, photos.Top);
                Canvas.SetZIndex(cell.Root, 0);
                ApplySelectionVisual(cell);
                cell.Root.Visibility = Visibility.Visible;
                realized.Cells.Add(cell);
                _ = LoadThumbnailAsync(cell, cell.Item, version, w, h);
            }
        }
        _realized[index] = realized;
    }

    private void RecycleRow(int index)
    {
        var realized = _realized[index];
        _realized.Remove(index);
        if (realized.Header is { } tb)
        {
            tb.Visibility = Visibility.Collapsed;
            _headerPool.Push(tb);
        }
        foreach (var cell in realized.Cells)
        {
            cell.Version++;
            cell.Item = null;
            ReleaseThumb(cell);
            cell.Image.Opacity = 0;
            cell.Root.Visibility = Visibility.Collapsed;
            _cellPool.Push(cell);
        }
    }

    private void RecycleAll()
    {
        foreach (var key in _realized.Keys.ToList()) RecycleRow(key);
    }

    private TextBlock CreateHeader()
    {
        var tb = new TextBlock { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        Surface.Children.Add(tb);
        return tb;
    }

    private Cell CreateCell()
    {
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(220) },
        };
        var frame = new Border
        {
            BorderThickness = new Thickness(3),
            CornerRadius = new CornerRadius(6),
            BorderBrush = AccentBrush,
            Background = AccentTintBrush,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        var check = new Border
        {
            Width = 24,
            Height = 24,
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(12),
            Background = AccentBrush,
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.White),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
            Child = new FontIcon { Glyph = "", FontSize = 12, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) },
        };
        var content = new Grid();
        content.Children.Add(image);
        content.Children.Add(frame);
        content.Children.Add(check);
        var root = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = PlaceholderBrush,
            Child = content,
            CanDrag = true,
            ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(140) },
        };
        var cell = new Cell(root, image, frame, check);
        root.DragStarting += (_, e) => Cell_DragStarting(cell, e);
        root.PointerEntered += (_, _) =>
        {
            Canvas.SetZIndex(root, 1);
            root.Scale = new Vector3(1.025f, 1.025f, 1);
        };
        root.PointerExited += (_, _) =>
        {
            Canvas.SetZIndex(root, 0);
            root.Scale = Vector3.One;
        };
        root.Tapped += (_, _) => Cell_Tapped(cell);
        root.RightTapped += (_, e) =>
        {
            if (cell.Item is { } item)
            {
                if (_selected.Count > 1 && _selected.Contains(item))
                {
                    ShowSelectionMenu(root, e.GetPosition(root));
                }
                else
                {
                    if (!_selected.Contains(item)) ClearSelection();
                    ShowGalleryMenu(root, e.GetPosition(root), item);
                }
            }
            e.Handled = true;
        };
        Surface.Children.Add(root);
        return cell;
    }

    // Thumbnails are decoded with BitmapDecoder into a SoftwareBitmapSource.
    // (BitmapImage.SetSourceAsync crashed WinUI with 0xc000027b when many decodes were
    // started and abandoned during fast wheel scrolling.)
    // File access and decoding run on a background thread. Calling the Windows storage APIs
    // from the UI thread made COM pump messages inside XAML's frame processing, and WinUI
    // fail-fasted (0xc000027b) during fast scrolling.
    private async Task LoadThumbnailAsync(Cell cell, PhotoItem item, int version, double w, double h)
    {
        await _thumbGate.WaitAsync();
        try
        {
            if (cell.Version != version) return;
            double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
            int pxW = (int)Math.Ceiling(w * scale), pxH = (int)Math.Ceiling(h * scale);
            bool Stale() => Volatile.Read(ref cell.Version) != version;

            var bitmap = await Task.Run(() => DecodeThumbnailAsync(item.Path, pxW, pxH, Stale));
            if (bitmap == null) return;
            using (bitmap)
            {
                if (cell.Version != version) return;
                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(bitmap);
                if (cell.Version != version)
                {
                    source.Dispose();
                    return;
                }
                ReleaseThumb(cell);
                cell.Thumb = source;
                cell.Image.Source = source;
                cell.Image.Opacity = 1;
            }
        }
        catch
        {
            // Unreadable file: leave the placeholder.
        }
        finally
        {
            _thumbGate.Release();
        }
    }

    /// <summary>Runs off the UI thread. Returns null if the cell was reused meanwhile or the file is unreadable.</summary>
    private static async Task<SoftwareBitmap?> DecodeThumbnailAsync(string path, int pxW, int pxH, Func<bool> stale)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            if (stale()) return null;
            try
            {
                using var thumb = await file.GetThumbnailAsync(ThumbnailMode.SingleItem,
                    (uint)Math.Max(pxW, pxH), ThumbnailOptions.ResizeThumbnail);
                if (stale()) return null;
                return await DecodeToFillAsync(thumb, pxW, pxH);
            }
            catch
            {
                if (stale()) return null;
                using var stream = await file.OpenReadAsync();
                return await DecodeToFillAsync(stream, pxW, pxH);
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Decodes just big enough to cover w × h pixels (never enlarges).</summary>
    private static async Task<SoftwareBitmap> DecodeToFillAsync(Windows.Storage.Streams.IRandomAccessStream stream, int w, int h)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double srcW = decoder.OrientedPixelWidth, srcH = decoder.OrientedPixelHeight;
        double s = Math.Min(1.0, Math.Max(w / srcW, h / srcH));
        // The transform scales before the EXIF rotation, so swap the sides for rotated photos.
        bool swapped = decoder.OrientedPixelWidth != decoder.PixelWidth;
        uint outW = (uint)Math.Max(1, Math.Round(srcW * s)), outH = (uint)Math.Max(1, Math.Round(srcH * s));
        var transform = new BitmapTransform
        {
            ScaledWidth = swapped ? outH : outW,
            ScaledHeight = swapped ? outW : outH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
    }

    private void ReleaseThumb(Cell cell)
    {
        cell.Image.Source = null;
        if (cell.Thumb is { } old && !ReferenceEquals(FlyImage.Source, old)) old.Dispose();
        cell.Thumb = null;
    }

    private void UpdateSticky()
    {
        if (_rows.Count == 0)
        {
            StickyHeader.Opacity = 0;
            return;
        }
        double y = Scroller.VerticalOffset;
        var row = _rows[FirstRowEndingBelow(y + 1)];
        if (row.HeaderIndex < 0)
        {
            StickyHeader.Opacity = 0;
            return;
        }
        var header = (HeaderRow)_rows[row.HeaderIndex];
        StickyText.Text = header.Text;
        StickyHeader.Opacity = y > header.Top + HeaderHeight - 10 ? 1 : 0;
    }

    private Cell? FindCell(PhotoItem item)
    {
        foreach (var r in _realized.Values)
            foreach (var c in r.Cells)
                if (ReferenceEquals(c.Item, item)) return c;
        return null;
    }

    private (int rowIndex, PhotoRow row)? FindRow(PhotoItem item)
    {
        for (int i = 0; i < _rows.Count; i++)
            if (_rows[i] is PhotoRow p && Array.IndexOf(p.Items, item) >= 0) return (i, p);
        return null;
    }

    // ---------- Memory: release thumbnails while minimized ----------

    private void OnVisibilityChanged(object sender, WindowVisibilityChangedEventArgs args)
    {
        _hidden = !args.Visible;
        if (_hidden)
        {
            RecycleAll();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        else
        {
            UpdateRealized();
        }
    }

    // ---------- Thumbnail size ----------

    private void Size_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton b && int.TryParse(b.Tag?.ToString(), out int size))
        {
            _settings.ThumbSize = size;
            _settings.Save();
            ApplySizeButtons();
            Relayout(force: true);
        }
    }

    private void ApplySizeButtons()
    {
        SizeS.IsChecked = _settings.ThumbSize == 0;
        SizeM.IsChecked = _settings.ThumbSize == 1;
        SizeL.IsChecked = _settings.ThumbSize == 2;
    }

    // ---------- Sort order and theme ----------

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && int.TryParse(el.Tag?.ToString(), out int sort) && sort != _settings.Sort)
        {
            _settings.Sort = sort;
            _settings.Save();
            UpdateMenus();
            ApplyFolderFilter();
        }
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement el && int.TryParse(el.Tag?.ToString(), out int theme))
        {
            _settings.Theme = theme;
            _settings.Save();
            UpdateMenus();
            ApplyTheme();
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = _settings.Theme switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        ApplyCaptionColors();
    }

    private void UpdateMenus()
    {
        SortText.Text = SortNames[_settings.Sort];
        foreach (var item in SortMenu.Items.OfType<RadioMenuFlyoutItem>())
            item.IsChecked = item.Tag?.ToString() == _settings.Sort.ToString();
        foreach (var item in ThemeMenu.Items.OfType<RadioMenuFlyoutItem>())
            item.IsChecked = item.Tag?.ToString() == _settings.Theme.ToString();
    }

    // ---------- Folders ----------

    private void FolderFlyout_Opening(object? sender, object e) => RenderFolderList();

    private void RenderFolderList()
    {
        FolderList.Children.Clear();
        if (_settings.Folders.Count == 0)
        {
            FolderList.Children.Add(new TextBlock
            {
                Text = "フォルダーがありません",
                Opacity = 0.6,
            });
        }
        foreach (var folder in _settings.Folders.ToList())
        {
            var grid = new Grid
            {
                Padding = new Thickness(10, 6, 4, 6),
                CornerRadius = new CornerRadius(6),
                Background = PlaceholderBrush,
                ColumnSpacing = 10,
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var icon = new FontIcon { Glyph = "", FontSize = 16, VerticalAlignment = VerticalAlignment.Center };
            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } n ? n : folder, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            text.Children.Add(new TextBlock
            {
                Text = folder,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Opacity = 0.7,
            });
            var remove = new Button
            {
                Content = new FontIcon { Glyph = "", FontSize = 12 },
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8),
            };
            ToolTipService.SetToolTip(remove, "一覧から外す（ファイルは消えません）");
            remove.Click += async (_, _) =>
            {
                _settings.Folders.Remove(folder);
                _settings.Save();
                RenderFolderList();
                await ReloadAsync();
            };

            Grid.SetColumn(text, 1);
            Grid.SetColumn(remove, 2);
            grid.Children.Add(icon);
            grid.Children.Add(text);
            grid.Children.Add(remove);
            FolderList.Children.Add(grid);
        }
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;
        if (_settings.Folders.Any(f => string.Equals(f, folder.Path, StringComparison.OrdinalIgnoreCase))) return;
        _settings.Folders.Add(folder.Path);
        _settings.SelectedFolder = folder.Path; // show the folder that was just added
        _settings.Save();
        RenderFolderList();
        await ReloadAsync();
    }
}
