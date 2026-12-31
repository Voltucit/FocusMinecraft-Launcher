using System.Windows;
using System.Windows.Controls;
using FocusMinecraftLauncher.Features.Downloads.ViewModels;
using FocusMinecraftLauncher.Presentation.Controls;
namespace FocusMinecraftLauncher.Features.Downloads.Views;

/// <summary>下载前端视图；数据与操作由对应 ViewModel 提供。</summary>
public partial class ResourceDetailPage : UserControl
{
    private GalleryPreviewViewModel? _gallery;

    public ResourceDetailPage()
    {
        InitializeComponent();
        GalleryPanel.Loaded += (_, _) => UpdateGallery();
        GalleryPanel.Unloaded += (_, _) => SetGallery(null);
        GalleryPanel.IsVisibleChanged += (_, _) => UpdateGallery();
        GalleryPanel.DataContextChanged += (_, _) => UpdateGallery();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == ThemeVisuals.WindowActiveProperty && IsLoaded) UpdateGallery();
    }

    private void UpdateGallery() => SetGallery(GalleryPanel.IsLoaded && GalleryPanel.IsVisible && ThemeVisuals.GetWindowActive(this)
        ? GalleryPanel.DataContext as GalleryPreviewViewModel : null);

    private void SetGallery(GalleryPreviewViewModel? gallery)
    {
        if (_gallery == gallery) return;
        _gallery?.DetachThumbnails();
        _gallery = gallery;
        _gallery?.AttachThumbnails();
    }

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
