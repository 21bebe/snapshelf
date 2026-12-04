using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace Snapshelf;

/// <summary>
/// The folder pane on the left. Opening it slides the whole page to the right;
/// the photos reflow to the narrower width once the slide has finished.
/// </summary>
public sealed partial class MainWindow
{
    private const double PaneWidth = 280;
    private bool _paneOpen, _paneAnimating, _paneRenderQueued;

    private void InitPane()
    {
        if (_settings.PaneOpen) SetPaneOpen(true, animate: false);
        Root.ActualThemeChanged += (_, _) => RenderPaneLater();
    }

    private void PaneButton_Click(object sender, RoutedEventArgs e) => SetPaneOpen(!_paneOpen, animate: true);

    private async void SetPaneOpen(bool open, bool animate)
    {
        if (_paneAnimating || open == _paneOpen) return;
        _paneOpen = open;
        _settings.PaneOpen = open;
        _settings.Save();

        if (open)
        {
            RenderPane();
            FolderPane.Visibility = Visibility.Visible;
        }
        if (!animate)
        {
            ShiftArea.Margin = new Thickness(open ? PaneWidth : 0, 0, 0, 0);
            PaneTransform.X = 0;
            ShiftTransform.X = 0;
            if (!open) FolderPane.Visibility = Visibility.Collapsed;
            return;
        }

        _paneAnimating = true;
        if (!open)
        {
            // Widen the page first (it reflows once), keeping it where it is on screen, then slide it back.
            ShiftArea.Margin = new Thickness(0);
            ShiftTransform.X = PaneWidth;
        }
        else
        {
            PaneTransform.X = -PaneWidth;
            ShiftTransform.X = 0;
        }

        var sb = new Storyboard();
        var ease = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(300));
        void Add(DependencyObject target, double from, double to)
        {
            var anim = new DoubleAnimation { From = from, To = to, Duration = duration, EasingFunction = ease };
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, "X");
            sb.Children.Add(anim);
        }
        Add(PaneTransform, open ? -PaneWidth : 0, open ? 0 : -PaneWidth);
        Add(ShiftTransform, open ? 0 : PaneWidth, open ? PaneWidth : 0);
        await RunStoryboard(sb);

        // Settle into the final layout, then drop the animation.
        PaneTransform.X = 0;
        ShiftTransform.X = 0;
        if (open) ShiftArea.Margin = new Thickness(PaneWidth, 0, 0, 0);
        else FolderPane.Visibility = Visibility.Collapsed;
        sb.Stop();
        _paneAnimating = false;
    }

    // Never rebuild the list from inside one of its own Click handlers.
    private void RenderPaneLater()
    {
        if (!_paneOpen || _paneRenderQueued) return;
        _paneRenderQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _paneRenderQueued = false;
            RenderPane();
        });
    }

    private void RenderPane()
    {
        PaneList.Children.Clear();
        PaneList.Children.Add(PaneItem("すべての写真", "", _scanned.Count, "\uE8B9", 0, removable: false));

        foreach (var root in _settings.Folders)
        {
            var rootItems = _scanned.Where(i => InFolder(i, root)).ToList();
            PaneList.Children.Add(new Border { Height = 1, Margin = new Thickness(10, 6, 10, 6), Background = Tint(0x18) });
            PaneList.Children.Add(PaneItem(FolderName(root), root, rootItems.Count, "\uE8B7", 0, removable: true));

            string prefix = root.TrimEnd('\\') + "\\";
            var subs = rootItems
                .Select(i => i.Path[prefix.Length..])
                .Where(rel => rel.Contains('\\'))
                .GroupBy(rel => rel[..rel.IndexOf('\\')], StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);
            foreach (var g in subs)
                PaneList.Children.Add(PaneItem(g.Key, prefix + g.Key, g.Count(), "\uE8B7", 1, removable: false));
        }

        if (_settings.Folders.Count == 0)
            PaneList.Children.Add(new TextBlock { Text = "下のボタンからフォルダーを追加してください。", Margin = new Thickness(10, 8, 10, 0), Opacity = 0.7, TextWrapping = TextWrapping.Wrap });
    }

    private FrameworkElement PaneItem(string text, string folder, int count, string glyph, int level, bool removable)
    {
        bool current = string.Equals(folder, _settings.SelectedFolder, StringComparison.OrdinalIgnoreCase);

        var grid = new Grid { ColumnSpacing = 10 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new FontIcon { Glyph = glyph, FontSize = level == 0 ? 16 : 14, Opacity = level == 0 ? 1 : 0.75, VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock
        {
            Text = text,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = current ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        if (folder.Length > 0) ToolTipService.SetToolTip(label, folder);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        var countText = new TextBlock
        {
            Text = $"{count:N0}",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.6,
        };
        Grid.SetColumn(countText, 2);
        grid.Children.Add(countText);

        var button = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(10 + level * 22, 8, 10, 8),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(6),
            Background = current ? Tint(0x14) : new SolidColorBrush(Microsoft.UI.Colors.Transparent),
        };
        button.Click += (_, _) =>
        {
            if (string.Equals(folder, _settings.SelectedFolder, StringComparison.OrdinalIgnoreCase)) return;
            _settings.SelectedFolder = folder;
            _settings.Save();
            ApplyFolderFilter(); // re-renders the pane after this click has finished
        };

        var row = new Grid();
        row.Children.Add(button);
        if (current)
        {
            // Accent bar on the left, like the Windows navigation pane.
            row.Children.Add(new Border
            {
                Width = 3,
                Height = 16,
                CornerRadius = new CornerRadius(2),
                Background = AccentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
            });
        }
        if (removable)
        {
            button.ContextFlyout = RemoveFolderMenu(folder);
        }
        return row;
    }

    /// <summary>A see-through white (dark theme) or black (light theme) brush.</summary>
    private Brush Tint(byte alpha)
    {
        byte c = Root.ActualTheme == ElementTheme.Dark ? (byte)0xFF : (byte)0x00;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, c, c, c));
    }

    private MenuFlyout RemoveFolderMenu(string folder)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem("エクスプローラーで開く", "\uE838", null, () => System.Diagnostics.Process.Start("explorer.exe", $"\"{folder}\"")));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("一覧から外す（ファイルは消えません）", "\uE711", null, () =>
        {
            DispatcherQueue.TryEnqueue(async () =>
            {
                _settings.Folders.Remove(folder);
                if (string.Equals(_settings.SelectedFolder, folder, StringComparison.OrdinalIgnoreCase)) _settings.SelectedFolder = "";
                _settings.Save();
                await ReloadAsync();
                RenderPaneLater();
            });
        }));
        return menu;
    }
}
