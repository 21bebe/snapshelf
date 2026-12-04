using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Snapshelf.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Snapshelf;

/// <summary>Things you can do to one photo: copy, show in Explorer, open with, properties, delete.</summary>
public sealed partial class MainWindow
{
    private MenuFlyout? _galleryMenu;
    private PhotoItem? _menuItem;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(1.8) };

    // ---------- Menus ----------

    private void ShowGalleryMenu(FrameworkElement target, Point position, PhotoItem item)
    {
        _menuItem = item;
        _galleryMenu ??= CreateItemMenu(forViewer: false);
        _galleryMenu.ShowAt(target, new FlyoutShowOptions { Position = position });
    }

    /// <summary>The "…" menu in the single photo view.</summary>
    private void InitViewerMenu()
    {
        var menu = CreateItemMenu(forViewer: true);
        menu.Opening += (_, _) => _menuItem = _viewItem;
        ViewerMoreButton.Flyout = menu;
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            Toast.Opacity = 0;
        };
    }

    private MenuFlyout CreateItemMenu(bool forViewer)
    {
        var menu = new MenuFlyout();
        if (!forViewer)
        {
            menu.Items.Add(MenuItem("開く", "", null, () =>
            {
                if (_menuItem is { } item) OpenViewer(item, FindCell(item));
            }));
        }
        menu.Items.Add(MenuItem("画像をコピー", "", forViewer ? "Ctrl+C" : null, () => CopyImage(_menuItem)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("ファイルの場所を開く", "", null, () => ShowInExplorer(_menuItem)));
        menu.Items.Add(MenuItem("プログラムから開く", "", null, () => OpenWith(_menuItem)));
        menu.Items.Add(MenuItem("プロパティ（詳細）", "", forViewer ? "Alt+Enter" : null, () => ShowProperties(_menuItem)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("ごみ箱に移動", "", forViewer ? "Delete" : null, () => _ = DeleteAsync(_menuItem)));
        return menu;
    }

    private static MenuFlyoutItem MenuItem(string text, string glyph, string? keys, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        if (keys != null) item.KeyboardAcceleratorTextOverride = keys;
        item.Click += (_, _) => action();
        return item;
    }

    // ---------- Actions ----------

    private async void CopyImage(PhotoItem? item)
    {
        if (item == null) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(item.Path);
            var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            data.SetBitmap(RandomAccessStreamReference.CreateFromFile(file)); // paste as an image (Discord, Paint …)
            data.SetStorageItems(new IStorageItem[] { file });                 // paste as a file (Explorer)
            Clipboard.SetContent(data);
            Clipboard.Flush(); // keep it on the clipboard after the app closes
            ShowToast("コピーしました");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast("コピーできませんでした");
        }
    }

    private static void ShowInExplorer(PhotoItem? item)
    {
        if (item == null) return;
        System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{item.Path}\"");
    }

    private void OpenWith(PhotoItem? item)
    {
        if (item == null) return;
        var info = new OpenAsInfo { File = item.Path, Flags = OaifAllowRegistration | OaifExec };
        SHOpenWithDialog(WindowHandle, ref info);
    }

    private void ShowProperties(PhotoItem? item)
    {
        if (item == null) return;
        SHObjectProperties(WindowHandle, ShopFilePath, item.Path, null);
    }

    private async Task DeleteAsync(PhotoItem? item)
    {
        if (item == null) return;
        if (!await ConfirmDeleteAsync($"「{item.Name}」をごみ箱に移動しますか？")) return;

        try
        {
            await Task.Run(() => Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(item.Path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin));
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            ShowToast("ごみ箱に移動できませんでした");
            return;
        }

        RemoveFromView(item);
        ShowToast("ごみ箱に移動しました");
    }

    /// <summary>Asks before moving to the recycle bin, unless the user chose "don't ask again".</summary>
    private async Task<bool> ConfirmDeleteAsync(string message)
    {
        if (!_settings.ConfirmDelete) return true;
        var dontAsk = new CheckBox { Content = "次回から確認しない" };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = "ごみ箱から元に戻せます。", Opacity = 0.7 });
        content.Children.Add(dontAsk);
        var dialog = new ContentDialog
        {
            Title = "ごみ箱に移動",
            Content = content,
            PrimaryButtonText = "移動",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Root.XamlRoot,
            RequestedTheme = _viewerOpen ? ElementTheme.Dark : Root.ActualTheme,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        if (dontAsk.IsChecked == true)
        {
            _settings.ConfirmDelete = false;
            _settings.Save();
        }
        return true;
    }

    private void RemoveFromView(PhotoItem item)
    {
        int oldIndex = _items.IndexOf(item);
        _scanned.Remove(item);
        ApplyFolderFilter(keepScroll: true);

        if (!_viewerOpen || !ReferenceEquals(_viewItem, item)) return;
        if (_items.Count == 0)
        {
            HideViewerNow();
            return;
        }
        // Show the photo that took its place (or the previous one if it was the last).
        _viewItem = _items[Math.Clamp(oldIndex, 0, _items.Count - 1)];
        _fit = ComputeFit(_viewItem);
        ResetZoom();
        UpdateViewerText();
        _ = LoadViewerImageAsync(_viewItem, full: false);
    }

    private void ShowToast(string text)
    {
        ToastText.Text = text;
        Toast.Opacity = 1;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------- Win32 ----------

    private IntPtr WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private const uint ShopFilePath = 2;
    private const int OaifAllowRegistration = 0x1, OaifExec = 0x4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenAsInfo
    {
        public string File;
        public string? Class;
        public int Flags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint type, string name, string? page);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hwnd, ref OpenAsInfo info);
}
