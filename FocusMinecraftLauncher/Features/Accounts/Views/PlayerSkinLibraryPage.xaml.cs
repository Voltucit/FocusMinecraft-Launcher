using System.ComponentModel;
using System.Collections.Specialized;
using System.Windows.Threading;
using FocusMinecraftLauncher.Infrastructure.Authentication;
using Entry = FocusMinecraftLauncher.Infrastructure.Authentication.PlayerSkinStore.Entry;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;
using Microsoft.Win32;

namespace FocusMinecraftLauncher.Features.Accounts.Views;

public partial class PlayerSkinLibraryPage : UserControl, IDisposable
{
    private readonly PlayerSkinLibraryViewModel _library;
    private readonly Action _back;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _slots = new(2);
    private HashSet<Entry> _visible = [];
    private WrapPanel? _panel;
    private bool _queued, _disposed;
    private ScrollViewer? Scroll => CollectionList.Template?.FindName("PART_ScrollViewer", CollectionList) as ScrollViewer;

    internal PlayerSkinLibraryPage(PlayerSkinLibraryViewModel library, Action back)
    {
        _library = library;
        _back = back;
        InitializeComponent();
        DataContext = library;
    }

    private async void OpenLibrary(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenLibrary;
        _library.PropertyChanged += LibraryChanged;
        _library.Application.CurrentChanged += RefreshCurrent;
        BackButton.Focus();
        ((INotifyCollectionChanged)_library.Skins).CollectionChanged += ItemsChanged;
        await _library.LoadAsync();
        if (_disposed) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_disposed) return;
            if (_library.RestorePosition) Scroll?.ScrollToVerticalOffset(_library.State.LocalOffset);
            else if (_library.Selected != null) CollectionList.ScrollIntoView(_library.Selected);
            ScheduleImages();
        }, DispatcherPriority.Loaded);
    }

    private void LibraryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(_library.Selected) && _library.Selected != null)
            CollectionList.ScrollIntoView(_library.Selected);
    }

    private void ResizeGallery(object sender, SizeChangedEventArgs e)
    {
        if (sender is not WrapPanel panel || !e.WidthChanged || e.NewSize.Width < 1) return;
        _panel = panel;
        var columns = Math.Max(1, Math.Floor(e.NewSize.Width / 124));
        panel.ItemWidth = Math.Max(1, Math.Floor(e.NewSize.Width / columns));
        ScheduleImages();
    }

    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleImages();
    private void ScrollChanged(object sender, ScrollChangedEventArgs e) => ScheduleImages();

    private void ScheduleImages()
    {
        if (_queued || _disposed) return;
        _queued = true;
        Dispatcher.InvokeAsync(() =>
        {
            _queued = false;
            if (_disposed || _panel == null || Scroll is not { } scroll || _panel.ItemWidth <= 0) return;
            // 固定行高，以可见区域的前后各一行为缓冲，离开视口后释放卡片上的位图引用。
            int columns = Math.Max(1, (int)Math.Floor(_panel.ActualWidth / _panel.ItemWidth));
            int start = Math.Max(0, (int)(scroll.VerticalOffset / _panel.ItemHeight) - 1) * columns;
            int end = ((int)Math.Ceiling((scroll.VerticalOffset + scroll.ViewportHeight) / _panel.ItemHeight) + 1) * columns;
            var next = new HashSet<Entry>();
            for (int i = start; i < Math.Min(end, CollectionList.Items.Count); i++)
                next.Add((Entry)CollectionList.Items[i]);
            foreach (var item in _visible)
                if (!next.Contains(item)) item.Card.Picture = null;
            _visible = next;
            foreach (var item in next)
                if (item.Card.Picture == null && !item.Card.Loading && !item.Card.Failed)
                    _ = LoadImageAsync(item, _lifetime.Token);
        }, DispatcherPriority.Loaded);
    }

    private void RefreshCurrent()
    {
        foreach (var item in _visible)
            item.Card.Current = _library.Application.Matches(item.Card.Picture?.Texture, item.Slim);
    }

    private async Task LoadImageAsync(Entry item, CancellationToken token)
    {
        var key = (item.FilePath, item.Info.Stamp, item.Info.Length);
        var cache = _library.State.Local;
        if (cache.Get(key) is { } cached)
        {
            item.Card.Picture = cached;
            item.Card.Current = _library.Application.Matches(cached.Texture, item.Slim);
            return;
        }
        item.Card.Loading = true;
        try
        {
            await _slots.WaitAsync(token);
            try
            {
                if (!_visible.Contains(item)) return;
                var result = await Task.Run(() => PlayerSkinStore.RenderThumbnail(item), token);
                if (token.IsCancellationRequested) return;
                cache.Put(key, result);
                if (_visible.Contains(item))
                {
                    item.Card.Picture = result;
                    item.Card.Current = _library.Application.Matches(result.Texture, item.Slim);
                }
            }
            finally { _slots.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (PlayerSkinStore.IsImageError(error) || error is OverflowException)
        { item.Card.Failed = true; }
        finally { item.Card.Loading = false; }
    }

    private async void ExportMarked(object sender, RoutedEventArgs e)
    {
        if (!_library.CanBatch) return;
        var dialog = new OpenFolderDialog { Title = "选择皮肤导出目录" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true && _library.CanBatch)
            await _library.ExportMarkedAsync(dialog.FolderName);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (Scroll != null) _library.State.LocalOffset = Scroll.VerticalOffset;
        ((INotifyCollectionChanged)_library.Skins).CollectionChanged -= ItemsChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _library.Application.CurrentChanged -= RefreshCurrent;
        _library.PropertyChanged -= LibraryChanged;
        _library.Dispose();
    }

    private void ReturnToAccounts(object sender, RoutedEventArgs e)
    {
        if (_library.CanReturn) _back();
    }

    private void HandleEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true } or ComboBoxItem) return;
        if (_library.Managing) _library.CancelManagement();
        else if (_library.Confirming || _library.Editing) _library.Cancel.Execute(null);
        else if (_library.WardrobeOpen) _library.ToggleWardrobe.Execute(null);
        else if (!_library.Applying) _back();
        e.Handled = true;
    }

    private void FocusName(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is TextBox box)
        {
            box.Focus();
            box.SelectAll();
        }
    }

    private async void PickCape(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "选择本地披风", Filter = "PNG 披风|*.png", CheckFileExists = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await _library.PickCapeAsync(dialog.FileName);
    }

    private async void PickFiles(object sender, RoutedEventArgs e)
    {
        if (!_library.CanBrowse) return;
        var dialog = new OpenFileDialog { Title = "导入玩家皮肤", Filter = "PNG 皮肤|*.png", Multiselect = true };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await _library.ImportAsync(dialog.FileNames);
    }

    private async void ExportFile(object sender, RoutedEventArgs e)
    {
        if (!_library.CanBrowse || _library.Selected is not { } entry) return;
        var dialog = new SaveFileDialog
        {
            Title = "导出玩家皮肤", FileName = entry.Name + ".png", Filter = "PNG 皮肤|*.png",
            DefaultExt = ".png", AddExtension = true, OverwritePrompt = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await _library.ExportAsync(dialog.FileName);
    }

    private string[]? PngFiles(DragEventArgs e) =>
        _library.CanBrowse && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths
            && paths.All(path => string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
                ? paths : null;

    private void DragFiles(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects = PngFiles(e) == null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void DropFiles(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Handled = true;
        if (PngFiles(e) is not { } paths) { e.Effects = DragDropEffects.None; return; }
        e.Effects = DragDropEffects.Copy;
        await _library.ImportAsync(paths);
    }
}
