using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Notchify.Core;
using Notchify.Modules;
using Notchify.Services;

namespace Notchify.Views;

public partial class ShelfView : UserControl
{
    private Point _dragStart;

    public ShelfView()
    {
        InitializeComponent();
        Tiles.ItemsSource = Notch.Shelf.Items;
        Notch.Shelf.Items.CollectionChanged += (_, _) => UpdateEmpty();
        Drop += OnDrop;
        UpdateEmpty();
        // Islands wait while the notch is open, so Shelf actions report right here.
        var hide = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        hide.Tick += (_, _) => { hide.Stop(); ActionStatus.Visibility = Visibility.Collapsed; };
        Notch.Shelf.ActionResult += text => Dispatcher.Invoke(() =>
        {
            ActionStatus.Text = text;
            ActionStatus.Visibility = Visibility.Visible;
            hide.Stop(); hide.Start();
        });
    }

    private void UpdateEmpty() => Empty.Visibility = Notch.Shelf.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_dragged != null) { e.Handled = true; return; } // our own tile dropped back on the shelf
        if (!ShelfService.CanAccept(e.Data)) return;
        _ = Notch.Shelf.AddFromDropAsync(e.Data);
        e.Handled = true;
    }

    private List<ShelfItem> Selected() =>
        Tiles.SelectedItems.Count > 0 ? Tiles.SelectedItems.Cast<ShelfItem>().ToList() : Notch.Shelf.Items.ToList();

    // ----- drag out -----

    private void Tiles_MouseDown(object sender, MouseButtonEventArgs e) => _dragStart = e.GetPosition(null);

    private void Tiles_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(null) - _dragStart;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = (e.OriginalSource as FrameworkElement)?.DataContext as ShelfItem;
        if (item == null) return;
        var items = Tiles.SelectedItems.Contains(item) ? Tiles.SelectedItems.Cast<ShelfItem>().ToList() : new List<ShelfItem> { item };
        var paths = items.Where(i => i.Exists).Select(i => i.Path).ToArray();
        if (paths.Length == 0) return;
        var data = new DataObject(DataFormats.FileDrop, paths);
        _dragged = items;
        ShowRemoveZone(true);
        try { DragDrop.DoDragDrop(Tiles, data, DragDropEffects.Copy | DragDropEffects.Move); }
        finally { _dragged = null; ShowRemoveZone(false); }
    }

    // ----- drag to remove -----
    private List<ShelfItem>? _dragged;

    private void ShowRemoveZone(bool show)
    {
        RemoveHot(false);
        var anim = SettingsStore.Current.Appearance.AnimationsEnabled;
        if (show)
        {
            RemoveZone.Visibility = Visibility.Visible;
            RemoveZone.BeginAnimation(OpacityProperty, anim ? new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) : null);
            if (!anim) RemoveZone.Opacity = 1;
        }
        else
        {
            RemoveZone.BeginAnimation(OpacityProperty, null);
            RemoveZone.Opacity = 0;
            RemoveZone.Visibility = Visibility.Collapsed;
        }
    }

    private void RemoveHot(bool hot)
    {
        RemoveZone.Background = new SolidColorBrush(hot ? Color.FromArgb(0xF0, 0xFF, 0x45, 0x3A) : Color.FromArgb(0xE6, 0x1C, 0x1C, 0x1E));
        RemoveIcon.Foreground = hot ? Brushes.White : new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
        RemoveText.Text = hot ? (_dragged?.Count > 1 ? $"Release to remove {_dragged.Count} items" : "Release to remove") : "Drop here to remove";
    }

    private void RemoveZone_DragEnter(object sender, DragEventArgs e) { if (_dragged != null) RemoveHot(true); RemoveZone_DragOver(sender, e); }
    private void RemoveZone_DragLeave(object sender, DragEventArgs e) => RemoveHot(false);
    private void RemoveZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = _dragged != null ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }
    private void RemoveZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_dragged is not { Count: > 0 } items) return;
        foreach (var i in items.ToList()) Notch.Shelf.Remove(i);
        ActionStatus.Text = items.Count == 1 ? $"Removed {items[0].Name}" : $"Removed {items.Count} items";
        ActionStatus.Visibility = Visibility.Visible;
    }

    private void Tiles_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Tiles.SelectedItem is ShelfItem i) Ui.OpenUrl(i.Path);
    }

    // ----- toolbar -----

    private async void Zip_Click(object sender, RoutedEventArgs e)
    {
        var items = Selected();
        if (items.Count == 0) return;
        try
        {
            var path = await Notch.Shelf.ZipAsync(items);
            if (path != null) Notch.Hub.Notify(Glyphs.Package, "Zipped", Path.GetFileName(path), Ui.Green, IslandPriority.Low);
        }
        catch (Exception ex) { Notch.Hub.Notify(Glyphs.Warning, "Zip failed", ex.Message, Ui.Red); }
    }

    private async void Unzip_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in Selected().Where(i => i.IsZip).ToList())
        {
            try
            {
                var dir = await Notch.Shelf.UnzipAsync(item);
                if (dir != null) Notch.Hub.Notify(Glyphs.Folder, "Unzipped", Path.GetFileName(dir), Ui.Green, IslandPriority.Low);
            }
            catch (Exception ex) { Notch.Hub.Notify(Glyphs.Warning, "Unzip failed", ex.Message, Ui.Red); }
        }
    }

    private void Convert_Click(object sender, RoutedEventArgs e)
    {
        ConvertButton.ContextMenu.PlacementTarget = ConvertButton;
        ConvertButton.ContextMenu.IsOpen = true;
    }

    private async void ConvertTo_Click(object sender, RoutedEventArgs e)
    {
        var format = (string)((MenuItem)sender).Tag;
        var items = Selected().Where(i => i.IsImage || i.IsPdf).ToList();
        if (items.Count == 0) { Notch.Hub.Notify(Glyphs.Info, "Select an image or PDF first", null, Ui.Gray); return; }
        var count = 0;
        foreach (var item in items)
        {
            try { count += (await Notch.Shelf.ConvertAsync(item, format)).Count; }
            catch (Exception ex)
            {
                var hint = item.Path.EndsWith(".heic", StringComparison.OrdinalIgnoreCase)
                    ? "Install the free “HEIF Image Extensions” from the Microsoft Store." : ex.Message;
                Notch.Hub.Notify(Glyphs.Warning, $"Couldn't convert {item.Name}", hint, Ui.Red, IslandPriority.Normal, 6);
            }
        }
        if (count > 0) Notch.Hub.Notify(Glyphs.Photo, $"Converted to {format.ToUpperInvariant()}", $"{count} file(s) on the shelf", Ui.Green, IslandPriority.Low);
    }

    private void Capture_Click(object sender, RoutedEventArgs e) => ToolsModule.ScreenCapture();
    private void Clear_Click(object sender, RoutedEventArgs e) => Notch.Shelf.Clear();

    private ShortcutPicker? _picker;

    /// <summary>Type an app, a folder (Downloads…), a drive or a path. Folders and files go on as they are; apps as a shortcut.</summary>
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_picker == null)
        {
            _picker = new ShortcutPicker();
            _picker.Picked += t =>
            {
                if (!t.IsApp) { Notch.Shelf.Add(new[] { t.Path }); return; }
                // The shelf holds files, so an app goes on as a shortcut file (with the app's own icon).
                var link = ShortcutCatalog.CreateShortcutFile(t, Path.Combine(Paths.Shelf, "Shortcuts"));
                if (link == null) return;
                Notch.Shelf.Add(new[] { link });
                if (Notch.Shelf.Items.FirstOrDefault(i => string.Equals(i.Path, link, StringComparison.OrdinalIgnoreCase)) is { } item &&
                    ShortcutCatalog.SaveIcon(t) is { } icon)
                    Notch.Shelf.SetIcon(item, icon);
            };
            PickerHost.Content = _picker;
        }
        _picker.Show();
    }

    // ----- context menu -----

    private static ShelfItem? Item(object sender) => (sender as FrameworkElement)?.DataContext as ShelfItem;
    private void Open_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) Ui.OpenUrl(i.Path); }
    private void Reveal_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) Ui.RevealInExplorer(i.Path); }
    private void CopyPath_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) Notch.Clipboard.SetTextSilently(i.Path); }
    private void Remove_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) Notch.Shelf.Remove(i); }
    private void ChangeIcon_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i && Ui.PickIcon() is { } icon) Notch.Shelf.SetIcon(i, icon); }
    private void ResetIcon_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) Notch.Shelf.SetIcon(i, null); }
    private void Share_Click(object sender, RoutedEventArgs e)
    {
        if (Item(sender) is not { } i) return;
        // Share the whole selection when the clicked item is part of it.
        var paths = i.Selected ? Notch.Shelf.Items.Where(x => x.Selected).Select(x => x.Path).ToList() : new List<string> { i.Path };
        ShareService.ShareFiles(paths);
    }
    // ----- toolbar: work on the selection, or the newest image when nothing is selected -----
    private List<ShelfItem> SelectedImages()
    {
        var sel = Notch.Shelf.Items.Where(i => i.Selected && i.IsImage).ToList();
        if (sel.Count == 0 && Notch.Shelf.Items.FirstOrDefault(i => i.IsImage) is { } first) sel.Add(first);
        if (sel.Count == 0) { ActionStatus.Text = "Add or select an image first"; ActionStatus.Visibility = Visibility.Visible; }
        return sel;
    }
    private void ShareBar_Click(object sender, RoutedEventArgs e) => ShareService.ShareFiles(Notch.Shelf.Selection.Select(i => i.Path).ToList());
    private async void TextBar_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedImages().FirstOrDefault() is not { } i) return;
        ActionStatus.Text = "Reading text…"; ActionStatus.Visibility = Visibility.Visible;
        await Notch.Shelf.CopyTextAsync(i);
    }
    private async void CompressBar_Click(object sender, RoutedEventArgs e) { foreach (var i in SelectedImages()) await Notch.Shelf.CompressAsync(i); }
    private async void CopyText_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) await Notch.Shelf.CopyTextAsync(i); }
    private async void Compress_Click(object sender, RoutedEventArgs e) { if (Item(sender) is { } i) await Notch.Shelf.CompressAsync(i); }
}
