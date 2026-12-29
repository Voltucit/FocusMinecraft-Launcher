using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using FocusMinecraftLauncher.Features.More.ViewModels;
namespace FocusMinecraftLauncher.Features.More.Views;
/// <summary>仅处理页面自适应布局；数据和交互命令由 ViewModel 提供。</summary>
public partial class MorePage : UserControl
{
    public MorePage()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateSponsors();
        Unloaded += (_, _) =>
        {
            if (DataContext is MoreViewModel model) model.Sponsors.SetVisible(false);
        };
        IsVisibleChanged += (_, _) => UpdateSponsors();
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MoreViewModel old) old.Sponsors.SetVisible(false);
            UpdateSponsors();
        };
    }

    private void ThanksChanged(object sender, RoutedEventArgs e) => UpdateSponsors();

    private void UpdateSponsors()
    {
        if (DataContext is MoreViewModel model)
            model.Sponsors.SetVisible(IsLoaded && IsVisible && Thanks.IsExpanded);
    }

    private void ResizeSponsors(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not UniformGrid grid) return;
        // 每个头像连同焦点环占 48，至少留 8 的间距。按面板实际宽度均分，末行靠左。
        const double cellWidth = 48 + 8;
        grid.Columns = Math.Max(1, (int)(e.NewSize.Width / cellWidth));
    }
}
