using System.Windows;
using System.Windows.Controls;

namespace FocusMinecraftLauncher.Features.Downloads.Views;

public partial class ResourceVersionsView : UserControl
{
    public ResourceVersionsView() => InitializeComponent();

    private void ResizeColumns(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // 窄窗口中为完整文件名让出宽度，两个版本入口绑定同一选择。
        var compact = e.NewSize.Width < 620;
        SeriesColumn.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        SeriesPicker.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        FileCount.Visibility = e.NewSize.Width < 720 ? Visibility.Collapsed : Visibility.Visible;
        if (!compact && e.PreviousSize.Width < 620 && SeriesList.SelectedItem != null)
            SeriesList.ScrollIntoView(SeriesList.SelectedItem);
    }

    private void RevealSeries(object sender, RoutedEventArgs e)
    {
        if (sender is ListBox { IsVisible: true, SelectedItem: { } item } list)
            list.ScrollIntoView(item);
    }
}
