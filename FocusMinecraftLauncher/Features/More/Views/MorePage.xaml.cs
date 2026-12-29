using System.Windows;
using System.Windows.Controls;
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

    private void ResizePage(object sender, SizeChangedEventArgs e)
    {
        // 内容通过滚动容器及共享设置行适配可用空间。
    }
}
