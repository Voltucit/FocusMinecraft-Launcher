using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FocusMinecraftLauncher.Features.Accounts.ViewModels;

namespace FocusMinecraftLauncher.Features.Accounts.Views;

public partial class OnlineSkinLibraryPage : UserControl, IDisposable
{
    private readonly OnlineSkinLibraryViewModel _library;
    private readonly Action _back;

    internal OnlineSkinLibraryPage(OnlineSkinLibraryViewModel library, Action back)
    {
        _library = library;
        _back = back;
        InitializeComponent();
        DataContext = library;
    }

    private async void OpenLibrary(object sender, RoutedEventArgs e)
    {
        Loaded -= OpenLibrary;
        SearchBox.Focus();
        _library.RestoreOffset += RestoreScroll;
        await _library.OpenAsync();
    }

    private void OpenHistory(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = (UIElement)sender,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };
        var searches = _library.State.Searches;
        foreach (var query in searches)
        {
            var item = new MenuItem { Header = new TextBlock { Text = query, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis } };
            item.Click += (_, _) =>
            {
                _library.Query = query;
                _library.Search.Execute(null);
            };
            menu.Items.Add(item);
        }
        if (searches.Count == 0) menu.Items.Add(new MenuItem { Header = "暂无搜索历史", IsEnabled = false });
        else
        {
            var clear = new MenuItem { Header = "清空搜索历史" };
            clear.Click += (_, _) => searches.Clear();
            menu.Items.Add(new Separator());
            menu.Items.Add(clear);
        }
        menu.IsOpen = true;
    }

    private void ResizeGallery(object sender, SizeChangedEventArgs e)
    {
        if (sender is not WrapPanel panel || !e.WidthChanged || e.NewSize.Width < 1) return;
        var columns = Math.Max(1, Math.Floor(e.NewSize.Width / 146));
        panel.ItemWidth = Math.Floor(e.NewSize.Width / columns);
    }

    private void ReturnToAccounts(object sender, RoutedEventArgs e)
    {
        if (!_library.Saving) _back();
    }

    private void HandleEscape(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true } or ComboBoxItem) return;
        e.Handled = true;
        if (_library.Confirming) _library.Cancel.Execute(null);
        else if (!_library.Saving) _back();
    }

    private ScrollViewer? Scroll => Gallery.Template?.FindName("PART_ScrollViewer", Gallery) as ScrollViewer;

    private void RestoreScroll(double offset) => Dispatcher.InvokeAsync(() =>
    {
        if (IsLoaded) Scroll?.ScrollToVerticalOffset(offset);
    }, System.Windows.Threading.DispatcherPriority.Loaded);

    public void Dispose()
    {
        _library.RestoreOffset -= RestoreScroll;
        if (Scroll != null && Gallery.HasItems) _library.State.OnlineOffset = Scroll.VerticalOffset;
        _library.Dispose();
    }
}
