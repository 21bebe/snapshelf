using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Snapshelf.Layout;
using Snapshelf.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Snapshelf;

/// <summary>
/// Selecting several photos (drag a box from empty space, Ctrl/Shift + click, Ctrl+A,
/// or select mode, where a box can start on a photo too)
/// and doing things with them: copy, move, delete, drag out.
/// </summary>
public sealed partial class MainWindow
{
    private static readonly Color Accent = (Color)Application.Current.Resources["SystemAccentColor"];
    private static readonly Brush AccentBrush = new SolidColorBrush(Accent);
    private static readonly Brush AccentTintBrush = new SolidColorBrush(Color.FromArgb(0x40, Accent.R, Accent.G, Accent.B));

    private readonly HashSet<PhotoItem> _selected = new();
    private PhotoItem? _anchor; // start point for Shift + click

    private static readonly Brush HollowCheckBrush = new SolidColorBrush(Color.FromArgb(0x59, 0, 0, 0));

    private bool _selectMode;
    private bool _boxSelecting, _boxMoved;
    private UIElement? _boxCapture;
    private PhotoItem? _pressItem; // photo under the pointer when a select-mode press started
    private Point _boxStart, _pointerInScroller;
    private HashSet<PhotoItem> _boxBase = new();
    private Rectangle? _box;
    private readonly DispatcherTimer _autoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private MenuFlyout? _selectionMenu;

    private void InitSelection()
    {
        // The box can start in the gallery or in the empty part of the header above it.
        foreach (var el in new UIElement[] { Surface, HeaderBar })
        {
            el.PointerPressed += BoxArea_PointerPressed;
            el.PointerMoved += BoxArea_PointerMoved;
            el.PointerReleased += (_, e) => EndBoxSelect(e.Pointer);
            el.PointerCaptureLost += (_, _) => EndBoxSelect(null);
        }
        // While dragging a box, the wheel scrolls the gallery and the box follows.
        foreach (var el in new UIElement[] { Surface, HeaderBar })
            el.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(BoxArea_PointerWheelChanged), true);
        Scroller.ViewChanged += (_, _) =>
        {
            if (_boxSelecting) UpdateBox();
        };
        _autoScrollTimer.Tick += (_, _) => AutoScroll();
    }

    // ---------- Clicking ----------

    private void Cell_Tapped(Cell cell)
    {
        // In select mode clicks are handled by the box logic (a press there may become a box).
        if (_selectMode || cell.Item is not { } item) return;
        ClickItem(item, cell);
    }

    private void ClickItem(PhotoItem item, Cell? cell)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);

        if (shift && _anchor != null)
        {
            int a = _items.IndexOf(_anchor), b = _items.IndexOf(item);
            if (a >= 0 && b >= 0)
            {
                if (!ctrl) _selected.Clear();
                for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) _selected.Add(_items[i]);
                SelectionChanged();
                return;
            }
        }
        if (ctrl || shift || _selected.Count > 0 || _selectMode)
        {
            if (!_selected.Remove(item)) _selected.Add(item);
            _anchor = item;
            SelectionChanged();
            return;
        }
        OpenViewer(item, cell);
    }

    private void SelectAll()
    {
        _selected.UnionWith(_items);
        SelectionChanged();
    }

    private void SelectMode_Click(object sender, RoutedEventArgs e) => SetSelectMode(SelectModeButton.IsChecked == true);

    private void SetSelectMode(bool on)
    {
        _selectMode = on;
        SelectModeButton.IsChecked = on;
        if (!on) _selected.Clear();
        _anchor = null;
        SelectionChanged();
    }

    private void ClearSelection()
    {
        if (_selected.Count == 0) return;
        _selected.Clear();
        _anchor = null;
        SelectionChanged();
    }

    private List<PhotoItem> SelectedInOrder() => _items.Where(_selected.Contains).ToList();

    private void SelectionChanged()
    {
        foreach (var row in _realized.Values)
            foreach (var cell in row.Cells)
                ApplySelectionVisual(cell);
        UpdateSelectionBar();
    }

    private void ApplySelectionVisual(Cell cell)
    {
        bool on = cell.Item != null && _selected.Contains(cell.Item);
        var v = on ? Visibility.Visible : Visibility.Collapsed;
        if (cell.Frame.Visibility != v) cell.Frame.Visibility = v;
        // In select mode every photo shows a circle; selected ones are filled with a check.
        var cv = on || _selectMode ? Visibility.Visible : Visibility.Collapsed;
        if (cell.Check.Visibility != cv) cell.Check.Visibility = cv;
        cell.Check.Background = on ? AccentBrush : HollowCheckBrush;
        cell.Check.Child.Visibility = v;
        // In select mode a press on a photo starts a box instead of dragging the photo out.
        if (cell.Root.CanDrag == _selectMode) cell.Root.CanDrag = !_selectMode;
    }

    private void UpdateSelectionBar()
    {
        SelectionBar.Visibility = _selected.Count > 0 || _selectMode ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = _selected.Count > 0 || !_selectMode ? $"{_selected.Count:N0} 枚を選択中" : "写真を選んでください";
        SelCopyButton.IsEnabled = SelMoveButton.IsEnabled = SelDeleteButton.IsEnabled = _selected.Count > 0;
    }

    // ---------- Box (rubber band) selection ----------

    private void BoxArea_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_boxSelecting || sender is not UIElement area) return;
        var point = e.GetCurrentPoint(Surface); // gallery coordinates, even when pressed in the header
        if (!point.Properties.IsLeftButtonPressed) return;

        // Normally only from empty space; in select mode also on top of a photo.
        bool onEmpty = ReferenceEquals(e.OriginalSource, area) || area == HeaderBar && e.OriginalSource is TextBlock;
        _pressItem = null;
        if (!onEmpty)
        {
            if (!_selectMode || area != Surface) return;
            _pressItem = ItemsInRect(new Rect(point.Position, point.Position)).FirstOrDefault();
            if (_pressItem == null) return;
        }

        bool add = _selectMode || IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift);
        if (!add) ClearSelection();
        _boxBase = new HashSet<PhotoItem>(_selected);
        _boxStart = point.Position;
        _pointerInScroller = e.GetCurrentPoint(Scroller).Position;
        _boxSelecting = true;
        _boxMoved = false;
        _boxCapture = area;
        area.CapturePointer(e.Pointer);
        if (_pressItem != null && FindCell(_pressItem) is { } pressed)
        {
            // The pointer now belongs to the gallery, so the photo never hears that it left: undo its hover look.
            pressed.Root.Scale = System.Numerics.Vector3.One;
            Canvas.SetZIndex(pressed.Root, 0);
        }
        _autoScrollTimer.Start();
        e.Handled = true;
    }

    private void BoxArea_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!_boxSelecting) return;
        var pt = e.GetCurrentPoint(Scroller);
        _pointerInScroller = pt.Position;
        double target = Math.Clamp(Scroller.VerticalOffset - pt.Properties.MouseWheelDelta * 1.2, 0, Scroller.ScrollableHeight);
        Scroller.ChangeView(null, target, null, true);
        e.Handled = true;
    }

    private void BoxArea_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_boxSelecting) return;
        _pointerInScroller = e.GetCurrentPoint(Scroller).Position;
        UpdateBox();
    }

    private void UpdateBox()
    {
        var p = new Point(_pointerInScroller.X, _pointerInScroller.Y + Scroller.VerticalOffset);
        if (!_boxMoved && Math.Abs(p.X - _boxStart.X) < 4 && Math.Abs(p.Y - _boxStart.Y) < 4) return;
        _boxMoved = true;

        double x = Math.Min(p.X, _boxStart.X), y = Math.Min(p.Y, _boxStart.Y);
        double w = Math.Abs(p.X - _boxStart.X), h = Math.Abs(p.Y - _boxStart.Y);
        if (_box == null)
        {
            _box = new Rectangle
            {
                Fill = new SolidColorBrush(Color.FromArgb(0x33, Accent.R, Accent.G, Accent.B)),
                Stroke = AccentBrush,
                StrokeThickness = 1,
                RadiusX = 3,
                RadiusY = 3,
                IsHitTestVisible = false,
            };
            Canvas.SetZIndex(_box, 100);
            Surface.Children.Add(_box);
        }
        _box.Visibility = Visibility.Visible;
        Canvas.SetLeft(_box, x);
        Canvas.SetTop(_box, y);
        _box.Width = w;
        _box.Height = h;

        _selected.Clear();
        _selected.UnionWith(_boxBase);
        _selected.UnionWith(ItemsInRect(new Rect(x, y, w, h)));
        SelectionChanged();
    }

    /// <summary>Uses the layout (not the on-screen cells), so photos scrolled out of view are selected too.</summary>
    private IEnumerable<PhotoItem> ItemsInRect(Rect r)
    {
        if (_rows.Count == 0) yield break;
        for (int i = FirstRowEndingBelow(r.Top); i < _rows.Count && _rows[i].Top <= r.Bottom; i++)
        {
            if (_rows[i] is not PhotoRow row) continue;
            if (row.Top + row.Height < r.Top) continue;
            for (int k = 0; k < row.Items.Length; k++)
            {
                double left = Pad + row.Xs[k], right = left + row.Widths[k];
                if (right >= r.Left && left <= r.Right) yield return row.Items[k];
            }
        }
    }

    // Scroll while the pointer is held near the top or bottom edge.
    private void AutoScroll()
    {
        if (!_boxSelecting) return;
        const double edge = 48;
        double y = _pointerInScroller.Y, h = Scroller.ViewportHeight, delta = 0;
        if (y < edge) delta = -(edge - y) * 0.6;
        else if (y > h - edge) delta = (y - (h - edge)) * 0.6;
        if (delta == 0) return;
        Scroller.ChangeView(null, Math.Clamp(Scroller.VerticalOffset + delta, 0, Scroller.ScrollableHeight), null, true);
        UpdateBox();
    }

    private void EndBoxSelect(Pointer? pointer)
    {
        if (!_boxSelecting) return;
        _boxSelecting = false;
        _autoScrollTimer.Stop();
        if (pointer != null) _boxCapture?.ReleasePointerCapture(pointer);
        _boxCapture = null;
        if (_box != null) _box.Visibility = Visibility.Collapsed;
        var clicked = _pressItem;
        _pressItem = null;
        // A select-mode press on a photo that did not move is a click: toggle it (Shift = range).
        if (!_boxMoved && clicked != null && pointer != null)
        {
            ClickItem(clicked, FindCell(clicked));
            return;
        }
        if (_boxMoved) _anchor = null;
    }

    // ---------- Keys in the gallery ----------

    private void Gallery_KeyDown(KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.Escape when _selected.Count > 0 || _selectMode:
                if (_selectMode) SetSelectMode(false);
                else ClearSelection();
                e.Handled = true;
                break;
            case VirtualKey.A when ctrl:
                SelectAll();
                e.Handled = true;
                break;
            case VirtualKey.Delete when _selected.Count > 0:
                _ = DeleteManyAsync(SelectedInOrder());
                e.Handled = true;
                break;
            case VirtualKey.C when ctrl && _selected.Count > 0:
                CopyFiles(SelectedInOrder());
                e.Handled = true;
                break;
        }
    }

    // ---------- Selection bar and menu ----------

    private void SelCopy_Click(object sender, RoutedEventArgs e) => CopyFiles(SelectedInOrder());
    private void SelMove_Click(object sender, RoutedEventArgs e) => _ = MoveAsync(SelectedInOrder());
    private void SelDelete_Click(object sender, RoutedEventArgs e) => _ = DeleteManyAsync(SelectedInOrder());
    private void SelClear_Click(object sender, RoutedEventArgs e)
    {
        if (_selectMode) SetSelectMode(false);
        else ClearSelection();
    }

    private void ShowSelectionMenu(FrameworkElement target, Point position)
    {
        if (_selectionMenu == null)
        {
            _selectionMenu = new MenuFlyout();
            _selectionMenu.Items.Add(MenuItem("まとめてコピー", "", "Ctrl+C", () => CopyFiles(SelectedInOrder())));
            _selectionMenu.Items.Add(MenuItem("別のフォルダーに移動…", "", null, () => _ = MoveAsync(SelectedInOrder())));
            _selectionMenu.Items.Add(new MenuFlyoutSeparator());
            _selectionMenu.Items.Add(MenuItem("まとめてごみ箱に移動", "", "Delete", () => _ = DeleteManyAsync(SelectedInOrder())));
            _selectionMenu.Items.Add(new MenuFlyoutSeparator());
            _selectionMenu.Items.Add(MenuItem("選択を解除", "", "Esc", ClearSelection));
        }
        _selectionMenu.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    // ---------- Actions on several photos ----------

    private async void CopyFiles(List<PhotoItem> items)
    {
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            CopyImage(items[0]);
            return;
        }
        try
        {
            var files = new List<IStorageItem>();
            foreach (var item in items) files.Add(await StorageFile.GetFileFromPathAsync(item.Path));
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetStorageItems(files);
            Clipboard.SetContent(data);
            Clipboard.Flush();
            ShowToast($"{items.Count:N0} 枚をコピーしました");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast("コピーできませんでした");
        }
    }

    private async Task DeleteManyAsync(List<PhotoItem> items)
    {
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            await DeleteAsync(items[0]);
            return;
        }
        if (!await ConfirmDeleteAsync($"{items.Count:N0} 枚の写真をごみ箱に移動しますか？")) return;

        int done = 0;
        await Task.Run(() =>
        {
            foreach (var item in items)
            {
                try
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(item.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                    done++;
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    App.Log(ex);
                }
            }
        });

        _scanned.RemoveAll(i => !File.Exists(i.Path));
        ClearSelection();
        ApplyFolderFilter(keepScroll: true);
        ShowToast(done == items.Count ? $"{done:N0} 枚をごみ箱に移動しました" : $"{done:N0} / {items.Count:N0} 枚をごみ箱に移動しました");
    }

    private async Task MoveAsync(List<PhotoItem> items)
    {
        if (items.Count == 0) return;
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;
        string dest = folder.Path;

        int moved = 0;
        await Task.Run(() =>
        {
            foreach (var item in items)
            {
                try
                {
                    if (string.Equals(System.IO.Path.GetDirectoryName(item.Path), dest.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;
                    File.Move(item.Path, UniquePath(System.IO.Path.Combine(dest, item.Name)));
                    moved++;
                }
                catch (Exception ex)
                {
                    App.Log(ex);
                }
            }
        });

        ClearSelection();
        await ReloadAsync(keepScroll: true);
        ShowToast(moved == items.Count
            ? $"{moved:N0} 枚を「{folder.Name}」に移動しました"
            : $"{moved:N0} / {items.Count:N0} 枚を「{folder.Name}」に移動しました");
    }

    // "a.png" -> "a (2).png" when the name is already taken.
    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = System.IO.Path.GetDirectoryName(path)!, name = System.IO.Path.GetFileNameWithoutExtension(path), ext = System.IO.Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            string candidate = System.IO.Path.Combine(dir, $"{name} ({n}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }

    // ---------- Drag photos out to Explorer, Discord, … ----------

    private async void Cell_DragStarting(Cell cell, DragStartingEventArgs e)
    {
        if (cell.Item is not { } item)
        {
            e.Cancel = true;
            return;
        }
        var items = _selected.Contains(item) ? SelectedInOrder() : new List<PhotoItem> { item };
        var deferral = e.GetDeferral();
        try
        {
            var files = new List<IStorageItem>();
            foreach (var i in items) files.Add(await StorageFile.GetFileFromPathAsync(i.Path));
            e.Data.SetStorageItems(files);
            e.Data.RequestedOperation = DataPackageOperation.Copy;
            e.AllowedOperations = DataPackageOperation.Copy;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            e.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
        cell.Root.Scale = System.Numerics.Vector3.One;
    }
}
