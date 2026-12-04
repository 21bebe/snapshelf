using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Snapshelf.Services;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;
using Windows.UI;

namespace Snapshelf;

public sealed partial class MainWindow
{
    private const double ViewerMargin = 24, MaxZoom = 12;

    private Point _lastActivePointer = new(-100, -100), _pointerInViewer = new(-100, -100);
    private PhotoItem? _viewItem;
    private bool _viewerOpen, _animating, _fullLoaded, _panning, _dragged;
    private EventHandler<object>? _zoomAnim;
    private int _viewerVersion;
    private Rect _fit;
    private double _zoom = 1, _tx, _ty;
    private Point _panStart;
    private double _panTx, _panTy;
    private readonly DispatcherTimer _chromeTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    private void InitViewer()
    {
        ViewerStage.SizeChanged += (_, _) =>
        {
            ViewerStage.Clip = new RectangleGeometry { Rect = new Rect(0, 0, ViewerStage.ActualWidth, ViewerStage.ActualHeight) };
            if (_viewerOpen && _viewItem != null && !_animating)
            {
                _fit = ComputeFit(_viewItem);
                ResetZoom();
            }
        };
        ViewerStage.PointerWheelChanged += Stage_PointerWheelChanged;
        ViewerStage.PointerPressed += Stage_PointerPressed;
        ViewerStage.PointerMoved += Stage_PointerMoved;
        ViewerStage.PointerReleased += Stage_PointerReleased;
        ViewerStage.PointerCaptureLost += (_, _) => _panning = false;
        // Any real use of the mouse or keyboard brings the buttons back.
        Viewer.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Viewer_PointerMoved), true);
        Viewer.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => ShowChrome()), true);
        Viewer.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, _) => ShowChrome()), true);
        Viewer.RightTapped += (_, e) =>
        {
            CloseViewer();
            e.Handled = true;
        };
        _chromeTimer.Tick += (_, _) =>
        {
            _chromeTimer.Stop();
            if (!_viewerOpen) return;
            if (IsPointerOverChromeButton()) // don't hide a button the mouse is resting on
            {
                _chromeTimer.Start();
                return;
            }
            HideChrome();
        };
    }

    // ---------- Open / close ----------

    private async void OpenViewer(PhotoItem item, Cell? from)
    {
        if (_viewerOpen || _animating) return;
        _viewerOpen = true;
        _animating = true;
        _viewItem = item;

        Viewer.Visibility = Visibility.Visible;
        SetDarkCaption(true);
        Viewer.UpdateLayout();
        UpdateViewerText();

        _fit = ComputeFit(item);
        ViewerImage.Source = null;
        ViewerImage.Opacity = 0;
        ResetZoom();
        var load = LoadViewerImageAsync(item, full: false);

        if (from?.Image.Source != null && from.Root.ActualWidth > 0)
        {
            var src = from.Root.TransformToVisual(ViewerCanvas)
                .TransformBounds(new Rect(0, 0, from.Root.ActualWidth, from.Root.ActualHeight));
            from.Root.Scale = System.Numerics.Vector3.One;
            FlyImage.Source = from.Image.Source;
            await AnimateFly(src, _fit, bgFrom: 0, bgTo: 1);
        }
        else
        {
            FlyImage.Visibility = Visibility.Collapsed;
            await AnimateBackground(0, 1);
        }

        await load;
        if (_viewItem == item) ViewerImage.Opacity = 1;
        FlyImage.Visibility = Visibility.Collapsed;
        FlyImage.Source = null;
        _animating = false;
        ShowChrome();
        ViewerStage.Focus(FocusState.Programmatic);
    }

    private async void CloseViewer()
    {
        if (!_viewerOpen || _animating || _viewItem == null) return;
        _animating = true;
        var item = _viewItem;
        ResetZoom();
        ViewerChrome.Opacity = 0;

        // Make sure the photo is on screen in the gallery so it can fly back to it.
        var cell = FindCell(item);
        if (cell == null || !IsCellVisible(cell))
        {
            if (FindRow(item) is { } found)
            {
                double target = Math.Max(0, found.row.Top - Scroller.ViewportHeight / 2 + found.row.Height / 2);
                Scroller.ChangeView(null, target, null, true);
                for (int i = 0; i < 10 && (cell = FindCell(item)) == null; i++) await Task.Delay(16);
                await Task.Delay(16);
            }
        }

        var source = ViewerImage.Source;
        ViewerImage.Opacity = 0;
        if (cell != null && source != null && cell.Root.ActualWidth > 0)
        {
            var dst = cell.Root.TransformToVisual(ViewerCanvas)
                .TransformBounds(new Rect(0, 0, cell.Root.ActualWidth, cell.Root.ActualHeight));
            FlyImage.Source = source;
            await AnimateFly(_fit, dst, bgFrom: 1, bgTo: 0);
        }
        else
        {
            await AnimateBackground(1, 0);
        }

        HideViewerNow();
    }

    /// <summary>Closes the viewer without animation (also used when the last photo was deleted).</summary>
    private void HideViewerNow()
    {
        Viewer.Visibility = Visibility.Collapsed;
        FlyImage.Visibility = Visibility.Collapsed;
        FlyImage.Source = null;
        ViewerImage.Source = null;
        ViewerBg.Opacity = 1;
        _viewItem = null;
        _viewerOpen = false;
        _animating = false;
        SetDarkCaption(false);
    }

    private bool IsCellVisible(Cell cell)
    {
        double top = Canvas.GetTop(cell.Root) - Scroller.VerticalOffset;
        return top + cell.Root.Height > 0 && top < Scroller.ViewportHeight;
    }

    private void Navigate(int delta)
    {
        if (_viewItem == null || _animating) return;
        int index = _viewItem.Index + delta;
        if (index < 0 || index >= _items.Count) return;
        _viewItem = _items[index];
        _fit = ComputeFit(_viewItem);
        ResetZoom();
        UpdateViewerText();
        _ = LoadViewerImageAsync(_viewItem, full: false);
    }

    private void UpdateViewerText()
    {
        if (_viewItem == null) return;
        ViewerName.Text = _viewItem.Name;
        ViewerInfo.Text = $"{_viewItem.Date:yyyy年M月d日 H:mm}　·　{FormatBytes(_viewItem.Size)}";
        ResolutionText.Text = $"{_viewItem.Width} × {_viewItem.Height}";
        PrevButton.Visibility = _viewItem.Index > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Visibility = _viewItem.Index < _items.Count - 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatBytes(long b) =>
        b >= 1 << 20 ? $"{b / 1048576.0:0.0} MB" : $"{Math.Max(1, b / 1024)} KB";

    // ---------- Image loading ----------

    private async Task LoadViewerImageAsync(PhotoItem item, bool full)
    {
        int version = ++_viewerVersion;
        _fullLoaded = full;
        try
        {
            // Open the file off the UI thread (storage calls on the UI thread can re-enter XAML).
            using var stream = await Task.Run(async () =>
                await (await StorageFile.GetFileFromPathAsync(item.Path)).OpenReadAsync());
            if (version != _viewerVersion) return;
            var bitmap = new BitmapImage();
            if (!full)
            {
                // Decode at screen size only; full resolution is read when zooming in.
                double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
                int px = (int)Math.Ceiling(_fit.Width * scale);
                if (px > 0 && px < item.Width) bitmap.DecodePixelWidth = px;
                else _fullLoaded = true;
            }
            await bitmap.SetSourceAsync(stream);
            if (version != _viewerVersion) return;
            ViewerImage.Source = bitmap;
            if (!_animating) ViewerImage.Opacity = 1;
        }
        catch
        {
        }
    }

    // ---------- Fit, zoom and pan ----------

    private Rect ComputeFit(PhotoItem item)
    {
        double sw = ViewerStage.ActualWidth, sh = ViewerStage.ActualHeight;
        double aw = Math.Max(50, sw - ViewerMargin * 2), ah = Math.Max(50, sh - ViewerMargin * 2);
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        double nativeW = item.Width / scale, nativeH = item.Height / scale;
        double s = Math.Min(Math.Min(aw / nativeW, ah / nativeH), 1.0); // never upscale small images
        double w = nativeW * s, h = nativeH * s;
        return new Rect((sw - w) / 2, (sh - h) / 2, w, h);
    }

    private void ResetZoom()
    {
        StopZoomAnimation();
        _zoom = 1;
        _tx = _ty = 0;
        Canvas.SetLeft(ViewerImage, _fit.X);
        Canvas.SetTop(ViewerImage, _fit.Y);
        ViewerImage.Width = _fit.Width;
        ViewerImage.Height = _fit.Height;
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        ViewerTransform.ScaleX = ViewerTransform.ScaleY = _zoom;
        ViewerTransform.TranslateX = _tx;
        ViewerTransform.TranslateY = _ty;
        UpdateZoomLabel();
    }

    private void ZoomAt(Point p, double newZoom)
    {
        StopZoomAnimation();
        newZoom = Math.Clamp(newZoom, 1, MaxZoomNow);
        double localX = (p.X - _fit.X - _tx) / _zoom;
        double localY = (p.Y - _fit.Y - _ty) / _zoom;
        _tx = p.X - _fit.X - localX * newZoom;
        _ty = p.Y - _fit.Y - localY * newZoom;
        _zoom = newZoom;
        ClampPan();
        ApplyTransform();
        if (_zoom > 1.05 && !_fullLoaded && _viewItem != null)
            _ = LoadViewerImageAsync(_viewItem, full: true);
    }

    private void ClampPan() => ClampPan(ref _tx, ref _ty, _zoom);

    private void ClampPan(ref double tx, ref double ty, double zoom)
    {
        double sw = ViewerStage.ActualWidth, sh = ViewerStage.ActualHeight;
        double dw = _fit.Width * zoom, dh = _fit.Height * zoom;
        tx = dw <= sw ? (sw - dw) / 2 - _fit.X : Math.Clamp(tx, sw - dw - _fit.X, -_fit.X);
        ty = dh <= sh ? (sh - dh) / 2 - _fit.Y : Math.Clamp(ty, sh - dh - _fit.Y, -_fit.Y);
    }

    private void Stage_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_animating) return;
        var pt = e.GetCurrentPoint(ViewerStage);
        double factor = Math.Pow(1.0016, pt.Properties.MouseWheelDelta);
        ZoomAt(pt.Position, _zoom * factor);
        e.Handled = true;
    }

    // A left press either becomes a drag (pans when zoomed in) or, if the mouse barely moved, a click (zoom toggle).
    private void Stage_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_animating) return;
        var pt = e.GetCurrentPoint(ViewerStage);
        if (!pt.Properties.IsLeftButtonPressed) return;
        _panning = ViewerStage.CapturePointer(e.Pointer);
        _dragged = false;
        _panStart = pt.Position;
        _panTx = _tx;
        _panTy = _ty;
        StopZoomAnimation();
    }

    private void Stage_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning) return;
        var p = e.GetCurrentPoint(ViewerStage).Position;
        if (!_dragged && Math.Abs(p.X - _panStart.X) < 4 && Math.Abs(p.Y - _panStart.Y) < 4) return;
        _dragged = true;
        if (_zoom <= 1.001) return;
        _tx = _panTx + (p.X - _panStart.X);
        _ty = _panTy + (p.Y - _panStart.Y);
        ClampPan();
        ApplyTransform();
    }

    private void Stage_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_panning) return;
        _panning = false;
        ViewerStage.ReleasePointerCapture(e.Pointer);
        if (!_dragged) ToggleZoom(e.GetCurrentPoint(ViewerStage).Position);
    }

    /// <summary>Zoom used to show the photo pixel for pixel (100 %).</summary>
    private double ActualSizeZoom()
    {
        if (_viewItem == null || _fit.Width <= 0) return 1;
        double scale = Root.XamlRoot?.RasterizationScale ?? 1.0;
        return _viewItem.Width / (_fit.Width * scale);
    }

    private double MaxZoomNow => Math.Max(MaxZoom, ActualSizeZoom() * 4);

    /// <summary>One click: fit → 100 % (or 2× when the photo already fits at 100 %) → fit.</summary>
    private void ToggleZoom(Point p)
    {
        if (_viewItem == null) return;
        if (_zoom > 1.01)
        {
            AnimateZoomTo(p, 1);
            return;
        }
        double target = ActualSizeZoom();
        if (target < 1.05) target *= 2; // already shown at 100 % → 200 %
        AnimateZoomTo(p, target);
    }

    private void AnimateZoomTo(Point p, double target)
    {
        StopZoomAnimation();
        target = Math.Clamp(target, 1, MaxZoomNow);
        double localX = (p.X - _fit.X - _tx) / _zoom;
        double localY = (p.Y - _fit.Y - _ty) / _zoom;
        double endTx = p.X - _fit.X - localX * target;
        double endTy = p.Y - _fit.Y - localY * target;
        ClampPan(ref endTx, ref endTy, target);
        if (target > 1.05 && !_fullLoaded && _viewItem != null)
            _ = LoadViewerImageAsync(_viewItem, full: true);

        double z0 = _zoom, x0 = _tx, y0 = _ty;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _zoomAnim = (_, _) =>
        {
            double t = Math.Min(1, clock.Elapsed.TotalMilliseconds / 260);
            double k = 1 - Math.Pow(1 - t, 3); // ease out
            // Interpolate the scale geometrically so the motion feels even.
            _zoom = z0 * Math.Pow(target / z0, k);
            double f = Math.Abs(target - z0) < 1e-9 ? k : (_zoom - z0) / (target - z0);
            _tx = x0 + (endTx - x0) * f;
            _ty = y0 + (endTy - y0) * f;
            ApplyTransform();
            if (t >= 1) StopZoomAnimation();
        };
        CompositionTarget.Rendering += _zoomAnim;
    }

    private void StopZoomAnimation()
    {
        if (_zoomAnim == null) return;
        CompositionTarget.Rendering -= _zoomAnim;
        _zoomAnim = null;
    }

    private void UpdateZoomLabel()
    {
        if (_viewItem == null) return;
        double percent = _zoom / ActualSizeZoom() * 100;
        ZoomText.Text = $"{Math.Round(percent):0}%";
    }

    // ---------- Animations ----------

    private Task AnimateFly(Rect from, Rect to, double bgFrom, double bgTo)
    {
        // The flying image is laid out at the fitted rect; a transform maps it onto any other rect.
        Canvas.SetLeft(FlyImage, _fit.X);
        Canvas.SetTop(FlyImage, _fit.Y);
        FlyImage.Width = _fit.Width;
        FlyImage.Height = _fit.Height;
        FlyImage.Visibility = Visibility.Visible;

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 6, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(340));
        void Add(DependencyObject target, string prop, double a, double b)
        {
            var anim = new DoubleAnimation { From = a, To = b, Duration = duration, EasingFunction = ease };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, prop);
            sb.Children.Add(anim);
        }
        Add(FlyTransform, "ScaleX", from.Width / _fit.Width, to.Width / _fit.Width);
        Add(FlyTransform, "ScaleY", from.Height / _fit.Height, to.Height / _fit.Height);
        Add(FlyTransform, "TranslateX", from.X - _fit.X, to.X - _fit.X);
        Add(FlyTransform, "TranslateY", from.Y - _fit.Y, to.Y - _fit.Y);
        Add(ViewerBg, "Opacity", bgFrom, bgTo);
        return RunStoryboard(sb);
    }

    private async Task AnimateBackground(double from, double to)
    {
        var sb = new Storyboard();
        var anim = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
        };
        Storyboard.SetTarget(anim, Viewer);
        Storyboard.SetTargetProperty(anim, "Opacity");
        sb.Children.Add(anim);
        await RunStoryboard(sb);
        if (to == 0) Viewer.Visibility = Visibility.Collapsed;
        sb.Stop(); // back to the normal (fully visible) opacity
    }

    private static Task RunStoryboard(Storyboard sb)
    {
        var tcs = new TaskCompletionSource();
        sb.Completed += (_, _) => tcs.TrySetResult();
        sb.Begin();
        return tcs.Task;
    }

    // ---------- Chrome, caption buttons, keys ----------

    private void ShowChrome()
    {
        if (!_viewerOpen || _animating) return;
        ViewerChrome.Opacity = 1;
        ViewerChrome.IsHitTestVisible = true;
        _chromeTimer.Stop();
        _chromeTimer.Start();
    }

    private void HideChrome()
    {
        ViewerChrome.Opacity = 0;
        ViewerChrome.IsHitTestVisible = false; // invisible buttons must not be clickable (e.g. delete)
    }

    private void Viewer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(Viewer).Position;
        _pointerInViewer = pos;
        // Some mice keep reporting tiny movements while resting; ignore those.
        if (Math.Abs(pos.X - _lastActivePointer.X) < 4 && Math.Abs(pos.Y - _lastActivePointer.Y) < 4) return;
        _lastActivePointer = pos;
        ShowChrome();
    }

    private bool IsPointerOverChromeButton()
    {
        if (ViewerChrome.Opacity < 0.5) return false;
        var pt = Viewer.TransformToVisual(null).TransformPoint(_pointerInViewer);
        return VisualTreeHelper.FindElementsInHostCoordinates(pt, ViewerChrome).OfType<Button>().Any();
    }

    private void SetDarkCaption(bool dark)
    {
        var tb = AppWindow.TitleBar;
        if (dark)
        {
            tb.ButtonForegroundColor = Colors.White;
            tb.ButtonHoverForegroundColor = Colors.White;
            tb.ButtonPressedForegroundColor = Colors.White;
            tb.ButtonInactiveForegroundColor = Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
            tb.ButtonHoverBackgroundColor = Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF);
            tb.ButtonPressedBackgroundColor = Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            ApplyCaptionColors(force: true);
        }
    }

    /// <summary>Caption buttons (minimize / maximize / close) follow the app's theme.</summary>
    private void ApplyCaptionColors(bool force = false)
    {
        if (_viewerOpen && !force) return;
        var tb = AppWindow.TitleBar;
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var fg = dark ? Colors.White : Colors.Black;
        byte a = 0x18;
        tb.ButtonForegroundColor = fg;
        tb.ButtonHoverForegroundColor = fg;
        tb.ButtonPressedForegroundColor = fg;
        tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x88, 0, 0, 0);
        tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(a, 0xFF, 0xFF, 0xFF) : Color.FromArgb(a, 0, 0, 0);
        tb.ButtonPressedBackgroundColor = dark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0, 0, 0);
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_viewerOpen)
        {
            Gallery_KeyDown(e);
            return;
        }
        if (_animating) return;
        if (e.Key != VirtualKey.Escape) ShowChrome();
        bool ctrl = IsDown(VirtualKey.Control), alt = IsDown(VirtualKey.Menu);
        switch (e.Key)
        {
            case VirtualKey.Escape: CloseViewer(); e.Handled = true; break;
            case VirtualKey.Left: Navigate(-1); e.Handled = true; break;
            case VirtualKey.Right: Navigate(1); e.Handled = true; break;
            case VirtualKey.Delete: _ = DeleteAsync(_viewItem); e.Handled = true; break;
            case VirtualKey.C when ctrl: CopyImage(_viewItem); e.Handled = true; break;
            case VirtualKey.Enter when alt: ShowProperties(_viewItem); e.Handled = true; break;
        }
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void ViewerCopy_Click(object sender, RoutedEventArgs e) => CopyImage(_viewItem);
    private void ViewerDelete_Click(object sender, RoutedEventArgs e) => _ = DeleteAsync(_viewItem);

    private void ViewerBack_Click(object sender, RoutedEventArgs e) => CloseViewer();
    private void Prev_Click(object sender, RoutedEventArgs e) => Navigate(-1);
    private void Next_Click(object sender, RoutedEventArgs e) => Navigate(1);
}
