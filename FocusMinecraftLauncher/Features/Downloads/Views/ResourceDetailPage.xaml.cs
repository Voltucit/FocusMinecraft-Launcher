using System.Windows.Controls;
namespace FocusMinecraftLauncher.Features.Downloads.Views;

/// <summary>下载前端视图；数据与操作由对应 ViewModel 提供。</summary>
public partial class ResourceDetailPage : UserControl
{
    public ResourceDetailPage() => InitializeComponent();

    // 留出卡片四周各 6 个单位的间距，按可用宽度均分，图片保持 16:9。
    private void ResizeGallery(object sender, System.Windows.SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || sender is not WrapPanel panel || e.NewSize.Width <= 0) return;
        var columns = Math.Max(1, (int)(e.NewSize.Width / 220));
        var width = e.NewSize.Width / columns;
        panel.ItemWidth = width;
        panel.ItemHeight = Math.Max(0, width - 12) * 9 / 16 + 12;
    }
}
